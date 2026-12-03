# Notas do legado na lista de Documentos de Saída — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** a lista de Documentos de Saída mostra notas do SiagroB1 e do legado (`LEGACY_NFES`) juntas, só consulta para o legado.

**Architecture:** view SQL `SALES_INVOICE_LIST_ROWS` (UNION ALL) com só colunas gravadas de identificação, exposta como entity set OData só leitura `SalesInvoiceListRows`, com navegações `Branch`, `SalesInvoice` (linha do Siagro) e `LegacyNfe` (linha do legado). A tela troca a fonte de `/SalesInvoices` para `/SalesInvoiceListRows`; colunas calculadas e só do Siagro vêm de `SalesInvoice/...`.

**Tech Stack:** .NET 10, EF Core (SQL Server, `ToView`), ASP.NET Core OData v4; OpenUI5 1.141 TypeScript, `sap.ui.table`, `sap.ui.export.Spreadsheet`.

**Spec:** `docs/superpowers/specs/2026-12-03-sales-invoices-legacy-in-list-design.md`

## Global Constraints

- Identificadores em inglês; texto ao usuário em pt-BR. Mensagem de recusa exata: `Nota do legado é só consulta.`
- Valores de `Origin`: `Siagro` e `Legacy` (texto na tela: "Siagro" / "Legado").
- Mapeamento do legado: `LegacyNfeStatus` 1 Authorized → `InvoiceStatus.Confirmed` (1) e `NfeStatus.Authorized` (2); 2 Cancelled → `InvoiceStatus.Cancelled` (2) e `NfeStatus.Cancelled` (5); 3 Voided → `InvoiceStatus.Cancelled` (2) e `NfeStatus.Voided` (6). Enums são `int` no banco.
- Nada muda em SPED, Conferência Fiscal, Kardex, financeiro e relatórios (continuam em `SALES_INVOICES`).
- Funciona em SAPB1 e STANDALONE (`LEGACY_NFES` existe vazia em SAPB1).
- EF InMemory não executa view nem LINQ não traduzível: a verificação do backend é contra SQL Server (banco descartável `ATACADAO_ENSAIO`).
- Commits no padrão do `CLAUDE.md` de cada repo; migration com trailer `DB:`; nunca push.

## Review Focus

1. Lista sem filtro algum (primeira abertura): o filtro padrão de status sem Cancelado deve manter as notas autorizadas do legado visíveis — Task 3, verificação da abertura.
2. Ordenação padrão: hoje é `RowId desc`, e a linha do legado não tem `RowId`; deve ordenar por emissão desc com notas das duas origens intercaladas — Task 1 (coluna `SortDate`) e Task 3.
3. Filtro de cliente: a nota do legado só tem CNPJ/CPF do destinatário; filtrar por cliente deve achar a nota do legado do parceiro importado com o mesmo documento — Task 1 (`CardCode` via `BUSINESS_PARTNERS.TaxId`).
4. Exportar Excel com notas do legado na lista: a planilha não pode quebrar nas colunas que vêm de `SalesInvoice/...` (nulas no legado) — Task 3.
5. Ações com a linha do legado selecionada (Cancelar, Retornar, Informar NF, Visualizar) — Task 2 (teste do helper) e Task 3.

---

### Task 1: View, entidade e entity set só leitura (backend)

**Files:**
- Create: `SiagroB1.Domain/Entities/SalesInvoiceListRow.cs`
- Create: `SiagroB1.Web/Controllers/SalesInvoiceListRowsController.cs`
- Create: migration `AddSalesInvoiceListRowsView` (AppContext) com `migrationBuilder.Sql` (CREATE/DROP VIEW)
- Modify: `SiagroB1.Infra/Context/AppDbContext.cs` (DbSet + `ToView("SALES_INVOICE_LIST_ROWS")` com `HasKey(Key)`, como `STORAGE_TRANSACTIONS_LOAD_LINKS` na linha ~926)
- Modify: `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` (`EntitySet<SalesInvoiceListRow>("SalesInvoiceListRows")`)
- Test: `SiagroB1.Application.Tests/SalesInvoices/SalesInvoiceListRowsModelTests.cs`

**Interfaces:**
- Produces: entity set `SalesInvoiceListRows`, propriedades: `Key` (Guid), `Origin` (string), `BranchCode`, `InvoiceNumber` (string?), `InvoiceDate` (DateTime), `SortDate` (DateTime), `RowId` (int?), `InvoiceStatus` (InvoiceStatus), `NfeStatus` (NfeStatus), `CardCode` (string?), `CardName` (string?), `TaxDocumentNumber` (string?), `TaxDocumentSeries` (string?), `ChaveNFe` (string?), `LegacyTotalAmount` (decimal?); navegações `Branch`, `SalesInvoice` (FK `Key`, opcional), `LegacyNfe` (FK `Key`, opcional). Só `GET` (coleção, com `[EnableQuery]`, `AsNoTracking`).

