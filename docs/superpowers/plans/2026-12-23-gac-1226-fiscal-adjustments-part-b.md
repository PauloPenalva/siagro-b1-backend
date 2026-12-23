# GAC-1226 Ajustes fiscais de venda, parte B (devolução do cliente, rateio com sinais mistos, ajuste contábil) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** registrar no Siagro, em SAPB1, a devolução emitida pelo cliente (lançando a nota de crédito externa no SAP), ratear essa devolução com linhas a mais e a menos, e encerrar divergência definitiva de entrega por ajuste contábil, sem NF.

**Architecture:** a devolução do cliente é um `SalesInvoice` `FiscalReturn` com `TaxDocumentIssuedByThirdParty = true`, criado, confirmado e rateado numa transação, com a nota de crédito externa do SAP por último (`SapSalesReturnTaxDocumentService`, sem esboço baseado prévio). O rateio dela é o de `FiscalAdjustmentLinksService` com valores assinados e teto pela soma com sinal. O ajuste contábil é um `FiscalCoverageLink` `AccountingAdjustment` sem linha de documento, que entra no resumo numa soma própria (Saldo = Real − Fiscal − Ajustes). Nenhuma migration: as colunas e o tipo já vieram na parte A.

**Tech Stack:** .NET 10, EF Core + SQL Server, OData, B1SLayer; OpenUI5 + TypeScript; xUnit (EF InMemory) e QUnit.

**Spec:** `docs/superpowers/specs/2026-12-21-gac-1226-fiscal-adjustments-design.md` (§1 "Duas partes", §5.1–5.4, §6, §7, §8, §9, §11; citado como "§"). Plano modelo: `docs/superpowers/plans/2026-12-22-gac-1226-fiscal-adjustments-part-a.md`. Lições da parte A: `docs/superpowers/verification/2026-12-22-gac-1226-fiscal-adjustments-part-a.md` (conferência real e decisões do usuário de 23/12).

## Global Constraints

