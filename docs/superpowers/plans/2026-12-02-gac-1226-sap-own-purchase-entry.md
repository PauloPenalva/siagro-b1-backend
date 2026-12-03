# GAC-1226 fatia 4: contra-nota do produtor emitida pelo SAP — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Em SAPB1, a nota do produtor rural entra como Terceiro e fica só no Siagro; "Gerar contra-nota" cria o documento Próprio Pendente com a retenção sugerida pela última contra-nota do produtor no SAP; "Emitir NF-e" cria e efetiva a nota de entrada (OPCH) na sequência própria da filial; o add-on transmite; a sincronização acompanha a NF-e, confirma o documento na autorização, baixa XML/DANFE e cancela pelo TaxPlus.

**Architecture:** A máquina de esboço + efetivação + adoção da fatia 3 (`SapPurchaseInvoicePostService`, 1.428 linhas) é primeiro dividida (Task 1) num ciclo comum (`SapPurchaseInvoiceDocumentCycle`), na leitura de volta (`SapPurchaseInvoiceReadBack`) e nas regras do Terceiro. A contra-nota ganha montador próprio (Task 7) e um serviço de emissão próprio (`SapCounterNoteIssueService`, Task 9) atrás de uma porta nova no molde de `ISalesInvoiceNfeIssuer` (`IPurchaseInvoiceNfeIssuer`, Task 8). O retorno vem pela fonte fiscal (`ISapFiscalDocumentSource.GetForPurchaseInvoicesAsync`, lote TaxPlus tipo 18, Task 10) num ramo novo de `SapPurchaseInvoiceSyncService` (Task 11), que confirma por `PurchaseInvoicesConfirmService.ConfirmAfterNfeAsync` (Task 2) sob a trava que a própria rodada tomou. Cancelamento e XML/DANFE extraem o comum dos serviços da venda (Tasks 13–15).

**Tech Stack:** .NET 10, EF Core (SQL Server; testes InMemory), B1SLayer, xUnit; OpenUI5 + TypeScript.

**Spec:** `docs/superpowers/specs/2026-12-02-gac-1226-sap-own-purchase-entry-design.md` (a seção 4 é fato conferido no SAP de teste; o payload da seção 7 foi aprovado pelo cliente e não muda). Máquina já existente: `docs/superpowers/specs/2026-12-01-gac-1226-sap-third-party-entry-design.md` §11 e `docs/superpowers/specs/2026-11-26-gac-1226-sap-sales-invoice-issuance-design.md`.

## Global Constraints

- **Só o modo SAPB1 muda.** STANDALONE: nada muda (contra-nota, "Emitir NF-e", "Cancelar NF-e", XML e DANFE seguem pelo Siagro/SEFAZ, sem chamada ao SAP). Venda, devolução e Terceiro comum das fatias 1 a 3 não mudam de comportamento, exceto o ponto da spec §6.1 (Task 5).
- Contra-nota **acompanhada** = SAPB1 **e** `IssuerType == Own` **e** `InvoiceType == Normal` **e** `TaxDocumentKind == Nfe` **e** `ProducerInvoiceKey != null` **e** `NfeIssuanceGate.IsActiveAsync(BranchCode)` (SAPB1, empresa padrão, `IssuesNfe`, `SapNfSequenceCode` e `SapWarehouseCode` preenchidos). Estornar, excluir, cancelar, editar e a sincronização decidem por `SapDocEntry != null`.
- Terceiro **de produtor rural** (não lançado no SAP) = filial com `Branch.IssuesProducerCounterNote` **e** `OCRD.GroupCode` do parceiro ∈ `SapIntegrationSettings.RuralProducerGroupCodes`, lido **no Confirmar**. Documento já com `SapDocEntry` segue a fatia 3 para sempre.
- SAP de teste: só `SBO_YOKOTOBI_YJ_TST`. **Subagentes nunca chamam SAP, Service Layer, API do TaxPlus nem banco do SAP reais**; só o controlador, na leitura de esquema antes da Task 4 (só `SELECT`) e na Task 17.
- Nenhum campo de usuário novo no SAP: só `U_ChaveAcesso` (já existe em OPCH).
- Toda gravação pela Service Layer passa por `SapServiceLayerOptions.EnsureWritable`; os serviços novos conferem `SapServiceLayerOptions.WriteBlockReason` **antes** de qualquer leitura ou gravação e recusam com o texto dele.
- Nenhuma chave nova de appsettings (a configuração nova fica no banco, tela "Integração SAP"). Se uma se mostrar necessária: **parar e reportar** (o instalador teria de mudar junto).
- Identificadores em inglês; texto para o usuário e comentários em pt-BR. Textos fixados pela spec, verbatim: `"Esta nota já está lançada no SAP (nota de entrada {0}): a contra-nota duplicaria a entrada."`, `"Nota enviada ao SAP. Aguardando autorização."` (= `SapSalesInvoiceIssueService.SentReason`), `"Escolha a retenção (SAP) da contra-nota."`, `"Confirme emitindo a NF-e."`, `"A contra-nota foi cancelada no SAP em {0:dd/MM/yyyy}."`, justificativa 15 a 255 (`SapSalesInvoiceCancelService.JustificationLengthMessage`).
- Payload (spec §7): `DocObjectCode "oPurchaseInvoices"`, `SequenceCode = Branch.SapNfSequenceCode`, **sem** `SequenceSerial`/`SeriesString`/`SequenceModel`/`TaxCode`/documento base/retenção no cabeçalho; `TaxDate` = emissão da nota do produtor; `DocDate` = hoje (Brasília); `U_ChaveAcesso` = chave do produtor; `Comments = "SIAGRO <ref> DOC <InvoiceNumber>. REF. A NF <número do produtor sem zeros> DO DIA <dd/MM/yyyy>."`; linha com `WithholdingTaxLines: [{ "WTCode": … }]`, ou `"WTLiable": "tNO"` sem códigos na utilização `FreeChrgBP = 'Y'` e em toda linha com "Sem retenção".
- Retenção guardada em `PurchaseInvoice.SapWithholdingCodes`: `"E008,E009,E010"` (códigos aparados, maiúsculos, sem repetição, ordem alfabética), marcador `"NONE"`, vazio/nulo = não escolhido.
- Conferência do total da contra-nota: Σ `Total` das linhas **com** cobrança × `DocTotal + WTAmount` do esboço, e Σ `LineTotal` × Σ de todas as linhas; tolerância `SapSalesInvoiceDraftService.TotalTolerance` (R$ 0,01). Tempo mínimo de incerteza: `SapSalesInvoiceDraftService.HasSettled`.
- A trava `nfe:{Key}` (`NfeNumberReservationService.AcquireEmissionLockAsync`, `sp_getapplock` de sessão) **não é reentrante**: quem já a segura chama só entradas "sem trava" (`ConfirmAfterNfeAsync`, `PurchaseInvoicesCancelService.CancelAfterNfeAsync`).
- Pedidos da contra-nota no `SapDocumentRequestLog` usam `SapRequestDocumentType.PurchaseInvoice` (mesma entidade OPCH): limpeza de órfãos, sonda e "último erro" valem sem mudança.
- EF InMemory esconde LINQ que o SQL Server não traduz: toda consulta nova (AppDbContext ou SapErpDbContext) ganha teste com o provedor SqlServer e `ToQueryString()` (modelo: `SiagroB1.Application.Tests/Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`).
- **Uma migration só**, do `AppDbContext` (Task 3), com as quatro colunas, sem `UPDATE` de linha existente; commit com `DB: AddProducerCounterNoteSapSettings`. Só `dotnet ef migrations add`; **nunca** `database update` (o profile `db-migration` cai no appsettings padrão).
- Serviço novo registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapPurchaseInvoiceDocument`, `AddStandAloneServices`, `AddApplicationServices`) ou `SapFiscalAddonExtensions.AddSapFiscalAddon`, com teste que monta o provider nos dois modos (modelo: `PurchaseInvoiceErpDocumentRegistrationTests`, `SapFiscalAddonRegistrationTests`).
- Parâmetro novo em construtor existente entra **no fim e opcional** (`= null`).
- Token, senha da Service Layer e connection strings nunca em log, exceção, teste ou repositório.
- Commits: `tipo(escopo): descrição pt-BR` (tipos `feat fix refactor perf chore docs test`; escopos usados: `invoice`, `sap`), rodapés `Refs: GAC-1226`, `DB: <Migration>` quando houver, `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`, `Claude-Session: https://claude.ai/code/session_01GhxoamzPxRrQhuYkAPmsaG`. Antes de cada commit: conferir o branch `feature/gac-1226-sap-own-purchase-entry` (worktrees `C:\Projetos\SiagroB1\worktrees\gac-1226-own-entry\{backend,frontend}`), `git add` em todo arquivo novo, commit com **pathspecs explícitos**. **Nunca `git push`**, nunca merge.
- Processos: encerrar só pelo PID aberto pela própria tarefa; nunca `taskkill /IM`.
- Testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`. Teste existente só muda onde este plano diz; qualquer outro ajuste vai no relatório da tarefa com o motivo.

## Review Focus

1. **Autorizada enquanto o documento está travado ou a confirmação falha** (Confirmar/Emitir segurando `nfe:{Key}`; título recusado; mês fechado). Esperado: a rodada pula o documento sem log de erro e trata na próxima; confirmação recusada deixa `NfeStatus = Authorized`, documento Pendente e o erro em `NfeConfirmationError`, e "Concluir confirmação" refaz (Task 11).
2. **Queda entre a efetivação e a gravação do "Emitir NF-e"** (timeout, commit falhou). A NF-e pode até já estar autorizada. Esperado: o próximo "Emitir NF-e" e a rodada **adotam** a nota (sem criar nem efetivar outra) e ela segue o fluxo normal; `ConvertedDrafts.Count <= 1` somando tudo (Tasks 9 e 11).
3. **Retenção com linhas de remessa e compra na mesma nota, e "Sem retenção"**. Esperado: só as linhas com cobrança levam `WithholdingTaxLines`; a 56 vai com `WTLiable "tNO"`; "Sem retenção" põe `tNO` em todas; o total confere `DocTotal + WTAmount`, sem recusa falsa nem aceitação cega (Task 7).
4. **Configuração mudando entre a nota do produtor e a contra-nota** (filial ligada/desligada, grupo do parceiro trocado, nota do produtor já lançada no SAP pela fatia 3). Esperado: o Confirmar decide uma vez e nada é refeito depois; "Gerar contra-nota" de nota com `SapDocEntry` recusa com o texto da spec; filial desligada recusa pelo portão (Tasks 5 e 6).
5. **Contra-nota rejeitada e cancelada no SAP, depois emitida de novo**. Esperado: o documento volta a Pendente limpo com o aviso; o ciclo antigo é encerrado no registro de pedidos, então a sonda nunca adota a nota cancelada; a nova emissão cria outro esboço com outra referência (Tasks 9 e 11).

---

### Task 1: Dividir `SapPurchaseInvoicePostService` sem mudar comportamento

Refatoração pura. A suíte existente é a rede; nenhum teste muda.

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceReadBack.cs`, `SapPurchaseInvoiceDocumentCycle.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoicePostService.cs`

**Interfaces — Produces:**

