using System;
using System.Collections;
using System.CodeDom.Compiler;
using Microsoft.CSharp;
using System.Diagnostics;
using System.Reflection;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Threading;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace CronistaEtharis
{
    internal static class Program
    {
        [STAThread]
        public static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try {AppSettings.Load();Application.Run(new MainWindow());}
            catch(Exception ex){MessageBox.Show(ex.Message,"Cronista de Etharis",MessageBoxButtons.OK,MessageBoxIcon.Error);}
        }
    }

    internal sealed class DiscordApi : IDisposable
    {
        public static string Guild {get{return AppSettings.Guild;}}
        private const string BaseUrl = "https://discord.com/api/v10";
        public static string UserAgent {get{return "DiscordBot (https://github.com/"+AppSettings.Repository+", 4.0.0) Cronista-de-Etharis";}}
        private readonly HttpClient http;
        private readonly HttpClient cdn;
        private readonly string token;
        private static JavaScriptSerializer NewJson(){return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024, RecursionLimit = 128 };}

        public DiscordApi(string secret)
        {
            token = secret;
            // This setting is restricted to this application's process.
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            http.Timeout = TimeSpan.FromSeconds(90);
            cdn = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            cdn.Timeout = TimeSpan.FromSeconds(120);
        }

        public static object Parse(string json) { return NewJson().DeserializeObject(json); }
        public static string Serialize(object value) { return NewJson().Serialize(value); }
        public static Dictionary<string, object> Obj(object val)
        {
            return val as Dictionary<string, object> ?? new Dictionary<string, object>();
        }
        public static object Get(object val, string key)
        {
            object found;
            return Obj(val).TryGetValue(key, out found) ? found : null;
        }
        public static string Str(object val, string key)
        {
            return Convert.ToString(Get(val,key), CultureInfo.InvariantCulture) ?? "";
        }
        public static int Int(object val, string key)
        {
            int number;
            return Int32.TryParse(Str(val,key), out number) ? number : 0;
        }
        public static List<object> Arr(object val)
        {
            var seq=val as IList;
            if(seq==null) return new List<object>();
            return seq.Cast<object>().Where(x=>x!=null).ToList();
        }
        public static bool IsId(string id) { return !String.IsNullOrEmpty(id) && Regex.IsMatch(id, @"^[0-9]{15,22}$"); }

        public async Task<object> Call(string method, string path, Func<HttpContent> body = null)
        {
            if(!path.StartsWith("/") || path.StartsWith("//")) throw new InvalidOperationException("Endpoint inválido.");
            for(int attempt=0; attempt<5; attempt++)
            {
                using(var req = new HttpRequestMessage(new HttpMethod(method),BaseUrl+path))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bot",token);
                    if(body!=null) req.Content=body();
                    HttpResponseMessage response;
                    try { response=await http.SendAsync(req); }
                    catch(Exception) { throw new InvalidOperationException("A conexão com a API falhou. Nenhum envio incerto será repetido automaticamente."); }
                    using(response)
                    {
                        string raw=response.Content==null?"":await response.Content.ReadAsStringAsync();
                        object payload=null;
                        try { if(!String.IsNullOrWhiteSpace(raw)) payload=Parse(raw); } catch {}
                        int status=(int)response.StatusCode;
                        if(response.IsSuccessStatusCode) return payload;
                        int code=Int(payload,"code");
                        if(status==429 && attempt<4)
                        {
                            double secs;
                            if(!Double.TryParse(Str(payload,"retry_after"),NumberStyles.Float,CultureInfo.InvariantCulture,out secs)) secs=5;
                            if(secs>120) throw new InvalidOperationException("Limite temporário prolongado da API; tente mais tarde.");
                            await Task.Delay((int)Math.Ceiling(Math.Max(1,secs+1)*1000));
                            continue;
                        }
                        if(code==40333) throw new InvalidOperationException("Discord/Cloudflare recusou a requisição (40333). O cliente já usa o User-Agent oficial; não insista.");
                        if(status==401) throw new InvalidOperationException("Token de bot inválido ou revogado.");
                        if(status==403) throw new InvalidOperationException("Discord negou o acesso: HTTP 403 / código "+code+". Confira as permissões do canal.");
                        throw new InvalidOperationException("API retornou HTTP "+status+" / código "+code+". Nenhuma publicação incerta será repetida.");
                    }
                }
            }
            throw new InvalidOperationException("Limite da API atingido.");
        }

        public Task<object> GetAsync(string path) { return Call("GET",path); }
        public Task<object> JsonAsync(string method,string path,object data)
        {
            string text=Serialize(data);
            return Call(method,path,()=> new StringContent(text,Encoding.UTF8,"application/json"));
        }
        private const long MaxAttachmentBytes=24L*1024*1024;
        private static async Task<byte[]> ReadAttachmentBytes(Stream stream)
        {
            using(var ms=new MemoryStream())
            {
                var buffer=new byte[8192];int n;
                while((n=await stream.ReadAsync(buffer,0,buffer.Length))>0){
                    if(ms.Length+n>MaxAttachmentBytes)throw new InvalidOperationException("A imagem excede o limite de segurança de 24 MB.");
                    ms.Write(buffer,0,n);
                }
                return ms.ToArray();
            }
        }
        public async Task<byte[]> DownloadImage(string url,long expected,bool allowDifferentSize=false)
        {
            Uri uri;
            if(!Uri.TryCreate(url,UriKind.Absolute,out uri)||uri.Scheme!="https"||!uri.IsDefaultPort||!String.IsNullOrEmpty(uri.UserInfo)||
               (uri.Host!="cdn.discordapp.com"&&uri.Host!="media.discordapp.net")||!uri.AbsolutePath.StartsWith("/attachments/",StringComparison.Ordinal))
                throw new InvalidOperationException("URL de imagem fora do CDN do Discord.");
            if(expected<=0||expected>MaxAttachmentBytes)throw new InvalidOperationException("Tamanho de imagem incompatível com o limite de 24 MB.");
            using(var req=new HttpRequestMessage(HttpMethod.Get,uri))
            {
                req.Headers.TryAddWithoutValidation("User-Agent",UserAgent);
                req.Headers.TryAddWithoutValidation("Accept-Encoding","identity");
                req.Headers.TryAddWithoutValidation("Accept","*/*");
                req.Headers.CacheControl=new CacheControlHeaderValue{NoCache=true,NoTransform=true};
                using(var response=await cdn.SendAsync(req,HttpCompletionOption.ResponseHeadersRead))
                {
                    if(response.StatusCode!=HttpStatusCode.OK)throw new InvalidOperationException("Não foi possível baixar a imagem original (HTTP "+(int)response.StatusCode+").");
                    long? wireLength=response.Content.Headers.ContentLength;
                    if(wireLength.HasValue&&wireLength.Value>MaxAttachmentBytes)throw new InvalidOperationException("A imagem excede o limite de segurança de 24 MB.");
                    byte[] data;
                    using(var stream=await response.Content.ReadAsStreamAsync())data=await ReadAttachmentBytes(stream);
                    if(wireLength.HasValue&&wireLength.Value!=data.LongLength)throw new InvalidOperationException("O download da imagem ficou incompleto.");
                    // The attachment metadata describes the image, not a compressed HTTP response.
                    var encodings=response.Content.Headers.ContentEncoding.Where(x=>!String.Equals(x,"identity",StringComparison.OrdinalIgnoreCase)).Reverse().ToList();
                    foreach(string encoding in encodings){
                        using(var compressed=new MemoryStream(data)){
                            if(String.Equals(encoding,"gzip",StringComparison.OrdinalIgnoreCase)){
                                using(var decoded=new GZipStream(compressed,CompressionMode.Decompress))data=await ReadAttachmentBytes(decoded);
                            }else if(String.Equals(encoding,"deflate",StringComparison.OrdinalIgnoreCase)){
                                using(var decoded=new DeflateStream(compressed,CompressionMode.Decompress))data=await ReadAttachmentBytes(decoded);
                            }else throw new InvalidOperationException("Codificação de download não reconhecida.");
                        }
                    }
                    if(data.Length==0)throw new InvalidOperationException("O Discord retornou uma imagem vazia.");
                    if(!allowDifferentSize&&data.LongLength!=expected)throw new InvalidOperationException("O tamanho do anexo não corresponde ao arquivo original (esperado "+expected+" bytes, recebido "+data.LongLength+" bytes).");
                    return data;
                }
            }
        }
        public async Task<string> PostText(string channel,string content)
        {
            if(String.IsNullOrWhiteSpace(content) || content.Length>2000) throw new InvalidOperationException("Mensagem vazia ou acima de 2.000 caracteres.");
            var posted=await JsonAsync("POST","/channels/"+channel+"/messages",new {content=content,allowed_mentions=new {parse=new string[0]}});
            string id=Str(posted,"id");
            if(!IsId(id)) throw new InvalidOperationException("A API não confirmou o ID da mensagem; interrompendo para evitar duplicatas.");
            await Task.Delay(450);
            return id;
        }
        public async Task<string> PostImage(string channel, PreparedImage image, string content)
        {
            string payload=Serialize(new {content=content??"",allowed_mentions=new {parse=new string[0]},attachments=new[]{new {id=0,filename=image.Name}}});
            var sent=await Call("POST","/channels/"+channel+"/messages",()=>{
                var multi=new MultipartFormDataContent();
                multi.Add(new StringContent(payload,Encoding.UTF8,"application/json"),"payload_json");
                var file=new ByteArrayContent(image.Bytes);
                file.Headers.ContentType=new MediaTypeHeaderValue(image.Mime);
                multi.Add(file,"files[0]",image.Name);
                return multi;
            });
            string id=Str(sent,"id");
            if(!IsId(id) || Arr(Get(sent,"attachments")).Count<1) throw new InvalidOperationException("A API não confirmou a imagem; interrompendo para evitar duplicatas.");
            await Task.Delay(550);
            return id;
        }
        public void Dispose(){http.Dispose();cdn.Dispose();}
    }

    // Rolagens sem prefixo: só aceita expressões completas; não interpreta texto livre.
    internal sealed class DiceTerm
    {
        public int Sign,Count,Sides,Keep,Modifier;
        public bool KeepLow;
        public bool IsDice {get{return Sides>0;}}
    }

    internal sealed class DiceRequest
    {
        public string Expression,Mode,Error;
        public readonly List<DiceTerm> Terms=new List<DiceTerm>();
    }

    internal sealed class DiceResult
    {
        public string Expression,Details,Note;
        public long Total;
        public int Color;
    }

    internal static class DiceEngine
    {
        private const string TermPattern=@"(?:[0-9]{0,3}d[0-9]{1,6}(?:k[hl][0-9]{1,3})?|[0-9]{1,7})";
        private static readonly Regex Whole=new Regex(@"\A[+-]?"+TermPattern+@"(?:[+-]"+TermPattern+@")*\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        private static readonly Regex Terms=new Regex(@"([+-]?)("+TermPattern+")",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        private static readonly Regex Dice=new Regex(@"\A([0-9]{0,3})d([0-9]{1,6})(?:k([hl])([0-9]{1,3}))?\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        private static readonly Regex Mode=new Regex(@"[ \t]+(vantagem|desvantagem)\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        public static int RandomBelow(int upper)
        {
            if(upper<1)throw new ArgumentOutOfRangeException("upper");
            // Rejection sampling: no modulo bias, even for irregular dice.
            uint limit=UInt32.MaxValue-(UInt32.MaxValue%(uint)upper);
            var bytes=new byte[4];
            using(var random=RandomNumberGenerator.Create()){
                uint value;
                do{random.GetBytes(bytes);value=BitConverter.ToUInt32(bytes,0);}while(value>=limit);
                return (int)(value%(uint)upper);
            }
        }
        public static DiceRequest Parse(string input)
        {
            if(String.IsNullOrWhiteSpace(input)||input.Length>160||input.IndexOfAny(new[]{'\n','\r'})>=0)return null;
            string source=input.Trim().ToLowerInvariant(), mode="";
            var suffix=Mode.Match(source);
            if(suffix.Success){mode=suffix.Groups[1].Value;source=source.Substring(0,suffix.Index);}
            string expression=Regex.Replace(source.Trim(),@"[ \t]*([+-])[ \t]*","$1");
            if(!Whole.IsMatch(expression)||expression.IndexOf('d')<0)return null;
            var req=new DiceRequest{Expression=expression+(mode.Length>0?" "+mode:""),Mode=mode};
            var matches=Terms.Matches(expression);int diceCount=0;
            if(matches.Count>20){req.Error="Use até 20 parcelas por rolagem.";return req;}
            foreach(Match term in matches){
                int sign=term.Groups[1].Value=="-"?-1:1;
                string value=term.Groups[2].Value;
                var dm=Dice.Match(value);
                if(!dm.Success){
                    int mod=Int32.Parse(value,CultureInfo.InvariantCulture);
                    if(mod>1000000){req.Error="O modificador máximo é 1.000.000.";return req;}
                    req.Terms.Add(new DiceTerm{Sign=sign,Modifier=mod});
                    continue;
                }
                int count=dm.Groups[1].Value.Length==0?1:Int32.Parse(dm.Groups[1].Value,CultureInfo.InvariantCulture);
                int sides=Int32.Parse(dm.Groups[2].Value,CultureInfo.InvariantCulture);
                int keep=dm.Groups[4].Success?Int32.Parse(dm.Groups[4].Value,CultureInfo.InvariantCulture):count;
                if(count<1||count>100||sides<2||sides>100000||keep<1||keep>count){
                    req.Error="Use até 100 dados por rolagem, de d2 a d100000, mantendo de 1 até a quantidade rolada.";return req;
                }
                diceCount+=count;
                req.Terms.Add(new DiceTerm{Sign=sign,Count=count,Sides=sides,Keep=keep,KeepLow=dm.Groups[3].Value=="l"});
            }
            if(mode.Length>0){
                var twenties=req.Terms.Where(t=>t.IsDice&&t.Sides==20).ToList();
                if(twenties.Count!=1||twenties[0].Count!=1||twenties[0].Sign!=1){
                    req.Error="Para vantagem ou desvantagem, use uma expressão com um único d20 positivo, por exemplo 1d20+5 vantagem.";return req;
                }
                twenties[0].Count=2;twenties[0].Keep=1;twenties[0].KeepLow=mode=="desvantagem";diceCount++;
            }
            if(diceCount>100)req.Error="Use até 100 dados no total.";
            return req;
        }
        public static DiceResult Roll(DiceRequest req,Func<int,int> random)
        {
            if(req==null||req.Error!=null)throw new InvalidOperationException("Expressão inválida.");
            long total=0;int natural=0,d20Terms=0;var lines=new List<string>();
            foreach(var term in req.Terms){
                string sign=term.Sign<0?"−":"+";
                string prefix=lines.Count==0&&term.Sign>0?"":sign+" ";
                if(!term.IsDice){total+=(long)term.Sign*term.Modifier;lines.Add(prefix+term.Modifier.ToString(CultureInfo.InvariantCulture));continue;}
                var faces=Enumerable.Range(0,term.Count).Select(i=>random(term.Sides)+1).ToArray();
                var indices=Enumerable.Range(0,term.Count);
                var kept=new HashSet<int>((term.KeepLow?indices.OrderBy(i=>faces[i]):indices.OrderByDescending(i=>faces[i])).ThenBy(i=>i).Take(term.Keep));
                long subtotal=0;var displayed=new List<string>();
                for(int i=0;i<faces.Length;i++){
                    string face=faces[i].ToString(CultureInfo.InvariantCulture);
                    if(kept.Contains(i)){subtotal+=faces[i];displayed.Add("**"+face+"**");}
                    else displayed.Add("~~"+face+"~~");
                }
                total+=(long)term.Sign*subtotal;
                string name=term.Count+"d"+term.Sides+(term.Keep<term.Count?(term.KeepLow?"kl":"kh")+term.Keep:"");
                lines.Add(prefix+name+": ("+String.Join(", ",displayed)+")"+(term.Count>1?" = "+subtotal:""));
                if(term.Sides==20){
                    d20Terms++;
                    if(term.Keep==1&&term.Sign==1)natural=faces[kept.First()];else natural=0;
                }
            }
            // Natural 20/1 describes the retained die, not an automatic rule about every ability check.
            string note="";int color=0xC9AB7D;
            if(d20Terms==1&&natural==20){note="20 natural";color=0xE2B74F;}
            if(d20Terms==1&&natural==1){note="1 natural";color=0xA83D3D;}
            return new DiceResult{Expression=req.Expression,Details=String.Join("\n",lines),Total=total,Note=note,Color=color};
        }
    }

    internal sealed class DiceSettings
    {
        private static string FileName {get{return Path.Combine(LocalVault.Dir,"dice-settings.json");}}
        public bool Enabled;
        public readonly HashSet<string> Channels=new HashSet<string>(StringComparer.Ordinal);
        public static DiceSettings Load(){
            var result=new DiceSettings();
            try{
                if(!File.Exists(FileName))return result;
                var data=DiscordApi.Parse(File.ReadAllText(FileName,Encoding.UTF8));
                // The allowlist is scoped to the installed server. Never open access to another guild.
                if(DiscordApi.Str(data,"guild_id")!=AppSettings.Guild)return result;
                result.Enabled=String.Equals(DiscordApi.Str(data,"enabled"),"True",StringComparison.OrdinalIgnoreCase);
                foreach(var entry in DiscordApi.Arr(DiscordApi.Get(data,"channels"))){
                    string id=Convert.ToString(entry,CultureInfo.InvariantCulture);if(DiscordApi.IsId(id))result.Channels.Add(id);
                }
                if(result.Channels.Count==0)result.Enabled=false;
            }catch{return new DiceSettings();}
            return result;
        }
        public void Save(){
            Directory.CreateDirectory(LocalVault.Dir);
            string temp=FileName+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                File.WriteAllText(temp,DiscordApi.Serialize(new {guild_id=AppSettings.Guild,enabled=Enabled,channels=Channels.ToArray()}),new UTF8Encoding(false));
                if(File.Exists(FileName))File.Replace(temp,FileName,null);else File.Move(temp,FileName);
            }finally{if(File.Exists(temp))File.Delete(temp);}
        }
    }

    // Gateway listener is independent of publication/export. It does not request DM/member/presence intents.
    // Discards unrelated messages without recording their text. A bounded number of replies can be in flight.
    internal sealed class DiceGateway : IDisposable
    {
        private readonly string token,guild;
        private readonly HashSet<string> allowed;
        private readonly Action<string> status;
        private readonly CancellationTokenSource stopping=new CancellationTokenSource();
        private readonly DiscordApi replies;
        private readonly SemaphoreSlim slots=new SemaphoreSlim(8,8);
        private readonly Queue<string> recentOrder=new Queue<string>();
        private readonly HashSet<string> recent=new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string,Queue<DateTime>> rate=new Dictionary<string,Queue<DateTime>>(StringComparer.Ordinal);
        private string sessionId="";
        private Uri resumeUri;
        private long sequence=-1;
        private int awaitingAck;
        private bool wasReady;
        private int reconnectDelay=5;
        private int disposed;
        private const int Intents=1|512|32768; // GUILDS | GUILD_MESSAGES | MESSAGE_CONTENT.
        private static readonly Uri DefaultGateway=new Uri("wss://gateway.discord.gg/?v=10&encoding=json");
        public DiceGateway(string secret,string server,IEnumerable<string> channels,Action<string> notify){
            token=secret;guild=server;allowed=new HashSet<string>(channels,StringComparer.Ordinal);status=notify;replies=new DiscordApi(secret);
        }
        public void Start(){Task.Run((Func<Task>)RunAsync);}
        private void Report(string message){try{if(!stopping.IsCancellationRequested)status(message);}catch{}}
        private static Uri GatewayUri(string value){
            Uri uri;
            if(!Uri.TryCreate(value,UriKind.Absolute,out uri)||uri.Scheme!="wss"||!uri.IsDefaultPort||!String.IsNullOrEmpty(uri.UserInfo)
                ||!(uri.Host=="gateway.discord.gg"||uri.Host.EndsWith(".discord.gg",StringComparison.OrdinalIgnoreCase)))return DefaultGateway;
            return new UriBuilder(uri){Path="/",Query="v=10&encoding=json",Fragment=""}.Uri;
        }
        private async Task RunAsync(){
            FileStream lease=null;
            try{
                // A second Cronista on this PC must not roll the same messages during an updater restart.
                while(!stopping.IsCancellationRequested&&lease==null){
                    try{Directory.CreateDirectory(LocalVault.Dir);lease=File.Open(Path.Combine(LocalVault.Dir,"dice.listener.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);}
                    catch(IOException){Report("Aguardando outra instância do Cronista terminar.");}
                    if(lease==null)await Task.Delay(5000,stopping.Token);
                }
                int backoff=5;
                while(!stopping.IsCancellationRequested){
                    Report("Conectando dados ao Discord…");bool fatal=false;wasReady=false;
                    try{fatal=await SessionAsync(stopping.Token);}
                    catch(OperationCanceledException){if(stopping.IsCancellationRequested)break;}
                    catch(Exception){if(stopping.IsCancellationRequested)break;}
                    if(fatal||stopping.IsCancellationRequested)break;
                    if(wasReady)backoff=5;
                    int delay=Math.Max(backoff,reconnectDelay);reconnectDelay=5;
                    Report("Dados reconectando em "+delay+" s…");
                    await Task.Delay(delay*1000,stopping.Token);
                    backoff=Math.Min(60,backoff*2);
                }
            }catch(OperationCanceledException){}catch(Exception){Report("Dados indisponíveis. Desative e ative novamente nas configurações.");}
            finally{if(lease!=null)lease.Dispose();replies.Dispose();}
        }
        private async Task SendAsync(ClientWebSocket socket,SemaphoreSlim gate,object payload,CancellationToken ct){
            byte[] bytes=Encoding.UTF8.GetBytes(DiscordApi.Serialize(payload));
            await gate.WaitAsync(ct);
            try{await socket.SendAsync(new ArraySegment<byte>(bytes),WebSocketMessageType.Text,true,ct);}
            finally{gate.Release();}
        }
        private static async Task<object> ReceiveAsync(ClientWebSocket socket,CancellationToken ct){
            var buffer=new byte[8192];
            using(var ms=new MemoryStream()){
                WebSocketReceiveResult part;
                do{
                    part=await socket.ReceiveAsync(new ArraySegment<byte>(buffer),ct);
                    if(part.MessageType==WebSocketMessageType.Close)return null;
                    if(part.MessageType!=WebSocketMessageType.Text)throw new InvalidOperationException("Gateway não retornou JSON.");
                    if(ms.Length+part.Count>16L*1024*1024)throw new InvalidOperationException("Evento grande demais.");
                    ms.Write(buffer,0,part.Count);
                }while(!part.EndOfMessage);
                return DiscordApi.Parse(new UTF8Encoding(false,true).GetString(ms.ToArray()));
            }
        }
        private Task HeartbeatAsync(ClientWebSocket socket,SemaphoreSlim gate,CancellationToken ct){
            long value=Interlocked.Read(ref sequence);
            Interlocked.Exchange(ref awaitingAck,1);
            return SendAsync(socket,gate,new {op=1,d=value<0?(object)null:(object)value},ct);
        }
        private async Task HeartbeatLoop(ClientWebSocket socket,SemaphoreSlim gate,int interval,CancellationTokenSource connection){
            try{
                await Task.Delay(DiceEngine.RandomBelow(interval),connection.Token);
                while(!connection.IsCancellationRequested){
                    if(Interlocked.CompareExchange(ref awaitingAck,0,0)!=0){socket.Abort();connection.Cancel();return;}
                    await HeartbeatAsync(socket,gate,connection.Token);
                    await Task.Delay(interval,connection.Token);
                }
            }catch(OperationCanceledException){}catch(Exception){try{socket.Abort();connection.Cancel();}catch{}}
        }
        private void ResetSession(){sessionId="";resumeUri=null;Interlocked.Exchange(ref sequence,-1);}
        private async Task<bool> SessionAsync(CancellationToken ct){
            using(var socket=new ClientWebSocket())
            using(var connection=CancellationTokenSource.CreateLinkedTokenSource(ct))
            using(var sendGate=new SemaphoreSlim(1,1)){
                Task heartbeat=null;
                Func<Task<bool>> connectAndRead=async ()=>{
                    connection.CancelAfter(35000);
                    await socket.ConnectAsync(resumeUri??DefaultGateway,connection.Token);
                    object hello=await ReceiveAsync(socket,connection.Token);
                    if(hello==null)return HandleClose(socket);
                    if(DiscordApi.Int(hello,"op")!=10)throw new InvalidOperationException("Gateway sem Hello.");
                    int interval=DiscordApi.Int(DiscordApi.Get(hello,"d"),"heartbeat_interval");
                    if(interval<1000||interval>300000)throw new InvalidOperationException("Intervalo do Gateway inválido.");
                    connection.CancelAfter(Timeout.Infinite);
                    Interlocked.Exchange(ref awaitingAck,0);
                    heartbeat=HeartbeatLoop(socket,sendGate,interval,connection);
                    if(sessionId.Length>0&&Interlocked.Read(ref sequence)>=0)
                        await SendAsync(socket,sendGate,new {op=6,d=new {token=token,session_id=sessionId,seq=Interlocked.Read(ref sequence)}},connection.Token);
                    else
                        await SendAsync(socket,sendGate,new {op=2,d=new {token=token,intents=Intents,properties=new {os="windows",browser="Cronista de Etharis",device="Cronista de Etharis"}}},connection.Token);
                    while(!connection.IsCancellationRequested){
                        object packet=await ReceiveAsync(socket,connection.Token);
                        if(packet==null)return HandleClose(socket);
                        int op=DiscordApi.Int(packet,"op");object body=DiscordApi.Get(packet,"d");
                        if(op==11){Interlocked.Exchange(ref awaitingAck,0);continue;}
                        if(op==1){await HeartbeatAsync(socket,sendGate,connection.Token);continue;}
                        if(op==7)return false;
                        if(op==9){if(!String.Equals(Convert.ToString(body,CultureInfo.InvariantCulture),"True",StringComparison.OrdinalIgnoreCase))ResetSession();return false;}
                        if(op!=0)continue;
                        long seq;
                        if(Int64.TryParse(DiscordApi.Str(packet,"s"),NumberStyles.Integer,CultureInfo.InvariantCulture,out seq))Interlocked.Exchange(ref sequence,seq);
                        string type=DiscordApi.Str(packet,"t");
                        if(type=="READY"){
                            sessionId=DiscordApi.Str(body,"session_id");resumeUri=GatewayUri(DiscordApi.Str(body,"resume_gateway_url"));
                            wasReady=true;Report("Dados online — "+allowed.Count+" canal(is).");continue;
                        }
                        if(type=="RESUMED"){wasReady=true;Report("Dados online — "+allowed.Count+" canal(is).");continue;}
                        if(type=="MESSAGE_CREATE")OnMessage(body);
                    }
                    return false;
                };
                bool result=false;Exception failure=null;
                try{result=await connectAndRead();}catch(Exception ex){failure=ex;}
                // Await outside catch/finally for the Windows .NET Framework C# 5 compiler.
                connection.Cancel();socket.Abort();
                if(heartbeat!=null)try{await heartbeat;}catch{}
                if(failure!=null)throw failure;
                return result;
            }
        }
        private bool HandleClose(ClientWebSocket socket){
            int code=socket.CloseStatus.HasValue?(int)socket.CloseStatus.Value:0;
            if(code==4014){Report("Dados indisponíveis: habilite Message Content Intent no Developer Portal (4014).");return true;}
            if(code==4004){Report("Dados indisponíveis: token inválido (4004).");return true;}
            if(code==4010||code==4011||code==4012||code==4013){Report("Dados indisponíveis: Gateway recusou a sessão ("+code+").");return true;}
            if(code==4007||code==4009||code==1000||code==1001)ResetSession();
            if(code==4008)reconnectDelay=30;
            return false;
        }
        private static bool TrueField(object value,string property){return String.Equals(DiscordApi.Str(value,property),"True",StringComparison.OrdinalIgnoreCase);}
        private void OnMessage(object message){
            if(stopping.IsCancellationRequested||DiscordApi.Str(message,"guild_id")!=guild)return;
            string channel=DiscordApi.Str(message,"channel_id"),id=DiscordApi.Str(message,"id");
            if(!allowed.Contains(channel)||!DiscordApi.IsId(id)||!DiscordApi.IsId(channel))return;
            // Only fresh standalone user messages and replies. Ignore bots, webhooks, and system events.
            object author=DiscordApi.Get(message,"author");
            int type=DiscordApi.Int(message,"type");
            if((type!=0&&type!=19)||author==null||TrueField(author,"bot")||TrueField(author,"system")||!String.IsNullOrEmpty(DiscordApi.Str(message,"webhook_id")))return;
            string user=DiscordApi.Str(author,"id");if(!DiscordApi.IsId(user))return;
            DateTimeOffset when;
            if(!DateTimeOffset.TryParse(DiscordApi.Str(message,"timestamp"),CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces|DateTimeStyles.AssumeUniversal,out when)||DateTimeOffset.UtcNow-when>TimeSpan.FromMinutes(2))return;
            var request=DiceEngine.Parse(DiscordApi.Str(message,"content"));
            if(request==null||!recent.Add(id))return;
            recentOrder.Enqueue(id);
            while(recentOrder.Count>2048)recent.Remove(recentOrder.Dequeue());
            if(rate.Count>2048)rate.Clear();
            Queue<DateTime> times;
            if(!rate.TryGetValue(user,out times)){times=new Queue<DateTime>();rate[user]=times;}
            var now=DateTime.UtcNow;while(times.Count>0&&now-times.Peek()>TimeSpan.FromSeconds(5))times.Dequeue();
            if(times.Count>=5||!slots.Wait(0))return;
            times.Enqueue(now);
            Task.Run(async ()=>{
                try{
                    if(stopping.IsCancellationRequested)return;
                    if(request.Error!=null){
                        await replies.JsonAsync("POST","/channels/"+channel+"/messages",new{
                            content="❖ "+request.Error,nonce=id,enforce_nonce=true,message_reference=new{message_id=id,channel_id=channel,guild_id=guild,fail_if_not_exists=false},
                            allowed_mentions=new{parse=new string[0],replied_user=false}
                        });
                    }else{
                        var result=DiceEngine.Roll(request,DiceEngine.RandomBelow);
                        if(stopping.IsCancellationRequested)return;
                        // No mentions and no user-supplied names/markup. Nonce avoids duplicated responses on reconnect.
                        var embed=new Dictionary<string,object>{{"title","❖ Rolagem de dados"},{"color",result.Color},
                            {"description","**"+result.Expression+"**\n\n"+result.Details},
                            {"fields",new[]{new {name="Resultado",value="**"+result.Total.ToString(CultureInfo.InvariantCulture)+"**",inline=false}}}};
                        if(result.Note.Length>0)embed["footer"]=new {text=result.Note};
                        await replies.JsonAsync("POST","/channels/"+channel+"/messages",new{
                            embeds=new[]{embed},nonce=id,enforce_nonce=true,message_reference=new{message_id=id,channel_id=channel,guild_id=guild,fail_if_not_exists=false},
                            allowed_mentions=new{parse=new string[0],replied_user=false}
                        });
                    }
                }catch(Exception ex){
                    if(!stopping.IsCancellationRequested){
                        // Fixed status only: never log message content, token, or a server payload.
                        if(ex.Message.IndexOf("HTTP 403",StringComparison.Ordinal)>=0)Report("Dados: sem permissão para enviar em um canal selecionado.");
                        else Report("Dados: uma resposta não foi confirmada; não será reenviada.");
                    }
                }finally{slots.Release();}
            });
        }
        public void Dispose(){
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            stopping.Cancel();
            // Interrupt outstanding REST writes and ensure future callbacks are suppressed.
            replies.Dispose();
        }
    }

    internal sealed class PreparedImage
    {
        public string Name, Mime;
        public byte[] Bytes;
        public bool SizeAdjusted=false;
    }

    internal sealed class ChannelChoice
    {
        public string Id, Name, Category;
        public int Position, Type;
        public override string ToString(){return Category.Normalize(NormalizationForm.FormKC)+"  /  #"+Name.Normalize(NormalizationForm.FormKC);}
    }

    internal sealed class ManagedMessage
    {
        public readonly object Raw;
        public readonly string Id,Content;
        public readonly bool Pinned;
        public ManagedMessage(object raw)
        {
            Raw=raw;Id=DiscordApi.Str(raw,"id");Content=DiscordApi.Str(raw,"content");
            Pinned=String.Equals(DiscordApi.Str(raw,"pinned"),"True",StringComparison.OrdinalIgnoreCase);
        }
        public override string ToString()
        {
            string text=Content.Replace("\r","").Replace("\n"," ").Trim();
            if(String.IsNullOrWhiteSpace(text))text="[Anexo: "+String.Join(", ",DiscordApi.Arr(DiscordApi.Get(Raw,"attachments")).Select(x=>DiscordApi.Str(x,"filename")))+"]";
            if(text.Length>150)text=text.Substring(0,150)+"…";
            return (Pinned?"[FIXADA] ":"")+text+"   ("+Id+")";
        }
    }
    internal sealed class ManagedChange
    {
        public ManagedMessage Message;
        public string NewText,Name;
    }

    internal static class LocalVault
    {
        public static readonly string Dir=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CronistaEtharis");
        private static readonly string FileName=Path.Combine(Dir,"token.dpapi");
        private static readonly byte[] Entropy=Encoding.UTF8.GetBytes("CronistaEtharis-v1-bot-token");
        public static string Load()
        {
            try {
                if(!File.Exists(FileName)) return "";
                byte[] bytes=ProtectedData.Unprotect(File.ReadAllBytes(FileName),Entropy,DataProtectionScope.CurrentUser);
                try{return Encoding.UTF8.GetString(bytes);} finally{Array.Clear(bytes,0,bytes.Length);}
            } catch {return "";}
        }
        public static void Save(string token)
        {
            Directory.CreateDirectory(Dir);
            byte[] bytes=Encoding.UTF8.GetBytes(token);
            try{File.WriteAllBytes(FileName,ProtectedData.Protect(bytes,Entropy,DataProtectionScope.CurrentUser));}
            finally{Array.Clear(bytes,0,bytes.Length);}
        }
        public static void Forget(){if(File.Exists(FileName)) File.Delete(FileName);}
    }

    internal static class AppSettings
    {
        public const string VersionNumber = "1.3.13";
        public static string Guild {get;private set;}
        public static string Repository {get;private set;}
        public static void Load()
        {
            string config=Path.Combine(LocalVault.Dir,"config.json");
            if(!File.Exists(config))throw new InvalidOperationException("Configuração privada não encontrada. Execute o instalador inicial.");
            object data=DiscordApi.Parse(File.ReadAllText(config,Encoding.UTF8));
            Guild=DiscordApi.Str(data,"guild_id");Repository=DiscordApi.Str(data,"repository");
            if(!DiscordApi.IsId(Guild)||!Regex.IsMatch(Repository,@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
                throw new InvalidOperationException("Configuração do servidor ou repositório inválida.");
        }
    }

    internal sealed class UpdateOffer
    {
        public string Version,Notes,Hash;
    }

    internal static class Updater
    {
        private static readonly string PreviousPath=Path.Combine(LocalVault.Dir,"previous-version.txt");
        public static string LastSeenVersion {get;private set;}
        private static string RawUrl(string path)
        {
            string url="https://raw.githubusercontent.com/"+AppSettings.Repository+"/main/"+path;
            // A unique query prevents a frequently checked manifest from reusing stale CDN/cache entries.
            return path=="update.json"?url+"?check="+DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture):url;
        }
        private static string Hash(byte[] bytes)
        {
            using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }
        private static async Task<byte[]> Download(string path,int max)
        {
            // This client is separate from DiscordApi and never receives a Discord token.
            using(var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false}))
            {
                http.Timeout=TimeSpan.FromSeconds(45);
                using(var request=new HttpRequestMessage(HttpMethod.Get,RawUrl(path)))
                {
                    request.Headers.TryAddWithoutValidation("User-Agent","CronistaEtharis-Updater/"+AppSettings.VersionNumber);
                    request.Headers.CacheControl=new CacheControlHeaderValue{NoCache=true,NoStore=true,MaxAge=TimeSpan.Zero};
                    using(var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead))
                    {
                        if(!response.IsSuccessStatusCode)throw new InvalidOperationException("GitHub retornou HTTP "+(int)response.StatusCode+".");
                        using(var stream=await response.Content.ReadAsStreamAsync())using(var output=new MemoryStream())
                        {
                            var buffer=new byte[8192];int n;
                            while((n=await stream.ReadAsync(buffer,0,buffer.Length))>0)
                            {
                                output.Write(buffer,0,n);
                                if(output.Length>max)throw new InvalidOperationException("Arquivo de atualização acima do limite.");
                            }
                            return output.ToArray();
                        }
                    }
                }
            }
        }
        public static async Task<UpdateOffer> Check()
        {
            ServicePointManager.SecurityProtocol|=(SecurityProtocolType)3072;
            byte[] bytes=await Download("update.json",65536);
            object manifest=DiscordApi.Parse(Encoding.UTF8.GetString(bytes));
            if(DiscordApi.Str(manifest,"schema")!="cronista-update-v1")throw new InvalidOperationException("Formato da atualização inválido.");
            string number=DiscordApi.Str(manifest,"version");
            Version offered,current;
            if(!Regex.IsMatch(number,@"\A[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\z")||!Version.TryParse(number,out offered)||!Version.TryParse(AppSettings.VersionNumber,out current))
                throw new InvalidOperationException("Número de versão inválido.");
            LastSeenVersion=number;
            if(offered<=current)return null;
            string expectedPath="releases/"+number+"/Cronista.cs";
            string hash=DiscordApi.Str(manifest,"sha256");
            if(DiscordApi.Str(manifest,"source")!=expectedPath||!Regex.IsMatch(hash,@"\A[a-fA-F0-9]{64}\z"))
                throw new InvalidOperationException("Manifesto inválido. Não foi baixado código.");
            string notes=DiscordApi.Str(manifest,"notes");
            if(notes.Length>3000)notes=notes.Substring(0,3000);
            return new UpdateOffer{Version=number,Notes=notes,Hash=hash.ToLowerInvariant()};
        }
        public static async Task<string> DownloadAndCompile(UpdateOffer offer)
        {
            string path="releases/"+offer.Version+"/Cronista.cs";
            byte[] data=await Download(path,512000);
            if(Hash(data)!=offer.Hash)throw new InvalidOperationException("Falha de integridade SHA-256. Nada foi instalado.");
            string source=new UTF8Encoding(false,true).GetString(data);
            if(source.IndexOf("public const string VersionNumber = \""+offer.Version+"\";",StringComparison.Ordinal)<0)throw new InvalidOperationException("Código da versão não corresponde ao manifesto.");
            return await Task.Run(()=>Compile(source,offer.Version));
        }
        private static string Compile(string source,string version)
        {
            Directory.CreateDirectory(LocalVault.Dir);
            string exe=Path.Combine(LocalVault.Dir,"CronistaEtharis-"+version+"-"+Guid.NewGuid().ToString("N")+".exe");
            using(var provider=new CSharpCodeProvider(new Dictionary<string,string>{{"CompilerVersion","v4.0"}}))
            {
                var p=new CompilerParameters{GenerateExecutable=true,GenerateInMemory=false,IncludeDebugInformation=false,OutputAssembly=exe,CompilerOptions="/target:winexe /optimize+"};
                var refs=new[]{typeof(Form).Assembly.Location,typeof(Color).Assembly.Location,typeof(HttpClient).Assembly.Location,typeof(JavaScriptSerializer).Assembly.Location,typeof(ProtectedData).Assembly.Location,typeof(Enumerable).Assembly.Location,typeof(Uri).Assembly.Location,typeof(GZipStream).Assembly.Location,typeof(ClientWebSocket).Assembly.Location,typeof(CSharpCodeProvider).Assembly.Location};
                foreach(string reference in refs.Distinct())p.ReferencedAssemblies.Add(reference);
                var result=provider.CompileAssemblyFromSource(p,source);
                if(result.Errors.HasErrors||!File.Exists(exe))
                {
                    string error=String.Join(Environment.NewLine,result.Errors.Cast<CompilerError>().Where(e=>!e.IsWarning).Take(8).Select(e=>e.Line+": "+e.ErrorText));
                    if(File.Exists(exe))File.Delete(exe);
                    throw new InvalidOperationException("Falha na compilação da atualização. A versão atual foi preservada.\n"+error);
                }
            }
            return exe;
        }
        private static bool SafeLocalFile(string path)
        {
            if(String.IsNullOrWhiteSpace(path))return false;
            string full=Path.GetFullPath(path);
            return String.Equals(Path.GetDirectoryName(full),Path.GetFullPath(LocalVault.Dir),StringComparison.OrdinalIgnoreCase)&&
                Regex.IsMatch(Path.GetFileName(full),@"\ACronistaEtharis-[A-Za-z0-9.\-]+\.exe\z",RegexOptions.IgnoreCase)&&File.Exists(full);
        }
        public static string Previous()
        {
            try{
                if(!File.Exists(PreviousPath))return null;
                string p=File.ReadAllText(PreviousPath,Encoding.UTF8).Trim();
                return SafeLocalFile(p)&&!String.Equals(p,Application.ExecutablePath,StringComparison.OrdinalIgnoreCase)?p:null;
            }catch{return null;}
        }
        private static void Shortcut(string exe,bool recovery=false)
        {
            string desktop=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if(String.IsNullOrWhiteSpace(desktop)||!Directory.Exists(desktop))throw new InvalidOperationException("Área de trabalho não localizada. A versão atual foi preservada.");
            string file=recovery?Path.Combine(LocalVault.Dir,"Cronista - versao anterior.lnk"):Path.Combine(desktop,"Cronista de Etharis.lnk");
            Type type=Type.GetTypeFromProgID("WScript.Shell");
            if(type==null)throw new InvalidOperationException("Windows não disponibilizou o serviço de atalhos.");
            object shell=Activator.CreateInstance(type);
            object sc=null;
            try{
                sc=type.InvokeMember("CreateShortcut",BindingFlags.InvokeMethod,null,shell,new object[]{file});
                Type st=sc.GetType();
                st.InvokeMember("TargetPath",BindingFlags.SetProperty,null,sc,new object[]{exe});
                st.InvokeMember("WorkingDirectory",BindingFlags.SetProperty,null,sc,new object[]{LocalVault.Dir});
                st.InvokeMember("Description",BindingFlags.SetProperty,null,sc,new object[]{"Cronista de Etharis"});
                st.InvokeMember("Save",BindingFlags.InvokeMethod,null,sc,new object[0]);
            }finally{
                if(sc!=null&&System.Runtime.InteropServices.Marshal.IsComObject(sc))System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sc);
                if(shell!=null&&System.Runtime.InteropServices.Marshal.IsComObject(shell))System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }
        }
        public static void Activate(string exe)
        {
            string current=Application.ExecutablePath;
            if(!SafeLocalFile(exe)||!SafeLocalFile(current))throw new InvalidOperationException("Caminho da versão fora da pasta local do Cronista.");
            string oldPrevious=File.Exists(PreviousPath)?File.ReadAllText(PreviousPath,Encoding.UTF8):null;
            try{
                File.WriteAllText(PreviousPath,current,new UTF8Encoding(false));
                Shortcut(current,true);
                Shortcut(exe);
                var process=Process.Start(new ProcessStartInfo(exe){WorkingDirectory=LocalVault.Dir,UseShellExecute=true});
                if(process==null)throw new InvalidOperationException("Não foi possível iniciar a nova versão.");
            }catch{
                try{Shortcut(current);}catch{}
                try{if(oldPrevious==null){if(File.Exists(PreviousPath))File.Delete(PreviousPath);}else File.WriteAllText(PreviousPath,oldPrevious,new UTF8Encoding(false));}catch{}
                throw;
            }
        }
    }

    internal sealed class MainWindow : Form
    {
        private readonly Color bg=Color.FromArgb(24,26,28), panel=Color.FromArgb(35,38,40), fg=Color.FromArgb(232,226,216), muted=Color.FromArgb(185,180,170), gold=Color.FromArgb(202,171,125);
        private readonly TextBox tokenBox=new TextBox(), quickText=new TextBox();
        private readonly CheckBox remember=new CheckBox();
        private readonly Label status=new Label(), packStatus=new Label(), quickAttachStatus=new Label();
        private readonly Button connect=new Button(), forget=new Button(), refresh=new Button(), export=new Button(), all=new Button(), publish=new Button(), upload=new Button(), paste=new Button(), quickSend=new Button(), imagePick=new Button(), imageClear=new Button();
        private readonly ComboBox category=new ComboBox(), destination=new ComboBox(), quickDestination=new ComboBox();
        private readonly CheckedListBox channelList=new CheckedListBox();
        private readonly List<Button> navButtons=new List<Button>();
        private Panel activePage;
        private readonly Button settings=new Button(),settingsClose=new Button();
        private readonly Label settingsStatus=new Label();
        private readonly Button diceSettingsButton=new Button();
        private readonly Label diceStatusLabel=new Label();
        private DiceSettings diceConfig=DiceSettings.Load();
        private DiceGateway diceGateway;
        private string diceState="Dados desativados.";
        private int diceGeneration;
        private Form settingsWindow;
        private string sessionToken="";
        private bool rememberSaved,connectionSucceeded;
        private readonly Color green=Color.FromArgb(134,185,146);
        private readonly List<ChannelChoice> channels=new List<ChannelChoice>();
        private readonly HashSet<string> selectedIds=new HashSet<string>();
        private readonly ComboBox manageDestination=new ComboBox();
        private readonly CheckedListBox manageList=new CheckedListBox();
        private readonly Button manageLoad=new Button(),manageMark=new Button(),manageEdit=new Button(),manageDelete=new Button(),manageApply=new Button();
        private readonly Label manageInfo=new Label();
        private string botId,managedChannel;
        private DiscordApi api;
        private object package;
        private Dictionary<string,PreparedImage> packageAssets=new Dictionary<string,PreparedImage>(StringComparer.Ordinal);
        private string quickImage;
        private bool busy, updating, restartRequested;
        private readonly Button checkUpdate=new Button(),rollbackUpdate=new Button();
        private readonly Label updateInfo=new Label();

        public MainWindow()
        {
            Text="Cronista de Etharis — v"+AppSettings.VersionNumber;
            Size=new Size(1120,780); MinimumSize=new Size(960,690); StartPosition=FormStartPosition.CenterScreen;
            BackColor=bg;ForeColor=fg;Font=new Font("Segoe UI",10F);
            var root=new TableLayoutPanel {Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Padding=new Padding(18),BackColor=bg};
            root.RowStyles.Add(new RowStyle(SizeType.Absolute,90));root.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            Controls.Add(root);

            var head=new TableLayoutPanel{Dock=DockStyle.Fill,BackColor=bg,ColumnCount=2,RowCount=1,Margin=new Padding(0,0,0,7)};
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40));
            var brand=new Panel{Dock=DockStyle.Fill,BackColor=bg};
            var title=MakeLabel("CRONISTA DE ETHARIS",new Font("Georgia",21F,FontStyle.Bold),gold);
            title.Location=new Point(0,0);title.Anchor=AnchorStyles.Top|AnchorStyles.Left;
            var desc=MakeLabel("Crônicas de Etharis",Font,muted);desc.Location=new Point(1,43);
            brand.Controls.Add(title);brand.Controls.Add(desc);head.Controls.Add(brand,0,0);
            var right=new Panel{Dock=DockStyle.Fill,BackColor=bg,Margin=new Padding(0)};
            Btn(settings,"Configurações");settings.AutoSize=false;settings.Size=new Size(150,34);settings.Anchor=AnchorStyles.Top|AnchorStyles.Right;
            status.AutoSize=false;status.Dock=DockStyle.Bottom;status.Height=29;status.TextAlign=ContentAlignment.MiddleRight;status.AutoEllipsis=true;status.ForeColor=muted;status.Text="● Desconectado";
            Btn(refresh,"Sincronizar");refresh.AutoSize=false;refresh.Size=new Size(140,34);refresh.Anchor=AnchorStyles.Top|AnchorStyles.Right;
            right.Controls.Add(status);right.Controls.Add(settings);right.Controls.Add(refresh);
            Action layoutHeader=()=>{
                settings.Location=new Point(Math.Max(0,right.ClientSize.Width-settings.Width-2),2);
                refresh.Location=new Point(Math.Max(0,settings.Left-refresh.Width-8),2);
            };
            right.Resize+=(sender,args)=>layoutHeader();layoutHeader();
            head.Controls.Add(right,1,0);root.Controls.Add(head,0,0);

            var body=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=new Padding(0),BackColor=bg};
            body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,218));body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            var navigation=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,Padding=new Padding(9,12,9,9),Margin=new Padding(0,0,12,0),BackColor=Color.FromArgb(30,33,35)};
            body.Controls.Add(navigation,0,0);
            var work=new Panel{Dock=DockStyle.Fill,BackColor=panel,Margin=new Padding(0)};
            body.Controls.Add(work,1,0);root.Controls.Add(body,0,1);

            var names=new[]{"Exportar canais","Publicar compêndio","Publicação rápida","Gerenciar publicações","Atualizações"};
            var pages=new Panel[names.Length];var contents=new Panel[names.Length];
            for(int i=0;i<names.Length;i++){
                var frame=new Panel{Dock=DockStyle.Fill,Visible=false,BackColor=panel};
                var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Padding=new Padding(12,8,12,6),BackColor=panel};
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute,43));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
                var heading=MakeLabel(names[i],new Font("Georgia",15F,FontStyle.Bold),gold);heading.Dock=DockStyle.Fill;
                layout.Controls.Add(heading,0,0);
                var content=new Panel{Dock=DockStyle.Fill,BackColor=panel,Margin=new Padding(0)};
                layout.Controls.Add(content,0,1);frame.Controls.Add(layout);work.Controls.Add(frame);
                pages[i]=frame;contents[i]=content;
                var button=new Button{Text=names[i],Width=179,Height=46,TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(12,0,0,0),Margin=new Padding(0,0,0,5),FlatStyle=FlatStyle.Flat,BackColor=Color.FromArgb(30,33,35),ForeColor=muted,Cursor=Cursors.Hand};
                button.FlatAppearance.BorderSize=0;button.FlatAppearance.MouseOverBackColor=Color.FromArgb(44,46,47);button.FlatAppearance.MouseDownBackColor=Color.FromArgb(50,48,43);
                var page=frame;var item=button;
                button.Click+=(s,e)=>SelectPage(page,item);
                navigation.Controls.Add(button);navButtons.Add(button);
            }
            BuildExport(contents[0]);BuildPublish(contents[1]);BuildQuick(contents[2]);BuildManage(contents[3]);BuildUpdate(contents[4]);
            SelectPage(pages[0],navButtons[0]);

            tokenBox.Dock=DockStyle.Fill;tokenBox.UseSystemPasswordChar=true;Style(tokenBox);
            Btn(connect,"Conectar");Primary(connect);Btn(forget,"Esquecer token");Btn(settingsClose,"Fechar");
            Btn(diceSettingsButton,"Rolagens automáticas…");
            diceStatusLabel.Dock=DockStyle.Fill;diceStatusLabel.TextAlign=ContentAlignment.MiddleLeft;diceStatusLabel.AutoEllipsis=true;diceStatusLabel.ForeColor=muted;diceStatusLabel.Text=diceState;
            diceSettingsButton.Click+=(s,e)=>OpenDiceSettings();
            remember.Text="Lembrar token neste Windows (proteção DPAPI)";remember.ForeColor=fg;remember.AutoSize=true;
            settingsStatus.ForeColor=muted;settingsStatus.AutoSize=false;settingsStatus.Dock=DockStyle.Fill;settingsStatus.Text="Desconectado";
            settings.Click+=(s,e)=>OpenSettings();
            connect.Click+=async (s,e)=>{await Run(ConnectAsync);if(connectionSucceeded&&settingsWindow!=null){settingsWindow.DialogResult=DialogResult.OK;}};
            forget.Click+=(s,e)=>ForgetConnection();
            settingsClose.Click+=(s,e)=>{if(!busy&&settingsWindow!=null){settingsWindow.DialogResult=DialogResult.Cancel;}};
            refresh.Click+=async (s,e)=>await Run(SyncAsync);
            export.Click+=async (s,e)=>await Run(ExportAsync);
            publish.Click+=async (s,e)=>await Run(PublishAsync);
            quickSend.Click+=async (s,e)=>await Run(QuickAsync);
            FormClosing+=(s,e)=>{if(busy){e.Cancel=true;MessageBox.Show("Aguarde a operação terminar antes de fechar.","Cronista");}};
            FormClosed+=(s,e)=>{StopDice();if(api!=null)api.Dispose();tokenBox.Dispose();remember.Dispose();connect.Dispose();forget.Dispose();settingsClose.Dispose();settingsStatus.Dispose();diceSettingsButton.Dispose();diceStatusLabel.Dispose();};
            sessionToken=LocalVault.Load();rememberSaved=!String.IsNullOrWhiteSpace(sessionToken);
            tokenBox.Text=sessionToken;remember.Checked=rememberSaved;
            Shown+=async (s,e)=>{
                if(rememberSaved){await Run(ConnectAsync);if(!connectionSucceeded)OpenSettings();}
                else OpenSettings();
            };
            UpdateActions();Log("Pronto. Conecte o bot Cronista de Etharis para selecionar canais.");
        }

        private void SelectPage(Panel page,Button selected)
        {
            if(activePage!=null)activePage.Hide();
            activePage=page;page.Show();page.BringToFront();
            foreach(var b in navButtons){
                bool active=Object.ReferenceEquals(b,selected);
                b.BackColor=active?Color.FromArgb(68,58,44):Color.FromArgb(30,33,35);
                b.ForeColor=active?gold:muted;
            }
        }
        private IWin32Window DialogOwner(){return settingsWindow==null?(IWin32Window)this:settingsWindow;}
        private void SetConnectionStatus(string message,Color color)
        {
            status.Text=message;status.ForeColor=color;settingsStatus.Text=message;settingsStatus.ForeColor=color;
        }
        private void OpenSettings()
        {
            if(busy||settingsWindow!=null)return;
            tokenBox.Text=sessionToken??"";remember.Checked=rememberSaved;
            var dialog=new Form{Text="Configurações — conexão do Discord",ClientSize=new Size(620,340),MinimumSize=new Size(620,375),StartPosition=FormStartPosition.CenterParent,BackColor=bg,ForeColor=fg,Font=Font,FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,ShowInTaskbar=false};
            settingsWindow=dialog;
            var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=7,Padding=new Padding(20),BackColor=bg};
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,36));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,29));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,36));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,36));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,32));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute,45));
            layout.Controls.Add(MakeLabel("Conexão do Discord",new Font("Georgia",15F,FontStyle.Bold),gold),0,0);
            layout.Controls.Add(MakeLabel("Token do bot — não compartilhe",Font,muted),0,1);
            layout.Controls.Add(tokenBox,0,2);layout.Controls.Add(remember,0,3);layout.Controls.Add(settingsStatus,0,4);
            var diceBar=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,BackColor=bg,Padding=new Padding(0,8,0,8)};
            diceBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,205));diceBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            diceSettingsButton.Dock=DockStyle.Fill;diceBar.Controls.Add(diceSettingsButton,0,0);diceBar.Controls.Add(diceStatusLabel,1,0);layout.Controls.Add(diceBar,0,5);
            var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.LeftToRight,BackColor=bg,WrapContents=false};
            buttons.Controls.Add(connect);buttons.Controls.Add(forget);buttons.Controls.Add(settingsClose);layout.Controls.Add(buttons,0,6);
            dialog.Controls.Add(layout);dialog.AcceptButton=connect;dialog.CancelButton=settingsClose;
            dialog.FormClosing+=(s,e)=>{if(busy)e.Cancel=true;};
            try{dialog.ShowDialog(this);}
            finally{
                // These controls are reused when the settings window is opened again.
                foreach(Control control in new Control[]{tokenBox,remember,settingsStatus,connect,forget,settingsClose,diceSettingsButton,diceStatusLabel})
                    if(control.Parent!=null)control.Parent.Controls.Remove(control);
                settingsWindow=null;dialog.Dispose();
                tokenBox.Text=sessionToken??"";remember.Checked=rememberSaved;
            }
        }

        private void SetDiceState(string text){
            diceState=text;
            diceStatusLabel.Text=text;diceStatusLabel.ForeColor=text.StartsWith("Dados online",StringComparison.Ordinal)?green:muted;
            Log(text);
        }
        private void StopDice(){
            diceGeneration++;
            var previous=diceGateway;diceGateway=null;
            if(previous!=null)previous.Dispose();
            SetDiceState("Dados desativados.");
        }
        private void StartDice(){
            StopDice();
            if(!diceConfig.Enabled||!connectionSucceeded||String.IsNullOrEmpty(sessionToken))return;
            var selected=channels.Where(c=>c.Type==0&&diceConfig.Channels.Contains(c.Id)).Select(c=>c.Id).ToArray();
            if(selected.Length==0){SetDiceState("Selecione ao menos um canal de texto.");return;}
            int generation=diceGeneration;
            try{
                var listener=new DiceGateway(sessionToken,AppSettings.Guild,selected,message=>{
                    try{
                        if(IsDisposed||!IsHandleCreated)return;
                        BeginInvoke((MethodInvoker)delegate{
                            if(!IsDisposed&&generation==diceGeneration)SetDiceState(message);
                        });
                    }catch(InvalidOperationException){}
                });
                diceGateway=listener;SetDiceState("Conectando dados ao Discord…");listener.Start();
            }catch(Exception){SetDiceState("Dados indisponíveis. Confira as configurações.");}
        }
        private void OpenDiceSettings(){
            if(busy||api==null||!connectionSucceeded)return;
            using(var dialog=new Form{Text="Rolagens automáticas",ClientSize=new Size(615,485),MinimumSize=new Size(570,420),
                StartPosition=FormStartPosition.CenterParent,BackColor=bg,ForeColor=fg,Font=Font,MinimizeBox=false,MaximizeBox=false,ShowInTaskbar=false}){
                var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=5,Padding=new Padding(16),BackColor=bg};
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute,40));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,64));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,44));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,48));
                var title=MakeLabel("Rolagens automáticas",new Font("Georgia",16F,FontStyle.Bold),gold);layout.Controls.Add(title,0,0);
                var info=MakeLabel("Digite 1d20+5, 2d6 ou 1d20+5 vantagem diretamente no Discord.\nO Cronista responde somente nos canais marcados e enquanto estiver aberto.",Font,muted);
                info.AutoSize=false;info.Dock=DockStyle.Fill;layout.Controls.Add(info,0,1);
                var on=new CheckBox{Text="Ativar o Cronista como bot de dados",Checked=diceConfig.Enabled,ForeColor=fg,AutoSize=true};
                var select=new CheckedListBox{Dock=DockStyle.Fill,CheckOnClick=true};StyleList(select);
                foreach(var c in channels.Where(c=>c.Type==0))select.Items.Add(c,diceConfig.Channels.Contains(c.Id));
                select.Enabled=on.Checked;on.CheckedChanged+=(s,e)=>select.Enabled=on.Checked;
                layout.Controls.Add(on,0,2);layout.Controls.Add(select,0,3);
                var bar=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,BackColor=bg,WrapContents=false};
                var save=new Button();Btn(save,"Salvar");Primary(save);
                var cancel=new Button();Btn(cancel,"Cancelar");cancel.DialogResult=DialogResult.Cancel;
                bar.Controls.Add(save);bar.Controls.Add(cancel);layout.Controls.Add(bar,0,4);dialog.Controls.Add(layout);dialog.CancelButton=cancel;
                save.Click+=(s,e)=>{
                    var next=new DiceSettings{Enabled=on.Checked};
                    foreach(var c in select.CheckedItems.Cast<ChannelChoice>())next.Channels.Add(c.Id);
                    if(next.Enabled&&next.Channels.Count==0){MessageBox.Show(dialog,"Marque ao menos um canal de texto para receber rolagens.","Cronista");return;}
                    try{next.Save();diceConfig=next;StartDice();dialog.DialogResult=DialogResult.OK;}
                    catch(Exception){MessageBox.Show(dialog,"Não foi possível salvar as configurações de dados.","Cronista",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
                };
                dialog.ShowDialog(DialogOwner());
            }
        }

        private void ForgetConnection()
        {
            if(busy)return;
            if(MessageBox.Show(DialogOwner(),"Esquecer o token armazenado e desconectar o Cronista?","Cronista",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
            try{
                StopDice();LocalVault.Forget();sessionToken="";rememberSaved=false;tokenBox.Clear();remember.Checked=false;
                if(api!=null){api.Dispose();api=null;}botId=null;channels.Clear();Populate();connectionSucceeded=false;
                SetConnectionStatus("● Desconectado",muted);UpdateActions();Log("Token removido deste computador.");
            }catch(Exception ex){MessageBox.Show(DialogOwner(),ex.Message,"Cronista",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        }

        private Label MakeLabel(string text,Font font,Color color){return new Label{Text=text,Font=font,ForeColor=color,AutoSize=true,Margin=new Padding(4)};}
        private void Style(TextBox b){b.BackColor=bg;b.ForeColor=fg;b.BorderStyle=BorderStyle.FixedSingle;}
        private void StyleList(ListControl c){c.BackColor=bg;c.ForeColor=fg;}
        private void Btn(Button b,string text){b.Text=text;b.AutoSize=true;b.MinimumSize=new Size(100,32);b.FlatStyle=FlatStyle.Flat;b.FlatAppearance.BorderColor=Color.FromArgb(89,85,77);b.FlatAppearance.MouseOverBackColor=Color.FromArgb(60,59,55);b.FlatAppearance.MouseDownBackColor=Color.FromArgb(69,61,48);b.BackColor=Color.FromArgb(44,46,47);b.ForeColor=fg;b.Cursor=Cursors.Hand;b.Margin=new Padding(3);}
        private void Primary(Button b){b.BackColor=Color.FromArgb(125,98,61);b.FlatAppearance.BorderColor=gold;b.FlatAppearance.MouseOverBackColor=Color.FromArgb(151,119,74);b.FlatAppearance.MouseDownBackColor=Color.FromArgb(110,86,53);b.ForeColor=Color.White;}
        private FlowLayoutPanel Bar(){return new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,BackColor=panel,Padding=new Padding(4,2,4,2),WrapContents=true};}
        private TableLayoutPanel TabLayout(Panel tab,int rows)
        {
            var t=new TableLayoutPanel{Dock=DockStyle.Fill,RowCount=rows,ColumnCount=1,Padding=new Padding(0),BackColor=panel};
            tab.Controls.Add(t);return t;
        }
        private void BuildExport(Panel tab)
        {
            var t=TabLayout(tab,4);
            t.RowStyles.Add(new RowStyle(SizeType.Absolute,42));t.RowStyles.Add(new RowStyle(SizeType.Absolute,50));t.RowStyles.Add(new RowStyle(SizeType.Percent,100));t.RowStyles.Add(new RowStyle(SizeType.Absolute,48));
            t.Controls.Add(MakeLabel("Selecione os canais e exporte tudo para um único arquivo Markdown.",Font,fg),0,0);
            var bar=Bar(); category.DropDownStyle=ComboBoxStyle.DropDownList;category.Width=218;StyleList(category);
            Btn(all,"Marcar visíveis");
            bar.Controls.Add(MakeLabel("Categoria:",Font,fg));bar.Controls.Add(category);bar.Controls.Add(all);t.Controls.Add(bar,0,1);
            channelList.Dock=DockStyle.Fill;channelList.CheckOnClick=true;StyleList(channelList);t.Controls.Add(channelList,0,2);
            var bottom=Bar();Btn(export,"Exportar selecionados");Primary(export);bottom.Controls.Add(export);t.Controls.Add(bottom,0,3);
            category.SelectedIndexChanged+=(s,e)=>{if(!updating) FilterChannels();};
            all.Click+=(s,e)=>{bool mark=channelList.CheckedItems.Count!=channelList.Items.Count;for(int i=0;i<channelList.Items.Count;i++)channelList.SetItemChecked(i,mark);};
            channelList.ItemCheck+=(s,e)=>{if(updating)return;var c=channelList.Items[e.Index] as ChannelChoice;if(c!=null){if(e.NewValue==CheckState.Checked)selectedIds.Add(c.Id);else selectedIds.Remove(c.Id);}};
        }
        private void BuildPublish(Panel tab)
        {
            var t=TabLayout(tab,5);
            t.RowStyles.Add(new RowStyle(SizeType.Absolute,52));t.RowStyles.Add(new RowStyle(SizeType.Absolute,50));t.RowStyles.Add(new RowStyle(SizeType.Absolute,65));t.RowStyles.Add(new RowStyle(SizeType.Percent,100));t.RowStyles.Add(new RowStyle(SizeType.Absolute,48));
            var info=MakeLabel("Importe capítulos e imagens em um único pacote.\nPara publicar, use um canal vazio; para editar, abra Gerenciar publicações.",Font,fg);info.AutoSize=false;info.Dock=DockStyle.Fill;t.Controls.Add(info,0,0);
            var choose=Bar();Btn(upload,"Abrir pacote JSON");Btn(paste,"Colar pacote");choose.Controls.Add(upload);choose.Controls.Add(paste);t.Controls.Add(choose,0,1);
            packStatus.Text="Nenhum pacote selecionado.";packStatus.ForeColor=gold;packStatus.Dock=DockStyle.Fill;packStatus.Padding=new Padding(5);t.Controls.Add(packStatus,0,2);
            var dest=Bar();dest.Controls.Add(MakeLabel("Destino:",Font,fg));destination.DropDownStyle=ComboBoxStyle.DropDownList;destination.Width=380;StyleList(destination);dest.Controls.Add(destination);t.Controls.Add(dest,0,3);
            var bottom=Bar();Btn(publish,"Verificar e publicar");Primary(publish);bottom.Controls.Add(publish);t.Controls.Add(bottom,0,4);
            upload.Click+=(s,e)=>{try{using(var dlg=new OpenFileDialog{Filter="Pacotes Etharis (*.json)|*.json",InitialDirectory=LocalVault.Dir})if(dlg.ShowDialog()==DialogResult.OK)LoadPackageFile(dlg.FileName);}catch(Exception ex){PackageError(ex);}};
            paste.Click+=(s,e)=>{try{if(!Clipboard.ContainsText())throw new InvalidOperationException("A área de transferência não contém texto.");LoadPackage(Clipboard.GetText());}catch(Exception ex){PackageError(ex);}};
        }
        private void BuildQuick(Panel tab)
        {
            var t=TabLayout(tab,5);
            t.RowStyles.Add(new RowStyle(SizeType.Absolute,42));t.RowStyles.Add(new RowStyle(SizeType.Absolute,46));t.RowStyles.Add(new RowStyle(SizeType.Percent,100));t.RowStyles.Add(new RowStyle(SizeType.Absolute,48));t.RowStyles.Add(new RowStyle(SizeType.Absolute,48));
            var info=MakeLabel("Cole a mensagem preparada pelo ChatGPT. Até 2.000 caracteres por envio.",Font,fg);info.AutoSize=false;info.Dock=DockStyle.Fill;t.Controls.Add(info,0,0);
            var dest=Bar();dest.Controls.Add(MakeLabel("Destino:",Font,fg));quickDestination.DropDownStyle=ComboBoxStyle.DropDownList;quickDestination.Width=380;StyleList(quickDestination);dest.Controls.Add(quickDestination);t.Controls.Add(dest,0,1);
            quickText.Multiline=true;quickText.ScrollBars=ScrollBars.Vertical;quickText.Dock=DockStyle.Fill;Style(quickText);t.Controls.Add(quickText,0,2);
            var img=Bar();Btn(imagePick,"Anexar imagem");Btn(imageClear,"Remover");quickAttachStatus.AutoSize=true;quickAttachStatus.ForeColor=muted;quickAttachStatus.Text="Sem anexo";img.Controls.Add(imagePick);img.Controls.Add(imageClear);img.Controls.Add(quickAttachStatus);t.Controls.Add(img,0,3);
            var bottom=Bar();Btn(quickSend,"Publicar mensagem");Primary(quickSend);bottom.Controls.Add(quickSend);t.Controls.Add(bottom,0,4);
            imagePick.Click+=(s,e)=>{using(var dlg=new OpenFileDialog{Filter="Imagens (*.png;*.jpg;*.jpeg;*.webp;*.gif)|*.png;*.jpg;*.jpeg;*.webp;*.gif"})if(dlg.ShowDialog()==DialogResult.OK){quickImage=dlg.FileName;quickAttachStatus.Text=Path.GetFileName(quickImage);}};
            imageClear.Click+=(s,e)=>{quickImage=null;quickAttachStatus.Text="Sem anexo";};
        }

        private void Log(string line)
        {
            // Keep troubleshooting information local, without occupying the workspace.
            try{
                string safe=(line??"").Replace("\r","").Replace("\n"," ");
                if(!String.IsNullOrEmpty(tokenBox.Text))safe=safe.Replace(tokenBox.Text,"[TOKEN OCULTO]");
                if(!String.IsNullOrEmpty(sessionToken))safe=safe.Replace(sessionToken,"[TOKEN OCULTO]");
                Directory.CreateDirectory(LocalVault.Dir);
                string path=Path.Combine(LocalVault.Dir,"activity.log");
                if(File.Exists(path)&&new FileInfo(path).Length>1024L*1024L){
                    string previous=Path.Combine(LocalVault.Dir,"activity.previous.log");
                    if(File.Exists(previous))File.Delete(previous);
                    File.Move(path,previous);
                }
                File.AppendAllText(path,DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")+"  "+safe+Environment.NewLine,new UTF8Encoding(false));
            }catch{}
        }
        private void PackageError(Exception ex)
        {
            string message=ex.Message;
            if(!String.IsNullOrEmpty(sessionToken))message=message.Replace(sessionToken,"[TOKEN OCULTO]");
            Log("Pacote recusado: "+message);
            MessageBox.Show(this,message,"Não foi possível abrir o pacote",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
        private async Task Run(Func<Task> work)
        {
            if(busy)return;busy=true;UseWaitCursor=true;UpdateActions();
            try{await work();}
            catch(Exception ex){string m=ex.Message;if(!String.IsNullOrEmpty(tokenBox.Text))m=m.Replace(tokenBox.Text,"[TOKEN OCULTO]");if(!String.IsNullOrEmpty(sessionToken))m=m.Replace(sessionToken,"[TOKEN OCULTO]");Log("ERRO: "+m);MessageBox.Show(DialogOwner(),m,"Cronista",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
            finally{busy=false;UseWaitCursor=false;if(restartRequested)Close();else UpdateActions();}
        }
        private void UpdateActions()
        {
            bool ready=api!=null&&!busy;
            connect.Enabled=!busy;forget.Enabled=!busy;tokenBox.Enabled=!busy;remember.Enabled=!busy;settings.Enabled=!busy;settingsClose.Enabled=!busy;
            refresh.Enabled=ready;export.Enabled=ready;all.Enabled=ready;category.Enabled=ready;channelList.Enabled=ready;diceSettingsButton.Enabled=ready&&connectionSucceeded;
            upload.Enabled=!busy;paste.Enabled=!busy;publish.Enabled=ready&&package!=null;destination.Enabled=ready;
            quickDestination.Enabled=ready;quickText.Enabled=!busy;quickSend.Enabled=ready;imagePick.Enabled=!busy;imageClear.Enabled=!busy;
            bool loaded=ready&&managedChannel!=null;
            manageDestination.Enabled=ready;manageLoad.Enabled=ready;manageList.Enabled=loaded;
            manageMark.Enabled=loaded;manageEdit.Enabled=loaded;manageDelete.Enabled=loaded;manageApply.Enabled=ready&&(manageDestination.SelectedItem is ChannelChoice);
            checkUpdate.Enabled=!busy;rollbackUpdate.Enabled=!busy&&Updater.Previous()!=null;
        }
        private async Task ConnectAsync()
        {
            connectionSucceeded=false;string secret=tokenBox.Text.Trim();
            if(!Regex.IsMatch(secret,@"^[A-Za-z0-9_-]{15,}\.[A-Za-z0-9_-]{3,}\.[A-Za-z0-9_-]{15,}$")||secret.Length>300)throw new InvalidOperationException("Cole o token do bot no campo protegido.");
            StopDice();if(api!=null){api.Dispose();api=null;}botId=null;channels.Clear();Populate();SetConnectionStatus("● Conectando...",gold);
            var candidate=new DiscordApi(secret);
            try{
                object bot=await candidate.GetAsync("/users/@me");
                if(!String.Equals(DiscordApi.Str(bot,"bot"),"True",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("A credencial não pertence a um bot.");
                object server=await candidate.GetAsync("/guilds/"+DiscordApi.Guild);
                botId=DiscordApi.Str(bot,"id");if(!DiscordApi.IsId(botId))throw new InvalidOperationException("ID do bot não confirmado.");api=candidate;candidate=null;
                sessionToken=secret;
                if(remember.Checked){LocalVault.Save(secret);rememberSaved=true;Log("Token protegido pela conta do Windows e lembrado neste computador.");}
                else {LocalVault.Forget();rememberSaved=false;}
                await LoadChannels();
                SetConnectionStatus("● Conectado • "+DiscordApi.Str(server,"name"),green);
                connectionSucceeded=true;Log("Conexão confirmada: "+DiscordApi.Str(bot,"username")+".");StartDice();
            }catch{SetConnectionStatus(api==null?"● Desconectado":"● Conexão incompleta",api==null?muted:gold);throw;}
            finally{if(candidate!=null)candidate.Dispose();}
        }
        private async Task LoadChannels()
        {
            if(api==null)throw new InvalidOperationException("Conecte o bot primeiro.");
            var raw=DiscordApi.Arr(await api.GetAsync("/guilds/"+DiscordApi.Guild+"/channels"));
            var cats=raw.Where(x=>DiscordApi.Int(x,"type")==4).ToDictionary(x=>DiscordApi.Str(x,"id"),x=>DiscordApi.Str(x,"name"));
            channels.Clear();
            foreach(var row in raw.Where(x=>DiscordApi.Int(x,"type")==0||DiscordApi.Int(x,"type")==5))
            {
                string cat; if(!cats.TryGetValue(DiscordApi.Str(row,"parent_id"),out cat))cat="Sem categoria";
                channels.Add(new ChannelChoice{Id=DiscordApi.Str(row,"id"),Name=DiscordApi.Str(row,"name"),Category=cat,Position=DiscordApi.Int(row,"position"),Type=DiscordApi.Int(row,"type")});
            }
            channels.Sort((a,b)=>{int c=StringComparer.CurrentCultureIgnoreCase.Compare(a.Category,b.Category);return c!=0?c:a.Position.CompareTo(b.Position);});
            Populate();Log(channels.Count+" canais de texto identificados; o Discord valida o acesso ao usar cada canal.");
        }
        private static string SelectedChannelId(ComboBox combo)
        {
            var choice=combo.SelectedItem as ChannelChoice;
            return choice==null?null:choice.Id;
        }
        private static void RestoreChannel(ComboBox combo,string id)
        {
            combo.SelectedIndex=-1;
            if(id==null)return;
            for(int i=0;i<combo.Items.Count;i++){
                var choice=combo.Items[i] as ChannelChoice;
                if(choice!=null&&choice.Id==id){combo.SelectedIndex=i;break;}
            }
        }
        private void Populate()
        {
            string previousCategory=Convert.ToString(category.SelectedItem);
            string previousDestination=SelectedChannelId(destination),previousQuick=SelectedChannelId(quickDestination),previousManage=SelectedChannelId(manageDestination);
            updating=true;try{
                category.Items.Clear();category.Items.Add("Todas as categorias");
                foreach(string c in channels.Select(x=>x.Category).Distinct())category.Items.Add(c);
                int previousIndex=String.IsNullOrEmpty(previousCategory)?-1:category.Items.IndexOf(previousCategory);
                category.SelectedIndex=previousIndex<0?0:previousIndex;
                destination.Items.Clear();quickDestination.Items.Clear();manageDestination.Items.Clear();
                foreach(var c in channels){destination.Items.Add(c);quickDestination.Items.Add(c);manageDestination.Items.Add(c);}
                RestoreChannel(destination,previousDestination);RestoreChannel(quickDestination,previousQuick);RestoreChannel(manageDestination,previousManage);
                selectedIds.IntersectWith(channels.Select(x=>x.Id));
                ClearManaged();FilterChannels();
            }finally{updating=false;}
        }
        private async Task SyncAsync()
        {
            string loadedChannel=managedChannel;
            var marked=manageList.CheckedItems.Cast<ManagedMessage>().ToDictionary(x=>x.Id);
            var focused=manageList.SelectedItem as ManagedMessage;
            string focusedId=focused==null?null:focused.Id;
            refresh.Text="Sincronizando...";
            try{
                await LoadChannels();
                if(loadedChannel!=null&&SelectedChannelId(manageDestination)==loadedChannel){
                    await LoadManaged();
                    for(int i=0;i<manageList.Items.Count;i++){
                        var current=(ManagedMessage)manageList.Items[i];
                        ManagedMessage previous;
                        // Do not leave an externally edited message marked for a destructive action.
                        if(marked.TryGetValue(current.Id,out previous)&&SameText(current.Content,previous.Content)&&current.Pinned==previous.Pinned&&
                            DiscordApi.Str(current.Raw,"edited_timestamp")==DiscordApi.Str(previous.Raw,"edited_timestamp")&&
                            DiscordApi.Arr(DiscordApi.Get(current.Raw,"attachments")).Select(x=>DiscordApi.Str(x,"id")).SequenceEqual(DiscordApi.Arr(DiscordApi.Get(previous.Raw,"attachments")).Select(x=>DiscordApi.Str(x,"id"))))
                            manageList.SetItemChecked(i,true);
                        if(current.Id==focusedId)manageList.SelectedIndex=i;
                    }
                }
                status.Text="● Conectado • Sincronizado às "+DateTime.Now.ToString("HH:mm");status.ForeColor=green;
                Log("Sincronização com o Discord concluída.");
            }finally{refresh.Text="Sincronizar";}
        }
        private void FilterChannels()
        {
            bool old=updating;updating=true;
            try{channelList.Items.Clear();string filter=Convert.ToString(category.SelectedItem);
                foreach(var c in channels.Where(x=>filter=="Todas as categorias"||String.IsNullOrEmpty(filter)||x.Category==filter))
                    channelList.Items.Add(c,selectedIds.Contains(c.Id));
            }finally{updating=old;}
        }
        private static string Link(string channel,string message){return "https://discord.com/channels/"+DiscordApi.Guild+"/"+channel+"/"+message;}
        private async Task ExportAsync()
        {
            var chosen=channels.Where(x=>selectedIds.Contains(x.Id)).ToList();
            if(chosen.Count==0)throw new InvalidOperationException("Marque pelo menos um canal para exportar.");
            string path;
            using(var save=new SaveFileDialog{Filter="Arquivo Markdown (*.md)|*.md",FileName="Etharis-Exportacao-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".md",InitialDirectory=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)}){if(save.ShowDialog()!=DialogResult.OK)return;path=save.FileName;}
            var output=new StringBuilder("# Exportação — Crônicas de Etharis\n\n");
            int completed=0;
            foreach(var c in chosen)
            {
                try{
                    Log("Exportando #"+c.Name+"...");
                    var messages=new List<object>();string before=null;
                    while(true)
                    {
                        string route="/channels/"+c.Id+"/messages?limit=100"+(before==null?"":"&before="+before);
                        var page=DiscordApi.Arr(await api.GetAsync(route));
                        messages.AddRange(page);
                        if(page.Count<100)break;
                        string next=DiscordApi.Str(page[page.Count-1],"id");
                        if(!DiscordApi.IsId(next)||next==before)throw new InvalidOperationException("A paginação não avançou.");
                        before=next;await Task.Delay(350);
                    }
                    var sorted=messages.OrderBy(m=>UInt64.Parse(DiscordApi.Str(m,"id"),CultureInfo.InvariantCulture)).ToList();
                    output.AppendLine("# Canal: "+c.Name).AppendLine("https://discord.com/channels/"+DiscordApi.Guild+"/"+c.Id).AppendLine("Categoria: "+c.Category).AppendLine("Mensagens exportadas: "+sorted.Count).AppendLine();
                    int idx=0;
                    foreach(var m in sorted)
                    {
                        object author=DiscordApi.Get(m,"author");
                        string name=DiscordApi.Str(author,"global_name");if(String.IsNullOrEmpty(name))name=DiscordApi.Str(author,"username");
                        output.AppendLine("<!-- Mensagem "+(++idx)+" | Autor: "+name+" | "+DiscordApi.Str(m,"timestamp")+" -->");
                        output.AppendLine("Origem: "+Link(c.Id,DiscordApi.Str(m,"id"))).AppendLine();
                        output.AppendLine(DiscordApi.Str(m,"content"));
                        foreach(var image in DiscordApi.Arr(DiscordApi.Get(m,"attachments")))output.AppendLine("[Anexo original: "+DiscordApi.Str(image,"filename")+"]");
                        if(DiscordApi.Arr(DiscordApi.Get(m,"embeds")).Count>0)output.AppendLine("[Mensagem contém embed; mantido no Discord.]");
                        output.AppendLine().AppendLine("---").AppendLine();
                    }
                    completed++;Log("Exportado: "+sorted.Count+" mensagens.");
                }catch(Exception ex){Log("Não exportado #"+c.Name+": "+ex.Message);if(ex.Message.Contains("40333"))break;}
            }
            if(completed==0)throw new InvalidOperationException("Nenhum canal foi exportado.");
            File.WriteAllText(path,output.ToString(),new UTF8Encoding(false));
            Log("Salvo: "+path);MessageBox.Show(completed+" de "+chosen.Count+" canais exportados. Envie o arquivo .md ao ChatGPT.","Exportação concluída");
        }
        private const int MaxPackageCharacters=64*1024*1024;
        private const long MaxEmbeddedBytes=40L*1024*1024;
        private const long MaxSingleImageBytes=24L*1024*1024;
        private static string ReadPackageFile(string path)
        {
            var info=new FileInfo(path);
            if(info.Length>64L*1024*1024)throw new InvalidOperationException("O arquivo excede 64 MB. Divida-o em pacotes menores.");
            return File.ReadAllText(path,Encoding.UTF8);
        }
        private void LoadPackageFile(string path)
        {
            LoadPackage(ReadPackageFile(path));
        }
        private static string HashImage(byte[] bytes)
        {
            using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","").ToLowerInvariant();
        }
        private static bool ImageSignature(byte[] bytes,string mime)
        {
            if(bytes==null||bytes.Length<12)return false;
            if(mime=="image/png")return bytes[0]==137&&bytes[1]==80&&bytes[2]==78&&bytes[3]==71&&bytes[4]==13&&bytes[5]==10&&bytes[6]==26&&bytes[7]==10;
            if(mime=="image/jpeg")return bytes[0]==255&&bytes[1]==216&&bytes[2]==255;
            if(mime=="image/webp")return Encoding.ASCII.GetString(bytes,0,4)=="RIFF"&&Encoding.ASCII.GetString(bytes,8,4)=="WEBP";
            if(mime=="image/gif"){string header=Encoding.ASCII.GetString(bytes,0,6);return header=="GIF87a"||header=="GIF89a";}
            return false;
        }
        private static Dictionary<string,PreparedImage> ReadEmbeddedAssets(object parsed)
        {
            var result=new Dictionary<string,PreparedImage>(StringComparer.Ordinal);
            var assets=DiscordApi.Arr(DiscordApi.Get(parsed,"assets"));
            if(assets.Count>100)throw new InvalidOperationException("Um pacote aceita até 100 imagens incorporadas.");
            long total=0;
            foreach(var asset in assets)
            {
                string id=DiscordApi.Str(asset,"id"),name=DiscordApi.Str(asset,"filename");
                if(!Regex.IsMatch(id,@"\A[A-Za-z0-9_-]{1,64}\z")||result.ContainsKey(id))throw new InvalidOperationException("Identificador de imagem inválido ou repetido.");
                if(!Regex.IsMatch(name,@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,119}\.(png|jpe?g|webp|gif)\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)||Path.GetFileName(name)!=name)
                    throw new InvalidOperationException("Nome de arquivo de imagem incorporada inválido.");
                string encoded=DiscordApi.Str(asset,"base64"),sum=DiscordApi.Str(asset,"sha256").ToLowerInvariant();
                if(String.IsNullOrEmpty(encoded)||encoded.Length>(MaxSingleImageBytes*4/3+8)||!Regex.IsMatch(sum,@"\A[a-f0-9]{64}\z"))
                    throw new InvalidOperationException("Dados ou hash da imagem incorporada inválidos: "+name);
                byte[] data;
                try{data=Convert.FromBase64String(encoded);}
                catch(FormatException){throw new InvalidOperationException("Imagem incorporada com codificação inválida: "+name);}
                total+=data.LongLength;
                if(data.LongLength<=0||data.LongLength>MaxSingleImageBytes||total>MaxEmbeddedBytes)throw new InvalidOperationException("O pacote excede o limite de 24 MB por arquivo ou 40 MB de imagens incorporadas.");
                string mime=Mime(name);
                if(!ImageSignature(data,mime)||HashImage(data)!=sum)throw new InvalidOperationException("A integridade ou o formato da imagem incorporada não confere: "+name);
                result.Add(id,new PreparedImage{Name=name,Mime=mime,Bytes=data});
            }
            return result;
        }
        private static PreparedImage FindEmbedded(Dictionary<string,PreparedImage> assets,object reference)
        {
            string id=DiscordApi.Str(reference,"asset_id");
            if(String.IsNullOrEmpty(id))return null;
            PreparedImage img;
            if(!assets.TryGetValue(id,out img)||img.Name!=DiscordApi.Str(reference,"filename")||!String.IsNullOrEmpty(DiscordApi.Str(reference,"source_message_id")))
                throw new InvalidOperationException("A referência de imagem incorporada não corresponde a um arquivo no pacote.");
            return img;
        }
        private async Task<PreparedImage> PreparePackageImage(string source,object reference)
        {
            var embedded=FindEmbedded(packageAssets,reference);
            if(embedded!=null){Log("Imagem incorporada conferida: "+embedded.Name);return embedded;}
            return await PrepareOriginal(source,reference);
        }
        // A atualização por pacote é exclusivamente textual: os anexos publicados
        // conservam seus IDs e bytes. O CDN pode mudar a representação de uma imagem;
        // uma diferença de tamanho/hash não é motivo para bloquear a edição do texto.
        // Continuamos recusando mudanças na estrutura, no nome ou na ordem dos anexos.
        private bool InspectPreservedImage(object message,object reference,string chapter,Dictionary<string,PreparedImage> assets)
        {
            var attachments=DiscordApi.Arr(DiscordApi.Get(message,"attachments"));
            string expected=DiscordApi.Str(reference,"filename");
            if(attachments.Count!=1||!String.IsNullOrWhiteSpace(DiscordApi.Str(message,"content"))||
                !DiscordApi.IsId(DiscordApi.Str(attachments[0],"id"))||DiscordApi.Str(attachments[0],"filename")!=expected)
                throw new InvalidOperationException("Imagem ausente, diferente ou fora de posição em "+chapter+". A atualização preserva os anexos e exige a mesma estrutura.");
            var embedded=FindEmbedded(assets,reference);
            if(embedded==null)return false;
            long size;
            bool different=!Int64.TryParse(DiscordApi.Str(attachments[0],"size"),out size)||size!=embedded.Bytes.LongLength;
            if(different)Log("Anexo atual preservado: "+expected+" (tamanho difere do pacote; somente texto será editado).");
            return different;
        }

        private static object ParsePackage(string raw,out Dictionary<string,PreparedImage> assets,out string description)
        {
            if(raw==null||raw.Length>MaxPackageCharacters)throw new InvalidOperationException("Pacote acima do limite de 64 MB.");
            raw=raw.Trim();if(raw.StartsWith("```json")&&raw.EndsWith("```"))raw=raw.Substring(7,raw.Length-10).Trim();
            object parsed=new JavaScriptSerializer{MaxJsonLength=MaxPackageCharacters,RecursionLimit=128}.DeserializeObject(raw);
            if(DiscordApi.Str(parsed,"schema")!="etharis-publication-v1"||DiscordApi.Str(parsed,"guild_id")!=DiscordApi.Guild)throw new InvalidOperationException("Formato de pacote ou servidor inválido.");
            var sections=DiscordApi.Arr(DiscordApi.Get(parsed,"sections"));
            if(sections.Count<1||sections.Count>50)throw new InvalidOperationException("O pacote precisa ter de 1 a 50 seções.");
            assets=ReadEmbeddedAssets(parsed);string source=DiscordApi.Str(parsed,"source_channel_id");
            var titles=new HashSet<string>();int texts=0,images=0,embeddedCount=0;
            foreach(var s in sections){
                string title=DiscordApi.Str(s,"title");
                if(String.IsNullOrWhiteSpace(title)||title.Contains("\n")||!titles.Add(title))throw new InvalidOperationException("Título ausente ou repetido.");
                var parts=DiscordApi.Arr(DiscordApi.Get(s,"messages"));if(parts.Count==0)throw new InvalidOperationException("Seção sem texto.");
                for(int i=0;i<parts.Count;i++){
                    string text=Convert.ToString(parts[i]);
                    if(String.IsNullOrWhiteSpace(text)||text.Length>2000)throw new InvalidOperationException("Bloco acima do limite de 2.000 caracteres.");
                    parts[i]=text;texts++;
                }
                DiscordApi.Obj(s)["messages"]=parts.ToArray();
                foreach(var reference in DiscordApi.Arr(DiscordApi.Get(s,"images"))){
                    var img=FindEmbedded(assets,reference);
                    if(img!=null)embeddedCount++;
                    else if(!DiscordApi.IsId(source)||!DiscordApi.IsId(DiscordApi.Str(reference,"source_message_id"))||String.IsNullOrWhiteSpace(DiscordApi.Str(reference,"filename")))
                        throw new InvalidOperationException("Referência de imagem do Discord incompleta. Imagens novas devem estar incorporadas no pacote.");
                    images++;
                }
                if(DiscordApi.Str(s,"caption").Length>2000)throw new InvalidOperationException("Legenda longa demais.");
            }
            description=DiscordApi.Str(parsed,"title")+" • "+sections.Count+" capítulos • "+texts+" textos • "+images+" imagens"+(embeddedCount>0?" ("+embeddedCount+" incorporadas)":"");
            return parsed;
        }
        private void LoadPackage(string raw)
        {
            Dictionary<string,PreparedImage> assets;string description;
            var parsed=ParsePackage(raw,out assets,out description);
            package=parsed;packageAssets=assets;packStatus.Text=description;
            Log("Pacote importado para publicação: "+DiscordApi.Str(package,"title"));UpdateActions();
        }
        private static string Mime(string name)
        {
            switch(Path.GetExtension(name).ToLowerInvariant()){case ".png":return "image/png";case ".jpg":case ".jpeg":return "image/jpeg";case ".webp":return "image/webp";case ".gif":return "image/gif";default:throw new InvalidOperationException("Formato de imagem não reconhecido.");}
        }
        private static uint ReadUInt32LE(byte[] data,int offset)
        {
            return (uint)data[offset]|((uint)data[offset+1]<<8)|((uint)data[offset+2]<<16)|((uint)data[offset+3]<<24);
        }
        private static int ReadUInt24LE(byte[] data,int offset)
        {
            return data[offset]|(data[offset+1]<<8)|(data[offset+2]<<16);
        }
        private static bool WebpDimensionsMatch(byte[] data,int width,int height)
        {
            if(data.Length<20||(long)ReadUInt32LE(data,4)+8!=data.LongLength)return false;
            int canvasWidth=0,canvasHeight=0;bool imageChunk=false,extended=false;long offset=12;
            while(offset<data.LongLength){
                if(data.LongLength-offset<8)return false;
                int i=(int)offset;string chunk=Encoding.ASCII.GetString(data,i,4);long size=ReadUInt32LE(data,i+4);
                long next=offset+8+size+(size&1);if(next>data.LongLength)return false;
                int pos=i+8;
                if(chunk=="VP8X"){
                    if(size!=10||extended||offset!=12)return false;
                    extended=true;canvasWidth=ReadUInt24LE(data,pos+4)+1;canvasHeight=ReadUInt24LE(data,pos+7)+1;
                }else if(chunk=="VP8 "){
                    if(size<10||data[pos+3]!=0x9d||data[pos+4]!=0x01||data[pos+5]!=0x2a)return false;
                    int w=(data[pos+6]|(data[pos+7]<<8))&0x3fff,h=(data[pos+8]|(data[pos+9]<<8))&0x3fff;
                    if(w<=0||h<=0)return false;
                    if(!extended){canvasWidth=w;canvasHeight=h;}imageChunk=true;
                }else if(chunk=="VP8L"){
                    if(size<5||data[pos]!=0x2f)return false;
                    uint bits=ReadUInt32LE(data,pos+1);
                    if((bits>>29)!=0)return false;
                    if(!extended){canvasWidth=(int)(bits&0x3fff)+1;canvasHeight=(int)((bits>>14)&0x3fff)+1;}imageChunk=true;
                }else if(chunk=="ANMF"){
                    if(!extended||size<16)return false;
                    imageChunk=true;
                }
                offset=next;
            }
            return offset==data.LongLength&&imageChunk&&canvasWidth==width&&canvasHeight==height;
        }
        private static bool OriginalDimensionsMatch(byte[] data,string mime,int width,int height)
        {
            if(width<=0||height<=0||width>16384||height>16384||(long)width*height>40000000L)return false;
            try{
                if(mime=="image/webp")return WebpDimensionsMatch(data,width,height);
                using(var stream=new MemoryStream(data))
                using(var image=Image.FromStream(stream,false,true)){
                    if(image.Width!=width||image.Height!=height)return false;
                    Guid format=image.RawFormat.Guid;
                    return (mime=="image/png"&&format==System.Drawing.Imaging.ImageFormat.Png.Guid)||
                        (mime=="image/jpeg"&&format==System.Drawing.Imaging.ImageFormat.Jpeg.Guid)||
                        (mime=="image/gif"&&format==System.Drawing.Imaging.ImageFormat.Gif.Guid);
                }
            }catch{return false;}
        }
        private async Task<object> FindOriginalAttachment(string source,string mid,string name)
        {
            var msg=await api.GetAsync("/channels/"+source+"/messages/"+mid);
            var matches=DiscordApi.Arr(DiscordApi.Get(msg,"attachments")).Where(x=>DiscordApi.Str(x,"filename")==name).ToList();
            if(matches.Count!=1)throw new InvalidOperationException("Anexo original não encontrado: "+name);
            return matches[0];
        }
        private async Task<PreparedImage> PrepareOriginal(string source,object reference)
        {
            string mid=DiscordApi.Str(reference,"source_message_id"),name=DiscordApi.Str(reference,"filename");
            if(!DiscordApi.IsId(source)||!DiscordApi.IsId(mid)||String.IsNullOrWhiteSpace(name)||Path.GetFileName(name)!=name)throw new InvalidOperationException("Referência de anexo inválida.");
            string mime=Mime(name);long length;byte[] bytes;
            var match=await FindOriginalAttachment(source,mid,name);
            if(!Int64.TryParse(DiscordApi.Str(match,"size"),out length))throw new InvalidOperationException("Anexo sem tamanho válido: "+name);
            try{
                bytes=await api.DownloadImage(DiscordApi.Str(match,"url"),length,true);
                if(bytes.LongLength!=length){
                    // Refresh the signed URL and metadata once before accepting a different representation.
                    string attachmentId=DiscordApi.Str(match,"id");
                    match=await FindOriginalAttachment(source,mid,name);
                    if(!DiscordApi.IsId(attachmentId)||DiscordApi.Str(match,"id")!=attachmentId)throw new InvalidOperationException("O anexo original foi substituído durante a conferência.");
                    if(!Int64.TryParse(DiscordApi.Str(match,"size"),out length))throw new InvalidOperationException("Anexo sem tamanho válido.");
                    bytes=await api.DownloadImage(DiscordApi.Str(match,"url"),length,true);
                }
                if(!ImageSignature(bytes,mime))throw new InvalidOperationException("O formato da imagem recebida não corresponde ao arquivo original.");
                bool adjusted=bytes.LongLength!=length;
                if(adjusted){
                    if(!OriginalDimensionsMatch(bytes,mime,DiscordApi.Int(match,"width"),DiscordApi.Int(match,"height")))
                        throw new InvalidOperationException("Tamanho diferente e não foi possível confirmar o formato e a resolução (esperado "+length+" bytes, recebido "+bytes.LongLength+" bytes).");
                    Log("Imagem "+name+": tamanho informado "+length+" bytes, CDN retornou "+bytes.LongLength+" bytes; formato e resolução conferidos.");
                }else Log("Imagem conferida: "+name);
                return new PreparedImage{Name=name,Mime=mime,Bytes=bytes,SizeAdjusted=adjusted};
            }catch(Exception ex){throw new InvalidOperationException("Imagem "+name+": "+ex.Message);}
        }
        private static string Summary(object pack,List<object> sections,Dictionary<string,string> links,string channel)
        {
            string line=DiscordApi.Str(pack,"divider");if(String.IsNullOrWhiteSpace(line))line="━━━━━━ ༺ ❖ ༻ ━━━━━━";
            var sb=new StringBuilder("# 【 Sumário 】\n-# "+DiscordApi.Str(pack,"subtitle")+"\n\n"+line+"\n\n");
            foreach(var section in sections){
                string name=DiscordApi.Str(section,"title");string label=DiscordApi.Str(section,"numeral")+". "+name;string id;
                if(links.TryGetValue(name,out id))sb.AppendLine("**["+label+"]("+Link(channel,id)+")**");else sb.AppendLine("**"+label+"**");
                sb.AppendLine();
            }
            sb.AppendLine(line).AppendLine().Append("-# Selecione um capítulo para prosseguir com a leitura.");
            string text=sb.ToString();if(text.Length>2000)throw new InvalidOperationException("O sumário excede 2.000 caracteres.");return text;
        }
        private async Task<bool> IsEmpty(string channel){return DiscordApi.Arr(await api.GetAsync("/channels/"+channel+"/messages?limit=1")).Count==0;}
        private async Task PublishAsync()
        {
            var dest=destination.SelectedItem as ChannelChoice;if(dest==null||dest.Type!=0)throw new InvalidOperationException("Selecione um canal de texto de destino.");
            if(package==null)throw new InvalidOperationException("Importe um pacote primeiro.");
            var pack=package;var sections=DiscordApi.Arr(DiscordApi.Get(pack,"sections"));string source=DiscordApi.Str(pack,"source_channel_id");
            if(dest.Id==source)throw new InvalidOperationException("O destino não pode ser o canal original.");
            if(!await IsEmpty(dest.Id))throw new InvalidOperationException("Use um canal novo e vazio para evitar duplicatas.");
            var maxLinks=sections.ToDictionary(x=>DiscordApi.Str(x,"title"),x=>"9999999999999999999999");Summary(pack,sections,maxLinks,dest.Id);
            var ready=new Dictionary<string,List<PreparedImage>>();
            int textCount=0,imageCount=0,capCount=0,adjustedImages=0;long totalBytes=0;
            bool hasRemoteImages=sections.Any(x=>DiscordApi.Arr(DiscordApi.Get(x,"images")).Any(r=>String.IsNullOrEmpty(DiscordApi.Str(r,"asset_id"))));
            if(hasRemoteImages){
                if(!DiscordApi.IsId(source))throw new InvalidOperationException("Canal de origem das imagens inválido.");
                object orig=await api.GetAsync("/channels/"+source);
                if(DiscordApi.Str(orig,"guild_id")!=DiscordApi.Guild)throw new InvalidOperationException("Origem de imagens fora do servidor.");
            }
            Log("Conferindo imagens e conteúdo antes de enviar...");
            foreach(var s in sections)
            {
                var list=new List<PreparedImage>();string name=DiscordApi.Str(s,"title");
                foreach(var image in DiscordApi.Arr(DiscordApi.Get(s,"images"))){var img=await PreparePackageImage(source,image);totalBytes+=img.Bytes.Length;if(totalBytes>200L*1024*1024)throw new InvalidOperationException("Pacote de imagens superior a 200 MB; divida-o.");list.Add(img);imageCount++;if(img.SizeAdjusted)adjustedImages++;}
                ready[name]=list;textCount+=DiscordApi.Arr(DiscordApi.Get(s,"messages")).Count;if(!String.IsNullOrWhiteSpace(DiscordApi.Str(s,"caption")))capCount++;
            }
            int expected=1+textCount+imageCount+capCount+sections.Count;
            string imageNotice=adjustedImages>0?"\n\n"+adjustedImages+" imagem(ns) foi/foram entregue(s) pelo Discord com tamanho diferente do informado. Formato e resolução conferidos; os arquivos podem não ser idênticos byte a byte.":"";
            if(MessageBox.Show("Publicar "+expected+" mensagens, incluindo "+imageCount+" imagens, em #"+dest.Name+"?"+imageNotice+"\n\nConfirme se este é o canal vazio correto. Nenhum canal original será alterado.","Autorizar publicação",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes){Log("Publicação cancelada.");return;}
            if(!await IsEmpty(dest.Id))throw new InvalidOperationException("O canal deixou de estar vazio.");
            int sent=0;var links=new Dictionary<string,string>();string summary=null;
            try{
                summary=await api.PostText(dest.Id,Summary(pack,sections,links,dest.Id));sent++;Log("Sumário: "+Link(dest.Id,summary));
                string separator=DiscordApi.Str(pack,"divider");if(String.IsNullOrEmpty(separator))separator="━━━━━━ ༺ ❖ ༻ ━━━━━━";
                string footer=separator+"\n-# [↶ Retornar ao sumário]("+Link(dest.Id,summary)+")";
                foreach(var s in sections){
                    string name=DiscordApi.Str(s,"title");Log("Publicando "+name+"...");
                    bool first=true;
                    foreach(var text in DiscordApi.Arr(DiscordApi.Get(s,"messages"))){
                        string id=await api.PostText(dest.Id,Convert.ToString(text));sent++;
                        if(first){links[name]=id;first=false;}
                    }
                    foreach(var image in ready[name]){await api.PostImage(dest.Id,image,"");sent++;}
                    string caption=DiscordApi.Str(s,"caption");if(!String.IsNullOrWhiteSpace(caption)){await api.PostText(dest.Id,caption);sent++;}
                    await api.PostText(dest.Id,footer);sent++;
                    var updated=await api.JsonAsync("PATCH","/channels/"+dest.Id+"/messages/"+summary,new{content=Summary(pack,sections,links,dest.Id),allowed_mentions=new{parse=new string[0]}});
                    if(DiscordApi.Str(updated,"id")!=summary)throw new InvalidOperationException("Sumário não confirmado.");
                    Log("Concluído: "+name+" ("+sent+"/"+expected+")");
                }
                Log("PUBLICAÇÃO CONCLUÍDA: "+sent+"/"+expected+" mensagens.");
                MessageBox.Show("Publicação concluída em #"+dest.Name+".\nVocê pode fixar o sumário no Discord.","Cronista");
            }catch(Exception ex){Log("Publicação interrompida após "+sent+" mensagens confirmadas. Confira o canal; não repita nele.");throw new InvalidOperationException(ex.Message+" Confira o canal antes de tentar novamente.");}
        }
        private void BuildUpdate(Panel tab)
        {
            var t=TabLayout(tab,4);
            t.RowStyles.Add(new RowStyle(SizeType.Absolute,68));t.RowStyles.Add(new RowStyle(SizeType.Absolute,55));
            t.RowStyles.Add(new RowStyle(SizeType.Absolute,60));t.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            t.Controls.Add(MakeLabel("Versão instalada: "+AppSettings.VersionNumber+"\nRepositório: "+AppSettings.Repository,Font,gold),0,0);
            var bar=Bar();Btn(checkUpdate,"Verificar atualizações");Primary(checkUpdate);Btn(rollbackUpdate,"Voltar à versão anterior");bar.Controls.Add(checkUpdate);bar.Controls.Add(rollbackUpdate);t.Controls.Add(bar,0,1);
            updateInfo.Dock=DockStyle.Fill;updateInfo.ForeColor=fg;updateInfo.Text="Canal de atualizações ativo. Confira novas versões diretamente no GitHub.";t.Controls.Add(updateInfo,0,2);
            t.Controls.Add(MakeLabel("Atualização local: conserva o token e os pacotes privados.\nO código vem exclusivamente do repositório configurado, por HTTPS, com verificação SHA-256.",Font,muted),0,3);
            checkUpdate.Click+=async (s,e)=>await Run(CheckUpdateAsync);
            rollbackUpdate.Click+=(s,e)=>{
                if(busy)return;
                try{
                    string previous=Updater.Previous();
                    if(previous==null)throw new InvalidOperationException("Não há versão anterior para restaurar.");
                    if(MessageBox.Show("Retornar à versão anterior? O token e a configuração serão mantidos.","Cronista",MessageBoxButtons.YesNo,MessageBoxIcon.Question)==DialogResult.Yes){Updater.Activate(previous);Close();}
                }catch(Exception ex){MessageBox.Show(ex.Message,"Cronista",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
            };
        }
        private async Task CheckUpdateAsync()
        {
            updateInfo.Text="Consultando o repositório...";
            try {
                var offer=await Updater.Check();
                if(offer==null){updateInfo.Text="Nenhuma atualização mais recente. Versão consultada: "+Updater.LastSeenVersion+".";Log("Versão encontrada no GitHub: "+Updater.LastSeenVersion);return;}
                updateInfo.Text="Versão "+offer.Version+" disponível.";
                if(MessageBox.Show("Atualizar da versão "+AppSettings.VersionNumber+" para "+offer.Version+"?\r\n\r\n"+offer.Notes+"\r\n\r\nO arquivo será conferido e compilado no Windows. O programa será reiniciado.","Atualização do Cronista",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
                updateInfo.Text="Baixando, verificando e compilando...";Log("Preparando a versão "+offer.Version+"...");
                string exe=await Updater.DownloadAndCompile(offer);
                Updater.Activate(exe);restartRequested=true;
            }catch{updateInfo.Text="A atualização não foi concluída. A versão atual foi preservada.";throw;}
        }

        private void BuildManage(Panel tab)
        {
            var t=TabLayout(tab,6);
            t.RowStyles.Add(new RowStyle(SizeType.Absolute,36));t.RowStyles.Add(new RowStyle(SizeType.Absolute,46));
            t.RowStyles.Add(new RowStyle(SizeType.Absolute,48));t.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            t.RowStyles.Add(new RowStyle(SizeType.Absolute,42));t.RowStyles.Add(new RowStyle(SizeType.Absolute,32));
            t.Controls.Add(MakeLabel("Selecione o canal para atualizar um compêndio ou gerenciar mensagens do Cronista.",Font,fg),0,0);
            var choose=Bar();choose.Controls.Add(MakeLabel("Canal:",Font,fg));
            manageDestination.DropDownStyle=ComboBoxStyle.DropDownList;manageDestination.Width=330;StyleList(manageDestination);
            Btn(manageLoad,"Carregar mensagens");choose.Controls.Add(manageDestination);choose.Controls.Add(manageLoad);t.Controls.Add(choose,0,1);
            var updateBar=Bar();Btn(manageApply,"Atualizar com pacote...");Primary(manageApply);updateBar.Controls.Add(manageApply);t.Controls.Add(updateBar,0,2);
            manageList.Dock=DockStyle.Fill;manageList.CheckOnClick=true;StyleList(manageList);manageList.HorizontalScrollbar=true;t.Controls.Add(manageList,0,3);
            var row=Bar();Btn(manageMark,"Marcar todas");Btn(manageEdit,"Editar uma mensagem");Btn(manageDelete,"Excluir marcadas");
            manageDelete.BackColor=Color.FromArgb(90,41,39);
            row.Controls.Add(manageMark);row.Controls.Add(manageEdit);row.Controls.Add(manageDelete);t.Controls.Add(row,0,4);
            manageInfo.AutoSize=true;manageInfo.ForeColor=muted;manageInfo.Text="Carregue mensagens para edição individual ou exclusão.";t.Controls.Add(manageInfo,0,5);
            manageDestination.SelectedIndexChanged+=(s,e)=>{if(!updating)ClearManaged();};
            manageLoad.Click+=async (s,e)=>await Run(LoadManaged);
            manageMark.Click+=(s,e)=>{bool mark=manageList.CheckedItems.Count!=manageList.Items.Count;for(int i=0;i<manageList.Items.Count;i++)manageList.SetItemChecked(i,mark);};
            manageEdit.Click+=async (s,e)=>await Run(EditOneAsync);
            manageDelete.Click+=async (s,e)=>await Run(DeleteManagedAsync);
            manageApply.Click+=async (s,e)=>await ChooseUpdatePackageAsync();
        }
        private void ClearManaged()
        {
            manageList.Items.Clear();managedChannel=null;manageInfo.Text="Carregue mensagens para edição individual ou exclusão.";UpdateActions();
        }
        private bool OwnMessage(object message)
        {
            return !String.IsNullOrEmpty(botId)&&DiscordApi.Str(DiscordApi.Get(message,"author"),"id")==botId&&DiscordApi.Int(message,"type")==0;
        }
        private async Task<List<object>> History(string channel)
        {
            var result=new List<object>();string before=null;
            while(true)
            {
                var page=DiscordApi.Arr(await api.GetAsync("/channels/"+channel+"/messages?limit=100"+(before==null?"":"&before="+before)));
                result.AddRange(page);
                if(result.Count>5000)throw new InvalidOperationException("O canal tem mais de 5.000 mensagens. A operação foi interrompida sem alterar nada.");
                if(page.Count<100)break;
                string next=DiscordApi.Str(page[page.Count-1],"id");
                if(!DiscordApi.IsId(next)||next==before)throw new InvalidOperationException("A paginação não avançou.");
                before=next;await Task.Delay(300);
            }
            return result.OrderBy(m=>UInt64.Parse(DiscordApi.Str(m,"id"),CultureInfo.InvariantCulture)).ToList();
        }
        private ChannelChoice ManagedDestination()
        {
            var dest=manageDestination.SelectedItem as ChannelChoice;
            if(dest==null)throw new InvalidOperationException("Selecione um canal.");
            return dest;
        }
        private async Task LoadManaged()
        {
            var dest=ManagedDestination();
            ClearManaged();
            var all=await History(dest.Id);
            var own=all.Where(OwnMessage).ToList();
            foreach(var m in own)manageList.Items.Add(new ManagedMessage(m),false);
            managedChannel=dest.Id;
            manageInfo.Text=own.Count+" publicações do Cronista / "+all.Count+" mensagens no canal.";
            Log("Gerenciamento: "+manageInfo.Text+" #"+dest.Name.Normalize(NormalizationForm.FormKC));
        }
        private List<ManagedMessage> CheckedManaged()
        {
            var dest=ManagedDestination();
            if(managedChannel!=dest.Id)throw new InvalidOperationException("Carregue as mensagens do canal primeiro.");
            return manageList.CheckedItems.Cast<ManagedMessage>().ToList();
        }
        private static string NormalText(string text){return (text??"").Replace("\r\n","\n").Replace("\r","\n");}
        private static bool SameText(string a,string b){return NormalText(a)==NormalText(b);}
        private static List<string> AttachmentNames(object msg)
        {
            return DiscordApi.Arr(DiscordApi.Get(msg,"attachments")).Select(x=>DiscordApi.Str(x,"filename")).ToList();
        }
        private static string AttachmentSignature(object msg)
        {
            return String.Join("|",DiscordApi.Arr(DiscordApi.Get(msg,"attachments")).Select(x=>DiscordApi.Str(x,"id")+":"+DiscordApi.Str(x,"filename")));
        }
        private async Task VerifyUnchanged(string channel,ManagedMessage m)
        {
            var fresh=await api.GetAsync("/channels/"+channel+"/messages/"+m.Id);
            if(!OwnMessage(fresh)||DiscordApi.Str(fresh,"id")!=m.Id||
               !SameText(DiscordApi.Str(fresh,"content"),m.Content)||AttachmentSignature(fresh)!=AttachmentSignature(m.Raw)||
               DiscordApi.Str(fresh,"pinned")!=DiscordApi.Str(m.Raw,"pinned"))
                throw new InvalidOperationException("Uma mensagem mudou desde a leitura. Recarregue o canal e confira antes de prosseguir.");
        }
        private void Backup(string channel,string kind,IEnumerable<ManagedMessage> messages)
        {
            string folder=Path.Combine(LocalVault.Dir,"Backups");Directory.CreateDirectory(folder);
            string path=Path.Combine(folder,kind+"-"+channel+"-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N").Substring(0,6)+".json");
            var records=messages.Select(m=>new {id=m.Id,content=m.Content,pinned=m.Pinned,attachments=AttachmentNames(m.Raw)}).ToList();
            File.WriteAllText(path,DiscordApi.Serialize(new {channel=channel,operation=kind,time=DateTimeOffset.Now.ToString("o"),messages=records}),new UTF8Encoding(false));
            Log("Backup local de texto e referências (não contém os arquivos de imagem): "+path);
        }
        private bool Review(string title,string description,string detail,string action,bool destructive)
        {
            using(var dialog=new Form{Text=title,Size=new Size(830,595),MinimumSize=new Size(620,430),StartPosition=FormStartPosition.CenterParent,BackColor=bg,ForeColor=fg,Font=Font})
            {
                var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Padding=new Padding(12)};
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute,85));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,55));
                var header=MakeLabel(description,Font,gold);header.Dock=DockStyle.Fill;header.AutoSize=false;layout.Controls.Add(header,0,0);
                var preview=new TextBox{Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill,Text=NormalText(detail).Replace("\n","\r\n")};Style(preview);layout.Controls.Add(preview,0,1);
                var bar=Bar();bar.FlowDirection=FlowDirection.RightToLeft;
                var go=new Button();Btn(go,action);var cancel=new Button();Btn(cancel,"Cancelar");cancel.DialogResult=DialogResult.Cancel;
                bar.Controls.Add(cancel);bar.Controls.Add(go);
                if(destructive)
                {
                    go.BackColor=Color.FromArgb(90,41,39);go.Enabled=false;
                    var phrase=new TextBox{Width=105};Style(phrase);bar.Controls.Add(phrase);
                    bar.Controls.Add(MakeLabel("Digite EXCLUIR:",Font,fg));
                    phrase.TextChanged+=(s,e)=>go.Enabled=phrase.Text=="EXCLUIR";
                }
                go.Click+=(s,e)=>{dialog.DialogResult=DialogResult.OK;dialog.Close();};
                layout.Controls.Add(bar,0,2);dialog.Controls.Add(layout);dialog.CancelButton=cancel;
                return dialog.ShowDialog(this)==DialogResult.OK;
            }
        }
        private async Task ApplyChanges(string channel,List<ManagedChange> changes,string label,string reviewNote=null)
        {
            if(changes.Count==0){MessageBox.Show("Nenhuma alteração necessária.","Cronista");return;}
            foreach(var c in changes)
                if(String.IsNullOrWhiteSpace(c.NewText)||c.NewText.Length>2000)throw new InvalidOperationException("Um texto de destino está vazio ou passou de 2.000 caracteres.");
            var sb=new StringBuilder();
            if(!String.IsNullOrWhiteSpace(reviewNote))sb.AppendLine(reviewNote).AppendLine();
            foreach(var c in changes)
                sb.AppendLine("──────── "+c.Name+" ────────").AppendLine("ANTES:").AppendLine(c.Message.Content).AppendLine().AppendLine("DEPOIS:").AppendLine(c.NewText).AppendLine();
            if(!Review("Revisar alterações",label+"\r\n"+changes.Count+" mensagem(ns) serão editadas no lugar. Anexos e IDs existentes serão mantidos; o sumário conserva os links de navegação.",sb.ToString(),"Aplicar alterações",false))return;
            foreach(var c in changes)await VerifyUnchanged(channel,c.Message);
            Backup(channel,"edicao",changes.Select(x=>x.Message));
            int done=0;
            try{
                foreach(var c in changes){
                    var updated=await api.JsonAsync("PATCH","/channels/"+channel+"/messages/"+c.Message.Id,new{content=c.NewText,allowed_mentions=new{parse=new string[0]}});
                    if(DiscordApi.Str(updated,"id")!=c.Message.Id||!SameText(DiscordApi.Str(updated,"content"),c.NewText))throw new InvalidOperationException("A API não confirmou a edição.");
                    done++;Log("Editado "+done+"/"+changes.Count+": "+c.Name);await Task.Delay(450);
                }
            }catch{Log("Edição interrompida após "+done+" alterações confirmadas. Recarregue o canal; não execute novamente sem conferir.");throw;}
            Log("Edição concluída: "+done+" mensagens.");
            await LoadManaged();
            MessageBox.Show(done+" mensagens editadas sem republicação.","Cronista");
        }
        private async Task EditOneAsync()
        {
            var dest=ManagedDestination();var selected=CheckedManaged();
            if(selected.Count!=1)throw new InvalidOperationException("Editar uma mensagem exige selecionar apenas uma. Para atualizar todos os textos de um compêndio, use Atualizar com pacote nesta tela, selecione o JSON e confira a comparação. Não marque as mensagens.");
            var m=selected[0];string newText;
            using(var dialog=new Form{Text="Editar mensagem",Size=new Size(760,540),StartPosition=FormStartPosition.CenterParent,BackColor=bg,ForeColor=fg,Font=Font})
            {
                var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Padding=new Padding(12)};
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute,36));layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.Absolute,48));
                var count=MakeLabel("Texto da mensagem; anexos serão preservados.",Font,gold);layout.Controls.Add(count,0,0);
                var editor=new TextBox{Multiline=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill,Text=NormalText(m.Content).Replace("\n","\r\n")};Style(editor);layout.Controls.Add(editor,0,1);
                var bar=Bar();var next=new Button();Btn(next,"Revisar");next.DialogResult=DialogResult.OK;var cancel=new Button();Btn(cancel,"Cancelar");cancel.DialogResult=DialogResult.Cancel;bar.Controls.Add(next);bar.Controls.Add(cancel);layout.Controls.Add(bar,0,2);dialog.Controls.Add(layout);dialog.CancelButton=cancel;
                if(dialog.ShowDialog(this)!=DialogResult.OK)return;newText=NormalText(editor.Text);
            }
            if(SameText(m.Content,newText))return;
            await ApplyChanges(dest.Id,new List<ManagedChange>{new ManagedChange{Message=m,NewText=newText,Name="Mensagem "+m.Id}},"Canal #"+dest.Name.Normalize(NormalizationForm.FormKC));
        }
        private async Task DeleteManagedAsync()
        {
            var dest=ManagedDestination();var selected=CheckedManaged();
            if(selected.Count==0)throw new InvalidOperationException("Marque as mensagens que deseja excluir.");
            int pins=selected.Count(m=>m.Pinned);
            var details=String.Join(Environment.NewLine+Environment.NewLine,selected.Select(m=>m.ToString()));
            string desc="Excluir definitivamente "+selected.Count+" mensagens do Cronista em #"+dest.Name.Normalize(NormalizationForm.FormKC)+". "+pins+" fixadas. Links e anexos podem deixar de funcionar. O backup guarda texto, não os arquivos.";
            if(!Review("Confirmar exclusão em massa",desc,details,"Excluir mensagens",true))return;
            foreach(var m in selected)await VerifyUnchanged(dest.Id,m);
            Backup(dest.Id,"exclusao",selected);
            int done=0;
            try{
                // Individual DELETE works for own messages even when older than 14 days; no Manage Messages permission needed.
                foreach(var m in selected){
                    await api.Call("DELETE","/channels/"+dest.Id+"/messages/"+m.Id);done++;
                    Log("Excluída "+done+"/"+selected.Count+": "+m.Id);await Task.Delay(500);
                }
            }catch{Log("Exclusão interrompida após "+done+" mensagens confirmadas. Recarregue o canal.");throw;}
            await LoadManaged();MessageBox.Show(done+" mensagens excluídas.","Cronista");
        }
        private static bool TextSlot(object m)
        {
            return !String.IsNullOrWhiteSpace(DiscordApi.Str(m,"content"))&&AttachmentNames(m).Count==0;
        }
        private static void AddChange(List<ManagedChange> changes,object current,string desired,string name)
        {
            if(!SameText(DiscordApi.Str(current,"content"),desired))changes.Add(new ManagedChange{Message=new ManagedMessage(current),NewText=desired,Name=name});
        }
        private async Task ChooseUpdatePackageAsync()
        {
            if(busy||api==null)return;
            var dest=manageDestination.SelectedItem as ChannelChoice;
            if(dest==null){MessageBox.Show(this,"Selecione o canal que será atualizado.","Cronista");return;}
            string path;
            using(var dialog=new OpenFileDialog{Title="Escolher pacote atualizado para #"+dest.Name.Normalize(NormalizationForm.FormKC),Filter="Pacotes Etharis (*.json)|*.json",CheckFileExists=true,Multiselect=false,RestoreDirectory=true})
            {
                if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                path=dialog.FileName;
            }
            await Run(()=>ApplyPackageAsync(dest,path));
        }
        private async Task ApplyPackageAsync(ChannelChoice dest,string path)
        {
            // O pacote de atualização é local a esta operação. A aba Publicar compêndio
            // mantém sua própria seleção, inclusive quando este diálogo é cancelado.
            Dictionary<string,PreparedImage> assets;string description;
            var pack=ParsePackage(ReadPackageFile(path),out assets,out description);
            if(dest.Id==DiscordApi.Str(pack,"source_channel_id"))throw new InvalidOperationException("O canal original não pode ser usado como destino de atualização.");
            Log("Comparando pacote "+Path.GetFileName(path)+" — "+description+" com #"+dest.Name.Normalize(NormalizationForm.FormKC));
            var sections=DiscordApi.Arr(DiscordApi.Get(pack,"sections"));var all=await History(dest.Id);
            var own=all.Where(OwnMessage).ToList();
            var candidates=new List<object>();var candidateLinks=new List<Dictionary<string,string>>();
            foreach(var m in own)
            {
                string current=NormalText(DiscordApi.Str(m,"content"));
                if(!current.StartsWith("# 【 Sumário 】\n",StringComparison.Ordinal)||!TextSlot(m))continue;
                var links=new Dictionary<string,string>();bool valid=true;
                foreach(var s in sections)
                {
                    string name=DiscordApi.Str(s,"title");
                    string label=DiscordApi.Str(s,"numeral")+". "+name;
                    string pattern="^"+Regex.Escape("**["+label+"]("+Link(dest.Id,""))+"([0-9]{15,22})"+Regex.Escape(")**")+"[ \\t]*$";
                    var matches=Regex.Matches(current,pattern,RegexOptions.Multiline);
                    if(matches.Count!=1){valid=false;break;}
                    links[name]=matches[0].Groups[1].Value;
                }
                if(valid&&links.Values.Distinct().Count()==sections.Count&&Regex.Matches(current,@"\*\*\[[^\n]+\]\(https://discord\.com/channels/").Count==sections.Count)
                {candidates.Add(m);candidateLinks.Add(links);}
            }
            if(candidates.Count!=1)throw new InvalidOperationException("Não encontrei um sumário único e completo que corresponda ao pacote. Nenhuma mensagem foi alterada.");
            var summary=candidates[0];var map=candidateLinks[0];string summaryId=DiscordApi.Str(summary,"id");
            int index=own.IndexOf(summary)+1;
            string returnLink="-# [↶ Retornar ao sumário]("+Link(dest.Id,summaryId)+")";
            string divider=DiscordApi.Str(pack,"divider");if(String.IsNullOrEmpty(divider))divider="━━━━━━ ༺ ❖ ༻ ━━━━━━";
            var changes=new List<ManagedChange>();int totalTexts=0,totalImages=0,divergentSizes=0;
            foreach(var section in sections)
            {
                string name=DiscordApi.Str(section,"title");
                var parts=DiscordApi.Arr(DiscordApi.Get(section,"messages"));
                var refs=DiscordApi.Arr(DiscordApi.Get(section,"images"));
                string caption=DiscordApi.Str(section,"caption");
                if(index>=own.Count||DiscordApi.Str(own[index],"id")!=map[name])throw new InvalidOperationException("A ordem dos capítulos não corresponde em "+name+". Nenhuma alteração foi feita.");
                foreach(var part in parts)
                {
                    if(index>=own.Count||!TextSlot(own[index])||NormalText(DiscordApi.Str(own[index],"content")).IndexOf(returnLink,StringComparison.Ordinal)>=0)
                        throw new InvalidOperationException("A quantidade ou posição dos blocos mudou em "+name+". A atualização exige a mesma estrutura.");
                    AddChange(changes,own[index++],Convert.ToString(part),name+" — texto "+(++totalTexts));
                }
                foreach(var reference in refs)
                {
                    if(index>=own.Count)throw new InvalidOperationException("Imagem ausente em "+name+".");
                    if(InspectPreservedImage(own[index],reference,name,assets))divergentSizes++;
                    index++;totalImages++;
                }
                if(!String.IsNullOrWhiteSpace(caption))
                {
                    if(index>=own.Count||!TextSlot(own[index])||NormalText(DiscordApi.Str(own[index],"content")).IndexOf(returnLink,StringComparison.Ordinal)>=0)throw new InvalidOperationException("Legenda incompatível em "+name+".");
                    AddChange(changes,own[index++],caption,name+" — legenda");
                }
                if(index>=own.Count||!TextSlot(own[index])||!NormalText(DiscordApi.Str(own[index],"content")).EndsWith("\n"+returnLink,StringComparison.Ordinal))
                    throw new InvalidOperationException("O rodapé não está na posição esperada em "+name+". Nenhuma alteração foi feita.");
                AddChange(changes,own[index++],divider+"\n"+returnLink,name+" — rodapé");
            }
            AddChange(changes,summary,Summary(pack,sections,map,dest.Id),"Sumário");
            Log("Pacote conferido: "+sections.Count+" capítulos, "+totalTexts+" blocos e "+totalImages+" imagens preservadas; "+divergentSizes+" com tamanho divergente.");
            string notice="Arquivo: "+Path.GetFileName(path)+"\r\nATUALIZAÇÃO SOMENTE DE TEXTO: "+totalImages+" anexo(s) existente(s) identificado(s) pela posição e pelo nome. ";
            notice+="As imagens atuais serão mantidas como estão. Não há comparação de conteúdo binário nem substituição de anexos.";
            if(divergentSizes>0)notice+=" "+divergentSizes+" tamanho(s) diferem do pacote; isso é permitido porque nenhum anexo será alterado.";
            await ApplyChanges(dest.Id,changes,"Atualizar "+DiscordApi.Str(pack,"title")+" em #"+dest.Name.Normalize(NormalizationForm.FormKC),notice);
        }

        private async Task QuickAsync()
        {
            var dest=quickDestination.SelectedItem as ChannelChoice;if(dest==null)throw new InvalidOperationException("Selecione o canal de destino.");
            string content=quickText.Text;if(content.Length>2000)throw new InvalidOperationException("A mensagem ultrapassa 2.000 caracteres. Divida em partes ou use um pacote.");
            PreparedImage image=null;
            if(!String.IsNullOrEmpty(quickImage)){
                var info=new FileInfo(quickImage);
                if(info.Length<=0||info.Length>24L*1024*1024)throw new InvalidOperationException("Anexo grande ou vazio.");
                image=new PreparedImage{Name=info.Name,Mime=Mime(info.Name),Bytes=File.ReadAllBytes(quickImage)};
            }
            if(String.IsNullOrWhiteSpace(content)&&image==null)throw new InvalidOperationException("Adicione conteúdo ou imagem.");
            if(MessageBox.Show("Enviar a mensagem"+(image==null?"":" e a imagem")+" para #"+dest.Name+"?","Confirmar publicação",MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
            string id=image==null?await api.PostText(dest.Id,content):await api.PostImage(dest.Id,image,content);Log("Publicado: "+Link(dest.Id,id));
            MessageBox.Show("Mensagem publicada!","Cronista");
        }
    }
}