- Só `Erp=SAPB1`. STANDALONE não muda [usuário]: suíte atual verde, nenhuma tela nem botão novo lá.
- Tudo atrás da chave `FiscalAdjustmentsEnabled` (que exige a cobertura ligada) e da permissão `FISCAL_ADJUSTMENT_MANAGE` ou ADMIN (`FiscalCoverageSummaryService.CanManageAdjustmentsAsync`). A chave só barra **criar** (devolução do cliente, ajuste contábil); ratear, estornar e o resumo seguem com ela desligada (§9). Sem permissão nova, sem item de menu novo.
- Nenhuma migration nova (conferido: `FiscalCoverageLink.SalesInvoiceItemKey` já é `Guid?`, `AdjustmentReason` NVARCHAR(500), `AccountingReference` NVARCHAR(100) e `FiscalCoverageKind.AccountingAdjustment = 4` vieram em `20261222150439_AddFiscalAdjustments`). Se uma tarefa achar migration inevitável, parar e levar ao controlador.
- Complemento e devolução fiscal própria da parte A ficam **byte a byte**: rateio de sinal único, teto em módulo, mensagens. Cada tarefa que toca código compartilhado nomeia o teste de regressão da parte A que tem de seguir verde.
- Documento só fiscal nunca grava em `SALES_CONTRACTS_ALLOCATIONS` nem muda saldo de contrato, liberação, romaneio, carga ou `ReturnedQuantity` (§2). Vínculo nunca é apagado nem editado: só `Pending → Active → Reversed`. Criar, estornar ou mover vínculo não mexe em título (§7).
- Arredondamento meio para o par (`MidpointRounding.ToEven`): kg 3 casas, R$ 2, preço 6 (o `PriceDec` do SAP real). Tolerância de kg `FiscalCoverageRules.QuantityTolerance` (0,001); R$ sem tolerância.
- Kg pelo `PurchaseFiscalReconciliationRules.KgFactor(unidade, complemento do produto)`; sem fator, `FiscalCoverageRules.MissingKgFactorMessage`.
- `IsFiscalOnly()`/`IsReturnDocument()` (e qualquer método C#) não entram em LINQ que vai ao SQL: comparar `InvoiceType` com os valores do enum. EF InMemory esconde LINQ não traduzível e ignora trava e transação: toda consulta nova ou alterada sobre `FISCAL_COVERAGE_LINKS` ou `SALES_INVOICES` entra na lista da Tarefa 15 para rodar em SQL Server.
- Serviço novo registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs`. Ação ou propriedade OData nova entra no EDM (`SiagroB1.Web/ODataConfig/ODataConfigurations.cs`) e em `SiagroB1.Application.Tests/FiscalCoverage/FiscalCoverageEdmTests.cs`. Kg e R$ trafegam como `double` e são convertidos por `FiscalCoverageActionParameters` (`Decimal`, `OptionalDecimal`, `Allocations`); string OData é anulável; `ODataActionParameters` pode vir nulo.
- Identificadores em inglês; texto ao usuário em pt-BR, exatamente como escrito neste plano. Recusa de negócio: `DefaultException`; sem permissão: `ForbiddenException` com "Você não tem permissão para ajustes fiscais."
- Backend em `worktrees/gac-1226-fiscal-adjustments/backend`, frontend em `worktrees/gac-1226-fiscal-adjustments/frontend`, branch `feature/gac-1226-fiscal-adjustments-part-b` nos dois (conferir com `git branch --show-current` antes de cada commit). `git add` de todo arquivo novo logo ao criá-lo. Commit só com pathspec explícito.
- Commit: `tipo(escopo): descrição em pt-BR`, corpo com o porquê, `Refs: GAC-1226`, `Co-Authored-By:` do modelo que fez o trabalho (o usuário aceitou "Opus 5.5" e "Fable 5.2" em 23/12). Sem `DB:` (sem migration). **Nunca push nem merge.**
- Frontend: textos pt-BR fixos nas views e nos .ts (estas telas não usam `{i18n>}`); sem `<` em expression binding; sem getter em controller; decimais digitados por `parseBrNumber`. Cada tarefa de frontend termina com `yarn ts-typecheck`, `yarn lint` e o QUnit, e todo `*.qunit.ts` novo é importado em `webapp/test/unit/unitTests.qunit.ts`. A falha antiga do QUnit `PaymentReleaseExportHelpers` é conhecida.
- Gravar na `SBO_YOKOTOBI_YJ_TST` só com autorização do usuário dada na hora. Não consultar o TaxPlus por período. `dotnet ef database update` só com `--connection` explícito para cópia local.

Rodar testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`. Toda tarefa de backend termina com `SiagroB1.Application.Tests` inteiro verde.

## Decisões (de onde vêm)

Marcação: **[usuário]** decidido pelo usuário; **[desenho]** escrito no desenho; **[plano]** escolha deste plano, a corrigir na revisão.

- Devolução do cliente = `FiscalReturn` com `TaxDocumentIssuedByThirdParty = true`, registrada na tela avulsa pela ação "Registrar devolução do cliente" [usuário, desenho §5.1/§9].
- NF citada opcional [desenho]. Com ela, produto, unidade e utilização vêm da linha citada; a NF citada passa pelas regras de NF citada do **complemento** da parte A (`Normal`, viva, `SapDocEntry`), não pelas da devolução fiscal própria (que exige `SapDraftEntry`): a nota externa não tem base [plano; custo se errado: uma NF lançada direto no SAP, sem esboço do Siagro, poderia ser citada]. Teto = linha citada − devoluções vivas dela, com a trava de linha da parte A [usuário].
- Sem NF citada: o operador escolhe produto e utilização; a quantidade é em **KG** [plano; custo: produto vendido em outra unidade exige digitar em kg e o SAP recebe a quantidade em kg]. Sem teto [usuário].
- Chave conferida só na estrutura, com as mesmas checagens do "Informar Nota Fiscal", extraídas para um ponto só (`CustomerTaxDocumentChecks.EnsureAsync`) e guarda de chave **global** (saídas e entradas), não a de número+série por filial [usuário]. Sem TaxPlus (o `GetDocumentByKeyAsync` só serve documento emitido pela empresa) — **pergunta em aberto ao usuário**; trocar por conferência no TaxPlus depois mexe só em `EnsureAsync`.
- Data de emissão entre a data da NF citada (ou o início da cobertura, sem NF citada) e hoje em Brasília [usuário]. `InvoiceDate` = hoje; `TaxDocumentIssueDate` = data do cliente [usuário].
- Valor = o da NF do cliente; preço = valor ÷ quantidade com 6 casas e a mesma recusa "fecha pelos dois arredondamentos" do complemento, promovida a helper comum [usuário].
- Texto fiscal opcional, sem texto padrão (a NF é do cliente; o esboço externo não leva `ClosingRemarks`) [plano].
- No SAP: nota de crédito externa (sequência −2, modelo, `U_ChaveAcesso`, linhas com preço, sem base) criada direto, sem esboço baseado a soltar, e efetivada na hora [usuário]. CFOP: nada exigido da utilização (`sapDecidesCfop`); a linha grava o `CFOPCode` que a resposta do esboço trouxer [usuário]. Sem conferência de total contra o documento, como no "Informar" de hoje [plano; custo: total do SAP diferente do digitado só aparece na conferência].
- Portão de emissão: `NfeIssuanceGate.IsActiveForDocumentAsync(filial, null, FiscalReturn, Nfe, isNfeReturn: true)`, como a parte A [plano; custo: filial fora da emissão pelo Siagro não registra devolução do cliente].
- Falha depois da nota de crédito efetivada e antes do commit: cancelar a nota de crédito no SAP (melhor esforço) e registrar em log com o DocEntry para ação manual; esboço não efetivado é apagado [plano; o caminho atual de "Informar" deixa a nota para adoção numa segunda tentativa, o que não existe para um documento desfeito].
- Situação do vínculo da devolução do cliente: `Active` ao registrar (`FiscalCoverageRules.StateOf` já trata) [usuário].
- Título: com NF citada, o da devolução fiscal da parte A (repartido pelo ledger da linha citada, compensação automática); sem NF citada, **um** título de devolução do documento, sem contrato, sem compensação, uma parcela vencendo na data do documento, por `FinancialDocumentsSalesNoContractService` [usuário].
- Cancelamento: não pelo Siagro; cancela-se a nota de crédito no SAP e a sincronização segue (`CancelForSapCancelledCreditMemoAsync`) [usuário]. O "Cancelar" do Siagro recusa com texto próprio (o atual "Remova a nota informada…" não vale em SAPB1) [plano].
- "Informar Nota Fiscal" segue recusando `FiscalReturn`, com o texto apontando para a ação nova [usuário].
- Sinais mistos só na devolução do cliente: soma com sinal dos vínculos vivos entre −linha e 0, kg e R$ independentes; a ratear = linha − |soma| [usuário, desenho §5.2]. Estorno manual que tiraria a soma desse intervalo é recusado [plano; custo: para desfazer um rateio misto o usuário estorna primeiro os vínculos do sinal que excede]. Estorno pelo sistema (entrega cancelada ou movida) não é recusado.
- Ajuste contábil: só em entrega com `DeliveryStatus == Closed` (apuração definitiva) e par entrega+contrato com saldo; kg e R$ com sinal, padrão = saldo do par, editáveis, não os dois zero; vários por par; motivo e referência obrigatórios; `Active` ao gravar; estornável com motivo pela permissão de ajustes [usuário, desenho §5.3]. Campos novos `AccountingAdjustmentQuantity/Amount` (não colidem com `AdjustmentQuantity/Amount` da parte A) [usuário].
- Entrega cancelada → ajuste contábil estornado com "Entrega cancelada"; entrega movida de contrato → estornado com "Entrega realocada", sem recriar [usuário/plano]. Entrega reaberta (sai de `Closed`) não estorna o ajuste [plano; custo: ajuste vigente em entrega sem apuração definitiva, visível no resumo].
- `ContractStatementReportService` (`SiagroB1.Reports/Services/ContractStatementReportService.cs:233-245`): **sem mudança**. A consulta filtra `i.SalesContractKey == key`, e linha de documento só fiscal tem contrato nulo: o sinal de `FiscalReturn` é inalcançável para a devolução própria e para a do cliente. Registrar no documento de verificação. `SalesReturnsReportService` segue listando só devolução física [usuário].

## Review Focus

1. **Vínculo sem linha de documento quebrando consulta em SQL Server real**: o primeiro ajuste contábil gravado faz a varredura (`FiscalCoverageSweepService`) projetar chave nula. Toda consulta sobre vínculos tem de tolerar `SalesInvoiceItemKey` nulo. (Tarefa 2; e a Tarefa 15 roda em cópia SQL Server)
2. **Devolução do cliente no teto da devolução física**: viva e citando a linha, desconta do que a recusa/devolução física ainda pode devolver; cancelada, não. (Tarefa 6)
3. **Soma com sinal estourando a NF**: duas linhas opostas fecham com a NF, mas estornar uma delas deixa a soma fora de [−linha, 0]; e um rateio só positivo não pode passar. (Tarefa 3)
4. **Nota de crédito ou esboço externo vivo no SAP depois do rollback**: recusa do rateio, falha no commit ou recusa do SAP não deixam documento no Siagro nem nota viva no SAP. (Tarefas 4 e 6)
5. **Título duplicado ou nunca desfeito**: confirmar duas vezes cria um título só; a nota de crédito cancelada no SAP cancela o título (sem NF citada) ou desfaz a compensação (com NF citada). (Tarefas 5 e 7)

---

### Task 1: Checagens comuns (chave do cliente, preço, NF citada)

Refatoração sem mudança de comportamento, mais o texto novo do "Informar". Nenhuma outra tarefa copia estas regras.

**Files:**
- Create: `SiagroB1.Application/Services/SalesInvoices/CustomerTaxDocumentChecks.cs`, `SiagroB1.Application/Services/FiscalCoverage/FiscalAdjustmentDocumentRules.cs`
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesReturnInformTaxDocumentService.cs` (L41-42 texto; L77-94 e L229-282 passam a chamar `CustomerTaxDocumentChecks`), `SiagroB1.Application/Services/FiscalCoverage/FiscalAdjustmentsCreateService.cs` (L190-205 repetidos, L238-265 NF citada e linha, L298-333 `Scaled`/`UnitPrice`, L364-375 teto, L408-409 `NoteNumber` passam ao helper), `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs`
- Test: `SiagroB1.Application.Tests/SalesInvoices/CustomerTaxDocumentChecksTests.cs`, `SiagroB1.Application.Tests/FiscalCoverage/FiscalAdjustmentDocumentRulesTests.cs`

**Interfaces (Produces):**
```csharp
// Services/SalesInvoices/CustomerTaxDocumentChecks.cs
public sealed record CustomerTaxDocument(string? CardCode, string? AccessKey, string? Number, string? Series,
    DateTime IssueDate, DateTime? EarliestIssueDate, string IssueDateMessage, Guid? IgnoreInvoiceKey);
public sealed record CheckedCustomerTaxDocument(string AccessKey, string Number /* "D9" */, string Series /* sem zeros à esquerda */);
public class CustomerTaxDocumentChecks(IUnitOfWork db, IBusinessPartnerService partners, TimeProvider? clock = null)
{
    // Ordem: chave (44 dígitos, dígito verificador, modelo 55) → número/série × chave → emitente = CNPJ do cliente
    // → data entre EarliestIssueDate e hoje (Brasília) → chave não usada em outra saída viva nem em entrada viva.
    public Task<CheckedCustomerTaxDocument> EnsureAsync(CustomerTaxDocument document);
}
// Services/FiscalCoverage/FiscalAdjustmentDocumentRules.cs
internal static class FiscalAdjustmentDocumentRules
{
    public static decimal Scaled(decimal value, int decimals, string message);
    public static decimal UnitPrice(decimal amount, decimal quantity);          // 6 casas, fecha pelos dois arredondamentos
    public static string NoteNumber(SalesInvoice invoice);
    public static void EnsureCitedNote(SalesInvoice origin, string number, bool requireSiagroIssued);
    public static SalesInvoiceItem OriginLine(SalesInvoice origin, Guid? originItemKey, string number);
    public static Task EnsureWithinOriginLineAsync(AppDbContext context, SalesInvoiceItem originLine, decimal quantity);
    public static Task EnsureNoRepeatedDeliveryAsync(AppDbContext context, IReadOnlyList<FiscalAdjustmentAllocation> allocations);
}
```
As constantes de mensagem ficam onde estão (`SalesReturnInformTaxDocumentService.*Message`, `FiscalAdjustmentsCreateService.*Message`); os helpers as referenciam. `SalesReturnInformTaxDocumentService` instancia `CustomerTaxDocumentChecks` internamente (construtor inalterado); a classe também é registrada (`AddScoped`) para a Tarefa 6.

- [ ] **Step 1: testes que falham**
  - `CustomerTaxDocumentChecksTests`, um por regra, com as mensagens atuais: "A chave de acesso deve ter 44 dígitos.", "Chave de acesso inválida: dígito verificador não confere.", "A chave de acesso não é de uma NF-e (modelo 55).", "O número e a série informados não conferem com a chave de acesso.", "A chave de acesso não é de uma nota emitida pelo cliente desta devolução.", a `IssueDateMessage` recebida quando a data é anterior a `EarliestIssueDate` ou posterior a hoje, "Esta chave de acesso já está em outro documento ({número})." para saída viva e para entrada viva; chave em documento cancelado passa; `IgnoreInvoiceKey` ignora o próprio documento; retorno normalizado (número "000001234", série "7" para "007"; pontos e espaços da chave colada descartados).
  - `FiscalAdjustmentDocumentRulesTests`: `UnitPrice(1000.00m, 30000m)` recusa com "O valor R$ 1.000,00 não fecha com a quantidade 30.000,000: com preço de 6 casas a nota sairia por R$ 999,99. Ajuste o valor ou emita um complemento só de valor."; `UnitPrice(1500.04m, 15000m)` recusa (meio centavo); `UnitPrice(900.00m, 10m)` → 90.000000m; `EnsureCitedNote(..., requireSiagroIssued: true)` sem `SapDraftEntry` recusa com o texto atual da devolução fiscal, com `false` passa.
- [ ] **Step 2: rodar e ver falhar** (classes inexistentes).
- [ ] **Step 3: implementar** movendo o código existente, sem mudar texto nem ordem. Novo texto de `SalesReturnInformTaxDocumentService.FiscalReturnMessage`: "A devolução fiscal própria sai pela nota do SAP; a devolução emitida pelo cliente se registra em Ajustes fiscais de venda → Registrar devolução do cliente." (vale também para `SapSalesReturnTaxDocumentService.EnsureState`, que usa a mesma constante).
- [ ] **Step 4: regressão**: `SalesReturnInformTaxDocumentServiceTests`, `FiscalAdjustmentsCreateServiceTests`, `SapSalesReturnTaxDocumentServiceTests` verdes sem alteração de asserção (só o teste que confere `FiscalReturnMessage` passa a esperar o texto novo). Suíte inteira verde.
- [ ] **Step 5: commit** (`refactor(invoice): extrai as checagens da nota do cliente e do preço do ajuste`).

### Task 2: Vínculo sem linha de documento em toda consulta

Antes de existir o primeiro ajuste contábil. Nenhum comportamento muda para vínculos com linha.

**Files:**
- Modify: `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageSweepService.cs:32-44`, `FiscalKeyVerificationService.cs:260-266` (`RoundKeysAsync`), e, onde o teste pedir: `FiscalAdjustmentsQueryService.cs:91,99,147-152`, `FiscalCoverageBackfillService.cs:101,109`, `FiscalCoverageSapAmountService.cs:147`, `FiscalCoverageReverseLinkService.cs:31-39`, `FiscalCoverageCreateLinkService.cs:66`, `NfeCancellationWarningService.cs:74-82`, `SiagroB1.Infra/FiscalCoverage/FiscalCoverageLinkSync.cs` (`LoadLinks` :552, `ReverseOtherNotesOfDeliveries` :161, `LoadDeliveryLinks` :570), `SiagroB1.Infra/FiscalCoverage/FiscalCoverageDeleteGuard.cs`
- Test: `SiagroB1.Application.Tests/FiscalCoverage/AccountingAdjustmentNullItemTests.cs`

**Interfaces:** nenhuma nova. Consome o cenário `FiscalCoverageSeed` (parte A).

- [ ] **Step 1: testes que falham ou provam.** Cenário: `FiscalCoverageSeed` com NF Normal confirmada e autorizada, entrega `Closed`, mais um vínculo gravado à mão `Kind = AccountingAdjustment`, `SalesInvoiceItemKey = null`, `Status = Active`, `Origin = Manual`, `AdjustmentReason = "Quebra aceita"`, `AccountingReference = "LC 4512"`, kg 500 e R$ 450,00. Um teste por ponto, cada um comparando com o mesmo cenário sem o vínculo:
  - `Sweep_ignores_accounting_adjustment`: `FiscalCoverageSweepService.ExecuteAsync` devolve o mesmo número e não lança.
  - `Key_verification_round_ignores_accounting_adjustment`.
  - `Adjustment_list_and_backfill_ignore_accounting_adjustment` (lista da parte A e backfill iguais).
  - `Sap_amount_candidates_ignore_accounting_adjustment`.
  - `Reverse_accounting_adjustment_locks_only_delivery_document` (estornar o vínculo funciona e grava motivo).
  - `Manual_link_ceiling_ignores_accounting_adjustment` (o "Vincular saldo" da NF segue com o mesmo disponível).
  - `Link_sync_on_invoice_save_ignores_accounting_adjustment` (gravar a NF de novo não estorna nem move o ajuste — o seguir entrega é da Tarefa 10).
  - `Delete_guard_ignores_accounting_adjustment`.
- [ ] **Step 2: rodar e ver falhar** (esperado: a varredura e a rodada de chave).
- [ ] **Step 3: implementar** com filtro explícito `l.SalesInvoiceItemKey != null` antes da navegação para o documento, em toda consulta que navega `l.SalesInvoiceItem`. Listar no relatório da tarefa cada consulta lida e a decisão (filtrado / seguro sem mudança) — essa lista vai para a Tarefa 15 rodar em SQL Server.
- [ ] **Step 4: suíte verde; commit** (`fix(invoice): consultas da cobertura toleram vínculo sem NF`).

### Task 3: Rateio com sinais mistos da devolução do cliente

**Files:**
- Modify: `SiagroB1.Infra/FiscalCoverage/FiscalCoverageRules.cs`, `SiagroB1.Application/Services/FiscalCoverage/FiscalAdjustmentLinksService.cs` (`AddAsync` :41-135, `Normalize` :138-159), `FiscalCoverageReverseLinkService.cs`, `SiagroB1.Domain/Dtos/FiscalAdjustmentDtos.cs` (comentário de `FiscalAdjustmentAllocation`)
- Test: `SiagroB1.Application.Tests/FiscalCoverage/CustomerReturnAllocationTests.cs`

**Interfaces (Produces):**
```csharp
// FiscalCoverageRules
public static bool IsCustomerReturn(SalesInvoice invoice);   // FiscalReturn && TaxDocumentIssuedByThirdParty (nunca em LINQ)
public static void EnsureWithinSignedAdjustment(decimal ceilingKg, decimal ceilingAmount, decimal linkedKg,
    decimal linkedAmount, decimal newKg, decimal newAmount);  // soma com sinal em [−teto − 0,001, +0,001] kg e [−teto, 0] R$
```
`FiscalAdjustmentAllocation` sem mudança de forma: na devolução do cliente `Quantity`/`Amount` chegam **com o efeito no Fiscal** (negativo reduz, positivo aumenta) e são gravados como vieram; nos demais tipos seguem positivos com o sinal do tipo aplicado na gravação.

Regras (`AddAsync`, só quando `IsCustomerReturn(document)`, decidido depois da trava):
- Normalização assinada: arredonda (kg 3, R$ 2, ToEven), soma repetidos de entrega+contrato, recusa linha com os dois zero: "Informe kg ou valor diferente de zero em cada entrega."; negativo e positivo aceitos.
- Teto: `linked` = soma **com sinal** dos vínculos não estornados da linha; `EnsureWithinSignedAdjustment(teto, linked, novos)`; recusa: "O rateio da devolução do cliente precisa somar entre −{teto kg} kg e zero e entre −R$ {teto R$} e zero. Com este rateio: {soma kg} kg e R$ {soma R$}." (números no formato pt-BR, kg `N3`, R$ `N2`).
- Linha acima da falta ou sobra da entrega, ou que inverte o saldo dela: aceita (a tela avisa).
- `Kind = FiscalReturn`, `Origin = Manual`, `Status` pela situação do documento (`Active` para a do cliente com número).
- Estorno manual (`FiscalCoverageReverseLinkService.ExecuteAsync`) de vínculo de devolução do cliente: com as travas tomadas, recalcula a soma sem o vínculo; fora de [−teto, 0] em kg ou R$ → "Estornar este vínculo deixaria o rateio da devolução do cliente fora da NF: estorne antes os vínculos do outro sinal."

- [ ] **Step 1: testes que falham.** Cenário: duas entregas do cliente (contratos 45 e 46, NFs autorizadas); devolução do cliente gravada à mão (`FiscalReturn`, `IsNfeReturn`, `TaxDocumentIssuedByThirdParty`, número e chave, confirmada; linha 10.000 kg, R$ 9.000,00).
  - `Mixed_rows_closing_with_note_are_accepted` (RS9): −15.000 kg/−R$ 13.500,00 na entrega A e +5.000 kg/+R$ 4.500,00 na B → dois vínculos com esses sinais; a ratear 0 kg e R$ 0,00.
  - `Signed_sum_below_minus_line_is_refused` (−12.000 kg sozinho) e `Positive_sum_is_refused` (+1 kg sozinho), com a mensagem acima; kg e R$ conferidos cada um.
  - `Kg_and_amount_bounds_are_independent` (kg dentro, R$ fora → recusa).
  - `Zero_zero_row_is_refused`.
  - `Second_call_sees_first` (rateio em duas chamadas soma com o já gravado).
  - `Reversing_opposite_row_out_of_range_is_refused` e `Reversing_in_range_is_accepted`.
  - Regressão: `FiscalAdjustmentLinksServiceTests` (parte A, 23 testes) verde sem mudança; `Own_fiscal_return_still_refuses_negative_input` ("Informe kg e valor positivos.") e `Complement_still_uses_absolute_ceiling`.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar** um ramo em `AddAsync` (sem tocar o caminho atual), as duas regras novas e a guarda do estorno.
- [ ] **Step 4: suíte verde; commit** (`feat(invoice): rateio com sinais mistos da devolução do cliente`).

### Task 4: Nota de crédito externa sem esboço baseado

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapSalesReturnDraftBuilder.cs` (`BuildExternal` :125-164, `CheckedDocDate` :177, `Usage` :201, `OriginNoteText` :205), `SiagroB1.Application/Services/SAP/SapSalesReturnTaxDocumentService.cs` (`CreateExternalDraftAsync` :235-266, novas entradas), `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapSalesReturnTaxDocument` :90-98)
- Test: `SiagroB1.Application.Tests/Sap/SapSalesReturnDraftBuilderTests.cs` (acrescentar), `SiagroB1.Application.Tests/Sap/SapCustomerReturnRegisterTests.cs`

