# GAC-1226 fatia 1 (Parte B) — Nota de venda criada no SAP pela Service Layer, a partir da carga — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

> **Parte A vem antes.** As quatro tarefas de `docs/superpowers/plans/2026-11-27-gac-1226-disable-sap-link.md` (design, seção 2A) são executadas primeiro, nos mesmos worktrees e no mesmo branch deste plano, e não são repetidas aqui. Valem sobre o texto delas as duas correções do topo daquele arquivo: (1) no "Faturar" em SAPB1 o seletor "Tipo de documento" fica visível com "NF-e" e "Outros / Sem NF", padrão "NF-e"; (2) o aviso de SAPB1 do diálogo é removido sem texto novo. A linha de worktree/branch da Parte A é substituída pela deste plano.

**Goal:** Em filial ligada de SAPB1, "Faturar" da carga cria o esboço da nota de saída no SAP, "Transmitir NF-e" o efetiva em nota, e o Siagro recebe de volta número, série, chave e situação.

**Architecture:** Serviços próprios do SAP atrás das mesmas telas e ações do STANDALONE, trocados por modo na inicialização (`case "SAPB1"` do `Program.cs`); o código que emite pela SEFAZ não é tocado. Um portão novo (`NfeIssuanceGate`) responde "esta filial emite pelo fluxo do Siagro?", separado do portão de imposto. Toda chamada que grava no SAP é precedida de um registro em `SAP_DOCUMENT_REQUESTS`, gravado fora da transação de negócio, e a referência desse registro vai em `Comments` do esboço para localizar o documento depois.

**Tech Stack:** .NET 10 / EF Core / xUnit + EF InMemory (`SiagroB1.Application.Tests`), `B1SLayer` 2.1.2 (já referenciado em `SiagroB1.Infra.csproj`, nunca usado), OpenUI5 1.141 + TypeScript / QUnit.

**Spec:** `docs/superpowers/specs/2026-11-26-gac-1226-sap-sales-invoice-issuance-design.md`, seções 3 a 13.

## Global Constraints

- Dois repositórios, dois commits por tarefa quando ela toca os dois. Nunca `git push`. Nunca merge na `main`.
- Worktrees `C:\Projetos\SiagroB1\worktrees\gac-1226-sap-sales\{backend,frontend}`, branch `feature/gac-1226-sap-sales-invoice`: backend criado de `feature/gac-1226-sap-document-issuance`, frontend de `main`, com `yarn install` próprio (sem junction de `node_modules`). As pastas principais não são tocadas.
- Conferir `git branch --show-current` antes de cada commit; `git add` em todo arquivo novo logo após criá-lo.
- Commit: `tipo(escopo): descrição em pt-BR` + `Refs: GAC-1226` + `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`; `DB: <Migration>` quando houver migration. Escopos: `purchase-contract sales-contract shipment storage invoice financial weighing partner master-data security reports sap platform`.
- Identificadores em inglês; texto de tela e mensagens de erro em pt-BR.
- **Não alterar `NfeIssueServiceBase` nem suas subclasses.** `SalesInvoicesNfeIssueServiceTests` e os demais testes de NF-e do STANDALONE ficam verdes sem edição, salvo os que afirmam o texto de `TaxPayerComments`.
- Senha do SAP nunca no repositório: `SAPB1:Password` fica vazia nos appsettings e entra por `SAPB1__Password` ou pelo instalador.
- Nenhum campo de usuário é criado no SAP. Nenhum teste automatizado fala com SAP, InvOne ou rede: usa-se o cliente falso da Task B3.
- Parâmetros novos de construtor entram **no fim e opcionais** (`= null`): os testes existentes constroem os serviços por posição.
- Serviço novo é registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (`AddSapServices` 68-80, `AddStandAloneServices` 82-96, `AddApplicationServices` a partir da 98) ou no `case "SAPB1"` de `SiagroB1.Web/Program.cs` (115-156). Ação/função OData é declarada em `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` e ganha um caso em `SiagroB1.Application.Tests/Sap/SapIssuanceEdmTests.cs` (criar na B2, no molde de `SapIntegrationSettingsEdmTests.cs`).
- Armadilhas do projeto: `Rollback`/`Commit` sem transação aberta é silencioso no `UnitOfWork`; `CommitMode.Deferred` não comita nem desfaz (e desliga ganchos de recálculo); o EF InMemory não desfaz no rollback, não aplica índice único nem FK, e aceita LINQ que o SQL Server não traduz (provar atomicidade pelo protocolo, com um `RecordingUnitOfWork` como o de `ShipmentLoadsLinkSapInvoiceServiceTests.cs:71-80`); escopo novo de DI não herda a empresa (copiar `SapInvoiceSyncService.RunInCompanyScopeAsync`, 253-259).
- Colunas do SAP e do InvOne **não lidas** no levantamento: `NFN1`, `OWHS`, `OCTG`, `ODRF`, `OINV.draftKey` e as colunas de data e motivo de `Process`. Cada tarefa que as mapeia começa por um passo de conferência no banco (somente leitura, com o login SQL da aplicação). O que este plano cita dessas tabelas é suposição marcada como tal.

## Review Focus

1. **Clique repetido, timeout ou queda entre o SAP e o commit** não podem deixar esboço ou nota em dobro, nem documento Confirmado sem esboço; a limpeza de órfãos não pode apagar o esboço de um faturamento em andamento. Testes nas Tasks B9, B11 e B12.
2. **Recusa do SAP por cadastro** (ex.: `1320000258 - Select business partner assigned to specified branch`, mais provável quando o "Cliente da nota" difere do cliente do contrato): nada gravado no Siagro, mensagem original na tela com o prefixo "O SAP recusou:". Testes nas Tasks B3 e B9; conferência na B16.
3. **Ambiente apontando para a empresa errada**: homologação do Siagro que lê o SAP de produção, e banco do InvOne compartilhado entre produção e teste. O cliente recusa gravar quando `SAPB1:CompanyDB` difere do banco de `ConnectionStrings:SapDB`; a sincronização ignora chave do InvOne que não é da nota do documento. Testes nas Tasks B3 e B12.
4. **Depois que a nota existe no SAP**: estornar, cancelar, excluir, "Informar Nota Fiscal" e transmitir de novo ficam bloqueados em qualquer `NfeStatus`, inclusive Rejeitada; o cancelamento feito no SAP volta e cancela o documento. Testes nas Tasks B10, B11 e B12.
5. **Quem não entrou no fluxo não muda**: filial desligada, documento "Outro", documento avulso e STANDALONE (salvo o bloco de observações em filial que emite). Testes nas Tasks B2, B6 e B7, mais as suítes existentes intactas.

---

### Task B1: Modelo de dados e migration

**Files:**
- Modify: `SiagroB1.Domain/Entities/SalesInvoice.cs` (junto de `SapDocEntry`, 181-190)
- Modify: `SiagroB1.Domain/Entities/Branch.cs`, `SiagroB1.Domain/Entities/ShipmentLoad.cs` (junto de `TruckDriverName`, 61-64)
- Create: `SiagroB1.Domain/Entities/SapDocumentRequest.cs`, `SiagroB1.Domain/Enums/SapRequestEnums.cs`
- Modify: `SiagroB1.Infra/Context/AppDbContext.cs` (`DbSet` perto da 99; índices)
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoiceNfeLock.cs` (`SapLinkFields` 53-58; `ResetIssuanceFields` 156-178)
- Create: migration `AddSapSalesInvoiceIssuance` em `SiagroB1.Migrations/AppContext/`
- Test: `SiagroB1.Application.Tests/SalesInvoices/SalesInvoiceSapLinkLockTests.cs`

**Interfaces:**
- Produces: `SalesInvoice.SapDraftEntry (int?)`; `Branch.SapNfSequenceCode (int?)`, `Branch.SapWarehouseCode (string?, VARCHAR(8))`; `ShipmentLoad.TrailerPlates (string?, VARCHAR(60))`;
  `SapDocumentRequest { Guid Key; SapRequestDocumentType DocumentType; Guid DocumentKey; SapRequestOperation Operation; string Reference (VARCHAR(12)); SapRequestStatus Status; int? SapDraftEntry; int? SapDocEntry; string? LastError (VARCHAR(1000)); string? CreatedBy (VARCHAR(100)); DateTime CreatedAt; DateTime? UpdatedAt }`, tabela `SAP_DOCUMENT_REQUESTS`, `DbSet<SapDocumentRequest> SapDocumentRequests`;
  `enum SapRequestDocumentType { SalesInvoice = 0 }`, `enum SapRequestOperation { CreateDraft = 0, ConvertDraft = 1, DeleteDraft = 2 }`, `enum SapRequestStatus { Pending = 0, Succeeded = 1, Failed = 2, Unknown = 3 }`. Índices não únicos em `(DocumentType, DocumentKey)` e em `Reference`.

- [ ] **Step 1: Testes que falham** em `SalesInvoiceSapLinkLockTests`:

```csharp
[Fact] public void Creation_never_starts_with_a_sap_draft()
{   var invoice = new SalesInvoice { CardCode = "C1", SapDraftEntry = 131416 };
    SalesInvoiceNfeLock.ResetIssuanceFields(invoice);
    Assert.Null(invoice.SapDraftEntry); }

[Fact] public async Task Patch_cannot_write_the_sap_draft_entry()
{   // grava com SapDraftEntry = 131416; simula SetValues com 999; RestoreIssuanceFields(entry)
    Assert.Equal(131416, entry.Property(nameof(SalesInvoice.SapDraftEntry)).CurrentValue); }
```

- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SalesInvoiceSapLinkLockTests"` → `error CS1061` (`SapDraftEntry` não existe).
- [ ] **Step 3: Implementar** propriedades, entidade, enums, `DbSet` e índices; incluir `SapDraftEntry` em `SapLinkFields` e em `ResetIssuanceFields`.
- [ ] **Step 4: Gerar a migration** com `dotnet ef migrations add AddSapSalesInvoiceIssuance --context AppDbContext --project SiagroB1.Migrations --startup-project SiagroB1.Web` (conferir a pasta de saída das migrations vizinhas, ex.: `20261125124157_AddSalesInvoiceDivergences.cs`). Ler o arquivo gerado: só `AddColumn` anuláveis e `CreateTable`; nada alterado ou removido. Não aplicar em banco nenhum além da cópia local da Task B16.
- [ ] **Step 5: Rodar e ver passar**, depois `dotnet build SiagroB1.sln` → `0 Erro(s)`.
- [ ] **Step 6: Commit** `feat(sap): crie os dados da emissão de nota de venda pelo SAP` com `DB: AddSapSalesInvoiceIssuance`.

