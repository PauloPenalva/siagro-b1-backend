# GAC-1226 Ajustes fiscais de venda, parte A (complemento e devolução fiscal própria) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** emitir pelo Siagro, em SAPB1, o complemento (de valor, ou de quantidade e valor) e a devolução só fiscal própria, pela carga e por uma tela avulsa, e ratear cada documento entre entregas de vários contratos e cargas.

**Architecture:** os dois documentos são `SalesInvoice` de tipos novos (`Complement`, `FiscalReturn`) que nenhum código físico enxerga: não têm ledger, não consomem romaneio e não afetam carga. O rateio são vínculos manuais em `FISCAL_COVERAGE_LINKS` (tipos novos), com kg e R$ independentes e teto na linha do documento. No SAP, o complemento é nota de saída sem base com `DocumentReferences`; a devolução fiscal reaproveita a nota de crédito baseada. O título é do documento, nunca do rateio.

**Tech Stack:** .NET 10, EF Core + SQL Server, OData, B1SLayer; OpenUI5 + TypeScript; xUnit (EF InMemory) e QUnit.

**Spec:** `docs/superpowers/specs/2026-12-21-gac-1226-fiscal-adjustments-design.md` (seções citadas como "§"). A parte B (devolução do cliente, sinais mistos, ajuste contábil) tem plano próprio, depois deste.

## Global Constraints

- Só `Erp=SAPB1`. Em STANDALONE, ou com "Ajustes fiscais" desligado, nada muda: suíte atual verde e telas iguais.
- Documento só fiscal **nunca** grava em `SALES_CONTRACTS_ALLOCATIONS`, nem muda saldo de contrato, liberação, romaneio, armazém, estoque fiscal, `ReturnedQuantity`, faturado ou situação da carga (§2 anti-objetivos).
- Vínculo nunca é apagado nem editado: só `Pending → Active → Reversed`. Criar, estornar ou mover vínculo **não mexe em título** (§7).
- Teto (RG2): soma dos vínculos não estornados ≤ kg e ≤ R$ da linha do documento. Tolerância 0,001 kg e zero centavo. Kg com 3 casas, R$ com 2.
- Kg pelo `PurchaseFiscalReconciliationRules.KgFactor(unidade, complemento do produto)`; sem fator, recusa com `FiscalCoverageRules.MissingKgFactorMessage`.
- R$ da linha: `FiscalCoverageRules.LineAmount(item)` (valor do SAP quando houver, senão quantidade × preço).
- A chave `FiscalAdjustmentsEnabled` só barra **criar** documento. Documento já criado segue transmitindo, sincronizando, cancelando, rateando e aparecendo no resumo (§9).
- A nota avulsa existente (`SalesContractAllocationOrigin.FiscalAdjustment`), o complemento de ICMS e as tabelas `CUSTOMER_RETURNS` não mudam.
- Migrations só aditivas; migrations antes do frontend no deploy.
- Identificadores em inglês; texto ao usuário em pt-BR. Recusa de negócio: `DefaultException`.
- Backend em `worktrees/gac-1226-fiscal-adjustments/backend`; frontend em `worktrees/gac-1226-fiscal-adjustments/frontend` (criar na Tarefa 12 a partir da `main` do frontend, com `yarn install` próprio, sem junção de `node_modules`). Branch `feature/gac-1226-fiscal-adjustments` nos dois. Conferir o branch antes de cada commit; `git add` de todo arquivo novo.
- Commit: `tipo(escopo): descrição em pt-BR`, corpo com o porquê, `Refs: GAC-1226`, `DB: <migration>` se houver, `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`. Nunca push nem merge.
- Serviço novo é registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs`; o que depende do SAP, no ramo SAPB1.
- Não gravar token ou senha em arquivo do projeto. Gravar na `SBO_YOKOTOBI_YJ_TST` só com autorização do usuário dada na hora. Não consultar o TaxPlus por período.
- `dotnet ef database update` só com `--connection` explícito para cópia local.

Rodar testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`. Cada tarefa termina com a suíte inteira do projeto tocado (`SiagroB1.Application.Tests`; frontend: `yarn ts-typecheck`, `yarn lint`, QUnit).

## Decisões do plano (onde o desenho deixava escolha)

- **Texto do complemento**: `Comments` do SAP continua levando a referência `SIAGRO …` (a recuperação de esboço depende dela). O texto "COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº {número}" vai em `TaxPayerComments` → `ClosingRemarks`, como na venda.
- **Emitir = criar e confirmar**: a ação de criar já confirma o documento e gera o esboço no SAP, na mesma transação, como o faturamento da carga. Falhou o esboço, não sobra documento. "Transmitir NF-e" continua no detalhe do documento.
- **Devolução fiscal própria** exige NF de origem emitida pelo Siagro (`SapDraftEntry` e `SapDocEntry`), como a devolução da recusa; a utilização é a da linha de origem. O complemento exige só `SapDocEntry`.
- **Estoque fiscal do Siagro** (`FiscalStockLedgerLoader`): os dois tipos ficam de fora.
- **Emitir pela carga** não exige permissão própria (o "Faturar" da carga também não tem); tela avulsa, ratear depois e estornar exigem `FISCAL_ADJUSTMENT_MANAGE` ou ADMIN.
- **Texto padrão da devolução fiscal**: "DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº {número}", editável (o desenho só fixa o do complemento).
- **Quantidade** do documento é informada na unidade da linha da NF citada; o rateio é sempre em kg.

## Review Focus

1. **Documento com `ShipmentLoadKey` cai em código de carga que pergunta "não é devolução?"**: o complemento emitido pela carga não pode consumir romaneio, somar no faturado, fechar a carga nem bloquear recusa/descarga. (Tarefas 2 e 14)
2. **SAP fora do ar ou total divergente ao criar**: recusa clara, sem documento, título ou vínculo pela metade. (Tarefa 3)
3. **Dois usuários rateando o mesmo documento ao mesmo tempo**: a soma não pode passar do teto. (Tarefa 7)
4. **NF citada cancelada com complemento vivo, e complemento cancelado com vínculos ativos**: o primeiro é recusado nomeando o complemento; o segundo estorna os vínculos e cancela os títulos. (Tarefas 6, 8 e 10)
5. **Complemento só de valor (quantidade zero)**: vai ao SAP com quantidade 1, mas não pode somar 1 kg em resumo, teto ou relatório. (Tarefas 3, 7 e 9)

