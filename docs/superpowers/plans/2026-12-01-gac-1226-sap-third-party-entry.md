# GAC-1226 fatia 3: entrada de terceiro lançada no SAP pela confirmação — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Em SAPB1, "Confirmar" o Documento de Entrada de terceiro (NF-e, tipo Normal) cria e efetiva a nota de entrada (OPCH) no SAP, guarda no documento o número interno e o imposto que o SAP calculou; "Estornar"/"Cancelar" cancelam a nota no SAP; a sincronização acompanha a nota cancelada por fora.

**Architecture:** Uma porta nova no fluxo de compra (`IPurchaseInvoiceErpDocument`, nula no STANDALONE, `SapPurchaseInvoicePostService` em SAPB1) é chamada por Confirmar, Estornar, Cancelar e Excluir sob a trava do documento. O lançamento é "esboço + efetivação imediata" pela máquina das fatias 1 e 2: registro de pedidos (`SapDocumentRequestLog`), busca por referência e por `draftKey`, tempo mínimo, limpeza de órfãos. O núcleo de efetivação/adoção, hoje preso a `SalesInvoice`, é extraído (Task 5); a criação do esboço e a sincronização da compra são implementações próprias e pequenas ao lado das da venda.

**Tech Stack:** .NET 10, EF Core (SQL Server; testes InMemory), B1SLayer, xUnit; OpenUI5 + TypeScript.

**Spec:** `docs/superpowers/specs/2026-12-01-gac-1226-sap-third-party-entry-design.md` (as seções 4 e 4.1 são fatos conferidos no SAP de teste: não se redescobre nada delas). Para a máquina do SAP já existente: `docs/superpowers/specs/2026-11-30-gac-1226-sap-sales-return-design.md`.

## Global Constraints

- **Só o modo SAPB1 muda.** No STANDALONE nada muda: sem transação nova, sem trava nova, sem chamada ao SAP. Em SAPB1 o documento não acompanhado continua como hoje (confirmar só muda a situação, sem transação e sem chamada ao SAP); a única diferença é a trava `nfe:{Key}` tomada antes da leitura do documento. O fluxo de venda e de devolução das fatias 1 e 2 não muda de comportamento.
- Documento **acompanhado** = SAPB1 **e** `IssuerType == ThirdParty` **e** `InvoiceType == Normal` **e** `TaxDocumentKind == Nfe` **e** filial ligada (`Branch.IssuesNfe`, empresa padrão do deploy, `Branch.SapWarehouseCode` preenchido; `SapNfSequenceCode` **não** é exigido). Estornar, Cancelar e a sincronização decidem por `PurchaseInvoice.SapDocEntry != null`: documento confirmado antes de a filial ser ligada nunca é tocado.
- SAP de teste: só a empresa `SBO_YOKOTOBI_YJ_TST`. Nunca produção. Nenhuma tarefa de implementação chama SAP, Service Layer ou banco do SAP reais; só a Task 13 (e a leitura de esquema, só `SELECT`, que o controlador faz antes da Task 3).
- Nenhum campo de usuário novo no SAP: o único usado é `U_ChaveAcesso`, que já existe em OPCH.
- Toda gravação pela Service Layer passa por `SapServiceLayerOptions.EnsureWritable` (o cliente `B1SLayerServiceLayerClient` já chama em toda escrita); os serviços novos conferem `SapServiceLayerOptions.WriteBlockReason` **antes** de qualquer leitura ou gravação e recusam com o texto dele.
- Nenhuma chave nova de appsettings. Se uma se mostrar necessária: **parar e reportar** (o instalador teria de ser atualizado junto).
- Identificadores (classes, colunas, tabelas, rotas) em inglês; texto para o usuário e comentários em pt-BR.
- Payload do esboço (fatos da spec §4.1): `DocObjectCode = "oPurchaseInvoices"`, `SequenceCode = -2`, `SequenceSerial` = número (int), `SeriesString` = série sem zeros à esquerda, `SequenceModel = "39"`, `TaxDate` = emissão, `DocDate` = data de entrada, `U_ChaveAcesso` = chave, linhas com `ItemCode`, `Quantity`, `UnitPrice`, `Usage`, `WarehouseCode`, **sem** documento base. `Comments` = `SIAGRO <ref> DOC <nº>` (formato de `SapSalesInvoiceDraftBuilder.Comments`).
- O SAP **aceita** número repetido do mesmo fornecedor e **efetiva de novo** um esboço já efetivado: a única proteção contra duas notas é o código desta fatia. Linha de estorno (`CANCELED = 'C'`) nunca é "a nota"; nota cancelada (`'Y'`) nunca é duplicidade.
- Tolerância de total: R$ 0,01 (`SapSalesInvoiceDraftService.TotalTolerance`). Tempo mínimo de pedido incerto: `SapSalesInvoiceDraftService.ConversionSettleTime` (5 min), pela função existente `HasSettled`.
- O EF InMemory esconde LINQ que o SQL Server não traduz: toda consulta nova que roda em SQL Server (AppDbContext ou SapErpDbContext) ganha um teste com o provedor SqlServer e `ToQueryString()`, sem abrir conexão (modelo: `SiagroB1.Application.Tests/Infra/SalesReturnFiscalQueriesSqlTranslationTests.cs`).
- Índice único filtrado: o filtro só usa comparações simples ligadas por `AND` (sem `OR`, `IN`, função); gravação em tabela com índice filtrado exige `QUOTED_IDENTIFIER ON` (qualquer SQL cru novo contra `PURCHASE_INVOICES` leva o `SET`).
- **Uma migration só**, do `AppDbContext` (Task 1): só colunas novas e o índice; não altera linha existente. O commit dela leva `DB: AddPurchaseInvoiceSapDocument`. Nas tarefas de implementação a migration é só gerada (`dotnet ef migrations add`); **nunca** `database update` (o profile `db-migration` cai no appsettings padrão).
- Serviço novo é registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` e/ou no bloco SAPB1 de `SiagroB1.Web/Program.cs`, com teste que monta o provider e resolve o serviço nos dois modos (modelo: `SapFiscalAddonRegistrationTests`).
- Parâmetro novo em construtor de serviço existente entra **no fim e opcional** (`= null`): os testes e chamadas existentes compilam sem edição.
- Token, senha da Service Layer e connection strings nunca em log, exceção, teste ou repositório.
- Commits: convenção do `CLAUDE.md` (tipos `feat fix refactor perf chore docs test`; escopos usados aqui: `invoice`, `sap`), assunto em pt-BR, rodapés `Refs: GAC-1226`, `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`, `Claude-Session: https://claude.ai/code/session_01GhxoamzPxRrQhuYkAPmsaG`. Antes de cada commit: conferir o branch (`feature/gac-1226-sap-third-party-entry`, nos dois repositórios), `git add` em todo arquivo novo, commit com **pathspecs explícitos**. **Nunca `git push`**, nunca merge.
- Processos: encerrar só pelo PID que a própria tarefa abriu; nunca `taskkill /IM` nem equivalente por nome de imagem.
- Testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`. Teste existente só muda onde este plano diz; qualquer outro ajuste é listado no relatório da tarefa com o motivo.

## Review Focus

1. **Queda entre a efetivação e a gravação.** O SAP efetivou a nota e o Siagro não gravou (commit falhou, processo caiu, timeout na resposta). Esperado: o documento segue Pendente, a tentativa seguinte de Confirmar **adota** a nota existente e nunca cria nem efetiva outra; enquanto isso a sincronização avisa no documento (Tasks 7 e 10).
2. **Nota digitada no SAP entre a conferência e a efetivação.** A duplicidade foi procurada, não havia, e alguém lança a mesma nota à mão segundos depois. Esperado: a procura é repetida imediatamente antes de efetivar (achou → esboço apagado e recusa); se mesmo assim nascerem duas notas vivas, o documento confirma com aviso visível dizendo as duas (Task 6).
3. **Linhas com e sem cobrança na mesma nota** (remessa 56 + compra 47). Esperado: o total do SAP é comparado com a soma só das linhas com cobrança, e a soma das linhas do SAP com a soma de todas; nem recusa falsa nem aceitação cega (Task 4).
4. **Unidade diferente da de estoque** (XML em TON ou SC; "kg " digitado; item sem unidade no SAP; item inexistente). Esperado: recusa antes de qualquer gravação no SAP, com a unidade certa na mensagem; "kg " vale como "KG" (Task 4).
5. **Estorno recusado pelo SAP depois de o Siagro já ter desfeito títulos e contabilidade** (título pago, período fechado no SAP). Esperado: nada fica desfeito — documento Confirmado, nota viva, mensagem do SAP visível; e o inverso (SAP cancelou, commit do Siagro falhou) é curado pela sincronização (Tasks 8 e 10).

---

### Task 1: Colunas do SAP no Documento de Entrada, migration e trava de escrita

**Files:**
- Modify: `SiagroB1.Domain/Entities/PurchaseInvoice.cs`, `SiagroB1.Domain/Entities/PurchaseInvoiceItem.cs`
- Modify: `SiagroB1.Infra/Context/AppDbContext.cs` (índice, ao lado dos de `SALES_INVOICES`, ~linha 575)
- Create: migration `AddPurchaseInvoiceSapDocument` em `SiagroB1.Migrations/AppContext`
- Create: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoiceSapLock.cs`, `PurchaseInvoiceSapTracking.cs`
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesCreateService.cs`, `PurchaseInvoicesUpdateService.cs`, `PurchaseInvoicesItemsCreateService.cs`, `PurchaseInvoicesItemsUpdateService.cs`
- Modify: `SiagroB1.Application/Services/Taxes/NfeIssuanceGate.cs`
- Test: `SiagroB1.Application.Tests/PurchaseInvoices/PurchaseInvoiceSapLockTests.cs`, `SiagroB1.Application.Tests/Sap/PurchaseInvoiceSapDocEntryIndexTests.cs`, `SiagroB1.Application.Tests/Sap/PurchaseInvoiceSapTrackingTests.cs`

**Interfaces — Produces:**

```csharp
// PurchaseInvoice (só o servidor grava; create e PATCH nunca)
public int? SapDraftEntry { get; set; }      // esboço que virou a nota
public int? SapDocEntry { get; set; }        // OPCH.DocEntry
public int? SapDocNum { get; set; }          // OPCH.DocNum (exibição)
[Column(TypeName = "VARCHAR(500)")] public string? SapPendingReason { get; set; }   // aviso da sincronização/lançamento
public DateTime? SapPendingAt { get; set; }  // primeira detecção, hora local

// PurchaseInvoiceItem
[Column(TypeName = "VARCHAR(8)")] public string? SapTaxCode { get; set; }           // PCH1.TaxCode

