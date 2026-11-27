# GAC-1226 fatia 0 — Desligar o vínculo de NF do SAP e reabilitar "Informar Nota Fiscal" — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

> **Mudança de 27/11/2026 (usuário):** isto **não é mais entrega própria**. As tarefas abaixo são executadas como
> a primeira parte do plano da fatia 1, no mesmo branch, e saem junto com ela. Duas correções valem sobre o texto
> abaixo: (1) no diálogo de "Faturar" em SAPB1 o seletor "Tipo de documento" fica visível com "NF-e" e
> "Outros / Sem NF" (Task 3, Step 4: seletor e rótulo visíveis quando `TaxLocked === true` **ou** `SapMode === true`; padrão "NF-e"); (2) o aviso de
> SAPB1 no diálogo é removido, sem texto novo no lugar.

**Goal:** Em SAPB1, tirar de cena o vínculo de NF do SAP (telas e ações) e devolver ao usuário a digitação de número, série e chave pelo "Informar Nota Fiscal".

**Architecture:** Desliga sem apagar: os serviços, entidades e tabelas do vínculo e da divergência ficam intactos; as quatro ações OData recusam na entrada do controller e a tela da carga esconde botões e a tabela de divergências por uma constante única. O "Faturar" em SAPB1 volta ao comportamento anterior ao GAC-1226 (documento NF-e sem número). O diálogo "Informar Nota Fiscal" é restaurado do histórico do frontend.

**Tech Stack:** .NET 10 / xUnit (`SiagroB1.Application.Tests`), OpenUI5 + TypeScript / QUnit.

**Spec:** `docs/superpowers/specs/2026-11-26-gac-1226-sap-sales-invoice-issuance-design.md`, seção 2A. Só essa seção; as seções 3 a 13 são a fatia 1 e ficam fora.

## Global Constraints

- Dois repositórios, dois commits por tarefa quando ela toca os dois: `siagro-b1-backend` e `siagro-b1-frontend`. Nunca `git push`. Nunca merge na `main` (decisão do usuário).
- Trabalhar em worktrees próprios, branch `feature/gac-1226-disable-sap-link`:
  - backend: criar de `feature/gac-1226-sap-document-issuance` (é a `main` + a spec e este plano) em `C:\Projetos\SiagroB1\worktrees\gac-1226-disable-link\backend`;
  - frontend: criar de `main` em `C:\Projetos\SiagroB1\worktrees\gac-1226-disable-link\frontend`, com `yarn install` próprio (não usar junction de `node_modules`).
  - As pastas principais `siagro-b1-backend` e `siagro-b1-frontend` não são tocadas.
- Conferir `git branch --show-current` antes de cada commit; `git add` em todo arquivo novo logo após criá-lo.
- Mensagem de commit: `tipo(escopo): descrição em pt-BR` + `Refs: GAC-1226` + `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`. Escopos válidos aqui: `sap`, `invoice`, `shipment`.
- Identificadores em inglês; texto de tela e mensagens de erro em pt-BR.
- Nenhuma migration. Nenhuma mudança de comportamento em STANDALONE.
- Não apagar serviços, entidades, tabelas nem testes do vínculo ou da divergência.
- Texto exato da recusa: `Vínculo de NF do SAP desativado.`

## Review Focus

1. Frontend antigo em cache manda `TaxDocumentKind: "Other"` no "Faturar" em SAPB1 → o backend respeita o que veio (documento nasce "Outro"), sem erro. Teste na Task 1.
2. "Informar Nota Fiscal" em documento que ainda carrega vínculo antigo (`SapDocEntry` preenchido, só em cópias de teste) → o backend já recusa (`SalesInvoiceNfeLock.EnsureManualTaxDocument`); a tela mostra a mensagem e não fecha o diálogo. Conferir na Task 4 (navegador).
3. Número e série repetidos na mesma filial ao informar a NF → mensagem da trava de duplicidade, nada gravado. Já coberto por `SalesInvoicesSetDocumentNumberServiceTests`; conferir que continua verde na Task 1.
4. STANDALONE: o botão "Informar Nota Fiscal" não aparece e o "Faturar" não muda. Teste QUnit na Task 3 e conferência na Task 4.
5. Carga já faturada por vínculo em cópia de teste: sem o botão "Desvincular", a saída é cancelar ou excluir o documento. Aceito (não há dado assim em produção); registrar no resumo final.

---

### Task 1: Backend — "Faturar" em SAPB1 volta a gerar documento NF-e sem número