```csharp
/// Leitura de volta da OPCH/PCH1/PCH4 (linhas 1163–1360 de hoje), sem estado.
internal static class SapPurchaseInvoiceReadBack
{
    internal const int CfopMaxLength = 4, SapTaxCodeMaxLength = 8, CstMaxLength = 3;
    internal const decimal QuantityTolerance = 0.005m;
    internal static bool TryApplyTaxes(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineTaxes> taxes);
    internal static (string? Cst, byte? Origin)? IcmsCstOf(string? sapCst);
    /// SameLines/SameLineSums da adoção (multiconjunto por item, quantidade e total).
    internal static bool SameLines(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineAmount> sapLines);
    internal static bool SameLineSums(IReadOnlyList<PurchaseInvoiceItem> ordered, IReadOnlyList<SapPurchaseLineAmount> sapLines);
}

/// Textos que mudam entre o Terceiro ("confirme de novo") e a contra-nota ("emita de novo", Task 9).
internal sealed record SapPurchaseInvoiceCycleTexts(string Unconfirmed, string NoDraft, string CreateUnconfirmed,
    string SaveFailed, string CancelledNote, string DraftDeleteRefused, string AdoptOnlyNoLiveNote);

/// O ciclo de uma nota de entrada no SAP para um documento do Siagro: sonda da tentativa anterior, criação com
/// conferência, exclusão guardada, efetivação pelo núcleo, adoção, memória do lançamento até a gravação, cancelamento
/// da nota e limpeza do resto de tentativa. Criado com `new` pelo serviço que o usa (sem DI), como o `SapDraftConversionCore`.
internal sealed class SapPurchaseInvoiceDocumentCycle(IUnitOfWork db, ISapServiceLayerClient sap, SapDocumentRequestLog log,
    SapServiceLayerOptions options, SapPurchaseInvoiceReader reader, TimeProvider clock, ILogger logger,
    SapInvoiceDraftKeyLookup? draftKeyLookup, SapPurchaseInvoiceCycleTexts texts)
{
    internal Task<SapPurchaseInvoicePostService.PreviousAttempt?> ProbePreviousAttemptAsync(PurchaseInvoice invoice);
    /// adoptionRefusal: nulo = pode adotar (o Terceiro confere número/série/chave; a contra-nota, a chave do produtor).
    internal Task EnsureAttemptCanContinueAsync(PurchaseInvoice invoice, SapPurchaseInvoicePostService.PreviousAttempt attempt,
        Func<SapPurchaseInvoiceRef, Task<string?>> adoptionRefusal);
    internal Task<int> CreateDraftAsync(SapDraftTarget target, SapDraftRequest draft, Func<SapDocumentResult, string?> totalCheck,
        string reference, string userName);
    internal Task<SapDocumentResult> ConvertAsync(PurchaseInvoice invoice, SapDraftTarget target, int draftEntry, string reference,
        string userName, Func<Task>? beforeNewConversion);           // memoriza o lançamento ao achar a nota
    internal Task<bool> ReplaceLeftoverDraftAsync(PurchaseInvoice invoice, SapDraftTarget target,
        SapPurchaseInvoicePostService.PreviousAttempt attempt, int draftEntry, string userName,
        Func<SapPurchaseInvoiceRef, Task<string?>> adoptionRefusal, Func<SapPurchaseInvoiceRef, Task> adopt);
    internal Task<Guid> AdoptionRequestAsync(PurchaseInvoice invoice, SapPurchaseInvoicePostService.PreviousAttempt attempt,
        SapPurchaseInvoiceRef note, string userName);                // memoriza o lançamento adotado
    internal Task FailPostedAsync(Guid requestKey, int? draftEntry, int docEntry, string message); // nota cancelada achada
    internal Task PostSavedAsync();
    internal Task<bool> PostNotSavedAsync(PurchaseInvoice invoice, Exception failure);
    internal Task CancelNoteAsync(PurchaseInvoice invoice, string userName);
    internal Task CancelNotSavedAsync(PurchaseInvoice invoice, Exception failure, string message);
    internal Task ClearLeftoverAsync(PurchaseInvoice invoice, string userName, Func<SapPurchaseInvoiceRef, string> liveNoteRefusal,
        string retryVerb, SapPurchaseInvoiceCycleLeftoverTexts leftoverTexts);
    internal Task<bool> HasPendingAttemptAsync(PurchaseInvoice invoice);
    internal Task<T> ReadSapAsync<T>(Func<Task<T>> read);
    internal Task<IReadOnlySet<int>> FreeOfChargeAsync(IReadOnlyList<PurchaseInvoiceItem> ordered);
    internal Task<Branch> BranchAsync(string? branchCode);
    internal Task<string?> VehicleStateAsync(string? truckCode);
}
```

Divisão (a lista abaixo é o contrato; o corpo é movido como está):
- **Ciclo** (`SapPurchaseInvoiceDocumentCycle`): `ProbePreviousAttemptAsync`, `LiveNoteOfAttemptAsync`, a parte genérica de `EnsureAttemptCanContinueAsync` (pedido incerto e tempo mínimo), `AdoptAsync` (só o pedido e a memória), `ReplaceLeftoverDraftAsync`, `PostSavedAsync`, `PostNotSavedAsync`, `CancelAsync`, `IsCancelledInSapAsync`, `CancelNotSavedAsync`, `ClearLeftoverAsync`, `HasPendingAttemptAsync`, `ProbeForLeftoverAsync`, `CreateDraftAsync` (a conferência vira o delegado `totalCheck`), `DiscardDraftAsync`, `DiscardDraftDetailedAsync`, `NoteOfDraftAsync`, `RecordConvertedDraftAsync`, `DiscardRefusedConversionAsync`, as marcas `DraftBecameNoteMark`/`ProbeReadFailedMark`, `ReadSapAsync`, `FreeOfChargeAsync`, `BranchAsync`, `VehicleStateAsync`, os registros `NotDeleted`, `Posted`, `Cancelled` e o `_core`.
- **Leitura de volta** (`SapPurchaseInvoiceReadBack`): `TryApplyTaxes`, `MatchByPosition`, `MatchByContent`, `SameItem`, `Fit` (três), `FitNumber`, `IcmsCstOf`, `IsDigits`, `SameLines`, `SameLineSums`, as constantes de tamanho e limite.
- **Terceiro** (fica em `SapPurchaseInvoicePostService`): implementação de `IPurchaseInvoiceErpDocument`, `PostsOnConfirmAsync`, `EnsureCanPostAsync`, `PostAsync`, `ConvertAndReadBackAsync` (com a reconferência de duplicidade como `beforeNewConversion`), `ReadBackAsync` (usa `SapPurchaseInvoiceReadBack` e `cycle.FailPostedAsync`), `AdoptionRefusalAsync` (número, série, fornecedor, chave), `SameSupplierAndKey`, `SameNumber`, `SameSeries`, `NormalizeSeries`, `EnsureNoDuplicateAsync`, `LiveNotesAsync`, `DuplicateText`, `WarnOtherLiveNotesAsync`, `TwoLiveNotesText`, `LinkedToAnotherDocumentQuery`, `TargetOf`.
- **Compatibilidade sem editar testes nem chamadores:** em `SapPurchaseInvoicePostService` ficam com o mesmo nome e valor todas as `public const` de hoje, `BusyRefusal`, `IsBusy`, o registro aninhado `PreviousAttempt`, `internal Task<PreviousAttempt?> ProbePreviousAttemptAsync(PurchaseInvoice)` (delega), e encaminhadores `internal const int CfopMaxLength = SapPurchaseInvoiceReadBack.CfopMaxLength;` (idem `SapTaxCodeMaxLength`, `CstMaxLength`, `QuantityTolerance`), `internal static bool TryApplyTaxes(...) => SapPurchaseInvoiceReadBack.TryApplyTaxes(...)`, `internal static ... IcmsCstOf(...)`. O construtor não muda. `SapPurchaseInvoiceCycleTexts` do Terceiro é montado com as constantes atuais (`UnconfirmedMessage`, `NoDraftMessage`, `CreateUnconfirmedMessage`, `SaveFailedMessage`, `CancelledNoteMessage`, `DraftDeleteRefusedMessage`, `AdoptOnlyNoLiveNoteMessage`); os textos de Excluir/Cancelar (`LiveNoteOnDeleteMessage`, `LeftoverDraftDeleteRefusedMessage`, `DraftNotDeletedMessage`, `LeftoverUnconfirmedMessage`) vão no registro `SapPurchaseInvoiceCycleLeftoverTexts` (mesmos quatro campos).
- Meta de tamanho: nenhum dos três arquivos passa de ~600 linhas; o relatório da tarefa lista as linhas de cada um.

- [ ] **Step 1: linha de base.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~PurchaseInvoice|FullyQualifiedName~Tests.Sap"` — anotar o total aprovado.
- [ ] **Step 2: dividir.** Sem teste novo.
- [ ] **Step 3: mesma suíte, mesmo total, tudo verde**; `dotnet build SiagroB1.sln` sem aviso novo; `git diff --stat -- SiagroB1.Application.Tests` **vazio**.
- [ ] **Step 4: commit** `git add SiagroB1.Application/Services/SAP/SapPurchaseInvoiceReadBack.cs SiagroB1.Application/Services/SAP/SapPurchaseInvoiceDocumentCycle.cs SiagroB1.Application/Services/SAP/SapPurchaseInvoicePostService.cs` — `refactor(sap): divide o lançamento da nota de entrada em ciclo, leitura de volta e regras do terceiro`.

### Task 2: `ConfirmAfterNfeAsync` — confirmar sem tomar a trava

**Files:**
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesConfirmService.cs`
- Modify: `SiagroB1.Application/Services/Nfe/NfeResultHandlerBase.cs`, `PurchaseInvoiceNfeResultHandler.cs`
- Test: `SiagroB1.Application.Tests/PurchaseInvoices/PurchaseInvoicesConfirmAfterNfeTests.cs`

**Interfaces — Produces:**

```csharp
// PurchaseInvoicesConfirmService
/// Para quem JÁ detém nfe:{Key} (rodada da sincronização, emissão): as mesmas regras e efeitos do ExecuteAsync, sem
/// erp.LockAsync e sem lançar nada no ERP (PostsOnConfirmAsync não é consultado). Pressupõe NfeStatus Authorized.
public Task ConfirmAfterNfeAsync(Guid key, string userName);

// NfeResultHandlerBase<TDocument>
/// O try/catch de ConfirmAsync (falha → NfeConfirmationError) com a confirmação passada por quem chama.
protected Task<NfeIssueOutcomeDto> ConfirmWithAsync(Guid key, Func<Task> confirmDocument);

// PurchaseInvoiceNfeResultHandler
/// ConfirmAsync para quem já segura a trava: confirma por ConfirmAfterNfeAsync.
public Task<NfeIssueOutcomeDto> ConfirmHeldAsync(Guid key, string userName);
```

`ExecuteAsync` passa a ser `LockAsync` + `ConfirmCoreAsync(key, userName, enforceAccountingAssignment, adoptOnly, postsToErp: true)`; `ConfirmAfterNfeAsync` chama `ConfirmCoreAsync(key, userName, false, false, postsToErp: false)` sem trava. `ConfirmAsync` da base passa a delegar a `ConfirmWithAsync(key, () => ConfirmDocumentAsync(key, userName))` (mesmo comportamento).

- [ ] **Step 1: testes que falham:**
  - `ConfirmAfterNfe_never_takes_the_lock_nor_posts`: `IPurchaseInvoiceErpDocument` de teste que conta chamadas → `LockAsync`, `PostsOnConfirmAsync`, `PostAsync` com zero chamadas; documento `Confirmed`, títulos e contabilidade como no `ExecuteAsync`.
  - `ConfirmAfterNfe_keeps_the_siagro_rules` (mês do estoque fiscal fechado → mesma recusa de `ExecuteAsync`; documento não Pendente → "Somente documento pendente pode ser confirmado.").
  - `ConfirmHeld_failure_goes_to_NfeConfirmationError`: confirmação que lança → `NfeConfirmationError` com a mensagem, `NfeStatus` intacto, documento Pendente.
  - Os testes de `PurchaseInvoiceNfeResultHandler` e `PurchaseInvoicesConfirm*` existentes passam **sem edição**.
- [ ] **Step 2: ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~PurchaseInvoicesConfirmAfterNfe"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~PurchaseInvoice|FullyQualifiedName~Nfe"`.
- [ ] **Step 5: commit** (os três arquivos + o teste) `feat(invoice): confirmar o documento de entrada sem tomar a trava da NF-e`.

### Task 3: Configuração — filial, grupos de produtor rural, retenção no documento (migration)

**Files:**
- Modify: `SiagroB1.Domain/Entities/Branch.cs` (ao lado de `SapWarehouseCode`), `SiagroB1.Domain/Entities/SapIntegrationSettings.cs`, `SiagroB1.Domain/Entities/PurchaseInvoice.cs` (ao lado de `SapPendingAt`), `SiagroB1.Domain/Models/SapIntegrationSettingsModel.cs`
- Create: migration `AddProducerCounterNoteSapSettings` em `SiagroB1.Migrations/AppContext`
- Create: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoiceSapWithholding.cs`
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoiceSapLock.cs`, `PurchaseInvoicesCreateService.cs`, `PurchaseInvoicesUpdateService.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapIntegrationSettingsService.cs`, `SiagroB1.Web/Controllers/SapIntegrationSettingsController.cs`, `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` (~linha 681)
- Test: `SiagroB1.Application.Tests/PurchaseInvoices/PurchaseInvoiceSapWithholdingTests.cs`, `SiagroB1.Application.Tests/Sap/SapIntegrationSettingsServiceTests.cs` (criar se não existir; senão acrescentar), acréscimos em `SapIntegrationSettingsEdmTests.cs`, `PurchaseInvoiceSapEdmTests.cs`

**Interfaces — Produces:**

