# GAC-1226: consulta, XML, DANFE e cancelamento pela API do TaxPlus — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Em SAPB1, o Documento de Saída consulta a situação da NF-e, baixa XML e DANFE e cancela a nota usando a API do add-on TaxPlus, sem ler o banco do add-on.

**Architecture:** Um cliente HTTP tipado (`ITaxPlusApiClient`) em `SiagroB1.Infra`; uma nova implementação de `ISapFiscalDocumentSource` sobre ele, escolhida por `SAPB1:FiscalAddon=TaxPlusApi`; a sincronização existente (`SapInvoiceSyncService`) ganha a janela de 7 dias e a continuação do cancelamento pedido pelo Siagro; XML, DANFE e cancelamento entram pelas ações já existentes do Documento de Saída, com implementação de SAPB1 registrada no `Program.cs`.

**Tech Stack:** .NET 10, `HttpClient` + `System.Text.Json`, B1SLayer (Service Layer), xUnit + EF InMemory, OpenUI5 + TypeScript.

**Spec:** `docs/superpowers/specs/2026-11-30-gac-1226-taxplus-api-design.md` (a seção 3 é o contrato real da API; leia antes de qualquer tarefa).

## Global Constraints

- Identificadores em inglês; texto para o usuário e comentários em pt-BR.
- STANDALONE não muda de comportamento: a suíte atual fica verde sem editar teste de STANDALONE.
- Token da API nunca no repositório, em log, em `ToString()` nem em mensagem de exceção. Nos appsettings do repo, `SAPB1:TaxPlusApi:Token` fica `""`.
- A API só é consultada **por lote** (`batchId`), uma chamada por vez. Não existe método de consulta por período, situação ou data.
- Cabeçalho de autenticação: `Authorization: <token>` puro, sem `Bearer`.
- URL: `{Url}/api/v3/{SAPB1:CompanyDB}/invent/docs/...`.
- `batchId = <iD da entidade><docType><DocEntry>`, sem separador; nota de saída = `docType` 13; `modelo` = `55`.
- Situações (`statusId` do documento): `4` autorizada; `5`, `12`, `25` rejeitada; `8` cancelamento solicitado; `10`, `28` cancelada. A situação vem do `statusId` do documento, nunca do histórico mais recente.
- Datas da API: `dd/MM/yyyy HH:mm:ss`; `01/01/0001 00:00:00` = vazio. Campo de mensagem: `menssagem` (dois "s").
- Janela da varredura das autorizadas com fonte por nota: **7 dias** sobre `NfeAuthorizedAt`.
- Justificativa do cancelamento: 15 a 255 caracteres, depois de `Trim()`.
- Nenhuma migration nesta entrega. Nenhum campo de usuário no SAP.
- Toda mudança de appsettings atualiza o instalador (Task 9).
- Serviço novo de Application é registrado à mão (`ServiceCollectionExtensions` ou o bloco SAPB1 do `Program.cs`).
- Commits: convenção do `CLAUDE.md` do repo, escopo `sap`, rodapés `Refs: GAC-1226`, `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`, `Claude-Session: https://claude.ai/code/session_01GhxoamzPxRrQhuYkAPmsaG`. Conferir o branch (`feature/gac-1226-taxplus-api`) antes de cada commit; `git add` em todo arquivo novo; nunca `git push`.
- Testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`.
- Fixtures reais já no repo: `SiagroB1.Application.Tests/Sap/Fixtures/TaxPlus/*.json` (incluir no `.csproj` com `CopyToOutputDirectory="PreserveNewest"`, como as outras).

## Review Focus

1. **503 / timeout no meio de uma rodada**: uma nota sem resposta não pode interromper as outras nem ser tratada como "não autorizada" ou "cancelada". Esperado: sem informação para ela, segue a rodada (Task 3).
2. **Histórico 12 depois de 10** (`consultar-cancelled.json`): a nota é cancelada, não rejeitada (Task 1).
3. **Entidade com CNPJ duplicado produção × teste** (`entidadesemissoras.json`, `3` e `93`): nunca escolher só pelo CNPJ; sem confirmação por nota, sem informação (Task 2).
4. **Cancelamento repetido / em duas pontas**: usuário clica "Cancelar" duas vezes, ou o add-on já cancelou a nota no SAP. Esperado: não pede o cancelamento da NF-e duas vezes; `-5002` com nota cancelada conta como sucesso (Tasks 7 e 8).
5. **NF-e cancelada e SAP recusa cancelar a nota**: o documento não pode ficar cancelado no Siagro nem voltar a "Autorizada" sem pendência (Task 8).

---

### Task 1: Cliente da API do TaxPlus

**Files:**
- Create: `SiagroB1.Domain/Interfaces/ITaxPlusApiClient.cs` (interface + records)
- Create: `SiagroB1.Infra/Sap/TaxPlusApiOptions.cs`
- Create: `SiagroB1.Infra/Sap/TaxPlusApiClient.cs`
- Modify: `SiagroB1.Application.Tests/SiagroB1.Application.Tests.csproj` (fixtures)
- Test: `SiagroB1.Application.Tests/Sap/TaxPlusApiClientTests.cs`, `TaxPlusApiOptionsTests.cs`

**Interfaces — Produces:**

```csharp
public record TaxPlusIssuer(string Id, string TaxId /* cnpj só dígitos */, string? TradeName);
public record TaxPlusHistoryEntry(int StatusId, string? Environment, DateTime? AddedAt, DateTime? ReturnedAt,
    string? Protocol, string? Text);
