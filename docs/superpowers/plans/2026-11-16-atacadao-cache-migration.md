# Migração do Siagro legado (Caché) — Atacadão da Grama — Plano de implementação

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Entregar as entregas 2–5 do desenho (cadastros, histórico de NF-e só leitura, títulos com baixas, virada) para o Caché do Atacadão da Grama poder ser desligado.

**Architecture:** A cópia integral (entrega 1) já existe em `ATACADAO_LEGADO` (SQL Server). Os cadastros entram pela API OData do Gateway por script fora do git; o histórico de NF-e vira tabelas passivas `LEGACY_NFE*` com OData só de leitura, tela própria e DANFE pelo Reports; os títulos entram por um serviço de importação em lote restrito a admin. Toda carga é reexecutável (chave natural + `migracao.MAPA`).

**Tech Stack:** .NET 10 (OData, EF Core, xUnit + InMemory), OpenUI5 TypeScript, Node (`.mjs`, `node:test`) para as cargas, SQL Server.

**Spec:** `docs/superpowers/specs/2026-11-16-atacadao-cache-migration-design.md` (commit `3d3501c4`, aprovado em 16/11/2026).

## Global Constraints

- Código em inglês, texto de usuário em pt-BR; tabelas `LEGACY_NFES`, `LEGACY_NFE_ITEMS`, `LEGACY_NFE_EVENTS`; config `Migration:LegacyImportEnabled`.
- Só STANDALONE (`Erp=STANDALONE`); nada de `LEGACY_*` é lido por SPED, EFD, conferência fiscal, Kardex, financeiro ou relatórios existentes.
- Nenhuma escrita no Caché; nenhum dado pessoal real nem senha no git. Scripts e dados ficam em `C:\Projetos\SiagroB1\dados-atacadao\` (fora do git); **Tasks 1–3, 8 e 10 não geram commit**.
- Migrations por bundle no servidor; `DB:` trailer no commit que contém migration; escopos de commit: `master-data`, `invoice`, `financial`, `reports`, `platform`. Backend e frontend são dois repositórios (dois commits). Nunca push. Todo arquivo novo: `git add` na hora.
- Baixas entram nas contas reais; `SettledAmount`/`Status` só pelo `FinancialDocumentsRecalculateBalanceService`.
- XML/PDF só das notas de 2026; anos anteriores entram só com dados de tabela (DANFE/XML desabilitados).
- Todo flag explícito nas cargas pela API (lição das unidades com `Locked` nulo); `UNITS_OF_MEASURE.Code` ≤ 4 caracteres.

## Review Focus

1. Pessoa sem CPF/CNPJ e documento repetido entram sem erro (TaxId não é único) — teste na Task 2.
2. Reexecutar qualquer carga com o legado alterado não duplica nada (só entra o novo) — testes nas Tasks 2, 7 e 9.
3. Baixa maior que o título e vencimento anterior à emissão importam sem exceção; o status vira `Settled` — Task 6.
4. Nota de 2014–2025 sem XML: lista e detalhe abrem, DANFE/XML desabilitados e o endpoint de DANFE responde 404 limpo, não 500 — Tasks 4 e 5.
5. Chave de acesso duplicada na carga de notas (reemissão/inutilização) não derruba a carga inteira — Task 7.

---

### Task 1: Banco de arquivo — MAPA e leitura tipada dos cadastros

**Files (fora do git):**
- Create: `dados-atacadao/cadastros/lib/mapa.mjs`, `dados-atacadao/cadastros/lib/legado.mjs`, `dados-atacadao/cadastros/test/mapeamento.test.mjs`

**Interfaces:**
- Produces: `legado.mjs` exporta `query(sql: string, params?: object): Promise<object[]>` (SQL Server local `ATACADAO_LEGADO`, conexão por `LEGADO_CONN`); `mapa.mjs` exporta `getMapa(tipo: string, idLegado: string): Promise<string|null>` e `setMapa(tipo: string, idLegado: string, idNovo: string): Promise<void>`, sobre `migracao.MAPA(Tipo NVARCHAR(30), IdLegado NVARCHAR(60), IdNovo NVARCHAR(60), CriadoEm DATETIME2, PK(Tipo,IdLegado))` criada se faltar.

- [ ] **Step 1: Teste** `mapa idempotente` — `setMapa('pessoa','10','C000010')` duas vezes e `getMapa('pessoa','10') === 'C000010'`, uma só linha na tabela; `getMapa('pessoa','999') === null`.
- [ ] **Step 2:** `node --test cadastros/test` → FAIL (módulo inexistente).
- [ ] **Step 3:** Implementar os dois módulos (pacote `mssql` ou `pyodbc` não; usar `mssql` com autenticação do Windows via `msnodesqlv8`, a mesma conexão do `LEGADO_CONN`).
- [ ] **Step 4:** `node --test cadastros/test` → PASS.

### Task 2: Mapeamentos legado → DTO de cadastros (funções puras)

**Files (fora do git):**
- Create: `dados-atacadao/cadastros/lib/mapeamentos.mjs`, teste em `cadastros/test/mapeamento.test.mjs`

**Interfaces:**
- Consumes: linhas cruas de `Dados.Pessoas`, `Dados.Empresas`, `Dados.Produtos`, `Dados.UnidadeMedida`, `Dados.NaturezaOperacao` (+ itens), `Dados.CentroCusto`, `Dados.Contas`, `Dados.CondicoesPagamento`.
- Produces: `mapPessoa(row): {cardName, cardType: 'C'|'S', taxId: string|null, personType: 'F'|'J'|null, address}`; `mapEmpresa(row): BranchDto` com `issuesNfe=false`; `mapProduto(row)`; `mapUnidade(row): {code ≤4, locked:'N'}`; `mapConta(row): {type:'Bank'|'Cash'}`; `agruparNaturezas(rows, itens): {naturezas: UsageDto[], revisao: RevisaoItem[]}`; `pessoasElegiveis(): Promise<string[]>` (ids com CPF/CNPJ **ou** título **ou** nota).

- [ ] **Step 1: Testes** (nomes e asserções): `mapPessoa tipo 1 vira cliente` (`cardType==='C'`, `Tipo` 2/5/6 → `'S'`); `mapPessoa documento só dígitos` (`'12.345.678/0001-90'` → `'12345678000190'`, `personType==='J'`; 11 dígitos → `'F'`; vazio → `taxId===null, personType===null`, sem lançar); `documento repetido não é tratado` (duas pessoas com o mesmo CPF produzem dois DTOs); `mapUnidade sigla longa corta em 4 e Locked N`; `mapEmpresa 3 e 5 issuesNfe false`, `mapEmpresa 1 crt Simples`; `agruparNaturezas par dentro/fora do estado` (5102+6102 → uma natureza) e `agruparNaturezas divergência por produto vai para revisao` (dois itens com CSOSN diferentes → natureza sem CSOSN e uma linha em `revisao`).
- [ ] **Step 2:** `node --test cadastros/test` → FAIL.
- [ ] **Step 3:** Implementar `mapeamentos.mjs`; `Endereco_Municipio`/`Endereco_Uf` → código IBGE resolvendo em `Municipios` do SiagroB1 por nome+UF (função `resolverMunicipio(nome, uf)` injetada, para o teste não depender de rede); sem correspondência → endereço sem município e linha em `revisao`.
- [ ] **Step 4:** `node --test cadastros/test` → PASS.

### Task 3: Carga dos cadastros pela API (ensure idempotente)

**Files (fora do git):**
- Create: `dados-atacadao/cadastros/importar.mjs`; molde: `dados-tagui/siagro-import.mjs` (login, `ensure()`, log `+`/`=`)

**Interfaces:**
- Consumes: Tasks 1–2; `GATEWAY_URL`, `SIAGRO_USER`, `SIAGRO_PWD` por variável de ambiente.
- Produces: comando `node cadastros/importar.mjs [--dry-run] [--so=filiais,unidades,...]`; relatório `cadastros/relatorio-revisao.csv`; `migracao.MAPA` preenchida (`pessoa`, `produto`, `natureza`, `condicao`, `conta`, `filial`).

- [ ] **Step 1:** Escrever `ensure(entitySet, chave, dto)`: GET pela chave natural, POST se faltar, grava `MAPA`; para `USAGES` e `PAYMENT_CONDITIONS` (código identity) idempotência só por `MAPA`. Ordem: filiais 01, 02, 03, 05 → unidades → centros de custo → contas (+ conta `LEGADO`, tipo `Cash`) → condições usadas em notas → produtos → naturezas → pessoas elegíveis.
- [ ] **Step 2:** Contra uma cópia local do SiagroB1 STANDALONE (banco novo, nunca o da VPS): `--dry-run` imprime contagens por entidade; conferir contra o legado (pessoas elegíveis, 82 produtos, 36 centros, 47 contas lidas, 4 filiais).
- [ ] **Step 3:** Rodar de verdade; esperado: log só com `+`. Rodar de novo; esperado: log só com `=` e zero POST.
- [ ] **Step 4:** Entregar `relatorio-revisao.csv` (naturezas divergentes, municípios sem IBGE, as 4 contas que o Caché não conta) ao usuário.

### Task 4: Entidades e migration `LEGACY_NFES`, `LEGACY_NFE_ITEMS`, `LEGACY_NFE_EVENTS`

**Files:**
- Create: `SiagroB1.Domain/Entities/LegacyNfe.cs`, `LegacyNfeItem.cs`, `LegacyNfeEvent.cs`
- Modify: `SiagroB1.Infra/Context/AppDbContext.cs` (DbSets, índice único em `AccessKey`, `HasMaxLength` nas chaves), migrations em `SiagroB1.Migrations/AppContext/` (`AddLegacyNfeHistory`)
- Test: `SiagroB1.Application.Tests/Invoices/LegacyNfeModelTests.cs`

**Interfaces:**
- Produces: `LegacyNfe : BaseEntity { string IssuerTaxId; string IssuerName; string? BranchCode; int Number; int Series; DateTime IssueDate; string AccessKey; string? Protocol; LegacyNfeStatus Status (Authorized|Cancelled|Voided); string? RecipientName; string? RecipientTaxId; string? UsageName; decimal TotalAmount; string? AdditionalInfo; string? Xml; bool HasXml => Xml != null; ICollection<LegacyNfeItem> Items; ICollection<LegacyNfeEvent> Events }`; `LegacyNfeItem { Guid LegacyNfeKey; int LineNumber; string? ItemCode; string Description; string? Cfop; string? Cst; decimal Quantity, UnitPrice, TotalAmount; string? Unit }`; `LegacyNfeEvent { Guid LegacyNfeKey; LegacyNfeEventType Type (Cancellation|CorrectionLetter|Voiding); int Sequence; DateTime EventDate; string? Description; string? Xml }`. Enums em `SiagroB1.Domain/Enums`.

- [ ] **Step 1: Teste** `AccessKey é único` (InMemory não impõe índice: o teste inspeciona `context.Model.FindEntityType(typeof(LegacyNfe)).GetIndexes()` e exige índice único em `AccessKey`) e `tabelas com nome esperado` (`LEGACY_NFES`, `LEGACY_NFE_ITEMS`, `LEGACY_NFE_EVENTS`).
- [ ] **Step 2:** `dotnet test SiagroB1.Application.Tests --filter FullyQualifiedName~LegacyNfeModelTests` → FAIL.
- [ ] **Step 3:** Implementar entidades, mapeamento e gerar a migration (`dotnet ef migrations add AddLegacyNfeHistory --context AppDbContext --project SiagroB1.Migrations --startup-project SiagroB1.Web`); conferir que só cria as três tabelas.
- [ ] **Step 4:** teste → PASS; `dotnet build SiagroB1.sln` sem erro.
- [ ] **Step 5:** `git add` e commit `feat(invoice): cria tabelas do histórico de NF-e do legado` com `DB: AddLegacyNfeHistory`.

### Task 5: OData somente leitura do histórico + menu

**Files:**
- Create: `SiagroB1.Application/Services/LegacyNfes/LegacyNfeGetService.cs`, `SiagroB1.Web/Controllers/LegacyNfesController.cs`
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (registrar o serviço, **só no `AddStandAloneServices`** se existir bloco próprio), registro do EDM, migration de menu em `SiagroB1.Migrations/CommonContext/` (`AddLegacyNfeMenu`, item "Histórico de NF-e" no menu Fiscal, seguindo `20261105223537_AddMarketMenu.cs`)
- Test: `SiagroB1.Application.Tests/Invoices/LegacyNfeGetServiceTests.cs`

**Interfaces:**
- Consumes: Task 4.
- Produces: `LegacyNfeGetService.Query(): IQueryable<LegacyNfe>` (sem `Xml` projetado na lista); `GetXmlAsync(Guid key): Task<(string FileName, string Xml)>` — 404 `NotFoundException` quando `Xml` nulo ou chave inexistente; controller com `[EnableQuery]` em GET e `GET LegacyNfes({key})/Items`, `Events`, `GET LegacyNfes({key})/Xml`. **Sem POST/PATCH/DELETE** (rotas inexistentes).

- [ ] **Step 1: Testes:** `lista não traz o XML`; `GetXmlAsync nota sem XML lança NotFoundException`; `GetXmlAsync devolve nome número-série.xml`; `controller não expõe método de escrita` (reflexão: nenhum `[HttpPost|HttpPatch|HttpPut|HttpDelete]` em `LegacyNfesController`).
- [ ] **Step 2:** rodar → FAIL. **Step 3:** implementar; o serviço filtra por `AsNoTracking`. **Step 4:** rodar → PASS.
- [ ] **Step 5:** Commit `feat(invoice): expõe o histórico de NF-e do legado só para leitura` com `DB: AddLegacyNfeMenu`.

### Task 6: Serviço de importação de títulos e baixas

**Files:**
- Create: `SiagroB1.Application/Services/Financials/LegacyImport/FinancialLegacyImportService.cs`, `SiagroB1.Domain/Dtos/LegacyImport/LegacyTitleImportDto.cs`, `SiagroB1.Web/Controllers/FinancialLegacyImportController.cs`
- Modify: `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs`
- Test: `SiagroB1.Application.Tests/Financials/FinancialLegacyImportServiceTests.cs`

**Interfaces:**
- Consumes: `FinancialDocumentsRecalculateBalanceService.RecalculateAsync(AppDbContext, Guid)`.
- Produces: `LegacyTitleImportDto { string Code /* LEG-CP-<id> | LEG-CR-<id> */; FinancialDirection Direction; string CardCode; string BranchCode; DateTime DocumentDate; DateTime DueDate; decimal NetAmount; string? CostCenterCode; string? DocumentNumber; string? Comments; List<LegacyAllocationDto> Settlements }` com `LegacyAllocationDto { DateTime Date; string? FinancialAccountCode; decimal Amount; decimal InterestAmount; decimal DiscountAmount; string? Reference }`; `ImportAsync(IReadOnlyList<LegacyTitleImportDto> batch): Task<LegacyImportResult { int Created; int Skipped; List<LegacyImportError> Errors }>`; endpoint `POST /odata/FinancialLegacyImport/Import` (`[Authorize(Roles = ...)]` admin), `403/404` quando `Migration:LegacyImportEnabled` for falso.
- Regras: título existente pelo `Code` → `Skipped` (baixas novas de título existente entram, identificadas por `Reference = <id da baixa>`); `OriginType=Manual`, `Nature=Firm`; `Comments` cortado em 500; **sem lançamento contábil e sem série de numeração**; aceita vencimento < emissão e baixa > saldo; `Origin=Manual` nas baixas; `SettledAmount`/`Status` só via `RecalculateAsync` dentro do lote.

- [ ] **Step 1: Testes:** `cria título e baixa e recalcula status` (valor 100, baixa 100 → `Settled`, `SettledAmount==100`); `baixa maior que o título vira Settled sem exceção` (100 / 130); `vencimento anterior à emissão é aceito`; `reimportar o mesmo lote não duplica` (`Created==0`, `Skipped==n`); `baixa nova de título já importado entra` (segunda carga com +1 baixa → 2 baixas); `histórico acima de 500 é cortado`; `desligado por configuração lança` (`LegacyImportEnabled=false`); `não gera lançamento contábil` (nenhuma linha em `AccountingEntries`); `item inválido vai para Errors e não aborta o lote` (cardCode inexistente).
- [ ] **Step 2:** rodar → FAIL. **Step 3:** implementar em `IUnitOfWork` com transação por lote de 500; conta financeira inexistente → usa a conta `LEGADO`. **Step 4:** rodar → PASS; rodar também `FinancialDocumentsRecalculateBalanceServiceTests` (não pode quebrar).
- [ ] **Step 5:** Commit `feat(financial): importa títulos e baixas do sistema legado em lote`.

### Task 7: Carga do histórico de NF-e por SQL direto

**Files (fora do git):**
- Create: `dados-atacadao/nfe/carregar-historico.mjs`, `dados-atacadao/nfe/test/historico.test.mjs`

**Interfaces:**
- Consumes: `ATACADAO_LEGADO` (`Dados.NotaFiscal`, itens, cancelamentos, CC-e, inutilizações); `SIAGRO_CONN` (banco do SiagroB1, **nunca a produção sem confirmação do usuário**); pasta `--xml-dir` opcional (XML/PDF de 2026).
- Produces: `mapNota(row): LegacyNfe`, `mapEventos(...)`, `carregar({dryRun, xmlDir})`; reexecutável pela `AccessKey`.

- [ ] **Step 1: Testes:** `mapNota autorizada, cancelada e inutilizada` (status correto; inutilizada sem chave recebe chave sintética `INUT-<emitente>-<série>-<número>`); `reexecução não duplica` (segunda carga → 0 inserções); `chave repetida entra uma vez e vai para o relatório` (não aborta); `nota sem XML fica com HasXml=false`; `XML de 2026 é anexado pela chave` (arquivo `<chave>.xml` em `--xml-dir`).
- [ ] **Step 2:** `node --test nfe/test` → FAIL. **Step 3:** implementar com `MERGE` por `AccessKey`; eventos achados pelas tabelas de cancelamento/CC-e/inutilização do legado e, quando houver, pelo XML de evento da pasta. **Step 4:** PASS; carga no banco local de teste e conferir totais: 2.551 notas, 2.354 autorizadas, 175 canceladas, 20 inutilizadas.

### Task 8: DANFE do histórico (Reports)

**Files:**
- Modify: `SiagroB1.Reports/Services/DanfeReportService.cs` (nova `GenerateLegacyPdfAsync(Guid legacyNfeKey)`; **não** tornar `Render` público), `SiagroB1.Reports/Controllers/DanfeController.cs`
- Test: `SiagroB1.Application.Tests/Reports/DanfeReportServiceTests.cs`

**Interfaces:**
- Produces: `Task<(byte[] Pdf, string FileName)> GenerateLegacyPdfAsync(Guid legacyNfeKey)` — lê `LegacyNfe.Xml`, `cancelled = Status == Cancelled`, sem logo; `POST /reports/Danfe/legacy/{key:guid}/print`.

- [ ] **Step 1: Testes** (no padrão do arquivo): `DANFE do histórico gera PDF a partir do XML`; `nota sem XML lança NotFoundException` (controller devolve 404); `nota cancelada marca cancelada`.
- [ ] **Step 2:** FAIL. **Step 3:** implementar reaproveitando `Render`. **Step 4:** PASS.
- [ ] **Step 5:** Commit `feat(reports): imprime DANFE do histórico de NF-e do legado`.

### Task 9: Exportação ZIP inclui `Historico/`

**Files:**
- Modify: `SiagroB1.Reports/Services/NfeExportService.cs`
- Test: `SiagroB1.Application.Tests/Reports/NfeExportServiceTests.cs`

**Interfaces:**
- Consumes: `LegacyNfe` com `Xml`. Produces: pasta `Historico/` no ZIP com `<AccessKey>.xml` das notas do período que têm XML; período sem histórico não cria a pasta.

- [ ] **Step 1: Testes:** `zip traz Historico com o XML das notas do período`; `nota do histórico sem XML não entra`; `período sem histórico não cria a pasta`; `exportação existente continua igual`.
- [ ] **Step 2:** FAIL. **Step 3:** implementar. **Step 4:** PASS. **Step 5:** Commit `feat(reports): inclui o histórico do legado na exportação de XML`.

### Task 10: Carga de títulos e baixas (script)

**Files (fora do git):**
- Create: `dados-atacadao/titulos/importar-titulos.mjs`, `dados-atacadao/titulos/test/titulos.test.mjs`, `dados-atacadao/titulos/conferencia.mjs`

**Interfaces:**
- Consumes: Task 6 (endpoint) e `migracao.MAPA` (pessoa → `CardCode`, filial, conta, centro).
- Produces: `mapTitulo(rowCP|rowCR, baixas, mapa): LegacyTitleImportDto`; comando `node titulos/importar-titulos.mjs [--dry-run]` (lotes de 500); `conferencia.mjs` por empresa e direção: quantidade e soma de títulos, de baixas, e lista de títulos em que o status do legado diverge do recalculado.

- [ ] **Step 1: Testes:** `mapTitulo pagar usa LEG-CP-id`, `mapTitulo receber usa LEG-CR-id`; `baixa sem conta cai na conta LEGADO`; `Acréscimo e Juros somam em InterestAmount, Valor fica em Amount`; `título de pessoa sem documento usa o CardCode do MAPA`; `pessoa fora do MAPA vai para exceções, não aborta`.
- [ ] **Step 2:** FAIL. **Step 3:** implementar. **Step 4:** PASS.
- [ ] **Step 5:** Ensaio no banco local: totais batem com o legado (CP 28.401 / R$ 45.796.471,90; CR 9.257 / R$ 4.880.736,56; baixas CP/CR conforme a cópia); segunda execução → 0 criados; entregar relatório de exceções e de divergência de status ao usuário.

### Task 11: Tela "Histórico de NF-e" (repositório do frontend)

**Files (repo `siagro-b1-frontend`, outro worktree/commit):**
- Create: view/controller TS da lista e do detalhe em `webapp/` seguindo uma tela de lista + ObjectPage existente (ex.: Documentos de Saída); i18n pt-BR; rota; testes do projeto
- Test: teste do controller (padrão QUnit/OPA do repositório) — `yarn test`

**Interfaces:**
- Consumes: OData `LegacyNfes` (Task 5) e `POST /reports/Danfe/legacy/{key}/print` (Task 8); `openDanfeViewer`.
- Produces: lista com filtros emitente, período (`<=` inclui o último dia), número, destinatário, status; detalhe com Itens e Eventos; botões "DANFE" e "XML" **desabilitados** quando `hasXml=false`.

- [ ] **Step 1: Testes:** `botões desabilitados sem XML`, `filtro de período inclui o último dia`, `lista não expõe ações de escrita`.
- [ ] **Step 2:** `yarn test` → FAIL. **Step 3:** implementar (skills `ui5:*` e a regra de Form/ColumnLayout). **Step 4:** `yarn ts-typecheck && yarn lint && yarn test` → PASS; verificar no navegador com a stack local (Playwright) com notas carregadas pela Task 7.
- [ ] **Step 5:** Commit no frontend `feat(invoice): adiciona a tela de histórico de NF-e do legado`.

### Task 12: Instalar na VPS e roteiro da virada

**Files:**
- Create: `docs/superpowers/runbooks/2026-atacadao-virada.md` (no backend, versionado, **sem senha**)
- Fora do git: roteiro de deploy das migrations/binários na instância `atacadao` (molde `create-atacadao.sh`)

- [ ] **Step 1:** Fundir as branches (decisão do usuário), gerar bundles `AddLegacyNfeHistory` e `AddLegacyNfeMenu`, aplicar na `ATACADAO_SIAGRO`/`_COMMON` **antes** de subir o Web novo; ligar `Migration:LegacyImportEnabled=true` só durante a carga.
- [ ] **Step 2:** Restaurar `ATACADAO_LEGADO` na VPS (backup do banco local) e rodar Tasks 3, 7 e 10 contra a instância; conferir com o usuário.
- [ ] **Step 3:** Runbook com os cinco passos da entrega 5 (naturezas revisadas pela contabilidade; A1 e série/próximo número por filial a partir de `NotaFiscalSequenciaNumeracao`; dia do corte com nova cópia + cargas incrementais + conferência; `IssuesNfe=true` nas filiais 01/02 e `Financial:*` ajustadas; lançamento de ajuste de saldo por conta na data de corte; Caché só consulta e depois desligado). Incluir: trocar `admin/1234`, copiar as pastas `nfe\` de 2026 do servidor, desligar `LegacyImportEnabled`.
- [ ] **Step 4:** Commit `docs(platform): documenta a virada do Atacadão da Grama do legado`.

## Auto-revisão

- Cobertura do desenho: entrega 2 → Tasks 1–3; entrega 3 → 4, 5, 7, 8, 9, 11; entrega 4 → 6, 10; entrega 5 → 12; entregas 0–1 já feitas.
- Fica para quem implementa (spec §7): mapeamento de tipos e lote da cópia já resolvidos na entrega 1; IBGE e formato do relatório de revisão na Task 2/3; contrato da entrada do DANFE na Task 8; serviço de títulos na Task 6; eventos nas pastas na Task 7.
- Nomes consistentes: `LegacyNfe*`, `LegacyTitleImportDto`, `FinancialLegacyImportService`, `migracao.MAPA` usados igual em todas as tasks.
