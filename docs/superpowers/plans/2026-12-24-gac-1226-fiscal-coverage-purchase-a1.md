# GAC-1226 Cobertura fiscal de compra, plano A1 (vínculos da compra) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** em SAPB1, com a chave `PurchaseCoverageEnabled`, a NF de entrada (ou a contranota) passa a cobrir contrato de compra e romaneios em `FISCAL_COVERAGE_LINKS`, em kg e R$, com situação, estorno com motivo e histórico; a Conciliação Fiscal de Compras, o título firme, as travas e o contrato de compra passam a ler essa estrutura; a conciliação antiga é convertida ao ligar a chave.

**Architecture:** a tabela de cobertura da venda ganha `Side` e três chaves de compra (`PurchaseInvoiceItemKey`, `PurchaseContractKey`, `StorageTransactionKey`), com CHECK e índices filtrados por lado. As regras de compra vivem num conjunto novo (`PurchaseCoverage*`) que reaproveita as puras da venda (`FiscalCoverageRules.EnsureWithinLine`, `EnsureProportional`, `Split`) e a trava de documento (`FiscalCoverageManualGuard.LockAsync`). A situação segue fatos: confirmação do documento (em `PurchaseInvoicesConfirmService.ApplyEffectsAsync`) ativa; cancelamento e estorno da confirmação (no `PurchaseFiscalReconciliationCleanupInterceptor`) estornam. Com a chave desligada e em STANDALONE, todo caminho antigo segue byte a byte sobre `PURCHASE_FISCAL_RECONCILIATIONS`.

**Tech Stack:** .NET 10, EF Core + SQL Server, OData, Dapper; OpenUI5 + TypeScript; xUnit (EF InMemory) e QUnit.

**Spec:** `docs/superpowers/specs/2026-12-24-gac-1226-fiscal-coverage-purchase-design.md` (citado como "§"; **§15 prevalece**). Este plano cobre só o plano A1 (§15.1). Fica para A2: §4, §6, §7.1, §15.5, §15.6 (caixa, "Dar entrada" pelo XML, adoção, contranota gerada na mesma ação). Plano modelo: `docs/superpowers/plans/2026-12-23-gac-1226-fiscal-adjustments-part-b.md`.

## Global Constraints

- Só `Erp=SAPB1` [usuário]. STANDALONE não muda: nenhuma tela, coluna ou botão novo lá; suíte atual verde.
- Tudo atrás de `SapIntegrationSettings.PurchaseCoverageEnabled`, que exige `FiscalCoverageEnabled` (§11). Com a chave desligada, conciliação, interceptor, troca de fornecedor, firme e aba Entregas ficam **byte a byte** como hoje; cada tarefa que toca um desses nomeia o teste de regressão "chave desligada".
- Vínculo nunca é apagado nem editado: só `Pending → Active → Reversed` (§8.2). Alterar = estornar e criar outro (`ReplacesLinkKey`). Vínculo fiscal não mexe em saldo de contrato, alocação nem armazém (§2).
- Na compra, `Quantity` e `Amount` do vínculo são sempre positivos; o sentido vem do tipo da NF (Normal × Return) e do tipo do romaneio, como `PurchaseFiscalReconciliationRules.SenseMatches` [plano].
- Arredondamento `MidpointRounding.ToEven`: kg 3 casas, R$ 2. Tolerância de kg `FiscalCoverageRules.QuantityTolerance` (0,001); R$ sem tolerância. Kg da linha por `PurchaseFiscalReconciliationRules.KgFactor(unidade, complemento)`; sem fator, `FiscalCoverageRules.MissingKgFactorMessage(itemCode, unit)`. R$ da linha = `PurchaseInvoiceItem.Total` (sem frete, sem Funrural) [desenho §8.2].
- EF InMemory esconde LINQ não traduzível, CHECK, índice único, FK e trava: toda consulta nova ou alterada sobre `FISCAL_COVERAGE_LINKS`, `PURCHASE_COVERAGE_PLANS` ou `PURCHASE_FISCAL_RECONCILIATIONS` entra na lista da Tarefa 19. Métodos C# não entram em LINQ que vai ao SQL.
- SQL cru novo ou alterado em `PurchaseContractsGetAllocationsByContractService` leva `WITH (NOLOCK)` em todo FROM/JOIN (o teste `PurchaseContractsGetAllocationsByContractSqlTests` reprova sem) e nunca `STRING_AGG` dentro da consulta principal.
- Serviço novo registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs`. Ação/função/DTO OData novo no `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` e no teste de EDM. Kg e R$ trafegam como `double` e são convertidos por `FiscalCoverageActionParameters` (`Guid`, `Decimal`, `OptionalDecimal`); string OData é anulável; `ODataActionParameters` pode vir nulo.
- Identificadores em inglês; texto ao usuário em pt-BR, exatamente como escrito neste plano. Recusa de negócio: `DefaultException`; sem permissão: 403 com `FiscalCoverageActionParameters.ForbiddenMessage` ("Você não tem permissão para alterar a cobertura fiscal."). Permissão: `FISCAL_COVERAGE_MANAGE` ou papel ADMIN por `FiscalCoverageSummaryService.CanManageAsync` [desenho §11]. Sem permissão nova, sem item de menu novo.
- Backend em `C:\Projetos\SiagroB1\worktrees\gac-1226-fiscal-coverage-purchase\backend`; frontend em `C:\Projetos\SiagroB1\worktrees\gac-1226-fiscal-coverage-purchase\frontend` (criado na Tarefa 16, a partir da `main`, com `yarn install` próprio — nunca junction de `node_modules`). Branch `feature/gac-1226-fiscal-coverage-purchase` nos dois; `git branch --show-current` antes de cada commit. `git add` de todo arquivo novo logo ao criá-lo; commit só com pathspec.
- Commit: `tipo(escopo): descrição em pt-BR`, corpo com o porquê, `Refs: GAC-1226`, trailer `DB: <Migration>` em todo commit com migration, e as linhas `Co-Authored-By:`/`Claude-Session:` da sessão. **Nunca push nem merge.**
- Migration: `dotnet ef migrations add <Nome> --project SiagroB1.Migrations --startup-project SiagroB1.Web --context AppDbContext`; depois `dotnet ef migrations has-pending-model-changes` (mesmos parâmetros) sem diferença. `dotnet ef database update` só com `--connection` explícito para cópia local (o banco local é compartilhado entre branches).
- Testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`, sempre **com build** (nunca `--no-build`), um build por vez. Toda tarefa de backend termina com `SiagroB1.Application.Tests` inteiro verde.
- Frontend: textos pt-BR fixos nas views e nos .ts; sem `<` em expression binding; sem getter em controller; decimais digitados por `parseBrNumber`. Cada tarefa de frontend termina com `yarn ts-typecheck`, `yarn lint` e o QUnit, e todo `*.qunit.ts` novo é importado em `webapp/test/unit/unitTests.qunit.ts`.
- Gravar na `SBO_YOKOTOBI_YJ_TST` só com autorização do usuário dada na hora.

## Decisões (de onde vêm)

Marcação: **[usuário]** decidido pelo usuário; **[desenho]** escrito no desenho; **[plano]** escolha deste plano, com o custo se estiver errada.