---

### Task 1: Modelo, migrations, permissão e chave

**Files:**
- Modify: `SiagroB1.Domain/Enums/SalesInvoiceType.cs`, `SiagroB1.Domain/Enums/FiscalCoverageEnums.cs`, `SiagroB1.Domain/Entities/SalesInvoiceItem.cs`, `SiagroB1.Domain/Entities/FiscalCoverageLink.cs`, `SiagroB1.Domain/Entities/SapIntegrationSettings.cs`, `SiagroB1.Domain/Models/SapIntegrationSettingsModel.cs`, `SiagroB1.Domain/Dtos/FiscalCoverageDtos.cs`, `SiagroB1.Infra/Context/AppDbContext.cs`, `SiagroB1.Application/Interfaces/IUserPermissions.cs`, `SiagroB1.Application/Services/SAP/SapIntegrationSettingsService.cs`, `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageSummaryService.cs`, `SiagroB1.Web/Controllers/SapIntegrationSettingsController.cs`, `SiagroB1.Web/ODataConfig/ODataConfigurations.cs`
- Create: `SiagroB1.Domain/Enums/SalesInvoiceTypeExtensions.cs`, migration App `AddFiscalAdjustments`, migration Common `SeedFiscalAdjustmentManagePermissionAndMenu`
- Test: `SiagroB1.Application.Tests/FiscalCoverage/FiscalAdjustmentModelTests.cs`, `Sap/SapIntegrationSettingsServiceTests` (existente, acrescentar)

**Interfaces (Produces):**
- `SalesInvoiceType.Complement = 3`, `SalesInvoiceType.FiscalReturn = 4`.
- `static class SalesInvoiceTypeExtensions`: `bool IsFiscalOnly(this SalesInvoiceType)` (Complement ou FiscalReturn); `bool IsReturnDocument(this SalesInvoiceType)` (Return ou FiscalReturn).
- `FiscalCoverageKind.Complement = 2`, `FiscalReturn = 3`, `AccountingAdjustment = 4`.
- `SalesInvoiceItem.ValueOnly` (bool, default false). `FiscalCoverageLink.SalesInvoiceItemKey` passa a `Guid?`; `AdjustmentReason` (NVARCHAR(500)?), `AccountingReference` (NVARCHAR(100)?).
- `SapIntegrationSettings.FiscalAdjustmentsEnabled` (bool, default false); `SapIntegrationSettingsModel.FiscalAdjustmentsEnabled` (bool?, null mantém).
- `PermissionCodes.FiscalAdjustmentManage = "FISCAL_ADJUSTMENT_MANAGE"`.
- `FiscalCoverageOptionsDto.AdjustmentsEnabled`, `.CanManageAdjustments`; `FiscalCoverageSummaryService.CanManageAdjustmentsAsync(string userName)` (permissão nova ou ADMIN).
- Menu: `MENU_ITEMS.Key = "salesFiscalAdjustments"`, título "Ajustes fiscais de venda", pai = o menu de Vendas (ler a chave do pai nos itens de venda existentes), `StandaloneOnly = false`, `ROLE_MENUS` para ADMIN.

- [ ] **Step 1: testes que falham**
  - `IsFiscalOnly`/`IsReturnDocument` para os cinco valores do enum.
  - `SaveAsync` com `FiscalAdjustmentsEnabled = true` e cobertura desligada → `DefaultException` "Os ajustes fiscais exigem a cobertura fiscal ligada."; com cobertura ligada grava; `null` mantém o valor.
  - `OptionsAsync`: `AdjustmentsEnabled` segue a chave; `CanManageAdjustments` verdadeiro com a permissão nova ou ADMIN, falso só com `FISCAL_COVERAGE_MANAGE`.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar** enums, extensões, propriedades, validação em `ApplyCoverageAsync`, parâmetro novo no controller e no EDM de `SapIntegrationSettingsSave`, opções. Todo leitor atual de `FiscalCoverageLink.SalesInvoiceItemKey` (grep) passa a ignorar vínculo com chave nula (`Where(x => x.SalesInvoiceItemKey != null)` ou `.Value` depois do filtro); nenhuma linha assim existe na parte A.
- [ ] **Step 4: migrations** (`dotnet ef migrations add … --context AppDbContext` e `--context CommonDbContext`, startup `SiagroB1.Web`). App: três colunas novas, `SalesInvoiceItemKey` anulável, flag. Common: `IF NOT EXISTS` para permissão e ADMIN no molde de `20261217140217_SeedFiscalCoverageManagePermission`; menu no molde de `20261201032341_AddSalesReturnsPendingTaxDocumentMenu`. Conferir que o índice único filtrado de `FISCAL_COVERAGE_LINKS` sobrevive à coluna anulável (o SQL gerado recria o índice com o mesmo filtro).
- [ ] **Step 5: aplicar em cópia local** com `--connection` explícito (cópias `IDX_SIAGRO_DEV_GAC1226FC` e `IDX_SIAGRO_COMMON_GAC1226FC` restauradas ou novas) e conferir `Down`.
- [ ] **Step 6: suíte inteira verde; commit** (`feat(invoice)`, `DB: AddFiscalAdjustments, SeedFiscalAdjustmentManagePermissionAndMenu`).

### Task 2: Os tipos novos não tocam em nada físico

O tipo novo cai em todo `else` e em todo `!= Return`/`!= Normal`. Esta tarefa fecha cada porta antes de existir um caminho que crie o documento.