```csharp
// Branch
/// Emite contra-nota de produtor (só SAPB1, GAC-1226 fatia 4). Padrão false.
public bool IssuesProducerCounterNote { get; set; }

// SapIntegrationSettings / SapIntegrationSettingsModel
/// Grupos de parceiro do SAP (OCRG.GroupCode) que são produtor rural, separados por vírgula ("112,113,114").
[Column(TypeName = "VARCHAR(200)")] public string? RuralProducerGroupCodes { get; set; }

// PurchaseInvoice
[Column(TypeName = "VARCHAR(100)")] public string? SapWithholdingCodes { get; set; }   // "E008,E009,E010" | "NONE" | null
[Column(TypeName = "DECIMAL(18,2)")] public decimal? SapWithheldAmount { get; set; }   // Σ PCH5, só o servidor grava

public static class PurchaseInvoiceSapWithholding
{
    public const string NoneMarker = "NONE";
    public const string NotChosenMessage = "Escolha a retenção (SAP) da contra-nota.";
    public const string InvalidMessage = "Retenção (SAP) inválida: informe códigos de retenção do SAP ou \"Sem retenção\".";
    /// Normaliza (apara, maiúsculas, sem repetição, ordem alfabética); "NONE" sozinho; vazio → null. Inválido → DefaultException.
    public static string? Normalize(string? codes);
    public static bool IsChosen(string? codes);                 // não vazio
    public static bool IsNone(string? codes);                   // == NoneMarker
    public static IReadOnlyList<string> Codes(string? codes);   // [] para null/NONE
}

// SapIntegrationSettingsService
public static IReadOnlySet<short> ParseGroupCodes(string? csv);   // números válidos; resto ignorado
// SaveAsync grava RuralProducerGroupCodes normalizado (ordem crescente, sem repetição); não numérico → DefaultException
//   "Informe os grupos de produtor rural pelos códigos do SAP."
```

Decisões:
- Formato do código de retenção: 1 a 4 caracteres alfanuméricos (`OWHT.WTCode`); "NONE" com outro código → `InvalidMessage`. A existência no `OWHT` é conferida na emissão (Task 9), não na gravação.
- `PurchaseInvoiceSapLock`: `SapWithheldAmount` entra em `HeaderFields` (zerado na criação, restaurado no PATCH/PUT, limpo em `ClearSapDocument`). `SapWithholdingCodes` **não** entra em `HeaderFields`; o create zera quando `counterNote == false`; o Update normaliza e restaura o gravado quando `SapDocEntry` original não é nulo ou o documento não está Pendente. `ClearSapDocument` não mexe nele (a escolha sobrevive à volta a Pendente).
- Controller/EDM: `SapIntegrationSettingsSave` ganha `Parameter<string>("RuralProducerGroupCodes")` **opcional** (`ODataActionParameters` ausente ou nulo = mantém o gravado; ver nota de memória "ODataActionParameters vem null"); o modelo devolve o campo.
- `Branch.IssuesProducerCounterNote` vai pelo entity set `Branchs` (o `UpdateAsync` grava a entidade inteira); STANDALONE ignora a marca. **Ruling:** a spec não pede validação cruzada; a marca não exige `IssuesNfe` na gravação — o portão (Task 6) exige os dois.
- Instalador: sem appsettings novo; nada a mudar (registrar no relatório).

- [ ] **Step 1: testes que falham:**
  - `Normalize(" e009, E008 ,e010,E008") == "E008,E009,E010"`; `Normalize("none") == "NONE"`; `Normalize("NONE,E009")` lança `InvalidMessage`; `Normalize("  ") == null`; `Normalize("E0090")` lança.
  - Create comum com `SapWithholdingCodes = "E009"` e `SapWithheldAmount = 5` → ambos nulos; create com `counterNote: true` mantém `"E009"` e zera o valor.
  - Update: Pendente sem `SapDocEntry` grava `"E008,E009"` normalizado; com `SapDocEntry` restaura o gravado; `SapWithheldAmount` sempre restaurado.
  - `SapIntegrationSettingsService.SaveAsync` com `"114, 112,113,112"` → `"112,113,114"`; `"abc"` recusa; `GetAsync` sem linha → nulo. `ParseGroupCodes("112,113,x") == {112,113}`.
  - EDM: `IssuesProducerCounterNote` em `Branch`; `SapWithholdingCodes`, `SapWithheldAmount` em `PurchaseInvoice`; parâmetro `RuralProducerGroupCodes` na ação; propriedade no tipo complexo.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~PurchaseInvoiceSapWithholding|FullyQualifiedName~SapIntegrationSettings"`
- [ ] **Step 3: implementar.** `dotnet ef migrations add AddProducerCounterNoteSapSettings --context AppDbContext --project SiagroB1.Migrations --startup-project SiagroB1.Web --output-dir AppContext`; o `Up` só tem quatro `AddColumn` (`IssuesProducerCounterNote` com `defaultValue: false`). Se o gerador trouxer qualquer outra diferença do modelo, parar e reportar (memória "Migrations hand-edited & baseline sync").
- [ ] **Step 4: ver passar**; `dotnet build SiagroB1.sln`; `--filter "FullyQualifiedName~PurchaseInvoices|FullyQualifiedName~Edm|FullyQualifiedName~AppDbContextModel|FullyQualifiedName~Branch"`.
- [ ] **Step 5: commit** (entidades, modelo, migration + Designer + snapshot, serviços, controller, EDM, testes) `feat(sap): configuração da contra-nota do produtor e retenção no documento de entrada` + `DB: AddProducerCounterNoteSapSettings`.

### Task 4: Leituras do SAP — grupo do parceiro, OCRG, OWHT, PCH5 e a última contra-nota do produtor

**Pré-requisito (controlador, só `SELECT`, antes de despachar):** em `SBO_YOKOTOBI_YJ_TST`, `INFORMATION_SCHEMA.COLUMNS` de `OCRD` (GroupCode), `OCRG`, `OWHT`, `PCH5`, `OPCH` (SeqCode, WTSum) e as linhas de `PCH5` da OPCH 139139. O resultado vai no despacho. Os nomes abaixo são os do SAP B1 padrão; se o real divergir, vale o real e entra no relatório.

**Files:**
- Modify: `SiagroB1.Domain/Entities/SAP/BusinessPartner.cs` (`[Column("GroupCode")] short? GroupCode`), `SapPurchaseInvoice.cs` (`[Column("SeqCode")] int? SequenceCode`, `[Column("WTSum", TypeName = "NUMERIC(19,6)")] decimal? WithheldTotal`)
- Create: `SiagroB1.Domain/Entities/SAP/SapPartnerGroup.cs` (`OCRG`: `GroupCode` PK, `GroupName`, `GroupType`), `SapWithholdingTaxCode.cs` (`OWHT`: `WTCode` PK, `WTName`, `Rate`, `Inactive`), `SapPurchaseInvoiceWithholding.cs` (`PCH5`: PK (`AbsEntry`, `WTCode`), `Rate`, `TaxbleAmnt`, `WTAmnt`, `Category`)
- Modify: `SiagroB1.Infra/Context/SapErpDbContext.cs` (DbSets `SapPartnerGroups`, `SapWithholdingTaxCodes`, `SapPurchaseInvoiceWithholdings`)
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceReader.cs`, `SapIssuanceLookupService.cs`, `SiagroB1.Web/Controllers/SapIssuanceLookupsController.cs`, `SiagroB1.Web/ODataConfig/ODataConfigurations.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapCounterNoteReaderTests.cs`, acréscimos em `SapIssuanceLookupServiceTests.cs`, `SapIssuanceEdmTests.cs`, `Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`

**Interfaces — Produces:**

```csharp
public sealed record SapWithholdingRead(IReadOnlyList<string> Codes, decimal Amount);   // PCH5: códigos (ordem alfabética), Σ WTAmnt

// SapPurchaseInvoiceRef ganha, no fim e opcional: decimal? WithheldTotal = null   (OPCH.WTSum, para a adoção da contra-nota)

// SapPurchaseInvoiceReader (todos virtual, consultas em estáticos para ToQueryString)
public virtual Task<short?> PartnerGroupAsync(string cardCode, CancellationToken ct = default);
public virtual Task<SapWithholdingRead> ReadWithholdingAsync(int docEntry, CancellationToken ct = default);
/// Última contra-nota VIVA (CANCELED = 'N') do CardCode numa das sequências, maior DocDate e depois DocEntry; os códigos
/// da PCH5 dela. Sem contra-nota → null; contra-nota sem PCH5 → SapWithholdingRead([], 0).
public virtual Task<SapWithholdingRead?> LastCounterNoteWithholdingAsync(string cardCode, IReadOnlyCollection<int> sequenceCodes,
    CancellationToken ct = default);
/// Códigos ativos (Inactive <> 'Y') do OWHT entre os pedidos.
public virtual Task<IReadOnlySet<string>> ActiveWithholdingCodesAsync(IReadOnlyCollection<string> codes, CancellationToken ct = default);

// SapIssuanceLookupService
public Task<IReadOnlyList<SapOptionDto>> SupplierGroupsAsync();          // OCRG GroupType 'S', Code = GroupCode, Name = GroupName
public Task<IReadOnlyList<SapWithholdingOptionDto>> WithholdingCodesAsync(); // OWHT ativos: Code, Name, Rate
public sealed class SapWithholdingOptionDto { public string Code { get; set; } = ""; public string Name { get; set; } = ""; public decimal Rate { get; set; } }

// Rotas (como as de SapIssuanceLookupsController; STANDALONE → 400 "Disponível somente com integração SAP Business One.")
// GET odata/SapSupplierGroups()      → SapOptionDto[]
// GET odata/SapWithholdingCodes()    → SapWithholdingOptionDto[]
```

As sequências de contra-nota (spec §6.4) vêm do Siagro: `Branchs.Where(b => b.IssuesProducerCounterNote && b.SapNfSequenceCode != null).Select(b => b.SapNfSequenceCode)` — quem chama (Task 6) passa a lista; o leitor não conhece o AppDbContext.

- [ ] **Step 1: testes que falham** (InMemory por `SapLookupTestContext`):
  - `PartnerGroupAsync("F008055") == 112`; parceiro inexistente → null.
  - `ReadWithholdingAsync(139139)` com E008 1,65 e E009 0,25 → `Codes ["E008","E009"]`, `Amount 1.90`; sem PCH5 → `([], 0)`.
  - Última contra-nota: duas vivas do F008055 nas sequências 44 e 52 com `DocDate` 01/11 e 15/11 → a de 15/11; empate de data → maior `DocEntry`; cancelada (`'Y'`) e estorno (`'C'`) ignoradas; sequência 41 fora da lista ignorada; outro fornecedor ignorado; sem nenhuma → null; a escolhida sem PCH5 → `([], 0)`.
  - `ActiveWithholdingCodesAsync(["E008","E099","E026"])` com E026 inativo → `{E008}`.
  - Lookups: `SupplierGroupsAsync` só `GroupType = "S"`, ordenado por código; `WithholdingCodesAsync` só ativos com a alíquota.
  - Tradução no SqlServer de cada consulta nova (cita `[OCRD]`, `[OCRG]`, `[OWHT]`, `[PCH5]`, `[OPCH]`).
  - EDM: as duas funções.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapCounterNoteReader|FullyQualifiedName~SapIssuanceLookup"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap|FullyQualifiedName~SqlTranslation|FullyQualifiedName~BusinessPartner"` (a leitura de OCRD traz uma coluna a mais).
- [ ] **Step 5: commit** `feat(sap): leitura de grupo, retenção e última contra-nota do produtor no SAP`.

### Task 5: Nota do produtor rural não é lançada no SAP pela fatia 3 (spec §6.1)

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapRuralProducerNoteRule.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoicePostService.cs` (`PostsOnConfirmAsync`; parâmetro novo no fim do construtor)
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapPurchaseInvoiceDocument`)
- Test: `SiagroB1.Application.Tests/Sap/SapRuralProducerNoteRuleTests.cs`, acréscimo em `PurchaseInvoiceErpDocumentRegistrationTests.cs`

**Interfaces — Produces:**

```csharp
/// Terceiro de produtor rural na filial que emite contra-nota: confirma só no Siagro (spec §6.1). Só leitura.
public class SapRuralProducerNoteRule(IUnitOfWork db, SapPurchaseInvoiceReader reader, ILogger<SapRuralProducerNoteRule> logger)
{
    /// true = não lança no SAP. Filial sem IssuesProducerCounterNote ou sem grupos configurados → false SEM ler o SAP.
    /// Falha de leitura do SAP → DefaultException(SapSalesInvoiceDraftService.SapReadFailedMessage) (nunca decide às cegas).
    public virtual Task<bool> StaysInSiagroAsync(PurchaseInvoice invoice);
}

// SapPurchaseInvoicePostService: novo último parâmetro `SapRuralProducerNoteRule? ruralProducers = null`
// PostsOnConfirmAsync = gate.IsSapB1 && IsTrackedKind(invoice) && await gate.IsThirdPartyEntryActiveAsync(invoice.BranchCode)
//                       && !(ruralProducers is not null && await ruralProducers.StaysInSiagroAsync(invoice))
```

**Ruling (spec × código):** a spec diz que `IsTrackedKind` e `PostsOnConfirmAsync` passam a excluir o produtor rural. `IsTrackedKind` é estático, sem banco, e a sincronização e o "Atualizar situação" o usam para documentos que já têm `SapDocEntry` (que a spec manda continuar acompanhando "mesmo que o grupo do parceiro mude depois"). Por isso a exclusão fica **só** em `PostsOnConfirmAsync` (a decisão do Confirmar); `IsTrackedKind` não muda. O efeito pedido pela spec é o mesmo.

