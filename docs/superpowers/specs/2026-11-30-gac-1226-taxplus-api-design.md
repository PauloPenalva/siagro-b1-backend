# GAC-1226 fase B: consulta, XML, DANFE e cancelamento pela API do TaxPlus (SAPB1)

Data: 30/11/2026. Depende da fatia 1 (venda emitida pelo SAP), já em `main`.

## 1. Intenção

Em SAPB1 a NF-e é transmitida pelo add-on TaxPlus NF-e (Invent, antigo InvOne). Hoje o Siagro lê a
situação da nota direto no banco do add-on (`DBInvOne`) e não oferece XML, DANFE nem cancelamento:
o usuário precisa ir ao SAP. O cliente (Yokotobi) quer:

1. obter **XML e DANFE** pelo Siagro;
2. que a **consulta da situação** use a API oficial do add-on em vez do banco;
3. **cancelar pelo Siagro**: cancela a NF-e na SEFAZ e, sendo homologado, cancela a nota no SAP e
   atualiza o Siagro;
4. manter o **monitor** (rotina de sincronização) para o que for cancelado direto no SAP ou no add-on.

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- Documento de Saída em SAPB1 com os botões DANFE, XML e Cancelar funcionando como em STANDALONE.
- `DBInvOne` deixa de ser lido pelo Siagro quando a API está configurada.
- Nenhuma mudança de comportamento em STANDALONE.

Não objetivos
- XML e DANFE de nota **cancelada** (a API recusa; o cliente dispensou). O Siagro avisa que não há.
- XML do evento de cancelamento, carta de correção, inutilização, e-mail da NF-e em SAPB1.
- Documento de Entrada e devoluções (fatias 2 a 5 usam esta mesma base depois).
- Deploy e versão (só ao final de todas as fatias).

Anti-objetivos
- Consulta por período ou por situação na API (derruba o serviço, ver 3.4).
- Cancelar a nota no SAP sem o cancelamento da NF-e homologado.
- Token da API no repositório, em log ou em mensagem de erro.
- Criar campo de usuário (UDF) no SAP.

## 3. Contrato da API (levantado em 30/11/2026 na base `SBO_YOKOTOBI_YJ_TST`)

Serviço HTTP do "Monitor de Serviços do TaxPlus NF-e" (aba "Serviço API NF-e"), porta padrão 5000.
O banco do SAP precisa estar cadastrado nessa aba ("Banco do SAP"); senão a API devolve
400 `{"msg":"Não foi encontrado o ambiente [X] configurado no API"}`.

- Base: `{Url}/api/v3/{CompanyDB}/invent/docs` (o `inv` do artigo da Invent é o nome do banco do SAP).
- Autenticação: cabeçalho `Authorization: <token>` (valor puro, sem `Bearer`). Sem token: 401 sem corpo.
- Erros de negócio vêm como 400 `{"msg"}`, 500 `{"error"}` ou 200 `{"sucesso":false,"menssagem"}`
  (`menssagem` com dois "s"). Sob carga: 503 `{"msg":"Servidor sob carga. Tente novamente."}`.

### 3.1 Lote (`batchId`)

`batchId = <id da entidade emissora><tipo do documento><DocEntry>`, concatenados sem separador.
Ex.: entidade 93, tipo 13 (nota de saída), DocEntry 310028 → `9313310028`.

`GET consultar/entidadesemissoras` lista as entidades: `emissorasDeNotasFiscal[] {iD, cnpj,
nomeFantasia, razaoSocial, ie}`. A lista mistura produção e teste **com o mesmo CNPJ** (ex.: `3` e
`93` para `11.735.975/0002-65`) e não diz a que banco cada uma pertence.

### 3.2 Consulta: `GET consultar?batchId={lote}&modelo=55`