**Interfaces (Produces):**
```csharp
// SapSalesReturnDraftBuilder: origin passa a anulável
public static SapDraftRequest BuildExternal(SalesInvoice returnInvoice, SalesInvoice? origin, Branch branch,
    InformTaxDocumentRequest taxDocument, string reference, DateOnly postingDate);
// SapSalesReturnTaxDocumentService
public Task RegisterNewAsync(SalesInvoice returnInvoice, SalesInvoice? origin, InformTaxDocumentRequest request, string userName);
public Task CompensateNewAsync(SalesInvoice returnInvoice, string userName);   // melhor esforço, nunca lança
```
`SapSalesReturnTaxDocumentService` passa a ser registrado também pela classe concreta, com `ISalesReturnErpTaxDocument` resolvido para a mesma instância do escopo (só no ramo SAPB1).

- [ ] **Step 1: testes que falham**
  - Montador: `origin` nulo → `Comments` sem " DEV REF NF …"; com `origin`, texto atual "… DEV REF NF {n}." (regressão do `BuildExternal` atual); utilização da linha obrigatória com `MissingUsageMessage` nomeando a NF citada ou, sem ela, o próprio documento; sequência −2, `SequenceSerial`, `SeriesString` sem zeros, `SequenceModel`, `TaxDate` = emissão, `DocDate` = `postingDate`, `U_ChaveAcesso`, linha `Priced` com preço de 6 casas e depósito da filial, sem `BaseType`.
  - `RegisterNewAsync` (com `FakeSapServiceLayerClient` e o `SapFiscalAdjustmentScenario`/`SapDraftBillingScenario` da parte A): documento sem `SapDraftEntry` → um esboço de nota de crédito criado (`CreatedCreditMemoDrafts`), nenhum `DeletedDrafts`, efetivado (`ConvertedDrafts`), `SapDraftEntry`, `SapDocEntry` e `SapDocNum` gravados; CFOP da linha = `CFOPCode` da resposta do esboço quando vier; `WriteBlockReason` recusa antes do SAP; documento que já tem `SapDraftEntry` ou `SapDocEntry` recusa ("A devolução do cliente já tem nota no SAP.").
  - Recusa do SAP no esboço (`FailCreateWith`) → exceção, nada criado, **nenhuma** tentativa de recriar esboço baseado (`basedDraft.CreateAsync` não é chamado).
  - Recusa na efetivação (`FailConvertWith`) → exceção; `CompensateNewAsync` depois disso apaga o esboço (`DeletedDrafts` contém o DocEntry).
  - `CompensateNewAsync` com nota efetivada → `CancelledCreditMemos` contém o DocEntry; com falha no cancelamento (`FailCancelCreditMemoWith`) não lança e registra em log o DocEntry ("Nota de crédito {DocEntry} da devolução do cliente {Key} ficou no SAP sem documento no Siagro: cancele-a no SAP.").
  - Regressão: `SapSalesReturnTaxDocumentServiceTests` e `.Transmit` verdes sem mudança (o `RegisterAsync` do "Informar" segue igual).
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar.** `RegisterNewAsync` reaproveita `CreateExternalDraftAsync` com um parâmetro que desliga o restauro do baseado, `issue.ConvertDraftAsync` e `StoreAsync`; os pedidos ao SAP seguem pelo `SapDocumentRequestLog` (conexão própria: sobrevivem ao rollback de quem chama e alimentam o `SapDraftOrphanCleaner`). Não toma a trava de emissão (o documento só existe na transação de quem chama).
- [ ] **Step 4: suíte verde; commit** (`feat(sap): lança a nota de crédito do cliente sem esboço baseado`).