// AppDbContext
public const string PurchaseInvoiceSapDocEntryIndexName = "IX_PURCHASE_INVOICES_SapDocEntry";
// único, filtro: "[SapDocEntry] IS NOT NULL AND [InvoiceStatus] <> 2"   (2 = InvoiceStatus.Cancelled)

public static class PurchaseInvoiceSapLock
{
    public static void ResetSapFields(PurchaseInvoice invoice);                 // criação: cabeçalho e SapTaxCode das linhas
    public static void RestoreSapFields(EntityEntry<PurchaseInvoice> entry);    // PATCH/PUT: restaura os cinco campos
    public static void RestoreSapLineFields(EntityEntry<PurchaseInvoiceItem> entry);
    /// Estorno/cancelamento: zera SapDraftEntry, SapDocEntry, SapDocNum, SapPendingReason, SapPendingAt e, nas linhas,
    /// SapTaxCode, Cfop, CstIcms/CstPis/CstCofins e base/alíquota/valor de ICMS, PIS e COFINS.
    public static void ClearSapDocument(PurchaseInvoice invoice, IEnumerable<PurchaseInvoiceItem> lines);
}

public static class PurchaseInvoiceSapTracking
{
    public static bool IsTrackedKind(PurchaseInvoice invoice);   // ThirdParty && Normal && Nfe
    public const int PendingReasonMaxLength = 500;
    public static void SetPending(PurchaseInvoice invoice, string reason, DateTime now);  // corta em 500; SapPendingAt ??= now
    public static void ClearPending(PurchaseInvoice invoice);
}

// NfeIssuanceGate
/// SAPB1 + empresa padrão do deploy + Branch.IssuesNfe + SapWarehouseCode preenchido. Sem exigir SapNfSequenceCode.
public Task<bool> IsThirdPartyEntryActiveAsync(string? branchCode);
```

- [ ] **Step 1: testes que falham:**
  - `Create_never_stores_sap_fields_from_the_body`: POST com `SapDocEntry = 9`, `SapDocNum`, `SapDraftEntry`, `SapPendingReason` e linha com `SapTaxCode = "X"` → gravado tudo nulo.
  - `Update_restores_sap_fields`: documento Pendente com `SapPendingReason` gravado; PUT/PATCH com os cinco campos diferentes → inalterados. `Item_post_and_patch_never_write_SapTaxCode` pelos serviços de linha.
  - `ClearSapDocument_clears_header_and_line_taxes` (linha com ICMS/PIS/COFINS e CFOP preenchidos → zerados/nulos).
  - Índice: um só índice em `SapDocEntry`, único, com o nome e o filtro exatos acima (lido do modelo, como `SalesInvoiceSapDocEntryIndexTests`).
  - `IsTrackedKind`: uma linha por combinação que falha (Own, Return, ValueComplement, IcmsComplement, Cte, Nfse/Outro). `IsThirdPartyEntryActiveAsync`: verdadeiro sem `SapNfSequenceCode`; falso em STANDALONE, em empresa não padrão, com `IssuesNfe = false`, com depósito em branco.
- [ ] **Step 2: ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~PurchaseInvoiceSap"`
- [ ] **Step 3: implementar.** `dotnet ef migrations add AddPurchaseInvoiceSapDocument --context AppDbContext --project SiagroB1.Migrations --startup-project SiagroB1.Web --output-dir AppContext`; conferir que o `Up` só tem `AddColumn` (seis) e `CreateIndex`.
- [ ] **Step 4: ver passar**; `dotnet build SiagroB1.sln`; `--filter "FullyQualifiedName~PurchaseInvoices"`, `~Edm`, `~AppDbContextModel`.
- [ ] **Step 5: commit** `feat(invoice): colunas da nota de entrada do SAP no documento de entrada` + `DB: AddPurchaseInvoiceSapDocument`.

### Task 2: `SapMarketingDocument.PurchaseInvoice` na Service Layer e no registro de pedidos

**Files:**
- Modify: `SiagroB1.Domain/Dtos/Sap/SapMarketingDocument.cs`, `SiagroB1.Domain/Dtos/Sap/SapDraftRequest.cs`, `SiagroB1.Domain/Enums/SapRequestEnums.cs`, `SiagroB1.Domain/Interfaces/ISapServiceLayerClient.cs` (só comentários)
- Modify: `SiagroB1.Application/Services/SAP/SapDocumentRequestLog.cs`, `SapInvoiceDraftKeyLookup.cs`, `SapDraftOrphanCleaner.cs`
- Modify: `SiagroB1.Application.Tests/Support/FakeSapServiceLayerClient.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapMarketingDocumentKindTests.cs` (acrescentar), `SiagroB1.Application.Tests/Sap/SapPurchaseInvoiceServiceLayerTests.cs`

**Interfaces — Produces:**

```csharp
public enum SapMarketingDocument { Invoice, CreditMemo, PurchaseInvoice }
// SapMarketingDocumentInfo: EntitySet "PurchaseInvoices"; DocObjectCode "oPurchaseInvoices"; FromDocObjectCode idem;
// TaxPlusDocType(PurchaseInvoice) => throw new NotSupportedException("A nota de entrada de terceiro não passa pelo TaxPlus.")

public enum SapRequestDocumentType { SalesInvoice = 0, SalesReturn = 1, PurchaseInvoice = 2 }
// SapRequestOperation.CancelInvoice passa a valer também para PurchaseInvoices(n)/Cancel (só o comentário muda).

public record SapDocumentLineResult(string? TaxCode, string? CFOPCode, decimal? LineTotal = null);

// SapDocumentRequestLog: KindOf(SapRequestDocumentType) e TypeOf(SapMarketingDocument) viram switch de três braços
// (valor desconhecido lança ArgumentOutOfRangeException).

// FakeSapServiceLayerClient, espelhando a programação da nota de crédito:
public SapDocumentResult? PurchaseInvoiceByReference { get; set; }
public SapDocumentResult? PurchaseInvoiceDraftByReference { get; set; }
public SapDocumentResult? PurchaseInvoiceAfterConvert { get; set; }
public List<int> CancelledPurchaseInvoices { get; }
public Exception? FailCancelPurchaseInvoiceWith { get; set; }
public Exception? CancelPurchaseInvoiceThenFailWith { get; set; }   // registra o cancelamento e só então lança
public Exception? FailFindPurchaseInvoiceWith { get; set; }
public Exception? FailFindPurchaseInvoiceDraftWith { get; set; }
public int PurchaseInvoiceLookups { get; }
public IEnumerable<SapDraftRequest> CreatedPurchaseInvoiceDrafts { get; }
public void SeedOpenPurchaseInvoiceDraft(int draftEntry);
public Action<int>? BeforeConvert { get; set; }                      // gancho imediatamente antes de registrar a efetivação
```

Regra dos dois braços. Rodar `grep -rn "SapMarketingDocument\.\(CreditMemo\|Invoice\)\|SapRequestDocumentType\.\(SalesReturn\|SalesInvoice\)" --include=*.cs SiagroB1.Application SiagroB1.Infra SiagroB1.Web SiagroB1.Domain` (87 ocorrências em 16 arquivos hoje) e classificar **cada** uma no relatório da tarefa:
- **(a) mapeamento compartilhado** → switch de três braços, nesta tarefa: `SapMarketingDocumentInfo` (quatro funções), `SapDocumentRequestLog.KindOf/TypeOf`, `SapInvoiceDraftKeyLookup.FindAllByDraftKeyAsync` (braço `PurchaseInvoice` lança `NotSupportedException` até a Task 3 trocá-lo pela leitura de OPCH), `SapDraftOrphanCleaner` (o `kind` passa a vir de `SapDocumentRequestLog.KindOf(request.DocumentType)`; o filtro de candidatos continua só com os dois tipos de saída até a Task 9), `FakeSapServiceLayerClient` (`CancelDocumentAsync`, `FindDraftByReferenceAsync`, `FindDocumentByReferenceAsync`, `CreateDraftAsync`, `ConvertDraftAsync` e `GetDraftStateAsync` por tipo).
- **(b) serviço só de saída**, cujo tipo vem de `SapDocumentRequestLog.DocumentKindOf(SalesInvoice…)` e por isso nunca recebe `PurchaseInvoice` (`SapSalesInvoiceDraftService`, `SapSalesInvoiceIssueService`, `SapSalesInvoiceCancelService`, `SapSalesReturnDraftSwap`, `SapSalesReturnTaxDocumentService`, `SapInvoiceSyncService`, `TaxPlus*`) → **não muda**; entra no relatório com essa justificativa.

`B1SLayerServiceLayerClient` já é genérico pelo `SapMarketingDocumentInfo` (entidade, `DocObjectCode`, recurso do cancelamento): não muda, só ganha testes.

- [ ] **Step 1: testes que falham:**
  - Para todo valor de `Enum.GetValues<SapMarketingDocument>()`: `EntitySet`, `DocObjectCode` e `FromDocObjectCode(DocObjectCode(x)) == x`; `KindOf(TypeOf(x)) == x`. `TaxPlusDocType(PurchaseInvoice)` lança; 13 e 14 inalterados.
  - `B1SLayerServiceLayerClient.CancelResource(PurchaseInvoice, 139120) == "PurchaseInvoices(139120)/Cancel"`.
  - `PickLatestDraft(json, ref, PurchaseInvoice)` só devolve linha com `DocObjectCode = "oPurchaseInvoices"` e `bost_Open` (JSON com um esboço de cada tipo e a mesma referência).
  - `PickLatestDocument` ignora a linha `CancelStatus = csCancellation` (estorno 139122 com o mesmo `Comments` da 139120).
  - `ParseDocument` lê `DocumentLines[0].LineTotal`, `TaxCode "1102-F01"`, `CFOPCode "1102"`; resposta sem `LineTotal` → nulo.
  - Falso: criar esboço `oPurchaseInvoices`, efetivar → `PurchaseInvoiceByReference` vira `PurchaseInvoiceAfterConvert`, e nada da nota de saída/crédito é tocado.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~Tests.Sap"` inteiro verde; `git diff --stat -- SiagroB1.Application.Tests/Sap` mostra só `SapMarketingDocumentKindTests.cs` e o arquivo novo.
- [ ] **Step 5: commit** `feat(sap): nota de entrada na Service Layer e no registro de pedidos`.

### Task 3: Leitura de OPCH/PCH1/PCH4 e do cadastro que o lançamento consulta

**Pré-requisito (controlador, só leitura, antes de despachar a tarefa):** na base `SBO_YOKOTOBI_YJ_TST`, `SELECT` em `INFORMATION_SCHEMA.COLUMNS` de `OPCH`, `PCH1`, `PCH4`, `OUSG`, `OITM` e as linhas de `PCH4` da nota 139120 com o nome do tipo de imposto. O resultado vai no despacho. Os nomes abaixo são os do SAP B1 padrão; se o banco real divergir, vale o real e a divergência entra no relatório.