public record TaxPlusDocument(string BatchId, int StatusId, int DocEntry, string? AccessKey, string? Number,
    string? Series, string? CardCode, bool SapCancelled, IReadOnlyList<TaxPlusHistoryEntry> History);

/// Falha da API. Transient = 503, timeout ou conexão (tentar depois); senão, recusa com a mensagem do add-on.
public class TaxPlusApiException(string message, bool transient, Exception? inner = null) : Exception(message, inner)
{ public bool Transient { get; } = transient; }

public interface ITaxPlusApiClient
{
    Task<IReadOnlyList<TaxPlusIssuer>> GetIssuersAsync(CancellationToken ct = default);
    Task<TaxPlusDocument?> GetDocumentAsync(string batchId, CancellationToken ct = default);   // null = não encontrado
    Task<byte[]> GetXmlAsync(string batchId, CancellationToken ct = default);                  // nfeProc em UTF-8
    Task<byte[]> GetPdfAsync(string batchId, CancellationToken ct = default);
    Task RequestCancellationAsync(string batchId, string reason, CancellationToken ct = default);
}

public sealed record TaxPlusApiOptions(string? Url, string? Token, string? CompanyDb)
{
    public static TaxPlusApiOptions From(IConfiguration configuration);   // SAPB1:TaxPlusApi:Url/Token, SAPB1:CompanyDB
    public IReadOnlyList<string> MissingKeys();                           // nomes completos das chaves vazias/ inválidas
    public const string UnavailableMessage = "TaxPlus indisponível, tente novamente.";
}
```

`TaxPlusApiOptions` sobrescreve `ToString()` sem o token (ver `SapServiceLayerOptions`).

- [ ] **Step 1: testes que falham** (`HttpMessageHandler` falso que registra a requisição e devolve a fixture):
  - `GetDocumentAsync` com `consultar-authorized.json`: `StatusId == 4`, `DocEntry == 310027`, `AccessKey == "35261111735975000265550010001982361835483678"`, `Number == "198236"`, `Series == "1"`, `CardCode == "C004587"`, `SapCancelled == false`; a entrada de histórico com `StatusId == 4` e protocolo tem `Protocol == "135260011017951"` e `ReturnedAt == new DateTime(2026,11,27,21,35,0)`; entradas com `01/01/0001 00:00:00` têm `ReturnedAt == null`.
  - `consultar-cancelled.json`: `StatusId == 10`, `SapCancelled == true`, `History[0].StatusId == 31` (ordem preservada).
  - `consultar-empty.json` → `null`.
  - Requisição: `GET {Url}/api/v3/SBO_X/invent/docs/consultar?batchId=9313310027&modelo=55`, cabeçalho `Authorization` com esquema/valor exatamente o token (sem `Bearer`).
  - `GetIssuersAsync` com `entidadesemissoras.json`: 14 itens; `Id == "93"` tem `TaxId == "11735975000265"`.
  - `GetXmlAsync` com `xml-authorized.json`: bytes começam com `<nfeProc` e contêm `<nProt>135260011017951</nProt>`; URL `consultar/xml?batchId=…&modelo=55`.
  - `GetPdfAsync`: devolve os bytes do corpo; resposta 500 `{"error":"… Documento não foi autorizado! …"}` → `TaxPlusApiException`, `Transient == false`, mensagem contém "Documento não foi autorizado".
  - `RequestCancellationAsync`: `POST …/cancelar`, corpo JSON com `batchId`, `modelo: "55"`, `motivo`; `cancelar-accepted.json` → ok; `{"sucesso":false,"menssagem":"Erro … Motivo do cancelamento não informado! :: em TaxOne…"}` → exceção não transitória cuja mensagem **não** contém `::` nem o stack (cortar em `" ::"`).
  - 503 e `TaskCanceledException` (timeout) → `Transient == true`, mensagem `UnavailableMessage`. 401 → não transitória, "O TaxPlus recusou o token da API." 400 `{"msg":"…"}` → não transitória com o `msg`.
  - Nenhuma mensagem de exceção contém o token.
  - `TaxPlusApiOptions.MissingKeys()`: Url vazia/relativa → `"SAPB1:TaxPlusApi:Url"`; token vazio → `"SAPB1:TaxPlusApi:Token"`; CompanyDB vazio → `"SAPB1:CompanyDB"`. `ToString()` não contém o token.
- [ ] **Step 2: rodar e ver falhar** (`--filter "FullyQualifiedName~TaxPlusApi"`).
- [ ] **Step 3: implementar** `TaxPlusApiClient(HttpClient http, TaxPlusApiOptions options)`: timeout 30 s, sem retry, `JsonSerializerOptions { PropertyNameCaseInsensitive = true }`; números e datas chegam como string.
- [ ] **Step 4: rodar e ver passar.**
- [ ] **Step 5: commit** `feat(sap): cliente da API do TaxPlus`.

### Task 2: Lote da nota (entidade emissora por filial)

**Files:**
- Create: `SiagroB1.Application/Services/SAP/TaxPlusBatchResolver.cs`
- Test: `SiagroB1.Application.Tests/Sap/TaxPlusBatchResolverTests.cs`

**Interfaces:**
- Consumes: `ITaxPlusApiClient`, `SapErpDbContext` (CNPJ da filial; ver como `InvOneFiscalDocumentSource`/outros leem `OBPL.TaxIdNum` e reusar a entidade já mapeada).
- Produces:

```csharp
/// Dados da nota no SAP usados para confirmar a entidade.
public record TaxPlusInvoiceProbe(int DocEntry, int? BranchId, string? CardCode, string? Serial, string? AccessKey);