### Task 5: Título da devolução do cliente sem NF citada

**Files:**
- Modify: `SiagroB1.Application/Services/Financials/FinancialDocumentsSalesNoContractService.cs` (`Applies` :105-110, `EnqueueAsync` :39-99, comentário :25), e onde o teste pedir `FinancialDocumentsSalesFirmSyncService.cs` (`FiscalReturnDesiredAsync` :182-206 já devolve vazio sem origem: só provar)
- Test: `SiagroB1.Application.Tests/Financials/FinancialDocumentsCustomerReturnTests.cs`

**Interfaces (Produces):** `internal static bool IsCustomerReturnWithoutCitedNote(SalesInvoice invoice)` em `FinancialDocumentsSalesNoContractService` (`FiscalReturn`, `TaxDocumentIssuedByThirdParty`, nenhuma linha com `SalesInvoiceItemOriginKey`). `Applies` aceita esse caso; o título dele tem `Nature = SalesReturn` (os demais seguem `Firm`), `OriginType = SalesInvoiceNoContract`, contrato nulo, em SAPB1 uma parcela do valor cheio vencendo na data do documento.

- [ ] **Step 1: testes que falham** (documento gravado à mão, confirmado; o fluxo de criação é da Tarefa 6):
  - `Customer_return_without_cited_note_creates_one_return_title`: R$ 9.000,00 → um título `SalesReturn`, `Receivable`, `SalesContractKey` nulo, `DueDate` = `InvoiceDate`, `NetAmount` 9.000,00.
  - `Enqueue_twice_creates_one_title` (Review Focus 5).
  - `No_automatic_netting`: nenhum título firme do cliente muda de `AppliedAmount`/`SettledAmount`.
  - `Undo_cancels_the_title` (`EnqueueUndo`) e `Undo_refused_when_settled` com a mensagem atual.
  - `Customer_return_with_cited_note_uses_fiscal_return_path`: com a linha citada (NF 100 t em contratos 60/40, firme ativo) → títulos de devolução 60/40 e compensação, sem título `SalesInvoiceNoContract`.
  - Regressão: `FinancialDocumentsSalesNoContractTests`, `…UndoTests`, `FinancialDocumentsFiscalAdjustmentTests` verdes; devolução física e devolução fiscal própria seguem sem título sem contrato.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar**
- [ ] **Step 4: suíte verde; commit** (`feat(financial): título de devolução do cliente sem NF citada`).

### Task 6: Registrar a devolução do cliente

**Files:**
- Create: `SiagroB1.Application/Services/FiscalCoverage/FiscalCustomerReturnCreateService.cs`
- Modify: `SiagroB1.Domain/Dtos/FiscalAdjustmentDtos.cs`, `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs`
- Test: `SiagroB1.Application.Tests/FiscalCoverage/FiscalCustomerReturnCreateServiceTests.cs`

**Interfaces:**
- Consumes: `CustomerTaxDocumentChecks.EnsureAsync`, `FiscalAdjustmentDocumentRules.*` (Tarefa 1); `FiscalAdjustmentLinksService.AddAsync(key, allocations, userName, CommitMode.Deferred)` assinado (Tarefa 3); `SapSalesReturnTaxDocumentService.RegisterNewAsync`/`CompensateNewAsync` (Tarefa 4); título pela confirmação (Tarefa 5); `SalesInvoicesCreateService.ExecuteAsync(invoice, userName, CommitMode.Deferred, nfeReturn: true, fiscalAdjustment: true)`, `SalesInvoicesConfirmService.ExecuteAsync(key, userName, CommitMode.Deferred)`, `IFiscalAdjustmentLineLock`, `NfeIssuanceGate`, `IUsage`, `IItemService`, `IBusinessPartnerService`.
- Produces:
```csharp
public sealed record CustomerReturnCreateRequest(
    string CardCode, string BranchCode, string AccessKey, string Number, string Series, DateTime IssueDate,
    Guid? OriginInvoiceKey, Guid? OriginItemKey, string? ItemCode, int? UsageCode,
    decimal Quantity, decimal Amount, string? TaxPayerComments, IReadOnlyList<FiscalAdjustmentAllocation> Allocations);
public class FiscalCustomerReturnCreateService(/* acima */, SapSalesReturnTaxDocumentService? sapTaxDocument = null)
{
    public const string CustomerReturnUnit = "KG";
    public Task<Guid> ExecuteAsync(CustomerReturnCreateRequest request, string userName);
}
```