**Files:**
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoiceOriginResolver.cs` (`ConsumesShipments` falso e `ResolveShipmentLoadKeyAsync` nulo para `IsFiscalOnly`), `SalesInvoicesCreateService.cs` (:64 `IsNfeReturn` vale para `IsReturnDocument`; :142 série herdada só para `Return`), `SalesInvoicesConfirmService.cs` (ramo próprio antes do de `Return` em :248-310: nada de alocação, `fiscalAdjustment` nem `usageGuard` de efeito; `draftsInErp = true`; :325 e :359-383 não rodam), `SalesInvoicesCancelService.cs` (:316 `loadHook` não roda; :126 aceita `IsReturnDocument() && IsNfeReturn`), `SalesInvoicesReverseConfirmService.cs` (recusa: "Documento de ajuste fiscal não tem estorno de confirmação: cancele o documento."), `SalesInvoicesItemsCreateService.cs`/`ItemsUpdateService.cs`/`ItemsDeleteService.cs`/`SalesInvoicesUpdateService.cs` (recusa edição de linha e de cabeçalho fiscal: "Documento de ajuste fiscal não é editado: cancele e emita outro."), `SiagroB1.Infra/FiscalStock/FiscalStockLedgerLoader.cs:86`, `SiagroB1.Reports/Services/ContractStatementReportService.cs:570-576`, `SalesInvoicesByPeriodReportService.cs:102-107` (rótulos "Complemento" e "Devolução fiscal")
- Test: `SiagroB1.Application.Tests/SalesInvoices/SalesFiscalOnlyDocumentEffectsTests.cs`

**Interfaces:** Consumes `IsFiscalOnly`, `IsReturnDocument` (Tarefa 1).

- [ ] **Step 1: testes que falham.** Cenário de `FiscalCoverageSeed` (SAPB1): NF Normal confirmada na carga, com alocação; grava-se à mão um `Complement` e um `FiscalReturn` (`IsNfeReturn = true`, origem na NF) com `ShipmentLoadKey` da carga, uma linha, `SalesContractKey` nulo.
  - `Confirm_fiscal_only_does_not_touch_contract_or_load`: depois de confirmar cada um, `SALES_CONTRACTS_ALLOCATIONS` tem a mesma contagem; `SalesContract.AvaiableVolume`, `ShipmentLoad` (faturado, situação), `StorageTransactions`, `ReturnedQuantity` da NF e do item iguais aos de antes.
  - `Cancel_fiscal_only_does_not_touch_contract_or_load`: idem após cancelar.
  - `ConsumesShipments_is_false_for_fiscal_only` e `ResolveShipmentLoadKeyAsync_returns_null`.
  - `Reverse_confirm_is_refused`, `Item_edit_is_refused`.
  - `Fiscal_stock_ledger_ignores_fiscal_only`.
- [ ] **Step 2: rodar e ver falhar** (o complemento cai em `ProcessNormalInvoiceAsync`/alocação).
- [ ] **Step 3: implementar** os ramos acima. Depois, percorrer a lista de pontos negativos do levantamento (`ShipmentLoadDischargeRules.cs:150`, `ShipmentLoadsRefuseService.cs:482`, `SalesContractsReallocationCreateService.cs:88`, `SalesInvoiceLoadRemarksService.cs:27`, `StorageCustodyGuard.cs:87`, `SalesInvoiceDivergenceRules.cs:44`, `SalesInvoicesReturnOriginRestoreService.cs:32,67`, `SalesInvoicesReturnWeightService.cs:46,70,89`) e confirmar, com um teste por ponto que mude comportamento, que o tipo novo fica **fora** do efeito. Onde a mensagem diz "é de devolução", trocar por texto que sirva ao ajuste fiscal.
- [ ] **Step 4: suíte inteira verde; commit** (`feat(invoice)`).

### Task 3: Criar e confirmar o documento de ajuste

**Files:**
- Create: `SiagroB1.Domain/Dtos/FiscalAdjustmentDtos.cs`, `SiagroB1.Application/Services/FiscalCoverage/FiscalAdjustmentsCreateService.cs`
- Modify: `ServiceCollectionExtensions.cs`
- Test: `SiagroB1.Application.Tests/FiscalCoverage/FiscalAdjustmentsCreateServiceTests.cs`

**Interfaces (Produces):**
```csharp
public sealed record FiscalAdjustmentAllocation(Guid DeliveryItemKey, Guid SalesContractKey, decimal Quantity, decimal Amount);
public sealed record FiscalAdjustmentCreateRequest(
    SalesInvoiceType Type, Guid OriginInvoiceKey, Guid? OriginItemKey, int? UsageCode,
    decimal Quantity, decimal Amount, int? PaymentConditionCode, string? TaxPayerComments,
    Guid? ShipmentLoadKey, IReadOnlyList<FiscalAdjustmentAllocation> Allocations);
