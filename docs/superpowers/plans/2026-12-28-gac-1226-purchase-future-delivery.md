# GAC-1226 — Entrega futura na compra (projeto 3, parte B) — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** O Documento de Entrada distingue NF mãe e remessa de entrega futura: a mãe cobre o contrato e gera o título firme, as remessas cobrem as entregas e consomem o saldo da mãe, e o SAP recebe a marca e a referência.

**Architecture:** Papel no documento (`PurchaseInvoice.FutureDeliveryRole`) e ponteiro remessa → mãe nos campos de origem que já existem. Os vínculos da mãe são `FiscalCoverageLink` só de contrato com `Kind = FutureDeliveryInvoice`, o que os separa das somas de "coberto". O saldo mãe × remessas é calculado a partir dos documentos de remessa confirmados; nada é gravado.

**Tech Stack:** .NET 10, EF Core (SQL Server), ASP.NET Core OData, B1SLayer, xUnit + EF InMemory; OpenUI5 1.141 + TypeScript, QUnit.

**Spec:** `docs/superpowers/specs/2026-12-28-gac-1226-purchase-future-delivery-design.md` (sobre `2026-12-24-gac-1226-fiscal-coverage-purchase-design.md`, já implementado).

## Global Constraints

- Só `Erp=SAPB1` com a cobertura fiscal de compra ligada (`PurchaseCoverageSettings.TryReadAsync` não nulo). **STANDALONE não muda de comportamento**; com a chave desligada, papel e mãe não são oferecidos nem validados, e documentos existentes (`None`) seguem como hoje.
- Identificadores em inglês; textos ao usuário em pt-BR, **exatamente** como escritos neste plano.
- Não pode ser mãe nem remessa: `InvoiceType != Normal`, nota de custódia (`CustodyRole`), `TaxDocumentKind != Nfe`, e NF de produtor cuja nota fica no Siagro (`SapRuralProducerNoteRule.StaysInSiagroAsync`).
- CFOP do XML do fornecedor: mãe = 5922, 6922; remessa = 5116, 5117, 6116, 6117. CFOP no SAP: mãe pela marca `isIns = 'Y'`; remessa = `isIns = 'N'` e 1116, 1117, 2116, 2117. Constantes em um só lugar.
- Somas de "coberto" de entregas/contrato/caixa contam só `Kind = Invoice`. `FutureDeliveryInvoice` nunca entra nelas.
- Tolerâncias do saldo da mãe: 0,001 kg e R$ 0,01.
- Permissão das ações novas: `FISCAL_COVERAGE_MANAGE` (`FiscalCoverageSummaryService.CanManageAsync`).
- Travas: ações que mudam papel/mãe/encerramento em documento existente usam `FiscalCoverageManualGuard.LockAsync` pela chave do Documento de Entrada (não reentrante; ver como `PurchaseCoverageCreateLinkService` trava).
- Nenhuma gravação no SAP fora do rascunho de lançamento. Nenhum acesso a SAP real, add-on real, produção, SEFAZ. Bancos de trabalho: só cópias locais; `dotnet ef database update` só com `--connection` explícito; nunca o profile `db-migration`.
- Cada serviço novo é registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (os só-SAP em `AddSapServices`, com o equivalente opcional/nulo que o padrão do repositório usa para o STANDALONE subir).
- Nenhum método C# dentro de LINQ ligado a SQL; consulta nova ganha teste de tradução no padrão de `PurchaseCoverageSummarySqlTranslationTests`.
- Commits: convenção do `CLAUDE.md` de cada repositório, `Refs: GAC-1226`, `DB:` quando houver migration; branch `feature/gac-1226-purchase-future-delivery` nos dois repositórios; `git add` de todo arquivo novo; nunca push nem merge.
- TDD: teste que falha primeiro. Um build/suíte por vez. Suíte de partida: backend 12.871; frontend 1.190 de 1.191 (falha antiga de `PaymentReleaseExportHelpers`).

## Review Focus

1. Mãe e remessa contadas duas vezes: qualquer consulta de compra que some vínculos sem o filtro de `Kind` (relatórios e SQL cru inclusive). Esperado: totais do contrato iguais com e sem a mãe vinculada.
2. Dois títulos firmes: remessa com romaneio gerando firme por um dos cinco gatilhos (`CreateLink`, `Distribute`, `Activation`, `Conversion`, conciliação). Esperado: nenhum firme de documento `Remittance`, em qualquer gatilho.
3. Documento existente (`None`) com vínculo só de contrato: continua contando como hoje e não gera firme.
4. Mãe cancelada ou estornada com remessas vivas; remessa cujo ponteiro aponta documento que deixou de ser mãe.
5. `ReferencedKeys` do XML: a busca da mãe não pode alterar o que `LinkStorageRemittancesAsync` faz hoje (inclusive a troca de produto).