**Files:**
- Modify: `SiagroB1.Application/Services/ShipmentBilling/ShipmentBillingCreateSalesInvoiceService.cs:83-96`
- Test: `SiagroB1.Application.Tests/ShipmentLoads/ShipmentLoadBillingServiceTests.cs` (casos em torno das linhas 242-247, 418 e 428)

**Interfaces:**
- Produces: em SAPB1, sem `sapLink`, o serviço não altera `TaxDocumentKind`, `WithoutTaxDocument`, `TaxDocumentNumber`, `TaxDocumentSeries` nem `ChaveNFe` recebidos. Com `sapLink` (caminho que fica sem chamador), o comportamento atual é mantido.

- [ ] **Step 1: Reescrever os testes que hoje afirmam a coerção**

Nos casos de `ShipmentLoadBillingServiceTests` que montam o serviço em modo SAPB1 sem vínculo e afirmam `TaxDocumentKind.Other` / `WithoutTaxDocument == true`, trocar as afirmações (e renomear os testes para dizer o comportamento novo):

```csharp
// Faturar manual em SAPB1, payload com TaxDocumentKind = Nfe e sem número
Assert.Equal(TaxDocumentKind.Nfe, saved.TaxDocumentKind);
Assert.False(saved.WithoutTaxDocument);
Assert.Null(saved.TaxDocumentNumber);
Assert.Null(saved.TaxDocumentSeries);
Assert.Null(saved.ChaveNFe);
```

Acrescentar um caso para o Review Focus 1:

```csharp
[Fact]
public async Task Billing_in_sapb1_keeps_document_kind_sent_by_the_client()
{
    // payload com TaxDocumentKind = Other e WithoutTaxDocument = true (tela antiga em cache)
    Assert.Equal(TaxDocumentKind.Other, saved.TaxDocumentKind);
    Assert.True(saved.WithoutTaxDocument);
}
```

O `[Theory]` da linha 428 (`[InlineData(true, TaxDocumentKind.Other)]`) passa a esperar `TaxDocumentKind.Nfe` no caso SAPB1.

- [ ] **Step 2: Rodar e ver falhar**

Run: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~ShipmentLoadBillingServiceTests"`
Expected: FAIL nos casos alterados (`Expected: Nfe, Actual: Other`). Procurar `error CS` na saída antes de confiar no resumo.

- [ ] **Step 3: Remover a coerção do faturamento manual**

Em `ExecuteAsync`, o bloco `if (isSapB1) { ... }` passa a agir só quando `sapLink is not null` (define `TaxDocumentKind = Nfe` e `WithoutTaxDocument = false`). O ramo `sapLink is null` some. Atualizar o comentário: em SAPB1 o documento nasce sem número e recebe a NF pelo "Informar Nota Fiscal" (GAC-1226 fatia 0).

- [ ] **Step 4: Rodar e ver passar, e conferir os vizinhos**

Run: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~ShipmentLoadBillingServiceTests|FullyQualifiedName~SalesInvoicesSetDocumentNumberServiceTests|FullyQualifiedName~ShipmentLoadsLinkSapInvoiceServiceTests|FullyQualifiedName~SalesInvoicesShipmentBillingFiscalToleranceTests"`
Expected: PASS em todos.

- [ ] **Step 5: Commit**

`fix(invoice): fature em SAPB1 sem forçar documento sem NF` — corpo: o vínculo foi desligado e a NF volta a ser informada à mão.

### Task 2: Backend — as quatro ações do vínculo recusam

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapInvoiceLinkFeature.cs`
- Modify: `SiagroB1.Web/Actions/ShipmentLoads/ShipmentLoadsLinkSapInvoiceController.cs`
- Modify: `SiagroB1.Web/Actions/ShipmentLoads/ShipmentLoadsUnlinkSapInvoicesController.cs`
- Modify: `SiagroB1.Web/Functions/ShipmentLoads/ShipmentLoadsGetLinkableSapInvoicesController.cs`
- Modify: `SiagroB1.Web/Functions/ShipmentLoads/ShipmentLoadsGetSapLinkPreviewController.cs`

**Interfaces:**
- Produces: `public static class SapInvoiceLinkFeature { public const bool Enabled = false; public const string DisabledMessage = "Vínculo de NF do SAP desativado."; }`

- [ ] **Step 1: Criar `SapInvoiceLinkFeature`** com as duas constantes acima e um comentário de uma linha apontando a spec (seção 2A) e dizendo que os serviços continuam no código.

- [ ] **Step 2: Recusar na entrada de cada controller**

Primeira instrução de cada um dos quatro métodos de ação/função:

```csharp
if (!SapInvoiceLinkFeature.Enabled)
    return BadRequest(SapInvoiceLinkFeature.DisabledMessage);