// FiscalAdjustmentsCreateService
Task<Guid> ExecuteAsync(FiscalAdjustmentCreateRequest request, string userName);
```
Consumes: `SalesInvoicesCreateService.ExecuteAsync(invoice, userName, CommitMode, nfeReturn)`, `SalesInvoicesConfirmService.ExecuteAsync`, `FiscalAdjustmentLinksService.AddAsync` (Tarefa 7; até lá `Allocations` não vazio é recusado com "Rateio ainda não disponível" e a Tarefa 7 troca).

Regras (§5.1), na ordem, cada uma com teste e mensagem em pt-BR:
1. `FiscalAdjustmentsEnabled` e cobertura ligados, SAPB1 → senão "Os ajustes fiscais não estão ligados."
2. `Type` é `Complement` ou `FiscalReturn`.
3. NF citada existe, é `Normal`, viva (`FiscalCoverageRules.StateOf` não `Dead`), tem `SapDocEntry`; para `FiscalReturn`, também `SapDraftEntry` → "A NF {n} não foi emitida pelo Siagro: a devolução fiscal própria precisa de nota emitida por ele."
4. Linha de origem: `OriginItemKey`, ou a única linha da NF; NF com mais de uma linha e sem chave → "Informe a linha da NF."
5. `ShipmentLoadKey`, quando vem, é a carga da NF citada.
6. Complemento: `UsageCode` obrigatório e existente no SAP; `Amount > 0`; `Quantity ≥ 0`. `Quantity == 0` → linha com `Quantity = 1`, `UnitPrice = Amount`, `ValueOnly = true`; senão `UnitPrice = Amount / Quantity` (mesmo arredondamento da venda). Condição de pagamento: a informada, senão a da NF citada; nenhuma → "Informe a condição de pagamento."
7. Devolução fiscal: `Quantity > 0`; `UnitPrice` e `UsageCode` da linha de origem; `Amount` do pedido é ignorado. Teto: `Quantity ≤ linha de origem − devoluções não canceladas dela` (`Return` e `FiscalReturn`) → "A devolução passa do que resta da NF: {x} {unidade}."
8. Documento montado: `CardCode/Name`, `BranchCode`, produto, unidade da linha de origem; `SalesInvoiceOriginKey`, `SalesInvoiceItemOriginKey`; `SalesContractKey` da linha nulo; `InvoiceDate` = hoje (Brasília); `TaxDocumentKind = Nfe`; `IsNfeReturn = true` só na devolução; `TaxPayerComments` = o informado, senão "COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº {TaxDocumentNumber}" (complemento) ou "DEVOLUÇÃO SIMBÓLICA REFERENTE A NOTA FISCAL Nº {n}" (devolução).
9. Cria, confirma e rateia em uma transação, no padrão de `ShipmentBillingCreateSalesInvoiceService`. Falha do esboço no SAP desfaz tudo.

- [ ] **Step 1: testes que falham**, um por regra, mais:
  - `Creates_confirmed_complement_with_draft`: `InvoiceStatus == Confirmed`, `SapDraftEntry` preenchido (`FakeSapServiceLayerClient.NextDraft`), nenhuma alocação.
  - `Value_only_complement_is_one_unit_at_full_price`.
  - `Sap_failure_leaves_nothing`: `FailCreateDraftWith` → exceção e zero `SalesInvoice` novo, zero título, zero vínculo.
  - `Disabled_flag_refuses_creation`.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar** (depende da Tarefa 4 para o esboço do complemento; até lá os testes de esboço usam `FiscalReturn`, e o do complemento entra verde ao fim da Tarefa 4).
- [ ] **Step 4: suíte verde; commit.**

### Task 4: Esboço no SAP (portão, tipo do documento, montador do complemento)

**Files:**
- Modify: `SiagroB1.Application/Services/Taxes/NfeIssuanceGate.cs:60-73`, `SiagroB1.Application/Services/SAP/SapDocumentRequestLog.cs:68`, `SiagroB1.Domain/Dtos/Sap/SapDraftRequest.cs`, `SiagroB1.Application/Services/SAP/SapSalesInvoiceDraftService.cs` (`PrepareAsync` :132-166), `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesFiscalComplementApplier.cs` (conferir que não se aplica)
- Create: `SiagroB1.Application/Services/SAP/SapSalesComplementDraftBuilder.cs`
- Test: `Taxes/NfeIssuanceGateTests.cs`, `Sap/SapSalesComplementDraftBuilderTests.cs`, `Sap/SapSalesFiscalAdjustmentDraftServiceTests.cs`

**Interfaces (Produces):**
```csharp
public sealed record SapDraftDocumentReference(int RefDocEntr, string RefObjType, string LinkRefTyp);
// SapDraftRequest: IReadOnlyList<SapDraftDocumentReference>? DocumentReferences = null (omitido do JSON quando nulo)
public static class SapSalesComplementDraftBuilder {
    public static void EnsureSupported(SalesInvoice invoice, SalesInvoice origin);
    public static SapDraftRequest Build(SalesInvoice invoice, SalesInvoice origin, Branch branch, string reference, string? loadCode);
}
```
Valores fixos (lidos na Service Layer de teste, nota 309604): `RefObjType = "rot_SalesInvoice"`, `LinkRefTyp = "lrt_00"`, `RefDocEntr = origin.SapDocEntry`.

- [ ] **Step 1: testes que falham**
  - Portão em SAPB1: `Complement`+Nfe com e sem carga → ativo; `FiscalReturn`+`isNfeReturn` com e sem carga → ativo; `FiscalReturn` sem `isNfeReturn` → inativo; `Normal` sem carga continua inativo; STANDALONE inalterado.
  - `DocumentKindOf(FiscalReturn, true)` → nota de crédito; `(Complement, false)` → nota de saída.
  - Montador: `oInvoices`, `SequenceCode` da filial, `PaymentGroupCode`, `Comments` = `SapSalesInvoiceDraftBuilder.Comments(reference, número, carga)`, `ClosingRemarks = TaxPayerComments`, uma linha `Priced` (produto, quantidade, preço, depósito da filial, utilização da linha), `DocumentReferences` com um item nos valores acima, `TaxExtension` com `Incoterms "9"` e pesos zero. `ValueOnly` → quantidade 1 e preço = valor. Recusas: mais de uma linha; sem utilização ou condição; origem sem `SapDocEntry` ("A NF citada não tem nota no SAP.").
  - Serviço de esboço: `Complement` usa o montador novo e grava `SapDraftEntry`; a utilização escolhida **não** é trocada pelo complemento fiscal do contrato; `FiscalReturn` gera `BuildBased` com `BaseType 13` na NF de origem; tolerância `SapAmountTolerance` recusa total divergente com "NF-e não transmitida."/"Devolução não confirmada." como hoje.
  - Serialização: `DocumentReferences` nulo não aparece no JSON (venda inalterada).
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar.** No portão, `IsFiscalOnly` dispensa a carga; o resto da condição continua como está. Em `PrepareAsync`, escolher: nota de crédito (`DocumentKindOf`) → caminho atual da devolução; `Complement` → montador novo, lendo a origem; senão o montador da venda.
- [ ] **Step 4:** conferir pelo grep de `IsNfeReturn` em `Services/SAP`, `Services/SalesInvoices` e `Services/FiscalCoverage` todo par `InvoiceType == Return && IsNfeReturn`: os que decidem **documento no SAP** (nota de crédito, cancelamento, arquivos fiscais, `SalesInvoiceNfeLock:133`, `FiscalCoverageRules.StateOf:55`, `SapNoteCancellation:113,146`) passam a `IsReturnDocument()`; os que decidem **efeito físico** ficam só `Return`. Listar no relatório da tarefa cada ponto e a decisão.
- [ ] **Step 5: suíte verde; commit** (`feat(sap)`).

### Task 5: Transmitir, sincronizar e cancelar no SAP

**Files:**
- Modify (onde o teste pedir): `SiagroB1.Application/Services/SAP/SapSalesInvoiceIssueService.cs`, `SapInvoiceSyncService.cs`, `SapSalesInvoiceCancelService.cs`, `SapSalesInvoiceFiscalFilesService.cs`, `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesCancelService.cs`
- Test: `Sap/SapSalesFiscalAdjustmentIssueTests.cs`, `Sap/SapInvoiceSyncFiscalAdjustmentTests.cs`, `Sap/SapSalesFiscalAdjustmentCancelTests.cs`

- [ ] **Step 1: testes que falham ou provam** (moldes: `SapSalesInvoiceIssueServiceTests`, `SapSalesReturnIssueServiceTests`, `SapInvoiceSyncIssuedDocumentsTests`, `SapSalesInvoiceCancelServiceTests`, `SapSalesReturnCancelServiceTests`), para cada tipo, **com e sem carga**:
  - `IssueAsync` converte o esboço, grava `SapDocEntry`, número, série e `NfeStatus = Processing`.
  - A sincronização autoriza (chave e situação), rejeita, e segue o cancelamento feito no SAP cancelando o documento no Siagro.
  - `SapSalesInvoiceCancelService.CancelAsync` cancela (TaxPlus → SAP → Siagro); a devolução fiscal vai pelo caminho da nota de crédito.
  - XML e DANFE: lote de nota de saída (13) para o complemento, nota de crédito (14) para a devolução fiscal.
  - Depois de cada cancelamento: documento `Cancelled`, nenhum efeito em contrato ou carga (reusar as asserções da Tarefa 2).
- [ ] **Step 2:** corrigir o que falhar, um ponto por vez, sem mudar o comportamento de `Normal` e `Return`.
- [ ] **Step 3: suíte verde; commit** (`feat(sap)`).

### Task 6: Título do documento

**Files:**
- Modify: `SiagroB1.Application/Services/Financials/FinancialDocumentsSalesNoContractService.cs:94-99`, `FinancialDocumentsSalesFirmSyncService.cs` (`DesiredAsync` :149-167 e :262-264, :308), `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesCancelService.cs:410,454`
- Test: `Financials/FinancialDocumentsFiscalAdjustmentTests.cs`

Regras (§7):
- Complemento: `Applies` aceita `Complement` (demais condições iguais). Títulos do documento, sem contrato, pela condição de pagamento, valor = `GrandTotal` da linha. Cancelar o documento cancela os títulos; título baixado recusa o cancelamento, como na venda.
- Devolução fiscal: título `Nature = SalesReturn` repartido pelos contratos do ledger da **linha de origem** (`SalesInvoiceItemOriginKey`), nas proporções do volume líquido dela; compensa o firme dessa linha por `EnqueueAutoForSalesAsync(document, originLineKey, userName)`. Linha de origem sem ledger ou sem título firme → sem título, sem erro. O cancelamento desfaz a compensação (`UndoReturnAutoNettingAsync` passa a valer para `IsReturnDocument`).

- [ ] **Step 1: testes que falham**
  - `Complement_creates_no_contract_receivables`: complemento de R$ 10.000,00 com condição de 2 parcelas → 2 títulos `SalesInvoiceNoContract` somando 10.000,00, `SalesContractKey` nulo.
  - `Complement_cancel_cancels_titles` e `Complement_cancel_refused_when_settled`.
  - `Fiscal_return_splits_by_origin_ledger_and_nets_firm`: NF de 100 t em dois contratos 60/40, devolução fiscal de 10 t → títulos de devolução 6/4 e firme da origem compensado.
  - `Fiscal_return_cancel_undoes_netting`.
  - `Linking_does_not_change_titles`: contagem e valores dos títulos iguais antes e depois de criar e estornar vínculo (entra verde na Tarefa 7; deixar marcado).
  - `Normal_sem_carga_e_Return_inalterados` (regressão).
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar**
- [ ] **Step 4: suíte verde; commit** (`feat(financial)`).

### Task 7: Rateio (vínculos de ajuste)

**Files:**
- Create: `SiagroB1.Application/Services/FiscalCoverage/FiscalAdjustmentLinksService.cs`
- Modify: `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageManualGuard.cs` (expor a validação de entrega já usada pelo vínculo manual), `FiscalCoverageReverseLinkService.cs` (nada além do que o teste pedir), `SiagroB1.Infra/FiscalCoverage/FiscalCoverageRules.cs`, `FiscalAdjustmentsCreateService.cs` (passa a ratear), `ServiceCollectionExtensions.cs`
- Test: `FiscalCoverage/FiscalAdjustmentLinksServiceTests.cs`

**Interfaces (Produces):**
```csharp
// FiscalAdjustmentLinksService
Task<List<Guid>> AddAsync(Guid salesInvoiceKey, IReadOnlyList<FiscalAdjustmentAllocation> allocations, string userName);
// FiscalCoverageRules
static (decimal Quantity, decimal Amount) AdjustmentCeiling(SalesInvoiceItem line, decimal? kgFactor);   // ValueOnly => (0, valor)
static void EnsureWithinAdjustment(decimal ceilingKg, decimal ceilingAmount, decimal linkedKg, decimal linkedAmount, decimal newKg, decimal newAmount);
```

Regras (§5.2):
- Documento `Complement` ou `FiscalReturn`, não morto (`StateOf`); senão "O documento {n} está cancelado."
- Trava: `FiscalCoverageManualGuard.LockAsync(documento, entregas…)`, relendo dentro da trava.
- Cada entrega: as mesmas recusas do vínculo manual do projeto 1 (documento `Normal` confirmado ou devolvido, a partir da data de início, mesmo cliente, mesmo produto quando `CoverageRequireSameItem`, contrato com volume na entrega, linha que não é nota avulsa).
- Valores informados **positivos**: kg ≥ 0, R$ ≥ 0, ao menos um > 0; em documento `ValueOnly`, kg tem de ser 0. Gravados com sinal: complemento +, devolução fiscal −.
- Teto: `|vínculos não estornados| + novos ≤ teto`, em kg e em R$, separados; erro "O rateio passa do saldo do documento. Disponível: {kg} kg e R$ {valor}."
- Sem `EnsureProportional`. Acima da falta ou sobra da entrega: aceita.
- `Kind` = `Complement`/`FiscalReturn`; `Origin = Manual`; `Status` = `Active` se o documento está `Active`, senão `Pending`; `ShipmentLoadKey` = carga da entrega.
- Mesma entrega+contrato duas vezes no mesmo pedido: soma em uma linha.

- [ ] **Step 1: testes que falham**
  - `Complement_10k_zeroes_two_contracts_of_5k` (RS7): complemento de R$ 10.000,00 citando a NF A; rateio de R$ 5.000,00 em entrega do contrato 45 e R$ 5.000,00 em entrega do contrato 46 (outra NF); depois de autorizar, o saldo em R$ das duas entregas no `FiscalCoverageSummaryService` é zero.
  - `Kg_and_amount_are_independent` (kg 0 com R$ > 0 e o inverso).
  - `Value_only_refuses_kg`.
  - `Over_ceiling_is_refused` em kg e em R$; `Reversed_link_frees_ceiling`.
  - `Fiscal_return_links_are_negative`.
  - `Pending_until_authorized_then_active` (gravar `NfeStatus = Authorized` e ver o interceptor ativar).
  - `Each_delivery_refusal` (um por recusa herdada).
  - `Dead_document_is_refused`.
  - `Reverse_and_redo_keeps_history_and_does_not_touch_invoice`: estornar com motivo e refazer deixa 2 vínculos (um `Reversed`), documento inalterado.
  - `Linking_does_not_change_titles` (da Tarefa 6) verde.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar**; `FiscalAdjustmentsCreateService` passa a chamar `AddAsync` dentro da transação.
- [ ] **Step 4: suíte verde; commit** (`feat(invoice)`).

### Task 8: Sincronização dos vínculos de ajuste

**Files:**
- Modify: `SiagroB1.Infra/FiscalCoverage/FiscalCoverageLinkSync.cs` (`ReverseOtherNotesOfDeliveries` :149-163, `Move` :320-416, `LoadDeliveryLinks` :564), `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageSapAmountService.cs:152`
- Test: `FiscalCoverage/FiscalAdjustmentLinkSyncTests.cs`

- [ ] **Step 1: testes que falham**
  - `Cancelled_adjustment_reverses_its_links` (motivo "NF cancelada") — deve já passar; fica como prova.
  - `Cancelled_delivery_reverses_adjustment_links` com motivo `DeliveryCancelledReason`; o saldo a ratear do documento volta.
  - `Moved_delivery_carries_adjustment_links` (RS5): entrega realocada do contrato 45 para 45+46 → vínculo de ajuste antigo `Reversed` com `MovedReason`, novos nas proporções novas (`FiscalCoverageRules.Split`), mesma soma, `Origin` preservado, `ReplacesLinkKey` preenchido.
  - `Sync_never_creates_links_for_adjustment_documents`.
  - `Sap_line_total_is_stored_for_adjustment_documents` e vale como teto em R$ na Tarefa 7; vínculo manual não é realinhado sozinho.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar** (os filtros `Kind == Invoice` de entrega cancelada e de movimento passam a incluir `Complement` e `FiscalReturn`; `Return` continua como está).
- [ ] **Step 4: suíte verde; commit.**

### Task 9: Resumo e saldo a ratear

**Files:**
- Modify: `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageSummaryService.cs` (`ForInvoiceAsync` :246, `LinkableDeliveriesAsync` :132, pontos `== Return`/`== Normal` em :216-287 e :583-593), `SiagroB1.Domain/Dtos/FiscalCoverageDtos.cs`
- Test: `FiscalCoverage/FiscalAdjustmentSummaryTests.cs`

**Interfaces (Produces):** `FiscalCoverageLineBalanceDto` ganha `RemainingQuantity`, `RemainingAmount` (teto − vínculos não estornados, sempre ≥ 0 em valor absoluto) e `ValueOnly`; `FiscalCoverageSummaryDto` ganha `IsAdjustment` (bool) e `AdjustmentKind` (string?).

- [ ] **Step 1: testes que falham**
  - `ForInvoice_of_complement_lists_linked_deliveries_and_remaining`: complemento de 10 t / R$ 10.000 com 4 t / R$ 4.000 rateados → `LineBalances[0]`: linha 10.000 kg, vinculado 4.000 kg, a ratear 6.000 kg e R$ 6.000; `Deliveries` = as entregas vinculadas.
  - `Value_only_has_zero_kg_everywhere` (linha, vinculado, a ratear; nenhum 1 kg no resumo da carga).
  - `Fiscal_return_shows_positive_remaining_and_negative_fiscal`.
  - `ForLoad_fiscal_includes_complement_and_fiscal_return`: Fiscal da entrega = NF + complemento − devolução fiscal; `InvoicedQuantity` da carga **não** soma o documento de ajuste.
  - `ForContract_same`.
  - `Links_show_new_kinds` (`Kind` "Complement"/"FiscalReturn").
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar**
- [ ] **Step 4: suíte verde; commit.**

### Task 10: Dependentes e aviso de cancelamento (RG9, RG10)

**Files:**
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoiceDependents.cs`, o serviço do aviso de cancelamento (`NfeCancellationWarningDto`; localizar pelo DTO)
- Test: `SalesInvoices/SalesInvoiceCancelDependentsTests.cs` (acrescentar)