Efeito no Confirmar: `posts == false` → caminho de hoje sem transação nem SAP (`PurchaseInvoicesConfirmService`, ramo `!posts`); a sincronização (ramo B, que também chama `PostsOnConfirmAsync`) deixa de adotar esse documento.

- [ ] **Step 1: testes que falham** (usar `PurchaseInvoiceSapScenario` com OCRD em `SapLookupTestContext`):
  - `Rural_producer_in_counter_note_branch_confirms_without_sap`: filial 01 `IssuesProducerCounterNote = true`, grupos `"112,113,114"`, parceiro no grupo 113 → `Confirmed`, `SapDocEntry` nulo, `CreateAttempts == 0`, sem `BeginTransactionAsync` (`CountingUnitOfWork`).
  - Anti-objetivo (nada muda fora do alcance), um teste por linha, todos com **um** esboço criado: filial sem a marca; grupos vazios; parceiro no grupo 110; parceiro sem grupo no OCRD.
  - **Review Focus 4:** documento já Confirmado com `SapDocEntry` e o parceiro movido para 112 depois → a sincronização da fatia 3 continua acompanhando (nota cancelada no SAP → volta a Pendente como hoje).
  - Falha de leitura do OCRD → recusa com `SapReadFailedMessage`, documento Pendente, nada criado.
  - Registro: SAPB1 resolve `SapRuralProducerNoteRule` e o `SapPurchaseInvoicePostService` recebe-o.
  - `SapPurchaseInvoicePostServiceTests`, `SapPurchaseInvoiceSyncServiceTests` e demais da fatia 3 passam **sem edição**.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapRuralProducerNoteRule"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~SapPurchaseInvoice|FullyQualifiedName~PurchaseInvoiceErpDocument"`.
- [ ] **Step 5: commit** `feat(sap): nota do produtor rural na filial com contra-nota não vai ao SAP`.

### Task 6: "Gerar contra-nota" em SAPB1 (spec §6.2) com a retenção sugerida

**Files:**
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesCounterNoteCreateService.cs`
- Create: `SiagroB1.Application/Services/SAP/SapCounterNoteWithholdingSuggestion.cs`
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapPurchaseInvoiceDocument`)
- Test: `SiagroB1.Application.Tests/Sap/SapCounterNoteCreateTests.cs`, `SiagroB1.Application.Tests/Sap/CounterNoteSapScenario.cs` (cenário compartilhado das Tasks 6–12)

**Interfaces — Produces:**

```csharp
// PurchaseInvoicesCounterNoteCreateService: novos últimos parâmetros
//   NfeIssuanceGate? issuanceGate = null, SapPurchaseInvoiceReader? sapReader = null,
//   SapCounterNoteWithholdingSuggestion? withholdingSuggestion = null
public const string ProducerNotePostedInSapMessage =
    "Esta nota já está lançada no SAP (nota de entrada {0}): a contra-nota duplicaria a entrada.";
public const string SapUnitMismatchMessage =
    "Linha {0} ({1}): a unidade {2} da nota do produtor é diferente da unidade de estoque do item no SAP ({3}): a contra-nota não converte unidade.";
public const string SapBranchOffMessage = "A filial {0} não emite contra-nota de produtor pelo Siagro.";

/// Sugestão da retenção (spec §6.4); qualquer falha → null (o campo fica vazio, a contra-nota nasce).
public class SapCounterNoteWithholdingSuggestion(IUnitOfWork db, SapPurchaseInvoiceReader reader,
    ILogger<SapCounterNoteWithholdingSuggestion> logger)
{
    /// Contra-nota anterior com códigos → "E008,E009,E010"; sem retenção → "NONE"; sem contra-nota ou falha → null.
    public virtual Task<string?> SuggestAsync(string cardCode);
}

// CounterNoteSapScenario (teste): PurchaseInvoiceSapScenario + filial 01 com IssuesProducerCounterNote, SapNfSequenceCode 44,
// grupos "112,113,114", parceiro F-SP no grupo 112, nota do produtor Terceiro Confirmada (chave de 44 dígitos, sem SapDocEntry,
// NF 336 de 30/11/2026), TRIGO 500 KG × R$ 125,00 na utilização 146; OITM "KG"; OUSG 146 e 56 (56 FreeChrgBP 'Y'); OWHT E008/E009/E010.
```

Fluxo em SAPB1 (`issuanceGate?.IsSapB1 == true`), no lugar de `gate.IsActiveAsync` (o STANDALONE continua exatamente como hoje):
1. Portão: `await issuanceGate.IsActiveAsync(producer.BranchCode)` **e** filial com `IssuesProducerCounterNote` → senão `SapBranchOffMessage`.
2. Regras atuais de forma (Terceiro, Normal, Confirmada, NF-e, chave de 44 dígitos) — mesma mensagem.
3. `producer.SapDocEntry is { }` → `ProducerNotePostedInSapMessage` com `SapDocNum ?? SapDocEntry`.
4. Sem `EnsureUsagesAllowAsync` (nem `AllowsCounterNote` nem CFOP), mas a linha sem `UsageCode` continua recusada com o texto atual "O item {0} da escrituração está sem natureza de operação.".
5. `EnsureProducerUnits` atual + unidade × `sapReader.InventoryUomsAsync` (comparação sem caixa e aparada, como `SapPurchaseInvoicePostingRules`; item ausente ou unidade nula = diferente) → `SapUnitMismatchMessage`. Falha de leitura → `SapSalesInvoiceDraftService.SapReadFailedMessage`.
6. Contra-nota válida existente → mensagem atual.
7. Cria como hoje; `note.SapWithholdingCodes = await withholdingSuggestion.SuggestAsync(producer.CardCode)` antes do create (create com `counterNote: true` preserva o campo, Task 3). Sem cálculo de imposto do Siagro (o motor já pula em SAPB1).

- [ ] **Step 1: testes que falham:**
  - `Sap_counter_note_is_created_pending_with_suggested_withholding`: OPCH anterior do produtor na sequência 44 com PCH5 E008/E009/E010 → contra-nota Own Pendente, `ProducerInvoiceKey`, linhas copiadas, `SapWithholdingCodes == "E008,E009,E010"`.
  - Sugestão: anterior sem PCH5 → `"NONE"`; sem anterior → null; leitor que lança → null e a contra-nota nasce.
  - **Review Focus 4:** nota do produtor com `SapDocEntry = 139120`, `SapDocNum = 5001` → mensagem exata com 5001; filial com `IssuesNfe` mas sem `IssuesProducerCounterNote` → `SapBranchOffMessage`; filial sem `SapNfSequenceCode` → `SapBranchOffMessage`.
  - SAPB1 sem `AllowsCounterNote` na utilização e sem CFOP na linha → cria. Linha em "SC" com OITM "KG" → `SapUnitMismatchMessage` citando SC e KG; "kg " passa.
  - STANDALONE: os testes de `PurchaseInvoicesCounterNoteTests`/`PurchaseInvoicesCounterNoteLockTests` passam **sem edição**.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapCounterNoteCreate"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~CounterNote"`.
- [ ] **Step 5: commit** `feat(invoice): gerar contra-nota do produtor em SAPB1 com retenção sugerida`.

### Task 7: Montador do esboço da contra-nota e conferência do total com retenção (spec §7)

**Files:**
- Modify: `SiagroB1.Domain/Dtos/Sap/SapDraftRequest.cs` (`SapDraftLine`, `SapDocumentResult`)
- Modify: `SiagroB1.Infra/Sap/B1SLayerServiceLayerClient.cs` (`ParseDocument` lê `WTAmount`)
- Create: `SiagroB1.Application/Services/SAP/SapCounterNoteDraftBuilder.cs`, `SapCounterNoteTotalCheck.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapCounterNoteDraftBuilderTests.cs`, `SapCounterNoteTotalCheckTests.cs`, acréscimo em `SapPurchaseInvoiceServiceLayerTests.cs`

**Interfaces — Produces:**

```csharp
// SapDraftLine: dois opcionais NO FIM (a ordem do JSON das propriedades existentes não muda)
//   IReadOnlyList<SapDraftWithholdingLine>? WithholdingTaxLines = null, string? WTLiable = null
public record SapDraftWithholdingLine(string WTCode);
// fábrica nova: public static SapDraftLine PricedWithholding(string itemCode, decimal quantity, decimal unitPrice,
//     string warehouseCode, int usage, IReadOnlyList<string> wtCodes, bool liable)
//   liable=false → WTLiable "tNO" e WithholdingTaxLines null; liable=true → códigos (não vazio) e WTLiable null.

// SapDocumentResult: opcional no fim  decimal? WTAmount = null   (ParseDocument: "WTAmount"; ausente → null)

public static class SapCounterNoteDraftBuilder
{
    public const string NoSequenceMessage = "A filial {0} está sem a sequência de nota fiscal do SAP.";
    /// "SIAGRO <ref> DOC <n>. REF. A NF <num> DO DIA <dd/MM/yyyy>." — cortado em 254.
    public static string Comments(string reference, string? invoiceNumber, string? producerNumber, DateTime producerIssueDate);
    public static SapDraftRequest Build(PurchaseInvoice note, IReadOnlyList<PurchaseInvoiceItem> orderedLines, PurchaseInvoice producer,
        Branch branch, string reference, string? vehicleState, DateOnly today, IReadOnlySet<int> freeOfChargeUsages);
}

public static class SapCounterNoteTotalCheck
{
    public const string MismatchMessage =
        "O total calculado pelo SAP ({0:C2}) difere do total do documento ({1:C2}). NF-e não emitida.";
    /// Nulo = confere. DocTotal + (WTAmount ?? 0) × Σ linhas com cobrança; Σ LineTotal × Σ todas (regra de SapPurchaseInvoiceTotalCheck).
    public static string? Evaluate(SapDocumentResult draft, IReadOnlyList<PurchaseInvoiceItem> orderedLines, IReadOnlySet<int> freeOfChargeUsages);
}
```

Decisões do montador: ordem das linhas `SapPurchaseInvoiceDraftBuilder.Ordered` (o `LineNum` da leitura de volta depende dela); `CardCode = note.CardCode`; `BPL_IDAssignedToInvoice` = filial como inteiro (texto de `SapPurchaseInvoiceDraftBuilder` quando não numérica); `DocDate = today`; `TaxDate = producer.IssueDate`; `DocDueDate = DocDate` só sem `PaymentConditionCode`; `PaymentGroupCode = note.PaymentConditionCode`; `SequenceCode = branch.SapNfSequenceCode` (nulo → `NoSequenceMessage`); `SequenceSerial`, `SeriesString`, `SequenceModel` nulos; `UserFields["U_ChaveAcesso"]` = chave do produtor sem espaços; `TaxExtension` como `SapPurchaseInvoiceDraftBuilder` (incoterms por `FreightTerms`, transportadora, veículo, UF, pesos); `ClosingRemarks` nulo. Linha: `PricedWithholding(item, qty, price, branch.SapWarehouseCode, usage, codes, liable)` com `liable = !IsNone(note.SapWithholdingCodes) && !freeOfChargeUsages.Contains(usage)`. Retenção vazia aqui é erro de programação (`InvalidOperationException`): a Task 9 recusa antes. Número do produtor nos `Comments`: `TaxDocumentNumber` sem zeros à esquerda.