### Task B2: `NfeIssuanceGate` e a função de exposição

**Files:**
- Create: `SiagroB1.Application/Services/Taxes/NfeIssuanceGate.cs`
- Create: `SiagroB1.Web/Actions/Taxes/NfeIssuanceIsActiveController.cs` (molde: `TaxCalculationIsActiveController.cs`, 19 linhas)
- Modify: `ODataConfigurations.cs` (junto da 2127-2129); `ServiceCollectionExtensions.cs` (junto da 584)
- Test: `SiagroB1.Application.Tests/Taxes/NfeIssuanceGateTests.cs`, `SiagroB1.Application.Tests/Sap/SapIssuanceEdmTests.cs`

**Interfaces:**
- Consumes: `Branch.IssuesNfe/SapNfSequenceCode/SapWarehouseCode` (B1); `ErpMode.IsSapB1/IsStandalone`; `ICompanyContext.CompanyCode`, `ICompanyCatalog.DefaultCompanyCode` (`SiagroB1.Infra.Companies`; falsos em `Tests/Support/FakeCompanyContext.cs` e `FakeCompanyCatalog.cs`).
- Produces:

```csharp
public class NfeIssuanceGate(IUnitOfWork db, IConfiguration configuration, ICompanyContext company, ICompanyCatalog catalog)
{
    public bool IsSapB1 { get; }
    /// STANDALONE: Branch.IssuesNfe (idêntico ao TaxCalculationGate). SAPB1: IssuesNfe + sequência + depósito + empresa padrão do deploy.
    public Task<bool> IsActiveAsync(string? branchCode);
    /// STANDALONE: igual a IsActiveAsync. SAPB1: além disso, documento de carga, Normal, não devolução, tipo NF-e.
    public Task<bool> IsActiveForDocumentAsync(string? branchCode, Guid? shipmentLoadKey, SalesInvoiceType type, TaxDocumentKind kind, bool isNfeReturn);
    public Task<bool> IsActiveForDocumentAsync(SalesInvoice invoice);
}
```
  Função OData `NfeIssuanceIsActive(BranchCode)` → `bool`.

- [ ] **Step 1: Testes que falham** (`NfeIssuanceGateTests`):

```csharp
[Fact] Standalone_branch_that_issues_is_active                       // IssuesNfe=true, sem campos do SAP → true
[Theory] [InlineData(true, 44, "02", true)] [InlineData(true, null, "02", false)]
         [InlineData(true, 44, null, false)] [InlineData(false, 44, "02", false)]
         Sapb1_branch_needs_switch_sequence_and_warehouse(bool issues, int? sequence, string? warehouse, bool expected)
[Fact] Sapb1_company_other_than_the_default_is_inactive              // contexto "0002", padrão "0001" → false
[Fact] Sapb1_loose_document_is_out_of_scope                          // shipmentLoadKey null → false
[Fact] Sapb1_other_kind_document_is_out_of_scope                     // TaxDocumentKind.Other → false
[Fact] Sapb1_load_nfe_document_is_in_scope                           // carga + Normal + Nfe → true
[Fact] Standalone_document_scope_equals_the_branch_rule              // avulso em filial que emite → true
```
  E, no EDM: `NfeIssuanceIsActive` é função com parâmetro `BranchCode` e retorno booleano.

- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~NfeIssuanceGateTests|FullyQualifiedName~SapIssuanceEdmTests"` → `error CS0246`.
- [ ] **Step 3: Implementar** portão (consultas `AsNoTracking`), controller (o segmento chega com aspas simples: `Trim('\'')`), EDM e registro.
- [ ] **Step 4: Rodar e ver passar**; `TaxCalculationGateTests` continua verde.
- [ ] **Step 5: Commit** `feat(sap): separe o portão de emissão de NF-e do portão de imposto`.

### Task B3: Cliente da Service Layer, configuração, guarda de ambiente e instalador

**Files:**
- Create: `SiagroB1.Domain/Interfaces/ISapServiceLayerClient.cs`, `SiagroB1.Domain/Dtos/Sap/SapDraftRequest.cs`, `SiagroB1.Domain/Exceptions/SapResultUnknownException.cs`
- Create: `SiagroB1.Infra/Sap/SapServiceLayerOptions.cs`, `SiagroB1.Infra/Sap/SapServiceLayerError.cs`, `SiagroB1.Infra/Sap/B1SLayerServiceLayerClient.cs`
- Modify: `SiagroB1.Web/Program.cs` (depois da 140); `SiagroB1.Web/appsettings.Yokotobi-Development.json` (16-19), `-Staging.json` (16-19), `-Production.json` (16-18, que hoje não tem `ServiceLayerUrl`)
- Modify: `installer/SiagroB1.Installer.Core/Settings/InstallSettings.cs` (24), `ServiceSettingsMapper.cs` (46-49 e 114), `installer/SiagroB1.Installer/Wizard/SetupPages.cs` (209-217)
- Create: `SiagroB1.Application.Tests/Support/FakeSapServiceLayerClient.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapServiceLayerOptionsTests.cs`, `installer/SiagroB1.Installer.Tests/Settings/ServiceSettingsMapperTests.cs`, `RepositoryDefaultsTests.cs` (66-68), `SecretMaskerTests.cs`

**Interfaces:**
- Produces:

```csharp
public interface ISapServiceLayerClient
{
    Task<SapDocumentResult> CreateDraftAsync(SapDraftRequest draft, CancellationToken ct = default);     // POST /Drafts → 201
    Task DeleteDraftAsync(int draftEntry, CancellationToken ct = default);                               // DELETE /Drafts(n) → 204; 404 = sucesso
    Task ConvertDraftAsync(int draftEntry, CancellationToken ct = default);                              // POST /DraftsService_SaveDraftToDocument {"Document":{"DocEntry":n}} → 204
    Task<SapDocumentResult?> FindDraftByReferenceAsync(string reference, string cardCode, CancellationToken ct = default);
    Task<SapDocumentResult?> FindInvoiceByReferenceAsync(string reference, string cardCode, CancellationToken ct = default);
}
// Nomes das propriedades = nomes do JSON da Service Layer.
public record SapDraftRequest(string DocObjectCode, string CardCode, int BPL_IDAssignedToInvoice, string DocDate, int SequenceCode,
    int PaymentGroupCode, string Comments, string? ClosingRemarks, SapDraftTaxExtension TaxExtension, IReadOnlyList<SapDraftLine> DocumentLines);
public record SapDraftTaxExtension(string Incoterms, string? Carrier, string? Vehicle, string? VehicleState, decimal NetWeight, decimal GrossWeight);
public record SapDraftLine(string ItemCode, decimal Quantity, decimal UnitPrice, string WarehouseCode, int Usage);
public record SapDocumentResult(int DocEntry, int? DocNum, decimal DocTotal, int? SequenceSerial, string? SeriesString, IReadOnlyList<SapDocumentLineResult> DocumentLines);
public record SapDocumentLineResult(string? TaxCode, string? CFOPCode);

public sealed record SapServiceLayerOptions(string? Url, string? CompanyDb, string? UserName, string? Password, bool AllowUntrustedCertificate, string? SapDatabase)
{
    public static SapServiceLayerOptions From(IConfiguration configuration);   // SAPB1:* + Initial Catalog de ConnectionStrings:SapDB
    public bool IsConfigured { get; }
    public string? WriteBlockReason { get; }                                   // null = pode gravar
    public void EnsureWritable();                                              // DefaultException(WriteBlockReason)
}
public static class SapServiceLayerError { public static string? Parse(string? responseBody); }
```
- Contrato de erro: recusa do SAP (HTTP 4xx com `error.message`) → `DefaultException("O SAP recusou: " + message)`; timeout ou falha de conexão (resultado desconhecido) → `SapResultUnknownException`. As buscas usam `$filter=contains(Comments,'SIAGRO <ref>') and CardCode eq '<code>'` em `Drafts` e `Invoices`.
- `FakeSapServiceLayerClient`: listas `CreatedDrafts`, `DeletedDrafts`, `ConvertedDrafts`; propriedades programáveis `NextDraft`, `InvoiceByReference`, `DraftByReference`, `FailCreateWith`, `FailConvertWith`, `FailDeleteWith`.

- [ ] **Step 1: Testes que falham** (`SapServiceLayerOptionsTests`):

```csharp
[Fact] Company_db_different_from_the_sql_database_blocks_writing()
{   // SapDB "...Database=SBO_YOKOTOBI_PRD;..." e SAPB1:CompanyDB = "SBO_YOKOTOBI_YJ_TST"
    Assert.Contains("SBO_YOKOTOBI_YJ_TST", options.WriteBlockReason); Assert.Contains("SBO_YOKOTOBI_PRD", options.WriteBlockReason);
    Assert.Throws<DefaultException>(options.EnsureWritable); }
[Fact] Same_database_in_another_case_allows_writing                  // WriteBlockReason == null
[Fact] Missing_password_is_not_configured                            // IsConfigured == false e WriteBlockReason != null
[Fact] Error_body_of_the_service_layer_yields_the_original_message()
{   var body = """{"error":{"code":"-5002","message":"1320000258 - Select business partner assigned to specified branch '3'"}}""";
    Assert.Equal("1320000258 - Select business partner assigned to specified branch '3'", SapServiceLayerError.Parse(body)); }
[Fact] Body_that_is_not_json_yields_null
```
  No instalador: `ToEdits(ServiceKind.Web, sapB1)` contém `SAPB1:CompanyDB`, `SAPB1:UserName`, `SAPB1:Password` e `SAPB1:AllowUntrustedCertificate`; a leitura (114) devolve os mesmos valores; a senha é mascarada; as quatro chaves entram no `[Theory]` de chaves novas oferecidas na atualização.

- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SapServiceLayerOptionsTests"` e `dotnet test installer/SiagroB1.Installer.Tests` (solução própria: `installer/SiagroB1.Installer.sln`) → erro de compilação.
- [ ] **Step 3: Consultar a documentação do `B1SLayer` 2.1.2 pelo context7** antes de escrever o cliente: como aceitar certificado autoassinado, como a sessão é reaproveitada e renovada (o servidor expira em 30 min) e qual exceção carrega o corpo do erro. Suposição a confirmar: uma `SLConnection(url, companyDb, user, password)` única por processo faz login e novo login sozinha.
- [ ] **Step 4: Implementar.** `B1SLayerServiceLayerClient` é singleton, cria a conexão na primeira chamada e chama `options.EnsureWritable()` no início dos três métodos que gravam. Registrar no `case "SAPB1"`: `AddSingleton(SapServiceLayerOptions.From(builder.Configuration))` e `AddSingleton<ISapServiceLayerClient, B1SLayerServiceLayerClient>()`. Appsettings da Yokotobi: `CompanyDB`, `UserName` = `manager`, `Password` = `""`, `AllowUntrustedCertificate` = `true`; na produção, também `ServiceLayerUrl`. Não copiar credenciais para exemplos ou documentação.
- [ ] **Step 5: Rodar e ver passar**; `dotnet build SiagroB1.sln`.
- [ ] **Step 6: Commit** `feat(sap): conecte o backend à Service Layer com guarda de ambiente`.

