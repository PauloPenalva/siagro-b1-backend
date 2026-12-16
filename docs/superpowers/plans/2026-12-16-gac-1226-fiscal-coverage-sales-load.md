# GAC-1226 Cobertura fiscal (projeto 1) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** separar a NF de saída do que ela acoberta (vínculos com saldo em kg e R$), emitir NF pela carga antes da expedição e refletir o cancelamento do SAP nos vínculos.

**Architecture:** tabela `FISCAL_COVERAGE_LINKS`, imutável salvo a situação. Os vínculos do sistema são mantidos por um interceptor de `SavingChanges`, para que todo caminho que muda documento ou alocação passe por ele na mesma gravação. Real, Fiscal e Saldo são calculados na leitura, a partir da alocação existente. A NF antecipada é um ramo novo da guarda de faturamento da carga, mais a situação `AdvanceInvoiced`.

**Tech Stack:** .NET 10, EF Core + SQL Server, OData, Hangfire; OpenUI5 + TypeScript; xUnit (EF InMemory) e QUnit.

**Spec:** `docs/superpowers/specs/2026-12-16-gac-1226-fiscal-coverage-sales-load-design.md` (seções citadas como "§").

## Global Constraints

- Só `Erp=SAPB1`. Em STANDALONE, ou com "Cobertura fiscal ligada" = não, nada muda: suíte atual verde e telas iguais.
- Vínculo nunca altera saldo de contrato, liberação, armazém ou título. Real, Fiscal e Saldo nunca são gravados.
- Vínculo nunca é apagado nem editado: só `Pending → Active → Reversed`.
- Tolerância: 0,001 kg e zero centavo. Kg com 3 casas, R$ com 2, `MidpointRounding.ToEven`.
- R$ do vínculo parte de `SalesInvoiceItem.Total`, não de `GrandTotal`.
- Kg pelo `PurchaseFiscalReconciliationRules.KgFactor`; sem fator, recusa nomeando produto e unidade.
- Migrations só aditivas. `PURCHASE_FISCAL_RECONCILIATIONS` e `SALES_INVOICE_DIVERGENCES` não são tocadas.
- Identificadores em inglês; texto ao usuário em pt-BR. Recusa de negócio: `DefaultException` nos serviços novos; nos da carga, `ApplicationException`, como já é lá.
- Backend em `worktrees/gac-1226-fiscal-coverage/backend`, frontend em `.../frontend`: dois repositórios, commits separados, branch `feature/gac-1226-fiscal-coverage` nos dois. Conferir o branch antes de cada commit, `git add` em todo arquivo novo, nunca `push`.
- Commit: `tipo(escopo): descrição em pt-BR`, corpo com o porquê, `Refs: GAC-1226`, `DB: <migration>` se houver, e `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`.
- Serviço novo é registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs`; o que depende do SAP, no ramo SAPB1 de `Program.cs`.
- Não gravar token ou senha em arquivo. Base de teste do SAP, só com autorização do usuário. Não consultar o TaxPlus por período.

Rodar testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`. Cada tarefa termina com a suíte inteira do projeto tocado.

## Review Focus

1. **A sincronização acha a nota cancelada enquanto alguém vincula saldo à mão**: não pode sobrar vínculo contando no Fiscal de nota morta. (Tarefas 4 e 6)
2. **Carga recusada que segue viagem e é refaturada a outro cliente**: a nota devolvida não pode dividir o expedido com a nova. (Tarefa 8)
3. **SAP ou TaxPlus fora do ar na hora de emitir a segunda NF**: recusa clara, sem documento, esboço ou alocação pela metade. (Tarefa 12)
4. **Duas pessoas emitindo a NF antecipada da mesma liberação ao mesmo tempo**: o planejado não pode ser faturado duas vezes. (Tarefa 8)
5. **Vínculo estornado à mão e, depois, qualquer gravação no documento** (conferência, comentário, sincronização): ele não pode reaparecer. (Tarefa 3)

---

### Task 1: Modelo, migrations e configuração

**Files:**
- Create: `SiagroB1.Domain/Entities/FiscalCoverageLink.cs`, `SiagroB1.Domain/Enums/FiscalCoverageEnums.cs`
- Modify: `SiagroB1.Domain/Entities/{SapIntegrationSettings,SalesInvoice,Branch,ShipmentLoad}.cs`, `SiagroB1.Domain/Models/SapIntegrationSettingsModel.cs`, `SiagroB1.Infra/Context/AppDbContext.cs`, `SiagroB1.Application/Services/SAP/SapIntegrationSettingsService.cs`, `SiagroB1.Web/Controllers/SapIntegrationSettingsController.cs`, `SiagroB1.Web/ODataConfig/ODataConfigurations.cs`, `SiagroB1.Application/Interfaces/IUserPermissions.cs`
- Create (geradas): `AppContext/..._AddFiscalCoverage`, `CommonContext/..._SeedFiscalCoverageManagePermission` (modelo: `20261007151804_SeedSalesContractFiscalEditPermission`)
- Test: `SiagroB1.Application.Tests/Sap/SapIntegrationSettingsServiceTests.cs`, `SapIntegrationSettingsEdmTests.cs`, `Infra/AppDbContextModelTests.cs`

**Interfaces — Produces:**

```csharp
public enum FiscalCoverageKind { Invoice = 0, Return = 1 }
public enum FiscalCoverageOrigin { System = 0, Manual = 1 }
public enum FiscalCoverageStatus { Pending = 0, Active = 1, Reversed = 2 }

[Table("FISCAL_COVERAGE_LINKS")]
public class FiscalCoverageLink
{
    Guid Key; Guid SalesInvoiceItemKey; Guid SalesContractKey; Guid DeliveryItemKey; Guid? ShipmentLoadKey;
    decimal Quantity;  // DECIMAL(18,3), com sinal
    decimal Amount;    // DECIMAL(18,2), com sinal
    FiscalCoverageKind Kind; FiscalCoverageOrigin Origin; FiscalCoverageStatus Status;
    DateTime CreatedAt; string CreatedBy; DateTime? ReversedAt; string? ReversedBy; string? ReversalReason; // 500
    bool ReversedManually;   // estornado por usuário: a sincronização não recria (§5.4)
    Guid? ReplacesLinkKey;
    // navegações: SalesInvoiceItem, DeliveryItem, SalesContract, ShipmentLoad
}
// AppDbContext: DbSet<FiscalCoverageLink> FiscalCoverageLinks
```

Colunas novas:

| Entidade | Coluna |
|---|---|
| `SapIntegrationSettings` e modelo | `bool FiscalCoverageEnabled`, `DateTime? FiscalCoverageStartDate`, `bool AdvanceBillingEnabled`, `bool CoverageRequireSameItem = true`, `decimal CoverageToleranceQuantity`, `decimal CoverageToleranceAmount`, `int NfeCancellationDeadlineHours = 24`, `string? NfeCancellationWarningText` (1000) |
| `SalesInvoice` | `bool IsAdvanceBilling`, `DateTime? SapNoteCancelledAt`, `DateTime? FiscalKeyVerifiedAt` |
| `Branch` | `int? NfeCancellationDeadlineHours` |
| `ShipmentLoad` | `decimal InvoiceExcessQuantity`, `string? FiscalAlert` (500), `DateTime? FiscalAlertAt` |