public class TaxPlusBatchResolver   // singleton: cache por BPLId
{
    public const int SalesInvoiceDocType = 13;
    public static string BatchId(string issuerId, int docType, int docEntry);   // "93" + "13" + "310028"
    /// Lote e documento já consultado; null = entidade não confirmada ou nota não encontrada. Propaga TaxPlusApiException.
    public Task<(string BatchId, TaxPlusDocument Document)?> ResolveAsync(TaxPlusInvoiceProbe invoice, CancellationToken ct = default);
}
```

Regra (spec 5.3): candidatas = entidades com o CNPJ da filial (só dígitos). Com filial em cache, consulta direto o lote dela. Sem cache: consulta o lote de cada candidata; aceita a que devolver documento com `DocEntry` igual **e** `CardCode` igual **e** (`Number == Serial` ou `AccessKey` igual à conhecida). Uma única candidata passa pela mesma confirmação. Só grava no cache depois de confirmar. Filial sem CNPJ ou sem candidata: `null`. Como o singleton não pode guardar `SapErpDbContext`, o CNPJ da filial entra por um delegado/serviço escopado recebido na chamada (decisão do implementador, mantendo o cache no singleton).

- [ ] **Step 1: testes que falham**: `BatchId("93",13,310028) == "9313310028"`; duas candidatas (`3`, `93`) onde só `93` devolve a nota → lote `9313…`, e a segunda chamada para a mesma filial faz **uma** consulta; nenhuma confirma → `null` e nada em cache (a próxima tenta de novo); documento devolvido com `CardCode` diferente → não confirma; candidata que lança exceção transitória → propaga.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar.**
- [ ] **Step 5: commit** `feat(sap): lote do TaxPlus pela entidade emissora da filial`.

### Task 3: Fonte fiscal pela API

**Files:**
- Modify: `SiagroB1.Domain/Interfaces/ISapFiscalDocumentSource.cs`
- Create: `SiagroB1.Application/Services/SAP/TaxPlusApiFiscalDocumentSource.cs`
- Test: `SiagroB1.Application.Tests/Sap/TaxPlusApiFiscalDocumentSourceTests.cs`

**Interfaces:**
- Consumes: `TaxPlusBatchResolver`, `ITaxPlusApiClient`, `SapErpDbContext` (para montar o `TaxPlusInvoiceProbe` de cada `SapInvoiceRef`: `CardCode`, `Serial`).
- Produces, na interface: `bool QueriesPerDocument => false;` (padrão) e, no record `SapFiscalDocumentInfo`, o parâmetro opcional novo `bool CancellationRequested = false` (último da lista). `TaxPlusApiFiscalDocumentSource.QueriesPerDocument == true`, `IsAvailable == true`.
- Produces: `public static SapFiscalDocumentInfo Map(TaxPlusDocument document)` (usado também na Task 8).

Mapeamento: `Authorized = StatusId == 4`; `Cancelled = StatusId is 10 or 28`; `Rejected = StatusId is 5 or 12 or 25`; `CancellationRequested = StatusId == 8`; `Protocol`/`AuthorizedAt` = da entrada de histórico mais recente com `StatusId == 4` e protocolo (preenchidos também quando a nota está cancelada ou com cancelamento solicitado); `StatusReason`: rejeitada → texto da entrada mais recente com o mesmo `StatusId` do documento; autorizada → primeira linha do texto da entrada da autorização; `AccessKey` = `AccessKey`; `CompanyScoped = true`.

`GetAllForInvoicesAsync` devolve lista de um item por nota achada; `GetForInvoicesAsync` o mesmo item. Notas em sequência (sem paralelismo). `TaxPlusApiException` em uma nota: registra `LogWarning` (sem token) e segue; a nota fica fora do resultado. `GetInvoicePurposesAsync`: para cada nota pedida, resolve o lote, `GetXmlAsync`, lê `finNFe` reusando o leitor que `InvOneFiscalDocumentSource` já tem (`ReadPurpose`; extrair para método estático compartilhado se for privado). `GetForCreditMemosAsync`: padrão da interface.

- [ ] **Step 1: testes que falham** com as fixtures: autorizada (chave, protocolo `135260011017951`, `AuthorizedAt` 27/11/2026 21:35:00, `StatusReason` começa com "Cód. 100"); `consultar-cancelled.json` → `Cancelled`, não `Rejected`; `consultar-rejected.json` → `Rejected`, `StatusReason == "[O Certificado está vencido!]"`; documento com `StatusId == 8` → `CancellationRequested`, `Authorized == false`; três notas, a do meio lança transitória → resultado tem as outras duas; `QueriesPerDocument` verdadeiro aqui e falso em `InvOneFiscalDocumentSource`/`NullSapFiscalDocumentSource`.
- [ ] **Step 2–4: falhar, implementar, passar** (rodar também `~InvOneFiscalDocumentSourceTests` e `~SapInvoiceSync`).
- [ ] **Step 5: commit** `feat(sap): situação da NF-e pela API do TaxPlus`.

### Task 4: Sincronização com fonte por nota

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs` (`LoadLinkedInvoicesAsync`, `ReadSapAsync`)
- Modify: `SiagroB1.Application/Services/SAP/SapLinkableInvoicesService.cs` (~linha 238)
- Test: `SiagroB1.Application.Tests/Sap/SapInvoiceSyncPerDocumentSourceTests.cs`, `SapLinkableInvoicesServiceTests.cs`

