# Formato de pacote de publicação

O formato JSON `etharis-publication-v1` continua compatível com referências a imagens de mensagens existentes no Discord. A partir da versão 1.3.8, também aceita imagens incorporadas no próprio arquivo.

Cada imagem nova fica na lista opcional `assets` do objeto principal, com:

- `id`: identificador único (letras, dígitos, hífen ou sublinhado).
- `filename`: nome de arquivo ASCII seguro, com extensão PNG, JPEG, WebP ou GIF.
- `base64`: bytes completos do arquivo codificados em Base64.
- `sha256`: hash SHA-256 dos bytes originais, em hexadecimal.

Em `sections[].images`, referencie a imagem usando `asset_id` e `filename`. Por exemplo: `{"asset_id":"imagem-001","filename":"ilustracao.png"}`. Não inclua `source_message_id` na mesma referência.

Caso só existam imagens incorporadas, `source_channel_id` pode ser omitido. Para imagens que já estejam no Discord, use a referência anterior (`source_message_id` e `filename`), com `source_channel_id` no pacote.

Limites locais: 64 MB para o JSON; 24 MB por imagem e 40 MB de imagens incorporadas por pacote. O Discord pode impor limites menores. O importador valida referências, assinatura de formato e hash antes de publicar. A partir da versão 1.3.11, a atualização de um compêndio existente é exclusivamente textual e preserva os anexos já publicados. Confere a mesma estrutura, posição e nome dos anexos, mas não compara seus bytes nem bloqueia divergências de tamanho. A revisão informa isso explicitamente. Alterações de imagem no pacote não substituem imagens do Discord; a validação de assinatura e hash na importação do pacote permanece.

A partir da versão 1.3.12, a atualização é feita inteiramente em **Gerenciar publicações**: selecione o canal, clique em **Atualizar com pacote...**, escolha o arquivo JSON e confira a comparação antes/depois. A seleção de arquivo da aba de publicação é independente.

O repositório público contém apenas código e documentação. Pacotes, arquivos reais, credenciais e IDs privados devem permanecer fora dele.