Regras, na ordem, cada uma com teste e a mensagem exata:
1. SAPB1, cobertura, `FiscalAdjustmentsEnabled` e `sapTaxDocument` presente → senão "Os ajustes fiscais não estão ligados."
2. Texto fiscal ≤ 5.000 (mensagem da parte A). Rateio sem entrega repetida (`EnsureNoRepeatedDeliveryAsync`).
3. Cliente existe ("Cliente {código} não encontrado."); filial existe ("Filial {código} não encontrada.").
4. Com NF citada: `EnsureCitedNote(origin, n, requireSiagroIssued: false)`; mesmo cliente ("A NF {n} é de outro cliente."); mesma filial ("A NF {n} é da filial {f}."); linha por `OriginLine`; produto, unidade e utilização da linha (os do pedido são ignorados). Sem NF citada: `ItemCode` obrigatório ("Informe o produto.") e existente ("Produto {código} não encontrado."); `UsageCode` obrigatório ("Informe a utilização.") e existente no SAP ("A utilização {u} não existe no SAP."); unidade `CustomerReturnUnit`.
5. Quantidade `Scaled` 3 casas e > 0 ("Informe a quantidade devolvida."); valor `Scaled` 2 casas e > 0 ("Informe o valor da nota do cliente."); preço `UnitPrice(valor, quantidade)`.
6. Com NF citada: `EnsureWithinOriginLineAsync` (recusa antecipada; a que vale é a de dentro da transação).
7. Nota do cliente: `EnsureAsync(new CustomerTaxDocument(CardCode, AccessKey, Number, Series, IssueDate, EarliestIssueDate: NF citada ? origin.InvoiceDate : início da cobertura, IssueDateMessage, IgnoreInvoiceKey: null))`; mensagens de data: com NF citada, `SalesReturnInformTaxDocumentService.IssueDateMessageFor(origin.InvoiceDate)`; sem, "A data de emissão não pode ser anterior ao início da cobertura fiscal ({dd/MM/yyyy}) nem posterior a hoje."
8. Portão: `IsActiveForDocumentAsync(filial, null, FiscalReturn, Nfe, true)` → senão "A filial {f} não emite NF-e pelo Siagro: devolução do cliente não registrada."
9. Documento: `FiscalReturn`, cliente (nome do cadastro), filial, `SalesInvoiceOriginKey` = NF citada ou nulo, sem carga, `InvoiceDate` = hoje (Brasília), `TaxDocumentKind.Nfe`, `Pending`, `TaxPayerComments` = o digitado ou nulo; uma linha com `SalesInvoiceItemOriginKey` = linha citada ou nulo, `SalesContractKey` nulo.
10. Transação: Begin → (com NF citada) `lineLock.LockAsync(linha)` + teto de novo → criar → **depois** do criar (que zera `TaxDocumentIssuedByThirdParty`/`TaxDocumentIssueDate` em `SalesInvoiceNfeLock.ResetIssuanceFields`) gravar número (`D9`), série, `ChangeAccessKey`, `TaxDocumentIssueDate`, `TaxDocumentIssuedByThirdParty = true` → Save → confirmar (Deferred: sem esboço baseado) → ratear (Deferred) + Save → `RegisterNewAsync` → Commit. Catch: se o SAP foi chamado, `CompensateNewAsync`; Rollback; `IsConcurrencyConflict` → `ConcurrencyConflictMessage`, como a parte A.

- [ ] **Step 1: testes que falham**, um por regra, mais:
  - `Registers_confirmed_customer_return_with_credit_memo`: documento `Confirmed`, `IsNfeReturn`, `TaxDocumentIssuedByThirdParty`, número "000001234", série "1", chave, `TaxDocumentIssueDate` = data do cliente, `InvoiceDate` = 22/12/2026 (relógio do cenário), `SapDraftEntry`/`SapDocEntry` preenchidos, um esboço com sequência −2 e nenhum esboço baseado; `FiscalCoverageRules.StateOf` = `Active`; nenhuma alocação de contrato.
  - `Without_cited_note_uses_chosen_item_usage_and_kg` e `With_cited_note_ignores_requested_item_and_usage`.
  - `Price_that_does_not_close_is_refused_before_sap` (mensagem da Tarefa 1; nenhum esboço criado).
  - `Allocations_are_signed_and_active` (rateio misto gravado, `Active`).
  - `Same_number_and_series_of_another_customer_is_accepted` (guarda por filial não vale; chave é a guarda).
  - `Key_already_used_is_refused` (outra saída viva; entrada viva).
  - Review Focus 4: `Allocation_refusal_leaves_nothing` (recusa do teto do rateio → zero documento, zero título, zero vínculo, zero esboço); `Sap_refusal_leaves_nothing` (`FailCreateWith`); `Commit_failure_cancels_credit_memo` (falha no commit pelo `Recorder` da parte A → `CancelledCreditMemos` com o DocEntry e nada no Siagro).
  - Review Focus 2: `Live_customer_return_reduces_physical_return_ceiling` (devolução do cliente de 150 citando a linha de 3.000 com 1.100 devolvidos → a recusa física oferece 1.750 e recusa 1.751) e `Cancelled_customer_return_frees_ceiling`; `Second_customer_return_sees_first` (teto relido depois da trava).
  - `Title_without_cited_note` e `Title_with_cited_note` (Tarefa 5 pelo fluxo real).
  - Regressão: `FiscalAdjustmentsCreateServiceTests` verde.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar; registrar** em `ServiceCollectionExtensions` (nos dois modos; em STANDALONE o `sapTaxDocument` nulo faz a regra 1 recusar).
- [ ] **Step 4: suíte verde; commit** (`feat(invoice): registra a devolução emitida pelo cliente`).

### Task 7: Cancelamento da devolução do cliente pelo SAP

**Files:**
- Modify (onde o teste pedir): `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesCancelService.cs` (:39 mensagem, :123-144), `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs` (:1664-1697 `FollowCreditMemoCancellationAsync`, :1705 `SyncCustomerNoteAsync`)
- Test: `SiagroB1.Application.Tests/Sap/SapCustomerReturnCancelSyncTests.cs`

**Interfaces:** Consumes `FiscalCustomerReturnCreateService.ExecuteAsync` (Tarefa 6). Produces `SalesInvoicesCancelService.CustomerReturnCancelMessage = "A devolução do cliente se cancela no SAP: cancele a nota de crédito lá e o Siagro acompanha pela sincronização."`

- [ ] **Step 1: testes que falham ou provam** (moldes: `SapInvoiceSyncSalesReturnTests`, `SapSalesFiscalAdjustmentCancelTests`), com o documento criado pelo serviço da Tarefa 6, com e sem NF citada:
  - Rodada da sincronização sem mudança no SAP: nada muda (nota do cliente não consulta a fonte fiscal; nenhuma pendência).
  - Nota de crédito cancelada no SAP (`CANCELED = 'Y'` no `SapErpDbContext` do cenário) → a rodada cancela o documento: `InvoiceStatus = Cancelled`, número/série/chave/data/terceiro limpos (como hoje, `SalesInvoicesCancelService` :139-146), vínculos `Reversed` com "NF cancelada", e:
    - sem NF citada: título `SalesReturn` cancelado (Review Focus 5);
    - com NF citada: títulos de devolução cancelados e compensação desfeita no firme da origem.
  - `Cancel_from_siagro_is_refused` com `CustomerReturnCancelMessage` (o texto atual continua para a devolução física).
  - `Cancel_through_taxplus_path_is_refused` (`SapSalesInvoiceCancelService`: `CustomerNoteMessage` atual).
  - Nenhum efeito físico (asserções da Tarefa 2 da parte A: alocações, contrato, carga iguais).
  - RG9 (regressão de `SalesInvoiceDependents`): cancelar a NF citada com a devolução do cliente viva é recusado nomeando-a ("devolução fiscal {n} (…)"); depois de cancelada a devolução, passa.
- [ ] **Step 2:** corrigir o que falhar, sem mudar devolução física, devolução fiscal própria e venda.
- [ ] **Step 3: suíte verde; commit** (`feat(sap): acompanha o cancelamento da devolução do cliente`).

### Task 8: Resumo — ajuste contábil, saldo a ratear assinado e marcas novas

**Files:**
- Modify: `SiagroB1.Domain/Dtos/FiscalCoverageDtos.cs`, `SiagroB1.Domain/Dtos/FiscalAdjustmentDtos.cs` (`FiscalAdjustmentRowDto`), `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageSummaryService.cs` (`ForInvoiceAsync` :353-401, `LineBalancesAsync` :408-466, `Remaining` :473-480, `SummarizeAsync` :511-690, `LinksAsync` :807-836, `ToDto` :866-891), `FiscalAdjustmentsQueryService.cs` (`RowsAsync` :135)
- Test: `SiagroB1.Application.Tests/FiscalCoverage/AccountingAdjustmentSummaryTests.cs`, `FiscalAdjustmentSummaryTests.cs` (acrescentar)

