# GAC-1226 fatia 5: devolução de compra emitida pelo SAP (ORPC) — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Em SAPB1, "Devolver" um Documento de Entrada que o Siagro pôs no SAP (Terceiro da fatia 3 ou contra-nota da fatia 4) cria a devolução Própria Pendente como no STANDALONE; "Emitir NF-e" cria e efetiva a nota de crédito de fornecedor (`oPurchaseCreditNotes`, `ORPC`) baseada nas linhas da OPCH de origem, na sequência própria da filial, com a retenção da `PCH5` da origem; o add-on transmite; a sincronização acompanha a NF-e (TaxPlus tipo 19), confirma a devolução na autorização, baixa XML/DANFE e cancela pelo TaxPlus + `PurchaseCreditNotes(n)/Cancel`.

**Architecture:** Tudo reaproveita a máquina da fatia 4. O tipo do documento no SAP vira parâmetro: `SapMarketingDocument.PurchaseCreditNote` + `SapRequestDocumentType.PurchaseReturn` (Task 1), leituras de `ORPC/RPC1/RPC4/RPC5` parametrizadas pela tabela (Task 2), `SapPurchaseInvoiceDocumentCycle` recebendo o `SapMarketingDocument` (Task 3), fonte fiscal tipo 19 (Task 4). A devolução ganha montador (`SapPurchaseReturnDraftBuilder`, Task 7) e serviço de emissão (`SapPurchaseReturnIssueService`, Task 9) atrás de um despachante de `IPurchaseInvoiceNfeIssuer` (Task 9). O aplicador de situação da contra-nota é generalizado por tipo (Task 8) e o ramo C da sincronização inclui a devolução (Task 10). Cancelamento e arquivos fiscais ganham o alvo/tipo 19 (Task 11).

**Tech Stack:** .NET 10, EF Core (SQL Server; testes InMemory), B1SLayer, xUnit; OpenUI5 + TypeScript.

**Spec:** `docs/superpowers/specs/2026-12-03-gac-1226-sap-purchase-return-design.md` (aprovada pelo cliente; seção 4 é fato conferido no SAP de teste; o payload da seção 7 não muda). Máquina existente: plano da fatia 4 `docs/superpowers/plans/2026-12-02-gac-1226-sap-own-purchase-entry.md` (código em `main`).

## Global Constraints

- **Só o modo SAPB1 muda.** STANDALONE: nada muda — inclusive a recusa "A contra-nota não é devolvida: a devolução parte da escrituração da NF-e do produtor." e a natureza de devolução/número do item. Venda, Terceiro e contra-nota das fatias 1 a 4 não mudam de comportamento.
- Devolução **acompanhada** = SAPB1 **e** `IssuerType == Own` **e** `InvoiceType == Return` **e** `IsNfeReturn` **e** `TaxDocumentKind == Nfe` **e** origem (`PurchaseInvoiceOriginKey`) com `SapDocEntry` **e** `NfeIssuanceGate.IsActiveAsync(BranchCode)`. Predicado estático (sem banco, sem a origem): `PurchaseInvoiceSapTracking.IsPurchaseReturnKind` = Own + Return + `IsNfeReturn` + Nfe; o resto é conferido por quem chama. Estornar, excluir, cancelar, editar e a sincronização decidem por `SapDocEntry != null`.
- SAP de teste: só `SBO_YOKOTOBI_YJ_TST`. **Subagentes nunca chamam SAP, Service Layer, API do TaxPlus nem banco do SAP reais**; só o controlador, na Task 13 (e num `SELECT` de esquema de `ORPC/RPC1/RPC4/RPC5` antes da Task 2, resultado no despacho).
- Objeto da Service Layer: **`oPurchaseCreditNotes` / `PurchaseCreditNotes`** (tabelas `ORPC/RPC1/RPC4/RPC5`). **Nunca** `oPurchaseReturns` (`ORPD`, devolução de mercadoria, falha -5002).
- Nenhum campo de usuário novo no SAP; nenhuma chave nova de appsettings (se uma se mostrar necessária: **parar e reportar**, o instalador mudaria junto).
- Toda gravação pela Service Layer passa por `SapServiceLayerOptions.EnsureWritable`; serviços novos conferem `WriteBlockReason` **antes** de qualquer leitura ou gravação.
- Identificadores em inglês; texto de tela, mensagens e comentários em pt-BR. Textos da spec, verbatim:
  `"Esta nota do produtor não está no SAP: devolva pela contra-nota."`,
  `"Este documento não foi lançado no SAP pelo Siagro: faça a devolução direto no SAP."`,
  `"O item {0} já tem {1} devolvido no SAP fora do Siagro; disponível {2}."`,
  `"A linha do item {0} não foi achada na nota de entrada {1} do SAP."`,
  `"Não foi possível ler a retenção da nota de entrada {0} no SAP: tente de novo."`,
  `"A devolução foi cancelada no SAP em {0:dd/MM/yyyy}."`,
  `"Em SAPB1 o Siagro emite só a contra-nota do produtor e a devolução de compra."`,
  `"Confirme emitindo a NF-e."` (= `PurchaseInvoicesConfirmService.SapCounterNoteIssueFirstMessage`),
  `"Nota enviada ao SAP. Aguardando autorização."` (= `SapSalesInvoiceIssueService.SentReason`).