- [ ] **Step 1: testes que falham:**
  - JSON de `B1SLayerServiceLayerClient.SerializeDraft(Build(...))` com os dados do exemplo aprovado (F008055, filial 3, sequência 44, chave `35261112345678000199550010000003361000003369`, `InvoiceNumber "1532"`, NF 336 de 30/11/2026, P000803 500 × 125,00, utilização 146, depósito "02", hoje 02/12/2026, referência fixa `P112115`) contém `"DocObjectCode":"oPurchaseInvoices"`, `"SequenceCode":44`, `"DocDate":"2026-12-02"`, `"TaxDate":"2026-11-30"`, `"DocDueDate":"2026-12-02"`, `"U_ChaveAcesso":"3526…3369"`, `"Comments":"SIAGRO P112115 DOC 1532. REF. A NF 336 DO DIA 30/11/2026."`, `"WithholdingTaxLines":[{"WTCode":"E008"},{"WTCode":"E009"},{"WTCode":"E010"}]`; **não** contém `SequenceSerial`, `SeriesString`, `SequenceModel`, `TaxCode`, `BaseType`, `WithholdingTaxDataCollection`, `WTLiable`.
  - **Review Focus 3:** linhas 146 + 56 → só a 146 com códigos; a 56 com `"WTLiable":"tNO"` e sem `WithholdingTaxLines`. `"NONE"` → todas `tNO`.
  - `SapDraftLine.PricedWithholding(..., liable: true, wtCodes: [])` lança; o JSON de uma linha `Priced` antiga é idêntico ao de hoje (comparar string).
  - `ParseDocument` com `"WTAmount": 2.04` → `2.04m`; sem a propriedade → null.
  - Total: linha 146 de 125,00 com `DocTotal 122.96`, `WTAmount 2.04` passa; `DocTotal 122.96` sem `WTAmount` recusa com 122,96 e 125,00; 146 de 4.000 + 56 de 6.000, `DocTotal 3.934,80`, `WTAmount 65,20`, `LineTotal` 4.000 + 6.000 passa; `DocTotal` 10.000 recusa.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapCounterNote|FullyQualifiedName~SapPurchaseInvoiceServiceLayer"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap"` inteiro (o JSON das linhas antigas não mudou).
- [ ] **Step 5: commit** `feat(sap): esboço da contra-nota com retenção por linha e conferência do total`.

### Task 8: Porta de emissão da compra e trava do Confirmar da contra-nota

**Files:**
- Create: `SiagroB1.Application/Services/Nfe/IPurchaseInvoiceNfeIssuer.cs` (interface + `SefazPurchaseInvoiceNfeIssuer`)
- Modify: `SiagroB1.Web/Actions/Nfe/PurchaseInvoicesIssueNfeController.cs`
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoiceSapTracking.cs`, `PurchaseInvoicesConfirmService.cs`
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddStandAloneServices` registra o Sefaz)
- Test: `SiagroB1.Application.Tests/Nfe/PurchaseInvoiceNfeIssuerTests.cs`, `SiagroB1.Application.Tests/Sap/SapCounterNoteConfirmGuardTests.cs`, acréscimo em `PurchaseInvoiceErpDocumentRegistrationTests.cs`

**Interfaces — Produces:**

```csharp
public interface IPurchaseInvoiceNfeIssuer
{
    /// A tela precisa escolher a série (STANDALONE). Em SAPB1 a sequência é a do SAP.
    bool RequiresSeries { get; }
    Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series);
}
public class SefazPurchaseInvoiceNfeIssuer(PurchaseInvoicesNfeIssueService inner) : IPurchaseInvoiceNfeIssuer
{   // RequiresSeries => true; IssueAsync => inner.ExecuteAsync(key, userName, series!.Value)
}

// PurchaseInvoiceSapTracking
/// Own + Normal + Nfe + ProducerInvoiceKey: a contra-nota (falta o portão da filial, que é do NfeIssuanceGate).
public static bool IsCounterNoteKind(PurchaseInvoice invoice);

// PurchaseInvoicesConfirmService: novo último parâmetro NfeIssuanceGate? issuanceGate = null
public const string SapCounterNoteIssueFirstMessage = "Confirme emitindo a NF-e.";
```

Controller (molde de `SalesInvoicesIssueNfeController`): recebe `IPurchaseInvoiceNfeIssuer`; `Series` só obrigatório com `RequiresSeries`; mesmos 400/404.

Confirmar (`ConfirmCoreAsync` da Task 2, logo depois da regra do `TaxCalculationGate`): `issuanceGate is { IsSapB1: true } && IsCounterNoteKind(invoice) && invoice.NfeStatus != NfeStatus.Authorized && await issuanceGate.IsActiveAsync(invoice.BranchCode)` → `SapCounterNoteIssueFirstMessage`. Vale também em `ConfirmAfterNfeAsync` (lá a NF-e já está Autorizada).

- [ ] **Step 1: testes que falham:**
  - Controller com issuer `RequiresSeries = false` aceita corpo sem `Series`; com `true` recusa "Parâmetros obrigatórios: Key, Series."; repassa a série.
  - `SefazPurchaseInvoiceNfeIssuer` delega a `PurchaseInvoicesNfeIssueService.ExecuteAsync` com a série.
  - Confirmar em SAPB1 da contra-nota da filial ligada com `NfeStatus None` → `"Confirme emitindo a NF-e."`; com `Authorized` → confirma; contra-nota de filial desligada e Próprio sem `ProducerInvoiceKey` → confirmam como hoje (anti-objetivo); STANDALONE: `PurchaseInvoicesConfirm*` existentes **sem edição**.
  - Registro: STANDALONE resolve `SefazPurchaseInvoiceNfeIssuer`.
  - `PurchaseInvoicesNfeIssueServiceTests` e `PurchaseInvoicesCounterNoteIssueTests` passam **sem edição**.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~PurchaseInvoiceNfeIssuer|FullyQualifiedName~SapCounterNoteConfirmGuard"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~PurchaseInvoice|FullyQualifiedName~Nfe"`.
- [ ] **Step 5: commit** `feat(invoice): porta de emissão da NF-e do documento de entrada`.

### Task 9: "Emitir NF-e" da contra-nota em SAPB1 (spec §6.3)

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapCounterNoteIssueService.cs`
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapPurchaseInvoiceDocument`: `AddScoped<SapCounterNoteIssueService>()` e `IPurchaseInvoiceNfeIssuer` → ele)
- Test: `SiagroB1.Application.Tests/Sap/SapCounterNoteIssueServiceTests.cs`, `SapCounterNoteIssueUncertainTests.cs`

**Interfaces:**
- Consumes: Task 1 (`SapPurchaseInvoiceDocumentCycle`, `SapPurchaseInvoiceReadBack`), Task 4 (leituras), Task 7 (montador, total), `SapSalesInvoiceIssueService.BrasiliaToday`, `SapSalesInvoiceIssueService.SentReason`, `SapTaxDocumentFormat.Number/Series`, `FiscalStockPeriodGuard`, `PurchaseInvoiceSapWithholding`.
- Produces:

```csharp
public class SapCounterNoteIssueService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap, SapDocumentRequestLog log,
    SapServiceLayerOptions options, SapPurchaseInvoiceReader reader, NfeNumberReservationService emissionLock, TimeProvider clock,
    ILogger<SapCounterNoteIssueService> logger, SapInvoiceDraftKeyLookup? draftKeyLookup = null,
    SapCounterNoteStatusApplier? statusApplier = null)                 // Task 11; nulo = sem leitura imediata
    : IPurchaseInvoiceNfeIssuer
{
    public const string OnlyCounterNoteMessage = "Em SAPB1 só a contra-nota do produtor é emitida pelo Siagro.";
    public const string AlreadyInSapMessage = "A contra-nota deste documento já existe no SAP (nota de entrada {0}).";
    public const string ProducerNotReadyMessage =
        "A nota do produtor precisa estar confirmada, com a chave de 44 dígitos e fora do SAP para emitir a contra-nota.";
    public const string UnknownWithholdingMessage = "Os códigos de retenção {0} não existem ou estão inativos no SAP.";
    public const string UnconfirmedMessage =
        "O SAP não confirmou a criação da contra-nota. Aguarde alguns minutos e emita de novo: o Siagro confere no SAP antes de criar outra.";
    public const string CreateUnconfirmedMessage =
        "O SAP não respondeu a tempo ao criar o esboço da contra-nota. Aguarde alguns minutos e emita de novo.";
    public const string NoDraftMessage = "O esboço da contra-nota não existe mais no SAP: emita de novo.";
    public const string SaveFailedMessage =
        "A contra-nota foi criada no SAP, mas o Siagro não conseguiu gravá-la no documento. Emita de novo para concluir: a nota existente é adotada, sem criar outra.";
    public const string NoteMismatchMessage =
        "A nota de entrada {0} já criada no SAP para esta contra-nota não confere com o documento (total {1:C2}): cancele a nota no SAP.";
    public const string TaxReadFailedMessage =
        "A contra-nota foi criada no SAP, mas o imposto e a retenção não puderam ser lidos: use Atualizar situação.";

    public bool RequiresSeries => false;
    public Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series);
    /// Só adoção, para a rodada (Task 11), que JÁ segura nfe:{Key}: sem nota viva da tentativa anterior → false, nada criado.
    internal Task<bool> AdoptPreviousAsync(PurchaseInvoice note, string userName);
}
```

`IssueAsync`, em ordem (a trava `nfe:{Key}` **antes** de ler; ocupada → `SapPurchaseInvoicePostService.BusyRefusal()`):
1. `options.WriteBlockReason` → recusa. Documento com `Items`; não é contra-nota acompanhada (`IsCounterNoteKind` + `gate.IsActiveAsync`) → `OnlyCounterNoteMessage`.
2. Pré-condições (spec §6.3.1), nesta ordem, todas antes de qualquer escrita: Pendente ("Somente documento pendente pode ser emitido."); `NfeStatus == None` e `SapDocEntry == null` → senão `AlreadyInSapMessage`; nota do produtor (`ProducerInvoiceKey`) Confirmada, chave de 44 dígitos, `SapDocEntry == null` → senão `ProducerNotReadyMessage`; `PurchaseInvoiceSapWithholding.IsChosen` → senão `NotChosenMessage`; códigos ⊆ `reader.ActiveWithholdingCodesAsync` → senão `UnknownWithholdingMessage` com os que faltam; linhas completas e sem encargos (`SapPurchaseInvoicePostingRules.IncompleteLineMessage`/`LineChargesMessage`); unidade × `InventoryUomsAsync` (`UnknownItemMessage`/`UnitMismatchMessage` de `SapPurchaseInvoicePostingRules`); mês do estoque fiscal aberto em **hoje** (`FiscalStockPeriodGuard.EnsureOpenIfDatedAsync(BranchCode, today)`). Falha de leitura do SAP → `SapReadFailedMessage`.
3. Tentativa anterior (`cycle.ProbePreviousAttemptAsync` + `EnsureAttemptCanContinueAsync`, regra da fatia 3): nota viva → adota se `adoptionRefusal` é nulo (fornecedor igual, `U_ChaveAcesso` = chave do produtor, `SameLines`, `SameLineSums` e `SapCounterNoteTotalCheck` com `DocTotal`/`WithheldTotal` da OPCH), senão `NoteMismatchMessage`; esboço aberto → `ReplaceLeftoverDraftAsync`; incerto recente → espera.
4. Cria (`SapCounterNoteDraftBuilder.Build`, referência nova) e confere (`SapCounterNoteTotalCheck` como `totalCheck`); divergência → esboço apagado e recusa com os dois valores.
5. Efetiva (`cycle.ConvertAsync`, sem reconferência de duplicidade: a contra-nota é numerada pelo SAP).
6. Leitura de volta e gravação, num `SaveChanges`: `SapDraftEntry`, `SapDocEntry`, `SapDocNum`; `TaxDocumentNumber = SapTaxDocumentFormat.Number(SequenceSerial)`, `TaxDocumentSeries = SapTaxDocumentFormat.Series(SeriesString)` (do resultado da Service Layer ou, sem eles, de `OPCH.Serial/SeriesStr`); `IssueDate = PostingDate = today`; imposto por linha `SapPurchaseInvoiceReadBack.TryApplyTaxes(reader.ReadLineTaxesAsync)`; `SapWithheldAmount = reader.ReadWithholdingAsync(docEntry).Amount`; `NfeStatus = Processing`, `NfeStatusCode = null`, `NfeStatusReason = SapSalesInvoiceIssueService.SentReason`; documento **continua Pendente**. Falha de leitura do imposto/retenção → grava assim mesmo com `SetPending(TaxReadFailedMessage)`. Depois do commit `cycle.PostSavedAsync()`; falha do commit → `PostNotSavedAsync` e `SaveFailedMessage`.
7. Ainda sob a trava: `statusApplier?.ApplyAsync(note, heldLock: true)` em `try/catch` (só log; Task 11). Devolve `NfeIssueOutcomeDto.From(note)` relido.

Falha do SAP na criação/efetivação: documento Pendente, `NfeStatus None`, pedido `Failed` com a mensagem do SAP (aparece pelo `PurchaseInvoicesSapLastError` existente).