### Task B4: Listas do SAP (sequência de NF e depósito) e validação da filial

**Files:**
- Create: `SiagroB1.Domain/Entities/SAP/SapNfSequence.cs` (`NFN1`), `SapStockWarehouse.cs` (`OWHS`); Modify: `SiagroB1.Infra/Context/SapErpDbContext.cs`
- Create: `SiagroB1.Application/Services/SAP/SapIssuanceLookupService.cs`, `SiagroB1.Domain/Dtos/Sap/SapOptionDto.cs`
- Create: `SiagroB1.Web/Functions/Sap/SapIssuanceLookupsController.cs`; Modify: `ODataConfigurations.cs`, `Program.cs` (`case "SAPB1"`)
- Modify: `SiagroB1.Application/Services/BranchService.cs` (construtor na 12; chamadas em `CreateAsync` 24-27 e `UpdateAsync` 62-65; validação nova ao lado de `ValidateNfeIssuance`, 95-103)
- Test: `SiagroB1.Application.Tests/Branches/BranchServiceSapIssuanceTests.cs` (molde: `BranchServiceIssuesNfeTests.cs`), `Sap/SapIssuanceLookupServiceTests.cs`, `Sap/SapIssuanceEdmTests.cs`

**Interfaces:**
- Consumes: `SapServiceLayerOptions` (B3).
- Produces: `SapOptionDto { string Code; string Name; }`; `SapIssuanceLookupService(SapErpDbContext sap)` com `Task<IReadOnlyList<SapOptionDto>> NfSequencesAsync()` e `Task<IReadOnlyList<SapOptionDto>> WarehousesAsync(string branchCode)`; funções OData `SapNfSequences()` e `SapWarehouses(BranchCode)` devolvendo coleção de `SapOptionDto` (em STANDALONE o serviço não está registrado: resolver com `GetService` e responder 400, como `SapIntegrationSettingsController.cs:77-78`); `BranchService(AppDbContext context, IConfiguration configuration, SapServiceLayerOptions? serviceLayer = null, SapIssuanceLookupService? lookups = null)`.

- [ ] **Step 1: Conferir as colunas no banco** (somente leitura): `SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME IN ('NFN1','OWHS')` no SAP de produção, com o login SQL da aplicação. Suposições: `OWHS.WhsCode`, `WhsName`, `BPLid`, `Inactive` são nomes padrão do SAP B1 e devem existir; de `NFN1` este plano **não afirma coluna nenhuma** além de existir um código de sequência (o valor 44 da nota real) e um nome. Mapear só o que a consulta mostrar, com os tipos exatos (tipo errado só estoura contra o banco real, nunca no InMemory). Registrar o resultado no corpo do commit.
- [ ] **Step 2: Testes que falham** (`BranchServiceSapIssuanceTests`):

```csharp
[Fact] Sapb1_switch_without_sequence_or_warehouse_is_refused
       // "Para emitir NF-e pelo Siagro com o SAP, informe a sequência de nota fiscal e o depósito do SAP."
[Fact] Sapb1_switch_without_service_layer_is_refused                 // mensagem = options.WriteBlockReason
[Fact] Sapb1_sequence_that_is_not_in_the_sap_list_is_refused         // 999 fora da lista
[Fact] Sapb1_switch_with_both_fields_is_saved                        // SapNfSequenceCode = 44, SapWarehouseCode = "02"
[Fact] Sapb1_switch_off_accepts_empty_fields
[Fact] Standalone_ignores_the_sap_fields                             // regra do CRT/UF continua a única
```
  `SapIssuanceLookupServiceTests`: depósitos filtrados pela filial 3 e sem os inativos; sequências ordenadas pelo código.

- [ ] **Step 3: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~BranchServiceSapIssuanceTests|FullyQualifiedName~SapIssuanceLookupServiceTests"`.
- [ ] **Step 4: Implementar** entidades (somente leitura, `AsNoTracking`), serviço, funções e validação (só em SAPB1 e só com a chave ligada).
- [ ] **Step 5: Rodar e ver passar**, incluindo `FullyQualifiedName~Branches`.
- [ ] **Step 6: Commit** `feat(master-data): escolha sequência de NF e depósito do SAP na filial`.

### Task B5: Condição de pagamento por fonte dupla no Complemento Fiscal

**Files:**
- Create: `SiagroB1.Domain/Interfaces/IPaymentConditionLookup.cs`, `SiagroB1.Application/Services/PaymentConditions/LocalPaymentConditionLookup.cs`, `SiagroB1.Application/Services/SAP/SapPaymentConditionLookup.cs`, `SiagroB1.Domain/Entities/SAP/SapPaymentTerm.cs` (`OCTG`)
- Modify: `SiagroB1.Application/Services/SalesContracts/SalesContractFiscalComplementService.cs` (construtor 17; nome 25-28; validação 62-63); `SapErpDbContext.cs`; `ServiceCollectionExtensions.cs` (68-96)
- Create: `SiagroB1.Web/Functions/PaymentConditions/PaymentConditionOptionsController.cs`; Modify: `ODataConfigurations.cs` (junto da 597)
- Test: `SiagroB1.Application.Tests/SalesContracts/SalesContractFiscalComplementSapTests.cs`, `Sap/SapIssuanceEdmTests.cs`

**Interfaces:**
- Produces: `record PaymentConditionOption(int Code, string Name)`; `interface IPaymentConditionLookup { Task<PaymentConditionOption?> FindAsync(int code); Task<IReadOnlyList<PaymentConditionOption>> ListActiveAsync(); }`; função OData `PaymentConditionOptions()` → coleção de `{ Code, Name }`. Em SAPB1 o `PaymentConditionCode` gravado no complemento é o `GroupNum` do SAP.

- [ ] **Step 1: Conferir `OCTG`** com a mesma consulta da B4. Suposição: `GroupNum` (inteiro) e `PymntGroup` (nome) são padrão do SAP B1. O levantamento viu 45 condições e o código **-1** ("À Vista"): nenhuma validação pode supor código positivo.
- [ ] **Step 2: Testes que falham:**

```csharp
[Fact] Sapb1_accepts_a_payment_condition_of_the_sap()                // OCTG com (-1, "À Vista"); salvar com -1 → gravado; leitura devolve PaymentConditionName "À Vista"
[Fact] Sapb1_refuses_a_code_that_only_exists_in_the_local_table()
[Fact] Standalone_keeps_validating_against_the_local_table()
```
- [ ] **Step 3: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SalesContractFiscalComplement"`.
- [ ] **Step 4: Implementar.** Atualizar as construções existentes do serviço nos testes com `LocalPaymentConditionLookup`.
- [ ] **Step 5: Levantar os consumidores de `SalesInvoice.PaymentConditionCode` que leem a tabela local** e escrever no resumo da tarefa o que cada um faz em SAPB1 com um código do `OCTG`: `Financials/PaymentInstallmentPlanner` (chamado por `FinancialDocumentsSalesNoContractService.cs:52`), `FinancialDocumentsSalesFirmSyncService` (títulos firmes do contrato) e `Nfe/NfeReadinessValidator.cs:231-239` (só STANDALONE). Se algum recusar ou calcular vencimento errado para documento de carga em SAPB1, parar e reportar antes de corrigir: a decisão é do usuário.
- [ ] **Step 6: Rodar e ver passar; Commit** `feat(sales-contract): aceite a condição de pagamento do SAP no complemento fiscal`.

### Task B6: Pontos da venda normal passam ao portão novo

**Files:**
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesFiscalComplementApplier.cs` (construtor 16; `ResolveAsync` 143-146)
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesUsageGuardService.cs` (construtor 27; `ValidateItem` 81-97)
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesTaxApplyService.cs` (construtor 24-29; método novo ao lado do 38)
- Modify: os quatro chamadores de `IsConfirmedFrozen`: `SalesInvoicesItemsCreateService.cs:45-47`, `SalesInvoicesItemsDeleteService.cs:64`, `SalesInvoicesItemsUpdateService.cs:139`, `SalesInvoicesUpdateService.cs:47-50`
- Modify: `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesConfirmService.cs` (construtor 22-39; bloco 186-192)
- Modify: `SiagroB1.Application.Tests/Support/TaxTestServices.cs` (20-37)
- Test: `SalesInvoices/SalesInvoicesFiscalComplementApplierTests.cs`, `SalesInvoicesUsageGuardServiceTests.cs`, `SalesInvoiceNfeLockTests.cs`

**Interfaces:**
- Consumes: `NfeIssuanceGate` (B2).
- Produces: `SalesInvoicesFiscalComplementApplier(IUnitOfWork db, NfeIssuanceGate gate)`; `SalesInvoicesUsageGuardService(IUsage usageService, IConfiguration? configuration = null)`; `SalesInvoicesTaxApplyService(..., NfeIssuanceGate? issuanceGate = null)` com `Task<bool> IsNfeFlowActiveAsync(string? branchCode, Guid? shipmentLoadKey, SalesInvoiceType type, TaxDocumentKind kind, bool isNfeReturn)` (sem o portão novo, cai no de imposto); `SalesInvoicesConfirmService(..., NfeIssuanceGate? issuanceGate = null)`.
- Regra: os quatro chamadores e o bloco 186-192 perguntam ao portão novo **pelo documento** (`IsActiveForDocumentAsync`), com os valores gravados. O bloco 170-176 (devolução própria) continua no portão de imposto. Em STANDALONE o resultado é o de hoje.

- [ ] **Step 1: Testes que falham:**

```csharp
// Applier
[Fact] Sapb1_load_document_in_a_linked_branch_takes_usage_and_condition_from_the_contract   // UsageCode 70, PaymentConditionCode -1
[Fact] Sapb1_contract_without_complement_refuses_the_load_document
       // "O contrato {code} não tem complemento fiscal com natureza de operação e condição de pagamento. Peça ao fiscal para completá-lo."