- Tabela única: `FISCAL_COVERAGE_LINKS` ampliada com `Side` (`Sale = 0`, `Purchase = 1`) [usuário §5]. CHECK por `HasCheckConstraint`; índice único da venda ganha `AND [Side] = 0`; índice único da compra (`PurchaseInvoiceItemKey`, `StorageTransactionKey`, `PurchaseContractKey`) com `[Side] = 1 AND [Status] <> 2 AND [Origin] = 0` [desenho §15.2].
- Duas migrations: `AddFiscalCoverageSide` (Tarefa 1: lado e chaves de venda anuláveis) e `AddPurchaseFiscalCoverage` (Tarefa 2: colunas de compra, CHECK, planos, configuração) [plano; separa a regressão da venda da estrutura nova].
- Das consultas de venda, só o estorno manual, a trava da data de início e a varredura ganham filtro/ramo por `Side`; as demais só se ajustam ao `Guid?` [desenho §15.2].
- A chave da compra **não desliga** depois que existe vínculo de compra: "A cobertura fiscal de compra não pode ser desligada: já existem vínculos de compra." [plano; custo: desligar exigiria levar os vínculos de volta à tabela antiga. Sem isso, a tela antiga voltaria a ler a tabela velha, desatualizada]. Daí: ativação, RE8, guardas de exclusão e busca de firmes decidem pelo **dado** (vínculo existe ⇔ chave foi ligada); interceptor, conciliação, troca de fornecedor e aba Entregas decidem pela **chave** [desenho §15.3].
- `PurchaseCoverageStartDate`: obrigatória ao ligar; em A1 não filtra vínculo (a conversão leva toda a conciliação); só a caixa da A2 a usa. Pode mudar à vontade [plano; custo: nenhum em A1].
- Quem carrega a cobertura (`PurchaseCoverageCarrierResolver`): a própria linha; ou, na NF de produtor que fica no Siagro (`SapRuralProducerNoteRule.StaysInSiagroAsync` = true), a contranota viva (`PurchaseInvoiceCounterNote.FindValidAsync`); sem contranota, o **plano de cobertura** [desenho §7.3/§7.5; regra do produtor reaproveitada: plano].
- Situação [desenho §7.4]: documento `Confirmed` → `Active`; `Pending` → `Pending`; cancelado (Siagro, SAP ou NF-e cancelada/denegada) → `Reversed` "NF cancelada"; confirmação estornada → `Reversed` "Confirmação estornada". "Contranota autorizada" ≡ contranota `Confirmed` (`SapCounterNoteStatusApplier` → `ConfirmAfterNfeAsync`), então a ativação fica num ponto só: `PurchaseInvoicesConfirmService.ApplyEffectsAsync` [plano].
- Documento Own pendente que não é contranota aceita vínculo `Pending` [plano; hoje a conciliação recusa "emita/confirme antes"].
- Contrato do vínculo: do mesmo fornecedor (`PurchaseFiscalReconciliationQuery.OwnerCardCodesAsync`, mesmo CPF/raiz de CNPJ), aprovado, mesmo produto se `CoverageRequireSameItem`; romaneio alocado **nesse** contrato [desenho §7.2/§8.2]. `PurchaseInvoiceItem.PurchaseContractKey` não restringe [desenho].
- Vínculo só de contrato (sem romaneio): permitido; não gera firme; "Distribuir nas entregas" estorna com "Distribuído nas entregas" e cria os novos (o resto vira outro vínculo só de contrato) [desenho §7.2/§8.5].
- Trava de vincular/estornar/distribuir/planejar: `FiscalCoverageManualGuard.LockAsync(reservation, chave do Documento de Entrada que carrega)`, mesma trava `nfe:{Key}` da confirmação e da emissão, sem espera; relê depois dela [desenho §15.2].
- Firme [desenho §15.4]: nasce quando o vínculo fica `Active` e tem romaneio; contrato = o do vínculo; valor = regra de hoje (`PurchaseFirmPayableRules.Amount` sobre `GrandTotal − FunruralValue` da linha); no vínculo da contranota a base é a linha do produtor (`ProducerInvoiceItemKey`); o título continua apontando o **documento do produtor** (`PurchaseInvoiceKey`, `TaxDocumentNumber`) [plano; custo: o título não aponta a contranota]. Estornar vínculo cancela o firme solto (composto/baixado recusa, como hoje).
- Plano de cobertura: mesmas regras e teto do vínculo; "Gerar contra-nota" transforma cada plano em vínculo `Pending`, `Origin = Manual`, da linha correspondente da contranota (1:1 por `ProducerInvoiceItemKey`) e apaga o plano, no mesmo SaveChanges [desenho §7.5]. Contranota cancelada: os vínculos estornam e o plano **não** volta; na contranota nova o usuário vincula de novo [plano; custo: retrabalho raro].
- Seção "Cobertura fiscal" só no **detalhe** do Documento de Entrada (a criação pelo XML é da A2) [plano].
- RE8 [usuário §10]: recusa em `PurchaseContractsAllocationDeleteService.ExecuteAsync` (todas as cascatas) para qualquer tipo de romaneio, inclusive 9 e 16, quando há vínculo não estornado do romaneio **naquele contrato**; na troca de fornecedor (total e parcial) quando há qualquer vínculo não estornado do romaneio; no cancelamento/estorno do romaneio pela mesma regra [plano para 9/16 e para o recorte por contrato; custo: reabrir a Conferência de Entregas com NF vinculada exige estornar antes].
- Exclusão [desenho §15.2, plano no recorte]: linha ou documento com **qualquer** vínculo (mesmo estornado: a FK é Restrict) recusa, como a venda (`FiscalCoverageDeleteGuard`); contrato e romaneio idem; plano de cobertura é apagado em cascata com a linha do produtor.
- Conversão [desenho §9]: ao gravar a configuração com a chave ligada (na primeira vez e em toda gravação seguinte, idempotente; não há rodada automática) [plano; custo: falha da conversão só se refaz gravando a tela de novo — vai no log].
- Conversão do firme: vínculo convertido `Active` passa pelo `EnqueueCoverageSyncAsync` (valor igual não toca; rateio entre contratos recalcula o da `Key` original e cria os das partes); `Pending` mantém o firme de hoje até a confirmação; produtor sem contranota cancela o firme (regra de hoje) [plano].
- Conciliação com a chave ligada: contrato do vínculo = o da linha se o romaneio está alocado nele; senão a única alocação do romaneio; com mais de uma e linha sem contrato, recusa "O romaneio {código} está alocado em mais de um contrato: vincule pelo Documento de Entrada, escolhendo o contrato." [plano]. Gravar quantidade diferente estorna e recria (`ReplacesLinkKey`); zero estorna com "Removido na conciliação" [desenho §9]. Gravar e remover exigem a permissão [desenho §15.3].
- Visão do contrato [desenho §12]: R$ só com contrato em `StandardCurrency == Brl` e `StandardPrice > 0`, preço por kg = `StandardPrice ÷ KgFactor(contrato.UnitOfMeasureCode, complemento)`; senão "saldo só em kg" (PAF sem preço padrão, USD, unidade sem fator) [plano; custo: PAF fixado não mostra R$].

## Review Focus

1. **Venda quebrando pela estrutura nova**: um vínculo de compra existente não pode travar a data de início da venda, entrar na varredura da venda nem ser estornado sem trava (Tarefa 1; e SQL Server na Tarefa 19).
2. **Dois vínculos de compra `System` no mesmo par**: sem `[Side] = 0` no índice da venda, a segunda conversão estoura o índice único em SQL Server (InMemory não pega). (Tarefas 1, 2, 19)
3. **Firme duplicado ou órfão** ao confirmar duas vezes, estornar a confirmação e confirmar de novo, ou ao converter o mesmo vínculo duas vezes. (Tarefas 6, 8, 13)
4. **Teto furado por concorrência**: duas gravações simultâneas na mesma linha (venda tinha a trava de documento; aqui a mesma). (Tarefas 6, 19)
5. **Cascata silenciosa**: cancelar transferência de titularidade, expedição ou entrada em armazenagem com romaneio vinculado tem de recusar com a mensagem da RE8, não apagar nem estornar. (Tarefa 12)

---

### Task 1: Lado da venda e chaves de venda anuláveis

Onda de compilação do `Guid?` (≈40 pontos) mais os três pontos de regressão real. Nada de compra ainda.

**Files:**
- Modify: `SiagroB1.Domain/Enums/FiscalCoverageEnums.cs`, `SiagroB1.Domain/Entities/FiscalCoverageLink.cs` (L24, L28: `Guid?`; propriedade `Side`), `SiagroB1.Infra/Context/AppDbContext.cs:672-690`, `SiagroB1.Infra/FiscalCoverage/FiscalCoverageLinkSync.cs`, `SiagroB1.Infra/FiscalCoverage/FiscalCoverageDeleteGuard.cs:43-54`, `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageSummaryService.cs` (`ForLoadAsync`, `ForContractAsync`, `ForInvoiceAsync`, `LinkableDeliveriesAsync`, `LinksAsync`, `ToDto`), `FiscalCoverageReverseLinkService.cs:23-60`, `FiscalCoverageSweepService.cs:47-50`, `SiagroB1.Application/Services/SAP/SapIntegrationSettingsService.cs:117-121`, e os demais pontos que o compilador apontar
- Create: migration `AddFiscalCoverageSide` em `SiagroB1.Migrations/AppContext/`
- Test: `SiagroB1.Application.Tests/Infra/AppDbContextModelTests.cs`, `SiagroB1.Application.Tests/FiscalCoverage/FiscalCoverageSideIsolationTests.cs` (novo)

**Interfaces (Produces):**
```csharp
public enum FiscalCoverageSide { Sale = 0, Purchase = 1 }      // FiscalCoverageEnums.cs
// FiscalCoverageLink
public FiscalCoverageSide Side { get; set; }                   // default Sale: os 9 "new FiscalCoverageLink" atuais não mudam
public Guid? SalesContractKey { get; set; }
public Guid? DeliveryItemKey { get; set; }
```
`ToDto` usa `?? Guid.Empty` nas duas chaves (padrão já usado em `SalesInvoiceItemKey`). `Union` de `ForLoadAsync`/`ForContractAsync` filtra `l.Side == FiscalCoverageSide.Sale && l.DeliveryItemKey != null` e projeta `.Value`. Em `FiscalCoverageLinkSync`, as chaves de dicionário passam a `link.SalesContractKey!.Value` só dentro de consultas já restritas a venda.

- [ ] **Step 1: testes que falham**
  - `AppDbContextModelTests.FiscalCoverageLinks_has_the_table_the_filtered_unique_index_and_restrict_foreign_keys`: filtro do único passa a `"[Status] <> 2 AND [Origin] = 0 AND [Side] = 0"`; `Side` com valor padrão 0.
  - `FiscalCoverageSideIsolationTests` (cenário `FiscalCoverageSeed` + um `FiscalCoverageLink` gravado à mão com `Side = Purchase`, `Kind = Invoice`, `Status = Pending`, as chaves de venda nulas):
    - `Start_date_change_ignores_purchase_links`: `SapIntegrationSettingsService.SaveAsync` com outra `FiscalCoverageStartDate` passa quando só há vínculo de compra; com um de venda recusa "A data de início não pode mudar: já existem vínculos de cobertura fiscal.".
    - `Sweep_ignores_purchase_links`: `FiscalCoverageSweepService.ExecuteAsync` devolve o mesmo resultado com e sem o vínculo de compra.
    - `Sale_reverse_refuses_purchase_link_until_purchase_branch_exists`: `FiscalCoverageReverseLinkService.ExecuteAsync(chave do vínculo de compra, "x", "maria")` lança `NotFoundException("Vínculo não encontrado.")` (o ramo de compra entra na Tarefa 7) e não grava nada.
    - `Contract_and_load_summaries_ignore_purchase_links` (`ForContractAsync`, `ForLoadAsync` iguais com e sem o vínculo).
- [ ] **Step 2: rodar e ver falhar** (compilação, depois as asserções).
- [ ] **Step 3: implementar** a onda; o dono do vínculo no estorno só é procurado com `l.Side == FiscalCoverageSide.Sale`; varredura e trava da data filtram `Side == Sale`. Gerar a migration (`AddColumn<int>("Side", nullable: false, defaultValue: 0)`, `AlterColumn` das duas chaves para anuláveis, troca do índice filtrado). Listar no relatório da tarefa cada consulta lida e a decisão (filtrada / segura sem mudança) — vai para a Tarefa 19.
- [ ] **Step 4: regressão**: pasta `FiscalCoverage/` inteira verde sem mudar asserção (exceto o teste de modelo acima); suíte inteira verde.
- [ ] **Step 5: commit** (`refactor(invoice): lado da cobertura fiscal e chaves de venda anuláveis`, `DB: AddFiscalCoverageSide`).

### Task 2: Estrutura da compra, planos e chaves de configuração

**Files:**
- Modify: `SiagroB1.Domain/Entities/FiscalCoverageLink.cs`, `SiagroB1.Domain/Entities/SapIntegrationSettings.cs`, `SiagroB1.Infra/Context/AppDbContext.cs` (bloco do `FiscalCoverageLink`; DbSet novo)
- Create: `SiagroB1.Domain/Entities/PurchaseCoveragePlan.cs`, `SiagroB1.Infra/FiscalCoverage/PurchaseCoverageSettings.cs`, migration `AddPurchaseFiscalCoverage`
- Test: `SiagroB1.Application.Tests/Infra/AppDbContextModelTests.cs`, `SiagroB1.Application.Tests/PurchaseCoverage/PurchaseCoverageSettingsTests.cs`