- [ ] **Step 1: testes que falham** (`CounterNoteSapScenario` + `FakeSapServiceLayerClient`: `PurchaseInvoiceAfterConvert` com `SequenceSerial 198247`, `SeriesString "1"`, `DocTotal 122.96`, `WTAmount 2.04`; OPCH 139138 e PCH5 E008/E009/E010 no `SapLookupTestContext`):
  - `Issue_creates_one_note_and_keeps_document_pending_processing`: um esboço com `SequenceCode 44`, uma efetivação; `SapDocEntry 139138`, `TaxDocumentNumber "000198247"` e `TaxDocumentSeries "001"` (formatos de `SapTaxDocumentFormat.Number/Series`), `NfeStatus Processing`, `NfeStatusReason "Nota enviada ao SAP. Aguardando autorização."`, `InvoiceStatus Pending`, `SapWithheldAmount 2.04`, imposto da linha lido.
  - Uma recusa por pré-condição, cada uma com `CreateAttempts == 0`: não Pendente, `NfeStatus Rejected`, `SapDocEntry` preenchido, produtor Pendente, produtor com `SapDocEntry`, retenção vazia (`"Escolha a retenção (SAP) da contra-nota."`), código E099 inexistente, linha sem utilização, linha com frete, unidade TON, mês fechado.
  - Total divergente → esboço apagado, recusa com os dois valores, `NfeStatus None`.
  - SAP recusa a criação / a efetivação → Pendente, `NfeStatus None`, `LastErrorAsync(key, PurchaseInvoice)` = mensagem do SAP.
  - Escrita bloqueada → recusa antes de qualquer leitura. Documento não contra-nota em SAPB1 → `OnlyCounterNoteMessage`.
  - Trava ocupada → `BusyMessage`, nenhuma chamada ao falso.
  - **Review Focus 2** (arquivo `…Uncertain`, cada teste termina com `Assert.True(fake.ConvertedDrafts.Count <= 1)`): commit falha depois da efetivação → `SaveFailedMessage`; segundo "Emitir" adota a mesma nota sem criar (`CreateAttempts == 1`); timeout na efetivação + nota achada → adotada; timeout dentro do tempo mínimo → `UnconfirmedMessage`; timeout na criação sem nada achado → `CreateUnconfirmedMessage`, depois do tempo mínimo cria uma; esboço aberto de tentativa anterior → trocado (um DELETE, um esboço novo, uma efetivação); nota viva com total diferente → `NoteMismatchMessage`.
  - `AdoptPreviousAsync`: sem ciclo → false e nenhuma chamada; nota viva → adota e grava como o passo 6.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapCounterNoteIssue"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap|FullyQualifiedName~PurchaseInvoiceErpDocument"`; registro SAPB1 resolve `IPurchaseInvoiceNfeIssuer` → `SapCounterNoteIssueService`.
- [ ] **Step 5: commit** `feat(sap): emitir NF-e da contra-nota cria a nota de entrada no SAP`.

### Task 10: Fonte fiscal da nota de entrada (TaxPlus tipo 18)

**Files:**
- Modify: `SiagroB1.Domain/Dtos/Sap/SapMarketingDocument.cs` (`TaxPlusDocType(PurchaseInvoice) => 18`)
- Modify: `SiagroB1.Application/Services/SAP/TaxPlusInvoiceProbeBuilder.cs` (braço `PurchaseInvoice` lê `sap.SapPurchaseInvoices`)
- Modify: `SiagroB1.Domain/Interfaces/ISapFiscalDocumentSource.cs`, `SiagroB1.Application/Services/SAP/TaxPlusApiFiscalDocumentSource.cs`, `InvOneFiscalDocumentSource.cs` (nada: herda o padrão), `NullSapFiscalDocumentSource.cs` (nada)
- Modify (teste existente, mudança prevista): `SiagroB1.Application.Tests/Sap/SapMarketingDocumentKindTests.cs` linha ~199 (`TaxPlusDocType(PurchaseInvoice)` deixa de lançar e vale 18)
- Test: acréscimos em `TaxPlusApiFiscalDocumentSourceTests.cs`, `TaxPlusInvoiceProbeBuilderTests.cs`, `InvOneFiscalDocumentSourceTests.cs`

**Interfaces — Produces:**

```csharp
// ISapFiscalDocumentSource
/// Notas de entrada próprias (OPCH, contra-nota, GAC-1226 fatia 4). DocEntry de OPCH é outra sequência. Padrão: nada
/// (a fonte que não conhece nota de entrada deixa a contra-nota em Processando, com aviso de quem chama).
Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForPurchaseInvoicesAsync(
    IReadOnlyCollection<SapInvoiceRef> purchaseInvoices, CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyDictionary<int, SapFiscalDocumentInfo>>(new Dictionary<int, SapFiscalDocumentInfo>());
/// A fonte responde por nota de entrada? (TaxPlus true; padrão false — quem chama avisa "situação não disponível").
bool KnowsPurchaseInvoices => false;
```

`TaxPlusApiFiscalDocumentSource.GetForPurchaseInvoicesAsync` = molde de `GetForCreditMemosAsync` com `SapMarketingDocument.PurchaseInvoice`; `KnowsPurchaseInvoices => true`. O comentário de `TaxPlusDocType` deixa de dizer que a nota de entrada não passa pelo TaxPlus (a de **terceiro** continua não passando; quem pede é só a contra-nota).

- [ ] **Step 1: testes que falham:** `TaxPlusDocType(PurchaseInvoice) == 18` (o teste existente troca a asserção de exceção por 18); sonda da OPCH 139138 traz `CardCode` e `Serial` da OPCH, nunca da OINV com o mesmo DocEntry; `GetForPurchaseInvoicesAsync` pede o lote `93` + `18` + `139138` (ex.: `"9318139138"` pelo formato de `TaxPlusBatchResolver.BatchId`) e mapeia autorizada/rejeitada/cancelada por `Map`; InvOne e Null → dicionário vazio e `KnowsPurchaseInvoices == false`; tradução da consulta nova da sonda.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~TaxPlus|FullyQualifiedName~SapMarketingDocumentKind|FullyQualifiedName~InvOneFiscal"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar** (mesmo filtro + `~Tests.Sap`).
- [ ] **Step 5: commit** (inclui o teste existente alterado) `feat(sap): situação da NF-e da nota de entrada pela API do TaxPlus`.

### Task 11: Retorno da NF-e da contra-nota na sincronização (spec §6.5)

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapCounterNoteStatusApplier.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceSyncService.cs` (ramo C na rodada; `RefreshOneAsync`; `LoadStatusAsync.Tracked`)
- Modify: `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs` (`BelongsToDocument` vira `internal static bool BelongsToDocument(SapFiscalDocumentInfo info, string? number, string? series)`, chamado pelo antigo com os mesmos valores)
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapPurchaseInvoiceDocument`)
- Test: `SiagroB1.Application.Tests/Sap/SapCounterNoteSyncTests.cs`, `Support/FakeSapFiscalDocumentSource.cs`, acréscimo em `Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`

**Interfaces — Produces:**

```csharp
public class SapCounterNoteStatusApplier(IUnitOfWork db, SapPurchaseInvoiceReader reader, ISapFiscalDocumentSource fiscal,
    SapDocumentRequestLog log, PurchaseInvoiceNfeResultHandler resultHandler, PurchaseInvoicesCancelService cancel,
    TimeProvider clock, ILogger<SapCounterNoteStatusApplier> logger)
{
    public const string CancelledInSapMessage = "A contra-nota foi cancelada no SAP em {0:dd/MM/yyyy}.";
    public const string StatusUnavailableMessage =
        "A situação da NF-e da contra-nota não está disponível pelo add-on fiscal: confira no SAP.";
    /// Um documento, com nfe:{Key} JÁ tomada por quem chama (heldLock só documenta o contrato). Relê o documento.
    public Task ApplyAsync(PurchaseInvoice note, bool heldLock);
}

// SapPurchaseInvoiceSyncService
internal static IQueryable<Guid> CounterNoteCandidatesQuery(AppDbContext db);          // Own+Normal+Nfe+ProducerInvoiceKey,
//   SapDocEntry != null, InvoiceStatus Pending ou Confirmed, NfeStatus Processing | Rejected | Authorized
internal static IQueryable<Guid> CounterNotePendingCycleQuery(AppDbContext db, DateTime cutoff); // PendingCandidatesQuery com Own+ProducerInvoiceKey
```

Regras do `ApplyAsync` (OPCH por `reader.FindByDocEntryAsync`; situação por `fiscal.GetForPurchaseInvoicesAsync`, linha válida só se `SapInvoiceSyncService.BelongsToDocument(info, TaxDocumentNumber, TaxDocumentSeries)`):
- **OPCH `'Y'` e `NfeStatus != Authorized`** (rejeitada e abandonada): `PurchaseInvoiceSapLock.ClearSapDocument`, `TaxDocumentNumber/Series = null`, `PurchaseInvoiceNfeLock.ResetIssuanceFields`, `SapWithheldAmount = null`, `SetPending(CancelledInSapMessage, data = OPCH.UpdateDate ?? hoje)`; fecha o ciclo com pedido `CancelInvoice Succeeded` da referência aberta (`SapPurchaseInvoiceSyncService.CancelledOutsideNote`), como `CloseCycleAsync` da fatia 3. `SapWithholdingCodes` fica.
- **Autorizada** (`info.Authorized`, `NfeStatus` Processing ou Rejected): `ChaveNFe`, `NfeProtocol`, `NfeAuthorizedAt = info.AuthorizedAt ?? agora`, `NfeStatusReason = info.StatusReason ?? SapInvoiceSyncService.AuthorizedReason`, número/série se faltarem; `NfeStatus = Authorized`; `SaveChanges`; depois `resultHandler.ConfirmHeldAsync(key, SapInvoiceSyncService.SyncUser)` (Task 2) — falha vai para `NfeConfirmationError`.
- **Autorizada e Pendente com `NfeConfirmationError`**: nada (o "Concluir confirmação" existente refaz).
- **Rejeitada/denegada** com `NfeStatus Processing`: `Rejected` (ou `Denied` quando o código do add-on é denegação — `info.StatusReason` mantém o texto) com `NfeStatusReason = info.StatusReason ?? SapInvoiceSyncService.RejectedWithoutReasonMessage`.
- **Cancelada** (`info.Cancelled` ou OPCH `'Y'`) com `NfeStatus Authorized`: `NfeStatus = Cancelled`, `NfeCancelledAt ??= agora`, `NfeCancellationReason ??= SapInvoiceSyncService.CancelledInSapReason`, e `cancel.CancelAfterNfeAsync(key, SyncUser)` no mesmo contexto (não toma a trava). Recusa de negócio → `ChangeTracker.Clear()`, relê e `SetPending(motivo)`.
- `fiscal.KnowsPurchaseInvoices == false` → `SetPending(StatusUnavailableMessage)` uma vez (texto igual não regrava) e nada mais.

Rodada (`SyncAllAsync`, depois de A e antes de B): para cada candidato de `CounterNoteCandidatesQuery`, escopo próprio (`RunInCompanyScopeAsync`), `IPurchaseInvoiceErpDocument.LockAsync(key)` (ocupada → pula sem log de erro, como a fatia 3) e, sob ela, `SapCounterNoteStatusApplier.ApplyAsync`. Candidatos de `CounterNotePendingCycleQuery` (só com a Service Layer disponível): sob a trava, `SapCounterNoteIssueService.AdoptPreviousAsync` e, adotou, `ApplyAsync`. Os ramos A e B da fatia 3 **não mudam** (as consultas deles já filtram `ThirdParty`).

`RefreshOneAsync`: `Tracked = IsTrackedKind || IsCounterNoteKind`; contra-nota → sob a trava da empresa e a do documento, o mesmo do ramo (com `SapDocEntry`, `ApplyAsync`; Pendente sem `SapDocEntry` com ciclo aberto, adoção). O DTO devolvido é o mesmo `PurchaseInvoiceSapStatusDto`.

- [ ] **Step 1: testes que falham** (`FakeSapFiscalDocumentSource` com `PurchaseInvoiceInfos` programáveis, `KnowsPurchaseInvoices` configurável e contagem de chamadas):
  - `Authorized_note_fills_the_nfe_and_confirms_without_taking_the_lock_twice`: trava falsa que recusa uma segunda aquisição na mesma rodada → documento `Confirmed`, `NfeStatus Authorized`, chave e protocolo do add-on, `NfeConfirmationError` nulo.
  - **Review Focus 1:** confirmação recusada (mês fechado) → `Authorized`, Pendente, `NfeConfirmationError` com o texto; `PurchaseInvoicesNfeCompleteConfirmationService.ExecuteAsync` depois de reabrir o mês → `Confirmed`. Documento com a trava tomada por outra operação → nada muda nesta rodada, tratado na seguinte.
  - Rejeitada → `Rejected` com o motivo; sem motivo → `RejectedWithoutReasonMessage`; autorizada depois de rejeitada → confirma.
  - **Review Focus 5:** OPCH `'Y'` com `NfeStatus Rejected` → Pendente limpo (`SapDocEntry`, número, série, `NfeStatus None`), `SapPendingReason == "A contra-nota foi cancelada no SAP em 01/12/2026."`, `SapWithholdingCodes` mantido; o ciclo fechado: `cycle.ProbePreviousAttemptAsync` devolve nulo e o próximo "Emitir NF-e" cria **outro** esboço com referência nova.
  - Autorizada cancelada fora → `NfeStatus Cancelled` e documento `Cancelled` pelo `CancelAfterNfeAsync`; título baixado → continua com o aviso do motivo.
  - Linha do add-on com chave de outra nota → ignorada. InvOne (`KnowsPurchaseInvoices false`) → `StatusUnavailableMessage`, `NfeStatus Processing`.
  - Contra-nota Confirmada com OPCH `'Y'` nunca passa pelo ramo A da fatia 3 (nenhum `PurchaseInvoicesReverseConfirmService`).
  - **Review Focus 2:** Pendente sem `SapDocEntry`, pedido `Unknown` antigo e nota viva no SAP → adotada pela rodada e, autorizada no add-on, confirmada na mesma rodada; `ConvertedDrafts` vazio.
  - `RefreshOneAsync` da contra-nota autorizada → DTO `"Confirmed"`; Próprio sem `ProducerInvoiceKey` → `NotPostedBySiagroMessage`.
  - `SapInvoiceSyncService` (venda): testes existentes **sem edição** depois da extração de `BelongsToDocument`.
  - Tradução das duas consultas novas.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapCounterNoteSync"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap"` inteiro.
- [ ] **Step 5: commit** `feat(sap): sincronização acompanha e confirma a NF-e da contra-nota`.

### Task 12: Bloqueios com a contra-nota no SAP (spec §6.6)

**Files:**
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoiceSapLock.cs`, `PurchaseInvoicesUpdateService.cs`, `PurchaseInvoicesItemsCreateService.cs`, `PurchaseInvoicesItemsUpdateService.cs`, `PurchaseInvoicesItemsDeleteService.cs`, `PurchaseInvoicesDeleteService.cs`, `PurchaseInvoicesCancelService.cs`, `PurchaseInvoicesReverseConfirmService.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapCounterNoteLocksTests.cs`

**Interfaces — Produces:**

```csharp
// PurchaseInvoiceSapLock
public const string CounterNoteInSapMessage =
    "A contra-nota deste documento já existe no SAP: corrija ou cancele a nota no SAP e o Siagro acompanha pela sincronização.";
/// Own + SapDocEntry preenchido (a contra-nota emitida pelo SAP), em qualquer NfeStatus. O Terceiro da fatia 3 não passa aqui.
public static void EnsureNoCounterNoteInSap(PurchaseInvoice invoice);
```

Chamadas, depois das guardas existentes: Update (cabeçalho, valor **original** de `SapDocEntry`), linhas (create/update/delete), Excluir, Cancelar (só `afterNfe == false`: o `CancelAfterNfeAsync` da sincronização e do cancelamento pelo TaxPlus segue livre), Estornar. A contra-nota **sem** `SapDocEntry` continua editável e excluível; o esboço que sobrou sai pelo `erp.DeleteLeftoverDraftAsync`/`CancelLeftoverAsync` existentes (mesmo `RequestType`). "Cancelar NF-e" da contra-nota autorizada é a Task 14. A regra "contra-nota válida impede estornar/cancelar a nota do produtor" (`PurchaseInvoiceCounterNote.EnsureNoValidAsync`) não muda.

- [ ] **Step 1: testes que falham:** contra-nota com `SapDocEntry` em `Processing`, `Rejected` e `Authorized`: PATCH do cabeçalho, PATCH/POST/DELETE de linha, Excluir, Cancelar e Estornar (Confirmada) → `CounterNoteInSapMessage`; `CancelAfterNfeAsync` → cancela; contra-nota sem `SapDocEntry` com esboço aberto de tentativa anterior → Excluir apaga o esboço e o documento; Terceiro da fatia 3 com `SapDocEntry` → estorna como hoje (`PurchaseInvoicesReverseSapTests` sem edição).
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapCounterNoteLocks"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~PurchaseInvoice"`.
- [ ] **Step 5: commit** `feat(invoice): contra-nota no SAP bloqueia editar, excluir, estornar e cancelar`.

### Task 13: Extrair o núcleo do cancelamento pelo TaxPlus de `SapSalesInvoiceCancelService`

Refatoração pura (a venda e a devolução não mudam). **Escolha:** extrair a máquina (pedido `CancelNfe` → espera na SEFAZ → `CancelDocumentAsync` no SAP → cancelamento pós-NF-e), parametrizada por um alvo; a cópia teria de acompanhar à mão as saídas da espera (I1, M2, M3) conferidas no SAP real.

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapNfeCancellationCore.cs`, `ISapNfeCancellationTarget.cs`, `SalesInvoiceSapNfeCancellationTarget.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapSalesInvoiceCancelService.cs`

**Interfaces — Produces:**

```csharp
/// O que a máquina precisa do documento do Siagro.
internal interface ISapNfeCancellationTarget<TDocument> where TDocument : class, INfeDocument
{
    SapMarketingDocument KindOf(TDocument document);
    SapRequestDocumentType TypeOf(TDocument document);
    Task<TDocument?> FindAsync(Guid key, CancellationToken ct);         // rastreado
    Task EnsureCanCancelAsync(Guid key);                                 // ensaio das regras antes da SEFAZ
    Task CancelAfterNfeAsync(Guid key, string userName);
    void SetPending(TDocument document, string reason);                  // venda: SapInvoicePendencies.TrySet; compra: SapPurchaseInvoiceSync
    void Touch(TDocument document, string userName);
    int? SapDocEntry(TDocument document);
}

internal sealed class SapNfeCancellationCore<TDocument>(IUnitOfWork db, ITaxPlusApiClient api, TaxPlusSalesInvoiceLocator locator,
    ISapServiceLayerClient sap, SapServiceLayerOptions serviceLayerOptions, SapErpDbContext sapDb, SapDocumentRequestLog log,
    NfeNumberReservationService emissionLock, TimeProvider clock, ILogger logger, Func<TimeSpan, CancellationToken, Task> delay,
    ISapNfeCancellationTarget<TDocument> target) where TDocument : class, INfeDocument
{
    Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName, Func<TDocument, Task> ensureCancellable);
    Task<SiagroCancellationContinuation> ContinueInRoundAsync(Guid key, bool callSap, CancellationToken ct);
}
```

Movem-se para o núcleo, com o corpo de hoje: `RequestAsync`, `ContinueCoreAsync`, `FollowNfeCancellationAsync`, `CloseNfeCancelledAsync`, `IsCancelledInSapAsync` (lê OINV/ORIN/OPCH pelo `KindOf`), `NotReceivedAsync`, `TimeOutAsync`, `RestoreAuthorizationAsync`, `RejectAsync`, `CancelSapInvoiceAsync`, `CancelDocumentAsync`, `OutcomeAsync`, `AcquireDocumentLockAsync`, os registros `Step`/`Progress`. Ficam em `SapSalesInvoiceCancelService`, com a mesma assinatura: todas as `public const`, `IsRequestOpen`, `CancelAsync`, `ContinueAsync`, `ContinueInRoundAsync`, `HasOpenRequestAsync`, `FindOpenRequestsAsync`, `RejectedCancellationReason`, `EnsureOwnReturnNoteAsync` (passado como `ensureCancellable`). O construtor não muda.

- [ ] **Step 1: linha de base.** `--filter "FullyQualifiedName~SapSalesInvoiceCancel|FullyQualifiedName~SapSalesReturnCancel|FullyQualifiedName~SapInvoiceSync|FullyQualifiedName~SalesInvoiceNfeCanceller"` — anotar o total.
- [ ] **Step 2: extrair.** - [ ] **Step 3: mesmo total, verde**; `git diff --stat -- SiagroB1.Application.Tests` vazio.
- [ ] **Step 4: commit** `refactor(sap): núcleo do cancelamento da NF-e pelo TaxPlus independente do documento de saída`.

### Task 14: "Cancelar NF-e" da contra-nota pelo TaxPlus e pelo SAP

**Files:**
- Create: `SiagroB1.Application/Services/Nfe/IPurchaseInvoiceNfeCanceller.cs` (interface + `SefazPurchaseInvoiceNfeCanceller` + `UnavailablePurchaseInvoiceNfeCanceller`)
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceCancelService.cs`, `PurchaseInvoiceSapNfeCancellationTarget.cs`
- Modify: `SiagroB1.Web/Actions/Nfe/PurchaseInvoicesCancelNfeController.cs` (recebe a porta)
- Modify: `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs` (`ContinueSiagroCancellationsAsync` também continua os pedidos da compra, pelo serviço opcional resolvido do escopo)
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddStandAloneServices`), `SapFiscalAddonExtensions.cs` (TaxPlusApi → SAP; InvOne/nenhum → Unavailable)
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseInvoiceCancelServiceTests.cs`, `Support/FakeTaxPlusApiClient.cs`, acréscimo em `SapFiscalAddonRegistrationTests.cs`