**Files:**
- Create: `SiagroB1.Domain/Entities/SAP/SapPurchaseInvoice.cs` (`OPCH`), `SapPurchaseInvoiceLine.cs` (`PCH1`), `SapPurchaseInvoiceLineTax.cs` (`PCH4`), `SapSalesTaxType.cs` (`OSTT`)
- Modify: `SiagroB1.Domain/Entities/SAP/Usage.cs` (`[Column("FreeChrgBP", TypeName = "CHAR(1)")] string? FreeOfChargeBP`), `Item.cs` (`[Column("InvntryUom")] string? InventoryUom`)
- Modify: `SiagroB1.Infra/Context/SapErpDbContext.cs`
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceReader.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapInvoiceDraftKeyLookup.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseInvoiceReaderTests.cs`, `SapPurchaseInvoiceDraftKeyLookupTests.cs`, `SiagroB1.Application.Tests/Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`

**Interfaces — Produces:**

```csharp
// Entidades só leitura, tipos como os de SapInvoice (int DocEntry/DocNum, DATETIME, NUMERIC(19,6) anulável).
// SapPurchaseInvoice: DocEntry (PK), DocNum, DocDate, TaxDate, UpdateDate, CardCode, BPLId, Canceled ("CANCELED"),
//                     Serial, SeriesStr, Model, DraftKey ("draftKey"), DocTotal.
// SapPurchaseInvoiceLine: PK (DocEntry, LineNum); ItemCode, Quantity, LineTotal, TaxCode, CfopCode ("CFOPCode"),
//                     CstCode ("CSTCode"), CstPis ("CSTfPIS"), CstCofins ("CSTfCOFINS").
// SapPurchaseInvoiceLineTax: PK (DocEntry, LineNum, GroupNum, StaType); StaCode, TaxRate, BaseSum, TaxSum.
// SapSalesTaxType: AbsId (PK), Name.
// DbSets: SapPurchaseInvoices, SapPurchaseInvoiceLines, SapPurchaseInvoiceLineTaxes, SapSalesTaxTypes.

public sealed record SapPurchaseInvoiceRef(int DocEntry, int DocNum, string? Canceled, DateTime? UpdateDate,
    decimal? DocTotal, int? DraftKey, int? Serial, string? SeriesStr)
{
    public bool IsLive => Canceled is null or "N";       // 'Y' cancelada; 'C' é a linha de estorno
}
public readonly record struct SapTaxAmount(decimal Base, decimal Rate, decimal Value);
public sealed record SapPurchaseLineTaxes(int LineNum, string? ItemCode, string? TaxCode, string? Cfop,
    string? CstIcms, string? CstPis, string? CstCofins, SapTaxAmount Icms, SapTaxAmount Pis, SapTaxAmount Cofins);

public class SapPurchaseInvoiceReader(SapErpDbContext sap)
{
    /// Nota VIVA do fornecedor com o mesmo número, série e modelo "39". Ignora 'Y' e 'C'. A série é comparada sem
    /// zeros à esquerda dos dois lados (filtra por CardCode + Serial + Model no SQL; a série, em memória).
    public virtual Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindLiveBySupplierNoteAsync(string cardCode, int number, string series, CancellationToken ct = default);
    public virtual Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(int docEntry, CancellationToken ct = default);
    public virtual Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindByDocEntriesAsync(IReadOnlyCollection<int> docEntries, CancellationToken ct = default); // lotes de 1.000
    /// PCH1 + PCH4 da nota, por LineNum. Imposto classificado pelo nome do tipo (OSTT.Name), comparação exata sem
    /// caixa: "ICMS", "PIS", "COFINS"; os demais (IPI, ST...) ficam de fora. Mais de uma linha do mesmo tipo: soma
    /// base e valor, alíquota da primeira.
    public virtual Task<IReadOnlyList<SapPurchaseLineTaxes>> ReadLineTaxesAsync(int docEntry, CancellationToken ct = default);
    /// Utilizações sem cobrança (OUSG.FreeChrgBP = 'Y') entre as pedidas.
    public virtual Task<IReadOnlySet<int>> FreeOfChargeUsagesAsync(IReadOnlyCollection<int> usageCodes, CancellationToken ct = default);
    /// Unidade de estoque (OITM.InvntryUom) por item; item inexistente não aparece no dicionário.
    public virtual Task<IReadOnlyDictionary<string, string?>> InventoryUomsAsync(IReadOnlyCollection<string> itemCodes, CancellationToken ct = default);
}

// SapInvoiceDraftKeyLookup
public virtual Task<SapDraftKeyMatch?> FindPurchaseInvoicesByDraftKeyAsync(int draftEntry, CancellationToken ct = default);
// FindAllByDraftKeyAsync(PurchaseInvoice, …) passa a chamá-lo (mesma regra de Pick das outras duas tabelas).
```

- [ ] **Step 1: testes que falham** (InMemory por `SapLookupTestContext`):
  - Duplicidade: acha a nota viva de F022920 número 992115 série "7" pedindo série "007"; ignora a mesma nota com `CANCELED = 'Y'` e a linha `'C'`; ignora outro fornecedor, outro número, modelo diferente de "39"; devolve as duas quando há duas vivas.
  - Imposto: nota com ICMS 12% (base 1000, valor 120), PIS, COFINS e IPI → `Icms/Pis/Cofins` certos, IPI fora; linha sem PCH4 → três zeros; `TaxCode "1102-F01"`, `Cfop "1102"`, os três CST.
  - `FreeOfChargeUsagesAsync([47, 56])` com 56 `'Y'` → `{56}`. `InventoryUomsAsync` devolve "KG" e omite item inexistente.
  - `draftKey`: nota do esboço 131430 achada em OPCH; linha `'C'` nunca; duas vivas → `HasDuplicates`. Nunca procura em OINV/ORIN.
  - Tradução: cada consulta acima (e a do `draftKey`) com o provedor SqlServer e `ToQueryString()` — o SQL cita `[OPCH]`, `[PCH1]`, `[PCH4]`, `[OUSG]`, `[OITM]` conforme o caso e não lança.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~SapPurchaseInvoice"`, `~Tests.Sap`, `~Usage`, `~Item` (as leituras existentes de OUSG/OITM passam a trazer uma coluna a mais).
- [ ] **Step 5: commit** `feat(sap): leitura da nota de entrada e do imposto por linha no SAP`.

### Task 4: Montador do esboço, regras do lançamento e conferência do total

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceDraftBuilder.cs`, `SapPurchaseInvoicePostingRules.cs`, `SapPurchaseInvoiceTotalCheck.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseInvoiceDraftBuilderTests.cs`, `SapPurchaseInvoicePostingRulesTests.cs`, `SapPurchaseInvoiceTotalCheckTests.cs`

**Interfaces:**
- Consumes: `SapDraftRequest`, `SapDraftLine.Priced`, `SapDraftTaxExtension`, `SapSalesInvoiceDraftBuilder.Comments/Incoterms/NullIfBlank`, `SupplierNfeKeyGuard.Ensure(PurchaseInvoice, string?)`, `SapDocumentLineResult.LineTotal` (Task 2).
- Produces (funções puras, sem banco nem rede):

```csharp
public static class SapPurchaseInvoiceDraftBuilder
{
    /// Ordem das linhas do esboço — e por isso do PCH1.LineNum (0, 1, 2…): ItemCode, depois Key.
    public static IReadOnlyList<PurchaseInvoiceItem> Ordered(IEnumerable<PurchaseInvoiceItem> lines);
    public static SapDraftRequest Build(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        Branch branch, string reference, string? vehicleState);
}

public static class SapPurchaseInvoicePostingRules
{
    public const string MissingTaxDocumentMessage = "Informe o número, a série e a chave de acesso da nota do fornecedor.";
    public const string FutureIssueDateMessage = "A data de emissão ({0:dd/MM/yyyy}) é posterior a hoje.";
    public const string IncompleteLineMessage = "Linha {0}: informe produto, quantidade, preço e natureza de operação.";
    public const string LineChargesMessage =
        "Este documento tem frete, seguro, desconto ou outras despesas na linha: lance esta nota no SAP.";
    public const string UnknownItemMessage = "Linha {0}: o produto {1} não existe no SAP.";
    public const string UnitMismatchMessage =
        "Linha {0} ({1}): a unidade {2} é diferente da unidade de estoque do item no SAP ({3}). Ajuste a quantidade e o preço para {3}.";
    /// Ordem: nota (número/série/chave, pela SupplierNfeKeyGuard) → data → linhas → encargos → unidade.
    public static void Ensure(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        string? supplierTaxId, IReadOnlyDictionary<string, string?> inventoryUoms, DateOnly today);
}