[Fact] Sapb1_loose_document_is_not_touched
[Fact] Sapb1_other_kind_document_is_not_touched
[Fact] Sapb1_unlinked_branch_is_not_touched
// Usage guard
[Fact] Sapb1_load_document_accepts_a_usage_without_configured_effects
[Fact] Sapb1_loose_document_still_requires_configured_effects
[Fact] Standalone_load_document_still_requires_configured_effects
// Trava do confirmado
[Fact] Sapb1_confirmed_load_document_in_a_linked_branch_is_frozen     // PATCH de TaxPayerComments → SalesInvoiceNfeLock.ConfirmedMessage
[Fact] Sapb1_confirmed_loose_document_stays_editable
```
- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SalesInvoicesFiscalComplementApplierTests|FullyQualifiedName~SalesInvoicesUsageGuardServiceTests|FullyQualifiedName~SalesInvoiceNfeLockTests"`.
- [ ] **Step 3: Implementar.** No guard, a exceção vale só para `ErpMode.IsSapB1(configuration) && invoice.ShipmentLoadKey is not null` e atinge só o teste de `HasConfiguredEffects`; atualizar o comentário das linhas 88-91.
- [ ] **Step 4: Rodar e ver passar**, mais `FullyQualifiedName~SalesInvoices|FullyQualifiedName~ShipmentLoads|FullyQualifiedName~Nfe` sem regressão.
- [ ] **Step 5: Commit** `feat(invoice): aplique o complemento fiscal e a trava do confirmado pelo portão de emissão`.

### Task B7: Bloco de observações da carga (os dois modos) e "Placas do reboque"

**Files:**
- Create: `SiagroB1.Application/Services/SalesInvoices/SalesInvoiceLoadRemarks.cs` (função pura) e `SalesInvoiceLoadRemarksService.cs`
- Modify: `ShipmentBillingCreateSalesInvoiceService.cs` (construtor 41-54; chamada depois da linha 123, **antes** do `try` da 125)
- Modify: `ODataConfigurations.cs` (`ShipmentLoadsCreate` perto da 1607, `ShipmentLoadsUpdate` perto da 1630), `SiagroB1.Web/Actions/ShipmentLoads/ShipmentLoadsCreateController.cs`, `ShipmentLoadsUpdateController.cs`, `SiagroB1.Application/Services/ShipmentLoads/ShipmentLoadsCreateService.cs`, `ShipmentLoadsUpdateService.cs`
- Modify: `ServiceCollectionExtensions.cs` (junto da 636)
- Test: `SalesInvoices/SalesInvoiceLoadRemarksTests.cs`, `ShipmentLoads/ShipmentLoadBillingServiceTests.cs`, `ShipmentLoads/ShipmentLoadEdmModelTests.cs`

**Interfaces:**
- Consumes: `NfeIssuanceGate.IsActiveAsync`; `ShipmentLoad.TrailerPlates` (B1); `IBusinessPartnerService.GetByIdAsync` (nome, `TaxId`, `Addresses`); `TRUCK_DRIVERS` (`Name`, `Document`, `LicenseNumber`) pelo `TruckDriverCode` da carga (o documento de saída não guarda motorista); `IWarehouseService.GetByIdAsync` pelo `WarehouseCode` da carga (em SAPB1 o "armazém" do Siagro é um parceiro, não o depósito `OWHS`).
- Produces:

```csharp
public sealed record LoadRemarksData(string? DeliveryName, string? DeliveryTaxId, string? DeliveryAddress,
    string? DriverName, string? DriverDocument, string? DriverLicense, string? TrailerPlates, string? LoadingPlace);
public static class SalesInvoiceLoadRemarks
{
    public const int MaxLength = 5000;
    public static string? Compose(LoadRemarksData data);            // partes na ordem do design, separadas por " | "; sem dado = omitida; nada = null
    public static string Append(string? current, string? block);    // current + " | " + block; acima de 5000 → DefaultException
}
public class SalesInvoiceLoadRemarksService(IUnitOfWork db, NfeIssuanceGate gate, IBusinessPartnerService partners, IWarehouseService warehouses)
{   public Task ApplyAsync(SalesInvoice invoice); }                 // só carga + Normal + tipo NF-e + portão ligado
```
  Parâmetro opcional `TrailerPlates` (string) nas ações `ShipmentLoadsCreate` e `ShipmentLoadsUpdate`. Mensagem do limite: `As observações da nota passariam de 5000 caracteres com os dados da carga. Reduza o texto digitado.`
- Ordem final do texto: contrato | operador | bloco. O bloco entra antes da criação (o `SalesInvoicesFiscalComplementApplier` põe o texto do contrato na frente dentro de `SalesInvoicesCreateService`).

- [ ] **Step 1: Testes que falham** (`SalesInvoiceLoadRemarksTests`):

```csharp
[Fact] public void Full_block_follows_the_fixed_order()
{   var block = SalesInvoiceLoadRemarks.Compose(new("TERMINAL XYZ", "12345678000190", "ROD BR 277 KM 10, PARANAGUA/PR",
        "JOAO DA SILVA", "12345678901", "9876543210", "AAA1B23/CCC4D56", "ARMAZEM CENTRAL, CASCAVEL/PR"));
    Assert.Equal("LOCAL DE ENTREGA: TERMINAL XYZ, CNPJ 12345678000190, ROD BR 277 KM 10, PARANAGUA/PR | " +
                 "MOTORISTA: JOAO DA SILVA, CPF 12345678901, CNH 9876543210 | PLACA REBOQUE: AAA1B23/CCC4D56 | " +
                 "LOCAL DE CARREGAMENTO: ARMAZEM CENTRAL, CASCAVEL/PR", block); }
[Fact] Missing_parts_are_omitted                 // só motorista sem CNH → "MOTORISTA: JOAO DA SILVA, CPF 12345678901"
[Fact] Nothing_to_say_returns_null
[Fact] Append_puts_the_block_after_the_existing_text   // "texto do operador | MOTORISTA: ..."
[Fact] Append_over_the_limit_is_refused
```
  Em `ShipmentLoadBillingServiceTests`: `Billing_in_an_issuing_standalone_branch_appends_the_load_block` (resultado `"BASE LEGAL X | texto do operador | MOTORISTA: ..."`), `Billing_over_5000_characters_is_refused_without_writing_anything`, `Other_kind_document_keeps_the_text`, `Branch_that_does_not_issue_keeps_the_text` e `Sapb1_linked_branch_appends_the_load_block`.
- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SalesInvoiceLoadRemarksTests|FullyQualifiedName~ShipmentLoadBillingServiceTests"`.
- [ ] **Step 3: Implementar.** Endereço de entrega: primeiro endereço do tipo `S` pela ordem do nome (convenção de `SAP/WarehouseService.cs:49-58`), formatado como logradouro, número, bairro, cidade/UF. Parâmetro novo do faturamento: `SalesInvoiceLoadRemarksService? loadRemarks = null`.
- [ ] **Step 4: Rodar e ver passar.** Testes de NF-e do STANDALONE que afirmam `TaxPayerComments` de documento de carga podem precisar do texto novo; nenhum outro pode mudar.
- [ ] **Step 5: Commit** `feat(invoice): monte as observações da nota com os dados da carga`.

### Task B8: Montagem do esboço (função pura)

**Files:**
- Create: `SiagroB1.Application/Services/SAP/SapSalesInvoiceDraftBuilder.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapSalesInvoiceDraftBuilderTests.cs`

**Interfaces:**
- Consumes: `SapDraftRequest` e registros (B3); `FreightTerms { Cif = 0, Fob = 1, Ter = 2, None = 3 }`; `CurrencyType { Brl = 1, Usd = 2 }`.
- Produces:

```csharp
public static class SapSalesInvoiceDraftBuilder
{
    public static void EnsureSupported(SalesInvoice invoice, CurrencyType? contractCurrency);
    public static string Comments(string reference, string? invoiceNumber, string? loadCode);   // "SIAGRO {reference} DOC {invoiceNumber} CARGA {loadCode}"
    public static string Incoterms(FreightTerms terms);                                         // Cif "0", Fob "1", Ter "2", None "9"
    public static SapDraftRequest Build(SalesInvoice invoice, Branch branch, string? vehicleState, string reference, string? loadCode);
}
```
  Recusas: `Contrato em dólar ainda não é faturado pelo SAP a partir do Siagro.`; `Documento com mais de um item ainda não é enviado ao SAP.`; `Só documento Normal do tipo NF-e é enviado ao SAP.`; `A filial {code} não corresponde a uma filial do SAP.` (código não numérico); `O documento está sem natureza de operação ou condição de pagamento do complemento fiscal.`

- [ ] **Step 1: Testes que falham:**

```csharp
[Fact] public void Draft_carries_the_fields_of_the_design()
{   // documento: CardCode "C0001", filial "3", InvoiceDate 27/11/2026, InvoiceNumber "000012345", PaymentConditionCode -1,
    // item SOJA 90000 x 2.05, UsageCode 70, Cif, TruckingCompanyCode "F004702", TruckCode "ABC1D23", pesos 90000;
    // filial: SapNfSequenceCode 44, SapWarehouseCode "02"; vehicleState "PR"; reference "A1B2C3D4E5F6"; carga "CG001844"
    Assert.Equal("oInvoices", d.DocObjectCode); Assert.Equal("C0001", d.CardCode); Assert.Equal(3, d.BPL_IDAssignedToInvoice);
    Assert.Equal("2026-11-27", d.DocDate); Assert.Equal(44, d.SequenceCode); Assert.Equal(-1, d.PaymentGroupCode);
    Assert.Equal("SIAGRO A1B2C3D4E5F6 DOC 000012345 CARGA CG001844", d.Comments);
    Assert.Equal(invoice.TaxPayerComments, d.ClosingRemarks);
    Assert.Equal(new SapDraftTaxExtension("0", "F004702", "ABC1D23", "PR", 90000m, 90000m), d.TaxExtension);
    Assert.Equal(new SapDraftLine("SOJA", 90000m, 2.05m, "02", 70), Assert.Single(d.DocumentLines)); }
[Theory] [InlineData(FreightTerms.Cif, "0")] [InlineData(FreightTerms.Fob, "1")] [InlineData(FreightTerms.Ter, "2")] [InlineData(FreightTerms.None, "9")]
[Fact] Dollar_contract_is_refused      [Fact] Two_items_are_refused
[Fact] Return_or_other_kind_is_refused [Fact] Branch_code_that_is_not_a_number_is_refused
```
- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SapSalesInvoiceDraftBuilderTests"`.
- [ ] **Step 3: Implementar.** O vencimento não é enviado. Quantidade e preço saem como estão na linha: conferir em `SalesShipmentReleasesGetAvailableController.cs:70-79` que o preço que a tela manda é por KG (o diálogo trata `Price` como preço em KG) e escrever a conclusão no resumo. Se o preço não for por KG, parar e reportar: a conversão é pendência da seção 13 do design e este plano não a inventa.
- [ ] **Step 4: Rodar e ver passar; Commit** `feat(sap): monte o esboço da nota de saída a partir do documento`.