`PermissionCodes.FiscalCoverageManage = "FISCAL_COVERAGE_MANAGE"`, descrição "Estornar e refazer vínculos da cobertura fiscal".

Índices: único filtrado `(SalesInvoiceItemKey, DeliveryItemKey, SalesContractKey, ShipmentLoadKey)` com `[Status] <> 2 AND [Origin] = 0`; simples em `DeliveryItemKey`, `SalesContractKey`, `ShipmentLoadKey`. FKs com `DeleteBehavior.Restrict`.

- [ ] **Step 1: Testes que falham**

```csharp
Save_refuses_enabling_coverage_without_a_start_date
  // "Informe a data de início da cobertura fiscal."
Save_refuses_advance_billing_without_coverage
  // "A emissão de NF antes da expedição exige a cobertura fiscal ligada."
Save_refuses_changing_the_start_date_once_a_link_exists
  // "A data de início não pode mudar: já existem vínculos de cobertura fiscal."
Save_keeps_stored_coverage_fields_when_they_come_null   // padrão atual do modelo: nulo mantém
Get_defaults: FiscalCoverageEnabled false, RequireSameItem true, prazo 24, tolerâncias 0,
  texto = SapIntegrationSettings.DefaultCancellationWarningText
Save_refuses_negative_tolerance_or_deadline_below_one
```

`DefaultCancellationWarningText` (RG10), constante pública em `SapIntegrationSettings`: "O prazo regular de cancelamento pode variar por estado; em São Paulo é de 24 horas. Cancelar fora do prazo, ou depois de a mercadoria sair, pode gerar multa. Confirme com a contabilidade."

No EDM: `SapIntegrationSettingsSave` recebe os campos como parâmetros opcionais, com decimais em `double?`, e `SapIntegrationSettingsGet` os devolve. No modelo: a tabela, o índice filtrado e os defaults.

- [ ] **Step 2:** rodar `~SapIntegrationSettings|~AppDbContextModelTests`. Esperado: FAIL.
- [ ] **Step 3:** implementar entidade, colunas, serviço, controller e EDM.
- [ ] **Step 4:** gerar as migrations (`dotnet ef migrations add <Nome> --context <Ctx> --project SiagroB1.Migrations --startup-project SiagroB1.Web -o <AppContext|CommonContext>`). Ler o SQL gerado: nenhum `Drop` nem `Alter` de coluna existente; defaults `0`, `1` e `24` para linhas antigas.
- [ ] **Step 5:** aplicar numa **cópia** do banco local, nunca no compartilhado. Esperado: `Done.`
- [ ] **Step 6:** rodar a suíte e commitar, com `DB:` citando as duas migrations.

---

### Task 2: Regras puras da cobertura

**Files:**
- Create: `SiagroB1.Infra/FiscalCoverage/FiscalCoverageRules.cs`
- Test: `SiagroB1.Application.Tests/FiscalCoverage/FiscalCoverageRulesTests.cs`

**Interfaces — Produces:**

```csharp
public enum CoverageDocumentState { None, Pending, Active, Dead }

public static class FiscalCoverageRules
{
    public const decimal QuantityTolerance = 0.001m;
    public const string CancelledReason = "NF cancelada";
    public const string ConfirmationReversedReason = "Confirmação estornada";
    public static string MovedReason(string fromCode, string toCode); // "Entrega movida do contrato X para o Y"

    // None = não gera vínculo (Other/Sem NF, data anterior ao início). Reason só quando Dead.
    public static (CoverageDocumentState State, string? Reason) StateOf(SalesInvoice invoice, DateTime startDate);

    // Reparte kg e R$ pelos pesos; o resto do arredondamento vai para a maior parte.
    public static IReadOnlyList<(TKey Key, decimal Quantity, decimal Amount)> Split<TKey>(
        decimal quantity, decimal amount, IReadOnlyList<(TKey Key, decimal Weight)> weights);

    // Exige os dois saldos: kg acima de 0,001 ou qualquer centavo a mais recusa.
    public static void EnsureWithinLine(decimal lineKg, decimal lineAmount, decimal linkedKg, decimal linkedAmount,
        decimal newKg, decimal newAmount);
}
```

`StateOf`, na ordem:

1. `TaxDocumentKind.Other`, `WithoutTaxDocument` ou `InvoiceDate.Date < startDate` → `None`.
2. `InvoiceStatus.Cancelled`, `NfeStatus.Cancelled` ou `SapNoteCancelledAt` preenchido → `Dead`, "NF cancelada".
3. `InvoiceStatus` nulo ou `Pending` → `Dead`, "Confirmação estornada".
4. `NfeStatus.Authorized`, `FiscalKeyVerifiedAt` preenchido, ou devolução com `TaxDocumentIssuedByThirdParty` e número → `Active`.
5. Demais (`Processing`, `Rejected`, denegada, nota informada à mão sem verificação) → `Pending`.

- [ ] **Step 1: Testes que falham**

```csharp
[Theory] StateOf_follows_the_table_of_5_3       // uma linha por caso acima, inclusive InvoiceStatus.Returned + Authorized = Active
Split_gives_the_rounding_rest_to_the_largest_part
  // 100,00 kg e R$ 100,00 em pesos 1,1,1 → kg 33,333/33,333/33,334; R$ 33,33/33,33/33,34; somas exatas
Split_keeps_the_sign_of_a_return                // −12.000 kg / −24.000,00
EnsureWithinLine_accepts_0_001_kg_over_and_refuses_one_cent_over
  // "O vínculo passa do saldo da NF. Disponível: 1.000,000 kg e R$ 2.000,00."
```

- [ ] **Step 2:** rodar `~FiscalCoverageRulesTests`. Esperado: FAIL (tipo inexistente).
- [ ] **Step 3:** implementar.
- [ ] **Step 4:** rodar de novo. Esperado: PASS.
- [ ] **Step 5:** commit `feat(invoice): define as regras da cobertura fiscal da NF`.

---

### Task 3: Interceptor dos vínculos automáticos

**Files:**
- Create: `SiagroB1.Infra/Interceptors/FiscalCoverageSyncInterceptor.cs`, `SiagroB1.Infra/FiscalCoverage/FiscalCoverageLinkSync.cs`
- Modify: `SiagroB1.Web/Program.cs:74-90` (singleton, depois do interceptor da conciliação)
- Test: `FiscalCoverage/FiscalCoverageSeed.cs`, `FiscalCoverage/FiscalCoverageSyncInterceptorTests.cs`

**Interfaces:**
- Consumes: Tarefa 2.
- Produces:

```csharp
public class FiscalCoverageSyncInterceptor(bool isStandalone) : SaveChangesInterceptor;

public static class FiscalCoverageLinkSync
{
    // Grava no change tracker a diferença entre o vigente e o esperado. Não chama SaveChanges. Idempotente.
    public static void Apply(DbContext context, IReadOnlyCollection<Guid> invoiceKeys, DateTime startDate, string userName);
}
```

`FiscalCoverageSeed`: contrato `CV000045` fixado a R$ 2,00/kg, `CV000046` a R$ 2,10, carga com transportadora, produto em KG, configuração ligada com início 01/12/2026 e `InvoiceAsync(kg, contrato, nfeStatus)` que grava documento e alocação.

