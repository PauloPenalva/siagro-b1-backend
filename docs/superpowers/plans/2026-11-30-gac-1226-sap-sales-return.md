# GAC-1226 fatia 2: devolução confirmada primeiro, nota depois — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Nos dois modos, a devolução de venda é confirmada antes da nota (movimenta o saldo), a nota é emitida ou informada depois, um relatório lista as pendentes; em SAPB1 a nota de crédito é criada/escriturada no SAP pela Service Layer.

**Architecture:** Parte A (comum): a recusa de carga passa a ter um só caminho de conclusão e a devolução ganha o estado derivado "nota pendente", com duas saídas excludentes (emissão própria pelo `ISalesInvoiceNfeIssuer` a partir de documento Confirmado; nota informada por um serviço novo) e um relatório no `SiagroB1.Reports`. Parte B (SAPB1): a máquina da fatia 1 (esboço → efetivação → sincronização → TaxPlus) é generalizada de nota de saída para nota de crédito por um tipo de documento do SAP, sem duplicar serviços.

**Tech Stack:** .NET 10, EF Core (SQL Server; testes InMemory), B1SLayer, FastReport, xUnit; OpenUI5 + TypeScript.

**Spec:** `docs/superpowers/specs/2026-11-30-gac-1226-sap-sales-return-design.md` (seções 3, 4 e 4.1 são fatos lidos no código e no SAP real; leia antes de qualquer tarefa).

## Global Constraints

- Identificadores em inglês; texto para o usuário e comentários em pt-BR.
- Regra única: a devolução **confirma primeiro** e é a confirmação que movimenta saldo (carga, contrato, armazém). A autorização da NF-e ou a nota informada **nunca** movimentam saldo de novo.
- Uma devolução tem no máximo uma nota: emitida (NF-e própria) **ou** informada (do cliente). Com NF-e em processamento/autorizada não se informa; com nota informada não se transmite.
- Recusas `ShipmentLoadRefusalStatus.Pending` já existentes continuam concluindo pelo código atual (`ShipmentLoadRefusalCompleteService`, "Cancelar Recusa"): nenhum desses caminhos é removido.
- Devolução confirmada sem nota fica fora de livros fiscais, SPED e estoque fiscal até a nota existir.
- Chave de acesso informada: 44 dígitos, dígito verificador módulo 11 válido, modelo `55` (posições 21–22), série (23–25) e número (26–34) iguais aos digitados, e CNPJ emitente (7–20) igual ao CNPJ do cliente quando o cadastro tem CNPJ.
- SAP — nota própria: `Drafts` com `DocObjectCode = "oCreditNotes"`, `SequenceCode` = `Branch.SapNfSequenceCode`, linhas `BaseType 13`, `BaseEntry` = `SapDocEntry` da venda, `BaseLine`, `Quantity`, `Usage`, `WarehouseCode`. Não mandar `ItemCode` nem preço na linha baseada.
- SAP — nota do cliente: `SequenceCode -2`, `SequenceSerial` = número, `SeriesString` = série, `SequenceModel "39"`, `TaxDate` = data de emissão, `U_ChaveAcesso` = chave, linhas com `ItemCode`, `Quantity`, `UnitPrice`, `Usage`, `WarehouseCode`, sem base. `U_ChaveAcesso` já existe no SAP: nenhum campo de usuário é criado.
- SAP — referência: `Comments` começa com `SIAGRO <ref> DOC <nº> …` (mesmo formato da fatia 1).
- TaxPlus: lote da nota de crédito = `<entidade>` + `14` + `<DocEntry>`; nota de saída continua `13`.
- `ORIN` de estorno (`CANCELED = 'C'` / `CancelStatus csCancellation`) nunca é tratada como a nota da devolução.
- Em SAPB1 o acompanhamento de nota só vale para devolução cuja venda de origem foi emitida pelo Siagro no SAP (`SapDraftEntry` e `SapDocEntry`).
- Token, senha da Service Layer e connection strings nunca em log, exceção, teste ou repositório.
- Migration nova leva o rodapé `DB: <NomeDaMigration>` no commit; migration não altera linha existente.
- Tela nova de relatório exige migration de item de menu (padrão das telas existentes).
- Commits: convenção do `CLAUDE.md`, rodapés `Refs: GAC-1226`, `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`, `Claude-Session: https://claude.ai/code/session_01GhxoamzPxRrQhuYkAPmsaG`. Conferir o branch (`feature/gac-1226-sap-sales-return`) antes de cada commit; `git add` em todo arquivo novo; nunca `git push`.
- Testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`. Teste existente só muda onde este plano muda o comportamento, e cada mudança é listada no relatório da tarefa.
- Nenhuma tarefa de implementação chama SAP, Service Layer ou TaxPlus reais; só a Task 15.

## Review Focus

1. **Saldo em dobro.** Devolução confirmada na recusa e depois autorizada: a autorização não pode reconfirmar nem reaplicar o destino da recusa. Esperado: saldo da carga igual antes e depois da autorização (Tasks 2 e 3).
2. **Recusa pendente legada.** Uma recusa `Pending` criada antes do deploy, com devoluções Pendentes, ainda conclui quando a NF-e autoriza e ainda pode ser cancelada (Task 2).
3. **Desfazer depois que o físico andou.** Cancelar devolução com nota pendente de uma recusa cujo grão já foi reembarcado: vale a regra existente (mantém os efeitos e cria a substituta), não um estorno cego (Task 5).
4. **Chave digitada errada.** Chave com DV inválido, de outro cliente, de outro número/série, ou já usada em outro documento: recusa com mensagem específica, nada gravado (Task 4).
5. **Falha do SAP no meio da troca de esboço** ("Informar Nota Fiscal" em SAPB1): nunca dois esboços vivos, nunca nota gravada no Siagro sem nota de crédito efetivada (Task 12).

---

## Parte A — comum aos dois modos

### Task 1: Estado "nota pendente" e dados da nota informada

**Files:**
- Modify: `SiagroB1.Domain/Entities/SalesInvoice.cs`
- Create: `SiagroB1.Application/Services/SalesInvoices/SalesReturnTaxDocument.cs`
- Create: migration `AddSalesReturnInformedTaxDocument` (AppDbContext) em `SiagroB1.Migrations`
- Modify: `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` (campos novos + propriedade calculada, seguindo como `SapCancelPending`/outras calculadas são expostas)
- Test: `SiagroB1.Application.Tests/SalesInvoices/SalesReturnTaxDocumentTests.cs`

**Interfaces — Produces:**

```csharp
// SalesInvoice
public bool TaxDocumentIssuedByThirdParty { get; set; }        // nota informada (emissão do cliente)
public DateTime? TaxDocumentIssueDate { get; set; }            // data de emissão informada