### Task B9: "Faturar" cria o esboço, com registro do pedido fora da transação e compensação

**Files:**
- Create: `SiagroB1.Application/Services/SalesInvoices/ISalesInvoiceErpDraft.cs` (interface + `NullSalesInvoiceErpDraft`)
- Create: `SiagroB1.Application/Services/SAP/SapDocumentRequestLog.cs`, `SapSalesInvoiceDraftService.cs`
- Modify: `ShipmentBillingCreateSalesInvoiceService.cs` (construtor 41-54; antes do commit da 186; `catch` 188-193)
- Modify: `ServiceCollectionExtensions.cs` (`AddStandAloneServices` → implementação nula); `Program.cs` (`case "SAPB1"`)
- Test: `Sap/SapSalesInvoiceDraftServiceTests.cs`, `ShipmentLoads/ShipmentLoadBillingSapDraftTests.cs`

**Interfaces:**
- Consumes: B1, B2, B3 (cliente e falso), B8.
- Produces:

```csharp
public interface ISalesInvoiceErpDraft
{
    Task CreateAsync(SalesInvoice invoice, string userName);       // fora de escopo ou já com SapDraftEntry: não faz nada
    Task DeleteAsync(SalesInvoice invoice, string userName);       // sem SapDraftEntry: não faz nada; falha do SAP sobe
    Task CompensateAsync(SalesInvoice invoice, string userName);   // melhor esforço, nunca lança
}
public class SapDocumentRequestLog(IServiceScopeFactory scopes, ICompanyContext company)
{
    public static string NewReference();                           // 12 caracteres [0-9A-F]
    public Task<Guid> OpenAsync(Guid documentKey, SapRequestOperation operation, string reference, string userName);
    public Task CloseAsync(Guid requestKey, SapRequestStatus status, int? draftEntry = null, int? docEntry = null, string? error = null);
    public Task<string?> FindDraftReferenceAsync(Guid documentKey, int draftEntry);
    public Task<SapDocumentRequest?> LastAsync(Guid documentKey, SapRequestOperation operation);
}
public class SapSalesInvoiceDraftService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, ILogger<SapSalesInvoiceDraftService> logger) : ISalesInvoiceErpDraft
```
  Mensagens: total divergente → `O total calculado pelo SAP ({sap:C2}) difere do total do documento ({siagro:C2}). Faturamento não realizado.`; timeout sem esboço localizado → `O SAP não respondeu a tempo e nenhum esboço foi criado. Tente faturar de novo.`

- [ ] **Step 1: Testes que falham** (falso com `NextDraft = new(131416, null, total, null, null, [new("RTS-0001", "5502")])`):

```csharp
[Fact] Billing_in_a_linked_branch_creates_the_draft_and_stores_its_entry
       // saved.SapDraftEntry == 131416; item.Cfop == "5502"; Confirmed; Assert.Single(fake.CreatedDrafts);
       // pedido CreateDraft Succeeded com SapDraftEntry 131416 e a referência que está em Comments
[Fact] Sap_refusal_fails_billing_and_commits_nothing
       // FailCreateWith = DefaultException("O SAP recusou: 1320000258 - Select business partner assigned to specified branch '3'")
       // exceção com essa mensagem; log do UoW == ["Begin", "Rollback"]; pedido Failed com LastError preenchido
[Fact] Total_differing_by_more_than_one_cent_deletes_the_draft_and_refuses    // DocTotal = total + 0.02m → DeletedDrafts == [131416]
[Fact] Total_differing_by_one_cent_is_accepted
[Fact] Commit_failure_deletes_the_draft                                        // UoW cujo CommitAsync lança → DeletedDrafts == [131416]
[Fact] Timeout_creating_the_draft_adopts_the_one_found_by_reference            // SapResultUnknownException + DraftByReference → SapDraftEntry gravado, 1 criação
[Fact] Timeout_without_a_draft_in_sap_refuses_billing
[Fact] Unlinked_branch_never_calls_sap        [Fact] Other_kind_document_never_calls_sap
[Fact] Invoice_customer_different_from_the_contract_goes_to_sap                // "Cliente da nota": CardCode "C0002" no esboço; saldo baixa no contrato da liberação
[Fact] Request_row_is_written_through_another_scope_with_the_same_company
```
- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SapSalesInvoiceDraftServiceTests|FullyQualifiedName~ShipmentLoadBillingSapDraftTests"`.
- [ ] **Step 3: Implementar.** Ordem em `CreateAsync`: escopo (`gate.IsActiveForDocumentAsync`) → `EnsureSupported` → `log.OpenAsync` (outro escopo de DI, repetindo a empresa) → `sap.CreateDraftAsync` → conferir total (tolerância R$ 0,01 contra `invoice.GrandTotal`) → gravar `SapDraftEntry` e o `CFOPCode` devolvido na linha → `SaveChanges` → `log.CloseAsync(Succeeded)`. No faturamento: parâmetro `ISalesInvoiceErpDraft? erpDraft = null`; chamar só com `sapLink is null` e `commitMode == CommitMode.Auto`, imediatamente antes do `db.CommitAsync()` da linha 186; no `catch`, `CompensateAsync` antes do `RollbackAsync`. O `catch` embrulha tudo em `ApplicationException(e.Message, e)`: a mensagem do SAP precisa sobreviver (o controller responde 400 com `e.Message`).
- [ ] **Step 4: Rodar e ver passar**, e a suíte `FullyQualifiedName~ShipmentLoads` inteira.
- [ ] **Step 5: Commit** `feat(invoice): crie o esboço no SAP ao faturar a carga em filial ligada`.

### Task B10: Reconfirmar cria o esboço; estornar, cancelar e excluir o apagam; trava quando a nota já existe

**Files:**
- Modify: `SalesInvoicesConfirmService.cs` (construtor 22-39; antes do commit da 342-343)
- Modify: `SalesInvoicesReverseConfirmService.cs` (construtor 22-33; trava depois da 66; antes do commit da 225)
- Modify: `SalesInvoicesCancelService.cs` (construtor 21-32; trava junto da 84; antes do commit da 248-249)
- Modify: `SalesInvoicesDeleteService.cs` (construtor 14-17; trava junto da 26; antes do commit da 116)
- Modify: `SalesInvoiceNfeLock.cs` (método novo; `EnsureManualTaxDocument` 238-253)
- Test: `SalesInvoices/SalesInvoiceSapDraftLifecycleTests.cs`, `SalesInvoicesSetDocumentNumberServiceTests.cs`

**Interfaces:**
- Consumes: `ISalesInvoiceErpDraft` (B9), `FakeSapServiceLayerClient` (B3).
- Produces: `SalesInvoiceNfeLock.EnsureNoSapIssuedInvoice(SalesInvoice invoice)` — com `SapDraftEntry` e `SapDocEntry` preenchidos lança `DefaultException("A nota fiscal deste documento já existe no SAP: cancele a nota no SAP e o Siagro acompanha pela sincronização.")`; `EnsureManualTaxDocument` recusa `SapDraftEntry != null` com `Número, série e chave deste documento vêm do SAP: ele foi emitido pelo Siagro.`; os quatro serviços ganham `ISalesInvoiceErpDraft? erpDraft = null`.

- [ ] **Step 1: Testes que falham:**

```csharp
[Fact] Reversing_deletes_the_draft_and_clears_the_entry                  // DeletedDrafts == [131416]; SapDraftEntry == null; Pending
[Fact] Sap_failure_deleting_the_draft_fails_the_reversal                 // log do UoW termina em "Rollback"
[Fact] Deleting_a_draft_already_gone_in_sap_is_success
[Fact] Reconfirming_a_load_document_creates_a_new_draft
[Fact] Reconfirming_in_an_unlinked_branch_calls_nothing
[Fact] Cancelling_a_confirmed_document_deletes_the_draft
[Theory] [InlineData(NfeStatus.None)] [InlineData(NfeStatus.Processing)] [InlineData(NfeStatus.Authorized)] [InlineData(NfeStatus.Rejected)]
         Document_whose_sap_invoice_exists_cannot_be_reversed_cancelled_or_deleted(NfeStatus status)   // SapDraftEntry 131416 + SapDocEntry 310026
[Fact] Cancellation_coming_from_the_nfe_path_still_passes                // CancelAfterNfeAsync com NfeStatus.Cancelled
[Fact] Set_document_number_refuses_a_document_issued_by_siagro
```
- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SalesInvoiceSapDraftLifecycleTests|FullyQualifiedName~SalesInvoicesSetDocumentNumberServiceTests"`.
- [ ] **Step 3: Implementar.** A trava entra em `ExecuteAsync` do estorno, do cancelamento pelo usuário (`afterNfe == false`) e da exclusão; `CancelAfterNfeAsync` não a aplica (é o caminho da sincronização). O apagar do esboço fica dentro da transação, imediatamente antes do commit; `DeleteAsync` limpa `SapDraftEntry` e salva. Na confirmação, `CreateAsync` só no ramo `SalesInvoiceOriginResolver.ConsumesShipments` (linha 234) e só com `CommitMode.Auto`; se o commit falhar, `CompensateAsync` no `catch` da 345.
- [ ] **Step 4: Rodar e ver passar**, mais `FullyQualifiedName~SalesInvoicesCancelServiceTests|FullyQualifiedName~SalesInvoicesDeleteServiceTests|FullyQualifiedName~ShipmentLoadRefusal`.
- [ ] **Step 5: Commit** `feat(invoice): acompanhe o esboço do SAP no estorno, cancelamento e exclusão`.

### Task B11: "Transmitir NF-e" atrás de `ISalesInvoiceNfeIssuer`, com a versão do SAP

**Files:**
- Create: `SiagroB1.Application/Services/Nfe/ISalesInvoiceNfeIssuer.cs` (interface + `SefazSalesInvoiceNfeIssuer`)
- Create: `SiagroB1.Application/Services/SAP/SapSalesInvoiceIssueService.cs`
- Modify: `SiagroB1.Web/Actions/Nfe/SalesInvoicesIssueNfeController.cs` (14-34); `ODataConfigurations.cs` (716-718); `ServiceCollectionExtensions.cs`; `Program.cs`
- Create: `SiagroB1.Web/Functions/SalesInvoices/SalesInvoicesSapLastErrorController.cs`
- Test: `Sap/SapSalesInvoiceIssueServiceTests.cs`, `Sap/SapIssuanceEdmTests.cs`

