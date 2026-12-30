# Cronista de Etharis

Utilitário Windows para gerenciar publicações de um bot Discord: exportações, compêndios, mensagens, edição em massa e exclusão confirmada.

## Distribuição de versões

- `update.json`: manifesto da versão estável mais recente.
- `releases/<versão>/Cronista.cs`: código-fonte genérico, compilado localmente no Windows pelo aplicativo.
- O instalador inicial é distribuído separadamente. Ele configura o servidor escolhido e os dados privados localmente.
- O aplicativo acessa este repositório público por HTTPS, verifica o SHA-256 do código e pede confirmação antes de atualizar. A versão anterior é mantida para recuperação.

**Não envie credenciais, IDs de servidores privados, pacotes de campanha, imagens, configurações ou tokens para este repositório.** O código não contém esses dados. Proteja o acesso de escrita ao repositório, pois o aplicativo confia neste canal de atualização. O SHA-256 verifica integridade; não é assinatura de autoria independente.

Versão inicial revisada do atualizador: 1.3.2. A versão 1.3.3 permite testar o fluxo de atualização da interface. As versões 1.3.0 e 1.3.1 foram substituídas após um aviso de compilação no instalador.