public enum SalesReturnTaxDocumentState { NotTracked, Pending, Processing, Rejected, Issued, Informed }

public static class SalesReturnTaxDocument
{
    /// Estado da nota da devolução. NotTracked: não é devolução marcada para nota (IsNfeReturn) ou está cancelada.
    public static SalesReturnTaxDocumentState StateOf(SalesInvoice invoice);
    public static bool IsPending(SalesInvoice invoice);          // Pending ou Rejected, com InvoiceStatus Confirmed
    /// Mesmo critério de IsPending como expressão traduzível para SQL (relatório e listas).
    public static Expression<Func<SalesInvoice, bool>> PendingExpression { get; }
    public const string PendingLabel = "Nota pendente";
}
```

Regra de `StateOf` para `IsNfeReturn && InvoiceStatus != Cancelled`: `TaxDocumentIssuedByThirdParty` → `Informed`; `NfeStatus.Authorized` → `Issued`; `Processing` → `Processing`; `Rejected`/`Denied` → `Rejected`; senão `Pending`.

- [ ] **Step 1: testes que falham** — uma linha por estado da regra acima; `IsPending` falso para devolução Pendente (não confirmada), verdadeiro para Confirmada sem nota e para Confirmada rejeitada; `PendingExpression` aplicado a uma lista InMemory devolve os mesmos documentos que `IsPending`.
- [ ] **Step 2: ver falhar.** - [ ] **Step 3: implementar** (entidade, classe, migration só com as duas colunas, EDM).
- [ ] **Step 4: ver passar**; `dotnet build SiagroB1.sln`; testes de EDM existentes (`~Edm`).
- [ ] **Step 5: commit** `feat(invoice): estado de nota pendente na devolução de venda` com `DB: AddSalesReturnInformedTaxDocument`.

### Task 2: Recusa de carga com um só caminho de conclusão

**Files:**
- Modify: `SiagroB1.Application/Services/ShipmentLoads/ShipmentLoadsRefuseService.cs`
- Create: `SiagroB1.Application/Services/ShipmentLoads/RefusalTaxDocumentRule.cs`
- Modify: `SiagroB1.Application/Services/Taxes/NfeIssuanceGate.cs`
- Test: `SiagroB1.Application.Tests/ShipmentLoads/ShipmentLoadsRefuseConfirmFirstTests.cs` (+ ajustes justificados nos testes da recusa em dois tempos)

**Interfaces:**
- Consumes: `SalesInvoiceNfeReturnBuilder.BuildAsync`, `SalesInvoicesCreateService`, `SalesInvoicesConfirmService`, `ShipmentLoadRefusalEffectsService`.
- Produces:

```csharp
public class RefusalTaxDocumentRule(TaxCalculationGate taxGate, NfeIssuanceGate issuanceGate)
{
    /// A devolução deste documento nasce marcada para nota? STANDALONE: filial que emite + origem com NF-e (regra
    /// atual de IsNfeRefusal). SAPB1: filial ligada + origem emitida pelo Siagro no SAP (SapDraftEntry e SapDocEntry)
    /// com NF-e autorizada.
    public Task<bool> TracksTaxDocumentAsync(SalesInvoice origin);
    public const string MixedMessage = "Recuse separadamente os documentos com NF-e e os documentos de outro tipo.";
}
```

`NfeIssuanceGate.IsActiveForDocumentAsync` em SAPB1 passa a aceitar também `isNfeReturn == true` (a origem é conferida pela regra acima na criação).

Comportamento novo de `ExecuteAsync`: não chama mais `RegisterDeferredAsync` para recusas novas. Para documentos em que `TracksTaxDocumentAsync` é verdadeiro, a devolução é montada pelo `SalesInvoiceNfeReturnBuilder` (mesmas validações de origem autorizada de hoje), criada com `nfeReturn: true`, **confirmada** na mesma transação e ligada a um `ShipmentLoadRefusal` gravado já com status concluído (mesmos campos que a conclusão grava hoje). Efeitos de destino aplicados uma vez, pelo mesmo `effects.ApplyAsync`. A carga não entra em `RefusalPending`. Mistura de documentos com e sem nota: `MixedMessage`. Demais documentos: caminho síncrono inalterado. `RegisterDeferredAsync` e a conclusão diferida ficam no código só para o legado (não são mais alcançados por recusa nova; remover apenas o que ficar morto sem afetar recusa `Pending` existente).

A confirmação da devolução marcada para nota não pode exigir NF-e: revisar em `SalesInvoicesConfirmService` (linha ~173, `invoice.IsNfeReturn && …`) e em `SalesInvoiceNfeLock`/`SalesInvoiceNfeReturnLock` as guardas que hoje só deixam a devolução própria confirmar pela emissão, e liberá-las para a confirmação direta.

- [ ] **Step 1: testes que falham:**
  - STANDALONE, filial que emite, venda com NF-e autorizada: recusa total → devolução `Confirmed`, `IsNfeReturn`, `NfeStatus.None`, `SalesReturnTaxDocument.IsPending`; carga **não** `RefusalPending`; saldo da carga devolvido; `ShipmentLoadRefusal` concluído ligado à devolução; destino Armazém cria o romaneio de retorno.
  - Mesma recusa parcial (parte da quantidade): quantidades e saldo proporcionais.
  - SAPB1, origem emitida pelo Siagro no SAP → mesmo resultado; origem não emitida pelo Siagro → devolução sem marca de nota (comportamento atual).
  - Mistura → `MixedMessage`, nada gravado.
  - Legado: recusa `Pending` com devolução Pendente montada à mão no teste → autorizar a NF-e ainda conclui e aplica o destino; "Cancelar Recusa" ainda funciona.
  - Venda com NF-e não autorizada → recusa com a mensagem atual, nada gravado.
- [ ] **Step 2–4.** Rodar `~ShipmentLoad`, `~Refus`, `~SalesInvoice`.
- [ ] **Step 5: commit** `feat(shipment): recusa de carga conclui na hora e a nota fica pendente`.

### Task 3: "Devolver" confirma; emissão a partir de devolução Confirmada

**Files:**
- Modify: `SiagroB1.Application/Services/Nfe/SalesInvoicesNfeIssueService.cs` (`RequiredStatus`, `IssuedPending`), `NfeResultHandlerBase.cs` só se necessário
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesConfirmService.cs`, `SalesInvoiceNfeReturnLock.cs`
- Modify: `SiagroB1.Application/Services/Nfe/NfeIssueInputAssembler.cs` (ou onde a regra "data = hoje" é aplicada)
- Test: `SiagroB1.Application.Tests/Nfe/SalesReturnIssueFromConfirmedTests.cs`