- [ ] **Step 1: Teste do modelo** — `SalesInvoiceListRow_is_a_read_only_view`: o `IEntityType` de `SalesInvoiceListRow` em `AppDbContext` tem `GetViewName() == "SALES_INVOICE_LIST_ROWS"`, `GetTableName() == null`; e `SalesInvoiceListRowsController` não declara métodos `Post`/`Patch`/`Put`/`Delete` (reflexão).
- [ ] **Step 2: Rodar e ver falhar** — `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SalesInvoiceListRowsModelTests"` → não compila (tipo inexistente).
- [ ] **Step 3: Entidade, mapeamento, controller e entity set.** View na migration: ramo Siagro seleciona as colunas de `SALES_INVOICES` (`Origin='Siagro'`, `SortDate=InvoiceDate`, `LegacyTotalAmount=NULL`); ramo legado de `LEGACY_NFES` com o mapeamento de status das Global Constraints, `InvoiceNumber=NULL`, `RowId=NULL`, `SortDate=IssueDate`, `TaxDocumentNumber=CAST(Number AS varchar)`, `TaxDocumentSeries=CAST(Series AS varchar)`, `ChaveNFe=AccessKey`, `CardName=RecipientName`, `CardCode` = `OUTER APPLY (SELECT TOP 1 CardCode FROM BUSINESS_PARTNERS WHERE TaxId = l.RecipientTaxId ORDER BY CardCode)`, `LegacyTotalAmount=TotalAmount`. Confira o nome real da coluna de documento em `BUSINESS_PARTNERS` antes de escrever.
- [ ] **Step 4: Rodar o teste** → PASS; `dotnet build SiagroB1.sln` sem erro; `dotnet ef migrations has-pending-model-changes` (AppDbContext) → "No changes".
- [ ] **Step 5: Verificação real (SQL Server)** — aplicar a migration em `ATACADAO_ENSAIO` (env `ConnectionStrings__SiagroDB`/`SiagroCommon`), subir Gateway+Web profile `ceagui` apontando para o ensaio, login `admin/1234` empresa `0001`, e conferir por `curl`:
  - `GET /odata/SalesInvoiceListRows?$count=true&$top=0` → `@odata.count` = `COUNT(SALES_INVOICES) + COUNT(LEGACY_NFES)`;
  - `...?$filter=Origin eq 'Legacy' and InvoiceStatus eq 'Confirmed'&$count=true&$top=0` = autorizadas do legado (2.343);
  - `...?$expand=SalesInvoice($select=GrandTotal,TruckCode,EffectiveQuantity)&$orderby=SortDate desc&$top=5` → 200, `SalesInvoice` nulo nas linhas do legado;
  - `...?$filter=SalesInvoice/TruckCode eq 'X'` → 200 (só Siagro);
  - `...?$filter=CardCode eq '<parceiro importado com nota no legado>'` → traz a nota do legado.
- [ ] **Step 6: Commit** — `feat(invoice): expõe a lista unificada de saídas com as notas do legado` + `DB: AddSalesInvoiceListRowsView`.

### Task 2: Helper da linha da lista (frontend, puro)

**Files:**
- Create: `webapp/helpers/SalesInvoiceListRowHelpers.ts`
- Test: `webapp/test/unit/helpers/SalesInvoiceListRowHelpers.qunit.ts` (registrar em `webapp/test/unit/unitTests.qunit.ts`)
- Modify: `webapp/model/ServerRoutes.ts` (`salesInvoiceListRows: '/SalesInvoiceListRows'`)

**Interfaces:**
- Produces:
  - `LEGACY_READ_ONLY_MESSAGE = "Nota do legado é só consulta."`
  - `isLegacyRow(row: { Origin?: string }): boolean`
  - `originText(origin: string): string` → `"Siagro"` | `"Legado"`
  - `rowTotal(row: { Origin?: string; LegacyTotalAmount?: number; SalesInvoice?: { GrandTotal?: number } }): number`
  - `siagroOnlyPath(path: string): string` → `"SalesInvoice/" + path`
  - `detailRouteOf(row: { Key: string; Origin?: string }): { name: "salesInvoicesDetail" | "legacyNfesDetail"; id: string }`