Regra: quando `fiscal.QueriesPerDocument`, `ReadSapAsync` só pergunta à fonte fiscal por: (a) documentos emitidos pelo Siagro com `NfeStatus` diferente de `Authorized`; (b) autorizados com `NfeAuthorizedAt >= agora − 7 dias` (constante pública `PerDocumentAuthorizedWindowDays = 7`; `NfeAuthorizedAt` nulo conta como fora da janela); (c) documentos com cancelamento solicitado pelo Siagro (Task 8). Vínculos manuais antigos (sem `SapDraftEntry`) seguem a mesma janela pela data do documento. A leitura de `OINV` (cancelamento no SAP) continua para **todos**. `RefreshOneAsync` consulta sempre, sem janela. Com `QueriesPerDocument == false` nada muda.

`SapLinkableInvoicesService`: com fonte por nota, consulta a fonte só para as notas da página devolvida (depois de `skip/top`), não para o conjunto inteiro.

- [ ] **Step 1: testes que falham** (fonte falsa que conta os `DocEntry` pedidos): autorizada há 8 dias não é consultada, há 6 dias é; a de 8 dias com `OINV.CANCELED='Y'` ainda é cancelada no Siagro; aguardando autorização é sempre consultada; fonte com `QueriesPerDocument == false` recebe todas (comportamento atual); `RefreshOneAsync` de autorizada há 30 dias consulta; lista de vínculo com 50 notas e página de 20 consulta 20.
- [ ] **Step 2–4.** Rodar toda a pasta `Sap` dos testes.
- [ ] **Step 5: commit** `feat(sap): varredura das notas autorizadas limitada a 7 dias na fonte por nota`.

### Task 5: Configuração e registro