Regras:
- Devolução `IsNfeReturn` Pendente aceita "Confirmar" (movimenta saldo, atualiza a quantidade devolvida da venda, como a confirmação por emissão faz hoje).
- "Transmitir NF-e" aceita a devolução Pendente (comportamento atual: a autorização confirma) **e** a Confirmada (a autorização só grava a NF-e; `NfeResultHandlerBase` já só confirma documento Pendente — o teste fixa isso).
- NF-e rejeitada em devolução Confirmada: documento continua Confirmado, `StateOf == Rejected`.
- Data: para devolução Confirmada, a data de emissão da NF-e é a do momento da transmissão; a regra "data do documento = hoje" não recusa por o documento ter sido confirmado em dia anterior. O `InvoiceDate` do documento não é alterado; registrar no relatório da tarefa onde a data de emissão passa a ser lida.
- "Estornar" a confirmação de devolução com nota pendente: permitido pelas regras atuais da devolução; com NF-e autorizada ou nota informada: recusado.

- [ ] **Step 1: testes que falham:** confirmar devolução Pendente movimenta `ReturnedQuantity` da origem uma vez; transmitir a Confirmada e autorizar não altera `ReturnedQuantity` nem lança de novo no ledger (contar linhas antes/depois); rejeitar mantém Confirmada; devolução confirmada ontem transmite hoje sem recusa de data, e o XML montado sai com `dhEmi` de hoje; transmitir a Pendente ainda confirma na autorização.
- [ ] **Step 2–4.** Rodar `~Nfe`, `~SalesInvoice`.
- [ ] **Step 5: commit** `feat(invoice): devolução confirmada antes da NF-e`.

### Task 4: "Informar Nota Fiscal" na devolução

**Files:**
- Create: `SiagroB1.Application/Services/Nfe/NfeAccessKey.cs` (validador puro)
- Create: `SiagroB1.Application/Services/SalesInvoices/SalesReturnInformTaxDocumentService.cs`
- Create: `SiagroB1.Web/Actions/SalesInvoices/SalesReturnsInformTaxDocumentController.cs`, `SalesReturnsRemoveTaxDocumentController.cs`; EDM
- Test: `NfeAccessKeyTests.cs`, `SalesReturnInformTaxDocumentServiceTests.cs`

**Interfaces — Produces:**