---

### Task 1: Modelo e migration

**Files:**
- Create: `SiagroB1.Domain/Enums/PurchaseFutureDeliveryRole.cs`
- Modify: `SiagroB1.Domain/Entities/PurchaseInvoice.cs`, `SiagroB1.Domain/Enums/FiscalCoverageEnums.cs`, `SiagroB1.Domain/Entities/SapIntegrationSettings.cs`, `SiagroB1.Domain/Entities/ReceivedDfe.cs`, `SiagroB1.Infra/Context/AppDbContext.cs`, `SiagroB1.Web/ODataConfig/ODataConfigurations.cs`
- Create: migration `AddPurchaseFutureDelivery` (AppDbContext) e, se `SapIntegrationSettings` morar no `CommonDbContext`, a migration correspondente lá
- Test: `SiagroB1.Application.Tests/PurchaseFutureDelivery/PurchaseFutureDeliveryModelTests.cs`

**Interfaces — Produces:**
- `enum PurchaseFutureDeliveryRole { None = 0, Mother = 1, Remittance = 2 }`
- `PurchaseInvoice`: `FutureDeliveryRole` (não nulo, padrão `None`), `FutureDeliveryClosedAt` (`DateTime?`), `FutureDeliveryClosedBy` (`string?`, 100), `FutureDeliveryClosedReason` (`string?`, 500)
- `FiscalCoverageKind.FutureDeliveryInvoice = 5`
- `SapIntegrationSettings`: `FutureDeliveryMotherUsageCode` (`int?`), `FutureDeliveryRemittanceUsageCode` (`int?`)
- `ReceivedDfe.FutureDeliveryRole` (`PurchaseFutureDeliveryRole`, padrão `None`)

- [ ] **Step 1:** Testes: os campos novos existem no modelo EF com os padrões acima; o `CHECK` `CK_FISCAL_COVERAGE_LINKS_Side` aceita um vínculo `Side = Purchase`, `Kind = FutureDeliveryInvoice`, sem romaneio; o EDM expõe `FutureDeliveryRole` em `PurchaseInvoices` e em `SapReceivedDfes` como enum (teste no padrão dos testes de EDM existentes).
- [ ] **Step 2:** Rodar, ver falhar.
- [ ] **Step 3:** Implementar. Conferir os `CHECK` e índices filtrados de `FISCAL_COVERAGE_LINKS` em `AppDbContext`: se algum enumera valores de `Kind`, incluir o novo; o índice único da compra (`Side = 1 AND Status <> 2 AND Origin = 0`) continua valendo para a mãe. Campos novos de `PurchaseInvoice` são só-servidor para o cliente OData quando o padrão do repositório tiver essa lista (como `SapAdopted`): os três `FutureDeliveryClosed*`; `FutureDeliveryRole` é gravável.
- [ ] **Step 4:** Gerar a migration; `dotnet ef migrations has-pending-model-changes` limpo nos dois contextos; `Down` remove só o que `Up` criou.
- [ ] **Step 5:** Testes verdes; commit `feat(invoice): papel de entrega futura no documento de entrada` com `DB: AddPurchaseFutureDelivery`.

### Task 2: Regras do papel e da mãe

**Files:**
- Create: `SiagroB1.Application/Services/PurchaseFutureDelivery/PurchaseFutureDeliveryRules.cs`
- Modify: `PurchaseInvoicesCreateService`, `PurchaseInvoicesUpdateService`, `PurchaseInvoicesConfirmService`, `PurchaseInvoicesReverseConfirmService`, o serviço de cancelamento do Documento de Entrada, e os guardas de linha que já validam origem (`PurchaseInvoiceLineGuard`)
- Test: `SiagroB1.Application.Tests/PurchaseFutureDelivery/PurchaseFutureDeliveryRulesTests.cs`, e casos novos nas classes de teste dos serviços tocados

**Interfaces — Produces:**
- `static class PurchaseFutureDeliveryCfops { IsMotherXml(string?), IsRemittanceXml(string?), IsRemittanceSap(string?) }`
- `PurchaseFutureDeliveryRules.SuggestFromXml(IEnumerable<string?> lineCfops) : PurchaseFutureDeliveryRole` — todas as linhas de um grupo → esse papel; misturado ou vazio → `None`
- `PurchaseFutureDeliveryRules.SuggestFromSap(bool isReserve, IEnumerable<string?> lineCfops) : PurchaseFutureDeliveryRole`
- `Task EnsureRoleAllowedAsync(PurchaseInvoice invoice)`, `Task EnsureMotherAsync(PurchaseInvoice remittance)` (valida e preenche `PurchaseInvoiceItemOriginKey` de cada linha), `Task EnsureNoLiveRemittancesAsync(Guid motherKey)`