- [ ] **Step 1: Testes** — `isLegacyRow({Origin:"Legacy"}) === true`, `({Origin:"Siagro"}) === false`; `originText("Legacy") === "Legado"`; `rowTotal({Origin:"Legacy", LegacyTotalAmount: 950}) === 950`, `rowTotal({Origin:"Siagro", SalesInvoice:{GrandTotal: 120}}) === 120`, `rowTotal({Origin:"Siagro"}) === 0`; `siagroOnlyPath("TruckCode") === "SalesInvoice/TruckCode"`; `detailRouteOf({Key:"k", Origin:"Legacy"})` → `{name:"legacyNfesDetail", id:"k"}`, Siagro → `salesInvoicesDetail`.
- [ ] **Step 2: Rodar e ver falhar** — servidor `npx ui5 serve --port 8080` + `npx ui5-test-runner --url ".../Test.qunit.html?testsuite=test-resources/siagrob1/testsuite.qunit&test=unit/unitTests" --report-dir <scratchpad>` → falha de import.
- [ ] **Step 3: Implementar o helper.**
- [ ] **Step 4: Rodar** → os novos passam; única falha permitida é a pré-existente `PaymentReleaseExportHelpers`. `yarn ts-typecheck` e `yarn lint` limpos.
- [ ] **Step 5: Commit** — `feat(invoice): helper da linha da lista unificada de saídas`.

### Task 3: Tela troca de fonte, coluna/filtro Origem e ações (frontend)

**Files:**
- Modify: `webapp/view/salesInvoices/Main.view.xml` (binding, `$select`/`$expand`, colunas, coluna "Origem")
- Modify: `webapp/view/salesInvoices/fragments/Filterbar.fragment.xml` (filtro "Origem": Todas / Siagro / Legado)
- Modify: `webapp/controller/salesInvoices/Main.controller.ts` (`applyFilters`, `onDetail`, ações)
- Modify: `webapp/controller/salesInvoices/BaseController.ts` (`createColumnConfig` do Excel com os caminhos novos)

**Interfaces:**
- Consumes: Task 1 (entity set e propriedades); Task 2 (todas as funções do helper).

- [ ] **Step 1: Binding** — `rows` em `/SalesInvoiceListRows`, sorter `SortDate desc` e depois `RowId desc`; `$expand: 'Branch($select=ShortName),SalesInvoice($select=<o $select atual + TruckCode,GrossWeight,GrandTotal,EffectiveQuantity,TicketDeliveredQuantity,DeliveredQuantity,ReturnedQuantity,InvoiceType>)'`. Colunas de identificação ficam no nível da linha; as calculadas/só Siagro passam a `SalesInvoice/<campo>`; Total geral usa `rowTotal`; Tipo mostra "Legado" quando `isLegacyRow`.
- [ ] **Step 2: Filtros** — os que valem para as duas origens continuam no nível da linha (filial, NF, série, chave, período, cliente, status, situação NF-e); Tipo, Doc. fiscal, Veículo e Sem NF usam `siagroOnlyPath`; os casos `ReturnNotePending`/`ReturnNoteInformed` de `salesInvoiceNfeStatusFilter` passam a filtrar por `SalesInvoice/...`; filtro "Origem" vira `Origin eq 'Siagro'|'Legacy'`.
- [ ] **Step 3: Ações** — `onDetail` navega por `detailRouteOf`; Cancelar, Retornar, Informar NF e Inutilizar com linha do legado mostram `MessageBox.warning(LEGACY_READ_ONLY_MESSAGE)` e param.
- [ ] **Step 4: Excel** — `createColumnConfig` com os caminhos novos (`SalesInvoice/...`), Total geral pela propriedade correspondente de cada origem e coluna "Origem".
- [ ] **Step 5: Gates** — `yarn ts-typecheck`, `yarn lint`, testes unitários (só a falha pré-existente).
- [ ] **Step 6: Verificação pelo caminho do usuário** — stack local (Task 1, Step 5) + `yarn start:dev`, navegando pelo menu:
  - abrir "Documentos de Saída" sem mexer nos filtros: notas do Siagro e do legado intercaladas por emissão, as autorizadas do legado visíveis;
  - cada coluna da nota do Siagro igual ao `main` (comparar 3 notas lado a lado com a lista antiga);
  - filtros: cada um aplicado sozinho; Veículo/Tipo/Sem NF → só Siagro; Origem → só a escolhida; cliente → acha a nota do legado;
  - Visualizar numa linha do legado → detalhe do histórico com DANFE; Cancelar/Retornar → aviso;
  - Exportar Excel com notas do legado na lista → arquivo gerado, sem erro no console.
  - SAPB1: abrir a lista no profile `yktb` só se o banco local estiver em dia (perguntar antes de `database update` no `IDX_SIAGRO_DEV`); senão, registrar como não verificado.
  - Derrubar a stack por PID ao fim.
- [ ] **Step 7: Commit** — `feat(invoice): mostra as notas do legado na lista de saídas`.