Decisões:
- Documento afetado: `SalesInvoice` nova ou com `InvoiceStatus`, `NfeStatus`, `SapNoteCancelledAt`, `FiscalKeyVerifiedAt`, `TaxDocumentIssuedByThirdParty` ou `TaxDocumentNumber` alterado; e o documento do item de toda `SalesContractAllocation` criada, alterada ou apagada. Sem nenhum, retorna antes de qualquer consulta.
- A leitura mescla banco e change tracker, com os valores correntes, inclusive linhas adicionadas e apagadas.
- **Cria** só quando o item não tem vínculo vigente nem `ReversedManually`. Quantidade: kg da linha, repartida pelo volume líquido da alocação por contrato.
- Devolução: `Kind = Return`, quantidades negativas, `DeliveryItemKey = SalesInvoiceItemOriginKey`, carga do documento de origem.
- **Situação**: `Pending → Active` quando o documento é `Active`; `Dead` estorna todos os vigentes. Nunca `Active → Pending`.
- Vínculo estornado à mão continua fora mesmo se a confirmação for estornada e refeita: o usuário usa "Vincular saldo".
- Usuário: `CanceledBy`/`UpdatedBy` carimbado nesta gravação; senão "Sistema".

- [ ] **Step 1: Testes que falham**

```csharp
Confirmed_invoice_creates_a_pending_link        // 40.000 kg, R$ 80.000,00, System, entrega = o próprio item
Authorized_invoice_activates_the_link
Rejected_invoice_keeps_the_link_pending
Cancelled_invoice_reverses_with_reason          // "NF cancelada", linha continua na tabela
Reversed_confirmation_reverses_with_reason
Sap_note_cancelled_reverses_even_with_the_document_still_confirmed   // SapNoteCancelledAt
Refusal_creates_a_negative_return_link_pending_until_its_note_exists // −12.000 / −24.000,00; NF do cliente informada → Active
Document_without_tax_document_creates_nothing
Invoice_before_the_start_date_creates_nothing
Coverage_off_or_standalone_creates_nothing
Saving_again_changes_nothing                    // mesma contagem e mesmas chaves
Manually_reversed_link_is_not_recreated_by_later_saves   // Review Focus 5: muda a conferência e a NfeStatus
Line_in_a_unit_without_kg_factor_refuses_the_confirmation
  // "O produto 100001 não tem conversão de SC60 para kg. Cadastre o fator no complemento do produto."
Line_in_bags_is_converted_to_kg                 // 1.000 SC, fator 60 → 60.000 kg
```

- [ ] **Step 2:** rodar `~FiscalCoverageSyncInterceptorTests`. Esperado: FAIL.
- [ ] **Step 3:** implementar e registrar no `AddInterceptors`.
- [ ] **Step 4:** procurar `ExecuteUpdate|ExecuteDelete|ExecuteSqlRaw` sobre `SALES_INVOICES` e `SALES_CONTRACTS_ALLOCATIONS`. Caminho que pule o interceptor passa a gravar rastreado ou chama `FiscalCoverageLinkSync.Apply`.
- [ ] **Step 5:** rodar a suíte inteira (PASS) e commitar.

---

### Task 4: Entrega movida de contrato e varredura de segurança

**Files:**
- Modify: `SiagroB1.Infra/FiscalCoverage/FiscalCoverageLinkSync.cs`, `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs` (`ExecuteAsync`)
- Create: `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageSweepService.cs`
- Test: `FiscalCoverage/FiscalCoverageReallocationTests.cs`, `FiscalCoverage/FiscalCoverageSweepServiceTests.cs`

**Interfaces — Produces:** `FiscalCoverageSweepService(AppDbContext).ExecuteAsync(CancellationToken) : Task<int>`.

Algoritmo da movimentação, quando a gravação cria ou apaga linhas com `ReallocationGroupKey` do item D: `antes(c)` é o volume líquido de D por contrato no banco e `depois(c)` inclui o change tracker. Cada contrato que perde tem fração `f = (antes − depois) / antes`. Todo vínculo vigente com `DeliveryItemKey = D`, `Kind = Invoice` e esse contrato é estornado e recriado em duas partes, `1 − f` no contrato de origem e `f` nos que ganharam, pelo `Split`. Partes do mesmo (item, entrega, contrato, carga, origem) são somadas num vínculo só. `Origin` se mantém e `ReplacesLinkKey` aponta o estornado de maior quantidade. Vínculos `Return` não se movem: seguem a alocação do próprio item.

- [ ] **Step 1: Testes que falham** (pelos serviços reais `SalesContractsReallocationCreateService` e `...DeleteService`)

```csharp
Moving_the_whole_delivery_moves_the_link        // CV000045 → CV000046, 40.000 kg, R$ 80.000,00 mantidos
  // estornado com "Entrega movida do contrato CV000045 para o CV000046"
Moving_part_splits_the_link                     // 10.000 de 40.000: 30.000/60.000,00 e 10.000/20.000,00
Undoing_the_move_restores_the_distribution      // volta a 40.000 em CV000045; histórico com todos os estornados
Moving_splits_manual_links_in_the_same_proportion
Moving_after_a_partial_return_keeps_contract_totals
  // 40.000, 12.000 devolvidos, 28.000 movidos: CV000045 soma 0; CV000046 soma 28.000
Two_moves_to_the_same_contract_keep_one_system_link
Sweep_reverses_live_links_of_dead_documents     // Review Focus 1
Sweep_ignores_healthy_documents                 // devolve 0
```

- [ ] **Step 2:** rodar `~FiscalCoverageReallocation|~FiscalCoverageSweep`. Esperado: FAIL.
- [ ] **Step 3:** implementar. A varredura roda no fim de cada rodada da sincronização, só sobre documentos com vínculo vigente e estado `Dead`.
- [ ] **Step 4:** rodar a suíte (PASS) e commitar.

---

### Task 5: Real, Fiscal e Saldo

**Files:**
- Create: `SiagroB1.Domain/Dtos/FiscalCoverageDtos.cs`, `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageSummaryService.cs`, `SiagroB1.Web/Functions/FiscalCoverage/FiscalCoverageSummariesController.cs`
- Modify: `SalesContractsFixedVolumeService.cs` (preço em lote), `ODataConfigurations.cs`, `ServiceCollectionExtensions.cs`
- Test: `FiscalCoverage/FiscalCoverageSummaryServiceTests.cs`, `FiscalCoverage/FiscalCoverageEdmTests.cs`

**Interfaces — Produces:**