```csharp
public static class NfeAccessKey
{
    public static bool HasValidCheckDigit(string key);                 // 44 dígitos + DV módulo 11
    public static string Model(string key);       // "55"
    public static string IssuerTaxId(string key); // 14 dígitos
    public static int Series(string key);
    public static int Number(string key);
}

public sealed record InformTaxDocumentRequest(Guid SalesInvoiceKey, string Number, string Series, string AccessKey, DateTime IssueDate);

public interface ISalesReturnErpTaxDocument   // SAPB1 implementa na Task 12; padrão nulo aqui
{
    Task RegisterAsync(SalesInvoice returnInvoice, InformTaxDocumentRequest request, string userName);
    bool AllowsRemoval { get; }                  // false em SAPB1
}

public class SalesReturnInformTaxDocumentService(/* IUnitOfWork, ISalesReturnErpTaxDocument, partner lookup */)
{
    public Task<SalesInvoice> InformAsync(InformTaxDocumentRequest request, string userName);
    public Task<SalesInvoice> RemoveAsync(Guid salesInvoiceKey, string userName);
}
```

`InformAsync`: exige `SalesReturnTaxDocument.IsPending` (senão mensagem do estado: "já tem NF-e emitida", "em processamento", "já tem nota informada", "confirme a devolução primeiro"); valida a chave (Global Constraints) com uma mensagem por falha; recusa chave já usada em outro documento de saída/entrada; chama `ISalesReturnErpTaxDocument.RegisterAsync` **antes** de gravar; grava `TaxDocumentNumber`, `TaxDocumentSeries`, `ChaveNFe`, `TaxDocumentIssueDate`, `TaxDocumentIssuedByThirdParty = true`. `RemoveAsync`: só com `AllowsRemoval`, limpa os cinco campos. Ações OData `SalesReturnsInformTaxDocument` (Key, Number, Series, AccessKey, IssueDate) e `SalesReturnsRemoveTaxDocument` (Key), 400 com a mensagem em `DefaultException`.

A emissão (`ISalesInvoiceNfeIssuer`, nos dois modos) recusa devolução com nota informada: "Esta devolução já tem a nota do cliente informada."

- [ ] **Step 1: testes que falham:** validador com uma chave real (`35261111735975000265550010001982381138560012`: DV ok, modelo 55, série 1, número 198238, CNPJ `11735975000265`) e com um dígito trocado; cada recusa da lista com sua mensagem e nada gravado; informar grava os cinco campos e o estado vira `Informed`; transmitir depois de informar é recusado; informar com NF-e autorizada é recusado; remover volta a `Pending`; chave duplicada em outro documento é recusada.
- [ ] **Step 2–4.** - [ ] **Step 5: commit** `feat(invoice): informar a nota do cliente na devolução de venda`.

### Task 5: Desfazer devolução com nota pendente