Regras e textos (spec 6.2):
- Papel ≠ `None` em documento que não pode: "Este documento não pode ser NF mãe nem remessa de entrega futura." Produtor com contranota: "Entrega futura ainda não está disponível para NF de produtor rural com contranota."
- `Mother` com `PurchaseInvoiceOriginKey` preenchido, ou `None` herdando ponteiro de remessa: o ponteiro é limpo ao gravar quando o papel não é `Remittance` e o tipo é `Normal` (não tocar nos usos de devolução).
- Confirmar `Remittance` sem mãe: "Informe a NF mãe desta remessa antes de confirmar."
- Mãe inválida (papel ≠ `Mother`, cancelada, não Confirmada, ou outro emitente — comparar CNPJ/CPF só dígitos e alfanumérico como `NfeText.AlphaNumeric`): "A NF mãe informada não é uma NF mãe confirmada deste fornecedor."
- Linha sem produto correspondente na mãe: "O produto {0} não consta na NF mãe nº {1}." Havendo mais de uma linha do produto na mãe, escolher a de maior saldo a remeter (usar o cálculo da Task 6 quando existir; nesta tarefa, a primeira por `LineNum` com teste marcando o ponto de troca).
- Documento Confirmado: `FutureDeliveryRole` e `PurchaseInvoiceOriginKey` não mudam por PATCH: "Estorne a confirmação para alterar a entrega futura deste documento."
- Cancelar ou estornar a confirmação de mãe com remessa não cancelada: "Esta NF mãe tem remessas vinculadas (nº {0}). Cancele ou desvincule as remessas antes." (lista de até 5 números, depois "…").
- Devolução (`InvoiceType == Return`) cuja origem tem papel `Mother` ou `Remittance`: "Devolução de NF de entrega futura ainda não está disponível."
- O acompanhamento de cancelamento **no SAP** (`SapPurchaseInvoiceSyncService.FollowCancellationAsync`) não passa por `EnsureNoLiveRemittancesAsync`: a mãe cancela e as remessas ficam.

- [ ] **Step 1:** Testes para cada regra acima, incluindo: chave de compra desligada e STANDALONE não validam nada; documento `None` existente com `PurchaseInvoiceOriginKey` de devolução fica intacto.
- [ ] **Step 2:** Ver falhar. **Step 3:** Implementar. **Step 4:** Classes afetadas verdes.
- [ ] **Step 5:** Commit `feat(invoice): regras da NF mãe e da remessa de entrega futura`.

### Task 3: Sugestão pelo XML