**Interfaces (Produces):**
```csharp
// FiscalCoverageLink (FKs Restrict, índices simples nas três)
public Guid? PurchaseInvoiceItemKey { get; set; }  public PurchaseInvoiceItem? PurchaseInvoiceItem { get; set; }
public Guid? PurchaseContractKey { get; set; }     public PurchaseContract? PurchaseContract { get; set; }
public Guid? StorageTransactionKey { get; set; }   public StorageTransaction? StorageTransaction { get; set; }
// SapIntegrationSettings
public bool PurchaseCoverageEnabled { get; set; }        // exige FiscalCoverageEnabled
public DateTime? PurchaseCoverageStartDate { get; set; }
// [Table("PURCHASE_COVERAGE_PLANS")]
public class PurchaseCoveragePlan { Guid Key; Guid PurchaseInvoiceItemKey (FK Cascade); Guid PurchaseContractKey (FK Restrict);
    Guid? StorageTransactionKey (FK Restrict); DECIMAL(18,3) Quantity; DECIMAL(18,2) Amount; DateTime CreatedAt; VARCHAR(100) CreatedBy; }
// índice único (PurchaseInvoiceItemKey, PurchaseContractKey, StorageTransactionKey), sem filtro
public DbSet<PurchaseCoveragePlan> PurchaseCoveragePlans { get; set; }
// SiagroB1.Infra/FiscalCoverage/PurchaseCoverageSettings.cs
public sealed record PurchaseCoverageSettings(DateTime StartDate, bool RequireSameItem)
{
    // Não nulo só com isSapB1, FiscalCoverageEnabled, PurchaseCoverageEnabled e PurchaseCoverageStartDate.
    public static PurchaseCoverageSettings? TryRead(DbContext context, bool isSapB1);
    public static Task<PurchaseCoverageSettings?> TryReadAsync(DbContext context, bool isSapB1, CancellationToken ct = default);
    public static Task<PurchaseCoverageSettings?> TryReadAsync(DbContext context, IConfiguration? configuration); // null → desligada
}
```
CHECK `CK_FISCAL_COVERAGE_LINKS_Side` (texto exato):
`([Side] = 0 AND [SalesContractKey] IS NOT NULL AND [DeliveryItemKey] IS NOT NULL AND [PurchaseInvoiceItemKey] IS NULL AND [PurchaseContractKey] IS NULL AND [StorageTransactionKey] IS NULL) OR ([Side] = 1 AND [PurchaseInvoiceItemKey] IS NOT NULL AND [PurchaseContractKey] IS NOT NULL AND [SalesInvoiceItemKey] IS NULL AND [SalesContractKey] IS NULL AND [DeliveryItemKey] IS NULL AND [ShipmentLoadKey] IS NULL)`.

- [ ] **Step 1: testes que falham**
  - `AppDbContextModelTests`: `FiscalCoverageLinks_has_purchase_columns_check_and_purchase_unique_index` (único da compra `["PurchaseInvoiceItemKey","StorageTransactionKey","PurchaseContractKey"]` com filtro `"[Side] = 1 AND [Status] <> 2 AND [Origin] = 0"`; 7 FKs, todas Restrict; CHECK com o nome e o texto acima); `PurchaseCoveragePlans_has_table_unique_index_and_cascade_only_on_line`; `SapIntegrationSettings_coverage_defaults_cover_old_rows` cobre `PurchaseCoverageEnabled == false`.
  - `PurchaseCoverageSettingsTests`: nulo em STANDALONE, com a cobertura de venda desligada, com a de compra desligada, sem data; preenchido (data sem hora, `RequireSameItem` lido) com tudo ligado.
- [ ] **Step 2: rodar e ver falhar.**
- [ ] **Step 3: implementar** e gerar a migration; `has-pending-model-changes` sem diferença.
- [ ] **Step 4: suíte verde; commit** (`feat(invoice): estrutura da cobertura fiscal de compra`, `DB: AddPurchaseFiscalCoverage`).

### Task 3: Configuração da chave de compra

**Files:**
- Modify: `SiagroB1.Domain/Models/SapIntegrationSettingsModel.cs`, `SiagroB1.Application/Services/SAP/SapIntegrationSettingsService.cs` (`ApplyCoverageAsync` :89-136, `ToModel` :160), `SiagroB1.Web/Controllers/SapIntegrationSettingsController.cs` (:107-115), `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` (:814-828), `SiagroB1.Domain/Dtos/FiscalCoverageDtos.cs` (`FiscalCoverageOptionsDto` :212), `FiscalCoverageSummaryService.OptionsAsync` (:105)
- Test: `Sap/SapIntegrationSettingsServiceTests.cs`, `Sap/SapIntegrationSettingsEdmTests.cs`, `Sap/SapIntegrationSettingsControllerTests.cs`, `FiscalCoverage/FiscalCoverageEdmTests.cs`

**Interfaces (Produces):** `SapIntegrationSettingsModel.PurchaseCoverageEnabled` (`bool?`), `PurchaseCoverageStartDate` (`DateTime?`); parâmetros opcionais `PurchaseCoverageEnabled` (bool) e `PurchaseCoverageStartDate` (Date) na ação `SapIntegrationSettingsSave`; `FiscalCoverageOptionsDto.PurchaseEnabled` (bool) = `PurchaseCoverageSettings` não nulo.

Validações, na ordem, sobre o resultado final:
- "Informe a data de início da cobertura fiscal de compra." (ligada sem data)
- "A cobertura fiscal de compra exige a cobertura fiscal ligada." (compra ligada e venda desligada — inclusive ao desligar a venda)
- "A cobertura fiscal de compra não pode ser desligada: já existem vínculos de compra." (estava ligada, vai desligar, e existe `FiscalCoverageLink` com `Side == Purchase` ou `PurchaseCoveragePlan`)

- [ ] **Step 1: testes que falham**: uma por mensagem acima; data gravada sem hora; nulo mantém o gravado; `Get` devolve os dois campos; EDM declara os parâmetros; `Options_function_has_no_parameter_and_returns_the_flags` passa a incluir `"PurchaseEnabled"` (lista exata em ordem alfabética).
- [ ] **Step 2: rodar e ver falhar.**
- [ ] **Step 3: implementar** (sem gancho de conversão; ele entra na Tarefa 13).
- [ ] **Step 4: suíte verde; commit** (`feat(sap): chave e data de início da cobertura fiscal de compra`).

### Task 4: Regras do vínculo de compra e quem carrega a cobertura

Funções puras e o resolvedor; nenhum serviço grava ainda.

**Files:**
- Create: `SiagroB1.Infra/FiscalCoverage/PurchaseCoverageRules.cs`, `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoverageCarrierResolver.cs`, `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoverageLinkRules.cs`
- Test: `PurchaseCoverage/PurchaseCoverageRulesTests.cs`, `PurchaseCoverage/PurchaseCoverageCarrierResolverTests.cs`, `PurchaseCoverage/PurchaseCoverageLinkRulesTests.cs`, `PurchaseCoverage/PurchaseCoverageSeed.cs` (helper)

**Interfaces (Produces):**
```csharp
// Infra/FiscalCoverage/PurchaseCoverageRules.cs
public static class PurchaseCoverageRules
{
    public const string RemovedInReconciliationReason = "Removido na conciliação";
    public const string DistributedReason = "Distribuído nas entregas";
    public const string ConversionUser = "conversão";
    public static (CoverageDocumentState State, string? Reason) StateOf(PurchaseInvoice invoice); // ver Decisões
    public static decimal LineAmount(PurchaseInvoiceItem line);                                    // line.Total
    public static decimal? LineKg(PurchaseInvoiceItem line, ItemComplement? complement);          // Quantity × KgFactor, 3 casas ToEven
    public static IQueryable<FiscalCoverageLink> Live(DbContext context);                          // Side == Purchase && Status != Reversed
    public static void Reverse(FiscalCoverageLink link, DateTime now, string userName, string reason, bool manually);
    public static string SwapRefusal(string transactionCode, string taxDocument, string contractCode);
    // "O romaneio {tx} tem a NF {doc} vinculada ao contrato {contrato}. Estorne o vínculo de cobertura antes de trocar."
}
// Application/Services/PurchaseCoverage/PurchaseCoverageCarrierResolver.cs
public enum PurchaseCoverageCarrierKind { Self, CounterNote, Plan }
public sealed record PurchaseCoverageCarrier(PurchaseCoverageCarrierKind Kind, Guid? CounterNoteKey, string? CounterNoteNumber);
public class PurchaseCoverageCarrierResolver(IUnitOfWork db, SapRuralProducerNoteRule? ruralProducers = null)
{
    public Task<PurchaseCoverageCarrier> ResolveAsync(PurchaseInvoice invoice); // recusas: DefaultException
}
// Application/Services/PurchaseCoverage/PurchaseCoverageLinkRules.cs
public sealed record PurchaseCoverageLinkRequest(Guid PurchaseInvoiceItemKey, Guid PurchaseContractKey,
    Guid? StorageTransactionKey, decimal Quantity, decimal Amount);
internal static class PurchaseCoverageLinkRules
{
    // Ordem: contrato (fornecedor, aprovado, produto) → romaneio (tipo, cancelado, estorno de troca, sentido, produto,
    // alocação NO CONTRATO DO PEDIDO) → kg da linha → teto (EnsureWithinLine com vínculos vivos + planos da linha) → proporção.
    public static Task EnsureAsync(AppDbContext context, PurchaseInvoice invoice, PurchaseInvoiceItem line,
        PurchaseCoverageLinkRequest request, PurchaseCoverageSettings settings, Guid? ignoreLinkKey = null);
}
```
Recusas do resolvedor (texto exato; as de hoje vêm de `PurchaseFiscalReconciliationService.EnsurePair`): "O documento de entrada {doc} está cancelado e não pode ser conciliado."; "O documento {doc} é complemento de valor: não se concilia com romaneio; o título nasce na confirmação."; "O documento {doc} é complemento de ICMS: não se concilia com romaneio."; "A NF {doc} é nota de custódia de armazenagem, não NF de venda do fornecedor.". Regras novas do `EnsureAsync`: "O contrato {código} é de outro fornecedor."; "O contrato {código} não está aprovado."; "O produto da NF {doc} ({produto}) difere do produto do contrato {código} ({produto})."; "O romaneio {código} não está alocado no contrato {contrato}."; as demais de romaneio com o texto de hoje (`EnsurePair` 7–11). `{doc}` = `PurchaseFiscalReconciliationRules.TaxDocument(...)`.