- Payload (spec §7): `DocObjectCode "oPurchaseCreditNotes"`, `CardCode` da origem, `BPL_IDAssignedToInvoice` = filial, `DocDate = DocDueDate` = hoje (Brasília, `SapSalesInvoiceIssueService.BrasiliaToday`), `SequenceCode = Branch.SapNfSequenceCode`, **sem** `SequenceSerial`/`SeriesString`/`SequenceModel`/`U_ChaveAcesso`/`TaxCode`; `Comments = "SIAGRO <ref> DOC <InvoiceNumber>. REF. A NF <número sem zeros> DO DIA <dd/MM/yyyy>. <motivo>"` cortado em 254; `TaxExtension` com transporte e pesos **da devolução**; linha baseada `BaseType 18`, `BaseEntry` = `SapDocEntry` da origem, `BaseLine` = `LineNum` da PCH1, `Quantity` devolvida, depósito da filial, utilização da linha de origem, com `WithholdingTaxLines` (códigos distintos da `PCH5` da origem) ou `"WTLiable":"tNO"` (origem sem PCH5, ou utilização `FreeChrgBP = 'Y'`).
- Conferência do total: `SapPurchaseInvoiceTotalCheck.Evaluate(..., mismatchMessage, withholding)` — Σ linhas devolvidas com cobrança = `DocTotal + WTAmount` (tolerância `SapSalesInvoiceDraftService.TotalTolerance`). Tempo mínimo de incerteza: `SapSalesInvoiceDraftService.HasSettled`.
- A trava `nfe:{Key}` (`NfeNumberReservationService.AcquireEmissionLockAsync`) **não é reentrante**: quem já a segura chama só entradas sem trava (`PurchaseInvoicesConfirmService.ConfirmAfterNfeAsync`, `PurchaseInvoiceNfeResultHandler.ConfirmHeldAsync`, `PurchaseInvoicesCancelService.CancelAfterNfeAsync`).
- **DI nos dois modos, em toda tarefa:** `Program.cs` registra os serviços SAPB1 (`AddSapPurchaseInvoiceDocument`) **antes** de `AddApplicationServices`, que usa `TryAdd` para o padrão STANDALONE. Toda tarefa que cria/troca serviço injetado acrescenta caso a `PurchaseInvoiceErpDocumentRegistrationTests` (ou `SapFiscalAddonRegistrationTests`) que monta o provider em **SAPB1 e STANDALONE** e resolve `IPurchaseInvoiceNfeIssuer`, `IPurchaseInvoiceNfeCanceller` e os controllers tocados. Dependência nova em construtor existente entra **no fim e opcional** (`= null`).
- EF InMemory esconde LINQ que o SQL Server não traduz: **toda** consulta nova em `AppDbContext` ou `SapErpDbContext` fica em método `internal static IQueryable<…>` e ganha teste com o provedor SqlServer e `ToQueryString()` em `SiagroB1.Application.Tests/Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`.
- Testes de incerteza e idempotência afirmam **contagens exatas** (`Assert.Equal(1, fake.ConvertedDrafts.Count)`, `CreateAttempts == n`), nunca `<=`.
- Parâmetro de ação OData que a tela SAPB1 omite é `.Optional()` no EDM e tratado como ausente (`ODataActionParameters` nulo; memória "ODataActionParameters vem null").
- **Uma migration só**, do `AppDbContext` (Task 5): separar o índice único `IX_PURCHASE_INVOICES_SapDocEntry` por `IsNfeReturn` (ORPC e OPCH numeram à parte), commit com `DB: SplitPurchaseInvoiceSapDocEntryUniqueIndex`. Só `dotnet ef migrations add`; **nunca** `database update`.
- Token, senha e connection strings nunca em log, exceção, teste ou repositório.
- Commits: `tipo(escopo): descrição pt-BR` (escopos `invoice`, `sap`), rodapés `Refs: GAC-1226`, `DB: <Migration>` quando houver, `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`, `Claude-Session: https://claude.ai/code/session_01GhxoamzPxRrQhuYkAPmsaG`. Antes de cada commit: conferir o branch `feature/gac-1226-sap-purchase-return` (worktrees `C:\Projetos\SiagroB1\worktrees\gac-1226-purchase-return\{backend,frontend}`), `git add` em todo arquivo novo logo ao criar, commit com **pathspecs explícitos**. **Nunca `git push`**, nunca merge.
- Processos: encerrar só pelo PID aberto pela própria tarefa; nunca `taskkill /IM`.
- Testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`. Teste existente só muda onde este plano diz; outro ajuste vai no relatório com o motivo.

## Review Focus

1. **Saldo devolvível entre Siagro e SAP** (devolução digitada direto no SAP, devolução do Siagro já no SAP, devolução cancelada). Esperado: disponível = comprado − devolvido no Siagro (vivo) − `RPC1` vivas baseadas na OPCH que **não** são de devolução do Siagro (excluídas pelo `SapDocEntry` delas); nem conta duas vezes nem esquece (Tasks 2 e 6).
2. **`BaseLine` pela posição** (spec §6.3). Linhas da origem repetindo item, quantidades iguais, origem com linha removida no SAP. Esperado: posição em `SapPurchaseInvoiceDraftBuilder.Ordered` → `LineNum` conferido por `ItemCode` **e** quantidade; qualquer divergência recusa com o texto da spec, nunca adivinha (Task 7).
3. **Queda entre a efetivação e a gravação** do "Emitir NF-e". Esperado: o próximo "Emitir" e a rodada **adotam** a ORPC; `Assert.Equal(1, fake.ConvertedDrafts.Count)` somando tudo (Tasks 9 e 10).
4. **Autorizada com o documento travado ou a confirmação falhando**. Esperado: rodada pula sem log de erro; confirmação recusada deixa `Authorized` + Pendente + `NfeConfirmationError`, "Concluir confirmação" refaz (Task 10).
5. **ORPC cancelada no SAP antes e depois de autorizar.** Antes: Pendente limpa, ciclo fechado, nova emissão cria outro esboço. Depois: `NfeStatus Cancelled` + `CancelAfterNfeAsync` (Task 10).
6. **Nada vaza para STANDALONE nem para as fatias 1–4**: o despachante só desvia a devolução acompanhada; a recusa de devolver contra-nota continua no STANDALONE; contra-nota e Terceiro seguem idênticos (Tasks 6, 9).

---

### Task 1: Tipo do documento — `PurchaseCreditNote` e `PurchaseReturn`

**Files:**
- Modify: `SiagroB1.Domain/Dtos/Sap/SapMarketingDocument.cs` (enum + `SapMarketingDocumentInfo`), `SiagroB1.Domain/Enums/SapRequestEnums.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapDocumentRequestLog.cs` (`KindOf`, `TypeOf`, os dois ramos `documentType == PurchaseInvoice` de `LastErrorAsync`), `SapDraftOrphanCleaner.cs` (onde tratar `PurchaseInvoice`, tratar também `PurchaseReturn`)
- Modify: `SiagroB1.Web/Functions/PurchaseInvoices/PurchaseInvoicesSapLastErrorController.cs`
- Test: acréscimos em `SiagroB1.Application.Tests/Sap/SapMarketingDocumentKindTests.cs`, `SapDocumentRequestLogTests` (o arquivo existente que cobre `LastErrorAsync`), `PurchaseInvoiceErpDocumentRegistrationTests.cs`

**Interfaces — Produces:**

```csharp
// SapMarketingDocument: novo membro PurchaseCreditNote
// SapMarketingDocumentInfo: EntitySet → "PurchaseCreditNotes"; DocObjectCode → "oPurchaseCreditNotes";
//   TaxPlusDocType → 19; FromDocObjectCode("oPurchaseCreditNotes") → PurchaseCreditNote.
// B1SLayerServiceLayerClient.CancelDocumentAsync já usa EntitySet: PurchaseCreditNotes(n)/Cancel sem mudança.

// SapRequestDocumentType
/// Devolução de compra (GAC-1226 fatia 5): o esboço é de nota de crédito de fornecedor (ORPC). DocumentKey = PurchaseInvoice.
PurchaseReturn = 3,
// SapDocumentRequestLog.KindOf(PurchaseReturn) == PurchaseCreditNote e TypeOf inverso.
// Os dois ramos de LastErrorAsync que hoje testam PurchaseInvoice valem para PurchaseInvoice OU PurchaseReturn.
```

`PurchaseInvoicesSapLastErrorController`: o documento é o mesmo `PurchaseInvoice`; o erro mais recente vem de `PurchaseInvoice` **ou** `PurchaseReturn` (método novo `LastErrorAsync(Guid key, params SapRequestDocumentType[] types)` que pega o pedido mais recente entre os tipos; a sobrecarga atual delega). Consulta nova → teste de tradução.

- [ ] **Step 1: testes que falham:** `EntitySet/DocObjectCode/TaxPlusDocType(PurchaseCreditNote)` = `"PurchaseCreditNotes"/"oPurchaseCreditNotes"/19`; `FromDocObjectCode` ida e volta; `KindOf/TypeOf(PurchaseReturn)`; `LastErrorAsync(key, PurchaseInvoice, PurchaseReturn)` devolve o `Failed` de `PurchaseReturn` mais recente e ignora o resolvido `SapDraftOrphanCleaner.ResolvedPrefix`; tradução SqlServer da consulta multi-tipo; registro nos dois modos resolve `PurchaseInvoicesSapLastErrorController`. Testes existentes de venda/compra **sem edição**.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapMarketingDocumentKind|FullyQualifiedName~SapDocumentRequestLog"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap|FullyQualifiedName~SqlTranslation"`.
- [ ] **Step 5: commit** `feat(sap): tipo nota de crédito de fornecedor e pedido de devolução de compra`.

### Task 2: Leituras do SAP — ORPC/RPC1/RPC4/RPC5, PCH5 da origem, saldo devolvido no SAP

**Pré-requisito (controlador, só `SELECT`):** `INFORMATION_SCHEMA.COLUMNS` de `ORPC`, `RPC1` (BaseType, BaseEntry, BaseLine, Quantity, LineNum), `RPC4`, `RPC5` em `SBO_YOKOTOBI_YJ_TST`; vai no despacho. Nomes divergentes do padrão B1: vale o real, registrar no relatório.

**Files:**
- Create: `SiagroB1.Domain/Entities/SAP/SapPurchaseCreditNote.cs` (`ORPC`, mesmas colunas mapeadas de `SapPurchaseInvoice`), `SapPurchaseCreditNoteLine.cs` (`RPC1` + `BaseType`, `BaseEntry`, `BaseLine`), `SapPurchaseCreditNoteLineTax.cs` (`RPC4`), `SapPurchaseCreditNoteWithholding.cs` (`RPC5`)
- Modify: `SiagroB1.Infra/Context/SapErpDbContext.cs` (DbSets `SapPurchaseCreditNotes`, `SapPurchaseCreditNoteLines`, `SapPurchaseCreditNoteLineTaxes`, `SapPurchaseCreditNoteWithholdings`; chaves como as de OPCH)
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceReader.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseReturnReaderTests.cs`, acréscimos em `Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`

**Interfaces — Produces** (todos `virtual`; consultas em `internal static` para `ToQueryString`):

```csharp
// SapPurchaseInvoiceReader — parâmetro de tipo nas leituras já existentes (padrão = PurchaseInvoice: chamadores atuais intactos)
public virtual Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(int docEntry, CancellationToken ct = default);          // existente
public virtual Task<SapPurchaseInvoiceRef?> FindByDocEntryAsync(SapMarketingDocument kind, int docEntry, CancellationToken ct = default);
public virtual Task<IReadOnlyList<SapPurchaseInvoiceRef>> FindByDocEntriesAsync(SapMarketingDocument kind, IReadOnlyCollection<int> docEntries, CancellationToken ct = default);
public virtual Task<IReadOnlyList<SapPurchaseLineTaxes>> ReadLineTaxesAsync(SapMarketingDocument kind, int docEntry, CancellationToken ct = default);
public virtual Task<IReadOnlyList<SapPurchaseLineAmount>> ReadLineAmountsAsync(SapMarketingDocument kind, int docEntry, CancellationToken ct = default);
public virtual Task<SapWithholdingRead> ReadWithholdingAsync(SapMarketingDocument kind, int docEntry, CancellationToken ct = default);
// kind fora de {PurchaseInvoice, PurchaseCreditNote} → ArgumentOutOfRangeException.