```

Os serviços não mudam; os testes de serviço continuam valendo. (O compilador vai avisar código inalcançável: suprimir com `#pragma warning disable CS0162` em volta do método, não apagar o corpo.)

- [ ] **Step 3: Compilar**

Run: `dotnet build SiagroB1.sln`
Expected: `0 Erro(s)`.

- [ ] **Step 4: Rodar a suíte inteira do Application**

Run: `dotnet test SiagroB1.Application.Tests`
Expected: PASS, mesma contagem de antes da Task 1 mais o caso novo. A conferência HTTP das quatro ações fica na Task 4.

- [ ] **Step 5: Commit**

`feat(sap): desligue as ações do vínculo de NF do SAP`

### Task 3: Frontend — esconder o vínculo, ajustar o "Faturar" e restaurar "Informar Nota Fiscal"

**Files:**
- Modify: `webapp/helpers/SapInvoiceLinkHelpers.ts`
- Modify: `webapp/controller/shipmentLoads/Detail.controller.ts` (~linhas 251-265 e a ligação da tabela de divergências)
- Modify: `webapp/view/shipmentLoads/Detail.view.xml` (botões ~39-49; seção de divergências ~582-640)
- Modify: `webapp/helpers/ShipmentBillingDialog.ts:209` e o comentário das linhas 78-81
- Modify: `webapp/view/shipmentBilling/fragments/Billing.fragment.xml:174-179`
- Modify: `webapp/helpers/NfeHelpers.ts`
- Modify: `webapp/controller/salesInvoices/Main.controller.ts`
- Modify: `webapp/view/salesInvoices/Main.view.xml`
- Create (restaurar): `webapp/view/salesInvoices/fragments/NotaFiscalDialog.fragment.xml`
- Test: `webapp/test/unit/helpers/NfeHelpers.qunit.ts`, `webapp/test/unit/helpers/SapInvoiceLinkHelpers.qunit.ts`

**Interfaces:**
- Produces: `export const SAP_INVOICE_LINK_ENABLED = false;` em `SapInvoiceLinkHelpers.ts`; `isManualTaxDocumentBlocked(nfeStatus, taxLocked, invoiceType, isNfeReturn?, taxDocumentKind?)` e `isEmittedNfeStatus(nfeStatus?)` de volta em `NfeHelpers.ts`.

O commit `c9cd231` do frontend removeu o "Informar Nota Fiscal"; o estado anterior está em `7eb7122`. Usar `git show 7eb7122:<caminho>` como fonte, não reescrever de memória.

- [ ] **Step 1: Testes QUnit que falham**

Em `NfeHelpers.qunit.ts`, restaurar de `7eb7122` o módulo `"NfeHelpers - Informar Nota Fiscal manual"`. Em `SapInvoiceLinkHelpers.qunit.ts`, acrescentar:

```ts
QUnit.test("vínculo de NF do SAP está desligado", (assert) => {
  assert.strictEqual(SAP_INVOICE_LINK_ENABLED, false);
  assert.strictEqual(canUnlinkSapInvoices("Invoiced", true), false, "sem botão de desvincular mesmo em SAPB1");
});
```

- [ ] **Step 2: Rodar e ver falhar**

Run: `yarn ts-typecheck`
Expected: erro de símbolo inexistente (`isManualTaxDocumentBlocked`, `SAP_INVOICE_LINK_ENABLED`).

- [ ] **Step 3: Desligar o vínculo na carga**

- `SapInvoiceLinkHelpers.ts`: exportar a constante; `canUnlinkSapInvoices` devolve `false` quando ela é `false`.
- `Detail.controller.ts`: `/sapInvoiceLinkVisible` passa a ser `sapMode && SAP_INVOICE_LINK_ENABLED`; a tabela de divergências só é ligada a `SalesInvoiceDivergences` quando a constante é `true` (nenhuma requisição com ela desligada).
- `Detail.view.xml`: a seção de divergências passa a depender de `ui>/sapInvoiceLinkVisible` no lugar de `ui>/sapMode`. Botões e handlers ficam no arquivo.

- [ ] **Step 4: "Faturar" em SAPB1**