```csharp
public enum CoverageAssessment { None, Provisional, Final }

public class FiscalCoverageSummaryDto {
    bool Enabled; DateTime? StartDate; bool HasOlderDeliveries; CoverageAssessment Assessment;
    decimal InvoicedQuantity, InvoicedAmount; int AuthorizedCount, PendingCount;
    decimal ShippedQuantity; decimal? DischargedQuantity, CheckedQuantity;
    decimal? RealQuantity, RealAmount; decimal FiscalQuantity, FiscalAmount;
    decimal? BalanceQuantity, BalanceAmount; bool MissingPrice; bool WithinTolerance;
    decimal InvoiceExcessQuantity;
    int UnassessedCount; decimal UnassessedQuantity, UnassessedAmount;
    List<FiscalCoverageLinkDto> Links; List<FiscalCoverageDeliveryDto> Deliveries; }

public class FiscalCoverageLinkDto { Guid Key, SalesInvoiceKey, SalesInvoiceItemKey, DeliveryItemKey, SalesContractKey;
    Guid? ShipmentLoadKey; string InvoiceNumber, TaxDocumentNumber, AccessKey, ContractCode, LoadCode;
    string Kind, Origin, Status, NfeStatus; decimal Quantity, Amount; DateTime CreatedAt; string CreatedBy;
    DateTime? ReversedAt; string? ReversedBy, ReversalReason; }

public class FiscalCoverageDeliveryDto { Guid DeliveryItemKey, SalesInvoiceKey, SalesContractKey; Guid? ShipmentLoadKey;
    string InvoiceNumber, TaxDocumentNumber, LoadCode, ContractCode; CoverageAssessment Assessment;
    decimal FiscalQuantity, FiscalAmount; decimal? RealQuantity, RealAmount, BalanceQuantity, BalanceAmount; }

public class FiscalCoverageSummaryService {
    Task<FiscalCoverageSummaryDto> ForLoadAsync(Guid loadKey);
    Task<FiscalCoverageSummaryDto> ForContractAsync(Guid contractKey);
    Task<FiscalCoverageSummaryDto> ForInvoiceAsync(Guid invoiceKey); }

// SalesContractsFixedVolumeService — null = sem preço confirmado ou contrato em dólar
Task<IReadOnlyDictionary<Guid, decimal?>> ConfirmedUnitPricesAsync(IReadOnlyCollection<Guid> contractKeys)
```

Functions OData não vinculadas: `FiscalCoverageForLoad(Key)`, `FiscalCoverageForContract(Key)`, `FiscalCoverageForInvoice(Key)`.

Decisões:
- Fiscal soma vínculos `Active` **cujo documento não está `Dead`**. É a segunda defesa do Review Focus 1.
- Real por entrega e contrato: `Σ Volume` das alocações do item e dos itens de devolução dele. Na linha dona (`OwnsDeliveryDifference`) desconta a quebra: definitiva = `AssessedShortage`; provisória = `Quantity − ReturnedQuantity − TicketDeliveredQuantity`.
- `Final` se `DeliveryStatus == Closed`; senão `Provisional` se `TicketDeliveredQuantity > 0`; senão `None`. No resumo vale a menos avançada entre as entregas apuradas.
- Entrega `None` fica fora do Real **e** do Fiscal do Saldo e entra em `Unassessed*`.
- Documento anterior ao início fica fora de tudo e liga `HasOlderDeliveries`.
- `ShippedQuantity` = `ShipmentLoad.TotalQuantity` e `InvoiceExcessQuantity` vem da coluna da carga, que a Tarefa 8 passa a gravar; aqui os testes semeiam o valor.
- Agregação no servidor, sem consulta por linha. Conferir que a LINQ traduz em SQL Server: o InMemory não mostra.

- [ ] **Step 1: Testes que falham**

```csharp
Example_of_the_design                           // NF 40.000 a 2,00; expedido 38.000; ticket 37.920; conferido 37.900
  // Final: Real 37.900 / 75.800,00; Fiscal 40.000 / 80.000,00; Saldo −2.100 / −4.200,00; excesso 2.000
Ticket_only_is_provisional                      // Real 37.920, Saldo −2.080
Closed_delivery_replaces_the_ticket
Unassessed_delivery_stays_out_of_both_sides     // 10 NFs de 1.000, 3 conferidas cheias: Saldo 0; Unassessed 7 / 7.000
Pending_note_does_not_count_as_fiscal
Link_of_a_dead_document_does_not_count          // vínculo Active e SapNoteCancelledAt preenchido
Moved_delivery_uses_the_price_of_the_new_contract
  // conferida em 40.000 e movida para CV000046 (2,10): Real 84.000,00, Fiscal 80.000,00, Saldo 0 kg / +4.000,00
Contract_without_price_or_in_dollar_shows_only_kg   // RealAmount e BalanceAmount null, MissingPrice
Partial_return_then_delivery                    // 40.000, 12.000 devolvidos com nota, 28.000 conferidos: Saldo 0
Real_matches_the_contract_balance               // Σ RealQuantity == CalculateAllocatedAsync do contrato
Difference_within_tolerance_is_flagged          // tolerância 2.100 kg e R$ 4.200,00 → WithinTolerance
```

- [ ] **Step 2:** rodar `~FiscalCoverageSummary|~FiscalCoverageEdm`. Esperado: FAIL.
- [ ] **Step 3:** implementar serviço, functions e EDM.
- [ ] **Step 4:** rodar a suíte (PASS) e commitar.

---

### Task 6: Estornar vínculo e vincular saldo à mão

**Files:**
- Create: `SiagroB1.Application/Services/FiscalCoverage/{FiscalCoverageReverseLinkService,FiscalCoverageCreateLinkService}.cs`, `SiagroB1.Web/Actions/FiscalCoverage/{FiscalCoverageReverseLinkController,FiscalCoverageCreateLinkController}.cs`
- Modify: `FiscalCoverageSummaryService.cs`, `ODataConfigurations.cs`, `ServiceCollectionExtensions.cs`
- Test: `FiscalCoverage/FiscalCoverageManualLinkTests.cs`

**Interfaces:**
- Consumes: `NfeNumberReservationService.AcquireEmissionLockAsync(Guid documentKey)`, a mesma trava que cancelamento, transmissão e sincronização usam; `EnsureWithinLine`.
- Produces:

```csharp
Task FiscalCoverageReverseLinkService.ExecuteAsync(Guid linkKey, string? reason, string userName);
Task<Guid> FiscalCoverageCreateLinkService.ExecuteAsync(Guid salesInvoiceItemKey, Guid deliveryItemKey,
    Guid salesContractKey, decimal quantity, decimal amount, string userName);
Task<List<FiscalCoverageDeliveryDto>> FiscalCoverageSummaryService.LinkableDeliveriesAsync(Guid salesInvoiceItemKey);
// actions FiscalCoverageReverseLink(Key, Reason), FiscalCoverageCreateLink(..., Quantity double, Amount double)
// function FiscalCoverageLinkableDeliveries(Key)
```

Saldo lido **depois** de obter a trava. Entregas oferecidas: mesmo cliente e, com a chave ligada, mesmo produto; data a partir do início; documento vivo. A carga do vínculo é a da entrega.

- [ ] **Step 1: Testes que falham**

```csharp
Reversing_returns_the_balance_and_keeps_the_note   // saldo da linha 40.000 / 80.000,00; NfeStatus intacto; ReversedManually
Reversing_requires_a_reason                        // "Informe o motivo do estorno do vínculo."
Reversing_twice_is_refused                         // "Este vínculo já foi estornado."
Linking_creates_with_the_status_of_the_note        // NF pendente → Pending; autorizada → Active; Origin Manual
Linking_above_the_balance_is_refused_in_kg_and_in_value
Linking_another_item_is_refused_when_the_rule_is_on // "A NF é do produto 100001 e a entrega é do 100002."
Linking_another_item_is_accepted_when_the_rule_is_off
Linking_to_a_contract_without_allocation_in_the_delivery_is_refused
Linking_a_cancelled_note_is_refused                // Review Focus 1: cancela depois de abrir a tela
Both_actions_require_FISCAL_COVERAGE_MANAGE        // "Você não tem permissão para alterar a cobertura fiscal."
```