- [ ] **Step 1: testes que falham**
  - NF com complemento vivo que a cita → cancelamento recusado: "… Cancele antes: complemento {n} (Confirmada)."; com devolução fiscal viva → "devolução fiscal {n} (…)". Cancelados não contam. O mesmo no ensaio de cancelamento do SAP.
  - O aviso lista os vínculos de ajuste vigentes que apontam para entregas da NF (documento, kg, R$) como "serão estornados".
- [ ] **Step 2–4:** falhar, implementar, suíte verde, commit.

### Task 11: Ações e consultas OData

**Files:**
- Create: `SiagroB1.Web/Actions/FiscalCoverage/FiscalAdjustmentsCreateController.cs`, `FiscalAdjustmentsAllocateController.cs`, `SiagroB1.Web/Functions/FiscalCoverage/FiscalAdjustmentsController.cs`, `SiagroB1.Application/Services/FiscalCoverage/FiscalAdjustmentsQueryService.cs`
- Modify: `SiagroB1.Web/Actions/FiscalCoverage/FiscalCoverageReverseLinkController.cs`, `ODataConfigurations.cs`, `ServiceCollectionExtensions.cs`, `FiscalAdjustmentDtos.cs`
- Test: `FiscalCoverage/FiscalAdjustmentsQueryServiceTests.cs`, `FiscalCoverage/FiscalCoverageEdmTests.cs` (acrescentar), `FiscalCoverage/FiscalAdjustmentPermissionTests.cs`