**Interfaces:**
- Consumes: B2, B3, B9 (`SapDocumentRequestLog`), `FiscalStockPeriodGuard`, `TimeProvider`.
- Produces:

```csharp
public interface ISalesInvoiceNfeIssuer
{   bool RequiresSeries { get; }
    Task<NfeIssueOutcomeDto> IssueAsync(Guid key, string userName, int? series); }
public class SefazSalesInvoiceNfeIssuer(SalesInvoicesNfeIssueService inner) : ISalesInvoiceNfeIssuer   // RequiresSeries = true; só delega
public class SapSalesInvoiceIssueService(IUnitOfWork db, NfeIssuanceGate gate, ISapServiceLayerClient sap,
    SapDocumentRequestLog log, TimeProvider clock, ILogger<SapSalesInvoiceIssueService> logger) : ISalesInvoiceNfeIssuer   // RequiresSeries = false
```
  A ação `SalesInvoicesIssueNfe` passa a ter `Series` opcional no EDM; o controller só o exige quando `RequiresSeries`. Função OData `SalesInvoicesSapLastError(Key)` → `string` (último `LastError` de pedido que não deu certo e que não foi seguido de um bem-sucedido; vazio se não houver).
- Mensagens: `A filial {code} não emite NF-e pelo Siagro.`; `Só documento Confirmado pode ter a NF-e transmitida: confirme o documento antes.`; `Este documento não tem esboço no SAP: estorne a confirmação e confirme de novo.`; `A nota fiscal deste documento já existe no SAP.`; data diferente de hoje, o texto do STANDALONE: `A data do documento ({dia:dd/MM/yyyy}) precisa ser a de hoje para emitir a NF-e: estorne a confirmação, altere a data e salve (os impostos são recalculados).`; resultado desconhecido: `O SAP não confirmou a efetivação do esboço. Use Atualizar situação antes de transmitir de novo.`

- [ ] **Step 1: Testes que falham** (documento Confirmado, `SapDraftEntry` 131416, data de hoje; nota do falso `new(310026, 310026, total, 198233, "1", [])`):

```csharp
[Fact] Transmitting_converts_the_draft_and_stores_number_and_series
       // ConvertedDrafts == [131416]; SapDocEntry == 310026; TaxDocumentNumber == "198233"; TaxDocumentSeries == "1"; NfeStatus.Processing; continua Confirmed
[Fact] Sap_refusal_keeps_the_document_confirmed_with_the_draft           // NfeStatus.None; SapDocEntry null; SapDraftEntry 131416; pedido Failed
[Fact] Second_transmit_after_an_unknown_result_adopts_the_invoice_without_converting_again   // Assert.Single(fake.ConvertedDrafts)
[Fact] Transmit_is_refused_once_the_sap_invoice_exists
[Fact] Document_dated_yesterday_is_refused_with_the_standalone_message
[Fact] Closed_stock_period_is_refused
[Theory] Preconditions_are_refused_before_calling_sap                    // Pendente; tipo Outro; sem esboço; filial desligada → nenhuma chamada no falso
[Fact] Standalone_adapter_delegates_with_the_series
```
- [ ] **Step 2: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SapSalesInvoiceIssueServiceTests"`.
- [ ] **Step 3: Implementar.** Sequência: pré-condições → referência do esboço (`FindDraftReferenceAsync`) → se o último pedido `ConvertDraft` do documento não terminou em `Succeeded`, procurar a nota pela referência **antes** de efetivar e adotá-la se existir → `OpenAsync(ConvertDraft)` → `ConvertDraftAsync` → `FindInvoiceByReferenceAsync` (a efetivação responde 204 sem corpo) → gravar e salvar → `CloseAsync`. Número repetido na filial não impede a gravação (a nota já existe no SAP): só registra aviso no log. Registrar `ISalesInvoiceNfeIssuer` → `SefazSalesInvoiceNfeIssuer` em `AddStandAloneServices` e → `SapSalesInvoiceIssueService` no `case "SAPB1"`.
- [ ] **Step 4: Rodar e ver passar**; `FullyQualifiedName~SalesInvoicesNfeIssueServiceTests` verde sem edição.
- [ ] **Step 5: Commit** `feat(sap): efetive o esboço em nota ao transmitir a NF-e em SAPB1`.

### Task B12: Retorno do SAP na sincronização, "Atualizar situação" e limpeza de órfãos

**Files:**
- Modify: `SiagroB1.Domain/Interfaces/ISapFiscalDocumentSource.cs` (registro da linha 4), `SiagroB1.Domain/Entities/SAP/InvOneProcess.cs`, `SiagroB1.Application/Services/SAP/InvOneFiscalDocumentSource.cs` (constantes 22-30; projeção `BuildStatusQuery`; escolha da linha)
- Create: `SiagroB1.Domain/Entities/SAP/SapDraft.cs` (`ODRF`); Modify: `SapErpDbContext.cs`
- Modify: `SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs` (construtor 40-48; `LinkedInvoice` 68; `LoadLinkedInvoicesAsync` 186-197; `SyncOneAsync` 199-233; `FollowSapCancellationAsync` 235-250)
- Create: `SiagroB1.Application/Services/SAP/SapDraftOrphanCleaner.cs`, `SiagroB1.Web/Actions/Sap/SalesInvoicesRefreshSapStatusController.cs`; Modify: `ODataConfigurations.cs`, `Program.cs`
- Test: `Sap/SapInvoiceSyncIssuedDocumentsTests.cs` (auxiliares de `SapInvoiceSyncServiceTests.cs:30-116`), `Sap/SapDraftOrphanCleanerTests.cs`, `Sap/InvOneFiscalDocumentSourceTests.cs`

**Interfaces:**
- Consumes: B3, B9, `SalesInvoicesCancelService.CancelAfterNfeAsync`.
- Produces: `SapFiscalDocumentInfo(int DocEntry, string? AccessKey, bool Authorized, bool Cancelled, string? Protocol, bool Rejected = false, string? StatusReason = null, DateTime? AuthorizedAt = null)`; `SapInvoiceSyncService(..., ISapServiceLayerClient? serviceLayer = null, SapDocumentRequestLog? requests = null)` com `public Task RefreshOneAsync(Guid invoiceKey, CancellationToken ct = default)`; ação OData `SalesInvoicesRefreshSapStatus(Key)` → `NfeIssueOutcomeDto`; `SapDraftOrphanCleaner` com `Task ExecuteAsync(CancellationToken ct)`, chamado no fim da rodada.

- [ ] **Step 1: Conferir no banco, somente leitura.** (a) `DBInvOne.dbo.Process`: colunas de data de autorização e de motivo/mensagem, e os `StatusId` de rejeitada, denegada e erro (o código só conhece 4 = autorizada e 10 = cancelada); (b) como `Process` separa a empresa de teste da de produção: o código de hoje casa só por `DocEntry` e `CompanyId` (= filial), e o banco é compartilhado; (c) `ODRF`: suposição de colunas padrão `DocEntry`, `ObjType`, `DocStatus`; (d) `OINV.draftKey`: suposição, usar só se existir. Sem (a), não inventar valor: a rejeição fica fora desta tarefa, reportada como pendência.
- [ ] **Step 2: Testes que falham:**

```csharp
[Fact] Authorized_in_invone_fills_key_protocol_and_date        // Processing → Authorized; ChaveNFe, NfeProtocol, NfeAuthorizedAt
[Fact] Authorized_completes_number_and_series_when_missing     // de OINV.Serial / SeriesStr (já mapeados em SapInvoice)
[Fact] Rejected_in_invone_marks_rejected_with_the_reason       // NfeStatus.Rejected; NfeStatusReason
[Fact] Access_key_of_another_invoice_number_is_ignored         // número dentro da chave ≠ TaxDocumentNumber → continua Processing
[Fact] Cancelled_in_sap_cancels_the_document_through_the_nfe_path   // OINV.CANCELED 'Y' com Authorized → NfeStatus.Cancelled e InvoiceStatus.Cancelled
[Fact] Cancellation_refused_by_a_business_rule_marks_the_pendency   // SapCancelPending + motivo
[Fact] Closed_draft_whose_invoice_exists_is_adopted            // como se tivesse transmitido: SapDocEntry, número, série, Processing
[Fact] Vanished_draft_without_invoice_marks_the_pendency
[Fact] Open_draft_is_left_alone
[Fact] Refresh_of_one_document_ignores_interval_and_switch
// Órfãos
[Fact] Orphan_draft_is_deleted_once                            // pedido Succeeded de 20 min, documento inexistente
[Fact] Draft_of_a_billing_still_in_flight_is_not_deleted       // pedido de 1 min
[Fact] Draft_that_became_an_invoice_is_never_deleted
```
- [ ] **Step 3: Rodar e ver falhar.** `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~SapInvoiceSyncIssuedDocumentsTests|FullyQualifiedName~SapDraftOrphanCleanerTests"`.
- [ ] **Step 4: Implementar.** `LoadLinkedInvoicesAsync` passa a trazer também documentos com `SapDraftEntry` e sem `SapDocEntry`. Documento emitido pelo Siagro (`SapDraftEntry` preenchido) segue os ramos novos; o vinculado antigo segue o código de hoje, sem mudança. Cancelamento: em escopo próprio da empresa, gravar `NfeStatus = Cancelled` e chamar `CancelAfterNfeAsync` (o `ExecuteAsync` recusa Processing e Authorized). Conferência da chave **[proposta deste plano, por causa do InvOne compartilhado]**: aceitar a situação só se o número da NF dentro da chave (9 dígitos a partir da posição 26) for o `TaxDocumentNumber` do documento. Órfão: pedido `CreateDraft` `Succeeded` com mais de 15 minutos cujo documento não existe ou aponta outro esboço, sem nota localizada pela referência. Escritas diretas em entidade lida no mesmo escopo, nunca reaproveitando contexto sujo.
- [ ] **Step 5: Rodar e ver passar**; `FullyQualifiedName~SapInvoiceSyncServiceTests|FullyQualifiedName~SapInvoiceSyncServiceCompanyTests|FullyQualifiedName~InvOneFiscalDocumentSourceTests` verdes.
- [ ] **Step 6: Suíte inteira.** `dotnet build SiagroB1.sln` e `dotnet test SiagroB1.Application.Tests` → tudo verde; procurar `error CS` antes de confiar no resumo.
- [ ] **Step 7: Commit** `feat(sap): traga a situação da nota do SAP para o documento emitido pelo Siagro`.

### Task F13: Frontend — sinal `ui>/nfeFlow` e documento de saída