- [ ] **Step 2:** rodar `~FiscalCoverageManualLinkTests`. Esperado: FAIL.
- [ ] **Step 3:** implementar.
- [ ] **Step 4:** rodar a suíte (PASS) e commitar.

---

### Task 7: Nota informada à mão confirmada pela chave no TaxPlus

**Files:**
- Modify: `SiagroB1.Domain/Interfaces/ITaxPlusApiClient.cs`, `SiagroB1.Infra/Sap/TaxPlusApiClient.cs`, `SiagroB1.Web/Extensions/SapFiscalAddonExtensions.cs`, `SapInvoiceSyncService.cs` (`ExecuteAsync`), `Support/FakeTaxPlusApiClient.cs`, o serviço que altera a NF informada à mão
- Create: `SiagroB1.Application/Services/FiscalCoverage/FiscalKeyVerificationService.cs`, `SiagroB1.Web/Actions/FiscalCoverage/FiscalCoverageVerifyKeyController.cs`
- Test: `Sap/TaxPlusApiClientTests.cs`, `FiscalCoverage/FiscalKeyVerificationServiceTests.cs`

**Interfaces — Produces:**

```csharp
Task<TaxPlusDocument?> ITaxPlusApiClient.GetDocumentByKeyAsync(string accessKey, CancellationToken ct = default);
  // GET consultar?chave={chave}&modelo=55; documentosFiscais vazio = null
public enum FiscalKeyVerification { Verified, NotFound, NotAuthorized, NoKey }
Task<FiscalKeyVerification> FiscalKeyVerificationService.VerifyAsync(Guid invoiceKey, CancellationToken ct);
Task FiscalKeyVerificationService.VerifyPendingAsync(CancellationToken ct); // no máximo 20 por rodada, as mais recentes
// action FiscalCoverageVerifyKey(Key)
```

Candidatos: documento com vínculo `Pending`, `SapDraftEntry` nulo e `ChaveNFe` de 44 dígitos. Grava `FiscalKeyVerifiedAt` só se `StatusId == 4` **e** a chave devolvida é igual à pedida; o interceptor ativa o vínculo.

- [ ] **Step 1: Testes que falham**

```csharp
GetDocumentByKey_calls_consultar_with_the_key
GetDocumentByKey_returns_null_for_an_empty_list
Authorized_key_activates_the_link
Key_of_another_status_or_not_found_keeps_it_pending
Answer_with_a_different_key_is_ignored
Api_down_does_not_break_the_sync_round      // TaxPlusApiException transitória: log e próxima rodada
Changing_the_informed_key_clears_the_verification
Without_the_TaxPlus_addon_the_action_refuses // "A conferência da chave exige o add-on TaxPlus."
```

- [ ] **Step 2:** rodar `~TaxPlusApiClientTests|~FiscalKeyVerification`. Esperado: FAIL.
- [ ] **Step 3:** implementar.
- [ ] **Step 4:** rodar a suíte (PASS) e commitar.

---

### Task 8: Emitir NF pela carga planejada

**Files:**
- Modify: `SiagroB1.Domain/Enums/ShipmentLoadStatus.cs` (`AdvanceInvoiced = 11`), `ShipmentLoad.cs`, `ShipmentLoadsRecalculateInvoicedService.cs`, `ShipmentLoadsBillingGuardService.cs`, `ShipmentBillingCreateSalesInvoiceService.cs`
- Modify (listas de situação): `ShipmentLoadsUpdateService.cs:58-68`, `ShipmentLoadTransshipmentRules.cs:74`, `ShipmentLoadDischargeRules.cs:95`, `ShipmentLoadsRefuseService.cs` (`Validate`), `ShippingTransactionsChangeReleaseService.cs:236`, `ShipmentLoadsCompleteService.cs:45`, `ShipmentLoadsDeleteService.cs:39`, `Domain/Entities/ShipmentLoadChangeLogFields.cs:74-84`, `Reports/Helpers/LogisticsReportText.cs`, `Reports/Services/DashboardService.cs`
- Create: `SiagroB1.Application/Services/ShipmentLoads/{ShipmentLoadAdvanceBilling,ShipmentLoadShippedShare}.cs`, `SiagroB1.Web/Functions/ShipmentLoads/ShipmentLoadsGetAdvanceReleasesController.cs`
- Test: `ShipmentLoads/ShipmentLoadAdvanceBillingTests.cs`, `ShipmentLoads/ShipmentLoadShippedShareTests.cs`, `ShipmentLoadResolveStatusTests.cs`

**Interfaces — Produces:**

```csharp
// EnsureCanBillAsync ganha: Guid? salesShipmentReleaseKey = null. Devolve se a emissão é antecipada.
Task<bool> EnsureCanBillAsync(Guid shipmentLoadKey, decimal quantity, string? truckingCompanyCode,
    bool allowExcess = false, Guid? salesShipmentReleaseKey = null);

ResolveStatus(..., bool hasAdvanceInvoice = false);
  // total ≤ tolerância, faturado > tolerância e nota antecipada viva → AdvanceInvoiced

public static class ShipmentLoadAdvanceBilling {
    Task<bool> HasLiveAsync(AppDbContext context, Guid loadKey);
    Task<decimal> RemainingForReleaseAsync(AppDbContext context, Guid loadKey, Guid releaseKey); }
    // planejado − NFs normais vivas da carga naquela liberação

public static class ShipmentLoadShippedShare {
    // expedido que cabe a cada NF normal viva; vazio sem romaneio
    Task<IReadOnlyDictionary<Guid, decimal>> CalculateAsync(AppDbContext context, Guid loadKey); }

// function ShipmentLoadsGetAdvanceReleases(Key): mesmo DTO de SalesShipmentReleasesGetAvailable,
// só as liberações planejadas com quantidade; AvailableQuantity = RemainingForRelease
```

`ShipmentLoadShippedShare`:
- Base de cada nota = quantidade menos as devoluções confirmadas dela.
- Fundo = `TotalQuantity − ReturnedToWarehouse − Transshipped − TransitLoss`.
- Fundo ≥ soma das bases: cada nota leva a própria base. Senão, `Split` proporcional.

`InvoiceExcessQuantity`, gravado pelo recálculo da carga: com nota antecipada viva e `TotalQuantity > 0`, `max(0, −saldo)`; nos demais casos, 0. Com excesso, `AvailableQuantity` devolve 0.

Pesos do documento antecipado: bruto e líquido recebem a quantidade faturada (a planejada); observações, esboço no SAP e transmissão seguem o caminho atual.

- [ ] **Step 1: Testes que falham**