/// Linhas da OPCH (PCH1) por LineNum: base da devolução (spec §6.3).
public sealed record SapPurchaseBaseLine(int LineNum, string ItemCode, decimal Quantity, int? Usage);
public virtual Task<IReadOnlyList<SapPurchaseBaseLine>> ReadBaseLinesAsync(int purchaseDocEntry, CancellationToken ct = default);

/// RPC1 de ORPC VIVA (CANCELED = 'N') com BaseType 18 e BaseEntry = OPCH: Σ Quantity por BaseLine, excluindo as ORPC
/// cujo DocEntry está em excludeCreditNotes (as devoluções do próprio Siagro, contadas pelo saldo do Siagro).
public virtual Task<IReadOnlyDictionary<int, decimal>> ReturnedInSapByBaseLineAsync(int purchaseDocEntry,
    IReadOnlyCollection<int> excludeCreditNotes, CancellationToken ct = default);
```

**Ruling:** a spec diz "parametrizadas pela tabela"; EF não troca a tabela por parâmetro, então cada leitura com `kind` tem duas consultas estáticas (OPCH e ORPC) e um `switch`. `ReadWithholdingAsync(int)` existente continua lendo PCH5 (é a "PCH5 da origem").

- [ ] **Step 1: testes que falham** (InMemory por `SapLookupTestContext`): ORPC 1687 achada por `FindByDocEntryAsync(PurchaseCreditNote, 1687)` e **não** a OPCH 1687 de mesmo número (e vice-versa); `ReadLineTaxesAsync/ReadLineAmountsAsync/ReadWithholdingAsync(PurchaseCreditNote, …)` leem RPC1/RPC4/RPC5; `ReadBaseLinesAsync(139151)` ordenado por `LineNum`; saldo: OPCH 139151 com ORPC viva por fora (40 na linha 0), ORPC cancelada (`'Y'`) ignorada, ORPC do Siagro (em `excludeCreditNotes`) ignorada, ORPC baseada em outra OPCH ignorada, linha com `BaseType 13` ignorada → `{0: 40}` exato; tradução SqlServer de **cada** consulta nova (cita `[ORPC]`, `[RPC1]`, `[RPC4]`, `[RPC5]`, `[PCH1]`).
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseReturnReader"`
- [ ] **Step 3: implementar.**
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap|FullyQualifiedName~SqlTranslation"` (leituras de OPCH antigas intactas).
- [ ] **Step 5: commit** `feat(sap): leitura da nota de crédito de fornecedor e do saldo devolvido no SAP`.

### Task 3: `SapPurchaseInvoiceDocumentCycle` parametrizado pelo tipo (refatoração + extensão)

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceDocumentCycle.cs`
- Test: acréscimo em `SiagroB1.Application.Tests/Sap/SapPurchaseInvoiceDocumentCycleKindTests.cs` (novo)

**Interfaces — Produces:**

```csharp
// construtor: novo último parâmetro opcional
//   SapMarketingDocument kind = SapMarketingDocument.PurchaseInvoice
// Todo uso fixo de SapMarketingDocument.PurchaseInvoice (alvo do núcleo, FindDraftByReferenceAsync, CancelDocumentAsync,
// releituras de OPCH, tipo do pedido no log via SapDocumentRequestLog.TypeOf(kind)) passa a usar `kind`; as releituras
// usam reader.FindByDocEntryAsync(kind, …)/FindByDocEntriesAsync(kind, …) da Task 2.
```

- [ ] **Step 1: linha de base** `--filter "FullyQualifiedName~SapPurchaseInvoice|FullyQualifiedName~SapCounterNote"` — anotar o total.
- [ ] **Step 2: testes que falham** (novo arquivo): ciclo com `kind: PurchaseCreditNote` — `CreateDraftAsync` grava pedido `PurchaseReturn`; `ProbePreviousAttemptAsync` procura o esboço por referência como `PurchaseCreditNote` e relê em ORPC (não OPCH); `CancelNoteAsync` chama `CancelDocumentAsync(PurchaseCreditNote, n)` (`fake.CancelledCreditNotes`/lista equivalente do falso, criar se não existir em `Support/FakeSapServiceLayerClient.cs`).
- [ ] **Step 3: implementar.**
- [ ] **Step 4:** testes novos verdes; linha de base com o **mesmo total**; `git diff --stat -- SiagroB1.Application.Tests` só com os arquivos novos/falso.
- [ ] **Step 5: commit** `refactor(sap): ciclo da nota de entrada no SAP parametrizado pelo tipo do documento`.

### Task 4: Fonte fiscal e sonda do TaxPlus para a nota de crédito de fornecedor (tipo 19)

**Files:**
- Modify: `SiagroB1.Domain/Interfaces/ISapFiscalDocumentSource.cs`, `SiagroB1.Application/Services/SAP/TaxPlusApiFiscalDocumentSource.cs`, `TaxPlusInvoiceProbeBuilder.cs` (braço `PurchaseCreditNote` lê `sap.SapPurchaseCreditNotes`), `TaxPlusBatchResolver.cs` (se tiver lista de tipos)
- Test: acréscimos em `TaxPlusApiFiscalDocumentSourceTests.cs`, `TaxPlusInvoiceProbeBuilderTests.cs`, `InvOneFiscalDocumentSourceTests.cs`, `Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`

**Interfaces — Produces:**

```csharp
// ISapFiscalDocumentSource (padrões: vazio / false, como GetForPurchaseInvoicesAsync)
Task<IReadOnlyDictionary<int, SapFiscalDocumentInfo>> GetForPurchaseCreditNotesAsync(
    IReadOnlyCollection<SapInvoiceRef> creditNotes, CancellationToken ct = default) => /* vazio */;
bool KnowsPurchaseCreditNotes => false;
// TaxPlusApiFiscalDocumentSource: molde de GetForPurchaseInvoicesAsync com SapMarketingDocument.PurchaseCreditNote; true.
```

- [ ] **Step 1: testes que falham:** lote `"9319" + "1687"` (formato de `TaxPlusBatchResolver`, spec §4 "93191687"); sonda da ORPC 1687 nunca lê a OPCH 1687; autorizada/rejeitada/cancelada por `Map`; InvOne e Null → vazio e `KnowsPurchaseCreditNotes == false`; tradução da consulta nova.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~TaxPlus|FullyQualifiedName~InvOneFiscal"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar** (+ `~Tests.Sap`).
- [ ] **Step 5: commit** `feat(sap): situação da NF-e da nota de crédito de fornecedor pela API do TaxPlus`.

### Task 5: Predicado, índice único separado e bloqueios da devolução no SAP (migration)

**Files:**
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoiceSapTracking.cs`, `PurchaseInvoiceSapLock.cs`
- Modify: `SiagroB1.Infra/Context/AppDbContext.cs` (~linha 582: índice de `PURCHASE_INVOICES`)
- Create: migration `SplitPurchaseInvoiceSapDocEntryUniqueIndex` em `SiagroB1.Migrations/AppContext`
- Modify: `PurchaseInvoicesConfirmService.cs` (guarda do Confirmar), `PurchaseInvoicesUpdateService.cs`, `PurchaseInvoicesItems{Create,Update,Delete}Service.cs`, `PurchaseInvoicesDeleteService.cs`, `PurchaseInvoicesCancelService.cs`, `PurchaseInvoicesReverseConfirmService.cs` (só se a guarda atual não cobrir)
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseReturnLocksTests.cs`, acréscimo em `Infra/AppDbContextModelTests.cs`

**Interfaces — Produces:**

```csharp
// PurchaseInvoiceSapTracking
/// Own + Return + IsNfeReturn + Nfe: a devolução de compra (falta a origem com SapDocEntry e o portão da filial).
public static bool IsPurchaseReturnKind(PurchaseInvoice invoice);