**Files:**
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesImportXmlService.cs`, o DTO `PurchaseInvoiceDraftDto` (e o de item, para o CFOP)
- Test: classe de testes existente do import + casos novos

**Interfaces — Produces:** `PurchaseInvoiceDraftDto` ganha `FutureDeliveryRole`, `FutureDeliveryMotherKey` (`Guid?`), `FutureDeliveryMotherNumber` (`string?`); o item ganha `Cfop`.

- [ ] **Step 1:** Testes: XML todo 5922 → `Mother`; todo 5117 com `refNFe` de um Documento de Entrada `Mother` não cancelado da mesma filial → `Remittance` + mãe; `refNFe` que não acha mãe → `Remittance` sem mãe; CFOP misturado → `None`; produtor com contranota → `None`; chave desligada/STANDALONE → `None` e sem consulta; o resultado de `LinkStorageRemittancesAsync` para um XML de remessa de armazenagem é idêntico ao de antes (teste de caracterização escrito **antes** de mexer).
- [ ] **Step 2–4:** Falhar, implementar, verde.
- [ ] **Step 5:** Commit `feat(invoice): XML do fornecedor sugere NF mãe ou remessa`.

### Task 4: Regras de cobertura da mãe e da remessa

**Files:**
- Modify: `PurchaseCoverageLinkRules.cs`, `PurchaseCoverageCreateLinkService.cs`, `PurchaseCoverageDistributeService.cs`, `PurchaseCoveragePlanService.cs`/`PurchaseCoveragePlanTransfer.cs`, `FiscalCoverage/FiscalCoverageReverseLinkService.cs`, `PurchaseFiscalReconciliations/PurchaseFiscalReconciliationService.cs`, `PurchaseCoverageConversionService.cs`
- Test: `PurchaseCoverageLinkRulesTests`, `PurchaseCoverageCreateLinkServiceTests`, `PurchaseCoverageDistributeServiceTests`, `PurchaseCoverageReverseTests` + `PurchaseFutureDelivery/PurchaseFutureDeliveryCoverageTests.cs`

Regras e textos (spec 7.1, 7.2, 10.2):
- Documento `Mother`: vínculo com romaneio, distribuição e gravação pela conciliação recusados: "NF mãe de entrega futura cobre o contrato; as entregas são cobertas pelas remessas." Vínculo criado nasce com `Kind = FutureDeliveryInvoice` (em todos os criadores que possam alcançar um documento `Mother`).
- Documento `Remittance` sem mãe (adotado): "Informe a NF mãe desta remessa antes de vincular."
- Documento `Remittance`: o contrato do vínculo precisa de vínculo `Pending` ou `Active` de `Kind = FutureDeliveryInvoice` em linha da mãe: "A NF mãe nº {0} não cobre o contrato {1}."
- Estornar à mão vínculo `FutureDeliveryInvoice` havendo vínculo não estornado de remessa daquela mãe no mesmo contrato: "Estorne antes os vínculos das remessas desta NF mãe no contrato {0}." (o estorno automático por cancelamento/estorno de confirmação não é barrado — a Task 2 já barra a origem.)
- Sem teto pelo saldo da mãe.

- [ ] **Step 1:** Testes por regra + `None` inalterado (vínculo só de contrato de documento comum continua `Kind = Invoice`).
- [ ] **Step 2–4:** Falhar, implementar, verde.
- [ ] **Step 5:** Commit `feat(invoice): cobertura fiscal da NF mãe e da remessa`.

### Task 5: Somas de cobertura ignoram o vínculo da mãe

**Files:**
- Modify: toda consulta de compra que soma ou lista vínculos como cobertura de entrega/contrato/caixa. Ponto de partida (conferir cada uma e procurar outras com `grep -rn "FiscalCoverageSide.Purchase\|PurchaseInvoiceItemKey"` e SQL cru com `FISCAL_COVERAGE_LINKS`, inclusive `SiagroB1.Reports` e `.frx`): `PurchaseCoverageSummaryService` (`ForContractAsync`, `ForInvoiceAsync`), `ReceivedDfeCoverageSituationCalculator`, `PurchaseContractsGetAllocationsByContractService`, `SiagroB1.Infra/Queries/PurchaseFiscalReconciliationQuery.cs`, `SiagroB1.Infra/FiscalCoverage/PurchaseCoverageRules.cs`, `PurchaseCoverageLinkRules.UsedAsync`
- Test: `PurchaseCoverageSummaryServiceTests`, `PurchaseCoverageSummarySqlTranslationTests`, `ReceivedDfeCoverageSituationCalculatorTests` + casos novos

Decisão por consulta:
- **Teto da linha** (`UsedAsync` e equivalentes): conta **todos** os vínculos vivos da linha, de qualquer `Kind` (o teto é da linha da NF).
- **Coberto/saldo de entregas e de contrato, `ContractOnlyQuantity`, situação da caixa de documento `None`/`Remittance`:** só `Kind = Invoice`.
- **Listas de vínculos do documento** (`ForInvoiceAsync.Links`): mostram todos, com o `Kind` no DTO.
- Guardas de exclusão e travas de edição (`PurchaseCoverageDeleteGuard`, interceptor): contam todos.

- [ ] **Step 1:** Para cada consulta de soma, teste: contrato com mãe vinculada (100 t, `FutureDeliveryInvoice`) e remessas vinculadas (60 t) → coberto = 60 t, e os mesmos números de antes quando a mãe não existe.
- [ ] **Step 2–4:** Falhar, implementar, verde. Relatar no relatório da tarefa a lista completa de consultas inspecionadas e a decisão de cada uma.
- [ ] **Step 5:** Commit `fix(invoice): cobertura das entregas não soma o vínculo da NF mãe`.

### Task 6: Saldo e situação da NF mãe

**Files:**
- Create: `SiagroB1.Application/Services/PurchaseFutureDelivery/PurchaseFutureDeliveryBalanceService.cs`, `SiagroB1.Domain/Dtos/PurchaseFutureDeliveryDtos.cs`
- Modify: `PurchaseCoverageSummaryService` (bloco no contrato e no documento), `ReceivedDfeCoverageSituationCalculator` (régua da mãe), `PurchaseFutureDeliveryRules.EnsureMotherAsync` (linha de maior saldo), `SiagroB1.Web/Actions/PurchaseCoverage/PurchaseCoverageActionsController.cs`, `ODataConfigurations.cs`
- Test: `PurchaseFutureDelivery/PurchaseFutureDeliveryBalanceServiceTests.cs` (+ tradução SQL)

**Interfaces — Produces:**
- `enum PurchaseFutureDeliverySituation { NoRemittance, InProgress, Complete, PendingComplement, PendingReturn }`
- `record PurchaseFutureDeliveryLineBalance(Guid ItemKey, string ItemCode, decimal InvoicedKg, decimal InvoicedAmount, decimal RemittedKg, decimal RemittedAmount, decimal BalanceKg, decimal BalanceAmount)`
- `record PurchaseFutureDeliveryRemittance(Guid Key, string? Number, DateTime? IssueDate, InvoiceStatus Status, decimal Kg, decimal Amount)`
- `record PurchaseFutureDeliveryBalance(Guid MotherKey, string? MotherNumber, PurchaseFutureDeliverySituation Situation, bool ClosedManually, DateTime? ClosedAt, string? ClosedBy, string? ClosedReason, IReadOnlyList<…LineBalance> Lines, IReadOnlyList<…Remittance> Remittances)`
- `Task<PurchaseFutureDeliveryBalance> ForMotherAsync(Guid motherKey)`; `Task<IReadOnlyList<PurchaseFutureDeliveryBalance>> ForContractAsync(Guid contractKey)` (mães com vínculo vivo `FutureDeliveryInvoice` no contrato); `Task<IReadOnlyDictionary<Guid, …LineBalance>> LinesAsync(IReadOnlyCollection<Guid> motherKeys)` (em lote, sem N+1)
- OData: função `PurchaseInvoicesFutureDeliveryBalance(Key)`; `PurchaseCoverageInvoiceDto` e `PurchaseCoverageContractDto` ganham `FutureDelivery` (o balance / a lista)

Regras (spec 8): remetido = linhas (por `PurchaseInvoiceItemOriginKey`) de documentos `Remittance` **Confirmados** e não cancelados; kg pela conversão de unidade que a cobertura já usa; R$ = `Total` da linha. Situação pela pior linha, na ordem: `PendingComplement` (remetido > faturado além da tolerância em kg **ou** R$) → `Complete` (|saldo| dentro das duas tolerâncias) → `NoRemittance` → `PendingReturn` (falta e [todos os contratos com vínculo vivo da mãe estão `Finished`/encerrados, **ou** `FutureDeliveryClosedAt` preenchido]) → `InProgress`. Mãe sem nenhum vínculo de contrato e não encerrada à mão: `InProgress`/`NoRemittance`. Caixa: mãe → `Complete` só com situação `Complete`, `None` sem remessa, senão `Partial`.

- [ ] **Step 1:** Testes dos critérios de aceite do spec (100 t/60 t aberto → `InProgress`; encerrado → `PendingReturn` com 40 t; 105 t → `PendingComplement` de 5 t; kg fechado e R$ aberto; remessa Pendente ou cancelada não conta; encerrada à mão; contrato reaberto volta a `InProgress`), o lote sem N+1 e a tradução SQL.
- [ ] **Step 2–4:** Falhar, implementar, verde.
- [ ] **Step 5:** Commit `feat(invoice): saldo da NF mãe pelas remessas`.

### Task 7: Título firme

**Files:**
- Modify: `SiagroB1.Application/Services/Financials/FinancialDocumentsFirmSyncService.cs` (`EnqueueCoverageSyncAsync`), `SiagroB1.Infra/Queries/PurchaseFirmPayableRules.cs` se o valor precisar
- Test: `Financials/FinancialDocumentsFirmCoverageSyncTests.cs`

Regras (spec 9): vínculo `Active` de `Kind = FutureDeliveryInvoice` gera firme **sem** romaneio (mesma fórmula: `kg × (total − Funrural) ÷ kg da linha`; origem `PurchaseFiscalReconciliation`, `OriginKey` = vínculo, contrato do vínculo). Vínculo cuja linha pertence a documento `Remittance` nunca gera firme e cancela firme solto. `None` só de contrato continua sem firme.

- [ ] **Step 1:** Testes: os três casos, por **cada** gatilho (`CreateLink`, `Distribute`, `Activation`, `Conversion`, conciliação) para a remessa; estorno do vínculo da mãe cancela o firme; mãe cancelada cancela.
- [ ] **Step 2–4:** Falhar, implementar, verde (rodar também `FinancialDocumentsFirmSyncTests`).
- [ ] **Step 5:** Commit `feat(financial): firme a pagar nasce da NF mãe e não da remessa`.

### Task 8: Ações "Marcar como NF mãe", "Encerrar/Reabrir remessas", "Informar NF mãe"

**Files:**
- Create: `PurchaseFutureDelivery/PurchaseFutureDeliveryMarkMotherService.cs`, `…CloseRemittancesService.cs`, `…SetMotherService.cs`
- Modify: `PurchaseCoverageActionsController.cs`, `ODataConfigurations.cs`, `ServiceCollectionExtensions.cs`
- Test: uma classe por serviço em `SiagroB1.Application.Tests/PurchaseFutureDelivery/`

**Interfaces — Produces (ações OData ligadas a `PurchaseInvoices(Key)`):**
- `PurchaseInvoicesMarkAsFutureDeliveryMother` — documento Confirmado, papel `None`, permitido pela Task 2. Com vínculo vivo com romaneio: "Estorne os vínculos com entregas antes de marcar como NF mãe." Muda o papel, passa os vínculos vivos só de contrato para `Kind = FutureDeliveryInvoice` e dispara `EnqueueCoverageSyncAsync` de cada um (fora da transação, como os outros gatilhos). Não grava no SAP.
- `PurchaseInvoicesCloseFutureDeliveryRemittances(Reason)` — só `Mother` Confirmada; motivo obrigatório ("Informe o motivo."); já encerrada: "As remessas desta NF mãe já estão encerradas." `PurchaseInvoicesReopenFutureDeliveryRemittances` limpa os três campos.
- `PurchaseInvoicesSetFutureDeliveryMother(MotherKey)` — só documento `Remittance` **Confirmado e `SapAdopted`** sem mãe; valida com `EnsureMotherAsync`; só preenche ponteiros.
- Todas: 403 sem `FISCAL_COVERAGE_MANAGE`; chave desligada → `FiscalCoverageManualGuard.DisabledMessage`; trava do documento.

- [ ] **Step 1–4:** Testes (caminho feliz, cada recusa, permissão, trava ocupada), falhar, implementar, verde.
- [ ] **Step 5:** Commit `feat(invoice): ações do fiscal na entrega futura de compra`.

### Task 9: Lançar no SAP

**Files:**
- Modify: `SiagroB1.Domain/Dtos/Sap/SapDraftRequest.cs`, `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceDraftBuilder.cs`, `SapPurchaseInvoicePostingRules.cs`, `SapPurchaseInvoicePostService.cs`
- Test: `Sap/SapPurchaseInvoiceDraftBuilderTests.cs`, `SapPurchaseInvoicePostingRulesTests.cs`, `SapPurchaseInvoicePostServiceTests.cs`

Antes de escrever: consultar a documentação da Service Layer pelo context7 (propriedade de reserva em `Documents` e a coleção de referências; o repositório já serializa `DocumentReferences` em `SapSalesComplementDraftBuilder`) e seguir o que ela disser; o que continuar incerto vai para o relatório.

Regras (spec 10.1): `Mother` → o rascunho leva `ReserveInvoice = "tYES"` (campo novo opcional em `SapDraftRequest`, omitido do JSON quando nulo). `Remittance` → `DocumentReferences = [ (mãe.SapDocEntry, "rot_PurchaseInvoice", mesmo LinkRefTyp do complemento da venda) ]`. Mãe sem `SapDocEntry`: "Lance a NF mãe no SAP antes da remessa." (nas regras de lançamento, antes de qualquer chamada). `None` e `adoptOnly`: corpo idêntico ao de hoje (teste de caracterização do JSON).

- [ ] **Step 1–4:** Testes, falhar, implementar, verde.
- [ ] **Step 5:** Commit `feat(sap): nota de entrada leva a marca de entrega futura e a referência da NF mãe`.

### Task 10: Adotar do SAP e caixa

**Files:**
- Modify: `SiagroB1.Domain/Entities/SAP/SapPurchaseInvoice.cs` (+ `isIns`), `SiagroB1.Infra/Context/SapErpDbContext.cs`, `SapPurchaseInvoiceReader.cs`, `SAP/ReceivedDocuments/ReceivedDfeAdoptService.cs`, `SapReceivedDocumentSyncService.cs` (papel na caixa), o SAP de mentira dos testes
- Create: `SiagroB1.Domain/Entities/SAP/SapPurchaseInvoiceReference.cs` (PCH21: `DocEntry`, `LineNum`, `RefDocEntr`, `RefObjType`, `AccessKey`, `RefAccKey`)
- Test: `Sap/ReceivedDocuments/ReceivedDfeAdoptServiceTests.cs`, testes do leitor, `SapReceivedDocumentSyncServiceTests`

**Interfaces — Produces:** `SapAdoptableNote` ganha `IsReserve` (bool), `ReferencedDocEntry` (`int?`), `ReferencedAccessKey` (`string?`); `SapAdoptableLine` ganha `Cfop`.

Regras (spec 6.1, 10.2): papel por `SuggestFromSap`. Mãe da remessa: referência com `RefObjType == "18"` → Documento de Entrada não cancelado com esse `SapDocEntry` e papel `Mother`; senão pela chave de acesso da referência (mesma filial); senão sem mãe, com o aviso do documento (`SetPending` do padrão de avisos existente): "Remessa sem NF mãe no Siagro. Dê entrada na NF mãe e vincule." A adoção **não** recusa por falta de mãe (o `ConfirmAdoptedAsync` pula a regra "remessa sem mãe não confirma"). Mais de uma referência do tipo 18: usa a primeira por `LineNum` que resolver. Produtor com contranota continua no caminho de hoje (bloqueado antes). Caixa: `ReceivedDfe.FutureDeliveryRole` é preenchido na cópia por `PurchaseFutureDeliveryCfops` sobre o `Cfop` da linha da caixa (CFOP de saída do fornecedor) e sobrescrito pelo papel do documento quando a linha é ligada a uma entrada.

- [ ] **Step 1–4:** Testes (mãe por `isIns`; remessa com referência resolvida por DocEntry, por chave, não resolvida; sem referência; `None`; leitura de `PCH21` em uma consulta por nota, sem N+1; papel na caixa), falhar, implementar, verde.
- [ ] **Step 5:** Commit `feat(sap): adoção reconhece NF mãe e remessa lançadas pelo fiscal`.

### Task 11: Configuração (utilizações padrão)

**Files:**
- Modify: `SAP/SapIntegrationSettingsService.cs` e seus DTOs/ação; `INF/FiscalCoverage/PurchaseCoverageSettings.cs` (expor os dois códigos)
- Test: testes existentes do serviço de configuração

Regras: os dois códigos são opcionais, gravados junto com a cobertura de compra, sem validação contra `OUSG` além de "inteiro positivo ou nulo". O backend não aplica o pré-preenchimento; só o expõe na leitura de opções que o formulário já faz (a mesma rota que hoje devolve as opções da cobertura de compra ao frontend).

- [ ] **Step 1–4:** Testes, falhar, implementar, verde. **Step 5:** Commit `feat(sap): utilizações padrão da entrega futura na Integração SAP`.
- [ ] **Step 6:** Suíte completa do backend; `has-pending-model-changes` limpo.

### Task 12 (frontend): formulário e Integração SAP

**Repo:** `siagro-b1-frontend` (worktree próprio, branch `feature/gac-1226-purchase-future-delivery`, `yarn install --frozen-lockfile` próprio).

**Files:**
- Modify: `webapp/view/purchaseInvoices/fragments/Form.fragment.xml`, `controller/purchaseInvoices/BaseController.ts`, `Add.controller.ts`, `helpers/PurchaseInvoiceDraftHelpers.ts`, a tela da Integração SAP (view + controller)
- Create: `webapp/helpers/PurchaseFutureDeliveryHelpers.ts`, `webapp/test/unit/helpers/PurchaseFutureDeliveryHelpers.qunit.ts`

Comportamento: com a cobertura de compra ligada (a mesma leitura de opções que a seção "Cobertura fiscal" já usa), o formulário mostra "Entrega futura" (`Select`: Não / NF mãe / Remessa) e, para Remessa, "NF mãe" (value help sobre `PurchaseInvoices` com `FutureDeliveryRole eq Mother`, mesmo `CardCode`... filtrar por emitente como o value help de origem de devolução faz, `InvoiceStatus` Confirmado; colunas número, série, emissão, total). `applyImportedXml` aplica papel e mãe sugeridos. Ao definir o papel, linhas **sem** utilização recebem a utilização padrão do papel (se configurada); linhas com utilização não são tocadas. Documento Confirmado: campos só leitura. Integração SAP: dois campos "Utilização da NF mãe de compra" e "Utilização da remessa de compra" (value help de utilização existente), no bloco da cobertura de compra. Atenção às regras do repositório: `selectedKey` de `Select` com itens estáticos; nada de `<` cru em expression binding; propriedade lida por handler precisa estar em binding visível ou `$select` (late property → 404).

- [ ] **Step 1:** QUnit dos helpers (rótulo do papel, pré-preenchimento de utilização, aplicação do rascunho). **Step 2–4:** falhar, implementar, `yarn ts-typecheck`, `yarn lint`, unitários.
- [ ] **Step 5:** Commit `feat(invoice): entrega futura no formulário do documento de entrada`.

### Task 13 (frontend): detalhe, cobertura, contrato e caixa

**Files:**
- Modify: `view/purchaseInvoices/Detail.view.xml`, `controller/purchaseInvoices/Detail.controller.ts`, `view/purchaseInvoices/fragments/PurchaseInvoiceFiscalCoverage.fragment.xml`, `PurchaseCoverageLinkDialog.fragment.xml`, `helpers/PurchaseCoverageHelpers.ts`, `view/purchaseContracts/fragments/PurchaseContractFiscalCoverage.fragment.xml`, `controller/purchaseContracts/Detail.controller.ts`, `view/sapReceivedDfes/Main.view.xml`, `controller/sapReceivedDfes/Main.controller.ts`, `helpers/SapReceivedDfeHelpers.ts`
- Create: `view/purchaseInvoices/fragments/PurchaseInvoiceFutureDelivery.fragment.xml`, testes QUnit dos helpers novos

Comportamento (spec 11):
- **Mãe:** bloco "Entrega futura": faturado, remetido, a remeter (kg e R$), situação ("Sem remessa", "Em andamento", "Concluída", "Pendente de complemento", "Pendente de devolução"; as duas pendências em estado de aviso/erro), lista de remessas com link, e "Encerrar remessas" (diálogo com motivo) / "Reabrir remessas".
- **Remessa:** link "NF mãe nº …" e "Saldo da NF mãe"; adotada sem mãe: botão "Informar NF mãe" (mesmo value help da Task 12).
- **`None` Confirmado:** "Marcar como NF mãe", com confirmação "Marcar este documento como NF mãe de entrega futura ? Os vínculos com o contrato passam a gerar o título a pagar."
- **Cobertura fiscal:** na mãe o diálogo de vínculo só oferece "só o contrato" e "Distribuir nas entregas" some; na remessa o seletor de contrato lista só contratos cobertos pela mãe (filtrar pelo que `FutureDelivery` do DTO da mãe/links informar; o backend é quem recusa).
- **Contrato de compra:** tabela "Entrega futura" (NF mãe, faturado, remetido, a remeter, situação), visível só quando a lista não é vazia.
- **Caixa:** coluna "Entrega futura" e filtro (multi) por papel; a coluna entra no `$select` e na exportação.
- Botões das ações só com `canManage`; erros do backend em `MessageBox.error`; guarda contra duplo clique como nas ações de cobertura existentes.

- [ ] **Step 1–4:** QUnit dos helpers, falhar, implementar, typecheck, lint, unitários.
- [ ] **Step 5:** Commit `feat(invoice): saldo da NF mãe e ações de entrega futura nas telas`.

### Task 14: Verificação

Documento: `docs/superpowers/verification/2026-12-28-gac-1226-purchase-future-delivery.md` (backend).

- [ ] **14a — SQL Server local** (cópias locais novas com sufixo `_GAC1226FD`, SAP de mentira): migrations sobem/descem; consultas novas traduzem e usam índice (plano das somas da Task 5 e do saldo da Task 6 com volume: ≥ 5 mil mães, ≥ 30 mil remessas); JSON do rascunho da mãe e da remessa; firme por cada gatilho; concorrência (duas remessas confirmando contra a mesma mãe; "Marcar como NF mãe" contra criação de vínculo).
- [ ] **14b — Navegador com SAP de mentira:** mãe pelo XML → vínculo com contrato → firme; remessas → entregas cobertas, saldo da mãe, concluída; remessa a maior → pendente de complemento; contrato encerrado com falta → pendente de devolução; "Encerrar/Reabrir remessas"; "Marcar como NF mãe" em documento antigo; adoção de mãe e de remessa (com e sem referência) e "Informar NF mãe"; recusas da Task 2 e da Task 4; caixa com coluna e filtro; chave desligada e STANDALONE iguais a hoje.
- [ ] **14c — SAP de teste real, só com autorização do usuário dada na hora:** lançar uma mãe e uma remessa pela aplicação na `SBO_YOKOTOBI_YJ_TST` e conferir `OPCH.isIns = 'Y'` e a linha de `PCH21`. Sem autorização: registrar como não verificado, com os nomes de campo da Service Layer marcados como não provados.
- [ ] Commit do documento a cada etapa.

## Pontos para o usuário conferir

1. Remessa adotada sem mãe nasce Confirmada com aviso e não recebe vínculo até a mãe ser informada.
2. O saldo da mãe conta a remessa Confirmada, com ou sem vínculo de entrega.
3. "Marcar como NF mãe" não tem desfazer além de estornar a confirmação.
4. Utilização × papel não é validada pelo Siagro.
5. A marca de entrega futura e a referência no SAP só ficam provadas com a conferência 14c.