**Interfaces (Produces):**
- `POST odata/FiscalAdjustmentsCreate`: `Type` (string), `OriginInvoiceKey`, `OriginItemKey?`, `UsageCode?` (int), `Quantity`, `Amount` (double), `PaymentConditionCode?`, `TaxPayerComments?`, `ShipmentLoadKey?`, coleções paralelas `DeliveryItemKeys`, `SalesContractKeys`, `Quantities`, `Amounts` → `Guid`. Permissão: com `ShipmentLoadKey`, usuário autenticado; sem, `CanManageAdjustmentsAsync`.
- `POST odata/FiscalAdjustmentsAllocate`: `Key` + as quatro coleções → 204. Permissão `CanManageAdjustmentsAsync`.
- `FiscalCoverageReverseLink`: vínculo de `Kind` `Complement`/`FiscalReturn` exige `CanManageAdjustmentsAsync`; os demais, `CanManageAsync` como hoje.
- `POST odata/FiscalAdjustmentsList` → coleção de `FiscalAdjustmentRowDto { Key, InvoiceNumber, Type, InvoiceStatus, NfeStatus, TaxDocumentNumber, InvoiceDate, CardCode, CardName, OriginInvoiceNumber, OriginTaxDocumentNumber, LoadCode, Quantity (kg), Amount, RemainingQuantity, RemainingAmount }`. Filtros opcionais: `CardCode`, `SalesContractKey`, `CustomerContractNumber` (contém, em `SalesContract.Complement` dos contratos das entregas vinculadas **ou** da NF citada), `Status`, `OnlyUnallocated`, `DateFrom`, `DateTo`. Ordem: data desc. Limite 500.
- `POST odata/FiscalAdjustmentsSearchDeliveries`: `Key` (documento já criado) **ou** `OriginItemKey` (linha da NF citada, antes de criar) + filtros opcionais `SalesContractKey`, `CustomerContractNumber`, `InvoiceNumber`, `TaxDocumentNumber`, `LoadCode` → coleção de `FiscalCoverageDeliveryDto` (entregas aceitas pelo documento, com Real, Fiscal e Saldo por contrato). Sempre do cliente e, com `CoverageRequireSameItem`, do produto do documento. Limite 200.
- Erros: `NotFoundException` → 404, `DefaultException` → 400, sem permissão → 403 "Você não tem permissão para ajustes fiscais."