// AppDbContext
public const string PurchaseInvoiceSapDocEntryIndexName = "IX_PURCHASE_INVOICES_SapDocEntry";          // existente, + "AND [IsNfeReturn] = 0"
public const string PurchaseReturnSapDocEntryIndexName = "IX_PURCHASE_INVOICES_SapDocEntry_Return";   // novo, "... AND [IsNfeReturn] = 1"
```

- Índice: molde exato de `SplitSalesInvoiceSapDocEntryUniqueIndex` (venda). O `Up` só faz `DropIndex` + dois `CreateIndex` filtrados; nada de `UPDATE`. Gerador trazendo outra diferença → parar e reportar.
- Bloqueios: `PurchaseInvoiceSapLock.EnsureNoCounterNoteInSap` hoje cobre "Own + `SapDocEntry`" — **se** já pega a devolução (é Own), só renomear a mensagem é desnecessário: **Ruling:** manter o método e a constante (`CounterNoteInSapMessage`) e acrescentar `PurchaseReturnInSapMessage = "A devolução deste documento já existe no SAP: corrija ou cancele a nota no SAP e o Siagro acompanha pela sincronização."` escolhida por `IsPurchaseReturnKind`. Origem com devolução viva não estorna/cancela: regra do saldo existente, sem mudança.
- Confirmar: guarda da fatia 4 (`SapCounterNoteIssueFirstMessage`) passa a valer também para `IsPurchaseReturnKind` com origem `SapDocEntry` e filial ligada, `NfeStatus != Authorized` → "Confirme emitindo a NF-e.". Vale em `ConfirmAfterNfeAsync` (lá já Autorizada). A leitura da origem é consulta nova → tradução.

- [ ] **Step 1: testes que falham:** modelo tem os dois índices com os filtros exatos; devolução com `SapDocEntry` (Processing/Rejected/Authorized) → PATCH cabeçalho, linhas, Excluir, Cancelar (`afterNfe == false`), Estornar → `PurchaseReturnInSapMessage`; `CancelAfterNfeAsync` cancela; devolução sem `SapDocEntry` edita quantidades e exclui; Confirmar da devolução acompanhada `NfeStatus None` → "Confirme emitindo a NF-e."; devolução STANDALONE e devolução SAPB1 de origem sem `SapDocEntry` (não deveria existir) confirmam como hoje; testes da contra-nota (`SapCounterNoteLocksTests`, `SapCounterNoteConfirmGuardTests`) **sem edição**.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseReturnLocks|FullyQualifiedName~AppDbContextModel"`
- [ ] **Step 3: implementar.** `dotnet ef migrations add SplitPurchaseInvoiceSapDocEntryUniqueIndex --context AppDbContext --project SiagroB1.Migrations --startup-project SiagroB1.Web --output-dir AppContext`.
- [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~PurchaseInvoice|FullyQualifiedName~SqlTranslation"`.
- [ ] **Step 5: commit** (entidade de contexto, migration + Designer + snapshot, serviços, testes) `feat(invoice): devolução de compra no SAP bloqueia editar, excluir e estornar` + `DB: SplitPurchaseInvoiceSapDocEntryUniqueIndex`.

### Task 6: "Devolver" em SAPB1 (spec §6.1)

**Files:**
- Modify: `SiagroB1.Application/Services/Nfe/PurchaseInvoicesNfeReturnCreateService.cs` (`ValidateOriginAsync`, `ExecuteAsync`), `PurchaseInvoiceNfeReturnBalance.cs` (se o saldo do SAP entrar lá)
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseReturnBalance.cs`
- Modify: `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` (~linha 824: `ItemNumbers` `.Optional()`), o controller da ação `PurchaseInvoicesCreateNfeReturn` (ausente → sem números)
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapPurchaseInvoiceDocument`: `SapPurchaseReturnBalance`)
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseReturnCreateTests.cs`, `Sap/PurchaseReturnSapScenario.cs` (cenário das Tasks 6–11), acréscimos em `PurchaseInvoiceSapEdmTests.cs`, `PurchaseInvoiceErpDocumentRegistrationTests.cs`

**Interfaces — Produces:**

```csharp
// PurchaseInvoicesNfeReturnCreateService: novos últimos parâmetros
//   NfeIssuanceGate? issuanceGate = null, SapRuralProducerNoteRule? ruralProducers = null, SapPurchaseReturnBalance? sapBalance = null
public const string ProducerNoteNotInSapMessage = "Esta nota do produtor não está no SAP: devolva pela contra-nota.";
public const string NotPostedBySiagroMessage = "Este documento não foi lançado no SAP pelo Siagro: faça a devolução direto no SAP.";

/// Saldo devolvível no SAP (spec §6.1). Só leitura; falha de leitura → SapSalesInvoiceDraftService.SapReadFailedMessage.
public class SapPurchaseReturnBalance(IUnitOfWork db, SapPurchaseInvoiceReader reader, ILogger<SapPurchaseReturnBalance> logger)
{
    public const string ReturnedOutsideMessage = "O item {0} já tem {1} devolvido no SAP fora do Siagro; disponível {2}.";
    /// quantities: origem → quantidade pedida (unidade da origem). Exclui o próprio returnKey ao reemitir.
    public virtual Task EnsureWithinAsync(PurchaseInvoice origin, IReadOnlyDictionary<Guid, decimal> quantities, Guid? returnKey = null);
}

// PurchaseReturnSapScenario (teste): CounterNoteSapScenario + Terceiro F008055 Confirmado com SapDocEntry 139151 (OPCH, PCH1
// linha 0 P000803 100 × 1,25, utilização 47, PCH5 E009), contra-nota Authorized com SapDocEntry 138876 e nota do produtor NF 78
// de 13/11/2026; filial 3 SapNfSequenceCode 44, SapWarehouseCode "02"; OUSG 47 e 56 (56 FreeChrgBP 'Y').
```

Ramo SAPB1 (`issuanceGate?.IsSapB1 == true`), antes das regras atuais e depois de complemento/custódia (que ficam):
1. Portão `issuanceGate.IsActiveAsync(origin.BranchCode)` (mensagem atual).
2. Terceiro sem `SapDocEntry` e `ruralProducers.StaysInSiagroAsync(origin)` → `ProducerNoteNotInSapMessage`; outro sem `SapDocEntry` → `NotPostedBySiagroMessage`.
3. Aceita: Terceiro `IsTrackedKind` Confirmado com `SapDocEntry`; contra-nota `IsCounterNoteKind` Confirmada `Authorized` com `SapDocEntry` (**não** passa pela recusa STANDALONE da contra-nota). Própria que não é contra-nota → `NotPostedBySiagroMessage`.
4. Sem `ResolveReturnUsagesAsync`/`ResolveThirdPartyUsageAsync`/`ResolveThirdPartyItemNumbersAsync`/`EnsureEntryItemNumbers`: utilização da linha = da linha de origem; `ItemNumber` nulo.
5. Motivo, quantidade > 0, `PurchaseInvoiceNfeReturnBalance.EnsureWithinAsync`, `EnsureOriginUnits`: como hoje. Depois `sapBalance.EnsureWithinAsync`.
6. Cria como hoje (Own, Return, `IsNfeReturn`, Pendente, origem e chaves por linha), sem cálculo de imposto do Siagro.

- [ ] **Step 1: testes que falham:** devolução parcial de Terceiro (40 de 100) e de contra-nota criadas Pendentes com utilização 47 da origem; recusas exatas: Terceiro produtor rural sem `SapDocEntry` → `ProducerNoteNotInSapMessage`; Terceiro de cerealista sem `SapDocEntry` → `NotPostedBySiagroMessage`; Própria comum autorizada → `NotPostedBySiagroMessage`; contra-nota não `Authorized` → recusa; filial desligada → mensagem do portão; complemento/custódia → mensagens atuais; 40 devolvidos por fora no SAP + pedido de 70 → `"O item P000803 já tem 40 devolvido no SAP fora do Siagro; disponível 60."` (formato numérico pt-BR, como as mensagens de saldo atuais); devolução do Siagro já no SAP (ORPC em `excludeCreditNotes`) não conta duas vezes; leitura do SAP que lança → `SapReadFailedMessage`; EDM `ItemNumbers` opcional e ação sem `ItemNumbers` aceita; registro nos dois modos. STANDALONE: `PurchaseInvoicesNfeReturn*`/`ThirdPartyPurchaseReturn*` existentes **sem edição** (inclusive "A contra-nota não é devolvida…"); tradução das consultas novas (origem por chave, devoluções do Siagro com `SapDocEntry`).
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseReturnCreate"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~PurchaseInvoice|FullyQualifiedName~NfeReturn|FullyQualifiedName~Edm"`.
- [ ] **Step 5: commit** `feat(invoice): devolver em SAPB1 o documento de entrada lançado no SAP pelo Siagro`.