```csharp
Planned_load_bills_in_advance                   // 40.000 planejados: documento IsAdvanceBilling, contrato e liberação
                                                // baixados, carga AdvanceInvoiced, vínculo Pending
Refusals (Theory):
  chave desligada              → a mensagem de hoje ("ainda está apenas planejada")
  sem placa ou motorista       → "Informe placa e motorista na carga {Code} antes de emitir a NF."
  sem transportadora           → a mensagem de hoje
  liberação não planejada      → "A liberação escolhida não está em Contratos Planejados da carga {Code}."
  planejada sem quantidade     → "Informe a quantidade planejada da liberação antes de emitir a NF."
  40.001 de 40.000             → "Quantidade a faturar (40.001,000) maior que o planejado disponível (40.000,000)."
Second_advance_note_for_the_rest_is_accepted    // 25.000 + 15.000; mais 1 recusa
Advance_note_weights_are_the_billed_quantity    // sem romaneio: bruto = líquido = 40.000
Two_simultaneous_advance_notes_cannot_exceed_the_planned   // Review Focus 4: dois contextos, a segunda falha
                                                           // pela RowVersion e não deixa documento
Load_with_a_shipment_uses_the_physical_balance  // mesmo com a chave ligada
Cancelling_the_advance_note_returns_the_load_to_Planned
AdvanceInvoiced_locks_truck_item_and_date
AdvanceInvoiced_refuses_refusal_transshipment_ticket_and_delivery_check // "A carga {Code} ainda não foi expedida."
Cancel_or_delete_load_requires_cancelling_the_note
Share_is_proportional_with_rest_on_the_largest  // 38.000 em 30.000 e 10.000 → 28.500 e 9.500
Share_never_exceeds_the_note                    // 45.000 expedidos, NF de 40.000 → 40.000
Share_ignores_a_fully_returned_note             // Review Focus 2: devolvida e refaturada; a nova leva 40.000
Share_after_a_refusal_to_the_warehouse          // 20.000 + 20.000, expedido 38.000: 19.000 e, depois, 19.000
```

A conferência também é recusada: `SalesInvoicesItemsUpdateService` com carga `AdvanceInvoiced`.

- [ ] **Step 2:** rodar `~ShipmentLoadAdvanceBilling|~ShippedShare|~ResolveStatus`. Esperado: FAIL.
- [ ] **Step 3:** implementar. Procurar `ShipmentLoadStatus.` em Application, Reports e Web e decidir caso a caso; no texto, "Faturada antecipada".
- [ ] **Step 4:** rodar `SiagroB1.Application.Tests` (PASS, inclusive os testes de faturamento existentes) e commitar.

---

### Task 9: Expedir, vincular e desvincular com NF antecipada

**Files:**
- Modify: `ShipmentLoadsAttachTransactionsService.cs:48,154`, `ShipmentLoadsShipService.cs`, `ShipmentLoadsDetachTransactionsService.cs`, `ShipmentLoadsCompositionGuardService.cs`
- Test: `ShipmentLoads/ShipmentLoadAdvanceShippingTests.cs`

**Interfaces:**
- Consumes: `ShipmentLoadAdvanceBilling.HasLiveAsync`, `InvoiceExcessQuantity`.
- Produces: `ShipmentLoadAdvanceBilling.AcceptsShipments(ShipmentLoad load, bool hasLiveAdvance) : bool`. Verdadeiro em `AdvanceInvoiced`, ou em `Invoiced`/`Discharged` com excesso > 0,001 e nota antecipada viva. `EnsureCanDetachAsync(ShipmentLoad load, decimal remainingShipped)` na guarda de composição, usada só pela desvinculação; cancelar e excluir carga seguem em `EnsureCanChangeCompositionAsync`.

- [ ] **Step 1: Testes que falham**

```csharp
Shipping_less_leaves_excess        // NF 40.000, romaneio 38.000: Invoiced, excesso 2.000, AvailableQuantity 0
Shipping_more_leaves_balance       // 45.000: PartiallyInvoiced, saldo 5.000, nova NF de 5.000 aceita e não antecipada
Two_shipments_of_20000_enter       // após o primeiro, excesso 20.000; após o segundo, 0
Third_shipment_is_refused          // a mensagem de hoje
Load_billed_after_shipping_still_refuses_new_shipments   // sem nota antecipada: regra atual
Ship_from_the_load_screen_works_when_AdvanceInvoiced     // ShipmentLoadsShipService
Detaching_all_returns_to_AdvanceInvoiced_and_the_shipment_to_Confirmed
Detach_must_cover_the_non_advance_notes
  // 40.000 antecipada + 5.000 normal, romaneios 40.000 + 5.000: tirar o de 40.000 passa; tirar os dois recusa
Cancelling_the_note_after_shipping_reopens_the_load      // Open, saldo 38.000, vínculos estornados
```

- [ ] **Step 2:** rodar `~ShipmentLoadAdvanceShippingTests`. Esperado: FAIL.
- [ ] **Step 3:** implementar.
- [ ] **Step 4:** rodar a suíte (PASS) e commitar.

---

### Task 10: Recusa e quebra da compra pelo expedido

**Files:**
- Modify: `ShipmentLoads/ShipmentLoadRefusalRules.cs:37`, `SalesInvoices/SalesInvoicesItemsUpdateService.cs:94-100`, e o estorno da recusa, se refizer a conta
- Test: `ShipmentLoads/ShipmentLoadAdvanceRefusalTests.cs`, `SalesInvoices/SalesInvoicesItemsUpdateAdvanceTests.cs`

**Interfaces — Consumes:** `ShipmentLoadShippedShare.CalculateAsync`, lido **antes** de gravar a devolução.

`PhysicalQuantityAsync`: em carga com nota antecipada viva, cada documento totalmente devolvido troca a quantidade da NF pelo expedido que cabe a ele; o parcial fica com o informado. Nas outras cargas, o código atual. Base do `PrepareAsync`: em carga com nota antecipada, `min(Quantity − returnedAtDelivery, expedido da NF)`, dividido entre as linhas da NF pela quantidade.

- [ ] **Step 1: Testes que falham**

```csharp
Full_refusal_returns_what_was_shipped       // NF 40.000, expedido 38.000: armazém +38.000; devolução fiscal 40.000;
                                            // carga Returned, excesso 0
Full_refusal_of_both_notes_never_exceeds_the_shipped  // 19.000 + 19.000
Partial_refusal_moves_only_the_informed     // 10.000
Transshipment_and_transit_loss_follow_the_same_rule
Reversing_the_refusal_restores_the_load     // Invoiced, excesso 2.000
Load_without_advance_note_is_unchanged
Purchase_loss_uses_the_shipped_quantity     // conferido 37.900: quebra na compra de 100, não 2.100
Purchase_loss_without_advance_note_is_unchanged
Closed_delivery_still_takes_2100_from_the_contract   // o Real continua 37.900
```

- [ ] **Step 2:** rodar `~ShipmentLoadAdvanceRefusal|~ItemsUpdateAdvance`. Esperado: FAIL.
- [ ] **Step 3:** implementar.
- [ ] **Step 4:** rodar a suíte (PASS) e commitar.

---

### Task 11: Cancelamento: dependentes, aviso e nota morta no SAP

**Files:**
- Modify: `SalesInvoices/SalesInvoicesCancelService.cs:388` (`EnsureBusinessRulesAsync`), `SAP/SapInvoiceSyncService.cs` (`FollowIssuedCancellationAsync`, `FollowSapCancellationAsync`, `FollowCreditMemoCancellationAsync`), `ShipmentBillingCreateSalesInvoiceService.cs`, `ShipmentLoadsBillingGuardService.cs`
- Create: `Services/FiscalCoverage/NfeCancellationWarningService.cs`, `Services/ShipmentLoads/ShipmentLoadsDismissFiscalAlertService.cs` e os respectivos controllers
- Test: `SalesInvoices/SalesInvoiceCancelDependentsTests.cs`, `FiscalCoverage/NfeCancellationWarningServiceTests.cs`, `Sap/SapInvoiceSyncCoverageTests.cs`

**Interfaces — Produces:**