public static class SapPurchaseInvoiceTotalCheck
{
    public const string MismatchMessage =
        "O total calculado pelo SAP ({0:C2}) difere do total do documento ({1:C2}). Documento não confirmado.";
    /// Nulo = confere. Senão, a mensagem com os dois valores.
    public static string? Evaluate(SapDocumentResult draft, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        IReadOnlySet<int> freeOfChargeUsages);
}
```

Decisões do montador (spec §7): `DocDate = PostingDate ?? IssueDate` (a data do estoque fiscal, `FiscalStockPeriodGuard.StockDate`); `TaxDate = IssueDate`; `DocDueDate = DocDate` só quando `PaymentConditionCode` é nulo; `PaymentGroupCode = PaymentConditionCode`; `BPL_IDAssignedToInvoice` = código da filial como inteiro; depósito = `Branch.SapWarehouseCode`; `TaxExtension` com incoterms pelo `FreightTerms`, transportadora, veículo, UF do veículo, `NetWeight`, `GrossWeight`; `ClosingRemarks` nulo; `Comments` cortado em 254. Número não numérico ou que não cabe em `int`, série não numérica, filial não numérica ou sem depósito: `DefaultException` com o campo no texto (mesmos textos de `SapSalesReturnDraftBuilder`).

Decisões das regras: a chave é conferida pela `SupplierNfeKeyGuard.Ensure` que a compra já tem (44 dígitos, DV, modelo 55, CNPJ/CPF do fornecedor, número e série) — não pela `NfeAccessKey` da devolução, que não trata CPF de produtor. Linha incompleta = sem `ItemCode`, `Quantity <= 0`, `UnitPrice <= 0` ou sem `UsageCode`. Encargos = qualquer `FreightValue`, `InsuranceValue`, `DiscountValue` ou `OtherExpensesValue` diferente de zero. Unidade comparada sem caixa e sem espaços nas pontas; unidade de estoque nula ou em branco no SAP conta como diferente.

Decisões do total (tolerância 0,01): `expected` = Σ `Total` das linhas **com** cobrança; recusa se `|draft.DocTotal − expected| > 0,01` **ou** se `|Σ LineTotal do SAP − Σ Total de todas as linhas| > 0,01`. `LineTotal` ausente conta como zero. Na mensagem, com todas as linhas sem cobrança, os dois valores são as somas das linhas; nos demais casos, `DocTotal` e `expected`.

- [ ] **Step 1: testes que falham:**
  - Montador com os dados da sondagem (fornecedor F022920, número "992115", série "007", filial "3", depósito "02", utilização 47, `PostingDate` ontem, `IssueDate` três dias atrás): JSON de `B1SLayerServiceLayerClient.SerializeDraft` contém `"DocObjectCode":"oPurchaseInvoices"`, `"SequenceCode":-2`, `"SequenceSerial":992115`, `"SeriesString":"7"`, `"SequenceModel":"39"`, `"TaxDate"` = emissão, `"DocDate"` = entrada, `"U_ChaveAcesso"` = chave, `"Comments"` começando por `SIAGRO <ref> DOC `; não contém `BaseType`, `BaseEntry`, `BaseLine`. Sem condição → `DocDueDate` = `DocDate` e sem `PaymentGroupCode`; com condição → o inverso. Duas linhas saem na ordem de `Ordered`.
  - Regras: uma linha por mensagem acima; chave de outro fornecedor, DV errado e número diferente recusam pela guarda existente; emissão hoje passa, amanhã recusa.
  - **Review Focus 4:** linha em "TON" com item "KG" → `UnitMismatchMessage` citando TON e KG; "kg " passa; item fora do dicionário → `UnknownItemMessage`; unidade de estoque nula → recusa.
  - Total: compra (47) 10.000,00 × DocTotal 10.000,00 passa, 10.000,02 recusa com os dois valores; remessa (56 sem cobrança) DocTotal 0 e `LineTotal` 10.000,00 passa; remessa com `LineTotal` 9.000,00 recusa.
  - **Review Focus 3:** linha 47 de 4.000,00 + linha 56 de 6.000,00: DocTotal 4.000,00 e soma das linhas 10.000,00 passa; DocTotal 10.000,00 recusa; DocTotal 0 recusa.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~SapPurchaseInvoice"`.
- [ ] **Step 5: commit** `feat(sap): esboço e regras do lançamento da nota de entrada de terceiro`.

### Task 5: Extrair o núcleo de efetivação/adoção de `SapSalesInvoiceIssueService`

Refatoração pura, sem mudança de comportamento. **Escolha:** o núcleo de **efetivar e adotar** é extraído; a **criação** do esboço da compra é implementação própria (Task 6).
- Por que extrair a efetivação: é nela que moram as proteções conferidas no SAP real (o SAP efetiva de novo esboço já efetivado; nota pelo `draftKey` antes de toda efetivação; só efetiva esboço lido como aberto; pedido incerto + tempo mínimo). Uma cópia teria de ser mantida igual à mão. O risco da extração é coberto pelos testes de venda e devolução, que rodam **sem edição**.
- Por que não generalizar a criação: `SapSalesInvoiceDraftService.SendAsync` está entrelaçado com a compensação por instância (`_created`), o CFOP em `Items.Single()`, o total por `GrandTotal` e textos por tipo; a compra tem conferência de total própria (sem cobrança) e não compensa esboço (efetiva na hora). Generalizar mexeria no faturamento da venda por ~40 linhas de ganho.

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapDraftConversionCore.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapSalesInvoiceIssueService.cs`

**Interfaces — Produces:**

```csharp
/// O que o núcleo precisa saber do documento do Siagro — nada de SalesInvoice.
internal sealed record SapDraftTarget(Guid DocumentKey, string? CardCode, SapMarketingDocument Kind,
    string NoDraftMessage, string UnconfirmedMessage);

internal sealed class SapDraftConversionCore(ISapServiceLayerClient sap, SapDocumentRequestLog log, TimeProvider clock,
    ILogger logger, SapInvoiceDraftKeyLookup? draftKeyLookup)
{
    Task<SapSalesInvoiceIssueService.ExistingDocument> FindExistingDocumentAsync(SapDraftTarget target, int draftEntry, string reference);
    Task<(Guid RequestKey, SapDocumentResult Found)> ConvertDraftAsync(SapDraftTarget target, int draftEntry,
        string reference, string userName, Func<Task>? beforeNewConversion = null);
    Task<(Guid RequestKey, SapDocumentResult Found)> ConvertProbedAsync(SapDraftTarget target, int draftEntry,
        string reference, string userName, SapSalesInvoiceIssueService.ExistingDocument existing, Func<Task>? beforeNewConversion);
    Task<SapDocumentResult?> FindByReferenceAsync(SapDraftTarget target, string reference);
    Task<SapDocumentResult?> FindByDraftKeyAsync(SapDraftTarget target, int draftEntry);
    Task<SapDocumentResult?> FindAfterDeleteAsync(SapDraftTarget target, int draftEntry, string reference);
}
```

Movem-se para o núcleo, com o corpo de hoje: `FindExistingDocumentAsync`, `ConvertProbedAsync`, `FindBeforeConvertingAsync`, `AdoptPreviousAsync`, `ConvertAndFindAsync`, `FindByReferenceAsync`, `FindByDraftKeyAsync`, `FindAfterDeleteAsync` e o `CloseQuietlyAsync` que eles usam. Onde o corpo lê `invoice.Key`, `invoice.CardCode`, `KindOf(invoice)`, `NoDraftMessageFor(invoice)` e `UnconfirmedMessage`, passa a ler o `SapDraftTarget`; o tipo do pedido é `SapDocumentRequestLog.TypeOf(target.Kind)`. `FindByReferenceAsync` vira switch de três braços (`Invoice` continua em `FindInvoiceByReferenceAsync`, que os clientes de teste antigos implementam; os outros dois em `FindDocumentByReferenceAsync`).

Ficam em `SapSalesInvoiceIssueService`, com a **mesma assinatura**, delegando ao núcleo (criado no construtor com `new`, sem registro novo no DI): `FindExistingDocumentAsync(SalesInvoice,…)`, `FindAfterDeleteAsync`, `FindByDraftKeyAfterDeleteAsync`, `ConvertDraftAsync(SalesInvoice,…)`, `FindByDraftKeyAsync(SalesInvoice,…)`; o registro aninhado `ExistingDocument` fica onde está (o `SapSalesReturnDraftSwap` e os testes o citam pelo nome). O construtor do serviço não muda.

- [ ] **Step 1: linha de base.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~Tests.Sap|FullyQualifiedName~SalesInvoice|FullyQualifiedName~ShipmentLoad"` — anotar o total de testes aprovados.
- [ ] **Step 2: extrair.** Sem teste novo: a rede é a suíte existente.
- [ ] **Step 3: mesma suíte, mesmo total, tudo verde**; `git diff --stat -- SiagroB1.Application.Tests` **vazio**.
- [ ] **Step 4: commit** `refactor(sap): núcleo da efetivação de esboço independente do documento de saída`.

### Task 6: Porta do ERP na compra e o Confirmar — caminho feliz e recusas definitivas

**Files:**
- Create: `SiagroB1.Application/Services/PurchaseInvoices/IPurchaseInvoiceErpDocument.cs` (interface + `NullPurchaseInvoiceErpDocument`)
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseInvoicePostService.cs`
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesConfirmService.cs`
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddStandAloneServices` registra o nulo; extensão nova `AddSapPurchaseInvoiceDocument()`), `SiagroB1.Web/Program.cs` (bloco SAPB1 chama a extensão, depois de `AddSapSalesReturnTaxDocument()`)
- Modify: `SiagroB1.Application.Tests/Support/TaxTestServices.cs` (parâmetro opcional `erp` em `PurchaseConfirm`, repassado)
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseInvoicePostServiceTests.cs`, `SiagroB1.Application.Tests/PurchaseInvoices/PurchaseInvoicesConfirmSapTests.cs`, `SiagroB1.Application.Tests/Sap/PurchaseInvoiceErpDocumentRegistrationTests.cs`

**Interfaces:**
- Consumes: Tasks 1–5 (`PurchaseInvoiceSapTracking`, `NfeIssuanceGate.IsThirdPartyEntryActiveAsync`, `SapPurchaseInvoiceReader`, montador/regras/total, `SapDraftConversionCore`), `NfeNumberReservationService.AcquireEmissionLockAsync(Guid)` (recurso `nfe:{Key}`), `IBusinessPartnerService.GetByIdAsync`.
- Produces:

```csharp
public interface IPurchaseInvoiceErpDocument
{
    /// Trava do documento (a mesma `nfe:{Key}` da venda), tomada ANTES de ler o documento. Sem ERP: nulo.
    Task<IAsyncDisposable?> LockAsync(Guid purchaseInvoiceKey);
    /// O Confirmar deste documento lança no ERP? (spec §6.1)
    Task<bool> PostsOnConfirmAsync(PurchaseInvoice invoice);
    /// Só leitura, antes de qualquer efeito do Siagro: regras do lançamento e duplicidade no ERP. Recusa com DefaultException.
    Task EnsureCanPostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines);
    /// Último passo antes de gravar: cria, confere, efetiva e lê de volta. Altera invoice e lines; não grava.
    Task PostAsync(PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName);
    /// A gravação do Siagro deu certo / falhou depois de PostAsync. Nunca lançam.
    Task PostSavedAsync(PurchaseInvoice invoice);
    Task PostNotSavedAsync(PurchaseInvoice invoice, Exception failure);
}
public sealed class NullPurchaseInvoiceErpDocument : IPurchaseInvoiceErpDocument   // LockAsync → null; PostsOnConfirmAsync → false; resto no-op

public class SapPurchaseInvoicePostService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, SapServiceLayerOptions options, SapPurchaseInvoiceReader reader,
    IBusinessPartnerService partners, NfeNumberReservationService emissionLock, TimeProvider clock,
    ILogger<SapPurchaseInvoicePostService> logger, SapInvoiceDraftKeyLookup? draftKeyLookup = null)
    : IPurchaseInvoiceErpDocument
{
    public const string BusyMessage = "Este documento está sendo lançado ou estornado no SAP. Aguarde e tente de novo.";
    public const string DuplicateMessage = "A nota {0}/{1} deste fornecedor já está lançada no SAP (nota de entrada {2}).";
    public const string TwoLiveNotesMessage =
        "Há mais de uma nota de entrada viva no SAP para a nota {0}/{1} deste fornecedor: o Siagro ficou com a {2}; confira e cancele no SAP a(s) outra(s): {3}.";
    public const string UnconfirmedMessage =
        "O SAP não confirmou o lançamento da nota de entrada. Aguarde alguns minutos e confirme de novo: o Siagro confere no SAP antes de lançar outra vez.";
    public const string NoDraftMessage = "O esboço da nota de entrada não existe mais no SAP: confirme de novo.";
    public const string SaveFailedMessage =
        "A nota de entrada foi lançada no SAP, mas o Siagro não conseguiu gravar a confirmação. Confirme de novo para concluir: a nota existente é adotada, sem lançar outra.";
    public const string TaxReadFailedMessage =
        "A nota de entrada foi lançada no SAP, mas o imposto não pôde ser lido: use Atualizar situação.";
}
```