**Files:**
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesCancelService.cs`, `SiagroB1.Application/Services/ShipmentLoads/ShipmentLoadRefusalReopenService.cs` (só se necessário)
- Test: `SiagroB1.Application.Tests/ShipmentLoads/RefusalReturnWithoutTaxDocumentCancelTests.cs`

Hoje o cancelamento de devolução de recusa concluída só é alcançado pelo cancelamento da NF-e (`CancelAfterNfeAsync`), que chama a reabertura (`ShipmentLoadRefusalReopenService`: cancela romaneio de retorno/liberações, reavalia, ou mantém os efeitos e cria a devolução substituta quando o físico já andou). Com a nota pendente não há NF-e a cancelar: "Cancelar" a devolução Confirmada com nota pendente deve passar pela **mesma** reabertura. Com nota informada: recusa com "Remova a nota informada antes de cancelar a devolução." (em SAPB1, Task 13 trata o cancelamento vindo do SAP).

- [ ] **Step 1: testes que falham:** cancelar devolução de recusa concluída (destino Refaturamento) com nota pendente → devolução `Cancelled`, saldo da carga volta ao valor de antes da recusa, recusa cancelada; destino Armazém sem movimentação posterior → romaneio de retorno cancelado; destino Armazém com o grão já reembarcado → efeitos mantidos e devolução substituta criada, Confirmada e com nota pendente (o comportamento hoje para a NF-e cancelada cria a substituta **Pendente**: decidir pelo estado que mantém o saldo coerente e justificar no relatório); devolução com nota informada → recusa.
- [ ] **Step 2–4.** Rodar os testes existentes de reabertura (`~RefusalReopen`, `~Refusal`).
- [ ] **Step 5: commit** `feat(shipment): desfaz a devolução de recusa ainda sem nota`.

### Task 6: Fiscal no STANDALONE — fora dos livros enquanto pendente; nota informada como emissão de terceiros

**Files:** a levantar na própria tarefa. Ponto de partida: `grep -rn "IsNfeReturn\|SalesInvoiceType.Return" --include=*.cs SiagroB1.Application/Services/{Sped,Efd,FiscalStock,Fiscal*,Accounting*}` e os serviços dos relatórios fiscais (`SiagroB1.Reports/Services/*Fiscal*`, kardex, inventário).
- Test: um arquivo de teste por consumidor alterado.

Primeiro passo é um levantamento escrito no relatório da tarefa: lista de todo consumidor que hoje lê devolução de venda **confirmada** para livro de entradas, EFD ICMS/IPI, EFD Contribuições, kardex/estoque fiscal, conferência fiscal e contabilidade, com arquivo:linha e o critério atual (ex.: `InvoiceStatus == Confirmed`, `NfeStatus == Authorized`, data usada).

Regra a aplicar em cada um:
- devolução com `SalesReturnTaxDocument.IsPending` (ou `Processing`) → **não entra**;
- devolução `Issued` → entra como hoje, pela data de autorização/emissão da NF-e;
- devolução `Informed` → entra como documento de **emissão de terceiros** (indicador de emitente 1), com chave, número e série informados, data = `TaxDocumentIssueDate`, valores os calculados pelo Siagro para a devolução.

Se um consumidor já filtra por NF-e autorizada, o pendente já está fora: registrar e não mexer. Se a contabilidade (lançamento contábil automático) nasce na confirmação da devolução, **não alterar** e reportar como DONE_WITH_CONCERNS com o achado — é decisão do usuário.

- [ ] **Step 1:** levantamento no relatório. - [ ] **Step 2: testes que falham** por consumidor alterado (pendente fora; emitida dentro; informada dentro com emitente terceiro e chave).
- [ ] **Step 3–4.** Rodar `~Sped`, `~Efd`, `~FiscalStock`, `~Kardex`, `~FiscalConference`.
- [ ] **Step 5: commit** `feat(invoice): devolução sem nota fica fora da escrituração`.

### Task 7: Relatório "Devoluções com nota pendente"

**Files:**
- Create: `SiagroB1.Reports/Dtos/SalesReturnsPendingTaxDocumentRequest.cs`, `SiagroB1.Reports/Services/SalesReturnsPendingTaxDocumentReportService.cs`, `SiagroB1.Reports/Controllers/SalesReturnsPendingTaxDocumentController.cs`, `SiagroB1.Reports/Reports/Templates/SalesReturnsPendingTaxDocument.frx`
- Modify: registro do serviço no `Program.cs` do Reports; lista de templates do `ReportTemplateRenderSmokeTests` se for enumerada à mão
- Test: `SiagroB1.Application.Tests/Reports/SalesReturnsPendingTaxDocumentReportTests.cs`

Seguir `SalesReturnsReportService`/`SalesReturnsController`/`SalesReturns.frx` como modelo (mesmo cabeçalho, logo, rodapé, `GroupHeader` com `SortOrder="None"`). Rotas: `POST /reports/SalesReturnsPendingTaxDocument` (PDF) e `POST /reports/SalesReturnsPendingTaxDocument/excel` (xlsx; usar o mecanismo de Excel que os relatórios existentes já tiverem — se nenhum tiver, gerar com a biblioteca já referenciada no projeto e dizer qual).

Request: `DateFrom`, `DateTo` (data da devolução, obrigatórias e ordenadas), `BranchCode?`, `CardCode?`, `IncludeResolved` (padrão falso).

Linha (uma por devolução): `InvoiceNumber`, `InvoiceDate`, `BranchCode`, `CardCode`, `CardName`, origem (`OriginInvoiceNumber`, `OriginTaxDocumentNumber`/série), `ShipmentLoadCode`, `ItemSummary` (item único ou "N itens"), `Quantity`, `TotalValue`, `Reason`, `CreatedBy`, `State` (rótulos: "Pendente", "Em processamento", "Rejeitada: <motivo>", "Emitida", "Informada"), `ResolvedAt` (data da autorização ou `TaxDocumentIssueDate`), `DaysOpen` (pendente: hoje − data da devolução; resolvida: `ResolvedAt` − data da devolução). Ordenação: filial, depois `DaysOpen` decrescente. Totais de quantidade e valor por filial e geral. Sem `IncludeResolved`: só `SalesReturnTaxDocument.PendingExpression` + em processamento. Relógio injetável.

- [ ] **Step 1: testes que falham:** filtros (período, filial, cliente); pendente aparece e emitida não, sem `IncludeResolved`; com ele, emitida e informada aparecem com `ResolvedAt` e `DaysOpen` corretos; rejeitada traz o motivo; `DaysOpen` com relógio fixo; devolução não marcada para nota (papel) nunca aparece; devolução cancelada nunca aparece; PDF e Excel não vazios; período invertido é recusado.
- [ ] **Step 2–4.** Rodar `~Reports`.
- [ ] **Step 5: commit** `feat(reports): relatório de devoluções com nota pendente`.

### Task 8: Frontend da Parte A (repo `siagro-b1-frontend`, branch `feature/gac-1226-sap-sales-return`)

Criar o worktree `C:\Projetos\SiagroB1\worktrees\gac-1226-sales-return\frontend` a partir de `main`, com `yarn install` próprio.

**Files:** `webapp/helpers/NfeHelpers.ts` (+ teste QUnit), `webapp/model/ServerRoutes.ts`, `webapp/view/salesInvoices/Detail.view.xml` + controller, `webapp/view/salesInvoices/Main.view.xml` (coluna/situação), `webapp/view/salesInvoices/fragments/NotaFiscalDialog.fragment.xml` (ou fragmento novo para a devolução, com chave e data), `webapp/view/shipmentLoads/Detail.view.xml` + controller, tela nova `webapp/view/reports/salesReturnsPendingTaxDocument/` + controller + rota no `manifest.json`; migration de item de menu no backend (`MENU_ITEMS`, título "Devoluções com nota pendente", pai Relatórios, visível nos dois modos) — a migration vai no commit do backend desta tarefa, com `DB:`.

Regras de tela:
- Situação da NF-e da devolução mostra "Nota pendente" (estado `Pending`), "Nota do cliente informada" (`Informed`) e os demais como hoje. Helper puro `salesReturnTaxDocumentState(doc)` espelhando a regra do backend, com testes.
- Devolução Pendente: botão "Confirmar" visível (hoje a devolução própria só confirma pela emissão).
- Devolução Confirmada com nota pendente: "Transmitir NF-e" (STANDALONE: com a escolha de série, como hoje; SAPB1: sem) e "Informar Nota Fiscal" (diálogo com número, série, chave de 44 dígitos e data de emissão; validação de tamanho no cliente, o resto no servidor).
- Com nota informada: "Remover nota informada" só em STANDALONE; "Transmitir NF-e" some.
- Carga: "Registrar Recusa" inalterado; a seção "Recusa aguardando NF-e" e "Cancelar Recusa" continuam só para `RefusalPending` (legado); a seção "Devoluções e Quebras da Recusa" ganha a coluna da situação da nota com link para a devolução.
- Tela do relatório: filtros da Task 7, botões "PDF" e "Excel", no padrão das telas `reports/salesReturns`.
- Sem `<` cru em expression binding; sem `--` em comentário XML; formatters testáveis em `NfeHelpers`.

- [ ] **Step 1: testes QUnit que falham** para os helpers novos (estados, quais botões aparecem em cada estado e modo).
- [ ] **Step 2–4:** `yarn ts-typecheck`, `yarn lint`, testes novos passando (o `yarn test` completo falha no limite de cobertura do repositório, pré-existente: registrar a saída, não alterar o limite).
- [ ] **Step 5: commits** — backend: `feat(reports): item de menu das devoluções com nota pendente` (`DB:`); frontend: `feat(invoice): devolução confirmada com nota pendente e relatório`.

---

## Parte B — SAPB1

### Task 9: Service Layer para nota de crédito

**Files:**
- Modify: `SiagroB1.Domain/Interfaces/ISapServiceLayerClient.cs`, `SiagroB1.Domain/Dtos/Sap/*` (pedido de esboço), `SiagroB1.Infra/Sap/B1SLayerServiceLayerClient.cs`
- Modify: `SiagroB1.Application.Tests/Support/FakeSapServiceLayerClient.cs` e demais implementações de teste
- Test: `SiagroB1.Application.Tests/Sap/SapMarketingDocumentKindTests.cs`

**Interfaces — Produces:**

```csharp
public enum SapMarketingDocument { Invoice, CreditMemo }
// Mapeamentos num lugar só: entidade da Service Layer ("Invoices"/"CreditNotes"),
// DocObjectCode ("oInvoices"/"oCreditNotes"), tipo do TaxPlus (13/14).
public static class SapMarketingDocumentInfo { /* EntitySet, DocObjectCode, TaxPlusDocType */ }
```

Os métodos de `ISapServiceLayerClient` que hoje são de nota (`FindInvoiceByReferenceAsync`, `CancelInvoiceAsync`) ganham sobrecarga/parâmetro `SapMarketingDocument` (padrão `Invoice`, para não mexer em chamadas existentes). `FindDraftByReferenceAsync` filtra pelo tipo do esboço. O pedido de esboço (`SapDraftRequest`) passa a carregar o tipo do documento, `SequenceSerial`/`SeriesString`/`SequenceModel`/`TaxDate` opcionais, um dicionário de campos de usuário já existentes (só `U_ChaveAcesso`) e linhas com base (`BaseType`, `BaseEntry`, `BaseLine`) **ou** com item/preço. A busca pela referência nunca devolve documento de estorno (`CancelStatus csCancellation`), como já é para nota.

- [ ] **Step 1: testes que falham** nas partes puras: mapeamentos do `SapMarketingDocumentInfo`; serialização do pedido de esboço baseado (JSON sem `ItemCode`/`UnitPrice` na linha, com os três campos de base) e do externo (JSON com `SequenceCode -2`, `SequenceSerial`, `SeriesString`, `SequenceModel "39"`, `TaxDate`, `U_ChaveAcesso`) comparados com os corpos reais da seção 4.1 da spec; escolha da nota mais recente ignorando estorno.
- [ ] **Step 2–4.** Rodar `~Tests.Sap`. - [ ] **Step 5: commit** `feat(sap): nota de crédito na Service Layer`.

### Task 10: Esboço da nota de crédito na confirmação da devolução

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapSalesReturnDraftBuilder.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapSalesInvoiceDraftService.cs`, `SiagroB1.Domain/Enums` (`SapRequestDocumentType.SalesReturn = 1`), `SalesInvoicesConfirmService.cs` (chamar `ISalesInvoiceErpDraft.CreateAsync` na confirmação da devolução, como o faturamento faz para a venda), `ShipmentLoadsRefuseService.cs` (falha do esboço desfaz a recusa)
- Test: `SapSalesReturnDraftBuilderTests.cs`, `SapSalesReturnDraftServiceTests.cs`