**Interfaces (Produces):**
- `FiscalCoverageSummaryDto` e `FiscalCoverageDeliveryDto`: `decimal AccountingAdjustmentQuantity`, `decimal AccountingAdjustmentAmount` (soma com sinal dos ajustes contábeis `Active` do par/das entregas apuradas).
- `FiscalCoverageSummaryDto.IssuedByCustomer` (bool); `FiscalAdjustmentRowDto.IssuedByCustomer` (bool).
- `FiscalCoverageLinkDto`: `string? AdjustmentReason`, `string? AccountingReference`. Ajuste contábil na lista de vínculos: `Kind = "AccountingAdjustment"`, `IsAdjustment = true`, `SalesInvoiceKey`/`SalesInvoiceItemKey` = `Guid.Empty`, número/chave vazios.
- `internal static (decimal Quantity, decimal Amount) Remaining(SalesInvoiceItem line, decimal? kgFactor, decimal linkedQuantity, decimal linkedAmount, bool signed)`: `signed` (devolução do cliente) = teto − |soma com sinal|, nunca negativo; sem `signed`, a conta atual.
- `internal Task<FiscalCoverageDeliveryDto?> PairAsync(Guid deliveryItemKey, Guid salesContractKey)` — a linha do resumo do par (Real, Fiscal, Ajuste contábil, Saldo, `Assessment`), nula fora da cobertura ou sem o par.

Regras (§5.3, §5.4): `Balance = Real − Fiscal − AccountingAdjustment` (entrega e resumo); `WithinTolerance` olha o Balance novo; Fiscal continua só NF (sem ajuste contábil); `InvoicedQuantity` não muda; os ajustes contábeis vêm de consulta própria (`Kind == AccountingAdjustment`, sem navegar para documento), não de `LinksAsync`. No resumo de documento (`ForInvoiceAsync`), entram os ajustes contábeis das entregas do próprio documento.

- [ ] **Step 1: testes que falham.** Cenário: entrega `Closed` de 40.000 kg (Real 39.500 kg, R$ 35.550,00), NF 40.000 kg / R$ 36.000,00 → saldo −500 kg / −R$ 450,00; ajuste contábil gravado à mão −500 kg / −R$ 450,00, motivo "Quebra aceita", referência "LC 4512".
  - `Accounting_adjustment_zeroes_balance_and_keeps_fiscal`: Fiscal 40.000/36.000,00, `AccountingAdjustment` −500/−450,00, `Balance` 0/0,00, `WithinTolerance` true — na entrega, no resumo da carga e no do contrato.
  - `Reversed_accounting_adjustment_does_not_count`.
  - `Links_list_shows_accounting_adjustment_with_reason_and_reference`.
  - `Invoice_summary_shows_accounting_adjustment_of_its_delivery`.
  - `Customer_return_remaining_is_line_minus_abs_signed_sum`: linha 10.000 kg / R$ 9.000,00, vínculos −15.000 e +5.000 → a ratear 0/0; só −4.000 → 6.000 / R$ 5.400,00; `IssuedByCustomer` true no resumo do documento e na linha da lista.
  - `PairAsync_returns_pair_balance`.
  - Regressão: `FiscalAdjustmentSummaryTests`, `FiscalCoverageSummaryServiceTests` verdes; `AdjustmentQuantity/AdjustmentAmount` da parte A inalterados.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar**
- [ ] **Step 4: suíte verde; commit** (`feat(invoice): resumo da cobertura com ajuste contábil`).

### Task 9: Gravar e estornar ajuste contábil

**Files:**
- Create: `SiagroB1.Application/Services/FiscalCoverage/FiscalAccountingAdjustmentsCreateService.cs`
- Modify: `SiagroB1.Domain/Dtos/FiscalAdjustmentDtos.cs`, `FiscalCoverageSummaryService.cs` (`AuthorizeReverseAsync` :147-155), `ServiceCollectionExtensions.cs`
- Test: `SiagroB1.Application.Tests/FiscalCoverage/FiscalAccountingAdjustmentsCreateServiceTests.cs`

**Interfaces:**
- Consumes: `FiscalCoverageSummaryService.PairAsync` (Tarefa 8), `FiscalCoverageManualGuard.LockAsync`/`EnsureDeliveryAsync`/`SettingsAsync`, `FiscalAdjustmentDocumentRules.Scaled` (Tarefa 1).
- Produces:
```csharp
public sealed record FiscalAccountingAdjustmentRequest(Guid DeliveryItemKey, Guid SalesContractKey,
    decimal Quantity, decimal Amount, string? Reason, string? AccountingReference);
public class FiscalAccountingAdjustmentsCreateService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, FiscalCoverageSummaryService summary)
{
    public Task<Guid> ExecuteAsync(FiscalAccountingAdjustmentRequest request, string userName);
}
```

Regras, na ordem: chave e cobertura ligadas em SAPB1 ("Os ajustes fiscais não estão ligados."); motivo aparado obrigatório ("Informe o motivo do ajuste contábil.") e ≤ 500 ("O motivo do ajuste contábil deve ter até 500 caracteres."); referência aparada obrigatória ("Informe a referência do lançamento contábil.") e ≤ 100 ("A referência do lançamento contábil deve ter até 100 caracteres."); kg 3 casas e R$ 2 casas (`Scaled`, mensagens da parte A), não os dois zero ("Informe kg ou valor do ajuste contábil."); trava do documento da entrega e releitura; entrega pelas recusas de `EnsureDeliveryAsync` (cliente e produto da própria entrega, `covering: "O ajuste contábil"`); `DeliveryStatus == Closed` senão "A entrega {n} não tem apuração definitiva: o ajuste contábil só vale depois da conferência de entrega."; `PairAsync` com saldo (kg acima de 0,001 ou R$ diferente de zero) senão "A entrega {n} no contrato {c} não tem saldo a ajustar." Grava `Kind = AccountingAdjustment`, `SalesInvoiceItemKey = null`, `Origin = Manual`, `Status = Active`, `ShipmentLoadKey` da entrega, kg e R$ como vieram, motivo e referência aparados. Vários por par aceitos. `AuthorizeReverseAsync`: `AccountingAdjustment` conta como ajuste (`CanManageAdjustmentsAsync`).

- [ ] **Step 1: testes que falham**, um por regra, mais `Default_is_pair_balance_and_zeroes_it` (gravando o saldo do par, o resumo dá 0), `Partial_then_second_adjustment` (dois no mesmo par), `Opposite_sign_to_balance_is_accepted`, `Reverse_needs_adjustment_permission` (só `FISCAL_COVERAGE_MANAGE` → negado; `FISCAL_ADJUSTMENT_MANAGE` → permitido), `Reverse_reopens_balance`, `Creates_no_title_and_no_sap_document`.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar; registrar.**
- [ ] **Step 4: suíte verde; commit** (`feat(invoice): ajuste contábil da divergência definitiva`).

### Task 10: Ajuste contábil segue a entrega; aviso de cancelamento

**Files:**
- Modify: `SiagroB1.Infra/FiscalCoverage/FiscalCoverageRules.cs`, `SiagroB1.Infra/FiscalCoverage/FiscalCoverageLinkSync.cs` (`ReverseOtherNotesOfDeliveries` :149-163, `Move` :323-416, loader novo ao lado de `LoadDeliveryLinks` :570), `SiagroB1.Application/Services/FiscalCoverage/NfeCancellationWarningService.cs` (`AdjustmentLinksAsync` :72-95)
- Test: `SiagroB1.Application.Tests/FiscalCoverage/AccountingAdjustmentLinkSyncTests.cs`, `NfeCancellationWarningServiceTests.cs` (acrescentar)

**Interfaces (Produces):** `FiscalCoverageRules.DeliveryReallocatedReason = "Entrega realocada"`.

- [ ] **Step 1: testes que falham** (ajuste contábil gravado pelo serviço da Tarefa 9):
  - `Cancelled_delivery_reverses_accounting_adjustment` com `DeliveryCancelledReason` ("Entrega cancelada"); o mesmo com a confirmação da entrega estornada.
  - `Moved_delivery_reverses_accounting_adjustment_without_recreating`: entrega realocada do contrato 45 para 45+46 → ajuste `Reversed` com "Entrega realocada", nenhum vínculo novo de `AccountingAdjustment`; os vínculos de NF e de ajuste fiscal se movem como na parte A (regressão `FiscalAdjustmentLinkSyncTests`, `FiscalCoverageReallocationTests`).
  - `Reopened_delivery_keeps_accounting_adjustment` (sai de `Closed`; o ajuste fica vigente).
  - Aviso de cancelamento da NF da entrega: lista "ajuste contábil {referência}" com kg e R$ entre os que serão estornados.
- [ ] **Step 2: rodar e ver falhar**
- [ ] **Step 3: implementar** (o estorno é do sistema: `ReversedManually` falso).
- [ ] **Step 4: suíte verde; commit** (`feat(invoice): ajuste contábil acompanha a entrega`).

### Task 11: Ações OData, busca de entregas e permissão