**Files:**
- Modify: `SiagroB1.Web/Program.cs` (bloco "Add-on fiscal do cliente", ~linha 165)
- Modify: `SiagroB1.Web/appsettings.json` e os três `appsettings.Yokotobi-*.json` (seção `SAPB1:TaxPlusApi` com `Url` e `Token` vazios; `FiscalAddon` **não** muda)
- Test: `SiagroB1.Application.Tests/Sap/TaxPlusApiOptionsTests.cs` (já cobre `MissingKeys`)

`FiscalAddon == "TaxPlusApi"` (sem diferenciar maiúsculas): registra `TaxPlusApiOptions` (singleton), `AddHttpClient<ITaxPlusApiClient, TaxPlusApiClient>` com timeout de 30 s, `TaxPlusBatchResolver` (singleton) e `TaxPlusApiFiscalDocumentSource` (scoped). Com chaves faltando, lança `DefaultException("A API do TaxPlus não está configurada. Falta preencher: <chaves>.")` na subida. `"InvOne"` e vazio: como hoje.

- [ ] **Step 1:** extrair a escolha da fonte para um método de extensão testável (`AddSapFiscalAddon(IServiceCollection, IConfiguration)`), com testes: `TaxPlusApi` completo resolve `TaxPlusApiFiscalDocumentSource`; `TaxPlusApi` sem token lança com `SAPB1:TaxPlusApi:Token` na mensagem; `InvOne` e vazio resolvem os de hoje.
- [ ] **Step 2–4.** `dotnet build SiagroB1.sln`.
- [ ] **Step 5: commit** `feat(sap): configuração da API do TaxPlus como fonte fiscal`.

### Task 6: XML e DANFE em SAPB1

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapSalesInvoiceFiscalFilesService.cs`
- Create: `SiagroB1.Web/Functions/Nfe/SalesInvoicesSapDanfeController.cs` (`GET odata/SalesInvoicesSapDanfe(Key={key})`, `application/pdf`)
- Modify: `SiagroB1.Web/Functions/Nfe/SalesInvoicesNfeXmlController.cs` e `ODataConfigurations.cs` (função nova, espelhando `SalesInvoicesNfeXml`)
- Test: `SiagroB1.Application.Tests/Sap/SapSalesInvoiceFiscalFilesServiceTests.cs`

**Interfaces — Produces:**

```csharp
public class SapSalesInvoiceFiscalFilesService(/* AppDbContext, SapErpDbContext, TaxPlusBatchResolver, ITaxPlusApiClient */)
{
    public const string OnlyAuthorizedMessage = "XML e DANFE só estão disponíveis para NF-e autorizada.";
    public const string NotFoundInTaxPlusMessage = "A nota não foi localizada no TaxPlus.";
    public Task<(byte[] Bytes, string FileName)> GetXmlAsync(Guid invoiceKey, CancellationToken ct = default);   // "<chave>-procNFe.xml"
    public Task<(byte[] Bytes, string FileName)> GetDanfeAsync(Guid invoiceKey, CancellationToken ct = default); // "<chave>.pdf"
}
```

Recusas (`DefaultException`): documento sem `SapDocEntry`; `NfeStatus != Authorized` → `OnlyAuthorizedMessage`; lote não resolvido → `NotFoundInTaxPlusMessage`; `TaxPlusApiException` → a mensagem dela. O controller de XML passa a decidir pelo modo: registrar `SapSalesInvoiceFiscalFilesService` só no bloco SAPB1 e injetá-lo opcional (`IServiceProvider.GetService`); presente → usa ele; ausente → o serviço atual. Controllers devolvem 400 com a mensagem em `DefaultException`.

- [ ] **Step 1: testes que falham**: autorizado → bytes do cliente falso e nome `"<chave>-procNFe.xml"` / `"<chave>.pdf"`; cancelado → `OnlyAuthorizedMessage` sem chamar a API; lote não resolvido → `NotFoundInTaxPlusMessage`; exceção transitória → `TaxPlusApiOptions.UnavailableMessage`.
- [ ] **Step 2–4.** Rodar também os testes de EDM existentes (`~Edm`).
- [ ] **Step 5: commit** `feat(sap): XML e DANFE da nota pela API do TaxPlus`.

### Task 7: Cancelar a nota pela Service Layer

**Files:**
- Modify: `SiagroB1.Domain/Interfaces/ISapServiceLayerClient.cs`, `SiagroB1.Infra/Sap/B1SLayerServiceLayerClient.cs`
- Modify: os clientes falsos dos testes que implementam a interface
- Test: junto dos testes existentes do cliente, se houver; senão coberto pela Task 8 com cliente falso

**Interfaces — Produces:**

```csharp
/// POST Invoices(n)/Cancel → 204. Nota já cancelada (erro -5002 e Cancelled = tYES na releitura) também é sucesso.
/// Outra recusa: DefaultException("O SAP recusou: ..."). Sem resposta: SapResultUnknownException.
Task CancelInvoiceAsync(int docEntry, CancellationToken ct = default);
```

Implementação: `options.EnsureWritable()` como nas outras gravações; em erro `-5002`, `GET Invoices(n)?$select=DocEntry,Cancelled`; `tYES` → retorna; senão propaga a recusa. Em `SapResultUnknownException`, quem chama relê a nota (Task 8).

- [ ] **Step 1–4:** teste da decisão `-5002` isolada numa função pura (`IsAlreadyCancelled(errorCode, cancelledFlag)`), implementação, build.
- [ ] **Step 5: commit** `feat(sap): cancelamento da nota de saída pela Service Layer`.

### Task 8: Cancelamento pelo Siagro

**Files:**
- Modify: `SiagroB1.Domain/Enums/SapRequestOperation` (+ `CancelNfe = 3`, `CancelInvoice = 4`; a coluna é inteiro, sem migration)
- Create: `SiagroB1.Application/Services/Nfe/ISalesInvoiceNfeCanceller.cs` (+ `SefazSalesInvoiceNfeCanceller`, que só delega a `SalesInvoicesNfeCancelService.ExecuteAsync`)
- Create: `SiagroB1.Application/Services/SAP/SapSalesInvoiceCancelService.cs`
- Modify: `SiagroB1.Web/Actions/Nfe/SalesInvoicesCancelNfeController.cs` (injeta `ISalesInvoiceNfeCanceller`), `ServiceCollectionExtensions.cs` (STANDALONE), `Program.cs` (SAPB1)
- Modify: `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs`, `SapInvoicePendencies.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapSalesInvoiceCancelServiceTests.cs`, `SapInvoiceSyncIssuedDocumentsTests.cs`

**Interfaces:**
- Consumes: `TaxPlusBatchResolver`, `ITaxPlusApiClient`, `ISapServiceLayerClient.CancelInvoiceAsync`, `SapDocumentRequestLog` (`OpenAsync`/`CloseAsync`/`LastAsync`), `SalesInvoicesCancelService.EnsureCanCancelAsync`/`CancelAfterNfeAsync`, `TaxPlusApiFiscalDocumentSource.Map`.
- Produces:

```csharp
public interface ISalesInvoiceNfeCanceller   // mesmo retorno que SalesInvoicesNfeCancelService.ExecuteAsync tem hoje
{ Task<TResult> CancelAsync(Guid key, string? justification, string userName); }