`PurchaseInvoicesConfirmService` ganha `IPurchaseInvoiceErpDocument? erp = null` no fim do construtor. Fluxo novo de `ExecuteAsync` (o que não aparece aqui fica como está):

1. `await using var held = erp is null ? null : await erp.LockAsync(key);` — antes de ler o documento.
2. Leitura e validações existentes, na ordem de hoje, até carregar `lines`.
3. `var posts = erp is not null && await erp.PostsOnConfirmAsync(invoice);` e, se `posts`, `await erp.EnsureCanPostAsync(invoice, lines);` — depois das validações do Siagro, antes de qualquer `Enqueue`.
4. Se `posts`: `await db.BeginTransactionAsync();`. Os efeitos existentes (títulos, situação, contabilidade) rodam como hoje; **por último**, `await erp.PostAsync(invoice, lines, userName);`, depois `SaveChangesAsync`, `CommitAsync` e `erp.PostSavedAsync(invoice)`.
5. Qualquer exceção com `posts`: `await erp.PostNotSavedAsync(invoice, e); await db.RollbackAsync(); throw;`.
6. Sem `posts`: exatamente o código de hoje (um `SaveChangesAsync`, sem transação).

A transação existe **só** no documento acompanhado: é o que mantém o STANDALONE e o não acompanhado como hoje (a spec §8 pede a transação para a chamada da porta; fora dela nada muda).

`SapPurchaseInvoicePostService`:
- `LockAsync`: `emissionLock.AcquireEmissionLockAsync(key)`; `DefaultException` (trava tomada) vira `BusyMessage`.
- `PostsOnConfirmAsync`: `gate.IsSapB1 && PurchaseInvoiceSapTracking.IsTrackedKind(invoice) && await gate.IsThirdPartyEntryActiveAsync(invoice.BranchCode)`.
- `EnsureCanPostAsync`: `options.WriteBlockReason` → recusa; `SapPurchaseInvoicePostingRules.Ensure` (CNPJ/CPF do fornecedor por `partners`, unidades por `reader.InventoryUomsAsync`, hoje por `SapSalesInvoiceIssueService.BrasiliaToday(clock)`); duplicidade: qualquer nota de `reader.FindLiveBySupplierNoteAsync` → `DuplicateMessage` com número, série e `DocNum`. Falha de leitura do banco do SAP (`DbException`/`TimeoutException`) → `SapSalesInvoiceDraftService.SapReadFailedMessage`, nada lançado.
- `PostAsync`, nesta tarefa (sem tentativa anterior; a Task 7 põe a sonda na frente):
  1. Referência `SapDocumentRequestLog.NewReference()`; pedido `CreateDraft` do tipo `PurchaseInvoice`; `sap.CreateDraftAsync(Build(...))`. Recusa do SAP → pedido `Failed` com a mensagem do SAP, relança.
  2. `SapPurchaseInvoiceTotalCheck.Evaluate` (utilizações sem cobrança por `reader.FreeOfChargeUsagesAsync`). Divergência → apaga o esboço: apagou, pedido `Failed` com a mensagem; não apagou, pedido `Succeeded` com o esboço e a mensagem (fica para a limpeza de órfãos); recusa.
  3. Pedido de criação `Succeeded` com o esboço (estrito, como na venda).
  4. `core.ConvertDraftAsync(target, draftEntry, reference, userName, beforeNewConversion)`, com `target = new SapDraftTarget(invoice.Key, invoice.CardCode, SapMarketingDocument.PurchaseInvoice, NoDraftMessage, UnconfirmedMessage)` e `beforeNewConversion` = a duplicidade **de novo**; achou → apaga o esboço (pedido `DeleteDraft`) e recusa com `DuplicateMessage`. Recusa definitiva da efetivação → o núcleo já fecha o pedido `Failed`; o esboço é apagado (melhor esforço) e a mensagem do SAP sobe.
  5. Leitura de volta: `reader.FindByDocEntryAsync(found.DocEntry)` e `reader.ReadLineTaxesAsync`. Grava `SapDraftEntry`, `SapDocEntry`, `SapDocNum`; por linha (casada por `LineNum` = posição em `Ordered`, conferindo o `ItemCode`): `Cfop`, `SapTaxCode`, `CstIcms`, `CstPis`, `CstCofins` e base/alíquota/valor de ICMS, PIS e COFINS. `PurchaseInvoiceSapTracking.ClearPending`. Falha da leitura ou linha que não casa: a confirmação **segue** (a nota existe) com `SetPending(TaxReadFailedMessage)`.
  6. Depois da leitura: se `FindLiveBySupplierNoteAsync` devolve outra nota viva além da nossa → `SetPending(TwoLiveNotesMessage)` (a confirmação segue: a nota existe).
  7. Memoriza na instância (escopo da requisição) o pedido de efetivação, o esboço e a nota. `PostSavedAsync` fecha-o `Succeeded` com esboço e nota; `PostNotSavedAsync`, havendo nota memorizada, fecha-o `Unknown` com esboço, nota e `SaveFailedMessage`; sem nota memorizada, não faz nada.

- [ ] **Step 1: testes que falham** (serviço com `FakeSapServiceLayerClient`, `SapLookupTestContext` e trava falsa — subclasse de `NfeNumberReservationService` que sobrescreve `AcquireEmissionLockAsync`):
  - `Confirm_posts_one_purchase_invoice_and_stores_number_and_taxes`: um esboço `oPurchaseInvoices`, uma efetivação; documento `Confirmed` com `SapDraftEntry`, `SapDocEntry`, `SapDocNum`; linha com `Cfop "1102"`, `SapTaxCode "1102-F01"`, ICMS/PIS/COFINS lidos; dois pedidos (`CreateDraft`, `ConvertDraft`) `Succeeded`.
  - `Free_of_charge_shipment_confirms_with_zero_total` (utilização 56, `DocTotal` 0).
  - **Anti-objetivo:** `Note_already_typed_in_sap_is_refused_and_nothing_is_created`: nota viva do mesmo fornecedor/número/série em OPCH → `DuplicateMessage` com o `DocNum`, `CreateAttempts == 0`, documento Pendente, nenhum título nem lançamento gravado. `Cancelled_note_and_reversal_row_are_not_duplicates` (`'Y'` e `'C'`) → confirma.
  - **Review Focus 2:** `Note_typed_in_sap_between_check_and_convert_deletes_the_draft_and_refuses`: leitor de teste (subclasse de `SapPurchaseInvoiceReader`) que devolve vazio na primeira chamada de `FindLiveBySupplierNoteAsync` e a nota digitada na segunda → `DuplicateMessage`, `ConvertedDrafts` vazio, `DeletedDrafts` com o esboço, documento Pendente. `Second_live_note_after_posting_confirms_with_visible_warning`: a segunda nota entra em OPCH pelo gancho `BeforeConvert` do falso (tarde demais para a reconferência) → `Confirmed` com a nossa nota e `SapPendingReason` começando por "Há mais de uma nota de entrada viva", citando as duas.
  - `Total_mismatch_deletes_the_draft_and_refuses_with_both_values`; com a exclusão falhando, o pedido fica `Succeeded` com o esboço.
  - `Sap_refusal_on_create_keeps_pending_and_shows_the_sap_message`: `LastErrorAsync(key, PurchaseInvoice)` devolve a mensagem do SAP. `Sap_refusal_on_convert_keeps_pending_and_deletes_the_draft` (mensagem de período fechado no SAP).
  - Cada recusa de `SapPurchaseInvoicePostingRules` chega ao usuário pelo Confirmar com `CreateAttempts == 0`.
  - `Write_blocked_refuses_before_any_read_or_write`.
  - `Tax_read_failure_still_confirms_with_warning`.
  - **Anti-objetivo (nada muda fora do alcance):** emissão própria, CT-e, complemento, devolução, filial desligada, empresa não padrão e `SapWarehouseCode` em branco confirmam como hoje com `CreateAttempts == 0` e sem `BeginTransactionAsync` (unidade de trabalho de teste que conta as chamadas: `Support/CountingUnitOfWork` se já contar transações, senão um decorador no próprio arquivo de teste); com `NullPurchaseInvoiceErpDocument` idem. `PurchaseInvoicesLifecycleTests`, `PurchaseInvoicesConfirmSupplierNfeTests` e os demais testes de compra existentes passam **sem edição**.
  - Registro: STANDALONE resolve `NullPurchaseInvoiceErpDocument`; SAPB1 (`AddSapServices().AddSapPurchaseInvoiceDocument().AddApplicationServices()`, provider montado como em `SapFiscalAddonRegistrationTests`) resolve `SapPurchaseInvoicePostService`, `SapPurchaseInvoiceReader` e um `PurchaseInvoicesConfirmService`.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~PurchaseInvoice"`, `~Tests.Sap`.
- [ ] **Step 5: commit** `feat(sap): confirmar o documento de entrada lança a nota no SAP`.

### Task 7: Confirmar depois de resultado incerto — adoção, tempo mínimo, nunca duas notas

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoicePostService.cs`, `SapDocumentRequestLog.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseInvoicePostUncertainTests.cs`, acréscimo em `SiagroB1.Application.Tests/Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`

**Interfaces — Produces:**

```csharp
// SapDocumentRequestLog
/// Último pedido CreateDraft do documento cujo ciclo segue aberto: Status != Failed e sem pedido DeleteDraft ou
/// CancelInvoice Succeeded com a mesma referência e o mesmo documento.
public Task<SapDocumentRequest?> LastOpenCreateAsync(Guid documentKey, SapRequestDocumentType documentType);

// SapPurchaseInvoicePostService
public const string CreateUnconfirmedMessage =
    "O SAP não respondeu a tempo ao criar o esboço da nota de entrada. Aguarde alguns minutos e confirme de novo.";
public const string NoteMismatchMessage =
    "A nota de entrada {0} já lançada no SAP para este documento é a NF {1} série {2}, total {3:C2}: ajuste o documento ou cancele a nota no SAP.";