**Interfaces — Produces:**

```csharp
public static class SapSalesReturnDraftBuilder
{
    /// Esboço baseado (nota própria). originLines: linhas da nota de saída no SAP (LineNum, ItemCode, Quantity).
    public static SapDraftRequest BuildBased(SalesInvoice returnInvoice, SalesInvoice origin, Branch branch,
        IReadOnlyList<SapInvoiceLineRef> originLines, string reference, string? loadCode);
    /// Esboço externo (nota do cliente) — usado na Task 12.
    public static SapDraftRequest BuildExternal(SalesInvoice returnInvoice, SalesInvoice origin, Branch branch,
        InformTaxDocumentRequest taxDocument, string reference);
    public const string OriginLineNotFoundMessage = "A linha do produto {0} não foi localizada na nota {1} do SAP.";
}
```

`BaseLine` de cada item: linha da nota (`SapInvoiceLines` do `SapErpDbContext`) com o mesmo `ItemCode`; nenhuma ou mais de uma → `OriginLineNotFoundMessage`/mensagem de ambiguidade, nada criado. `CreateAsync` do serviço decide pelo documento: devolução `IsNfeReturn` com origem emitida pelo Siagro no SAP → esboço de nota de crédito; venda → como hoje. `DeleteAsync` inalterado (apaga pelo `SapDraftEntry`). O registro de pedidos usa `SapRequestDocumentType.SalesReturn`.