- [ ] **Step 1: testes que falham.** Cenário `PurchaseCoverageSeed` (sobre `FiscalReconciliationSeed`, SAPB1, `PurchaseCoverageEnabled` ligado, contrato `PC-1` e `PC-2` do fornecedor `F0001`, produto `SOJA`; linha de 30.000 kg a R$ 2,00 → Total R$ 60.000,00):
  - `StateOf`: Confirmed → Active; Pending → Pending; Cancelled, `NfeStatus` Cancelled/Denied/Voided → Dead "NF cancelada"; `Returned` → Active.
  - `LineKg` com `SC60` e fator 60 (500 SC → 30.000,000 kg); sem fator → null.
  - Resolvedor: terceiro comum → Self; contranota → Self; produtor que fica no Siagro com contranota válida → CounterNote com chave e número; sem contranota → Plan; complemento de valor, de ICMS, custódia, cancelado → as recusas acima. Regra do produtor por um `SapRuralProducerNoteRule` falso (método virtual).
  - `EnsureAsync`: romaneio alocado em `PC-1` e pedido em `PC-2` → "O romaneio {código} não está alocado no contrato PC-2."; contrato de outro fornecedor; produto diferente com `RequireSameItem` true recusa e com false passa; já vinculados 20.000 kg/R$ 40.000,00 e pedido 10.000,5 kg → "O vínculo passa do saldo da NF. Disponível: 10.000,000 kg e R$ 20.000,00."; plano de 5.000 kg na linha conta no teto; vínculo estornado não conta; sem romaneio (só contrato) passa sem checar alocação; R$ fora da proporção recusa com a mensagem de `EnsureProportional`.
- [ ] **Step 2: rodar e ver falhar.**
- [ ] **Step 3: implementar.**
- [ ] **Step 4: suíte verde; commit** (`feat(invoice): regras do vínculo de cobertura de compra`).

### Task 5: Título firme pelo vínculo de compra

**Files:**
- Modify: `SiagroB1.Application/Services/Financials/FinancialDocumentsFirmSyncService.cs` (novo método ao lado de `EnqueueSyncAsync` :48), `SiagroB1.Application/Services/Financials/FinancialDocumentsNettingService.cs:29`, `SiagroB1.Infra/Queries/InvoiceSettledFinancialGuard.cs:22`, `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesCancelService.cs:153`
- Create: `SiagroB1.Infra/FiscalCoverage/PurchaseCoverageLinkKeys.cs`
- Test: `Financials/FinancialDocumentsFirmCoverageSyncTests.cs`

**Interfaces (Produces):**
```csharp
// FinancialDocumentsFirmSyncService — chamar FORA de transação aberta pelo chamador quando possível (número por Dapper)
public Task EnqueueCoverageSyncAsync(FiscalCoverageLink link, string userName);
// Infra: vínculos antigos ∪ novos (qualquer situação) das linhas — para achar firmes por OriginKey sem ler a chave
public static class PurchaseCoverageLinkKeys
{ public static Task<List<Guid>> OfLinesAsync(DbContext context, IReadOnlyCollection<Guid> lineKeys); }
```
Regras de `EnqueueCoverageSyncAsync`: vínculo não `Active`, sem `StorageTransactionKey`, documento cancelado ou natureza sem financeiro → cancela o firme solto existente (`CancelLooseFirms`) e sai. Base = linha do produtor quando a linha do vínculo tem `ProducerInvoiceItemKey`, senão a própria. Valor = `PurchaseFirmPayableRules.Amount(link.Quantity, baseKg, base.GrandTotal, base.FunruralValue)`. Firme novo: `PurchaseContractKey` e `OriginDocNumber` do **contrato do vínculo**, `OriginType = PurchaseFiscalReconciliation`, `OriginKey = link.Key`, `PurchaseInvoiceKey`/`TaxDocumentNumber`/`CardCode` do documento da base, `Nature` pelo tipo do documento da base. Firme existente: `RecalculateLooseFirm` (igual não toca).

- [ ] **Step 1: testes que falham** (SAPB1, `UsageCode` preenchido como em `Financials/FirmPayableSeed.cs`):
  - `Active_link_creates_firm_with_link_contract`: linha sem contrato, vínculo `PC-2` de 10.000 kg; linha com frete R$ 300,00 (GrandTotal R$ 60.300,00) → firme R$ 20.100,00, `PurchaseContractKey` = PC-2, `OriginKey` = chave do vínculo.
  - `Counter_note_link_uses_producer_line_amount`: produtor 30.000 kg, GrandTotal R$ 60.000,00, Funrural R$ 450,00; vínculo de 10.000 kg na contranota → firme R$ 19.850,00 apontando o documento do produtor.
  - `Pending_or_contract_only_link_creates_no_firm`; `Reversed_link_cancels_loose_firm` (motivo `PurchaseFirmPayableRules.LinkUndoneReason`); `Composed_firm_refuses` (`ComposedRefusal`).
  - `Link_keys_include_old_and_new_tables` e, com eles, `PurchaseInvoicesCancelService` recusa firme composto de vínculo novo; regressão: `FinancialDocumentsFirmSyncTests`, `InvoiceSettledFinancialGuardTests`, `FinancialDocumentsNettingTests` (se existir; senão os de devolução em `Financials/`) verdes sem mudança.
- [ ] **Step 2: rodar e ver falhar.**
- [ ] **Step 3: implementar**; os três leitores da tabela antiga passam a `PurchaseCoverageLinkKeys.OfLinesAsync` (só leitura de chaves).
- [ ] **Step 4: suíte verde; commit** (`feat(financial): título firme pelo vínculo de cobertura de compra`).

### Task 6: Vincular saldo e vínculo só de contrato

**Files:**
- Create: `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoverageCreateLinkService.cs`
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (registrar `PurchaseCoverageCarrierResolver`, este serviço)
- Test: `PurchaseCoverage/PurchaseCoverageCreateLinkServiceTests.cs`

**Interfaces (Produces):**
```csharp
public class PurchaseCoverageCreateLinkService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, PurchaseCoverageCarrierResolver carriers, FinancialDocumentsFirmSyncService firmSync)
{
    public Task<Guid> ExecuteAsync(PurchaseCoverageLinkRequest request, string userName);
}
```
Fluxo: `PurchaseCoverageSettings.TryReadAsync(context, configuration)` ou "A cobertura fiscal de compra não está ligada." → arredonda (kg 3, R$ 2) → "Informe kg e valor maiores que zero." → carrega linha e documento (`NotFoundException("Linha de documento de entrada não encontrada.")`) → `LockAsync(reservation, invoice.Key)` → relê `AsNoTracking` → resolvedor: `CounterNote` recusa "A cobertura desta NF fica na contra-nota {número}: vincule por ela."; `Plan` recusa "Esta NF de produtor ainda não tem contra-nota: registre o plano de cobertura." → `PurchaseCoverageLinkRules.EnsureAsync` → `Add` (`Side = Purchase`, `Kind = Invoice`, `Origin = Manual`, `Status` = `Active` se `StateOf` Active, senão `Pending`) → `firmSync.EnqueueCoverageSyncAsync` → um `SaveChangesAsync`. Conflito (`FiscalCoverageManualGuard.IsConcurrencyConflict`) → `ConcurrencyConflictMessage`.

- [ ] **Step 1: testes que falham**: vínculo com romaneio em documento confirmado → `Active` + firme; em documento pendente → `Pending`, sem firme; só de contrato → `StorageTransactionKey` nulo, sem firme; trava ocupada (`FakeNfeNumberReservationService { EmissionBusy = true }`) → `FiscalCoverageManualGuard.BusyMessage`, nada gravado; trava tomada na chave do documento (`LockAttempts == 1`); chave desligada → mensagem; NF de produtor com contranota → recusa nomeando o número; sem contranota → recusa do plano; STANDALONE → chave desligada.
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): vincular saldo da NF de entrada a contrato e romaneio`).

### Task 7: Estornar e distribuir nas entregas

**Files:**
- Modify: `SiagroB1.Application/Services/FiscalCoverage/FiscalCoverageReverseLinkService.cs` (ramo de compra antes de `SettingsAsync`)
- Create: `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoverageDistributeService.cs`
- Test: `PurchaseCoverage/PurchaseCoverageReverseTests.cs`, `PurchaseCoverage/PurchaseCoverageDistributeServiceTests.cs`

**Interfaces (Produces):**
```csharp
// FiscalCoverageReverseLinkService ganha FinancialDocumentsFirmSyncService? firmSync = null no construtor (DI resolve)
public sealed record PurchaseCoverageDistribution(Guid StorageTransactionKey, decimal Quantity);
public class PurchaseCoverageDistributeService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, FinancialDocumentsFirmSyncService firmSync)
{
    public Task<List<Guid>> ExecuteAsync(Guid linkKey, IReadOnlyList<PurchaseCoverageDistribution> parts, string userName);
}
```
Estorno de compra: exige a chave de compra (mensagem da Tarefa 6), trava o documento que carrega (`PurchaseInvoiceItem.PurchaseInvoiceKey`), mesmo texto e limites de motivo da venda, `PurchaseCoverageRules.Reverse(..., manually: true)`, `CancelLooseFirms([link.Key])` no mesmo SaveChanges. Distribuir: só vínculo vivo sem romaneio ("Só o vínculo sem romaneio pode ser distribuído nas entregas."); partes > 0 e soma ≤ kg do vínculo + 0,001 ("A distribuição passa dos {kg} kg do vínculo."); cada parte passa por `EnsureAsync` com `ignoreLinkKey` = o vínculo; R$ por `FiscalCoverageRules.Split` na proporção do kg; sobra vira vínculo só de contrato; todos com `ReplacesLinkKey` = o original, mesma situação; firme de cada parte `Active`.

- [ ] **Step 1: testes que falham**: estorno de compra grava motivo/usuário/data e `ReversedManually`, cancela o firme, toma a trava do documento; firme composto recusa e nada muda; vínculo de venda segue o caminho de hoje (regressão `FiscalCoverageManualLinkTests` verde). Distribuir 10.000 kg/R$ 20.000,00 em 6.000 + 3.000 → dois vínculos (R$ 12.000,00 e R$ 6.000,00) e um só de contrato de 1.000 kg/R$ 2.000,00, original `Reversed` com "Distribuído nas entregas"; romaneio de outro contrato recusa sem gravar.
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): estornar e distribuir vínculo de cobertura de compra`).