```csharp
public class NfeCancellationWarningDto { DateTime? AuthorizedAt; int? HoursSinceAuthorization; int DeadlineHours;
    bool PastDeadline; bool LoadShipped; bool LoadDischarged; string Text; List<string> Dependents; }
Task<NfeCancellationWarningDto> NfeCancellationWarningService.GetAsync(Guid invoiceKey);
  // prazo da filial; nulo, o da empresa. function SalesInvoicesGetCancellationWarning(Key)
Task ShipmentLoadsDismissFiscalAlertService.ExecuteAsync(Guid loadKey, string userName); // action, com log na carga
```

Decisões:
- Nota cancelada no SAP com recusa de negócio no Siagro: além da pendência atual, grava `SapNoteCancelledAt` no mesmo escopo do `MarkCancelPendingAsync`. **Só** nos três caminhos de nota cancelada, nunca nas pendências de esboço. A NF-e cancelada com a nota viva no SAP não grava.
- Nos dois desfechos, a carga recebe `FiscalAlert`. A próxima NF emitida na carga o limpa.
- Enquanto houver documento vivo com `SapNoteCancelledAt` na carga, `EnsureCanBillAsync` recusa: "A NF {n} foi cancelada no SAP, mas o documento {x} ainda não pôde ser cancelado: {motivo}. Resolva antes de emitir outra."

- [ ] **Step 1: Testes que falham**

```csharp
Live_return_blocks_and_is_listed
  // "A NF 198300 tem documentos dependentes. Cancele antes: devolução 000123 (Confirmada), devolução 000124 (Pendente)."
Cancelled_return_does_not_block
Warning_uses_the_branch_deadline_then_the_company // filial 2 h, empresa 24 h
Warning_past_deadline_and_load_shipped            // autorizada há 30 h, com romaneio
Warning_never_blocks                              // com PastDeadline, o cancelamento segue
Note_cancelled_in_sap_reverses_links_and_reopens_the_load
  // alerta: "A NF 198300 foi cancelada no SAP. Os vínculos foram estornados e a carga foi reaberta."
Note_cancelled_in_sap_with_settled_title
  // documento Confirmed + pendência + SapNoteCancelledAt; vínculos Reversed; nova NF recusada
Resolving_the_pendency_later_cancels_and_releases_the_load
Only_the_nfe_cancelled_in_the_addon_stays_a_pendency  // vínculo continua Active
Cancelling_by_Siagro_reverses_links               // via SapSalesInvoiceCancelService
Dismissing_clears_the_alert_and_logs
```

- [ ] **Step 2:** rodar `~CancelDependents|~NfeCancellationWarning|~SyncCoverage`. Esperado: FAIL.
- [ ] **Step 3:** implementar; ajustar os testes que esperam o texto antigo "Documento de saída possui retorno.".
- [ ] **Step 4:** rodar a suíte (PASS) e commitar.

---

### Task 12: Consulta na hora ao SAP e à SEFAZ

**Files:**
- Create: `SiagroB1.Application/Interfaces/IFiscalDocumentLiveCheck.cs`, `Services/FiscalCoverage/SapFiscalDocumentLiveCheck.cs`
- Modify: `SapInvoiceSyncService.cs`, `ShipmentBillingCreateSalesInvoiceService.cs`, `SapSalesInvoiceCancelService.cs`, `SalesContractsCloseService.cs`, `SalesInvoicesItemsController.cs`, `Program.cs` (ramo SAPB1)
- Test: `FiscalCoverage/FiscalDocumentLiveCheckTests.cs`

**Interfaces — Produces:**

```csharp
public record LiveCheckResult(bool Available, IReadOnlyList<string> CancelledNotes);
public interface IFiscalDocumentLiveCheck {
    Task<LiveCheckResult> CheckAsync(IReadOnlyCollection<Guid> invoiceKeys, bool recentOnly, CancellationToken ct = default);
    Task EnsureAsync(IReadOnlyCollection<Guid> invoiceKeys, bool recentOnly, CancellationToken ct = default); }
Task SapInvoiceSyncService.RefreshManyAsync(IReadOnlyCollection<Guid> invoiceKeys, bool applyWindow, CancellationToken ct);
```

`RefreshManyAsync` usa a mesma trava e o mesmo `ReadSapAsync([...], applyWindow)` de `RefreshOneAsync`: com a janela, todas as notas no SAP e só as autorizadas há até 7 dias no TaxPlus. Documentos sem `SapDocEntry` ficam de fora.

`EnsureAsync` lança:
- sem resposta: "Não foi possível conferir as notas no SAP e na SEFAZ agora. Tente novamente em instantes.";
- cancelada: a mensagem da Tarefa 11.

Nos serviços o parâmetro é opcional (`IFiscalDocumentLiveCheck? liveCheck = null`) e só age com a cobertura ligada. A chamada vem **antes** de rastrear entidade ou abrir transação; na conferência, no controller, antes de carregar a linha do PATCH.

| Ponto | Notas | Sem resposta |
|---|---|---|
| Faturar a carga | vivas da carga | recusa |
| Cancelar | a própria | recusa |
| Encerrar contrato | vivas com alocação no contrato, `recentOnly` | recusa |
| Encerrar a conferência que conclui a carga | vivas da carga | segue e grava em `FiscalAlert`: "Não foi possível conferir no SAP e na SEFAZ se as notas da carga continuam válidas." |

- [ ] **Step 1: Testes que falham**

```csharp
Billing_with_sap_down_leaves_nothing_behind      // Review Focus 3: sem documento, esboço, alocação ou log; carga igual
Billing_finds_the_previous_note_cancelled_and_stops  // cancelamento aplicado e carga reaberta; documento novo não criado
Busy_sync_is_treated_as_unavailable
Cancel_with_addon_down_is_refused
Closing_the_contract_asks_the_addon_only_for_recent_notes  // 10 notas, 2 recentes: 10 no SAP, 2 no add-on
Closing_the_last_delivery_with_sap_down_proceeds_with_alert
Closing_a_delivery_that_does_not_complete_the_load_does_not_query
Coverage_off_or_standalone_never_queries
```

- [ ] **Step 2:** rodar `~FiscalDocumentLiveCheckTests`. Esperado: FAIL.
- [ ] **Step 3:** implementar.
- [ ] **Step 4:** rodar a suíte (PASS) e commitar.

---

### Task 13: Frontend: configuração, filial e situação nova

**Files:**
- Modify: `webapp/view/sapIntegrationSettings/Main.view.xml`, `controller/sapIntegrationSettings/Main.controller.ts`, `helpers/SapIntegrationSettingsHelpers.ts`, `view/branchs/fragments/Form.fragment.xml`, `controller/branchs/Add.controller.ts`, `model/formatter.ts`, `controller/shipmentLoads/{Main,Panel}.controller.ts`, `view/shipmentLoads/Panel.view.xml`, `helpers/TransshipmentHelpers.ts`
- Test: `test/unit/helpers/SapIntegrationSettingsHelpers.qunit.ts`, o QUnit do formatter

**Interfaces — Produces:** `SapIntegrationSettings` com os 8 campos da Tarefa 1; `validateCoverageSettings(settings): string` ("" = válido), com as mensagens do servidor.

Seção "Cobertura fiscal" com os campos da tabela do §10. Na filial, "Prazo de cancelamento da NF-e (horas)", visível só em SAPB1. `AdvanceInvoiced` = "Faturada antecipada", estado `Information`, em filtros e painel.