- `ShipmentBillingDialog.ts:209`: `TaxDocumentKind: "Nfe"` nos dois modos; atualizar o comentário de `SapMode`.
- `Billing.fragment.xml`: trocar o texto do aviso de SAPB1 para `Com integração SAP, a nota fiscal é emitida no SAP. Depois de faturar, use Informar Nota Fiscal na lista de Documentos de Saída.` e o comentário XML acima dele (sem `--` dentro do comentário).

- [ ] **Step 5: Restaurar "Informar Nota Fiscal"**

- `NfeHelpers.ts`: as duas funções, idênticas às de `7eb7122`.
- `NotaFiscalDialog.fragment.xml`: arquivo de `7eb7122`, sem alteração; `git add`.
- `Main.controller.ts`: de `7eb7122`, os métodos `onNotaFiscal`, `onWithoutTaxDocumentSelect`, `openNotaFiscalDialog`, `onCloseNotaFiscalDialog`, `onChaveNFeLiveChange`, `onNotaFiscalConfirm`, `onNotaFiscalClear`, `sendDocumentNumber` e seus imports, encaixados no controller atual (que mudou desde então: manter o que existe hoje).
- `Main.view.xml`: botão `<Button type="Transparent" text="Informar Nota Fiscal" press=".onNotaFiscal" visible="{= ${path: 'ui>/sapMode', targetType: 'any'} === true }"/>` na mesma barra de onde saiu; no `$select` da tabela, acrescentar `WithoutTaxDocument,BranchCode,IsNfeReturn` aos campos atuais (o diálogo lê do contexto da linha e a coluna pode estar oculta).

- [ ] **Step 6: Rodar tudo**

Run: `yarn ts-typecheck && yarn lint && yarn test`
Expected: sem erros de tipo e de lint; QUnit verde; portões de cobertura atendidos.

- [ ] **Step 7: Commit**

`feat(invoice): devolva o Informar Nota Fiscal em SAPB1 e esconda o vínculo`

### Task 4: Conferência no navegador, pelo caminho do usuário

**Files:** nenhum arquivo de produto. Se a conferência achar defeito, corrigir na tarefa dona do código, com teste.

Ambiente: bancos locais de cópia `IDX_SIAGRO_DEV_GAC1226` / `IDX_SIAGRO_COMMON_GAC1226` e SAP de mentira `STUB_SBO_GAC1226` / `STUB_INVONE_GAC1226`, subindo Web e Gateway dos worktrees com `--no-launch-profile --urls` e as variáveis `ConnectionStrings__SiagroDB/SiagroCommon/SapDB/SapCommon/SapFiscalAddonDB` apontando para localhost; frontend do worktree com `npx ui5 serve --port <livre>`. Nunca a produção. Encerrar processos pelo PID.

- [ ] **Step 1: SAPB1 — carga.** Abrir uma carga Normal aberta com saldo: os botões "Vincular NF do SAP" e "Desvincular NFs do SAP" e a seção de divergências não aparecem; nenhuma requisição a `SalesInvoiceDivergences` na rede.
- [ ] **Step 2: SAPB1 — faturar.** "Faturar" a carga: o aviso novo aparece; o documento criado é do tipo NF-e, Confirmado, sem número (conferir no banco: `TaxDocumentKind = 0`, `WithoutTaxDocument = 0`, número nulo).
- [ ] **Step 3: SAPB1 — informar NF.** Na lista de Documentos de Saída, selecionar o documento, "Informar Nota Fiscal", gravar número, série e chave de 44 dígitos: a linha mostra a NF. Repetir o mesmo número e série em outro documento da filial: mensagem de duplicidade, nada gravado. Num documento com `SapDocEntry` preenchido (cópia): mensagem de recusa, diálogo continua aberto.
- [ ] **Step 4: SAPB1 — ações desligadas.** Com sessão autenticada, `POST /odata/ShipmentLoadsLinkSapInvoice` e as outras três respondem 400 com `Vínculo de NF do SAP desativado.`
- [ ] **Step 5: STANDALONE.** Com `Erp=STANDALONE` (`CEAGUI_SIAGRO_DEV`): lista de Documentos de Saída sem o botão; diálogo de "Faturar" sem o aviso e sem mudança.
- [ ] **Step 6: Registrar** no resumo final o que foi visto em cada passo e o que não pôde ser conferido.

## Depois do plano

Sem merge nem push: o usuário decide. No deploy, backend e frontend sobem juntos e não há migration. A versão do frontend (`package.json`) é ajustada no momento do merge, seguindo a convenção do projeto.