### Task 7: Montador do esboço da devolução e `SapDraftLine.BasedWithholding` (spec §7)

**Files:**
- Modify: `SiagroB1.Domain/Dtos/Sap/SapDraftRequest.cs` (fábrica nova em `SapDraftLine`)
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseReturnDraftBuilder.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseReturnDraftBuilderTests.cs`

**Interfaces — Produces:**

```csharp
// SapDraftLine
/// Linha baseada com retenção (mesmas regras de PricedWithholding: liable=false → WTLiable "tNO" sem códigos;
/// liable=true → códigos não vazios, WTLiable nulo).
public static SapDraftLine BasedWithholding(int baseType, int baseEntry, int baseLine, decimal quantity, string warehouseCode,
    int usage, IReadOnlyList<string> wtCodes, bool liable);

public static class SapPurchaseReturnDraftBuilder
{
    public const int PurchaseInvoiceBaseType = 18;
    public const string NoSequenceMessage = SapCounterNoteDraftBuilder.NoSequenceMessage;
    public const string BaseLineNotFoundMessage = "A linha do item {0} não foi achada na nota de entrada {1} do SAP.";
    /// "SIAGRO <ref> DOC <n>. REF. A NF <num> DO DIA <dd/MM/yyyy>. <motivo>" em uma linha, cortado em 254.
    public static string Comments(string reference, string? invoiceNumber, string? originNumber, DateTime originDate, string? reason);
    /// Posição da linha de origem em SapPurchaseInvoiceDraftBuilder.Ordered(origem) → LineNum; confere ItemCode e quantidade
    /// (SapPurchaseInvoiceReadBack.QuantityTolerance). Divergência → DefaultException(BaseLineNotFoundMessage, item, DocNum).
    public static IReadOnlyDictionary<Guid, int> MapBaseLines(PurchaseInvoice origin, IReadOnlyList<PurchaseInvoiceItem> originItems,
        IReadOnlyList<SapPurchaseBaseLine> sapLines);
    public static SapDraftRequest Build(PurchaseInvoice returnInvoice, IReadOnlyList<PurchaseInvoiceItem> orderedLines,
        PurchaseInvoice origin, IReadOnlyDictionary<Guid, int> baseLines, Branch branch, string reference, string? vehicleState,
        DateOnly today, IReadOnlyList<string> originWithholdingCodes, IReadOnlySet<int> freeOfChargeUsages,
        string originNumber, DateTime originDate);
}
```

Decisões: número/data no comentário — Terceiro: `TaxDocumentNumber` sem zeros + `IssueDate` da origem; contra-nota: da nota do produtor (`ProducerInvoiceKey` → `TaxDocumentNumber` sem zeros + `IssueDate`), na falta, os da contra-nota (spec §11). Quem chama (Task 9) resolve e passa `originNumber/originDate`. `TaxExtension` como `SapPurchaseInvoiceDraftBuilder`, com transportadora/veículo/UF/pesos **da devolução** (lição R3 da fatia 2). `liable = originWithholdingCodes.Count > 0 && !freeOfChargeUsages.Contains(usage)`. Ordem das linhas: `SapPurchaseInvoiceDraftBuilder.Ordered`. Totais conferidos por `SapPurchaseInvoiceTotalCheck.Evaluate` (Task 9), sem montador de total novo.

**Ruling (spec §6.3):** fica a posição conferida, sem coluna `SapLineNum`; se a Task 13 mostrar ordem não confiável, a coluna vira tarefa nova (não nesta fatia).

- [ ] **Step 1: testes que falham:** JSON de `B1SLayerServiceLayerClient.SerializeDraft(Build(...))` com o exemplo da spec §7 (F008055, filial 3, sequência 44, OPCH 139151 linha 0, 40, depósito "02", utilização 47, E009, referência `P112230`, `DE000025`, NF 198255 de 02/12/2026, "Produto fora do padrão.", hoje 03/12/2026) contém `"DocObjectCode":"oPurchaseCreditNotes"`, `"SequenceCode":44`, `"DocDate":"2026-12-03"`, `"DocDueDate":"2026-12-03"`, `"BaseType":18`, `"BaseEntry":139151`, `"BaseLine":0`, `"Quantity":40`, `"WithholdingTaxLines":[{"WTCode":"E009"}]` e o `Comments` exato; **não** contém `U_ChaveAcesso`, `SequenceSerial`, `SeriesString`, `SequenceModel`, `TaxCode`, `ItemCode`, `UnitPrice`; origem sem PCH5 → todas `"WTLiable":"tNO"`; linha 56 → `tNO` e a 47 com códigos; contra-nota → comentário com "NF 78 DO DIA 13/11/2026"; `MapBaseLines`: posição 2 com `LineNum` 2 confere; item trocado → `BaseLineNotFoundMessage` exata; quantidade diferente → recusa; PCH1 com menos linhas → recusa; item repetido em duas linhas mapeia pela posição; `BasedWithholding(liable: true, [])` lança; JSON de `Based` antigo idêntico ao de hoje (comparar string).
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseReturnDraftBuilder"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap"`.
- [ ] **Step 5: commit** `feat(sap): esboço da devolução de compra baseado na nota de entrada com a retenção da origem`.

### Task 8: Aplicador de situação generalizado (contra-nota e devolução)

Vem antes da emissão (Task 9 consome o aplicador na leitura imediata) e da sincronização (Task 10).

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapCounterNoteStatusApplier.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseReturnStatusApplierTests.cs`

**Interfaces — Produces:**

```csharp
// SapCounterNoteStatusApplier (nome mantido — Ruling abaixo)
public const string ReturnCancelledInSapMessage = "A devolução foi cancelada no SAP em {0:dd/MM/yyyy}.";
public const string ReturnStatusUnavailableMessage =
    "A situação da NF-e da devolução não está disponível pelo add-on fiscal: confira no SAP.";
// ApplyAsync(note, heldLock) decide o tipo: IsPurchaseReturnKind → kind PurchaseCreditNote (reader.FindByDocEntryAsync(kind, …),
// fiscal.GetForPurchaseCreditNotesAsync / KnowsPurchaseCreditNotes, textos da devolução, pedido de fechamento do ciclo com
// SapRequestDocumentType.PurchaseReturn); senão o comportamento atual da contra-nota, intacto.
```

**Ruling:** a spec pede "aplicador da nota própria de entrada"; renomear a classe tocaria a fatia 4 inteira (DI, sync, testes) sem ganho. O nome fica; o comentário da classe passa a citar as duas.

Regras (as da contra-nota, com o tipo da devolução): ORPC `'Y'` sem `Authorized` → Pendente limpa (`ClearSapDocument`, número/série nulos, `ResetIssuanceFields`, `SapWithheldAmount` e `SapWithholdingCodes` nulos), `ReturnCancelledInSapMessage`, ciclo fechado (`SapPurchaseInvoiceSyncService.CloseCycleAsync` com o tipo); autorizada → chave/protocolo/data/número/série, `Authorized`, `resultHandler.ConfirmHeldAsync`; rejeitada/denegada → reflete; autorizada cancelada fora → `Cancelled` + `cancel.CancelAfterNfeAsync`.

**Ruling:** `SapWithholdingCodes` da devolução são os códigos usados no envio (só exibição); limpar ao voltar a Pendente evita mostrar retenção de um envio morto — diferente da contra-nota, onde é escolha do usuário.

- [ ] **Step 1: testes que falham** (`PurchaseReturnSapScenario`, `FakeSapFiscalDocumentSource` com `PurchaseCreditNoteInfos`): autorizada → `Confirmed`, `Authorized`, sem segunda aquisição de trava (trava falsa que recusa reentrada); confirmação recusada (mês fechado) → `Authorized`, Pendente, `NfeConfirmationError`; rejeitada → `Rejected` com motivo; ORPC `'Y'` + `Rejected` → Pendente limpa com `"A devolução foi cancelada no SAP em 03/12/2026."` e `ProbePreviousAttemptAsync` nulo; autorizada cancelada fora → documento `Cancelled`; `KnowsPurchaseCreditNotes false` → `ReturnStatusUnavailableMessage` uma vez; linha do add-on de outra chave ignorada; `SapCounterNoteSyncTests` **sem edição**.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseReturnStatusApplier"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~SapCounterNote|FullyQualifiedName~SapPurchaseReturn"`.
- [ ] **Step 5: commit** `feat(sap): situação da NF-e da devolução de compra emitida pelo SAP`.