**Interfaces — Produces:**

```csharp
public interface IPurchaseInvoiceNfeCanceller { Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName); }
public class SefazPurchaseInvoiceNfeCanceller(PurchaseInvoicesNfeCancelService inner) : IPurchaseInvoiceNfeCanceller;
public class UnavailablePurchaseInvoiceNfeCanceller : IPurchaseInvoiceNfeCanceller   // UnavailableSalesInvoiceNfeCanceller.Message

public class SapPurchaseInvoiceCancelService(IUnitOfWork db, ITaxPlusApiClient api, TaxPlusSalesInvoiceLocator locator,
    ISapServiceLayerClient sap, SapServiceLayerOptions serviceLayerOptions, SapErpDbContext sapDb, SapDocumentRequestLog log,
    PurchaseInvoicesCancelService cancel, NfeNumberReservationService emissionLock, TimeProvider clock,
    ILogger<SapPurchaseInvoiceCancelService> logger, Func<TimeSpan, CancellationToken, Task>? delay = null)
    : IPurchaseInvoiceNfeCanceller
{
    public const string NotCounterNoteMessage = "Em SAPB1 só a NF-e da contra-nota emitida pelo SAP é cancelada pelo Siagro.";
    public Task<NfeIssueOutcomeDto> CancelAsync(Guid key, string? justification, string userName);
    public Task<SiagroCancellationContinuation> ContinueInRoundAsync(Guid key, bool callSap, CancellationToken ct = default);
    public virtual Task<IReadOnlyList<Guid>> FindOpenRequestsAsync(CancellationToken ct = default);   // tipo PurchaseInvoice
}
```

Alvo da compra: `KindOf → PurchaseInvoice` (`PurchaseInvoices(n)/Cancel`, lote tipo 18), `TypeOf → SapRequestDocumentType.PurchaseInvoice`, `EnsureCanCancelAsync → cancel.EnsureCanCancelAsync`, `CancelAfterNfeAsync → cancel.CancelAfterNfeAsync`, `SetPending → PurchaseInvoiceSapTracking.SetPending`. `ensureCancellable`: contra-nota acompanhada com `SapDocEntry` e `NfeStatus Authorized`, senão `NotCounterNoteMessage`/`SapSalesInvoiceCancelService.OnlyAuthorizedMessage`. Justificativa 15–255 com `JustificationLengthMessage`. A trava é `nfe:{Key}` (o núcleo); o STANDALONE continua no `PurchaseInvoicesNfeCancelService`.

- [ ] **Step 1: testes que falham:** autorizada → pedido ao TaxPlus com a justificativa, status 8 → 10 no falso → `PurchaseInvoices(139138)/Cancel` (`CancelledPurchaseInvoices == [139138]`) → documento `Cancelled`, `NfeStatus Cancelled`; justificativa de 14 e de 256 caracteres → recusa sem chamada; SAP recusa o cancelamento da nota → NF-e cancelada, documento Autorizado com o aviso `SapRefusedPrefix…` e a rodada tenta de novo (`ContinueInRoundAsync`); TaxPlus rejeita o evento → `RejectedPrefix` e documento intacto; não contra-nota → `NotCounterNoteMessage`; escrita bloqueada → recusa antes do TaxPlus. Registro: TaxPlusApi resolve `SapPurchaseInvoiceCancelService`; InvOne → Unavailable; STANDALONE → Sefaz. `SapSalesInvoiceCancelServiceTests` sem edição.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseInvoiceCancel|FullyQualifiedName~SapFiscalAddonRegistration"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap|FullyQualifiedName~PurchaseInvoicesNfeCancel"`.
- [ ] **Step 5: commit** `feat(sap): cancelar a NF-e da contra-nota pelo TaxPlus e a nota no SAP`.

### Task 15: XML e DANFE da contra-nota (spec §6.7)

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapFiscalFilesCore.cs`, `SapPurchaseInvoiceFiscalFilesService.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapSalesInvoiceFiscalFilesService.cs` (delega ao núcleo; textos e assinaturas iguais)
- Modify: `SiagroB1.Web/Functions/Nfe/PurchaseInvoicesNfeXmlController.cs` (molde de `SalesInvoicesNfeXmlController`)
- Create: `SiagroB1.Web/Functions/Nfe/PurchaseInvoicesSapDanfeController.cs`; Modify: `ODataConfigurations.cs` (função `PurchaseInvoicesSapDanfe`)
- Modify: `SiagroB1.Web/Extensions/SapFiscalAddonExtensions.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseInvoiceFiscalFilesServiceTests.cs`, acréscimo em `SapIssuanceEdmTests.cs`

**Interfaces — Produces:**