**Files:**
- Modify: `webapp/model/ServerRoutes.ts` (junto da 71), `webapp/controller/common/CommonController.ts` (ao lado de `isTaxCalculationActive`, 858-872), `webapp/controller/salesInvoices/BaseController.ts` (`refreshTaxLock` e `refreshTaxLockFromContext`, 136-156)
- Modify: `webapp/view/salesInvoices/Detail.view.xml` (botões 37-44 e 77-78; situação 128), `webapp/controller/salesInvoices/Detail.controller.ts` (`onIssueNfe` 126-142), `webapp/model/formatter.ts` (1154)
- Modify: `webapp/view/salesInvoices/Main.view.xml`, `webapp/controller/salesInvoices/Main.controller.ts` ("Informar Nota Fiscal", restaurado na Parte A)
- Modify: `webapp/helpers/NfeHelpers.ts`; Test: `webapp/test/unit/helpers/NfeHelpers.qunit.ts`

**Interfaces:**
- Consumes: funções `NfeIssuanceIsActive`, `SalesInvoicesSapLastError`; ações `SalesInvoicesIssueNfe` (sem `Series` em SAPB1), `SalesInvoicesRefreshSapStatus`; campo `SapDraftEntry`.
- Produces: `ServerRoutes.nfeIssuanceIsActive`, `salesInvoicesRefreshSapStatus`, `salesInvoicesSapLastError`; `protected isNfeIssuanceActive(branchCode: string): Promise<boolean>` no `CommonController`; `ui>/nfeFlow` publicado junto de `ui>/taxLocked`; em `NfeHelpers.ts`:

```ts
export type NfeFlowDocument = { InvoiceStatus?: string; NfeStatus?: string; SapDraftEntry?: number | null; SapDocEntry?: number | null };
export function canTransmitNfe(doc: NfeFlowDocument, sapMode: boolean): boolean;
export function nfeProcessingText(sapMode: boolean): string;
export function isIssuedBySiagroInSap(sapDraftEntry?: number | null): boolean;
```

- [ ] **Step 1: Testes QUnit que falham:**

```ts
QUnit.test("transmitir em SAPB1 exige esboço e nota ainda inexistente", (assert) => {
  assert.true(canTransmitNfe({ InvoiceStatus: "Confirmed", NfeStatus: "None", SapDraftEntry: 131416, SapDocEntry: null }, true));
  assert.false(canTransmitNfe({ InvoiceStatus: "Confirmed", NfeStatus: "Rejected", SapDraftEntry: 131416, SapDocEntry: 310026 }, true), "nota já existe no SAP");
  assert.false(canTransmitNfe({ InvoiceStatus: "Confirmed", NfeStatus: "None", SapDraftEntry: null }, true), "sem esboço");
  assert.true(canTransmitNfe({ InvoiceStatus: "Confirmed", NfeStatus: "Rejected" }, false), "STANDALONE retransmite a rejeitada");
  assert.false(canTransmitNfe({ InvoiceStatus: "Pending", NfeStatus: "None" }, false));
});
QUnit.test("situação em processamento", (assert) => {
  assert.strictEqual(nfeProcessingText(true), "Aguardando autorização do SAP");
  assert.strictEqual(nfeProcessingText(false), "Em processamento");
});
QUnit.test("documento emitido pelo Siagro não aceita Informar Nota Fiscal", (assert) => {
  assert.true(isIssuedBySiagroInSap(131416)); assert.false(isIssuedBySiagroInSap(null));
});
```
- [ ] **Step 2: Rodar e ver falhar.** `yarn ts-typecheck` → símbolos inexistentes.
- [ ] **Step 3: Implementar.** "Transmitir NF-e" (linha 38) passa de `ui>/taxLocked` para `ui>/nfeFlow`; em SAPB1 o `onIssueNfe` pede só confirmação (sem o diálogo de série, que lê a Configuração da NF-e do STANDALONE) e não envia `Series`. "Consultar situação" (43-44) fica fora do SAPB1; entram "Atualizar situação" (visível em SAPB1 com `SapDraftEntry`) e uma `MessageStrip` de erro com o texto de `SalesInvoicesSapLastError`. "Devolver", "Complementar ICMS" e os campos de imposto continuam em `ui>/taxLocked`. Em "Informar Nota Fiscal", recusar na tela o documento com `SapDraftEntry`. Armadilhas: `SapDraftEntry` e `SapDocEntry` são Int32 → `targetType: 'any'` nas expressões; acrescentar os dois ao `$select` da lista e da tabela de documentos de `view/shipmentLoads/Detail.view.xml:424`; nenhum `--` dentro de comentário XML.
- [ ] **Step 4: Rodar tudo.** `yarn ts-typecheck && yarn lint && yarn test`.
- [ ] **Step 5: Commit** `feat(invoice): comande a NF-e do documento de saída pelo portão de emissão`.

### Task F14: Frontend — diálogo de "Faturar" com "Cliente da nota"

**Files:**
- Create: `webapp/helpers/ShipmentBillingPayload.ts`; Test: `webapp/test/unit/helpers/ShipmentBillingPayload.qunit.ts` (registrar em `webapp/test/unit/unitTests.qunit.ts`)
- Modify: `webapp/helpers/ShipmentBillingDialog.ts` (host 37-52; `BillingForm` 55-96; `open` 186-220; `save` 282-313; `onReleaseSelect` 350-396)
- Modify: `webapp/view/shipmentBilling/fragments/Billing.fragment.xml` (165-217)
- Modify: `webapp/controller/shipmentBilling/Main.controller.ts:28`, `webapp/controller/shipmentLoads/Detail.controller.ts:209`

**Interfaces:**
- Consumes: `isNfeIssuanceActive` (F13); função `SalesContractsGetFiscalComplement`.
- Produces:

```ts
export type BillingFlags = { SapMode?: boolean; NfeFlow?: boolean; InvoiceCardCode?: string };
export function billingCardCode(flags: BillingFlags, releaseCardCode?: string): string;   // "Cliente da nota" só vale em SAPB1 com NfeFlow
export function showFiscalComplement(flags: BillingFlags, contractKey?: string): boolean;
export function showCustomerOrder(flags: BillingFlags): boolean;                           // pedido/item do cliente: nunca em SAPB1
```
  `BillingDialogHost` ganha `isNfeIssuanceActive(branchCode: string): Promise<boolean>`; `BillingForm` ganha `NfeFlow`, `InvoiceCardCode`, `InvoiceCardName`.

- [ ] **Step 1: Testes QUnit que falham:**

```ts
assert.strictEqual(billingCardCode({ SapMode: true, NfeFlow: true, InvoiceCardCode: "C0002" }, "C0001"), "C0002");
assert.strictEqual(billingCardCode({ SapMode: true, NfeFlow: true, InvoiceCardCode: "" }, "C0001"), "C0001", "vazio = cliente do contrato");
assert.strictEqual(billingCardCode({ SapMode: false, NfeFlow: true, InvoiceCardCode: "C0002" }, "C0001"), "C0001", "STANDALONE ignora");
assert.strictEqual(billingCardCode({ SapMode: true, NfeFlow: false, InvoiceCardCode: "C0002" }, "C0001"), "C0001", "filial desligada ignora");
assert.true(showFiscalComplement({ SapMode: true, NfeFlow: true }, "k1"));
assert.false(showFiscalComplement({ SapMode: true, NfeFlow: false }, "k1"));
assert.false(showCustomerOrder({ SapMode: true, NfeFlow: true }));
assert.true(showCustomerOrder({ SapMode: false, NfeFlow: true }));
```
- [ ] **Step 2: Rodar e ver falhar.** `yarn ts-typecheck`.
- [ ] **Step 3: Implementar.** `open` consulta os dois portões; os campos do complemento fiscal (linhas 183-217 do fragmento) e o `onReleaseSelect` (linha 360) passam de `TaxLocked` para `NfeFlow`; "Pedido / Item do cliente" some em SAPB1. "Cliente da nota": `Input` com value help de parceiros, visível só com `SapMode` e `NfeFlow`, preenchido com o cliente da liberação a cada seleção e editável; o payload usa `billingCardCode`. O seletor "Tipo de documento" e a remoção do aviso vêm da Parte A: não refazer.
- [ ] **Step 4: Rodar tudo.** `yarn ts-typecheck && yarn lint && yarn test`.
- [ ] **Step 5: Commit** `feat(shipment): fature a carga com o cliente da nota e o complemento fiscal em SAPB1`.

### Task F15: Frontend — Complemento Fiscal do contrato, seção "Integração SAP" da filial e "Placas do reboque"

**Files:**
- Modify: `webapp/view/salesContracts/Detail.view.xml:299`, `webapp/controller/salesContracts/Detail.controller.ts` (`loadFiscalComplement` 137-146; value help 213-224), `webapp/view/salesContracts/fragments/SalesContractFiscalComplement.fragment.xml` (59-64), `FiscalComplementDialog.fragment.xml` (44-49)
- Modify: `webapp/view/branchs/fragments/Form.fragment.xml` (91-104 e seção nova), `webapp/controller/branchs/Edit.controller.ts`, `Add.controller.ts:31`
- Modify: `webapp/view/shipmentLoads/fragments/LoadForm.fragment.xml` (depois da 105), `webapp/controller/shipmentLoads/FormController.ts` (40 e 164), `Edit.controller.ts:73`, `webapp/view/shipmentLoads/Detail.view.xml` (164-167)
- Modify: `webapp/helpers/PlateHelpers.ts`, `webapp/model/ServerRoutes.ts`; Test: `webapp/test/unit/helpers/PlateHelpers.qunit.ts`

**Interfaces:**
- Consumes: funções `PaymentConditionOptions`, `SapNfSequences`, `SapWarehouses(BranchCode)`; campos `Branch.SapNfSequenceCode/SapWarehouseCode`; parâmetro `TrailerPlates` das ações da carga.
- Produces: `export function normalizeTrailerPlates(text: string): string` em `PlateHelpers.ts`; rotas novas em `ServerRoutes.ts`.

- [ ] **Step 1: Teste QUnit que falha:**

