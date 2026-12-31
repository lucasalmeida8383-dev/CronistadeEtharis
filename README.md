# Cronista de Etharis

Utilitário Windows para gerenciar publicações de um bot Discord: exportações, compêndios, mensagens, edição em massa e exclusão confirmada.

## Distribuição de versões

- `update.json`: manifesto da versão estável mais recente.
- `releases/<versão>/Cronista.cs`: código-fonte genérico, compilado localmente no Windows pelo aplicativo.
- O instalador inicial é distribuído separadamente. Ele configura o servidor escolhido e os dados privados localmente.
- O aplicativo acessa este repositório público por HTTPS, verifica o SHA-256 do código e pede confirmação antes de atualizar. A versão anterior é mantida para recuperação.

**Não envie credenciais, IDs de servidores privados, pacotes de campanha, imagens, configurações ou tokens para este repositório.** O código não contém esses dados. Proteja o acesso de escrita ao repositório, pois o aplicativo confia neste canal de atualização. O SHA-256 verifica integridade; não é assinatura de autoria independente.

Versão inicial revisada do atualizador: 1.3.2. A versão 1.3.3 permite testar o fluxo de atualização da interface. As versões 1.3.0 e 1.3.1 foram substituídas após um aviso de compilação no instalador.

## Rolagens automáticas (1.3.13)

Em Configurações > Rolagens automáticas, habilite o serviço e marque os canais de texto autorizados. As configurações ficam no Windows; o token já salvo é reutilizado. No Developer Portal, o bot deve ter o Message Content Intent ativado. Nos canais selecionados, ele precisa poder ver o canal, enviar mensagens e inserir links (embeds).

Exemplos: `1d20`, `d20+5`, `2d8+1d6`, `1d20+5 vantagem`, `1d20+5 desvantagem`, `4d6kh3` e `2d20kl1`. O bot só responde a expressões completas postadas por pessoas nos canais autorizados. Não registra o texto das conversas. A janela do Cronista deve permanecer aberta (pode ficar minimizada); fechá-la encerra o serviço. Rolagens privadas não estão incluídas nesta versão.