### Task 8: Situação por fato — confirmação ativa

**Files:**
- Create: `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoverageActivation.cs`
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesConfirmService.cs` (`ApplyEffectsAsync`, depois de `InvoiceStatus = Confirmed`)
- Test: `PurchaseCoverage/PurchaseCoverageActivationTests.cs`

**Interfaces (Produces):**
```csharp
internal static class PurchaseCoverageActivation
{
    // Pending → Active nos vínculos vivos das linhas do documento, e o firme de cada um. Pelo dado: sem vínculo, nada.
    public static Task EnqueueAsync(AppDbContext context, FinancialDocumentsFirmSyncService firmSync,
        PurchaseInvoice invoice, IReadOnlyList<PurchaseInvoiceItem> lines, string userName);
}
```
- [ ] **Step 1: testes que falham**: terceiro com vínculo `Pending` confirmado por `ExecuteAsync` → `Active` + firme, no mesmo SaveChanges; contranota confirmada por `ConfirmAfterNfeAsync` (caminho da autorização, cenário `Sap/CounterNoteSapScenario`) → `Active`; contranota com `NfeStatus = Rejected` segue `Pending`; confirmação recusada (ex.: período fiscal fechado) não ativa nada; confirmar com lançamento no SAP falhando (`PurchaseInvoiceSapScenario`) desfaz a ativação junto; documento sem vínculo: nenhuma consulta extra muda o resultado (`PurchaseInvoicesConfirmSapTests` e `…ConfirmAfterNfeTests` verdes).
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): confirmação ativa os vínculos de cobertura de compra`).

### Task 9: Interceptor — travas, estorno em vez de apagar, confirmação estornada

**Files:**
- Modify: `SiagroB1.Infra/Interceptors/PurchaseFiscalReconciliationCleanupInterceptor.cs` (`Apply` :45-150 e as quatro funções de regra)
- Create: `SiagroB1.Infra/FiscalCoverage/PurchaseCoverageDeleteGuard.cs` (só as constantes)
- Test: `PurchaseCoverage/PurchaseCoverageInterceptorTests.cs`; regressão `PurchaseFiscalReconciliations/PurchaseFiscalReconciliationCleanupInterceptorTests.cs`

Comportamento: `Apply` lê `PurchaseCoverageSettings.TryRead(context, !isStandalone)` só quando há mudança relevante. **Desligada:** caminho atual, intocado. **Ligada:** as regras olham `PurchaseCoverageRules.Live(context)` (vivos, não estornados) em vez da tabela antiga:
- R1 cabeçalho: "Documento com vínculo de cobertura fiscal: estorne os vínculos antes de alterar o tipo ou o emitente."
- R2 produto: "A linha da NF tem vínculo de cobertura fiscal; estorne os vínculos antes de trocar o produto."
- R3 quantidade/unidade: "A linha da NF tem {kg:N3} KG vinculados; estorne vínculos antes de reduzir a quantidade ou trocar a unidade."
- R4 troca de contrato da linha: **não recusa** [desenho §7.2].
- R5/R6 (natureza e valor): o firme de cada vínculo vivo é recalculado/cancelado como hoje, com a base da Tarefa 5 (linha do produtor quando for contranota).
- Documento cancelado ou excluído, linha excluída, romaneio cancelado: vínculos vivos → `Reversed` com "NF cancelada" (documento/linha) ou "Entrega cancelada" (romaneio), `ReversedBy` = quem cancelou ou "Sistema", e `CancelLooseFirms` antes (composto recusa tudo, como hoje).
- Confirmação estornada (`ConfirmationReversed`): vínculos vivos → `Reversed` "Confirmação estornada" + `CancelLooseFirms` [desenho §15.3].
- Linha `Deleted` com qualquer vínculo (mesmo estornado) → `DefaultException(PurchaseCoverageDeleteGuard.LineMessage)`. Esta tarefa cria `SiagroB1.Infra/FiscalCoverage/PurchaseCoverageDeleteGuard.cs` só com as constantes (texto na Tarefa 11); a Tarefa 11 acrescenta os métodos.

- [ ] **Step 1: testes que falham** (mutação em contexto novo, `NewDb()`, para o fixup não mascarar): cada regra acima com a mensagem exata; troca de contrato da linha com vínculo passa; cancelar a NF estorna (não apaga) e cancela o firme; estornar a confirmação (`FinancialDocumentTestServices.PurchaseReverse`) estorna com "Confirmação estornada"; contranota cancelada pelo `SapCounterNoteStatusApplier` (cenário de SAP falso) estorna; `PurchaseFiscalReconciliationCleanupInterceptorTests` inteiro verde sem mudança (chave desligada) e um caso nomeado `Key_off_still_deletes_old_links_on_cancel`.
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): interceptor estorna e trava pelos vínculos de compra`).

### Task 10: Plano de cobertura e contranota

**Files:**
- Create: `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoveragePlanService.cs`, `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoveragePlanTransfer.cs`
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesCounterNoteCreateService.cs` (antes de `createService.ExecuteAsync`, L150), `ServiceCollectionExtensions.cs`
- Test: `PurchaseCoverage/PurchaseCoveragePlanTests.cs`

**Interfaces (Produces):**
```csharp
public class PurchaseCoveragePlanService(AppDbContext context, IConfiguration configuration,
    NfeNumberReservationService reservation, PurchaseCoverageCarrierResolver carriers)
{
    public Task<Guid> SaveAsync(PurchaseCoverageLinkRequest request, string userName); // só Carrier.Plan; mesmas regras e teto
    public Task RemoveAsync(Guid planKey);                                                // apaga; NotFound "Plano de cobertura não encontrado."
}
internal static class PurchaseCoveragePlanTransfer
{
    // Planos da NF do produtor → vínculos Pending (Origin Manual) na linha da contranota com o mesmo ProducerInvoiceItemKey;
    // apaga os planos. Mesmo SaveChanges do create da contranota. Sem planos: nada.
    public static Task EnqueueAsync(AppDbContext context, PurchaseInvoice producer, IReadOnlyList<PurchaseInvoiceItem> counterLines, string userName);
}
```
`SaveAsync` com carrier ≠ `Plan`: "Esta NF não usa plano de cobertura: vincule direto." Plano não conta em saldo de contrato nem de romaneio [desenho §7.5], só no teto da linha do produtor.

- [ ] **Step 1: testes que falham** (`Support/CounterNoteSeed` + regra de produtor falsa): gravar e remover plano; teto do plano; "Gerar contra-nota" (`PurchaseInvoicesCounterNoteCreateService.ExecuteAsync`) com dois planos (PC-1 6.000 kg com romaneio, PC-2 4.000 kg só de contrato) → dois vínculos `Pending` na contranota com os mesmos kg/R$/contrato/romaneio, planos apagados, um só SaveChanges; criação da contranota recusada (ex.: unidade) não apaga plano; contranota sem planos: `PurchaseInvoicesCounterNoteTests` verde sem mudança; autorização depois → `Active` + firme R$ pela linha do produtor (encadeia Tarefas 5 e 8).
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): plano de cobertura do produtor vira vínculo da contra-nota`).

### Task 11: Guardas de exclusão da compra

**Files:**
- Modify: `SiagroB1.Infra/FiscalCoverage/PurchaseCoverageDeleteGuard.cs` (criado na Tarefa 9), `PurchaseInvoicesDeleteService.cs` (depois de L45), `PurchaseInvoicesItemsDeleteService.cs` (antes de L40), `PurchaseContractsDeleteService.cs` (no início de `ExecuteAsync` :26)
- Test: `PurchaseCoverage/PurchaseCoverageDeleteGuardTests.cs`

**Interfaces (Produces):**
```csharp
public static class PurchaseCoverageDeleteGuard
{
    public const string DocumentMessage = "Este documento de entrada já teve cobertura fiscal registrada e não pode ser excluído. Cancele o documento.";
    public const string LineMessage = "Esta linha já teve cobertura fiscal registrada e não pode ser excluída. Cancele o documento e lance outro.";
    public const string ContractMessage = "Este contrato de compra já teve cobertura fiscal registrada e não pode ser excluído.";
    public static Task EnsureInvoiceDeletableAsync(DbContext context, Guid invoiceKey);   // vínculo em qualquer situação
    public static Task EnsureLineDeletableAsync(DbContext context, Guid lineKey);
    public static Task EnsureContractDeletableAsync(DbContext context, Guid contractKey);   // vínculo ou plano
}
```
- [ ] **Step 1: testes que falham**: cada exclusão com vínculo vivo e com vínculo estornado recusa com a mensagem; sem vínculo segue (regressão `PurchaseInvoicesDeleteSapTests`, testes de exclusão de contrato); linha do produtor com plano é excluída e o plano some (cascata; conferir em SQL Server na Tarefa 19).
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): exclusão recusa documento, linha e contrato com cobertura de compra`).

### Task 12: RE8 — troca, alocação e romaneio com NF vinculada

**Files:**
- Create: `SiagroB1.Infra/FiscalCoverage/PurchaseCoverageSwapGuard.cs`
- Modify: `PurchaseContractsAllocationDeleteService.cs` (`ExecuteAsync` :83, antes de L99; ganha `IConfiguration? configuration = null`), `SiagroB1.Application/Services/Financials/FinancialDocumentsFirmUnwind.cs` (parâmetro `bool purchaseCoverageOn`: ligada, não toca a tabela antiga), `PurchaseTransactionsChangeSupplierService.cs` (L130-135 e `MoveInvoiceAsync` :291; ganha `IConfiguration? configuration = null`), `StorageTransactions/StorageTransactionsCancelService.cs` (antes de L134), `StorageTransactions/StorageTransactionsReverseService.cs` (mesmo ponto)
- Test: `PurchaseCoverage/PurchaseCoverageSwapGuardTests.cs`; regressão `PurchaseContracts/PurchaseTransactionsChangeSupplierServiceTests.cs`, `PurchaseContracts/PurchaseContractsAllocationDeleteServiceTests.cs`, `Financials/FinancialDocumentsFirmUnwindTests.cs`, `PurchaseFiscalReconciliations/PurchaseTransactionChangeReconciliationTests.cs`