internal sealed record PreviousAttempt(SapDocumentRequest Create, int? DraftEntry, SapPurchaseInvoiceRef? LiveNote, SapDraftState DraftState);
internal Task<PreviousAttempt?> ProbePreviousAttemptAsync(PurchaseInvoice invoice);
```

O ponteiro do esboço não sobrevive ao rollback do Siagro; quem sobrevive é o pedido (escopo próprio). Por isso a sonda parte do registro, não do documento. `ProbePreviousAttemptAsync` roda no começo de `EnsureCanPostAsync` (para a duplicidade não recusar a nossa própria nota) e de `PostAsync`:

- Sem ciclo aberto (`LastOpenCreateAsync` nulo) → nada; segue o caminho da Task 6.
- Esboço do ciclo: o do pedido (`SapDraftEntry`) ou, sem ele (timeout na criação), o achado por `sap.FindDraftByReferenceAsync(reference, cardCode, PurchaseInvoice)`.
- Nota do ciclo: pelo `draftKey` (`FindPurchaseInvoicesByDraftKeyAsync`, primeira de `LiveInvoices`) quando o esboço é conhecido; senão pela referência (`FindDocumentByReferenceAsync`). Nos dois casos o `DocEntry` achado é relido por `reader.FindByDocEntryAsync` e só vale com `IsLive` (a busca pela referência devolve a original cancelada quando ela é a única).
- **Nota viva** → adota: número e série iguais aos do documento e total dentro da tolerância (regra da Task 4), senão `NoteMismatchMessage`; adotando, segue direto para a leitura de volta (passos 5–7 da Task 6) sob um pedido `ConvertDraft` de adoção. **Nada é criado nem efetivado.** A duplicidade ignora o `DocEntry` adotado.
- **Só o esboço aberto** → se o último `ConvertDraft` dessa referência está `Pending`/`Unknown` e não passou o tempo mínimo (`HasSettled`), recusa `UnconfirmedMessage`. Senão: esboço com `SequenceSerial`/`SeriesString` iguais aos do documento **e** total conferindo → efetiva pelo núcleo; diferente (o documento foi editado depois da tentativa) → apaga (pedido `DeleteDraft`; depois do DELETE procura a nota pelo `draftKey` — achou, trata como nota viva) e cria outro.
- **Nada no SAP** → pedido de criação `Pending`/`Unknown` sem o tempo mínimo: recusa `CreateUnconfirmedMessage`; com o tempo mínimo: fecha o pedido antigo `Failed` ("a criação não aconteceu") e cria outro.
- Falha da Service Layer ou do banco do SAP durante a sonda → `UnconfirmedMessage`, nada gravado.

Timeout na criação (`SapResultUnknownException`): procura o esboço pela referência na hora; achou → segue; não achou → pedido `Unknown`, recusa `CreateUnconfirmedMessage`. Timeout na efetivação: o núcleo já deixa o pedido `Unknown` e devolve `UnconfirmedMessage`.

- [ ] **Step 1: testes que falham** — **anti-objetivo "nunca duas notas"**: todo teste termina com `Assert.True(fake.ConvertedDrafts.Count <= 1)` somando as tentativas:
  - **Review Focus 1:** `Note_posted_but_save_failed_is_adopted_by_the_next_confirm`: `SaveChanges` falha depois do `PostAsync` (unidade de trabalho que lança) → mensagem do erro, pedido `Unknown` com a nota e `SaveFailedMessage` em `LastErrorAsync`; segundo Confirmar → `Confirmed` com a **mesma** nota, `CreateAttempts == 1`, `ConvertedDrafts.Count == 1`.
  - `Timeout_on_convert_then_note_found_is_adopted_without_converting_again` (`ConvertThenFailWith`).
  - `Timeout_on_convert_within_settle_time_refuses_and_writes_nothing`; passado o tempo com o esboço ainda aberto → efetiva uma vez.
  - `Timeout_on_create_then_draft_found_by_reference_is_converted_once` (`CreateAttempts == 1`).
  - `Timeout_on_create_and_nothing_found_waits_the_settle_time_then_creates_one`.
  - `Leftover_draft_of_an_edited_document_is_deleted_and_recreated` (número trocado depois da tentativa): um DELETE, um esboço novo, uma efetivação.
  - `Live_note_with_another_number_is_refused_with_NoteMismatchMessage`, documento Pendente.
  - `Second_request_while_the_first_holds_the_lock_is_refused` → `BusyMessage`, nenhuma chamada ao falso.
  - `Probe_failure_refuses_without_writing` (`FailFindPurchaseInvoiceWith`).
  - `Confirm_after_reverse_starts_a_new_cycle`: ciclo encerrado por `CancelInvoice Succeeded` não é sondado (preparado à mão no registro).
  - Tradução: `LastOpenCreateAsync` com o provedor SqlServer e `ToQueryString()`.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~SapPurchaseInvoice"`, `~Tests.Sap`.
- [ ] **Step 5: commit** `feat(sap): confirmar de novo adota a nota de entrada já lançada`.

### Task 8: Estornar, Cancelar e Excluir

**Files:**
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/IPurchaseInvoiceErpDocument.cs`, `PurchaseInvoicesReverseConfirmService.cs`, `PurchaseInvoicesCancelService.cs`, `PurchaseInvoicesDeleteService.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoicePostService.cs`
- Test: `SiagroB1.Application.Tests/PurchaseInvoices/PurchaseInvoicesReverseSapTests.cs`, `PurchaseInvoicesCancelSapTests.cs`, `PurchaseInvoicesDeleteSapTests.cs`

**Interfaces — Produces:**

```csharp
// IPurchaseInvoiceErpDocument (e o nulo: no-op)
/// Cancela a nota de entrada do documento no ERP (invoice.SapDocEntry). Só fala com o ERP: quem limpa o documento é o chamador.
Task CancelAsync(PurchaseInvoice invoice, string userName);
/// Exclusão do documento Pendente: apaga o esboço aberto que uma tentativa deixou; nota viva recusa.
Task DeleteLeftoverDraftAsync(PurchaseInvoice invoice, string userName);

// SapPurchaseInvoicePostService
public const string CancelUnconfirmedMessage =
    "O SAP não confirmou o cancelamento da nota de entrada. Use Atualizar situação e tente de novo.";
public const string LiveNoteOnDeleteMessage =
    "Há uma nota de entrada lançada no SAP para este documento: confirme o documento ou cancele a nota no SAP antes de excluir.";

// PurchaseInvoicesReverseConfirmService
public Task ExecuteAsync(Guid key, string userName, bool sapAlreadyCancelled = false);
```

Os três serviços ganham `IPurchaseInvoiceErpDocument? erp = null` no fim do construtor e tomam `erp.LockAsync(key)` antes de ler o documento. "Acompanhado" aqui é `erp is not null && invoice.SapDocEntry is not null`.

- **Estornar** (`ExecuteAsync`): regras existentes, na ordem de hoje. Não acompanhado: código de hoje. Acompanhado: `BeginTransactionAsync`; efeitos existentes (títulos, contabilidade, situação); **por último** `if (!sapAlreadyCancelled) await erp.CancelAsync(invoice, userName);` e `PurchaseInvoiceSapLock.ClearSapDocument(invoice, lines)`; `SaveChangesAsync`; `CommitAsync`. Exceção → `RollbackAsync` e relança. `sapAlreadyCancelled` é da sincronização (Task 10): mesmas regras, sem chamar o SAP.
- **Cancelar**: documento Confirmado e acompanhado → o mesmo passo (`CancelAsync` + `ClearSapDocument`) por último, dentro de uma transação, depois o cancelamento como hoje. Pendente → não toca o SAP (resto de esboço fica para a limpeza de órfãos).
- **Excluir**: `await erp.DeleteLeftoverDraftAsync(invoice, userName)` depois das guardas existentes e antes de remover.
- `CancelAsync` (SAP): `WriteBlockReason` → recusa. Pedido `CancelInvoice` do tipo `PurchaseInvoice` com a referência do ciclo (`LastOpenCreateAsync`; sem ela, uma nova). `sap.CancelDocumentAsync(PurchaseInvoice, docEntry)`:
  - sucesso (o cliente já trata "-5002 + `Cancelled = tYES`" como sucesso) → pedido `Succeeded`;
  - `DefaultException` (título pago, período fechado) → pedido `Failed` com a mensagem do SAP, relança;
  - sem resposta → relê OPCH: `Canceled == "Y"` → `Succeeded`; senão pedido `Unknown` e `CancelUnconfirmedMessage`.
- `DeleteLeftoverDraftAsync` (SAP): sonda da Task 7. Nota viva → `LiveNoteOnDeleteMessage`. Esboço aberto → apaga (pedido `DeleteDraft`), procura a nota pelo `draftKey` depois do DELETE (achou → `LiveNoteOnDeleteMessage`). Pedido incerto sem o tempo mínimo → `UnconfirmedMessage`. Sem ciclo aberto → nada.

- [ ] **Step 1: testes que falham:**
  - `Reverse_cancels_the_note_once_and_returns_to_pending`: `CancelledPurchaseInvoices == [docEntry]`; documento `Pending`, campos do SAP e imposto da linha limpos; editar e confirmar de novo cria **outro** esboço (referência nova) e outra nota.
  - **Review Focus 5:** `Sap_refusal_keeps_the_document_confirmed_with_nothing_undone`: "outra compra" com títulos, SAP recusa ("título já pago") → relido de um contexto novo: `Confirmed`, `SapDocEntry` intacto, títulos ativos, sem lançamento de estorno; `LastErrorAsync` com a mensagem do SAP. O mesmo com mensagem de período fechado no SAP.
  - `Siagro_rule_refusal_never_calls_sap` (mês do estoque fiscal fechado; contra-nota válida) → `CancelledPurchaseInvoices` vazio.
  - `Unknown_cancel_result_with_note_cancelled_in_sap_proceeds`; `…with_note_still_alive_refuses_and_stays_confirmed`.
  - `Reverse_of_a_document_confirmed_before_tracking_never_calls_sap` (`SapDocEntry` nulo, SAPB1, filial ligada).
  - Cancelar: Confirmado acompanhado → nota cancelada no SAP, documento `Cancelled`, campos limpos; SAP recusa → continua `Confirmed`; Pendente → nenhuma chamada.
  - Excluir: esboço aberto de tentativa anterior → apagado e documento excluído; **nota viva → recusa e o documento continua** (anti-objetivo); sem ciclo → nenhuma chamada.
  - STANDALONE: os testes existentes de estorno/cancelamento/exclusão passam **sem edição**.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~PurchaseInvoice"`, `~StorageCustody`, `~StorageReturn`, `~Nfe` (os manipuladores da NF-e própria constroem os mesmos serviços).
- [ ] **Step 5: commit** `feat(sap): estornar e cancelar o documento de entrada cancelam a nota no SAP`.