**Files:**
- Create: `SiagroB1.Web/Actions/FiscalCoverage/FiscalAdjustmentsRegisterCustomerReturnController.cs`, `SiagroB1.Web/Actions/FiscalCoverage/FiscalAccountingAdjustmentsCreateController.cs`
- Modify: `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` (:728-770), `SiagroB1.Web/Functions/FiscalCoverage/FiscalAdjustmentsController.cs`, `SiagroB1.Application/Services/FiscalCoverage/FiscalAdjustmentsQueryService.cs` (`FiscalAdjustmentDeliverySearch` :20-21, `SearchDeliveriesAsync` :222-255), `FiscalCoverageSummaryService.cs` (`SearchAdjustmentDeliveriesAsync` :249)
- Test: `FiscalCoverage/FiscalCoverageEdmTests.cs`, `FiscalCoverage/FiscalAdjustmentPermissionTests.cs`, `FiscalCoverage/FiscalAdjustmentsQueryServiceTests.cs` (acrescentar nos três)

**Interfaces (Produces):**
- `POST odata/FiscalAdjustmentsRegisterCustomerReturn`: `CardCode`, `BranchCode`, `AccessKey`, `Number`, `Series` (string), `IssueDate` (string "yyyy-MM-dd", por `FiscalCoverageActionParameters.Date`), `OriginInvoiceKey?`, `OriginItemKey?`, `ItemCode?`, `UsageCode?` (int), `Quantity`, `Amount` (double), `TaxPayerComments?`, coleções paralelas `DeliveryItemKeys`, `SalesContractKeys`, `Quantities`, `Amounts` (opcionais; sinal preservado) → `Guid`. Exige `CanManageAdjustmentsAsync`.
- `POST odata/FiscalAccountingAdjustmentsCreate`: `DeliveryItemKey`, `SalesContractKey`, `Quantity`, `Amount` (double), `Reason`, `AccountingReference` → `Guid`. Exige `CanManageAdjustmentsAsync`.
- `FiscalAdjustmentsAllocate` sem mudança de assinatura (o sinal já passa por `Allocations`).
- `FiscalAdjustmentDeliverySearch` ganha `string? CardCode, string? ItemCode, bool OnlyFinalWithBalance`; `FiscalAdjustmentsSearchDeliveries` ganha os parâmetros opcionais `CardCode`, `ItemCode`, `OnlyFinalWithBalance`. Precisa de `Key`, `OriginItemKey` ou `CardCode`, senão "Informe o documento de ajuste, a linha da NF citada ou o cliente." `SearchAdjustmentDeliveriesAsync(string cardCode, string? itemCode, DeliverySearchFilter filter, int limit, bool onlyFinalWithBalance = false)`: `itemCode` nulo = qualquer produto; `onlyFinalWithBalance` = só pares `Assessment == Final` com saldo.
- Erros: `NotFoundException` → 404, `DefaultException` → 400, sem permissão → 403 "Você não tem permissão para ajustes fiscais."

- [ ] **Step 1: testes que falham**: EDM declara as duas ações e os parâmetros, e as propriedades novas (`AccountingAdjustmentQuantity`, `AccountingAdjustmentAmount`, `IssuedByCustomer` no resumo e na linha da lista, `AdjustmentReason`, `AccountingReference` no vínculo); matriz de permissão (2 ações novas × com/sem permissão; estorno de ajuste contábil); busca por cliente sem produto, por cliente+produto, `OnlyFinalWithBalance` (entrega provisória e entrega sem saldo ficam de fora); parâmetros ausentes → 400 com a mensagem do serviço; data inválida → 400.
- [ ] **Step 2–4:** falhar, implementar, suíte verde, commit (`feat(invoice): ações da devolução do cliente e do ajuste contábil`).

### Task 12: Frontend — helpers e tipos

**Files (em `worktrees/gac-1226-fiscal-adjustments/frontend/webapp`):**
- Create: `helpers/CustomerReturnHelpers.ts`, `helpers/AccountingAdjustmentHelpers.ts`, `test/unit/helpers/CustomerReturnHelpers.qunit.ts`, `test/unit/helpers/AccountingAdjustmentHelpers.qunit.ts` (importar os dois em `test/unit/unitTests.qunit.ts`)
- Modify: `helpers/FiscalCoverageHelpers.ts` (tipos `FiscalCoverageLink`, `FiscalCoverageDelivery`, `FiscalCoverageSummary`; `normalizeCoverage` :248; `linkKindText` :424; `coverageBoard` :454), `helpers/FiscalAdjustmentHelpers.ts` (`adjustmentTypeText` :89), `helpers/FiscalAdjustmentFormHelpers.ts` (`AdjustmentListRow`, `normalizeAdjustmentRow` :304), `model/ServerRoutes.ts` (:522-525), `test/unit/helpers/FiscalCoverageHelpers.qunit.ts`

**Interfaces (Produces):**
```ts
// CustomerReturnHelpers.ts
export interface SignedAllocationRow { DeliveryItemKey: string; SalesContractKey: string; Label: string;
	SignedBalanceQuantity: number | null; SignedBalanceAmount: number | null; Quantity: string; Amount: string; }
export function signedAllocationTotals(rows: SignedAllocationRow[]): { quantity: number; amount: number };   // kg 3, R$ 2, meio para o par (roundQuantity/roundAmount)
export function customerReturnRemaining(line: { quantity: number; amount: number }, linked: { quantity: number; amount: number },
	rows: SignedAllocationRow[]): { quantity: number; amount: number };                                          // linha − |vinculado + novas|, ≥ 0
export function validateCustomerReturnAllocation(line: { quantity: number; amount: number },
	linked: { quantity: number; amount: number }, rows: SignedAllocationRow[]): string;                         // "" = ok
export function signedAllocationPayload(rows: SignedAllocationRow[]): { DeliveryItemKeys: string[]; SalesContractKeys: string[];
	Quantities: number[]; Amounts: number[] };                                                                  // mantém o sinal; descarta 0/0
export function invertingDeliveries(rows: SignedAllocationRow[]): string;   // "O saldo da entrega {Label} vai inverter." por linha, ou ""
export interface CustomerReturnFormState { CardCode: string; BranchCode: string; AccessKey: string; Number: string; Series: string;
	IssueDate: string; OriginInvoiceKey: string; OriginItemKey: string; ItemCode: string; UsageCode: string;
	Quantity: string; Amount: string; TaxPayerComments: string; Rows: SignedAllocationRow[]; }
export function validateCustomerReturnForm(state: CustomerReturnFormState): string;
export function customerReturnCreateBody(state: CustomerReturnFormState): Record<string, unknown>;
// AccountingAdjustmentHelpers.ts
export function canAdjustAccounting(delivery: FiscalCoverageDelivery, options: FiscalCoverageOptions): boolean; // Final, saldo ≠ 0, AdjustmentsEnabled && CanManageAdjustments
export function accountingAdjustmentSeed(delivery: FiscalCoverageDelivery): { Quantity: string; Amount: string };  // o saldo do par, texto pt-BR
export interface AccountingAdjustmentState { DeliveryItemKey: string; SalesContractKey: string; Quantity: string; Amount: string; Reason: string; AccountingReference: string; }
export function validateAccountingAdjustment(state: AccountingAdjustmentState): string;
export function accountingAdjustmentBody(state: AccountingAdjustmentState): Record<string, unknown>;
```
Rotas: `fiscalAdjustmentsRegisterCustomerReturn: '/odata/FiscalAdjustmentsRegisterCustomerReturn'`, `fiscalAccountingAdjustmentsCreate: '/odata/FiscalAccountingAdjustmentsCreate'`. Rótulos: `linkKindText("AccountingAdjustment")` = "Ajuste contábil"; `adjustmentTypeText` mostra "Devolução do cliente" quando a linha/resumo tem `IssuedByCustomer`. `coverageBoard` ganha a linha "Ajustes contábeis" entre "Fiscal" e "Saldo" (oculta quando kg e R$ são zero); o Saldo é o do servidor.

Mensagens fixas: "A chave de acesso deve ter 44 dígitos."; "Informe número, série e data da nota do cliente."; "Informe o produto e a utilização."; "Informe a quantidade e o valor da nota do cliente."; "O rateio passa da NF do cliente: a soma precisa ficar entre −{kg} kg e zero e entre −R$ {valor} e zero."; "Informe o motivo do ajuste contábil."; "Informe a referência do lançamento contábil."; "Informe kg ou valor do ajuste contábil."

- [ ] **Step 1: QUnit que falha** para cada função: totais com sinal e arredondamento meio para o par (0,0005 kg e 0,005 R$), restante com linhas opostas (−15.000/+5.000 em 10.000 → 0), validação nos dois limites e um centavo fora, payload paralelo na mesma ordem com sinais preservados, aviso de inversão, chave com 43 dígitos, `canAdjustAccounting` (Provisional → false; saldo 0 → false; sem permissão → false), semente igual ao saldo, quadro com a linha nova.
- [ ] **Step 2: implementar.**
- [ ] **Step 3:** typecheck, lint, QUnit; commit (`feat(invoice): helpers da devolução do cliente e do ajuste contábil`).

### Task 13: Frontend — "Registrar devolução do cliente" e o rateio dela