**Interfaces (Produces):**
```csharp
public static class PurchaseCoverageSwapGuard
{
    // Vínculo de compra não estornado do romaneio (e do contrato, quando informado): DefaultException(SwapRefusal) do primeiro,
    // por data de criação. Pelo dado: com a chave desligada não há vínculo e nada muda.
    public static Task EnsureNoLiveLinkAsync(DbContext context, Guid storageTransactionKey, Guid? purchaseContractKey = null);
}
```
- [ ] **Step 1: testes que falham**: excluir alocação com vínculo naquele contrato → "O romaneio {código} tem a NF {doc} vinculada ao contrato PC-1. Estorne o vínculo de cobertura antes de trocar."; alocação no PC-2 do mesmo romaneio (vínculo só no PC-1) sai; tipo 9 com vínculo também recusa; cascata (`OwnershipTransfersCancelService` ou `StorageEntryTransactionsCancelService` chamando `ExecuteAsync`) recusa e nada grava; troca de fornecedor total e parcial com vínculo recusam; cancelar romaneio com vínculo recusa; vínculo estornado não recusa; chave desligada: os testes de regressão acima verdes sem mudança (`Key_off_full_change_still_moves_old_links`).
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(purchase-contract): bloqueia troca de romaneio com NF vinculada`).

### Task 13: Conversão da Conciliação Fiscal de Compras

**Files:**
- Create: `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoverageConversionService.cs`
- Modify: `SapIntegrationSettingsService.cs` (construtor ganha `PurchaseCoverageConversionService? conversion = null`; depois do `SaveChangesAsync`, com `PurchaseCoverageEnabled` ligado, chama a conversão como `BackfillCoverageAsync` chama o backfill: erro só vai ao log "Cobertura fiscal de compra ligada, mas a conversão da conciliação falhou; grave a configuração de novo para tentar outra vez."), `ServiceCollectionExtensions.cs`
- Test: `PurchaseCoverage/PurchaseCoverageConversionTests.cs`

**Interfaces (Produces):**
```csharp
public class PurchaseCoverageConversionService(AppDbContext context, IConfiguration configuration,
    PurchaseCoverageCarrierResolver carriers, FinancialDocumentsFirmSyncService firmSync,
    ILogger<PurchaseCoverageConversionService>? logger = null)
{
    public const int BatchSize = 50;
    public Task<int> ExecuteAsync(CancellationToken ct = default); // nº de linhas antigas convertidas; 0 com a chave desligada
}
```
Regras [desenho §9]: candidata = linha antiga cuja `Key` não existe em `FISCAL_COVERAGE_LINKS` nem em `PURCHASE_COVERAGE_PLANS`. kg arredondado a 3 casas; R$ = kg × Total ÷ kg da linha, resíduo no maior (`FiscalCoverageRules.Split`). `Key` e `CreatedAt` preservados; `CreatedBy` nulo → "conversão"; `Origin = System`, `Kind = Invoice`. Contrato: o da linha se o romaneio está alocado nele; senão o da alocação; várias alocações e linha sem contrato → rateio pelo `Volume` das alocações, `Key` original no maior. Situação por `StateOf` do documento que carrega (morto → `Reversed` "NF cancelada"). Produtor que fica no Siagro: contranota válida → linha 1:1 da contranota (`Active` só se `Confirmed`); sem contranota → plano (mesma `Key`) e `CancelLooseFirms`. Vínculos `Active` passam por `EnqueueCoverageSyncAsync`. Romaneio sem alocação nem contrato na linha → fica sem converter, log com NF e romaneio. Lotes de 50 com `ChangeTracker.Clear()` no `finally`; lote que falha é refeito um a um.

- [ ] **Step 1: testes que falham**: conversão simples (10.000 kg de 30.000 kg/R$ 60.000,00 → R$ 20.000,00, mesma `Key`, `CreatedAt` igual, firme existente com o mesmo valor intocado); rateio 6.000/4.000 entre PC-1 e PC-2 → R$ 12.000,00 (chave original) e R$ 8.000,00 (chave nova, firme novo), firme original recalculado; documento pendente → `Pending`, firme intocado; produtor com contranota autorizada → vínculo na linha da contranota `Active`; sem contranota → plano + firme cancelado; kg com 6 casas (12,345678) → 12,346; **idempotência**: rodar duas vezes converte uma; chave desligada → 0 e nada muda; gravar a configuração ligando a chave chama a conversão e a falha dela não desfaz a gravação.
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): converte a conciliação fiscal de compras para a cobertura`).

### Task 14: Conciliação Fiscal de Compras com a chave ligada

**Files:**
- Modify: `SiagroB1.Application/Services/PurchaseFiscalReconciliations/PurchaseFiscalReconciliationService.cs` (construtor ganha `IConfiguration? configuration = null`, `NfeNumberReservationService? reservation = null`, `PurchaseCoverageCarrierResolver? carriers = null`), `SiagroB1.Infra/Queries/PurchaseFiscalReconciliationQuery.cs` (`ActiveLinks` :18, `LinksQuery` :82, `LoadLinksAsync` :113, `LoadTransactionsAsync` :157, `InvoiceLinesBase` :235/`Linked` :281, `LoadInvoiceLinesAsync` :288 — parâmetro `bool coverage = false`), `SiagroB1.Domain/Dtos/FiscalReconciliationDtos.cs` (`FiscalReconciliationLinkDto`), `SiagroB1.Web/Actions/PurchaseFiscalReconciliations/PurchaseFiscalReconciliationActionsController.cs`, `SiagroB1.Reports/Services/PurchaseFiscalReconciliationReportService.cs` (lê a chave e passa `coverage`), `SiagroB1.Application/Services/PurchaseContracts/PurchaseContractsGetAllocationsByContractService.cs` (`SQL` :143-150 e `LinksSql` :160-170; construtor ganha `IConfiguration? configuration = null`)
- Test: `PurchaseFiscalReconciliations/PurchaseFiscalReconciliationCoverageTests.cs`, `FiscalReconciliationDtoSerializationTests.cs`, `PurchaseContracts/PurchaseContractsGetAllocationsByContractSqlTests.cs`, `Reports/PurchaseFiscalReconciliationReportServiceTests.cs`

**Interfaces (Produces):** `FiscalReconciliationLinkDto` ganha `[JsonPropertyName("Amount")] decimal? Amount`, `[JsonPropertyName("Status")] string? Status` ("Pendente"/"Ativo"), `[JsonPropertyName("ContractCode")] string? ContractCode` — nulos com a chave desligada. Sem mudança de rota nem de EDM. Com a chave ligada (só ela):
- listas leem `PurchaseCoverageRules.Live` (só vínculos com romaneio); `Linked` da linha = Σ kg vivos; a lista de linhas esconde NF de produtor que já tem contranota válida (pelo dado, sem ler o SAP) e mostra a contranota; a NF de produtor sem contranota aparece e o `Save` recusa pelo resolvedor ("Esta NF de produtor ainda não tem contra-nota: registre o plano de cobertura.");
- `SuggestAsync` igual, sobre a estrutura nova;
- `SaveAsync`: permissão; contrato pela regra de "Decisões"; `EnsurePair` → `PurchaseCoverageLinkRules.EnsureAsync`; trava `LockAsync` dos documentos envolvidos; quantidade igual não toca, diferente estorna e recria com `ReplacesLinkKey`, zero estorna com "Removido na conciliação"; R$ proporcional à linha; firmes pela Tarefa 5; teto pelas regras novas;
- `RemoveAsync`: permissão; estorna com "Removido na conciliação" e cancela o firme;
- `ConfirmAsync`/`UnconfirmAsync`: sem mudança [desenho §9];
- aba Entregas: os dois SQL crus trocam `PURCHASE_FISCAL_RECONCILIATIONS` por `FISCAL_COVERAGE_LINKS FCL WITH (NOLOCK)` com `FCL.Side = 1 AND FCL.Status <> 2 AND FCL.PurchaseContractKey = PA.PurchaseContractKey` (`@purchaseContractKey` no `LinksSql`); escolha da variante por `PurchaseCoverageSettings`.
- Controller: `Save` e `Remove` com a chave ligada exigem `CanManageAsync` (403 com `ForbiddenMessage`); com a chave desligada, sem checagem, como hoje [desenho §15.3].

- [ ] **Step 1: testes que falham**: `Key_off_service_is_unchanged` (os testes de `PurchaseFiscalReconciliationServiceTests` e `PurchaseFiscalReconciliationQueryTests` rodados com a chave desligada, sem mudança); com a chave ligada: gravar cria vínculo vivo com contrato e R$; gravar outra quantidade estorna e recria; zero e Remove estornam com o motivo; contranota aceita, produtor recusa "A cobertura desta NF fica na contra-nota {número}: vincule por ela."; romaneio em dois contratos com linha sem contrato recusa com a mensagem de "Decisões"; sem permissão → 403 nas duas ações; DTO serializa os três campos novos; SQL da aba ligado tem `WITH (NOLOCK)` em todo FROM/JOIN novo e filtra `Side`/`Status`; relatório com a chave ligada soma o fiscal pela estrutura nova.
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): conciliação fiscal de compras sobre a cobertura`).

### Task 15: Resumos e ações OData da cobertura de compra

**Files:**
- Create: `SiagroB1.Domain/Dtos/PurchaseCoverageDtos.cs`, `SiagroB1.Application/Services/PurchaseCoverage/PurchaseCoverageSummaryService.cs`, `SiagroB1.Web/Functions/PurchaseCoverage/PurchaseCoverageSummariesController.cs`, `SiagroB1.Web/Actions/PurchaseCoverage/PurchaseCoverageActionsController.cs`
- Modify: `ODataConfigurations.cs` (ao lado de :684-726), `ServiceCollectionExtensions.cs`
- Test: `PurchaseCoverage/PurchaseCoverageSummaryServiceTests.cs`, `PurchaseCoverage/PurchaseCoverageEdmTests.cs`, `PurchaseCoverage/PurchaseCoveragePermissionTests.cs`

**Interfaces (Produces):**
```csharp
// DTOs (ComplexType no EDM)
public class PurchaseCoverageLinkDto { Guid Key; Guid PurchaseInvoiceItemKey; Guid PurchaseInvoiceKey; string InvoiceNumber; string TaxDocument;
    string InvoiceType; Guid PurchaseContractKey; string ContractCode; Guid? StorageTransactionKey; string? StorageTransactionCode;
    decimal Quantity; decimal Amount; FiscalCoverageStatus Status; FiscalCoverageOrigin Origin; DateTime CreatedAt; string CreatedBy;
    DateTime? ReversedAt; string? ReversedBy; string? ReversalReason; Guid? ReplacesLinkKey; string? FirmDocumentCode; }
