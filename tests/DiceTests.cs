using System;
using System.Collections.Generic;
using System.Linq;

namespace CronistaEtharis
{
    internal static class DiceTests
    {
        private static void Assert(bool ok,string message){if(!ok)throw new Exception(message);}
        private static DiceResult Result(string expression,params int[] faces)
        {
            DiceRequest req=DiceEngine.Parse(expression);
            Assert(req!=null&&req.Error==null,"Não reconheceu: "+expression);
            int index=0;
            var result=DiceEngine.Roll(req,sides=>{
                Assert(index<faces.Length,"Dados inesperados");
                int face=faces[index++];
                Assert(face>=1&&face<=sides,"Face de teste fora do dado");
                return face-1;
            });
            Assert(index==faces.Length,"Não rolou todos os dados");
            Assert(result.Details.Length<=4096,"Descrição excessiva");
            return result;
        }
        public static void Main()
        {
            Assert(Result("1d20+5",17).Total==22,"Soma");
            Assert(Result("D20 - 5",17).Total==12,"Subtração");
            Assert(Result("1d20+5 vantagem",4,18).Total==23,"Vantagem");
            Assert(Result("1d20+5 desvantagem",4,18).Total==9,"Desvantagem");
            Assert(Result("2d20kh1",1,20).Note=="20 natural","Crítico natural");
            Assert(Result("2d20kl1",20,1).Note=="1 natural","Falha natural");
            Assert(Result("2d20kh1",15,15).Total==15,"Empate");
            Assert(Result("4d6kh3",1,2,3,4).Total==9,"Atributos");
            Assert(Result("2d8+1d6+4",7,3,4).Total==18,"Danos combinados");
            Assert(Result("1d20-1d4+2",9,3).Total==8,"Subtrair dados");
            Assert(Result("2d20",20,1).Note=="","Não marcar crítico para 2d20 mantidos");
            Assert(Result("100d100000",Enumerable.Repeat(100000,100).ToArray()).Total==10000000,"Limite de dados");
            foreach(string input in new[]{"Olá","jogue 1d20","1d20 depois","1d20\n+5","!roll 1d20","/roll 1d20","1 2d20","42","1d20 secreto","1d20+","1d20*2","\u200b1d20"})
                Assert(DiceEngine.Parse(input)==null,"Reconheceu texto: "+input);
            foreach(string input in new[]{"0d20","101d20","1d0","1d1","2d6kh3","2d6kl0","51d6+50d6","1d100001","1d20+1000001","2d20 vantagem","1d6 desvantagem","1d20-1d20 vantagem"})
            {
                var req=DiceEngine.Parse(input);
                Assert(req!=null&&req.Error!=null,"Não bloqueou: "+input);
            }
            for(int i=0;i<500;i++){
                int v=DiceEngine.RandomBelow(20);Assert(v>=0&&v<20,"RNG fora do intervalo");
            }
            Console.WriteLine("PASS: 36 casos de rolagem/validação e 500 amostras de RNG. Nenhuma conexão Discord executada.");
        }
    }
}