- [ ] **Step 1: testes que falham**: filtros da lista (um por filtro, incluindo o número do contrato do cliente achando por `Complement` "1248"), `OnlyUnallocated`, busca de entregas (cliente e produto obrigatórios, filtros, saldo por contrato), EDM declara as ações e tipos, matriz de permissão (4 ações × com/sem permissão × com/sem carga).
- [ ] **Step 2–4:** falhar, implementar (parâmetro string OData é anulável; `ODataActionParameters` pode vir nulo; decimais trafegam como `double`), suíte verde, commit (`feat(invoice)`).

### Task 12: Frontend — base (tipos, rótulos, chave, rotas)

**Files (em `worktrees/gac-1226-fiscal-adjustments/frontend/webapp`):**
- Modify: `model/formatter.ts:1265-1272`, `view/salesInvoices/fragments/Filterbar.fragment.xml:46-51`, `helpers/FiscalCoverageHelpers.ts` (`linkKindText`, `FiscalCoverageOptions`, `normalizeCoverageOptions`, `FiscalCoverageLineBalance`, `normalizeCoverage`), `helpers/SapIntegrationSettingsHelpers.ts`, `view/sapIntegrationSettings/Main.view.xml`, `controller/sapIntegrationSettings/Main.controller.ts`, `model/ServerRoutes.ts`, `manifest.json`
- Create: `helpers/FiscalAdjustmentHelpers.ts`, `test/unit/helpers/FiscalAdjustmentHelpers.qunit.ts` (registrar em `test/unit/unitTests.qunit.ts`)

**Interfaces (Produces), `FiscalAdjustmentHelpers.ts`:**
```ts
export type AdjustmentType = "Complement" | "FiscalReturn";
export interface AdjustmentAllocationRow { DeliveryItemKey: string; SalesContractKey: string; Label: string; BalanceQuantity: number | null; BalanceAmount: number | null; Quantity: string; Amount: string; }
export function suggestAdjustmentType(balanceKg: number | null, balanceAmount: number | null): AdjustmentType | null;      // falta => Complement; sobra => FiscalReturn; zero => null
export function proposeAllocations(deliveries: FiscalCoverageDelivery[], type: AdjustmentType): AdjustmentAllocationRow[];  // só entregas com saldo do sinal do tipo, valores = |saldo|
export function allocationTotals(rows: AdjustmentAllocationRow[]): { quantity: number; amount: number };
export function validateAdjustment(input: {...}): string | null;   // mensagens pt-BR: valor obrigatório, kg em só-de-valor, rateio acima do documento
export function allocationPayload(rows: AdjustmentAllocationRow[]): { DeliveryItemKeys: string[]; SalesContractKeys: string[]; Quantities: number[]; Amounts: number[] };
export function overBalanceWarning(rows: AdjustmentAllocationRow[]): string | null;  // "O saldo da entrega … vai inverter."
```
Rótulos: tipo "Complemento" e "Devolução fiscal" (documento e vínculo). Rota `salesFiscalAdjustments`, padrão `sales-fiscal-adjustments`.

- [ ] **Step 1:** criar o worktree do frontend no branch e `yarn install`.
- [ ] **Step 2: QUnit que falha** para cada função acima (sinais, zero, só de valor, soma, arredondamento de centavo, payload paralelo na mesma ordem).
- [ ] **Step 3: implementar**; switch "Ajustes fiscais (complemento e devolução)" na tela de integração, habilitado só com a cobertura ligada, enviado no `sapIntegrationSettingsSave` e seguido de `invalidateFiscalCoverageOptions()`.
- [ ] **Step 4:** `yarn ts-typecheck`, `yarn lint`, QUnit; commit (`feat(invoice)`).

### Task 13: Frontend — tela "Ajustes fiscais de venda"

**Files:**
- Create: `view/salesFiscalAdjustments/Main.view.xml`, `controller/salesFiscalAdjustments/Main.controller.ts`, `view/salesFiscalAdjustments/fragments/AdjustmentDialog.fragment.xml`, `helpers/FiscalAdjustmentDialog.ts`
- Modify: `manifest.json` (target)

Comportamento (§9):
- Lista por `FiscalAdjustmentsList` em JSONModel; filtros: cliente, contrato, nº do contrato do cliente, situação, período, "com saldo a ratear". Colunas do DTO; clique abre `salesInvoicesDetail`.
- "Novo complemento" e "Nova devolução fiscal" (visíveis com `AdjustmentsEnabled` e `CanManageAdjustments`): diálogo com NF citada (value help de NFs `Normal` vivas com nota no SAP, por cliente), linha quando houver mais de uma, utilização (complemento; `GET /odata/Usages`), quantidade, valor, condição de pagamento, texto, e a tabela de rateio com "Buscar entregas" (`FiscalAdjustmentsSearchDeliveries` com `OriginItemKey`, filtros por contrato, nº do contrato do cliente, NF e carga; pode gravar sem ratear). Rodapé: total rateado × documento.
- `FiscalAdjustmentDialog` é a classe compartilhada com a carga (Tarefa 14), no molde de `ShipmentBillingDialog`: `open(seed)`, `save()`, callback `onCreated(key)`.
- Sem `<` em expression binding; sem getter no controller; decimais por `parseBrNumber`.