- [ ] **Step 1:** `yarn install` no worktree (nunca junction de `node_modules`).
- [ ] **Step 2: Testes que falham:** normalização PascalCase e camelCase dos campos novos, com padrões; `validateCoverageSettings` nos três casos de recusa; texto e estado de `AdvanceInvoiced`.
- [ ] **Step 3:** implementar com `f:Form` + `ColumnLayout`.
- [ ] **Step 4:** `yarn ts-typecheck` e `yarn lint` sem erro; QUnit sem falha nova. Falha antiga conhecida: `PaymentReleaseExportHelpers`, 908/909.
- [ ] **Step 5:** commit.

---

### Task 14: Frontend: carga

**Files:**
- Create: `webapp/helpers/FiscalCoverageHelpers.ts`, `webapp/view/shipmentLoads/fragments/ShipmentLoadFiscalCoverage.fragment.xml`
- Modify: `view/shipmentLoads/Detail.view.xml` (botões, cabeçalho, linhas 582-650), `controller/shipmentLoads/Detail.controller.ts`, `view/shipmentLoads/Main.view.xml`, `controller/shipmentLoads/Main.controller.ts`, `fragments/LoadsFilterbar.fragment.xml`, `helpers/ShipmentBillingDialog.ts`, `model/ServerRoutes.ts`
- Test: `test/unit/helpers/FiscalCoverageHelpers.qunit.ts`

**Interfaces — Produces:**

```ts
export type FiscalCoverageSummary = { /* espelho do DTO da Tarefa 5 */ };
export function normalizeCoverage(raw: unknown): FiscalCoverageSummary;
export function canBillLoad(load: { LoadType: string; Status: string; AvailableQuantity: number }, advanceBilling: boolean): boolean;
export function balanceExplanation(s: FiscalCoverageSummary): string;   // "NF acima do expedido: 2.000 kg. Quebra: 100 kg."
export function unassessedText(s: FiscalCoverageSummary): string;       // "Sem apuração: 7 NFs, 7.000 kg, R$ 14.000,00"
export function assessmentText(value: string): string;                  // "Sem apuração" | "Provisória" | "Definitiva"
```

Decisões:
- A seção lê a function para um JSONModel `coverage`, ao abrir e depois de cada ação; visível com `Enabled`. Quadro e tabela do §9; a NF é link para o documento.
- Com a cobertura ligada, a subseção "Divergências" sai; desligada, a tela é a de hoje.
- "Faturar" em `Planned`/`AdvanceInvoiced` com a emissão antecipada ligada abre o diálogo com `ShipmentLoadsGetAdvanceReleases`; o volume sugerido é o restante da liberação escolhida.
- "Expedir" e "Vincular romaneio" também em `AdvanceInvoiced`, ou com excesso > 0.
- `FiscalAlert` em `MessageStrip` no topo, com "Dispensar".
- Lista: coluna "NF acima do expedido" e filtro `InvoiceExcessQuantity gt 0` no servidor, visíveis só com a cobertura ligada.

- [ ] **Step 1: Testes que falham:** `canBillLoad` (Planned com e sem a chave, AdvanceInvoiced, Open com e sem saldo, Removal); `balanceExplanation` com o exemplo do desenho, só quebra, só excesso e saldo zero (""); `unassessedText` com 0 (""), 1 ("1 NF") e 7; normalização dos dois formatos.
- [ ] **Step 2:** implementar.
- [ ] **Step 3:** `yarn ts-typecheck`, `yarn lint` e QUnit. Esperado: sem erro novo.
- [ ] **Step 4:** commit.

---

### Task 15: Frontend: contrato, documento e aviso de cancelamento

**Files:**
- Create: `webapp/view/salesContracts/fragments/SalesContractFiscalCoverage.fragment.xml`, `webapp/view/salesInvoices/fragments/{SalesInvoiceFiscalCoverage,CoverageLinkDialog,CoverageReverseDialog}.fragment.xml`
- Modify: `Detail.view.xml` e `Detail.controller.ts` de `salesContracts` e `salesInvoices`, `dialogs/NfeCancelDialog.ts`, `helpers/FiscalCoverageHelpers.ts`, `model/ServerRoutes.ts`
- Test: `test/unit/helpers/FiscalCoverageHelpers.qunit.ts`

**Interfaces — Produces:** `cancellationWarningLines(w: NfeCancellationWarning): string[]`; `openNfeCancelDialog(owner, texts?, warnings?: string[])`.

Decisões:
- Contrato: Real, Fiscal, Saldo, linha "Sem apuração" e entregas; avisos "sem preço em R$" e "Entregas anteriores a dd/mm/aaaa não entram".
- Documento: vínculos vigentes e estornados, saldo em kg e R$, "Estornar vínculo", "Vincular saldo" e "Conferir chave" (nota pendente sem esboço). As duas primeiras só aparecem com a permissão.
- O aviso de cancelamento aparece nos caminhos com justificativa e no simples; se a consulta do aviso falhar, o diálogo abre sem ele. Dependentes desabilitam o botão.

- [ ] **Step 1: Testes que falham:** `cancellationWarningLines`: "NF autorizada há 30 horas. O prazo regular é de 24 horas e já passou.", "A mercadoria já saiu." ou "A mercadoria já foi descarregada.", texto configurado, dependentes listados; sem autorização, só o texto.
- [ ] **Step 2:** implementar.
- [ ] **Step 3:** `yarn ts-typecheck`, `yarn lint` e QUnit. Esperado: sem erro novo.
- [ ] **Step 4:** commit.

---

### Task 16: Verificação ponta a ponta

**Files:**
- Create: `docs/superpowers/verification/2026-12-16-gac-1226-fiscal-coverage.md`

- [ ] **Step 1:** `SiagroB1.Application.Tests` e `SiagroB1.Fiscal.Tests` completos. Esperado: 0 falhas; mínimos 10.992 e 456 aprovados.
- [ ] **Step 2:** aplicar as migrations numa cópia do banco local e subir a stack em SAPB1 com SAP e TaxPlus de mentira locais. Encerrar só os processos próprios, pelo PID.
- [ ] **Step 3: Concorrência em SQL Server real**, com requisições simultâneas: dois "Vincular saldo" de 30.000 na mesma linha de 40.000 (um passa, outro recusa); duas NFs antecipadas de 40.000 na mesma liberação (idem); "Vincular saldo" contra o cancelamento (nenhum vínculo vigente em nota morta).
- [ ] **Step 4: No navegador**, com captura de cada passo: ligar a cobertura; emitir pela carga planejada; expedir 38.000; ver excesso, marca e filtro na lista; ticket; conferir 37.900; conferir o quadro do §9 nos três detalhes; mover a entrega e desfazer; estornar e refazer um vínculo; cancelar pelo Siagro; cancelar no SAP de mentira e ver o alerta; recusa total com sobra (38.000 ao armazém).
- [ ] **Step 5:** com a chave desligada e em STANDALONE, conferir que carga, contrato, documento e filial estão iguais às da `main`.
- [ ] **Step 6:** medir a lista de cargas com o filtro e a function do contrato na cópia do banco, e registrar os tempos.
- [ ] **Step 7:** registrar resultados e pendências no arquivo e commitar. A base `SBO_YOKOTOBI_YJ_TST` só com autorização do usuário; merge, push, versão e deploy são decisão dele.