### Task 9: "Emitir NF-e" da devolução e despachante da porta (spec §6.2)

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapPurchaseReturnIssueService.cs`, `SapPurchaseInvoiceNfeIssuerDispatcher.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapCounterNoteIssueService.cs` (só o texto de `OnlyCounterNoteMessage`)
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapPurchaseInvoiceDocument`, ~linha 119)
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseReturnIssueServiceTests.cs`, `SapPurchaseReturnIssueUncertainTests.cs`, `SapPurchaseInvoiceNfeIssuerDispatcherTests.cs`, acréscimo em `PurchaseInvoiceErpDocumentRegistrationTests.cs`

**Interfaces:**
- Consumes: Tasks 1–8, `SapPurchaseInvoiceTotalCheck`, `SapPurchaseInvoiceReadBack`, `SapTaxDocumentFormat.Number/Series`, `FiscalStockPeriodGuard`, `SapPurchaseInvoicePostService.BusyRefusal`.
- Produces:

```csharp
public class SapPurchaseReturnIssueService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap, SapDocumentRequestLog log,
    SapServiceLayerOptions options, SapPurchaseInvoiceReader reader, NfeNumberReservationService emissionLock, TimeProvider clock,
    ILogger<SapPurchaseReturnIssueService> logger, SapPurchaseReturnBalance balance, SapInvoiceDraftKeyLookup? draftKeyLookup = null,
    SapCounterNoteStatusApplier? statusApplier = null)
{
    public const string NotPurchaseReturnMessage = SapCounterNoteIssueService.OnlyCounterNoteMessage;
    public const string AlreadyInSapMessage = "A devolução deste documento já existe no SAP (nota de crédito {0}).";
    public const string OriginNotLiveMessage = "A nota de entrada {0} da origem não está viva no SAP: a devolução não pode ser emitida.";
    public const string WithholdingReadFailedMessage = "Não foi possível ler a retenção da nota de entrada {0} no SAP: tente de novo.";
    public const string UnconfirmedMessage = "O SAP não confirmou a criação da devolução. Aguarde alguns minutos e emita de novo: o Siagro confere no SAP antes de criar outra.";
    public const string CreateUnconfirmedMessage = "O SAP não respondeu a tempo ao criar o esboço da devolução. Aguarde alguns minutos e emita de novo.";
    public const string NoDraftMessage = "O esboço da devolução não existe mais no SAP: emita de novo.";
    public const string SaveFailedMessage = "A devolução foi criada no SAP, mas o Siagro não conseguiu gravá-la no documento. Emita de novo para concluir: a nota existente é adotada, sem criar outra.";
    public const string NoteMismatchMessage = "A nota de crédito {0} já criada no SAP para esta devolução não confere com o documento (total {1:C2}): cancele a nota no SAP.";
    public const string TaxReadFailedMessage = "A devolução foi criada no SAP, mas o imposto e a retenção não puderam ser lidos: use Atualizar situação.";
    public const string TotalMismatchMessage = "O total calculado pelo SAP ({0:C2}) difere do total da devolução ({1:C2}). NF-e não emitida.";

    /// Devolução acompanhada (IsPurchaseReturnKind + origem com SapDocEntry + filial ligada)? Lê só o Siagro.
    public Task<bool> AppliesToAsync(Guid key);
    public Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName);
    /// Só adoção, para quem JÁ segura nfe:{Key} (Task 10).
    internal Task<bool> AdoptPreviousAsync(PurchaseInvoice returnInvoice, string userName);
}

/// Porta em SAPB1: devolução acompanhada → SapPurchaseReturnIssueService; senão SapCounterNoteIssueService (que recusa o
/// resto com OnlyCounterNoteMessage). RequiresSeries => false.
public class SapPurchaseInvoiceNfeIssuerDispatcher(SapCounterNoteIssueService counterNote, SapPurchaseReturnIssueService purchaseReturn)
    : IPurchaseInvoiceNfeIssuer;

// SapCounterNoteIssueService.OnlyCounterNoteMessage passa a "Em SAPB1 o Siagro emite só a contra-nota do produtor e a devolução de compra."
// (mudança prevista em asserções que comparam pelo nome da constante; as que comparam o texto literal são atualizadas e listadas no relatório).
```

DI (Program.cs registra SAPB1 antes de `AddApplicationServices`): `AddScoped<SapPurchaseReturnIssueService>()`, `AddScoped<SapPurchaseInvoiceNfeIssuerDispatcher>()` e `IPurchaseInvoiceNfeIssuer` → dispatcher (troca a fábrica que hoje aponta `SapCounterNoteIssueService`); STANDALONE segue com `TryAddScoped<IPurchaseInvoiceNfeIssuer, SefazPurchaseInvoiceNfeIssuer>`.

`IssueAsync`, em ordem (trava `nfe:{Key}` antes de ler; ocupada → `BusyRefusal()`), molde de `SapCounterNoteIssueService.IssueAsync`:
1. `WriteBlockReason` → recusa. Não acompanhada → `NotPurchaseReturnMessage`.
2. Pré-condições, todas antes de escrever: Pendente; `NfeStatus None` e `SapDocEntry == null` → senão `AlreadyInSapMessage`; origem: `reader.FindByDocEntryAsync(origem.SapDocEntry)` viva (`'N'`) → senão `OriginNotLiveMessage`; se contra-nota, `Authorized`; saldo Siagro (`PurchaseInvoiceNfeReturnBalance`) e SAP (`balance.EnsureWithinAsync(..., returnKey)`); toda linha com `PurchaseInvoiceItemOriginKey`; `MapBaseLines(reader.ReadBaseLinesAsync)`; mês do estoque fiscal aberto em hoje. Falha de leitura → `SapReadFailedMessage`.
3. Retenção: `reader.ReadWithholdingAsync(origem.SapDocEntry)` (PCH5); falha → `WithholdingReadFailedMessage` com `SapDocNum ?? SapDocEntry`; `FreeOfChargeUsagesAsync`.
4. Ciclo (`new SapPurchaseInvoiceDocumentCycle(..., kind: PurchaseCreditNote)`): sonda; nota viva adota se fornecedor igual, `SameLines`/`SameLineSums` (`ReadLineAmountsAsync(PurchaseCreditNote, …)`) e total conferem, senão `NoteMismatchMessage`; esboço aberto → `ReplaceLeftoverDraftAsync`; incerto recente → espera.
5. Cria (`SapPurchaseReturnDraftBuilder.Build`, referência nova) e confere `SapPurchaseInvoiceTotalCheck.Evaluate(draft, linhas, freeOfCharge, TotalMismatchMessage, withholding: draft.WTAmount)`; divergência → esboço apagado e recusa com os dois valores.
6. Efetiva (`cycle.ConvertAsync`, sem reconferência de duplicidade).
7. Grava num `SaveChanges`: `SapDraftEntry`, `SapDocEntry`, `SapDocNum`, `TaxDocumentNumber/Series` (`SapTaxDocumentFormat`), `IssueDate = PostingDate = today`, imposto por linha (`TryApplyTaxes(ReadLineTaxesAsync(PurchaseCreditNote, …))`), `SapWithholdingCodes` = códigos usados (`PurchaseInvoiceSapWithholding.Normalize`, `NONE` sem códigos), `SapWithheldAmount` = Σ RPC5, Funrural por linha zerado, `NfeStatus Processing`, `NfeStatusReason = SentReason`; continua Pendente. Falha da leitura de imposto → grava com `SetPending(TaxReadFailedMessage)`. Commit → `cycle.PostSavedAsync()`; falha → `PostNotSavedAsync` + `SaveFailedMessage`.
8. Ainda sob a trava: `statusApplier?.ApplyAsync(doc, heldLock: true)` em `try/catch` (só log).

- [ ] **Step 1: testes que falham** (`PurchaseReturnSapScenario` + `FakeSapServiceLayerClient` com resultado de conversão `DocEntry 1687`, `SequenceSerial 198257`, `DocTotal 49.80`, `WTAmount 0.10`; RPC1/RPC5 no `SapLookupTestContext`):
  - `Issue_creates_one_credit_note_and_keeps_return_pending_processing`: `Assert.Equal(1, fake.CreateAttempts)`, um esboço `oPurchaseCreditNotes` com `SequenceCode 44`, `Assert.Equal(1, fake.ConvertedDrafts.Count)`; `SapDocEntry 1687`, número `SapTaxDocumentFormat.Number("198257")`, `Processing`, `SentReason`, Pendente, `SapWithheldAmount 0.10`, `SapWithholdingCodes "E009"`; pedido com tipo `PurchaseReturn`.
  - Uma recusa por pré-condição, cada uma com `CreateAttempts == 0`: não Pendente, `SapDocEntry` preenchido, origem cancelada no SAP, contra-nota origem não autorizada, saldo do Siagro, saldo do SAP, linha sem origem, `BaseLine` não achada, falha da PCH5 (`WithholdingReadFailedMessage` exata), mês fechado.
  - Total divergente → um DELETE, recusa com os dois valores, `NfeStatus None`. SAP recusa criação/efetivação → `LastErrorAsync(key, PurchaseInvoice, PurchaseReturn)` = mensagem do SAP.
  - Escrita bloqueada → zero leituras. Trava ocupada → nenhuma chamada ao falso.
  - **Review Focus 3** (`…Uncertain`, contagens exatas): commit falha → `SaveFailedMessage`; segundo "Emitir" adota (`CreateAttempts == 1`, `ConvertedDrafts.Count == 1`); timeout na efetivação + nota achada → adotada (`ConvertedDrafts.Count == 1`); timeout dentro do tempo mínimo → `UnconfirmedMessage`, `CreateAttempts == 1`; timeout na criação → `CreateUnconfirmedMessage`, depois do tempo mínimo `CreateAttempts == 2`, `ConvertedDrafts.Count == 1`; esboço aberto → um DELETE, `CreateAttempts == 2`, `ConvertedDrafts.Count == 1`; nota viva divergente → `NoteMismatchMessage`, `ConvertedDrafts.Count == 0`.
  - `AdoptPreviousAsync`: sem ciclo → false e zero chamadas; nota viva → adota e grava como o passo 7.
  - Despachante: devolução acompanhada → serviço da devolução; contra-nota → serviço da contra-nota (testes `SapCounterNoteIssue*` passam); Própria comum → `OnlyCounterNoteMessage` com o texto novo; registro SAPB1 resolve `IPurchaseInvoiceNfeIssuer` → `SapPurchaseInvoiceNfeIssuerDispatcher`; STANDALONE → `SefazPurchaseInvoiceNfeIssuer`.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseReturnIssue|FullyQualifiedName~SapPurchaseInvoiceNfeIssuerDispatcher"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap|FullyQualifiedName~PurchaseInvoiceErpDocument|FullyQualifiedName~PurchaseInvoiceNfeIssuer"`.