### Task 9: Limpeza de esboços órfãos conhece a nota de entrada

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapDraftOrphanCleaner.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapDraftOrphanCleanerPurchaseInvoiceTests.cs`, acréscimo em `SapPurchaseInvoiceQueriesSqlTranslationTests.cs`

Mudanças:
- Candidatos: o filtro de `DocumentType` inclui `PurchaseInvoice`. O teste "esboço atual de algum documento" e a leitura do documento (`CardCode`, `SapDraftEntry`, `SapDocEntry`, `InvoiceNumber`) passam a ser por tipo: `PurchaseInvoices` para o tipo novo, `SalesInvoices` para os dois de saída — nunca uma tabela pela outra.
- Tipo novo com documento existente: o pedido só é tratado com a trava `nfe:{DocumentKey}` tomada (parâmetro opcional novo `NfeNumberReservationService? emissionLock = null`); trava ocupada → o pedido fica para a próxima rodada, sem log de erro. É o que impede a limpeza de apagar o esboço que um Confirmar está prestes a efetivar.
- Demais ramos (nota achada, nota sem documento, esboço atual, nada no SAP, exclusão) iguais, com a nota procurada em `PurchaseInvoices` e pelo `draftKey` de OPCH.

- [ ] **Step 1: testes que falham:** esboço órfão de nota de entrada com mais de 15 minutos é apagado (procurado entre os esboços `oPurchaseInvoices`) e ganha o pedido `DeleteDraft Succeeded`; esboço que virou nota (referência ou `draftKey` em OPCH) nunca é apagado e o pedido recebe o `SapDocEntry`; esboço igual ao `SapDraftEntry` de um Documento de Entrada não é candidato; documento com a trava tomada → nada apagado nesta rodada, candidato na próxima; pedido de nota de entrada nunca procura em `Invoices`/`CreditNotes` (`InvoiceLookups == 0`, `CreditMemoLookups == 0`); a consulta de candidatos traduz no provedor SqlServer.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~SapDraftOrphanCleaner"` (os dois arquivos existentes **sem edição**).
- [ ] **Step 5: commit** `feat(sap): limpeza de esboços órfãos da nota de entrada`.

### Task 10: Sincronização do Documento de Entrada e "Atualizar situação"

**Files:**
- Create: `SiagroB1.Domain/Dtos/Sap/PurchaseInvoiceSapStatusDto.cs`
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceSyncService.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs` (uma chamada na rodada)
- Modify: `SiagroB1.Web/Program.cs` (bloco SAPB1: `AddScoped<SapPurchaseInvoiceSyncService>()`)
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseInvoiceSyncServiceTests.cs`, `SapInvoiceSyncPurchaseBranchTests.cs`, acréscimos em `SapPurchaseInvoiceQueriesSqlTranslationTests.cs` e `PurchaseInvoiceErpDocumentRegistrationTests.cs`

**Interfaces — Produces:**

```csharp
public sealed record PurchaseInvoiceSapStatusDto(string InvoiceStatus, int? SapDocEntry, int? SapDocNum, string? SapPendingReason);

public class SapPurchaseInvoiceSyncService(AppDbContext context, SapPurchaseInvoiceReader reader,
    IServiceScopeFactory scopes, ICompanyContext companyContext, ISapInvoiceSyncLock syncLock, TimeProvider clock,
    ILogger<SapPurchaseInvoiceSyncService> logger, SapDocumentRequestLog? requests = null,
    ISapServiceLayerClient? serviceLayer = null, SapServiceLayerOptions? serviceLayerOptions = null)
{
    public const string CancelledInSapMessage =
        "A nota de entrada foi cancelada no SAP em {0:dd/MM/yyyy}: confira e confirme de novo, ou cancele o documento.";
    public const string CancelledButKeptMessage =
        "A nota de entrada foi cancelada no SAP em {0:dd/MM/yyyy}, mas o documento continua Confirmado: {1}";
    public const string NoteNotFoundMessage = "A nota de entrada {0} não foi localizada no SAP: confira no SAP.";
    public const string LiveNoteNotConfirmedMessage =
        "Há uma nota de entrada lançada no SAP para este documento (nota {0}), mas a confirmação não foi concluída: {1} Confirme o documento ou cancele a nota no SAP.";
    public const string NotPostedBySiagroMessage =
        "Este documento não foi lançado pelo Siagro no SAP: não há situação a atualizar.";

    /// Chamado pela rodada, que já tem a trava da empresa.
    public Task SyncAllAsync(CancellationToken ct);
    /// "Atualizar situação": toma a trava da empresa (mensagens BusyMessage/LockUnavailableMessage de SapInvoiceSyncService).
    public Task<PurchaseInvoiceSapStatusDto> RefreshOneAsync(Guid purchaseInvoiceKey, CancellationToken ct = default);
}
```

`SapInvoiceSyncService.ExecuteAsync`: depois do laço dos documentos de saída e antes de `CleanOrphanDraftsAsync`, `await RunInCompanyScopeAsync(sp => sp.GetService<SapPurchaseInvoiceSyncService>()?.SyncAllAsync(ct) ?? Task.CompletedTask)` dentro de `try/catch` (falha só vai para o log; a rodada carimba como hoje). O construtor de `SapInvoiceSyncService` não muda.

Cada documento é tratado no próprio escopo, sempre sob a trava `nfe:{Key}`, que é de sessão e **não é reentrante**: quando a sincronização delega a `PurchaseInvoicesConfirmService`/`PurchaseInvoicesReverseConfirmService`, são eles que a tomam (a sincronização não a segura em volta da chamada); quando ela mesma grava (aviso, releitura do imposto), toma-a por `IPurchaseInvoiceErpDocument.LockAsync` do escopo e relê o documento depois. Trava ocupada (`SapPurchaseInvoicePostService.BusyMessage`: um Confirmar ou Estornar em andamento) → o documento é pulado nesta rodada, sem aviso e sem log de erro.

- **A. Confirmado com `SapDocEntry`** (leitura de OPCH em lotes por `FindByDocEntriesAsync`):
  - nota viva → tira o aviso de A que houver; se alguma linha está sem `SapTaxCode`, lê o imposto de novo e tira o `TaxReadFailedMessage`;
  - nota não achada → `SetPending(NoteNotFoundMessage)`; o documento fica como está;
  - `Canceled == "Y"` → `PurchaseInvoicesReverseConfirmService.ExecuteAsync(key, SapInvoiceSyncService.SyncUser, sapAlreadyCancelled: true)`. Deu certo → documento Pendente e, numa gravação seguinte, `SetPending(CancelledInSapMessage)`. `DefaultException` → continua Confirmado com `SetPending(CancelledButKeptMessage)` (data + motivo); a cada rodada tenta de novo; o texto igual não regrava e `SapPendingAt` guarda a primeira detecção. A data é `OPCH.UpdateDate` da nota; nula → o dia da detecção. **A Service Layer nunca é chamada neste ramo.**
- **B. Pendente com ciclo aberto** (pedido `CreateDraft`/`ConvertDraft` do tipo `PurchaseInvoice` não `Failed`, mais velho que `ConversionSettleTime`, documento existente e Pendente): procura a nota viva como a sonda da Task 7 (pelo `draftKey` por SQL; pela referência só com a Service Layer disponível e liberada). Achou → `PurchaseInvoicesConfirmService.ExecuteAsync(key, SyncUser)` (a confirmação adota; `enforceAccountingAssignment` falso, como os fluxos do sistema); recusa → continua Pendente com `SetPending(LiveNoteNotConfirmedMessage)`. Não achou → nada (o esboço é da limpeza de órfãos).
- Documento sem `SapDocEntry` e sem ciclo aberto nunca é lido nem tocado.
- `RefreshOneAsync`: o mesmo para um documento. Documento que não é do tipo acompanhado, ou sem `SapDocEntry` e sem ciclo aberto → `NotPostedBySiagroMessage`. Banco do SAP fora do ar → `SapInvoiceSyncService.SapUnavailableMessage`. Trava do documento ocupada → `SapPurchaseInvoicePostService.BusyMessage`.

- [ ] **Step 1: testes que falham:**
  - `Note_cancelled_in_sap_returns_the_document_to_pending_with_the_warning`: `Pending`, campos do SAP limpos, `SapPendingReason` = `CancelledInSapMessage` com a data de `UpdateDate`; `CancelledPurchaseInvoices` vazio e nenhuma chamada ao falso.
  - `Note_cancelled_in_sap_with_closed_fiscal_month_stays_confirmed_with_the_reason`: `Confirmed`, `SapDocEntry` intacto, motivo com o texto da guarda; segunda rodada: mesmo texto, `SapPendingAt` igual; mês reaberto → terceira rodada devolve a Pendente.
  - **Review Focus 5 (inverso):** `Reverse_done_in_sap_but_not_saved_in_siagro_is_healed`: Confirmado com nota `'Y'` → Pendente.
  - `Reversal_row_is_never_the_note` (`'C'` com outro `DocEntry`); `Live_note_is_left_alone_and_stale_warning_is_cleared`; `Missing_note_gets_NoteNotFoundMessage`.
  - **Anti-objetivo (nota viva com Pendente):** `Pending_document_with_live_note_is_confirmed_by_adoption` (pedido `Unknown` antigo; `ConvertedDrafts` vazio, `CreateAttempts == 0`); `Pending_document_with_live_note_and_refused_confirm_gets_a_visible_warning` (chave de outro fornecedor depois da edição) → `LiveNoteNotConfirmedMessage`.
  - **Review Focus 1:** pedido incerto recente (menos de 5 minutos) não é tratado pela rodada.
  - `Document_locked_by_a_confirm_is_skipped_this_round` (sincronização × Confirmar) → nada alterado, tratado na rodada seguinte.
  - `Document_confirmed_before_tracking_is_never_read` (Confirmado, `SapDocEntry` nulo) e STANDALONE: o serviço não é registrado.
  - `RefreshOneAsync`: cancelada → DTO com `InvoiceStatus "Pending"` e o aviso; não acompanhado → `NotPostedBySiagroMessage`; trava da empresa ocupada → `SapInvoiceSyncService.BusyMessage`; relê o imposto que faltava.
  - Rodada: `SapInvoiceSyncService.ExecuteAsync` chama o ramo da compra e, com ele lançando, ainda grava `InvoiceSyncLastRunAt`; os testes existentes da sincronização passam **sem edição**.
  - Tradução no provedor SqlServer das duas consultas de candidatos (A e B). Provider: SAPB1 resolve `SapPurchaseInvoiceSyncService`.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~Tests.Sap"` inteiro.
- [ ] **Step 5: commit** `feat(sap): sincronização do documento de entrada com a nota do SAP`.

### Task 11: Ações da tela — "Atualizar situação" e último erro do SAP