**Files:**
- Create: `helpers/CustomerReturnDialog.ts`, `view/salesFiscalAdjustments/fragments/CustomerReturnDialog.fragment.xml`
- Modify: `view/salesFiscalAdjustments/Main.view.xml`, `controller/salesFiscalAdjustments/Main.controller.ts`, `controller/salesInvoices/Detail.controller.ts` (o "Ratear" do documento), `view/salesInvoices/fragments/SalesInvoiceFiscalCoverage.fragment.xml`

Comportamento:
- Botão "Registrar devolução do cliente" na tela avulsa, visível com `AdjustmentsEnabled` e `CanManageAdjustments`. `CustomerReturnDialog` (no molde de `FiscalAdjustmentDialog`: `open()`, `openAllocate(seed)`, callback `onCreated(key)`): cliente, filial, chave de acesso, número, série, data de emissão, NF citada opcional (value help `FiscalAdjustmentOriginInvoicesSelectDialog` filtrado pelo cliente; escolhida, produto/unidade/utilização vêm da linha e ficam só leitura), produto e utilização (sem NF citada; `GET /odata/Usages`), quantidade, valor, texto fiscal, e a tabela de rateio: "Buscar entregas" por `FiscalAdjustmentsSearchDeliveries` com `OriginItemKey` (com NF citada) ou `CardCode`+`ItemCode` (sem), mostrando o saldo com sinal de cada entrega; kg e R$ aceitam negativo e positivo; rodapé com o total com sinal e o "a ratear" de `customerReturnRemaining`; `invertingDeliveries` como aviso antes de gravar. Pode gravar sem ratear.
- Lista: a coluna Tipo mostra "Devolução do cliente" quando `IssuedByCustomer`; "Ratear" numa devolução do cliente abre `CustomerReturnDialog.openAllocate` (grava por `FiscalAdjustmentsAllocate` com `signedAllocationPayload`); os demais tipos seguem o diálogo da parte A, inalterado.
- Detalhe do documento: o "Ratear" da seção de cobertura escolhe o diálogo por `coverage>/IssuedByCustomer`; "Cancelar" não aparece para devolução do cliente (o servidor recusa com o texto da Tarefa 7).

- [ ] **Step 1:** QUnit do que for lógica nova do diálogo (montagem do estado da semente de `openAllocate` a partir do resumo).
- [ ] **Step 2: implementar.**
- [ ] **Step 3: conferir no navegador** (ambiente da Tarefa 15): registrar com e sem NF citada, ratear com linhas a mais e a menos fechando com a NF, ratear depois, recusa de chave já usada.
- [ ] **Step 4:** typecheck, lint, QUnit; commit (`feat(invoice): tela da devolução do cliente`).

### Task 14: Frontend — "Ajuste contábil"

**Files:**
- Create: `helpers/AccountingAdjustmentDialog.ts`, `view/salesFiscalAdjustments/fragments/AccountingAdjustmentDialog.fragment.xml`
- Modify: `view/salesFiscalAdjustments/Main.view.xml`, `controller/salesFiscalAdjustments/Main.controller.ts`, `view/shipmentLoads/fragments/ShipmentLoadFiscalCoverage.fragment.xml`, `view/salesContracts/fragments/SalesContractFiscalCoverage.fragment.xml`, `view/salesInvoices/fragments/SalesInvoiceFiscalCoverage.fragment.xml`, os três `Detail.controller.ts` que usam `FiscalCoverageSection`

Comportamento:
- Tela avulsa: botão "Ajuste contábil" (mesma visibilidade) → diálogo com busca de entregas (`FiscalAdjustmentsSearchDeliveries` com `CardCode` e `OnlyFinalWithBalance = true`, os filtros da parte A), escolha de um par entrega+contrato, kg e R$ preenchidos por `accountingAdjustmentSeed` e editáveis, motivo e referência; grava por `FiscalAccountingAdjustmentsCreate` e atualiza a seção/lista.
- Seções de cobertura: botão de linha "Ajuste contábil" na tabela de entregas, visível por `canAdjustAccounting`; abre o mesmo diálogo já no par.
- Lista de vínculos das seções: tipo "Ajuste contábil", motivo e referência visíveis; "Estornar" por `canReverseCoverageLink(IsAdjustment, options)`.

- [ ] **Step 1:** QUnit da lógica nova do diálogo (estado a partir do par escolhido).
- [ ] **Step 2: implementar.**
- [ ] **Step 3: conferir no navegador**: entrega definitiva com saldo → ajuste do saldo inteiro zera o saldo do quadro; parcial deixa o resto; entrega provisória não mostra o botão; estornar com motivo reabre o saldo; usuário sem a permissão não vê os botões.
- [ ] **Step 4:** typecheck, lint, QUnit; commit (`feat(invoice): tela do ajuste contábil`).

### Task 15: Verificação de ponta a ponta

**Files:**
- Create: `docs/superpowers/verification/2026-12-23-gac-1226-fiscal-adjustments-part-b.md`

- [ ] **Step 1:** suíte inteira: `SiagroB1.Application.Tests`, `SiagroB1.Fiscal.Tests`, `dotnet build SiagroB1.sln` sem erros; frontend `yarn ts-typecheck`, `yarn lint`, QUnit.
- [ ] **Step 2: SQL Server, não só InMemory.** Em cópias locais (`IDX_SIAGRO_DEV_GAC1226FC` e `IDX_SIAGRO_COMMON_GAC1226FC`, restauradas dos backups `<banco>_PRE_P2E2E.bak` ou novas; sem migration a aplicar), com pelo menos um ajuste contábil, uma devolução do cliente com rateio misto e uma sem NF citada gravados: rodar a varredura (`FiscalCoverageSweepService`), a rodada de chave, o resumo de carga/contrato/documento, a lista e a busca de entregas, a sincronização do SAP de mentira e cada consulta listada no relatório da Tarefa 2. Esperado: nenhuma exceção de tradução nem de materialização, contagens iguais às do InMemory. Conferir também a trava de linha e o rollback com o SAP recusando (o InMemory não os prova).
- [ ] **Step 3: SAP de mentira local.** O material da parte A está em `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\p2-e2e` (`fake_sap2.py`, `run-p2.sh`, `ui5-p2.yaml`); é temporário — se a pasta não existir, refazer pelo §Ambiente de `docs/superpowers/verification/2026-12-22-gac-1226-fiscal-adjustments-part-a.md`. O stub precisa aceitar esboço de nota de crédito com sequência −2 (`SequenceSerial`, `SeriesString`, `SequenceModel`, `U_ChaveAcesso`), efetivá-lo e cancelar a nota de crédito. **Lição da conferência real da parte A:** o stub tem de espelhar o cadastro real — utilizações **sem** CFOP, preço com 6 casas, depósito da filial de entrega direta (`DropShip='Y'`) —, senão esconde defeito (foi assim que o D-R1 passou no stub). Pelo navegador, em SAPB1:
  1. devolução do cliente sem NF citada, sem rateio → um título de devolução sem contrato; ratear depois com linhas a mais e a menos fechando com a NF (RS9);
  2. devolução do cliente citando uma NF, rateada no ato → título repartido e compensado; teto da recusa física reduzido;
  3. chave repetida, dígito errado, emitente de outro CNPJ, data antes da NF citada → recusas;
  4. SAP recusando o esboço e falha simulada depois da efetivação → nada no Siagro; nota de crédito cancelada no stub;
  5. cancelar a nota de crédito no stub → sincronização cancela o documento, estorna vínculos, cancela o título ou desfaz a compensação;
  6. ajuste contábil numa entrega definitiva → saldo zera; estornar; cancelar a entrega e realocar outra → ajustes estornados com "Entrega cancelada"/"Entrega realocada";
  7. "Informar Nota Fiscal" num `FiscalReturn` → texto novo;
  8. complemento e devolução fiscal própria da parte A: um de cada, iguais a antes;
  9. chave desligada: botões somem; STANDALONE (cópia): nada novo.
- [ ] **Step 4: conferência real na `SBO_YOKOTOBI_YJ_TST`: parar e pedir autorização ao usuário**, dizendo no pedido que limpar a nota de crédito de terceiro exige cancelá-la **direto no SAP** (o app não cancela devolução do cliente). Com a autorização: uma devolução do cliente sem NF citada e uma citando a NF 198241 (ou a que o usuário indicar), conferindo no SAP a `ORIN` com sequência externa, número, série, `U_ChaveAcesso`, sem `OINM` (depósito de entrega direta), CFOP gravado de volta e o total do SAP contra o valor digitado; depois cancelar cada nota de crédito no SAP e ver a sincronização acompanhar.
- [ ] **Step 5:** escrever o documento de verificação com o que foi rodado e o resultado de cada item (inclusive o que não passou ou não foi feito), a decisão sobre `ContractStatementReportService` (sem mudança, motivo acima) e a pergunta em aberto da conferência da chave pelo TaxPlus; commit (`docs(invoice)`).
- [ ] **Step 6:** revisão final do branch inteiro (superpowers:requesting-code-review) e `superpowers:finishing-a-development-branch`. Merge, push, versão e deploy são do usuário.