- [ ] **Step 5: commit** `feat(sap): emitir NF-e da devolução de compra cria a nota de crédito no SAP`.

### Task 10: Sincronização — ramo C e "Atualizar situação" com a devolução (spec §6.5)

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceSyncService.cs` (`CounterNoteCandidatesQuery`, `CounterNotePendingCycleQuery`, `SyncCounterNotesAsync`, `SyncCounterNotePendingAsync`, `RefreshOneAsync`, `LoadStatusAsync`)
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseReturnSyncTests.cs`, acréscimos em `Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`

**Interfaces — Produces:**

```csharp
// CounterNoteRow ganha, no fim: SapMarketingDocument Kind
internal static IQueryable<CounterNoteRow> CounterNoteCandidatesQuery(AppDbContext db);   // + devoluções (Own+Return+IsNfeReturn+Nfe,
//   SapDocEntry != null, Pending/Confirmed, NfeStatus Processing|Rejected|Authorized), Kind = PurchaseCreditNote
internal static IQueryable<Guid> CounterNotePendingCycleQuery(AppDbContext db, DateTime cutoff);  // + devoluções Pendentes sem
//   SapDocEntry com ciclo aberto de tipo PurchaseReturn
// A leitura em lote antes da trava (CounterNoteNeedsAction) agrupa por Kind: FindByDocEntriesAsync(PurchaseInvoice|PurchaseCreditNote, …).
// Pendente com ciclo: devolução → SapPurchaseReturnIssueService.AdoptPreviousAsync; contra-nota → como hoje.
// RefreshOneAsync: Tracked = IsTrackedKind || IsCounterNoteKind || IsPurchaseReturnKind.
```

**Ruling:** os nomes `CounterNote*` ficam (mesma razão da Task 8); o `<summary>` passa a citar a devolução.

- [ ] **Step 1: testes que falham:** devolução Processing autorizada no add-on → `Confirmed` na rodada sem trava dupla; trava tomada por outra operação → nada nesta rodada, tratada na seguinte; **Review Focus 3**: Pendente sem `SapDocEntry`, pedido `Unknown` antigo `PurchaseReturn` e ORPC viva → adotada e confirmada na mesma rodada, `Assert.Empty(fake.ConvertedDrafts)`; ORPC 1687 e OPCH 1687 coexistindo: cada documento lê o seu (nunca cruza); `RefreshOneAsync` da devolução autorizada → DTO `"Confirmed"`; a devolução nunca entra nos ramos A/B; `SapCounterNoteSyncTests` e `SapPurchaseInvoiceSyncServiceTests` **sem edição**; tradução das duas consultas alteradas.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseReturnSync"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `--filter "FullyQualifiedName~Tests.Sap|FullyQualifiedName~SqlTranslation"`.
- [ ] **Step 5: commit** `feat(sap): sincronização acompanha e confirma a NF-e da devolução de compra`.

### Task 11: "Cancelar NF-e" e XML/DANFE da devolução (spec §6.6)

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/PurchaseInvoiceSapNfeCancellationTarget.cs` (`KindOf`/`TypeOf` por documento), `SapPurchaseInvoiceCancelService.cs` (`ensureCancellable` aceita a devolução acompanhada; `FindOpenRequestsAsync` também `PurchaseReturn`)
- Modify: `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceFiscalFilesService.cs` (`AppliesToAsync` e validação aceitam a devolução; tipo `PurchaseCreditNote`)
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseReturnCancelTests.cs`, `SapPurchaseReturnFiscalFilesTests.cs`, acréscimo em `SapFiscalAddonRegistrationTests.cs`

**Interfaces — Produces:**

```csharp
// PurchaseInvoiceSapNfeCancellationTarget
public SapMarketingDocument KindOf(PurchaseInvoice d) => PurchaseInvoiceSapTracking.IsPurchaseReturnKind(d)
    ? SapMarketingDocument.PurchaseCreditNote : SapMarketingDocument.PurchaseInvoice;
public SapRequestDocumentType TypeOf(PurchaseInvoice d) => /* PurchaseReturn | PurchaseInvoice, pela mesma regra */;
// SapPurchaseInvoiceCancelService.NotCounterNoteMessage passa a
//   "Em SAPB1 só a NF-e da contra-nota e da devolução de compra emitidas pelo SAP é cancelada pelo Siagro."
// SapNfeCancellationCore.IsCancelledInSapAsync: braço PurchaseCreditNote lê ORPC (se o switch não for genérico).
```

- [ ] **Step 1: testes que falham:** devolução autorizada → pedido ao TaxPlus, 8 → 10 → `CancelDocumentAsync(PurchaseCreditNote, 1687)` exatamente uma vez → `Cancelled` + `CancelAfterNfeAsync` (efeitos desfeitos); SAP recusa → aviso e retomada pela rodada (`ContinueInRoundAsync`); justificativa 14/256 → recusa sem chamada; Terceiro → mensagem; XML/DANFE pedem o lote tipo 19 (`"93191687"`) com nomes `<chave>-procNFe.xml`/`<chave>.pdf`; devolução sem `SapDocEntry` → `AppliesToAsync == false` (cai no STANDALONE); registro TaxPlusApi/InvOne/STANDALONE nos dois modos; testes da contra-nota e da venda **sem edição**; tradução de consulta nova, se houver.
- [ ] **Step 2: ver falhar.** `--filter "FullyQualifiedName~SapPurchaseReturnCancel|FullyQualifiedName~SapPurchaseReturnFiscalFiles"`
- [ ] **Step 3: implementar.** - [ ] **Step 4: ver passar**; `dotnet build SiagroB1.sln`; suíte inteira `dotnet test SiagroB1.Application.Tests`.
- [ ] **Step 5: commit** `feat(sap): cancelar NF-e e baixar XML e DANFE da devolução de compra pelo TaxPlus`.