**Files:**
- Create: `SiagroB1.Web/Actions/Sap/PurchaseInvoicesRefreshSapStatusController.cs`, `SiagroB1.Web/Functions/PurchaseInvoices/PurchaseInvoicesSapLastErrorController.cs`
- Modify: `SiagroB1.Web/ODataConfig/ODataConfigurations.cs`
- Test: `SiagroB1.Application.Tests/Sap/PurchaseInvoicesSapControllersTests.cs`, `SiagroB1.Application.Tests/Sap/PurchaseInvoiceSapEdmTests.cs`

**Interfaces — Produces:**

```csharp
// POST odata/PurchaseInvoicesRefreshSapStatus   corpo { "Key": guid }  →  PurchaseInvoiceSapStatusDto
public class PurchaseInvoicesRefreshSapStatusController(SapPurchaseInvoiceSyncService? sync = null) : ODataController
// sem o serviço (STANDALONE): 400 com SalesInvoicesRefreshSapStatusController.SapOnlyMessage; Key ausente: 400;
// NotFoundException: 404; DefaultException: 400 com a mensagem.

// GET odata/PurchaseInvoicesSapLastError(Key={key})  →  string
public class PurchaseInvoicesSapLastErrorController(SapDocumentRequestLog? log = null) : ODataController
// log.LastErrorAsync(key, SapRequestDocumentType.PurchaseInvoice); sem o registro (STANDALONE): "".

// EDM: Action "PurchaseInvoicesRefreshSapStatus" (Parameter<Guid>("Key"), Returns<PurchaseInvoiceSapStatusDto>),
//      Function "PurchaseInvoicesSapLastError" (Parameter<Guid>("Key"), Returns<string>), como as duas de SalesInvoices.
```

- [ ] **Step 1: testes que falham:** as respostas acima, uma por linha; o último erro devolve a mensagem do SAP de um pedido `Failed` do tipo `PurchaseInvoice` e **não** a de um pedido de saída com a mesma chave; depois de um pedido `Succeeded`, vazio. EDM: a ação, a função, o tipo complexo e as propriedades `SapDraftEntry`, `SapDocEntry`, `SapDocNum`, `SapPendingReason`, `SapPendingAt` em `PurchaseInvoice` e `SapTaxCode` em `PurchaseInvoiceItem`.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar.** `--filter "FullyQualifiedName~PurchaseInvoicesSap|FullyQualifiedName~Edm"`; `dotnet build SiagroB1.sln`; suíte inteira `dotnet test SiagroB1.Application.Tests`.
- [ ] **Step 5: commit** `feat(sap): atualizar situação e último erro do SAP no documento de entrada`.

### Task 12: Frontend do Documento de Entrada em SAPB1 (repo `siagro-b1-frontend`)

Criar o worktree `C:\Projetos\SiagroB1\worktrees\gac-1226-third-party-entry\frontend` a partir de `main`, no branch `feature/gac-1226-sap-third-party-entry`, com `yarn install` próprio (sem junção de `node_modules`).

**Files:**
- Modify: `webapp/helpers/PurchaseInvoiceNfeHelpers.ts`, `webapp/model/ServerRoutes.ts`
- Modify: `webapp/view/purchaseInvoices/Detail.view.xml`, `webapp/controller/purchaseInvoices/Detail.controller.ts`, `webapp/view/purchaseInvoices/fragments/ItemFiscalDialog.fragment.xml`
- Test: `webapp/test/unit/helpers/PurchaseInvoiceNfeHelpers.qunit.ts`

**Interfaces:**
- Consumes: `POST /odata/PurchaseInvoicesRefreshSapStatus`, `GET /odata/PurchaseInvoicesSapLastError(Key=…)`, propriedades novas do documento e da linha (Task 11); `ui>/sapMode` (já preenchido pelo `BaseController`).
- Produces:

```ts
// ServerRoutes
purchaseInvoicesRefreshSapStatus: '/odata/PurchaseInvoicesRefreshSapStatus',
purchaseInvoicesSapLastError: (key: string): string => `/odata/PurchaseInvoicesSapLastError(Key=${key})`,

// PurchaseInvoiceNfeHelpers — funções puras; sapMode tri-state como em NfeHelpers (undefined = não oferece nada)
export type PurchaseSapFields = { InvoiceStatus?: string; IssuerType?: string; InvoiceType?: string;
  TaxDocumentKind?: string; SapDocEntry?: number; SapDocNum?: number; SapPendingReason?: string };
export function isSapTrackedPurchase(doc: PurchaseSapFields, sapMode?: boolean): boolean;   // SAPB1 + ThirdParty + Normal + Nfe
export function sapPurchaseNoteText(doc: PurchaseSapFields, sapMode?: boolean): string;     // "Nota no SAP: 139120" ou ""
export function canRefreshPurchaseSapStatus(doc: PurchaseSapFields, sapMode?: boolean): boolean; // acompanhado e não Cancelado
export function purchaseConfirmQuestion(doc: PurchaseSapFields, sapMode?: boolean): string;
export function purchaseConfirmedMessage(sapDocNum?: number): string;
export function purchaseReversedMessage(hadSapNote: boolean): string;
export function purchaseSapRefreshMessage(outcome: { InvoiceStatus?: string; SapDocNum?: number; SapPendingReason?: string }):
  { type: "success" | "warning"; text: string };
```

Textos fixos:
- pergunta do Confirmar, acompanhado: "Confirmar este documento de entrada ? A nota de entrada será lançada no SAP."; demais: a de hoje.
- depois de confirmar: com `SapDocNum` → "Documento confirmado. Nota de entrada {n} lançada no SAP."; sem → "Documento confirmado."
- depois de estornar: com nota → "Confirmação estornada. A nota de entrada foi cancelada no SAP."; sem → "Confirmação estornada."
- Atualizar situação: com `SapPendingReason` → aviso com o próprio texto; `Confirmed` com nota → "Situação atualizada: nota de entrada {n} no SAP."; `Pending` → "Situação atualizada: o documento está pendente."

Tela (Detalhe), tudo condicionado a `ui>/sapMode === true`; em STANDALONE nada aparece nem é consultado:
- cabeçalho: `sapPurchaseNoteText`;
- faixa de erro com `ui>/sapLastError` (lido de `purchaseInvoicesSapLastError` ao abrir o documento acompanhado e depois de cada ação; limpo ao trocar de documento) e faixa de aviso com `SapPendingReason`;
- botão "Atualizar situação" (`canRefreshPurchaseSapStatus`), que chama a ação, relê o documento e mostra `purchaseSapRefreshMessage`;
- diálogo fiscal da linha: campo "Código de imposto (SAP)" com `SapTaxCode`; CFOP, CST e ICMS/PIS/COFINS já aparecem nos campos existentes;
- `onConfirm`/`onReverseConfirm` usam os textos acima (a nota é lida do documento relido depois da ação; no estorno, antes dela).
- Falha do Confirmar/Estornar: a mensagem do servidor aparece como hoje e a faixa de erro é relida.

Armadilhas já registradas: sem `<` cru em expression binding; sem `--` em comentário XML; propriedade lida só no controller (`ctx.getProperty`) precisa estar ligada em algum controle da view, senão vira late property e a leitura dá 404.

- [ ] **Step 1: testes QUnit que falham** para os sete helpers: cada combinação que tira o documento do alcance (STANDALONE, modo desconhecido, emissão própria, CT-e, complemento, cancelado) e os textos exatos acima.
- [ ] **Step 2: ver falhar** (página de testes do `yarn start`, módulo `PurchaseInvoiceNfeHelpers`).
- [ ] **Step 3: implementar.**
- [ ] **Step 4:** `yarn ts-typecheck`, `yarn lint`, `yarn ui5lint` sem erro novo; testes novos passando. O `yarn test` completo falha no limite de cobertura do repositório (pré-existente): registrar a saída, não alterar o limite.
- [ ] **Step 5: commit** (repo frontend, branch conferido) `feat(invoice): nota de entrada do SAP no documento de entrada`.

### Task 13: Verificação real

Sem código de produto. Quem executa é o controlador. Tudo registrado em relatório, com prints para o cliente.

- [ ] **Preparação.** Aplicar a migration `AddPurchaseInvoiceSapDocument` numa **cópia** do banco local (o banco local compartilhado tem migrations de outros branches). Subir Web, Gateway e o frontend do worktree; anotar os PIDs e encerrar só por eles. Antes de qualquer ação em SAPB1: conferir que `ConnectionStrings:SapDB` e o `CompanyDB` da Service Layer são `SBO_YOKOTOBI_YJ_TST` — **abortar se não forem**. Senha só por variável de ambiente.
- [ ] **SAPB1 no navegador, contra `SBO_YOKOTOBI_YJ_TST`** (spec §9), documentos marcados "TESTE SIAGRO GAC-1226":
  1. Compra p/ revenda (utilização 47), filial 3: Confirmar → nota de entrada no SAP com número, série, chave, `TaxDate` e `DocDate` certos; "Nota no SAP: n" e CFOP, código de imposto e ICMS/PIS/COFINS por linha no Siagro, iguais aos de `PCH1`/`PCH4`.
  2. Remessa de compra (utilização 56): confirma com `DocTotal = 0` no SAP.
  3. Estornar → nota cancelada no SAP, documento Pendente, imposto limpo; editar; Confirmar de novo → outra nota.
  4. Cancelar a nota pela Service Layer (ou no cliente do SAP) e usar "Atualizar situação" → documento Pendente com o aviso e a data; repetir deixando a rodada automática agir.
  5. Nota duplicada: confirmar um segundo documento com o mesmo fornecedor, número e série de uma nota viva → recusa com o `DocNum`.
  6. Recusas visíveis: unidade diferente (TON), linha com frete, data de entrada em período fechado no SAP (a mensagem do SAP aparece e fica na faixa).
  7. Cancelar um documento Confirmado → nota cancelada no SAP.
  8. Depois de tudo: nenhuma nota viva de teste no SAP além das esperadas; listar no relatório o que ficou na base.
- [ ] **Regressão STANDALONE no navegador** (`CEAGUI_SIAGRO_DEV`, cópia com a migration): Documento de Entrada de terceiro — criar, confirmar, estornar, cancelar, excluir — igual a antes, sem faixa nem botão do SAP; entrada própria com NF-e em homologação ainda emite. Em SAPB1: uma venda pela carga ainda cria o esboço e transmite (fatias 1 e 2 intactas).
- [ ] **Suítes completas:** `dotnet test SiagroB1.Application.Tests`, `dotnet test SiagroB1.Fiscal.Tests`; frontend `yarn ts-typecheck`, `yarn lint`.
- [ ] **Atualizar a seção 10 da spec** com o que o teste real respondeu (commit `docs(sap): …` no backend).