public class PurchaseCoveragePlanDto { Guid Key; Guid PurchaseInvoiceItemKey; Guid PurchaseContractKey; string ContractCode;
    Guid? StorageTransactionKey; string? StorageTransactionCode; decimal Quantity; decimal Amount; DateTime CreatedAt; string CreatedBy; }
public class PurchaseCoverageLineDto { Guid PurchaseInvoiceItemKey; string ItemCode; string ItemName; string UnitOfMeasureCode;
    decimal? QuantityKg; decimal Amount; decimal LinkedQuantity; decimal LinkedAmount; decimal AvailableQuantity; decimal AvailableAmount;
    Guid? PurchaseContractKey; string? ContractCode; }                        // linked/available: vivos + planos
public class PurchaseCoverageInvoiceDto { bool Enabled; string Carrier /* Self|CounterNote|Plan|None */; string? Refusal;
    Guid? CounterNoteKey; string? CounterNoteNumber; List<PurchaseCoverageLineDto> Lines; List<PurchaseCoverageLinkDto> Links;
    List<PurchaseCoveragePlanDto> Plans; }
public class PurchaseCoverageContractOptionDto { Guid PurchaseContractKey; string Code; string ItemCode; bool IsLineContract; }
public class PurchaseCoverageDeliveryDto { Guid StorageTransactionKey; string Code; DateTime? Date; string TypeName;
    decimal AllocatedQuantity; decimal CoveredQuantity; decimal PendingQuantity; decimal BalanceQuantity; string InvoiceNumbers; }
public class PurchaseCoverageContractDto { Guid PurchaseContractKey; decimal ContractedQuantity; decimal DeliveredQuantity;
    decimal CoveredQuantity; decimal PendingQuantity; decimal BalanceQuantity; decimal ContractOnlyQuantity; decimal? PricePerKg;
    decimal? DeliveredAmount; decimal CoveredAmount; decimal PendingAmount; decimal? BalanceAmount;
    List<PurchaseCoverageDeliveryDto> Deliveries; List<PurchaseCoverageLinkDto> Links; }
// PurchaseCoverageSummaryService(AppDbContext context, IConfiguration configuration, PurchaseCoverageCarrierResolver carriers)
Task<PurchaseCoverageInvoiceDto> ForInvoiceAsync(Guid invoiceKey);                 // Enabled=false e listas vazias com a chave desligada
Task<List<PurchaseCoverageContractOptionDto>> LinkableContractsAsync(Guid lineKey); // fornecedor, aprovado, produto (RequireSameItem)
Task<List<PurchaseCoverageDeliveryDto>> LinkableDeliveriesAsync(Guid lineKey, Guid purchaseContractKey); // alocados, sentido e produto
Task<PurchaseCoverageContractDto> ForContractAsync(Guid purchaseContractKey);
```
OData (rotas declaradas no atributo, como `FiscalCoverageSummariesController`): funções `PurchaseCoverageForInvoice(Key)`, `PurchaseCoverageLinkableContracts(Key)`, `PurchaseCoverageLinkableDeliveries(Key, PurchaseContractKey)`, `PurchaseCoverageForContract(Key)`; ações `PurchaseCoverageCreateLink(PurchaseInvoiceItemKey, PurchaseContractKey, StorageTransactionKey?, Quantity, Amount) → Guid`, `PurchaseCoverageDistribute(Key, StorageTransactionKeys[], Quantities[])`, `PurchaseCoveragePlanSave(…mesmos de CreateLink) → Guid`, `PurchaseCoveragePlanRemove(Key)`. Estorno: a ação existente `FiscalCoverageReverseLink`. Ações exigem `CanManageAsync`; listas paralelas de tamanhos diferentes → 400 "As listas de romaneios e quantidades têm tamanhos diferentes."; parâmetros ausentes → 400 "Parâmetros obrigatórios: PurchaseInvoiceItemKey, PurchaseContractKey, Quantity, Amount.".

Contrato (§12): contratado = `TotalVolume`; entregue = Σ `PurchaseContractAllocation.Volume` (com sinal); coberto = Σ vivos `Active` do contrato, negativo quando a NF é `Return`; pendente idem `Pending`; saldo = entregue − coberto; `ContractOnlyQuantity` = Σ vivos sem romaneio; R$ pela regra de "Decisões". Por entrega: alocado no contrato, coberto, pendente, saldo, NFs (`número-série`, separadas por ", ").

- [ ] **Step 1: testes que falham**: `ForInvoiceAsync` (terceiro → Self com saldo de linha; produtor sem contranota → Plan com planos; produtor com contranota → CounterNote com número, sem ações; chave desligada → `Enabled = false`); contratos oferecidos (outro fornecedor e outro produto fora; `IsLineContract`); entregas oferecidas (romaneio de outro contrato e de sentido oposto fora); contrato com preço R$ 2,00/kg, entregue 30.000 kg, coberto 20.000 kg ativo e 5.000 pendente → saldo 10.000 kg e R$ 20.000,00; contrato PAF/USD → `PricePerKg` nulo e R$ nulos; EDM com as listas exatas de propriedades e parâmetros; matriz de permissão (4 ações × com/sem; ADMIN por papel).
- [ ] **Step 2–4:** falhar, implementar, suíte verde; commit (`feat(invoice): resumos e ações OData da cobertura de compra`).

### Task 16: Frontend — worktree, tipos, rotas e helpers

**Files (em `C:\Projetos\SiagroB1\worktrees\gac-1226-fiscal-coverage-purchase\frontend\webapp`):**
- Create: `helpers/PurchaseCoverageHelpers.ts`, `test/unit/helpers/PurchaseCoverageHelpers.qunit.ts` (importar em `test/unit/unitTests.qunit.ts`)
- Modify: `model/ServerRoutes.ts` (ao lado de :512-520), `helpers/FiscalCoverageHelpers.ts` (`FiscalCoverageOptions` ganha `PurchaseEnabled`; `normalizeCoverageOptions` :304)

- [ ] **Step 0: worktree**: `git -C C:\Projetos\SiagroB1\siagro-b1-frontend worktree add ..\worktrees\gac-1226-fiscal-coverage-purchase\frontend -b feature/gac-1226-fiscal-coverage-purchase main`; `yarn install` dentro dele; `git config --local core.hooksPath .githooks`.

**Interfaces (Produces):**
```ts
export interface PurchaseCoverageLine { PurchaseInvoiceItemKey: string; ItemCode: string; ItemName: string; UnitOfMeasureCode: string;
	QuantityKg: number | null; Amount: number; LinkedQuantity: number; LinkedAmount: number; AvailableQuantity: number;
	AvailableAmount: number; PurchaseContractKey: string | null; ContractCode: string | null; }
export interface PurchaseCoverageLink { /* espelho de PurchaseCoverageLinkDto; Status "Pending"|"Active"|"Reversed" */ }
export interface PurchaseCoveragePlan { /* espelho de PurchaseCoveragePlanDto */ }
export interface PurchaseCoverageInvoice { Enabled: boolean; Carrier: "Self" | "CounterNote" | "Plan" | "None"; Refusal: string;
	CounterNoteKey: string; CounterNoteNumber: string; Lines: PurchaseCoverageLine[]; Links: PurchaseCoverageLink[]; Plans: PurchaseCoveragePlan[]; }
export interface PurchaseCoverageDelivery { /* espelho de PurchaseCoverageDeliveryDto */ }
export interface PurchaseContractCoverage { /* espelho de PurchaseCoverageContractDto */ }
export function normalizePurchaseCoverage(raw: unknown): PurchaseCoverageInvoice;
export function normalizePurchaseContractCoverage(raw: unknown): PurchaseContractCoverage;
export function purchaseCarrierText(c: PurchaseCoverageInvoice): string;
export function purchaseLinkLimits(line: PurchaseCoverageLine): CoverageLinkLimits; // LackQuantity/LackAmount null: vale só o saldo da linha
export function purchaseDistributionPayload(rows: { StorageTransactionKey: string; Quantity: string }[]):
	{ StorageTransactionKeys: string[]; Quantities: number[] };                    // descarta vazias e zero