### Task 12: Frontend — Documento de Entrada em SAPB1 (repo `siagro-b1-frontend`)

Worktree `C:\Projetos\SiagroB1\worktrees\gac-1226-purchase-return\frontend` (branch `feature/gac-1226-sap-purchase-return`). **Rodar `yarn install` de verdade no worktree** (sem `node_modules` ainda); **nunca** junção/link para o `node_modules` da pasta principal (memória "worktree remove segue junção").

**Files:**
- Modify: `webapp/helpers/PurchaseInvoiceNfeHelpers.ts`, `webapp/model/ServerRoutes.ts` (só se faltar rota usada)
- Modify: `webapp/controller/purchaseInvoices/Detail.controller.ts`, `webapp/view/purchaseInvoices/Detail.view.xml`, `webapp/view/purchaseInvoices/fragments/NfeReturnDialog.fragment.xml`, `fragments/Form.fragment.xml`
- Test: `webapp/test/unit/helpers/PurchaseInvoiceNfeHelpers.qunit.ts`

**Interfaces:**
- Consumes: `IsNfeReturn`, `InvoiceType`, `PurchaseInvoiceOriginKey`, `SapDocEntry`, `SapDocNum`, `NfeStatus`, `NfeStatusReason`, `SapWithholdingCodes`, `SapWithheldAmount` (EDM); ações/funções existentes via `ServerRoutes`: `PurchaseInvoicesCreateNfeReturn` (sem `ItemNumbers` em SAPB1), `PurchaseInvoicesIssueNfe` sem `Series`, `PurchaseInvoicesRefreshSapStatus`, `PurchaseInvoicesSapLastError`, `PurchaseInvoicesCancelNfe`, `PurchaseInvoicesNfeXml`, `PurchaseInvoicesSapDanfe`; `ui>/sapMode` (tri-state).
- Produces (puras; `sapMode` undefined = não oferece nada):

```ts
export function isSapPurchaseReturn(doc: CounterNoteSapFields & { InvoiceType?: string; IsNfeReturn?: boolean }, sapMode?: boolean): boolean;
/// Own+Return+IsNfeReturn+Nfe, ou contra-nota (isSapCounterNote): os documentos que o Siagro emite pelo SAP.
export function isSapOwnPurchaseNote(doc: …, sapMode?: boolean): boolean;
/// "Devolver" em SAPB1: Terceiro Confirmado com SapDocEntry, ou contra-nota Confirmada Authorized com SapDocEntry.
export function canReturnSapPurchase(doc: PurchaseNfeState & { SapDocEntry?: number; ProducerInvoiceKey?: string }, sapMode?: boolean): boolean;
export function sapOwnNoteNfeBanner(doc: …, sapMode?: boolean): { type: "Information" | "Success" | "Error" | "None"; text: string };
// generaliza counterNoteNfeBanner (que passa a delegar): mesmos textos para os dois tipos.
export function isSapOwnNoteLocked(doc: …, sapMode?: boolean): boolean;   // isSapOwnPurchaseNote && SapDocEntry
```

Tela (só `ui>/sapMode === true`; STANDALONE nada muda nem é consultado):
- Origem: "Devolver" por `canReturnSapPurchase` (no lugar de `canReturnPurchase`/`canReturnThirdPartyPurchase` em SAPB1). Botão escondido onde o servidor recusa (Terceiro sem `SapDocEntry`, Própria comum, contra-nota não autorizada). Diálogo `NfeReturnDialog` em SAPB1 sem natureza de devolução e sem número do item da NF-e; a chamada não envia `ItemNumbers`.
- Devolução: "Emitir NF-e" sem diálogo de série (pergunta "Emitir a NF-e desta devolução pelo SAP ?"), visível com Pendente + `NfeStatus None` + sem `SapDocEntry`; faixa da situação (`sapOwnNoteNfeBanner`); **faixa de erro do SAP e cabeçalho** (`shouldReadPurchaseSapLastError`/`sapPurchaseErrorText`/`sapPurchaseNoteText`) incluindo o tipo novo, com o texto "nota de crédito {SapDocNum}" no cabeçalho; "Atualizar situação"; "Retenção (SAP)" só leitura (`sapWithholdingText`) e "Retido no SAP"; XML e DANFE (`openSapDanfeViewer(ServerRoutes.purchaseInvoicesSapDanfe, ctx)`); "Cancelar NF-e"; "Concluir confirmação" quando `NfeConfirmationError`; Editar/Excluir/Cancelar/Estornar escondidos com `isSapOwnNoteLocked`.
- Todas as rotas por `ServerRoutes` (nenhuma URL literal no controller).

Armadilhas: sem `<` cru em expression binding; sem `--` em comentário XML; propriedade lida só no controller precisa estar ligada na view (late property → 404); string ausente em ação → `ODataActionParameters` nulo.

- [ ] **Step 1: testes QUnit que falham** para cada helper: cada combinação que tira do alcance (STANDALONE, modo desconhecido, Terceiro, devolução sem `IsNfeReturn`, cancelada, com/sem `SapDocEntry`, contra-nota não autorizada) e os textos exatos; `counterNoteNfeBanner` antigo com o mesmo resultado.
- [ ] **Step 2: ver falhar** (`yarn start`, página de testes, módulo `PurchaseInvoiceNfeHelpers`).
- [ ] **Step 3: implementar.**
- [ ] **Step 4:** `yarn ts-typecheck`, `yarn lint`, `yarn ui5lint` sem erro novo; testes novos verdes. `yarn test` completo pode falhar no limite de cobertura (pré-existente): registrar, não mexer no limite.
- [ ] **Step 5: commit** (repo frontend, branch conferido, pathspecs explícitos) `feat(invoice): devolução de compra emitida pelo SAP no documento de entrada`.

### Task 13: Verificação real (controlador; nenhum subagente)

Sem código de produto. **Só o controlador** fala com SAP, Service Layer e TaxPlus. Relatório com prints.

- [ ] **Preparação.** Aplicar `SplitPurchaseInvoiceSapDocEntryUniqueIndex` numa **cópia** do banco local (memória "Banco local tem migrations de outros branches"). Subir Web, Gateway e o frontend do worktree (profile `yktb`); anotar PIDs e encerrar só por eles. Conferir `ConnectionStrings:SapDB` e o `CompanyDB` da Service Layer e do TaxPlus = `SBO_YOKOTOBI_YJ_TST` — **abortar se não forem**. Senhas só por variável de ambiente.
- [ ] **SAPB1 no navegador** (documentos "TESTE SIAGRO GAC-1226"):
  1. Terceiro da fatia 3 com `SapDocEntry` → "Devolver" parcial → Pendente; "Emitir NF-e" → ORPC na sequência 44, `RPC1` com `BaseType 18`/`BaseEntry`/`BaseLine` certos, `RPC5` com os códigos da `PCH5`, `Comments` da spec; faixa "Enviada ao SAP".
  2. Contra-nota da fatia 4 autorizada (se houver) → idem; comentário com o número/data da nota do produtor.
  3. Acompanhar: rejeição refletida (1115 esperada enquanto os `RTE-*` não existem, spec §10); conferir `BaseLine` pela posição em origem com mais de uma linha (Review Focus 2).
  4. Cancelar a ORPC rejeitada no SAP → "Atualizar situação" → Pendente limpa com o aviso; emitir de novo → outra ORPC.
  5. Recusas de 6.1: Terceiro de produtor só no Siagro, legado sem `SapDocEntry`, Própria comum — botão escondido e ação direta recusada com o texto.
  6. Saldo: devolução digitada direto no SAP sobre a mesma OPCH → mensagem "já tem … devolvido no SAP fora do Siagro".
  7. Se autorizar: Confirmado; XML/DANFE; "Cancelar NF-e" → TaxPlus 8 → 10, ORPC cancelada, documento Cancelado.
  8. Listar toda ORPC de teste criada e o estado final (nada vivo além do esperado).
- [ ] **Regressão STANDALONE** (cópia da CEAGUI com a migration): devolver entrada própria e de terceiro, emitir em homologação, "A contra-nota não é devolvida…" continua; sem campo nem botão do SAP. Em SAPB1: contra-nota e Terceiro sem regressão.
- [ ] **Suítes completas:** `dotnet test SiagroB1.Application.Tests`, `dotnet test SiagroB1.Fiscal.Tests`; frontend `yarn ts-typecheck`, `yarn lint`.
- [ ] **Atualizar a seção 10 da spec** com o que o teste real respondeu (commit `docs(sap): …` no backend, `Refs: GAC-1226`).