- [ ] **Step 1: testes que falham:** payload baseado exato (uma e duas linhas, parcial); item não achado e ambíguo; confirmar devolução em SAPB1 cria um esboço e grava `SapDraftEntry`; falha do SAP na recusa desfaz tudo (nenhuma devolução, saldo intacto); cancelar a devolução apaga o esboço; STANDALONE não chama o SAP.
- [ ] **Step 2–4.** - [ ] **Step 5: commit** `feat(sap): esboço da nota de crédito na devolução de venda`.

### Task 11: "Transmitir NF-e" da devolução em SAPB1

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapSalesInvoiceIssueService.cs`, `SapInvoiceDraftKeyLookup.cs` (+ entidade `SapCreditMemo`: mapear `draftKey` se ainda não estiver, tipo igual ao de `SapInvoice`)
- Test: `SapSalesReturnIssueServiceTests.cs`, `SapInvoiceDraftKeyLookupTests.cs`

Efetiva o esboço da devolução com as mesmas proteções da venda (trava de emissão, só esboço `Open`, sem nota pelo `draftKey`, reconciliação de resultado incerto pela referência), procurando em `CreditNotes`/`ORIN`. Aceita a devolução Confirmada; recusa a que tem nota informada. Resultado: `NfeStatus.Processing` com o texto de espera da venda; `SapDocEntry` = `DocEntry` da nota de crédito quando adotada.

- [ ] **Step 1: testes que falham:** efetiva uma vez; segunda transmissão recusada; resultado incerto + nota achada pela referência em `CreditNotes` adota sem reefetivar; `draftKey` em `ORIN` encontrado; estorno (`CANCELED='C'`) ignorado; devolução com nota informada recusada.
- [ ] **Step 2–4.** - [ ] **Step 5: commit** `feat(sap): transmissão da devolução de venda pelo SAP`.

### Task 12: "Informar Nota Fiscal" em SAPB1

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapSalesReturnTaxDocumentService.cs` (`ISalesReturnErpTaxDocument`, `AllowsRemoval == false`)
- Modify: registro no bloco SAPB1 do `Program.cs`; registro do padrão nulo em `ServiceCollectionExtensions.cs`
- Test: `SapSalesReturnTaxDocumentServiceTests.cs`

Sequência de `RegisterAsync`, sob a trava de emissão do documento: (1) confere `SapServiceLayerOptions.WriteBlockReason`; (2) apaga o esboço baseado (`SapDraftEntry`), se houver; (3) cria o esboço externo (`BuildExternal`) e grava o novo `SapDraftEntry`; (4) efetiva; (5) acha a nota de crédito (referência/`draftKey`) e grava `SapDocEntry`. Cada passo registrado no `SapDocumentRequestLog`. Falha em (3): recria o esboço baseado (melhor esforço) e relança — a devolução segue com nota pendente. Falha em (4): mantém o esboço externo e relança; nova tentativa de "Informar" com os **mesmos** dados só efetiva; com dados diferentes, apaga e recria. Resultado incerto em (4): procura a nota antes de qualquer nova gravação.

- [ ] **Step 1: testes que falham:** caminho feliz (um delete, um create externo com o payload exato, um convert, `SapDocEntry` gravado); falha na criação restaura o esboço baseado; falha na efetivação e nova tentativa com os mesmos dados não cria outro esboço; com dados diferentes troca o esboço; incerto + nota achada adota; Service Layer bloqueada recusa antes de apagar qualquer coisa; nunca dois esboços vivos (contar no falso em todos os testes).
- [ ] **Step 2–4.** - [ ] **Step 5: commit** `feat(sap): nota do cliente escriturada como nota de crédito no SAP`.