Também aceita `chave={chave}`. 200 com `documentosFiscais[]` (vazio + `menssagem` "Nenhum documento
encontrado!" quando não acha). Campos usados, todos string:

- `batchId`, `companyId`, `docType`, `docEntry`, `keyNfe`, `numeroNfe`, `serie`, `cardCode`;
- `statusId` (situação atual: 4 autorizada; 5, 12, 25 rejeição/erro; 8 cancelamento pedido;
  10 e 28 cancelada; mesmos códigos já tratados em `InvOneFiscalDocumentSource`);
- `cANCELED` (`Y`/`N`, da nota no SAP), `docStatus`;
- `historicos[]`, do mais novo para o mais antigo: `statusId`, `ambiente` (`1` produção, `2`
  homologação), `dateAdd` e `dateReturn` (`dd/MM/yyyy HH:mm:ss`; `01/01/0001 00:00:00` = vazio),
  `protocolNumber`, `hist` (texto).
  - Autorização: histórico `statusId` 4 **com** `protocolNumber` (protocolo; `dateReturn` = data da
    autorização; `hist` = "Cód. 100 - Autorizado o uso da NF-e\n<url>").
  - Rejeição: histórico 12 (ou 5/25) mais recente; `hist` é o motivo (ex.: "[O Certificado está vencido!]").
  - Cancelamento: histórico 10 com `protocolNumber`; `dateReturn` = data do evento.
  - Existe histórico 12 **depois** de um 10 ("cancelado na SEFAZ porém não pode ser cancelado no
    SAP"): a situação vem de `statusId` do documento, nunca do histórico mais recente.

### 3.3 XML e DANFE (só nota autorizada)

- `GET consultar/xml?batchId={lote}&modelo=55` → JSON `{sucesso, menssagem, xml}`; `xml` é o
  `nfeProc` (com `protNFe`) em base64 UTF-8. Por chave **não** funciona ("Lote do documento não informado").
- `GET consultar/pdf?batchId={lote}&modelo=55` → `application/octet-stream`, o PDF do DANFE.
- Nota cancelada ou não autorizada: 500 `{"error":"... Documento não foi autorizado! ..."}`.

### 3.4 Limite observado

`consultar?status=4&datainicial=…&datafinal=…` não respondeu em 120 s e deixou a API cerca de 3 min
devolvendo 503 ou sem responder. Consulta unitária por lote: 0,1 a 0,6 s.

### 3.5 Cancelamento: `POST cancelar`

Corpo JSON `{"batchId":"…","modelo":"55","motivo":"…"}`. Resposta imediata 200
`{"sucesso":true,"statusId":"8",…}` (pedido aceito, assíncrono). Em ~2 s a consulta passou a
`statusId` 10 com o protocolo do evento. Erros de validação: 200 com `sucesso:false`.

Depois de homologar, o próprio add-on tenta cancelar a nota no SAP. Na base de teste essa tentativa
falha (erro de SLD); na produção pode funcionar. O Siagro tem de conviver com os dois casos.

### 3.6 Cancelar a nota no SAP (Service Layer)

`POST Invoices({DocEntry})/Cancel` → 204; a nota fica `Cancelled=tYES` e nasce o documento de
estorno (outra `OINV`, `CancelStatus=csCancellation`). Repetir numa nota já cancelada → 400, código
`-5002`, "Document is already closed and cannot be canceled."

## 4. Caminhos considerados

1. **Tudo pela API, nota a nota (escolhido pelo cliente).** Nova fonte fiscal sobre a API; o banco do
   add-on sai de uso. Custo: uma chamada por nota, o que obriga a limitar a varredura das já autorizadas.
2. **API só para XML/DANFE/cancelamento, situação pelo banco.** Menor mudança, mas mantém a dependência
   do banco do add-on, que o cliente quer evitar.
3. **XML do banco + DANFE do Siagro.** Descartado: o banco só tem o XML de envio, sem protocolo.

Decisões do cliente (30/11): caminho 1; janela de **7 dias** para a varredura das autorizadas; XML e
DANFE de cancelada dispensados; cancelamento na ordem NF-e → nota no SAP → Siagro; monitor mantido.

## 5. Desenho

### 5.1 Configuração

Seção nova em `SAPB1` (appsettings + instalador, como `ServiceLayerUrl`):

- `SAPB1:FiscalAddon = "TaxPlusApi"` seleciona a nova fonte (`"InvOne"` continua existindo como fonte por banco).
- `SAPB1:TaxPlusApi:Url` (ex.: `http://servidor:5000`), `SAPB1:TaxPlusApi:Token`.
- O ambiente da URL é `SAPB1:CompanyDB` (já existe).
- Com `TaxPlusApi` selecionado e Url/Token vazios, o Web recusa subir com mensagem que nomeia as chaves
  (mesmo padrão de `SapServiceLayerOptions`).
- Token: só no appsettings do servidor / instalador (campo de senha). Fora de log e de exceção.
- Os appsettings `Yokotobi-*` do repositório recebem `Url` e `Token` vazio; a troca de `InvOne` para
  `TaxPlusApi` nesses arquivos fica para o deploy.

### 5.2 Cliente da API (`SiagroB1.Infra`)

`ITaxPlusApiClient` (Domain) + implementação com `HttpClient` tipado: `GetIssuersAsync`,
`GetDocumentAsync(batchId)`, `GetXmlAsync(batchId)`, `GetPdfAsync(batchId)`,
`RequestCancellationAsync(batchId, reason)`. Timeout de 30 s, sem repetição automática. Traduz os três
formatos de erro numa exceção única com a mensagem do add-on; 503 e timeout viram "TaxPlus
indisponível" (transitório). Não existe método de consulta por período.

### 5.3 Entidade emissora da filial

O lote exige o `iD` da entidade. Resolução, com cache em memória por filial (`BPLId`):

1. CNPJ da filial no SAP (`OBPL.TaxIdNum`) → candidatas em `entidadesemissoras` com o mesmo CNPJ.
2. Uma candidata: é ela. Várias: consulta o lote de cada uma para a nota em mãos e fica com a que
   devolver documento com o mesmo `docEntry` **e** mesmo `cardCode` **e** (`numeroNfe` = `OINV.Serial`
   ou `keyNfe` = chave já conhecida).
3. Nenhuma confirmada: sem informação para essa nota nesta rodada (não grava no cache).

### 5.4 Fonte fiscal `TaxPlusApiFiscalDocumentSource : ISapFiscalDocumentSource`

- `GetAllForInvoicesAsync` / `GetForInvoicesAsync`: uma consulta por nota (5.3 + 3.2), em sequência,
  no máximo uma chamada por vez. Mapeia para `SapFiscalDocumentInfo` (chave, autorizada, cancelada,
  protocolo, rejeitada, motivo, data da autorização; `CompanyScoped = true`, pois o ambiente da URL já
  é o banco do SAP). Falha transitória numa nota = sem informação para ela; as demais seguem.
- Produção × teste: o banco do add-on é compartilhado entre a empresa de produção e a de teste (cópia:
  mesmo CNPJ, DocEntry e numeração nas notas antigas). Hoje `InvOneFiscalDocumentSource` separa pela
  empresa do add-on ligada ao banco do SAP (`SettingCompany.CompanyDb`). Na API, o banco vai na URL,
  mas **não foi verificado** se ela recusa o lote de uma entidade de outro banco (ver 7). Enquanto isso
  não for confirmado, a resolução da entidade (5.3) exige a confirmação por nota e nunca aceita uma
  entidade só pelo CNPJ quando há mais de uma candidata.
- `GetInvoicePurposesAsync` (finNFe): lê do XML da API (3.3), só para as autorizadas pedidas.
- `GetForCreditMemosAsync`: mesma consulta com tipo de documento 14 (a confirmar na fatia 2; nesta
  entrega fica com o padrão da interface, vazio).

### 5.5 Sincronização (`SapInvoiceSyncService`)

- Notas aguardando retorno e "Atualizar situação": como hoje, agora pela nova fonte.
- Varredura das **já autorizadas** (detecta NF-e cancelada no add-on com a nota viva no SAP): com a
  fonte por API, só as autorizadas nos últimos **7 dias** (`NfeAuthorizedAt`). A fonte declara se é
  "por nota" (propriedade nova na interface, padrão falso) e o serviço aplica a janela só nesse caso;
  com `InvOne` nada muda.
- O cancelamento da nota no SAP (`OINV.CANCELED='Y'`) continua lido do banco do SAP, sem janela.
- `SapLinkableInvoicesService` (lista de notas para vínculo manual) consulta a fonte para muitas notas:
  com a fonte por API passa a consultar só as notas da página exibida.

### 5.6 XML e DANFE

- `SalesInvoicesNfeXml(Key)` e o DANFE atendem SAPB1: nota do documento (DocEntry do SAP) → lote →
  API. XML devolvido como `<chave>-procNFe.xml`; DANFE como PDF no visualizador já existente.
- O DANFE de SAPB1 sai por rota nova no `SiagroB1.Web` (quem tem o cliente da API); o `Reports`
  continua atendendo STANDALONE. Decisão minha, para não levar a configuração do TaxPlus ao Reports.
- Nada é gravado no Siagro: busca na hora, sempre.
- Frontend: os botões DANFE e XML aparecem em SAPB1 só com NF-e **autorizada**; em STANDALONE como hoje.
- Erros para o usuário: "TaxPlus indisponível, tente novamente." (transitório) ou a mensagem do add-on.

### 5.7 Cancelamento pelo Siagro

Botão "Cancelar" do Documento de Saída, em SAPB1, para documento com NF-e autorizada emitida pelo
fluxo da fatia 1. Pede a justificativa (15 a 255 caracteres, regra da SEFAZ, validada no Siagro).

1. `POST cancelar` com o lote e a justificativa. O documento passa a "Cancelamento solicitado"
   (estado de espera, travado como o "Aguardando autorização"); guarda a justificativa.
2. Acompanha pela consulta (na própria ação, por alguns segundos, e depois pela rotina):
   - `statusId` 10/28 → segue para o passo 3;
   - voltou a 4 com histórico de rejeição do evento → documento volta a Autorizada, com o motivo
     do add-on visível; nada é cancelado no SAP.
3. `POST Invoices(DocEntry)/Cancel` (método novo em `ISapServiceLayerClient`). O erro `-5002`
   "already closed" conta como sucesso **se** a nota estiver cancelada (`Cancelled=tYES`); isso cobre
   o add-on que cancela sozinho na produção.
4. Com a nota cancelada no SAP, o caminho já existente (`FollowIssuedCancellationAsync`) cancela o
   documento e devolve o saldo da carga. A justificativa do usuário vira o `NfeCancellationReason`
   (em vez de "Cancelada no SAP").

Falha no passo 3 (período fechado, pagamento vinculado): NF-e cancelada, nota viva. O documento ganha
a pendência já existente para esse caso, com a mensagem do SAP, e a ação "Cancelar" passa a tentar só
o passo 3. A rotina também tenta de novo a cada rodada enquanto houver cancelamento solicitado pelo
Siagro.

Monitor: cancelamentos feitos direto no SAP ou no add-on continuam tratados como hoje (nota cancelada
no SAP → cancela o documento; NF-e cancelada com nota viva → pendência, dentro da janela de 7 dias).
O Siagro **não** cancela sozinho a nota no SAP quando o cancelamento da NF-e não partiu dele.

### 5.8 Instalador

`ServiceSettingsMapper`, `InstallSettings` e a página SAP do assistente ganham Url e Token do TaxPlus
(token em campo de senha) e a escolha da fonte fiscal.

## 6. Testes e verificação

- Unidade (cliente falso da API e da Service Layer): mapeamento de cada situação a partir de respostas
  reais guardadas como fixtures (198236 autorizada→cancelada, 198237 cancelada, 198233 rejeitada);
  histórico 12 depois de 10; data vazia `01/01/0001`; resolução da entidade com CNPJ duplicado;
  janela de 7 dias; 503/timeout numa nota não interrompe as outras; cancelamento em cada desvio
  (rejeição do evento, falha do SAP, `-5002` com nota já cancelada, repetição da ação).
- STANDALONE: suíte atual verde, sem mudança.
- Real, na `SBO_YOKOTOBI_YJ_TST` (homologação SEFAZ): emitir uma venda pela carga, baixar XML e DANFE
  pelo Siagro, cancelar pelo Siagro e conferir nota, estorno, documento e saldo da carga.

## 7. Em aberto (para o teste de homologação)

- Prazo de cancelamento: a SEFAZ de homologação aceitou fora do prazo ("Cancelamento homologado fora
  de prazo"). Em produção a rejeição por prazo deve cair no desvio "evento rejeitado"; não foi visto.
- Como a consulta mostra um evento de cancelamento **rejeitado** (suposição em 5.7 passo 2).
- Se na produção o add-on cancela a nota no SAP sozinho.
- Se a API, chamada com o banco de teste na URL, responde o lote de uma entidade de produção (e
  vice-versa). Se responder, nota antiga copiada para o teste pode casar com a entidade errada em 5.3;
  nesse caso a entidade por filial passa a ser configuração (lista `BPLId → iD` em `SAPB1:TaxPlusApi`).
  Não testado para não consultar dado de produção sem autorização.