- [ ] **Step 1:** QUnit para o que for lógica nova do diálogo (montagem do pedido de criação a partir do estado).
- [ ] **Step 2: implementar.**
- [ ] **Step 3: conferir no navegador** contra o backend local em SAPB1 com SAP de mentira (Tarefa 16 prepara): listar, filtrar por nº do contrato do cliente, criar complemento sem rateio, ver "a ratear".
- [ ] **Step 4:** typecheck, lint, QUnit; commit.

### Task 14: Frontend — "Ajuste fiscal" na carga

**Files:**
- Modify: `view/shipmentLoads/Detail.view.xml`, `controller/shipmentLoads/Detail.controller.ts`, `view/shipmentLoads/fragments/ShipmentLoadFiscalCoverage.fragment.xml`

- Botão "Ajuste fiscal": visível com `coverage>/AdjustmentsEnabled`, NF viva com nota no SAP na carga e saldo diferente de zero no resumo. Abre `FiscalAdjustmentDialog` com: tipo de `suggestAdjustmentType`, NF citada entre as da carga (a única, ou escolha), quantidade e valor = |saldo| da carga, rateio de `proposeAllocations(coverage.Deliveries, tipo)`, `ShipmentLoadKey` da carga. Ao criar, navega ao detalhe do documento.
- Auditoria dos leitores de `Invoices` da carga no frontend (`hasLiveAdvanceInvoice`, `canBill`, formatadores de botões, tabela `loadInvoicesTable`): documento de tipo `Complement`/`FiscalReturn` aparece na tabela com o rótulo novo e **não** conta como NF da carga em nenhuma regra de botão. Cada leitor alterado ganha QUnit.

- [ ] **Step 1:** QUnit que falha para os leitores auditados.
- [ ] **Step 2: implementar.**
- [ ] **Step 3: conferir no navegador**: carga com falta → complemento sugerido e rateado; carga com sobra → devolução fiscal; depois de emitir, "Faturar", "Expedir", recusa e descarga da carga seguem como antes.
- [ ] **Step 4:** typecheck, lint, QUnit; commit.

### Task 15: Frontend — rateio no detalhe do documento

**Files:**
- Modify: `view/salesInvoices/fragments/SalesInvoiceFiscalCoverage.fragment.xml`, `controller/salesInvoices/Detail.controller.ts`, `view/salesInvoices/Detail.view.xml` (o que a edição de linha/cabeçalho precisar esconder)
- Create: `view/salesInvoices/fragments/AdjustmentAllocateDialog.fragment.xml`

- Documento de ajuste (`coverage>/IsAdjustment`): a seção mostra linha, rateado e **a ratear** (kg e R$), os vínculos com tipo e situação, "Ratear" (abre a busca `FiscalAdjustmentsSearchDeliveries` e grava por `FiscalAdjustmentsAllocate`) e "Estornar" por vínculo; os dois visíveis com `CanManageAdjustments`. Aviso de `overBalanceWarning` antes de gravar.
- Botões de editar linha, adicionar linha e "Estornar confirmação" ficam ocultos para os tipos novos; "Transmitir NF-e", "Atualizar situação", XML, DANFE e "Cancelar" seguem.
- Documento `Normal` continua com o diálogo do projeto 1, inalterado.

- [ ] **Step 1–4:** QUnit do que for helper novo, implementar, conferir no navegador (ratear depois, estornar, refazer; usuário sem permissão não vê os botões), typecheck/lint/QUnit, commit.

### Task 16: Verificação de ponta a ponta

**Files:**
- Create: `docs/superpowers/verification/2026-12-22-gac-1226-fiscal-adjustments-part-a.md`

- [ ] **Step 1:** suíte inteira: `SiagroB1.Application.Tests`, `SiagroB1.Fiscal.Tests`, build da solução sem erros; frontend typecheck, lint, QUnit (a falha antiga de `PaymentReleaseExportHelpers` é conhecida).
- [ ] **Step 2: SAP de mentira local** (o stub Python de Service Layer + TaxPlus descrito em `docs/superpowers/verification/2026-12-16-gac-1226-fiscal-coverage.md`, com os bancos `STUB_SBO_GAC1226FC`/`STUB_INVONE_GAC1226FC`; recriar o script no scratchpad se não existir mais, aceitando `DocumentReferences`). Em cópias locais dos bancos do Siagro com as migrations aplicadas, pelo navegador:
  1. complemento de valor pela carga, rateado → transmitir → autorizar → saldo em R$ da entrega zera;
  2. complemento com quantidade pela tela avulsa, citando uma NF e rateando em dois contratos (RS7);
  3. devolução fiscal da sobra de uma NF antecipada → saldo zera; contrato, romaneio e faturado da carga iguais;
  4. emitir sem ratear, ratear depois, estornar, refazer;
  5. cancelar cada documento → vínculos estornados, títulos cancelados;
  6. tentar cancelar a NF citada com complemento vivo → recusa;
  7. chave desligada: botões somem, documento existente segue operando;
  8. STANDALONE (banco de cópia): nenhuma tela ou botão novo.
- [ ] **Step 3: conferência real na `SBO_YOKOTOBI_YJ_TST`**: **parar e pedir autorização ao usuário**. Com ela: itens 1, 2, 3 e 5, conferindo no SAP a `INV21` gravada pelo esboço (uma linha, `RefDocEntr` da NF citada), o XML com a NF referenciada e a finalidade da utilização, e se a nota de crédito baseada mexeu no estoque do SAP (`OINM`). Cancelar tudo o que for criado. Se a Service Layer recusar `DocumentReferences` no esboço: parar, registrar, e levar ao usuário a alternativa do §6 (texto em `Comments`).
- [ ] **Step 4:** escrever o documento de verificação com o que foi rodado e o resultado de cada item, inclusive o que não passou ou não foi feito; commit (`docs(invoice)`).
- [ ] **Step 5:** revisão final do branch inteiro (superpowers:requesting-code-review) e `superpowers:finishing-a-development-branch`. Merge, push, versão e deploy são do usuário.