### Task 13: Sincronização da devolução e fonte fiscal de nota de crédito

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs`, `TaxPlusApiFiscalDocumentSource.cs`, `TaxPlusBatchResolver.cs`/`TaxPlusInvoiceProbeBuilder.cs`/`TaxPlusSalesInvoiceLocator.cs` (tipo do documento), `SapSalesInvoiceFiscalFilesService.cs`
- Test: `SapInvoiceSyncSalesReturnTests.cs`, `TaxPlusApiFiscalDocumentSourceTests.cs`, `SapSalesInvoiceFiscalFilesServiceTests.cs`

- A rodada e o "Atualizar situação" tratam a devolução lendo `ORIN` (`SapCreditMemos`) em vez de `OINV`: adoção pelo esboço, número/série, total divergente, pendências, esboço órfão — os mesmos ramos, escolhidos pelo tipo do documento, sem copiar o serviço.
- Situação da NF-e: `ISapFiscalDocumentSource.GetForCreditMemosAsync` (InvOne já implementa); implementar em `TaxPlusApiFiscalDocumentSource` com o lote de tipo 14 (resolver/probe/locator recebem o tipo; a confirmação da entidade usa os dados da nota de crédito). Só para devolução de nota própria; a de nota do cliente não consulta o add-on.
- Autorizada → grava NF-e (não confirma: já está Confirmada; se por legado estiver Pendente, confirma como a venda faz). Rejeitada → `Rejected` com o motivo.
- `ORIN.CANCELED = 'Y'` na nota da devolução → cancela a devolução pelo caminho da Task 5 (reabertura da recusa); recusa de regra de negócio vira pendência, como na venda.
- XML e DANFE (`SapSalesInvoiceFiscalFilesService`) passam a aceitar a devolução de nota própria autorizada.
- Janela de 7 dias e disjuntor: inalterados.

- [ ] **Step 1: testes que falham:** devolução transmitida + nota de crédito no SAP + fonte autoriza → `Issued`, saldo intacto; rejeição 267 (fixture a montar a partir do retorno real da seção 4.1) → `Rejected` com o texto; nota de crédito cancelada no SAP → devolução cancelada e saldo da carga de volta ao valor pós-venda; estorno `ORIN` não é confundido com a nota; lote montado com 14; devolução de nota do cliente nunca consulta a fonte fiscal; XML/DANFE da devolução usam o lote 14.
- [ ] **Step 2–4.** Rodar `~Tests.Sap` inteiro. - [ ] **Step 5: commit** `feat(sap): sincronização da devolução de venda com a nota de crédito`.

### Task 14: "Cancelar" a devolução de nota própria em SAPB1 e tela da Parte B

**Files:**
- Modify: `SiagroB1.Application/Services/SAP/SapSalesInvoiceCancelService.cs` (tipo do documento: lote 14, `CancelInvoiceAsync(…, CreditMemo)`, leitura de `ORIN.CANCELED`)
- Frontend: `NfeHelpers.ts` (`cancelsThroughSap`, `fiscalFilesAvailable`, estados da devolução em SAPB1), `Detail.view.xml`/controller
- Test: `SapSalesReturnCancelServiceTests.cs`; QUnit dos helpers

O cancelamento pelo Siagro da devolução com NF-e própria autorizada segue a mesma máquina da venda (pedido ao TaxPlus → SEFAZ → `CreditNotes(n)/Cancel` → cancelamento do documento pela Task 5). Devolução com nota do cliente: "Cancelar" recusa com "Cancele a nota de crédito no SAP; o Siagro acompanha." Tela em SAPB1: DANFE, XML e Cancelar na devolução de nota própria autorizada; "Remover nota informada" não aparece; "Transmitir NF-e" sem escolha de série.

- [ ] **Step 1: testes que falham** (backend): caminho feliz cancela a nota de crédito uma vez e desfaz a recusa; SAP recusa → pendência e nova tentativa só do SAP; devolução de nota do cliente recusa sem chamar nada. QUnit: botões por estado em SAPB1.
- [ ] **Step 2–4.** - [ ] **Step 5: commits** backend `feat(sap): cancelamento da devolução de venda pelo Siagro`; frontend `feat(invoice): devolução de venda em SAPB1`.

### Task 15: Verificação real

Sem código de produto. Registrar tudo em relatório.

- [ ] **STANDALONE no navegador** (`CEAGUI_SIAGRO_DEV`, SEFAZ homologação, stack local): conferir antes se as migrations novas estão aplicadas nessa cópia. Vender pela carga e autorizar; "Registrar Recusa" → carga livre, saldo devolvido, devolução Confirmada com "Nota pendente"; relatório mostra a pendência (PDF e Excel); "Transmitir NF-e" da devolução → autorizada, saldo inalterado, relatório limpo. Segunda recusa → "Informar Nota Fiscal" com chave válida de teste → "Nota do cliente informada"; "Remover nota informada"; cancelar a devolução e ver o saldo voltar. Uma recusa `Pending` legada, se existir na cópia, ainda conclui.
- [ ] **SAPB1 real** (`SBO_YOKOTOBI_YJ_TST`, launcher do scratch com `TaxPlusApi`, senha e token só por variável de ambiente; abortar se o banco não for o de teste): vender pela carga até autorizar; recusar → esboço de nota de crédito baseado no SAP; "Transmitir NF-e" → nota de crédito, NF-e de devolução autorizada, XML e DANFE; cancelar pelo Siagro. Segunda venda + recusa → "Informar Nota Fiscal" → nota de crédito externa efetivada com `U_ChaveAcesso`; cancelar a nota de crédito pela Service Layer e ver o monitor cancelar a devolução.
- [ ] Suítes completas: `dotnet test SiagroB1.Application.Tests`, `SiagroB1.Fiscal.Tests`; frontend `yarn ts-typecheck`, `yarn lint`.
- [ ] Atualizar a seção 10 da spec com o que o teste real respondeu.