export function validatePurchaseDistribution(totalQuantity: number, rows: { Quantity: string }[]): string;
export function purchaseContractBoard(c: PurchaseContractCoverage): CoverageBoardRow[]; // Contratado, Entregue, Coberto por NF, Pendente, Saldo
```
Rotas: `purchaseCoverageForInvoice(key)`, `purchaseCoverageLinkableContracts(lineKey)`, `purchaseCoverageLinkableDeliveries(lineKey, contractKey)`, `purchaseCoverageForContract(key)`, `purchaseCoverageCreateLink`, `purchaseCoverageDistribute`, `purchaseCoveragePlanSave`, `purchaseCoveragePlanRemove` (todas `'/odata/<Nome>'`, funções com `(Key=…)`). Textos: `purchaseCarrierText` → "A cobertura desta NF fica na contra-nota {número}." / "NF de produtor sem contra-nota: a escolha fica como plano e vira vínculo ao gerar a contra-nota." / "" (Self). Validação da distribuição: "Informe ao menos uma entrega com kg maior que zero."; "A distribuição passa dos {kg} kg do vínculo.". Quadro sem R$ quando `PricePerKg` é nulo, com a nota "Contrato sem preço em R$: saldo só em kg.".

- [ ] **Step 1: QUnit que falha** para cada função: normalização com campos ausentes; limites com saldo 10.000 kg/R$ 20.000,00 aceitam 10.000,000 e recusam 10.000,002 pela `validateLink` existente; proporção 2.500 kg → R$ 5.000,00 pela `proportionalLinkAmount` existente; payload paralelo na ordem, sem zeros; distribuição acima do total recusa com o texto; quadro com e sem R$.
- [ ] **Step 2: implementar.**
- [ ] **Step 3:** typecheck, lint, QUnit; commit (`feat(invoice): helpers da cobertura fiscal de compra`).

### Task 17: Frontend — "Cobertura fiscal" no Documento de Entrada

**Files:**
- Create: `view/purchaseInvoices/fragments/PurchaseInvoiceFiscalCoverage.fragment.xml`, `view/purchaseInvoices/fragments/PurchaseCoverageLinkDialog.fragment.xml`, `view/purchaseInvoices/fragments/PurchaseCoverageDistributeDialog.fragment.xml`
- Modify: `view/purchaseInvoices/Detail.view.xml` (nova `uxap:ObjectPageSection` depois de "Itens", L148), `controller/purchaseInvoices/Detail.controller.ts`

Comportamento (imitando `SalesInvoiceFiscalCoverage` + `FiscalCoverageSection`, com `new FiscalCoverageSection(view, ServerRoutes.purchaseCoverageForInvoice, normalizePurchaseCoverage, "Não foi possível carregar a cobertura fiscal.")`):
- Seção "Cobertura fiscal", visível com `coverage>/Enabled`. Topo: `purchaseCarrierText`; com contra-nota, link "Abrir contra-nota" e nenhuma ação.
- Tabela de linhas (produto, kg da linha, R$ da linha, vinculado, disponível) com o botão de linha "Vincular saldo" (Self) ou "Planejar cobertura" (Plan), visível com `CanManage` e disponível > 0,001.
- `PurchaseCoverageLinkDialog`: contrato (`Select` de `purchaseCoverageLinkableContracts`, o da linha pré-escolhido), "Só o contrato (entrega ainda não existe)" (`CheckBox`), tabela de entregas do contrato (`purchaseCoverageLinkableDeliveries`) com seleção única, kg e R$ (R$ preenchido por `proportionalLinkAmount` ao mudar o kg), texto de limite; grava em `purchaseCoverageCreateLink` ou `purchaseCoveragePlanSave` e chama `refresh()`; recusa do servidor no `MessageStrip` do diálogo.
- Lista de vínculos (vigentes e estornados, `linkStatusText`): contrato, romaneio, kg, R$, situação, quem/quando, motivo; "Estornar" reusa o fragmento `siagrob1.view.salesInvoices.fragments.CoverageReverseDialog` e `ServerRoutes.fiscalCoverageReverseLink`; "Distribuir nas entregas" só em vínculo vivo sem romaneio, abre `PurchaseCoverageDistributeDialog` (entregas do contrato, kg por linha, `validatePurchaseDistribution`, `purchaseDistributionPayload`).
- Lista de planos (Plan): contrato, romaneio, kg, R$, "Remover" (`purchaseCoveragePlanRemove`).
- Trava de clique duplo como `runCoverageAction` do Documento de Saída.

- [ ] **Step 1:** QUnit da lógica nova que sair do controller (estado inicial do diálogo a partir da linha e do contrato da linha).
- [ ] **Step 2: implementar.**
- [ ] **Step 3: conferir no navegador** (ambiente da Tarefa 19): vincular com romaneio, só contrato, distribuir, estornar com motivo, plano no produtor e o aviso na NF do produtor com contranota; usuário sem permissão não vê botões; STANDALONE sem a seção.
- [ ] **Step 4:** typecheck, lint, QUnit; commit (`feat(invoice): seção de cobertura fiscal no documento de entrada`).

### Task 18: Frontend — conciliação, contrato de compra e Integração SAP

**Files:**
- Modify: `view/purchaseFiscalReconciliations/fragments/LinksDialog.fragment.xml`, `controller/purchaseFiscalReconciliations/Main.controller.ts` (`onRemoveLink` :~223), `types/PurchaseFiscalReconciliation.ts`, `view/purchaseContracts/fragments/PurchaseContractAllocations.fragment.xml`, o controller que abre a aba (`controller/purchaseContracts/PurchaseContractsBaseController.ts`, perto de :1498), `view/sapIntegrationSettings/Main.view.xml`, `controller/sapIntegrationSettings/Main.controller.ts`, `helpers/SapIntegrationSettingsHelpers.ts`
- Create: `view/purchaseContracts/fragments/PurchaseContractFiscalCoverage.fragment.xml`

Comportamento:
- Conciliação: no diálogo de vínculos, colunas "R$", "Situação" e "Contrato" visíveis quando o vínculo traz `Amount` não nulo (chave ligada). Nesse modo o botão de linha vira "Estornar": abre o fragmento `siagrob1.view.salesInvoices.fragments.CoverageReverseDialog` (motivo obrigatório) e chama `ServerRoutes.fiscalCoverageReverseLink` (ramo de compra da Tarefa 7); com a chave desligada segue "Remover" de hoje. Gravar com zero no diálogo de vínculo continua estornando com "Removido na conciliação" [desenho §9]. 403 mostra a mensagem do servidor.
- Contrato de compra: painel "Cobertura fiscal" acima da tabela de entregas, visível com `PurchaseEnabled`, com `purchaseContractBoard` e a lista de NFs do contrato (número, chave, tipo, situação, valor) por `purchaseCoverageForContract`; botão de linha na entrega abre a lista das NFs dela.
- Integração SAP: "Cobertura fiscal de compra" (`Switch`) e "Início da cobertura de compra" (`DatePicker`), habilitados só com a cobertura fiscal ligada; gravados por `SapIntegrationSettingsSave`; `invalidateFiscalCoverageOptions()` depois de gravar.

- [ ] **Step 1:** QUnit dos helpers de Integração SAP alterados (montagem do corpo com os dois campos novos; data `yyyy-MM-dd`).
- [ ] **Step 2: implementar.**
- [ ] **Step 3: conferir no navegador**: ligar a chave sem data recusa com a mensagem do servidor; conciliação mostra R$/situação/contrato e remove com motivo; contrato mostra o quadro com e sem R$.
- [ ] **Step 4:** typecheck, lint, QUnit; commit (`feat(invoice): conciliação, contrato e configuração da cobertura de compra`).

### Task 19: Verificação de ponta a ponta

**Files:**
- Create: `docs/superpowers/verification/2026-12-24-gac-1226-fiscal-coverage-purchase-a1.md`

- [ ] **Step 1:** suíte inteira: `dotnet build SiagroB1.sln` sem erros; `SiagroB1.Application.Tests` e `SiagroB1.Fiscal.Tests`; frontend `yarn ts-typecheck`, `yarn lint`, `yarn test` (a falha antiga do QUnit `PaymentReleaseExportHelpers` é conhecida).
- [ ] **Step 2: SQL Server real.** Em cópias locais novas do banco de desenvolvimento (App e Common; nunca o banco compartilhado), aplicar as duas migrations com `--connection` explícito e conferir:
  1. CHECK: inserir à mão um vínculo de compra com `SalesContractKey` preenchido e um de venda sem `DeliveryItemKey` → os dois recusados; ajuste contábil de venda (sem linha) aceito.
  2. Índices: dois vínculos de compra `System` vivos em linhas diferentes gravam; o mesmo par duas vezes recusa; dois vínculos `System` de venda continuam únicos.
  3. Trava: duas gravações simultâneas de "Vincular saldo" na mesma linha → uma recusa com `BusyMessage`, o teto não estoura.
  4. Toda consulta listada nos relatórios das Tarefas 1, 4, 13, 14 e 15 roda sem exceção de tradução, com contagens iguais às do InMemory (inclusive `Live`, `Linked`, os dois SQL crus, a conversão e `ForContractAsync`).
  5. Cascata do plano ao excluir a linha do produtor; FK Restrict ao excluir documento com vínculo estornado é barrada antes pela guarda.
- [ ] **Step 3: SAP de mentira local** (material e ambiente: §Ambiente de `docs/superpowers/verification/2026-12-22-gac-1226-fiscal-adjustments-part-a.md`; o stub espelha o cadastro real). Pelo navegador, em SAPB1:
  1. ligar a chave sobre uma conciliação existente → conversão (contagem no log), firmes ligados pela mesma chave;
  2. NF de terceiro: vincular com romaneio e só contrato, confirmar (lança no stub) → `Active` e firme; distribuir; estornar com motivo;
  3. produtor rural: plano → "Gerar contra-nota" → vínculos `Pending` na contranota → autorização simulada → `Active`, firme pela linha do produtor;
  4. estornar a confirmação e cancelar no stub → `Reversed` com os motivos certos, firmes cancelados;
  5. RE8: excluir alocação, trocar fornecedor e cancelar romaneio com NF vinculada → recusas com a mensagem; depois de estornar, passam;
  6. conciliação: gravar, regravar outra quantidade, remover; aba Entregas e quadro do contrato;
  7. chave desligada (outra cópia): conciliação e aba Entregas iguais à `main`; STANDALONE (cópia): nada novo.
- [ ] **Step 4:** conferência real na `SBO_YOKOTOBI_YJ_TST` **só com autorização do usuário pedida na hora**; sem ela, registrar como não feita.
- [ ] **Step 5:** escrever o documento de verificação com cada item e o resultado (inclusive o que não passou ou não foi feito); commit (`docs(invoice): verificação da cobertura de compra A1`).
- [ ] **Step 6:** revisão final do branch inteiro (superpowers:requesting-code-review) e `superpowers:finishing-a-development-branch`. Merge, push, versão e deploy são do usuário.

## Pontos para o usuário conferir

1. A chave de compra não desliga depois do primeiro vínculo de compra (e, com ela ligada, a cobertura de venda também não desliga).
2. Firme do vínculo na contranota aponta o documento do produtor (número e chave dele), não a contranota.
3. RE8 recusa também devolução (9) e quebra de descarga (16), inclusive ao reabrir a Conferência de Entregas; e só olha o contrato da alocação removida.
4. Contranota cancelada: os vínculos estornam e o plano não volta; vincula-se de novo na contranota nova.
5. Contrato PAF, em USD ou com unidade sem fator mostra o saldo só em kg.
6. A conversão só roda ao gravar a tela de Integração SAP com a chave ligada (não há rodada automática); falha vai para o log.
7. Na conciliação com a chave ligada, romaneio alocado em mais de um contrato e linha sem contrato recusa: vincula-se pelo Documento de Entrada.
8. A seção "Cobertura fiscal" aparece só no detalhe do Documento de Entrada, não na criação (a criação pelo XML é da A2).