public class SapSalesInvoiceCancelService : ISalesInvoiceNfeCanceller
{
    public const string RequestedReason = "Cancelamento da NF-e solicitado ao TaxPlus. Aguardando a SEFAZ.";
    public const string SapRefusedPrefix = "A NF-e foi cancelada na SEFAZ, mas o SAP recusou cancelar a nota: ";
    public const int JustificationMinLength = 15, JustificationMaxLength = 255;
    /// Continua o cancelamento pedido pelo Siagro (rotina e "Atualizar situação"). true = havia pedido em aberto.
    public Task<bool> ContinueAsync(Guid key, CancellationToken ct = default);
}
```

"Cancelamento solicitado pelo Siagro" = último `SapDocumentRequest` de operação `CancelNfe` do documento com `Status == Pending`. Estado do documento durante a espera: `NfeStatus` continua `Authorized`, `NfeStatusReason = RequestedReason`, `NfeCancellationReason` = justificativa do usuário.

Fluxo de `CancelAsync`:
1. Valida: documento emitido pelo Siagro com nota no SAP (`SapDraftEntry` e `SapDocEntry`), `NfeStatus == Authorized`, justificativa 15–255. A trava `SalesInvoiceNfeLock.EnsureNoSapIssuedInvoice` continua valendo para o cancelamento comum; este serviço é o único caminho que cancela documento com nota no SAP, e chama as regras de negócio do ensaio (`EnsureBusinessRulesAsync` e seguintes de `EnsureCanCancelAsync`) sem aquela trava — expor um ensaio com parâmetro para isso.
2. Pedido `CancelNfe` já `Pending` → não pede de novo; vai ao passo 4.
3. Abre o pedido, grava justificativa e `RequestedReason`, `RequestCancellationAsync`. Recusa do TaxPlus: fecha o pedido `Failed` com a mensagem, restaura `NfeStatusReason` e `NfeCancellationReason`, lança `DefaultException` com a mensagem do add-on.
4. Consulta o documento até 5 vezes com 2 s de intervalo (intervalo injetável para teste) e aplica `ContinueAsync`.

`ContinueAsync` (com a consulta mais recente):
- `StatusId` 8 → nada (segue aguardando).
- `StatusId` 10/28 → fecha `CancelNfe` como `Succeeded`; abre `CancelInvoice`; `CancelInvoiceAsync(SapDocEntry)`. Sucesso → fecha `Succeeded` e chama o cancelamento pós-NF-e (mesmo efeito de `FollowIssuedCancellationAsync`, mantendo a justificativa do usuário em `NfeCancellationReason`; `NfeStatusReason = "Cancelada"`). `DefaultException` do SAP → fecha `Failed`; pendência `SapCancelPending` com `SapRefusedPrefix + mensagem`; o pedido `CancelNfe` volta a contar como em aberto para nova tentativa (reabrir um `CancelInvoice` na próxima chamada, sem pedir a NF-e de novo). `SapResultUnknownException` → fecha `Unknown`; a próxima rodada lê `OINV.CANCELED` e segue.
- `StatusId` 4 (evento rejeitado) → fecha `CancelNfe` como `Failed` com o texto da entrada mais recente do histórico; `NfeStatusReason` = esse texto; limpa `NfeCancellationReason`.
- `TaxPlusApiException` transitória → nada muda; o pedido fica em aberto.

Sincronização: em `ExecuteAsync`, para cada documento com cancelamento solicitado, chama `ContinueAsync` antes do tratamento normal. `FollowIssuedCancellationAsync` (nota cancelada no SAP por qualquer caminho) já usa `??=` para o motivo: mantém a justificativa do usuário. A pendência `InvOneOnlyCancelledMessage` não é marcada enquanto houver pedido do Siagro em aberto. Documento com pedido em aberto fica travado para edição/recusa de carga como o "aguardando autorização" (reusar o ponto em que `SalesInvoiceNfeLock` trata `Processing`, acrescentando a condição por `NfeStatusReason == RequestedReason`).

- [ ] **Step 1: testes que falham**:
  - justificativa com 14 caracteres → recusa sem chamar a API; documento sem nota no SAP → recusa.
  - caminho feliz: API aceita, consulta devolve 8 e depois 10 → `CancelInvoiceAsync(310027)` chamado uma vez, documento `InvoiceStatus.Cancelled`, `NfeStatus.Cancelled`, `NfeCancellationReason` = justificativa, saldo da carga devolvido (mesma asserção do teste `Cancelled_in_sap_cancels_the_document_through_the_nfe_path`).
  - duas chamadas seguidas de `CancelAsync` com a consulta em 8 → `RequestCancellationAsync` chamado **uma** vez.
  - TaxPlus recusa o pedido → `DefaultException` com a mensagem, documento volta ao estado anterior, pedido `Failed`.
  - SAP recusa (`DefaultException("O SAP recusou: período fechado")`) → documento continua `Confirmed`/`Authorized`... com `SapCancelPending` e motivo iniciando por `SapRefusedPrefix`; nova chamada não pede a NF-e de novo e tenta só a nota.
  - nota já cancelada no SAP (cliente falso devolve sucesso, simulando `-5002` tratado) → documento cancelado.
  - evento rejeitado (consulta volta 4 com histórico novo) → `NfeStatusReason` = texto, sem chamada ao SAP.
  - consulta transitória → pedido segue em aberto, nada muda.
  - rotina: documento com pedido em aberto e consulta 10 → cancela pela rotina.
- [ ] **Step 2–4.** Rodar a pasta `Sap` e `~SalesInvoicesNfeCancel` (STANDALONE inalterado).
- [ ] **Step 5: commit** `feat(sap): cancelamento do documento de saída pelo Siagro em SAPB1`.

### Task 9: Instalador

**Files:**
- Modify: `installer/SiagroB1.Installer.Core/Settings/InstallSettings.cs`, `ServiceSettingsMapper.cs`
- Modify: `installer/SiagroB1.Installer/Wizard/SetupPages.cs` (+ a view da página SAP), `RunPages.cs`
- Test: testes existentes do `ServiceSettingsMapper` (localizar o projeto de testes do instalador)

Campos novos: `SapFiscalAddon` (`""`, `InvOne`, `TaxPlusApi`), `TaxPlusApiUrl`, `TaxPlusApiToken`. Mapeiam `SAPB1:FiscalAddon`, `SAPB1:TaxPlusApi:Url`, `SAPB1:TaxPlusApi:Token` nos dois sentidos (gravar e ler instalação existente), seguindo `SapServiceLayerUrl`/senha da Service Layer. Token em campo de senha e fora do resumo de `RunPages`. Validação: com `TaxPlusApi`, Url absoluta e token obrigatórios.

- [ ] **Step 1–4:** testes de ida e volta do mapper para os três campos; reinstalação preserva o token quando o campo fica vazio (mesma regra da senha da Service Layer, se existir); build do instalador.
- [ ] **Step 5: commit** `feat(platform): API do TaxPlus no instalador`.

### Task 10: Frontend (repo `siagro-b1-frontend`, branch `feature/gac-1226-taxplus-api`)

Criar o worktree `C:\Projetos\SiagroB1\worktrees\gac-1226-taxplus\frontend` a partir de `main`, com `yarn install` próprio (não usar junction de `node_modules`).

**Files:**
- Modify: `webapp/model/ServerRoutes.ts` (+ `salesInvoicesSapDanfe: '/odata/SalesInvoicesSapDanfe'`)
- Modify: `webapp/view/salesInvoices/Detail.view.xml` (botões DANFE e XML)
- Modify: `webapp/controller/salesInvoices/Detail.controller.ts` (`onDanfe`, `onCancel`), `webapp/util/NfeHelpers.ts` (`cancelsThroughSefaz` e afins)
- Test: testes QUnit existentes de `NfeHelpers`

Regras:
- DANFE e XML: visíveis em SAPB1 quando `NfeStatus === 'Authorized'` e `SapDocEntry` preenchido; em STANDALONE como hoje (autorizada ou cancelada). Extrair a condição para um formatter testável em `NfeHelpers` (`fiscalFilesAvailable(doc, sapMode)`), evitando `<` em expression binding.
- `onDanfe`: em SAPB1 abre o mesmo `DanfeViewer` com o PDF de `salesInvoicesSapDanfe(Key=…)`; se o viewer só souber o contrato do Reports (`POST /reports/Danfe/{key}/print`), acrescentar a ele a opção de GET numa URL pronta.
- `onNfeXml`: sem mudança (a rota é a mesma).
- `onCancel`: em SAPB1, documento com `SapDraftEntry`, `SapDocEntry` e `NfeStatus === 'Authorized'` abre o diálogo de justificativa já existente (`openNfeCancelDialog`) e chama `salesInvoicesCancelNfe`; depois recarrega o documento. O texto de `NfeStatusReason` ("Cancelamento da NF-e solicitado…") já aparece no campo de retorno; o botão "Atualizar situação" continua o processo.
- Erros 400 mostram a mensagem do servidor (padrão `runNfeAction`).

- [ ] **Step 1: testes que falham** em `NfeHelpers`: `fiscalFilesAvailable` (SAPB1 autorizada com nota → true; SAPB1 cancelada → false; SAPB1 autorizada sem `SapDocEntry` → false; STANDALONE cancelada → true); `cancelsThroughSefaz`/novo `cancelsThroughSap` para os casos acima.
- [ ] **Step 2–4:** implementar; `yarn ts-typecheck`, `yarn lint`, `yarn test`.
- [ ] **Step 5: commit** (convenção do repo do frontend) `feat(invoice): DANFE, XML e cancelamento da nota em SAPB1`. Sem mudar a versão.

### Task 11: Verificação real na homologação

Sem código de produto. Stack local contra `SBO_YOKOTOBI_YJ_TST` (launcher do scratch `run-b17.sh`, acrescentando `SAPB1__FiscalAddon=TaxPlusApi`, `SAPB1__TaxPlusApi__Url=http://192.168.1.144:5000` e o token por variável de ambiente, nunca em arquivo). Abortar se o banco não for o de teste.

- [ ] Emitir uma venda pela carga (fluxo da fatia 1) e acompanhar até "Autorizada" pela nova fonte.
- [ ] Pela tela: baixar o XML (tem `protNFe`) e abrir o DANFE.
- [ ] Cancelar pela tela com justificativa; conferir: NF-e `statusId` 10 na API, `OINV.CANCELED='Y'` + estorno no SAP, documento cancelado, saldo da carga devolvido, motivo = justificativa.
- [ ] Repetir o cancelamento num segundo documento com a Service Layer indisponível (senha errada) para ver a pendência e a nova tentativa.
- [ ] Rodar a mesma tela em STANDALONE (`CEAGUI_SIAGRO_DEV`) para confirmar que nada mudou.
- [ ] Suíte completa: `dotnet test SiagroB1.Application.Tests` e `dotnet test SiagroB1.Fiscal.Tests`; frontend `yarn test`.
- [ ] Registrar no desenho (seção 7) o que a homologação respondeu dos pontos em aberto.