```ts
assert.strictEqual(normalizeTrailerPlates(" aaa1b23 / ccc4d56 "), "AAA1B23/CCC4D56");
assert.strictEqual(normalizeTrailerPlates(""), "");
```
- [ ] **Step 2: Rodar e ver falhar.** `yarn ts-typecheck`.
- [ ] **Step 3: Implementar.** Contrato: a seção aparece em STANDALONE e em SAPB1; em SAPB1 o value help da condição carrega `PaymentConditionOptions` num `JSONModel` (o diálogo de hoje lê a entidade local `/PaymentConditions`) e os campos de pedido e item do cliente ficam ocultos. Filial: "Emite NF-e pelo Siagro ?" visível nos dois modos; seção "Integração SAP" só em SAPB1, com dois `Select` alimentados por `JSONModel` carregado antes de renderizar (mesmo cuidado de `ShipmentBillingDialog.loadBranches`); `SapNfSequenceCode` é Int32: converter a chave do `Select` e usar `targetType: 'any'` em expressão. Carga: `Input` "Placas do reboque", `maxLength="60"`, normalizado ao sair do campo e enviado sempre (vazio = `""`, como os demais parâmetros na linha 158-164 do `FormController`).
- [ ] **Step 4: Rodar tudo.** `yarn ts-typecheck && yarn lint && yarn test`.
- [ ] **Step 5: Commit** `feat(master-data): configure a emissão pelo SAP na filial, no contrato e na carga`.

### Task B16: Conferência no navegador, pelo caminho do usuário

**Files:** nenhum arquivo de produto. Defeito achado é corrigido na tarefa dona do código, com teste.

Ambiente: o da Task 4 da Parte A (bancos locais `IDX_SIAGRO_DEV_GAC1226` / `IDX_SIAGRO_COMMON_GAC1226`, SAP de mentira `STUB_SBO_GAC1226` / `STUB_INVONE_GAC1226`, Web e Gateway dos worktrees com `--no-launch-profile --urls`, frontend com `npx ui5 serve`). Aplicar a migration da B1 só na cópia local. A Service Layer não tem equivalente local: subir um servidor HTTP mínimo, fora do repositório e sem commit, respondendo login, `POST /Drafts`, `DELETE /Drafts(n)`, `POST /DraftsService_SaveDraftToDocument` e as buscas por `Comments`, e apontar `SAPB1__ServiceLayerUrl` para ele com `SAPB1__CompanyDB=STUB_SBO_GAC1226` (igual ao banco de `SapDB`, senão a guarda bloqueia). Nunca a produção. Encerrar processos pelo PID.

- [ ] **Step 1: Filial.** Em SAPB1, ligar a chave sem os dois campos → recusa; escolher sequência e depósito das listas e gravar.
- [ ] **Step 2: Contrato.** Seção "Complemento Fiscal" visível; gravar natureza e condição do SAP; pedido e item ocultos.
- [ ] **Step 3: Faturar.** Carga com motorista e "Placas do reboque": o diálogo abre com NF-e, complemento e "Cliente da nota"; faturar → documento Confirmado com `SapDraftEntry`, observações com o bloco da carga, requisição `POST /Drafts` com os campos da seção 8.4. Repetir com o stub recusando → mensagem "O SAP recusou: …" na tela e nenhum documento criado. Contrato sem complemento → recusa.
- [ ] **Step 4: Transmitir e retorno.** "Transmitir NF-e" → "Aguardando autorização do SAP", número e série preenchidos. Inserir a linha autorizada em `STUB_INVONE_GAC1226` e usar "Atualizar situação" → chave e protocolo. Marcar a nota como cancelada em `STUB_SBO_GAC1226` e sincronizar → documento cancelado e saldo da carga devolvido.
- [ ] **Step 5: Travas.** Com a nota existente: "Estornar", "Cancelar", "Excluir" e "Informar Nota Fiscal" recusam com as mensagens da B10. Antes de transmitir: "Estornar" apaga o esboço (ver a requisição `DELETE`) e reconfirmar cria outro.
- [ ] **Step 6: Filial desligada e documento "Outro" em SAPB1.** Comportamento da Parte A, nenhuma chamada à Service Layer.
- [ ] **Step 7: STANDALONE** (`CEAGUI_SIAGRO_DEV`, em homologação). Faturar uma carga em filial que emite: o bloco aparece no documento e no `infCpl` do XML; "Transmitir NF-e" pede a série como antes; nada mais mudou nas telas.
- [ ] **Step 8: Registrar** o que foi visto em cada passo e o que não pôde ser conferido.

### Task B17: Teste real na base de teste do SAP (obrigatório)

**Files:** nenhum. Sem este teste a entrega não é dada como verificada (design, seção 11).

Pré-condições, todas com o usuário: senha do `manager` em `SAPB1__Password` (nunca em arquivo); `SAPB1:CompanyDB = SBO_YOKOTOBI_YJ_TST`; **acesso SQL de leitura à base de teste** (pendência da seção 12: hoje o login SQL da aplicação não abre `SBO_YOKOTOBI_YJ_TST`, e com `SapDB` apontando para a produção a guarda de ambiente bloqueia a gravação; a guarda não é contornada); e a resposta de como o InvOne separa teste de produção em `Process`. Faltando qualquer uma, parar e reportar. Service Layer: `https://192.168.1.144:50000/b1s/v2`, certificado autoassinado. O InvOne da base de teste aponta para a homologação da SEFAZ.

- [ ] **Step 1:** Ligar uma filial (na nota real: filial 3, sequência 44, depósito 02) e completar o complemento fiscal de um contrato (natureza 70).
- [ ] **Step 2:** Faturar uma carga e conferir o esboço no SAP: cliente, filial, sequência com modelo "39", `TaxCode` e CFOP determinados pelo SAP, transporte, `ClosingRemarks` e `Comments` com `SIAGRO <referência>`. Total do SAP igual ao do documento. Se a diferença passar de R$ 0,01 por casas decimais do preço, parar e reportar (pendência da seção 13).
- [ ] **Step 3:** Transmitir: esboço fechado, nota criada, número e série no Siagro; o InvOne transmite sozinho.
- [ ] **Step 4:** Autorização em homologação → Siagro com chave e protocolo, pela sincronização e por "Atualizar situação".
- [ ] **Step 5:** Cancelar a nota no SAP → o Siagro cancela o documento e devolve o saldo da carga.
- [ ] **Step 6:** Recusa real: faturar com um "Cliente da nota" não atribuído à filial → mensagem `1320000258` na tela, nada gravado, nenhum esboço sobrando no SAP.
- [ ] **Step 7:** Registrar números de esboço e nota de cada passo e apagar os esboços que sobrarem.

## Depois do plano

Sem merge nem push: o usuário decide. Implantação (design, seção 10): **migration → backend → frontend**. Junto: appsettings da Yokotobi e instalador com as chaves novas, senha do `manager` no ambiente e, por filial, escolher sequência e depósito e ligar a chave. Filial desligada não muda de comportamento, então o backend pode subir antes de qualquer filial ser ligada. Até esta entrega (Partes A e B juntas) a `main` não é implantada na Yokotobi. A versão do frontend (`package.json`, hoje 1.1.334) é ajustada no merge.

---

## Divergências encontradas

1. **"Transmitir NF-e" exige série.** `SalesInvoicesIssueNfeController.cs:19-21` recusa a chamada sem `Series`, o EDM declara o parâmetro obrigatório (`ODataConfigurations.cs:716-718`) e a tela abre um diálogo de série que lê a Configuração da NF-e do STANDALONE (`Detail.controller.ts:132-141`). O design (8.5) não trata disso. O plano torna `Series` opcional e só o exige do emissor da SEFAZ (B11, F13).
2. **Tabela da 8.1 contra o "Alcance em SAPB1".** Trocar o portão em `IsConfirmedFrozen` e no `SalesInvoicesFiscalComplementApplier` pela filial, como a tabela diz, mudaria também o documento avulso e o "Outro" em filial ligada, que o mesmo texto diz que não mudam. O plano acrescenta a pergunta por documento (`IsActiveForDocumentAsync`: carga + Normal + NF-e em SAPB1).
3. **Os quatro chamadores de `IsConfirmedFrozen` não recebem o portão.** Eles perguntam a `SalesInvoicesTaxApplyService.IsBranchActiveAsync`. O plano acrescenta um método a esse serviço em vez de mexer nos quatro construtores.
4. **`SapDocEntry` preenchido já significa "vinculado".** `SalesInvoice.IsSapLinked` (linha 207), as travas de `SalesInvoiceNfeLock` (cabeçalho, linhas, "vinculado à nota fiscal do SAP") e `SalesInvoicesConfirmService.EnsureSapInvoiceStillValidAsync` (50-71) passam a valer para o documento emitido pelo Siagro depois de transmitido. O efeito é o desejado (trava), mas as mensagens falam em vínculo; o plano não as altera.
5. **A sincronização só carrega documento com `SapDocEntry`** (`SapInvoiceSyncService.cs:186-197`). O esboço ainda não efetivado ficaria invisível; a B12 amplia a consulta.
6. **Não há onde guardar "o último erro do SAP" no documento.** O plano o lê de `SAP_DOCUMENT_REQUESTS` por uma função (`SalesInvoicesSapLastError`), sem coluna nova além das da seção 8.11.
7. **"Depósito" no Siagro em SAPB1 não é `OWHS`.** `SAP/WarehouseService.cs:29-38` lista parceiros (`QryGroup23`). O depósito da filial exige mapeamento novo de `OWHS`; o armazém da carga (um parceiro) serve ao "LOCAL DE CARREGAMENTO".
8. **O documento de saída não guarda motorista.** O bloco de observações busca o motorista pela carga (`TruckDriverCode` → `TRUCK_DRIVERS`: `Document`, `LicenseNumber`). A placa é `Truck.Code` e a UF vem de `Truck.StateKey`.
9. **`appsettings.Yokotobi-Production.json` não tem `SAPB1:ServiceLayerUrl`** (só Development e Staging têm); o design diz que a chave já existe nos appsettings da Yokotobi. A B3 a acrescenta.
10. **InvOne compartilhado.** `InvOneFiscalDocumentSource` identifica a linha só por `DocEntry` e `CompanyId` (= filial). Com produção e teste no mesmo `DBInvOne`, um `DocEntry` da base de teste pode casar com a nota de produção de mesmo número. A conferência do número dentro da chave (B12) é proposta deste plano; a pendência da seção 12 continua aberta e trava a B17.
11. **`SalesInvoicesUsageGuardService` não conhece o modo.** Depende só de `IUsage`; a exceção da 8.4 precisa de `IConfiguration` opcional no construtor (B6).
12. **Preço por KG.** A tela manda `UnitPrice = release.Price` com a unidade do contrato e trata `Price` como preço em KG (`ShipmentBillingDialog.ts:122-125, 296-297`). O plano envia quantidade e preço como estão e manda conferir (B8); não há conversão no código para reaproveitar.
13. **A coerção das linhas 83-96 de `ShipmentBillingCreateSalesInvoiceService` ainda está no branch.** As tarefas B7 e B9 supõem a Parte A já executada.
14. **O instalador tem solução própria** (`installer/SiagroB1.Installer.sln`); seus testes não rodam por `SiagroB1.sln`.