```csharp
internal sealed class SapFiscalFilesCore(ITaxPlusApiClient api, TaxPlusSalesInvoiceLocator locator)
{
    Task<(byte[] Bytes, string FileName)> XmlAsync(int docEntry, string? branchCode, string accessKey, SapMarketingDocument kind, CancellationToken ct);
    Task<(byte[] Bytes, string FileName)> DanfeAsync(int docEntry, string? branchCode, string accessKey, SapMarketingDocument kind, CancellationToken ct);
}   // nomes "<chave>-procNFe.xml" e "<chave>.pdf"; TaxPlusApiException → DefaultException; não localizada → NotFoundInTaxPlusMessage

public class SapPurchaseInvoiceFiscalFilesService(AppDbContext app, ITaxPlusApiClient api, TaxPlusSalesInvoiceLocator locator)
{
    public Task<(byte[] Bytes, string FileName)> GetXmlAsync(Guid invoiceKey, CancellationToken ct = default);
    public Task<(byte[] Bytes, string FileName)> GetDanfeAsync(Guid invoiceKey, CancellationToken ct = default);
}   // só contra-nota com SapDocEntry, NfeStatus Authorized (ou Cancelled, como a tela já oferece) e chave;
    // senão SapSalesInvoiceFiscalFilesService.OnlyAuthorizedMessage. Documento sem SapDocEntry: o controller cai no fluxo STANDALONE.
```

E-mail automático: a venda em SAPB1 não enfileira e-mail na autorização vinda da sincronização (`SapInvoiceSyncService.AuthorizeAsync` não chama `NfeEmailTriggers`); a contra-nota segue igual — nada a fazer, só registrar no relatório.

- [ ] **Step 1: testes que falham:** XML e DANFE da contra-nota autorizada pedem o lote tipo 18 e devolvem os nomes exatos; Terceiro e Próprio sem `SapDocEntry` → `OnlyAuthorizedMessage`; `SapSalesInvoiceFiscalFilesServiceTests` sem edição; EDM da função nova.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~FiscalFiles"` - [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `dotnet build SiagroB1.sln`; suíte inteira `dotnet test SiagroB1.Application.Tests`.
- [ ] **Step 5: commit** `feat(sap): XML e DANFE da contra-nota pela API do TaxPlus`.

### Task 16: Frontend — Documento de Entrada, filial e "Integração SAP" (repo `siagro-b1-frontend`)

Worktree `C:\Projetos\SiagroB1\worktrees\gac-1226-own-entry\frontend` (branch `feature/gac-1226-sap-own-purchase-entry`), `yarn install` próprio se faltar `node_modules` (memória "worktree remove segue junção").

**Files:**
- Modify: `webapp/helpers/PurchaseInvoiceNfeHelpers.ts`, `webapp/helpers/SapIntegrationSettingsHelpers.ts`, `webapp/model/ServerRoutes.ts`
- Modify: `webapp/controller/purchaseInvoices/Detail.controller.ts`, `webapp/view/purchaseInvoices/Detail.view.xml`, `webapp/view/purchaseInvoices/fragments/Form.fragment.xml`
- Modify: `webapp/view/branchs/fragments/Form.fragment.xml` (bloco "Integração SAP", ~linha 155)
- Modify: `webapp/controller/sapIntegrationSettings/Main.controller.ts`, `webapp/view/sapIntegrationSettings/Main.view.xml`
- Test: `webapp/test/unit/helpers/PurchaseInvoiceNfeHelpers.qunit.ts`, `webapp/test/unit/helpers/SapIntegrationSettingsHelpers.qunit.ts`

**Interfaces:**
- Consumes: `SapWithholdingCodes`, `SapWithheldAmount`, `ProducerInvoiceKey`, `SapDocEntry`, `NfeStatus`, `NfeStatusReason` (EDM); `GET odata/SapWithholdingCodes()`, `GET odata/SapSupplierGroups()`, `SapIntegrationSettingsSave` com `RuralProducerGroupCodes`, `PurchaseInvoicesIssueNfe` sem `Series` em SAPB1, `PurchaseInvoicesCancelNfe`, `PurchaseInvoicesRefreshSapStatus`, `PurchaseInvoicesNfeXml`, `PurchaseInvoicesSapDanfe`; `ui>/sapMode` (tri-state).
- Produces:

```ts
// ServerRoutes
sapWithholdingCodes: '/odata/SapWithholdingCodes()',
sapSupplierGroups: '/odata/SapSupplierGroups()',
purchaseInvoicesSapDanfe: '/odata/PurchaseInvoicesSapDanfe',

// PurchaseInvoiceNfeHelpers (puras; sapMode undefined = não oferece nada)
export type CounterNoteSapFields = PurchaseSapFields & { ProducerInvoiceKey?: string; NfeStatus?: string;
  NfeStatusReason?: string; SapWithholdingCodes?: string; SapWithheldAmount?: number };
export function isSapCounterNote(doc: CounterNoteSapFields, sapMode?: boolean): boolean;      // Own+Normal+Nfe+ProducerInvoiceKey
export function canEditSapWithholding(doc: CounterNoteSapFields, sapMode?: boolean): boolean; // Pending && !SapDocEntry
export function sapWithholdingText(codes?: string): string;          // "" | "Sem retenção" | "E008, E009, E010"
export function toSapWithholdingCodes(selected: string[], none: boolean): string;   // "NONE" | "E008,E009,E010" | ""
export function counterNoteNfeBanner(doc: CounterNoteSapFields, sapMode?: boolean):
  { type: "Information" | "Success" | "Error" | "None"; text: string };
export function canCreateSapCounterNote(doc: PurchaseNfeState & { SapDocEntry?: number }, branchEmitsCounterNote: boolean,
  hasValidCounterNote: boolean, sapMode?: boolean): boolean;
export function isCounterNoteLockedBySap(doc: CounterNoteSapFields, sapMode?: boolean): boolean; // SapDocEntry preenchido
export function sapNetPayable(total: number, withheld?: number): number;

// SapIntegrationSettingsHelpers
export function groupCodesToKeys(csv?: string): string[];   // "112,113" → ["112","113"]
export function keysToGroupCodes(keys: string[]): string;   // ordenado, sem repetição
```

Textos fixos:
- Faixa da NF-e (`counterNoteNfeBanner`): `Processing` → Information "NF-e enviada ao SAP. Aguardando autorização."; `Authorized` → Success "NF-e autorizada."; `Rejected`/`Denied` → Error "NF-e rejeitada: {NfeStatusReason}"; demais → None "".
- Campo "Retenção (SAP)": MultiComboBox dos códigos (`código — nome (alíquota%)`) + CheckBox "Sem retenção"; editável só com `canEditSapWithholding`; gravado por PATCH de `SapWithholdingCodes`.
- "Retido no SAP" (`SapWithheldAmount`, moeda) e "Líquido a pagar" = `sapNetPayable(TotalDocumentValue, SapWithheldAmount)` só em contra-nota com `SapDocEntry`.
- Confirmação do "Emitir NF-e" em SAPB1: "Emitir a NF-e desta contra-nota pelo SAP ?" (sem diálogo de série; molde de `salesInvoices/Detail.controller.ts` `onIssueNfe`).
- Filial: CheckBox "Emite contra-nota de produtor" (`IssuesProducerCounterNote`) no bloco "Integração SAP" (`ui>/sapMode === true && sapState>/loaded === true`).
- "Integração SAP": MultiComboBox "Grupos de produtor rural" de `sapSupplierGroups`, salvo em `RuralProducerGroupCodes`.

Tela (só `ui>/sapMode === true`; STANDALONE nada aparece nem é consultado):
- Nota do produtor: "Gerar contra-nota" com `canCreateSapCounterNote` (Terceiro, Normal, Confirmada, NF-e, sem `SapDocEntry`, filial com a marca lida de `Branchs('<code>')?$select=IssuesProducerCounterNote`, sem contra-nota válida); o STANDALONE continua com `canCreateCounterNote` + `allUsagesAllowCounterNote`.
- Contra-nota: campo de retenção; "Emitir NF-e" (`NfeStatus None`, Pendente, sem `SapDocEntry`); faixa da NF-e; "Atualizar situação" (rota existente); XML (`purchaseInvoicesNfeXml`, o backend decide) e DANFE por `openSapDanfeViewer(ServerRoutes.purchaseInvoicesSapDanfe, ctx)`; "Cancelar NF-e" (diálogo de justificativa existente); "Concluir confirmação" existente quando `NfeConfirmationError`; Editar/Excluir/Cancelar/Estornar escondidos com `isCounterNoteLockedBySap`.

Armadilhas registradas: sem `<` cru em expression binding; sem `--` em comentário XML; propriedade lida só no controller precisa estar ligada na view (late property → 404); `ODataActionParameters` nulo para string ausente.

- [ ] **Step 1: testes QUnit que falham** para cada helper: cada combinação que tira o documento do alcance (STANDALONE, modo desconhecido, Terceiro, sem `ProducerInvoiceKey`, cancelado, com `SapDocEntry`) e os textos exatos acima; `toSapWithholdingCodes(["E010","E008","E008"], false) === "E008,E010"`; `toSapWithholdingCodes([], true) === "NONE"`; `sapNetPayable(125, 2.04) === 122.96`; `keysToGroupCodes(["114","112","112"]) === "112,114"`.
- [ ] **Step 2: ver falhar** (`yarn start`, página de testes, módulos `PurchaseInvoiceNfeHelpers` e `SapIntegrationSettingsHelpers`).
- [ ] **Step 3: implementar.**
- [ ] **Step 4:** `yarn ts-typecheck`, `yarn lint`, `yarn ui5lint` sem erro novo; testes novos passando. O `yarn test` completo pode falhar no limite de cobertura do repositório (pré-existente, memória "yarn test do frontend"): registrar a saída, não alterar o limite.
- [ ] **Step 5: commit** (repo frontend, branch conferido, pathspecs explícitos) `feat(invoice): contra-nota do produtor emitida pelo SAP no documento de entrada`.

### Task 17: Verificação real (controlador; nenhum subagente)

Sem código de produto. **Só o controlador** fala com SAP, Service Layer e TaxPlus. Tudo registrado em relatório, com prints para o cliente.

- [ ] **Preparação.** Aplicar `AddProducerCounterNoteSapSettings` numa **cópia** do banco local (memória "Banco local tem migrations de outros branches"). Subir Web, Gateway e o frontend do worktree (memória "Subir a stack local", profile `yktb`); anotar PIDs e encerrar só por eles. Conferir `ConnectionStrings:SapDB` e o `CompanyDB` da Service Layer e do TaxPlus = `SBO_YOKOTOBI_YJ_TST` — **abortar se não forem**. Senhas só por variável de ambiente. Configurar na tela: filial 3 com "Emite contra-nota de produtor"; grupos 112, 113, 114.
- [ ] **SAPB1 no navegador** (spec §9), documentos "TESTE SIAGRO GAC-1226", referenciando uma NF-e **real de homologação** (rejeição 267 senão):
  1. Nota do produtor (parceiro grupo 112) como Terceiro → Confirmar: confirma **sem** nota no SAP (`SapDocEntry` vazio, nenhuma OPCH nova).
  2. Gerar contra-nota → Próprio Pendente com "Retenção (SAP)" sugerida (conferir contra a última contra-nota do parceiro na sequência 44).
  3. Emitir NF-e → OPCH na sequência 44 com `U_ChaveAcesso`, `TaxDate`, `Comments`, retenção por linha; faixa "Enviada ao SAP".
  4. Acompanhar: com os códigos de imposto atuais a homologação rejeita (1115, spec §10) → faixa "Rejeitada" com o motivo. Se a consultoria já apontou os `RTE-*`: autorizada → documento Confirmado; baixar XML e DANFE; "Retido no SAP" = PCH5.
  5. Cancelar a OPCH rejeitada no SAP → "Atualizar situação" → Pendente limpo com o aviso; emitir de novo → outra OPCH.
  6. Autorizada: "Cancelar NF-e" com justificativa → TaxPlus 8 → 10, OPCH cancelada, documento Cancelado.
  7. Remessa (56) sem retenção: linha com `WTLiable tNO`, `DocTotal` esperado.
  8. Nota de Terceiro de cerealista (grupo 110) na filial 3 → lançada no SAP pela fatia 3 (sem regressão).
  9. Depois: listar no relatório toda OPCH de teste criada e o estado final (nada vivo além do esperado).
- [ ] **Regressão STANDALONE** (cópia da CEAGUI com a migration): gerar contra-nota, emitir em homologação, XML/DANFE, cancelar NF-e — igual a antes, sem campo nem botão do SAP. Em SAPB1: venda pela carga ainda transmite (fatias 1 e 2).
- [ ] **Suítes completas:** `dotnet test SiagroB1.Application.Tests`, `dotnet test SiagroB1.Fiscal.Tests`; frontend `yarn ts-typecheck`, `yarn lint`.
- [ ] **Atualizar a seção 10 da spec** com o que o teste real respondeu (commit `docs(sap): …` no backend).
