# GAC-1226 Cobertura fiscal de compra, plano A2 (caixa de recebidos e entrada) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** em SAPB1, com a chave `PurchaseCoverageEnabled`, o Siagro mostra as NF-e recebidas que têm confirmação da operação (copiadas do banco do add-on), e "Dar entrada" cria o Documento de Entrada pelo XML: adota a nota que o fiscal já lançou no SAP, ou segue o fluxo de hoje (lançar no SAP; produtor rural: confirmar no Siagro e gerar a contranota).

**Architecture:** um leitor isolado (`ISapReceivedDocumentSource`, Dapper, conexão própria em `SapFiscalAddonDB`, só `SELECT`) alimenta um job Hangfire que copia cabeçalhos para `RECEIVED_DFES` (`Source = SapAddon`) por cursor de `Id`; o XML vem sob demanda. A entrada não lançada reaproveita a tela `purchaseInvoicesAdd` e o `PurchaseInvoicesImportXml` de hoje; a adoção é serviço novo que cria o documento pelas linhas da nota do SAP (PCH1) e o confirma sem enviar nada. Documento adotado é marcado (`SapAdopted`) e o Siagro nunca cancela no SAP a nota que não lançou. Tela nova `sapReceivedDfes` (item de menu próprio, só SAPB1).

**Tech Stack:** .NET 10, EF Core + SQL Server, Dapper, Hangfire, OData; OpenUI5 + TypeScript; xUnit (EF InMemory) e QUnit.

**Spec:** `docs/superpowers/specs/2026-12-24-gac-1226-fiscal-coverage-purchase-design.md` (citado como "§"; **§15 prevalece**). Este plano cobre §4, §6, §7.1, §7.3 (entrada do produtor), §8.4, §15.5, §15.6. O plano A1 (vínculos) está em `main`: `docs/superpowers/plans/2026-12-24-gac-1226-fiscal-coverage-purchase-a1.md`.

## Global Constraints

- Só `Erp=SAPB1` [usuário]. STANDALONE não muda: a tela `receivedDfes`, o job `received-dfe-sync` e o "Dar entrada" de lá ficam **byte a byte**; suíte atual verde. Cada tarefa que toca arquivo compartilhado (`ReceivedDfeXmlService`, `Add.controller.ts`, `PurchaseInvoicesReverseConfirmService`, `PurchaseInvoicesCancelService`) nomeia o teste de regressão do caminho antigo.
- Tudo atrás de `PurchaseCoverageSettings.TryReadAsync(...)` não nulo (SAPB1 + `FiscalCoverageEnabled` + `PurchaseCoverageEnabled` + data). Com a chave desligada: job não lê o add-on, a caixa responde vazia, as ações novas recusam com `FiscalCoverageManualGuard.DisabledMessage`.
- **Banco do add-on: só leitura.** Todo acesso fica em `SapAddonReceivedDocumentSource` (um arquivo); só `SELECT`, `SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED`, `CommandTimeout` 15 s, sempre por faixa de `Id` (PK) ou por `Id`; nunca filtro por data, situação ou CNPJ sem faixa de `Id`. Colunas lidas como anuláveis (um NULL em coluna "obrigatória" não pode derrubar a leitura).
- O `DBInvOne` tem dados de **produção**: nenhum teste, verificação ou subagente lê linhas dele sem autorização do usuário dada na hora. As empresas de teste (`SettingCompany.CompanyDb` = banco de teste) podem ser lidas.
- O Siagro nunca cancela nem altera no SAP a nota que não lançou (`SapAdopted`). Gravar na `SBO_YOKOTOBI_YJ_TST` só com autorização do usuário dada na hora.
- Credenciais: nunca copiar valor de `appsettings*.json` para código, teste, plano ou relatório; só nomes de chave.
- EF InMemory esconde LINQ não traduzível, índice único, FK e trava: toda consulta nova sobre `RECEIVED_DFES`, `SAP_RECEIVED_DOCUMENT_SYNC_STATE`, OPCH/PCH1 entra na lista da Tarefa 12. O SQL do leitor do add-on só é provado em SQL Server (Tarefa 12).
- Serviço novo registrado à mão em `SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs` (ou `SapFiscalAddonExtensions.cs`, quando depende da conexão do add-on). Ação/função/DTO OData novo no `SiagroB1.Web/ODataConfig/ODataConfigurations.cs` e em teste de EDM; tudo top-level (navegação e late property dão 404 neste projeto). String OData é anulável; `ODataActionParameters` pode vir nulo; decimais trafegam como `double`.
- Identificadores em inglês; texto ao usuário em pt-BR, exatamente como escrito neste plano. Recusa de negócio: `DefaultException`; sem permissão: 403 com `FiscalCoverageActionParameters.ForbiddenMessage`. Permissão de adotar e de "confirmar e gerar contra-nota": `FISCAL_COVERAGE_MANAGE` ou ADMIN por `FiscalCoverageSummaryService.CanManageAsync` [desenho §7, §11]. Ver a caixa: quem tem o item de menu.
- Worktrees: backend `C:\Projetos\SiagroB1\worktrees\gac-1226-purchase-inbox\backend` (já criado); frontend `C:\Projetos\SiagroB1\worktrees\gac-1226-purchase-inbox\frontend` (criado na Tarefa 10, a partir da `main`, com `yarn install` próprio — nunca junction de `node_modules`). Branch `feature/gac-1226-purchase-inbox` nos dois; `git branch --show-current` antes de cada commit; `git add` de todo arquivo novo ao criá-lo; commit só com pathspec.
- Commit: `tipo(escopo): descrição em pt-BR`, corpo com o porquê, `Refs: GAC-1226`, trailer `DB: <Migration>` em todo commit com migration, e as linhas `Co-Authored-By:`/`Claude-Session:` da sessão. **Nunca push nem merge.**
- Migration App: `dotnet ef migrations add <Nome> --project SiagroB1.Migrations --startup-project SiagroB1.Web --context AppDbContext`; Common: `--context CommonDbContext`. Depois `has-pending-model-changes` sem diferença. `dotnet ef database update` só com `--connection` explícito para cópia local.
- Testes: `dotnet test SiagroB1.Application.Tests --filter "FullyQualifiedName~<Classe>"`, sempre com build, um build por vez. Toda tarefa de backend termina com `SiagroB1.Application.Tests` inteiro verde (base: 12.567).
- Frontend: textos pt-BR fixos; `===`/`!==` em expression binding e `targetType: 'any'` em operando de enum; sem getter em controller; filtro de enum em `$filter` cru; endpoints em `ServerRoutes.ts`; HTTP por `sendJson`. Cada tarefa termina com `yarn ts-typecheck`, `yarn lint` e o QUnit; todo `*.qunit.ts` novo é importado em `webapp/test/unit/unitTests.qunit.ts`. Base: 1.153 de 1.154 (a falha antiga de `PaymentReleaseExportHelpers`).

## Decisões (de onde vêm)

Marcação: **[usuário]**, **[desenho]**, **[plano]** (escolha deste plano, com o custo se estiver errada).

- Fonte: banco do add-on, cópia incremental, XML sob demanda [usuário §4, §5]. Entram na caixa as NF-e com confirmação da operação aceita, exceto canceladas na SEFAZ; a caixa mostra todas e o usuário filtra [usuário §6.3].
- **Copia-se todo cabeçalho de NF-e (`XmlTypeId = 6`) a partir da data de início, não só os confirmados**; a confirmação chega depois, por evento, e marca a linha (`ManifestationStatus = Confirmed`, `OperationConfirmedAt`). A caixa filtra `Confirmed` no servidor [plano; evita tabela de espera; custo: linhas não confirmadas ocupam espaço em `RECEIVED_DFES` e nunca aparecem].
- Linhas do add-on gravam `Nsu = 0`, `Source = SapAddon`. **Conferido em 26/12 nas empresas de teste do add-on:** `DocReceived` não tem o CNPJ do destinatário (`TaxId` e `ParceiroXml` trazem os dois o emitente) e nenhuma tabela liga `CompanyId` a CNPJ; há uma empresa do add-on por filial. Por isso a filial vem de `SAP_ADDON_COMPANIES` (`CompanyId` → `BranchCode`), preenchida sozinha: para cada `CompanyId` ainda sem filial, a cópia lê o XML de **um** documento daquela empresa, tira o CNPJ do destinatário (`dest/CNPJ`) e casa com `Branch.TaxId` (só dígitos). Empresa sem filial correspondente: os documentos dela são pulados e contados, e a resolução é tentada de novo a cada rodada [plano; troca a regra do §15.6]. Também conferido: `DocNum` do add-on é o número da nota **no SAP**, não o da NF-e, e `Serial` não é confiável — número e série saem da chave de acesso (posições 26-34 e 23-25); a emissão sai de `DateReceived`.
- Cursores: três (`DocReceived`, `DocReceivedEventHist`, `DocReceivedHist`). Posição inicial por busca binária na PK pelo primeiro `Id` com `DateAdd >=` data de início (supõe `DateAdd` crescente com `Id`) [desenho §6.2]. A linha de estado guarda a data usada; se `PurchaseCoverageStartDate` mudar, os cursores são recalculados (o upsert é idempotente por filial + chave) [plano].
- **O histórico de situação não registra o lançamento no SAP** (nas linhas de teste, nota lançada em 2026 sem nenhuma linha nova em `DocReceivedHist`). Por isso, além dos cursores, cada rodada **relê por `Id`** até 2.000 linhas da cópia ainda sem nota efetiva e sem entrada (`SapDocEntry` nulo ou rascunho, `PurchaseInvoiceDocEntry` nulo, não canceladas), em rodízio por um quarto cursor (`RecheckCursor`, volta ao início ao chegar ao fim). A decisão de adotar nunca depende da cópia: a prévia relê a linha do add-on na hora (Tarefa 6) [plano; custo: a coluna "Lançada no SAP" pode atrasar algumas rodadas quando há muitas pendentes].
- O cursor de eventos e o de situações só avançam na rodada em que os documentos foram drenados até o fim; evento de documento que não está na cópia é ignorado (é anterior à data de início) [plano].
- Job `sap-received-documents-sync`, a cada 10 min, método próprio no `CompanyScopedJobRunner` (não reaproveitar `RunForAllCompaniesNonOverlappingAsync`: a trava do Hangfire é por método e disputaria com `sap-invoice-sync`). Só roda na empresa padrão do deploy (a mesma regra de `NfeIssuanceGate`), porque a conexão do add-on é uma por instalação [plano].
- A chave de compra passa a exigir a conexão: ao gravar com `PurchaseCoverageEnabled` e sem `ConnectionStrings:SapFiscalAddonDB`, recusa "A cobertura fiscal de compra exige a conexão com o banco do add-on fiscal (SapFiscalAddonDB)." [desenho §15.6]. **Atenção ao deploy:** ambiente SAPB1 com a chave já ligada e sem a conexão passa a recusar a gravação da Integração SAP.
- `CoverageSituation` gravada na linha da caixa e recalculada pelo job (a cada rodada, para as linhas com entrada) e logo após a adoção [plano; custo: até 10 min de atraso depois de vincular ou estornar; a tela tem "Atualizar"]. Regra: sem vínculo vivo = `None`; toda linha coberta até o kg da linha (tolerância 0,001) = `Complete`; senão `Partial`. Em produtor, contam os vínculos das linhas da contranota (`ProducerInvoiceItemKey`); plano de cobertura não conta.
- **Entrada de NF ainda não lançada** reaproveita `purchaseInvoicesAdd?dfe=Id` + `PurchaseInvoicesImportXml` de hoje: o usuário confere produto, unidade, quantidade, utilização e contrato na tela, como no STANDALONE [plano; **desvio do §7.1**, que previa montagem no backend com conversão automática a kg e produto sugerido pelo contrato. Custo: o usuário ajusta produto e unidade à mão em cada linha].
- **Adoção** [desenho §7.1, §15.5]: serviço novo. Cabeçalho pelo XML (chave, número, série, emissão, fornecedor), linhas pela nota do SAP (PCH1: item, quantidade, preço, unidade, utilização). Conferências, nesta ordem: nota existe e está viva; não é rascunho; não está ligada a outro documento do Siagro; `CardCode` da nota = parceiro do emitente; `BPLId` da nota = filial da linha da caixa; total da nota × `vNF` do XML dentro de `SapAmountTolerance`. O documento nasce Confirmado, com `SapDocEntry`/`SapDocNum`/`SapAdopted`, e passa pelos mesmos efeitos da confirmação (`ApplyEffectsAsync`), sem chamar a Service Layer.
- Unidade da linha adotada: `PCH1.unitMsr` se tem até 4 caracteres; senão `OITM.InvntryUom` [plano; custo: unidade diferente da esperada exige fator no Complemento do Produto para vincular].
- **Documento adotado** [desenho §15.5]: "Cancelar" recusa com "Esta nota foi lançada no SAP pelo fiscal. Cancele-a no SAP; o Siagro acompanha."; "Estornar" desfaz só no Siagro (não chama o SAP), limpa `SapDocEntry`/`SapDocNum`/`SapAdopted` e deixa o documento Pendente; excluir o Pendente devolve a NF à caixa (regra de hoje) [plano; custo: dois cliques para devolver à caixa]. Confirmar de novo esse Pendente cai na recusa de duplicidade já existente (`DuplicateMessage`), porque a nota do fiscal continua viva.
- Nota adotada cancelada no SAP: a sincronização de hoje (ramo A de `SapPurchaseInvoiceSyncService`) já cobre o documento e o devolve a Pendente; o estorno chamado por ela limpa `SapAdopted` [desenho §8.4].
- NF-e cancelada na SEFAZ depois da entrada (situação 8 do add-on): a linha da caixa vira `Cancelled` e o documento ganha o aviso "A NF-e foi cancelada na SEFAZ pelo emitente. Cancele o documento de entrada." em `SapPendingReason`; **o Siagro não cancela sozinho** [plano; desvio do §8.4, que estornava os vínculos automaticamente. Custo: vínculos vivos até alguém cancelar].
- Rascunho do TaxPlus (`SapIsDraft`): tratado como não lançada, com aviso "Existe um rascunho desta nota no SAP (nº {0}). Combine com o fiscal antes de lançar pelo Siagro." [desenho §7.1].
- **Produtor rural em filial que emite contranota** [usuário §7.3, desenho §15.6]: a entrada usa a tela de inclusão; no detalhe, "Confirmar e gerar contra-nota" confirma o documento só no Siagro e gera a contranota na mesma ação. Se a contranota for recusada depois da confirmação, o documento fica Confirmado e a mensagem diz o motivo; "Gerar contra-nota" continua disponível.
- **Fora do A2:** adotar contranota que o fiscal emitiu à mão (§7.3, "guarda contra duplicidade") — hoje "Gerar contra-nota" **recusa** quando acha nota viva com a chave do produtor, e continua recusando [plano; custo: NF de produtor cuja contranota já foi emitida no SAP não recebe cobertura pelo Siagro. Decisão do usuário].
- Tela nova `sapReceivedDfes` com item de menu próprio em Compras, "NF-e recebidas", só SAPB1 (`MenuService.SapOnlyMenuKeys`) [desenho §15.6; tela separada em vez de modo na `receivedDfes`: plano — a chave do menu é o nome da rota e a `receivedDfes` é do STANDALONE].

## Review Focus

1. **Duas notas no SAP para a mesma NF** (anti-objetivo do §2): entrada de NF que já tem nota viva tem de adotar ou recusar, nunca lançar; cobrir `SapDocEntry` do add-on desatualizado (nota lançada depois da última cópia) relendo a linha do add-on na hora. (Tarefas 6, 7)
2. **Siagro cancelando no SAP a nota do fiscal**: cancelar, estornar e excluir um documento adotado não podem chamar `PurchaseInvoices(n)/Cancel`. (Tarefa 8)
3. **Varredura no banco de produção do add-on**: toda leitura por faixa de `Id`; a carga inicial acha o ponto de partida por busca binária. (Tarefas 2, 3, 12)
4. **Job parado por um documento ruim**: NULL inesperado, CNPJ sem filial, chave duplicada na mesma filial, XML corrompido — pula, conta e segue; o cursor avança. (Tarefas 2, 3, 4)
5. **STANDALONE regredindo**: `ReceivedDfesXml`, a tela `receivedDfes` e o `Add.controller.ts` são compartilhados. (Tarefas 4, 11)

---

### Task 1: Estrutura (colunas da caixa, estado da cópia, `SapAdopted`)

**Files:**
- Modify: `SiagroB1.Domain/Entities/ReceivedDfe.cs`, `SiagroB1.Domain/Enums/DfeManifestationStatus.cs`, `SiagroB1.Domain/Entities/PurchaseInvoice.cs`, `SiagroB1.Infra/Context/AppDbContext.cs` (bloco `ReceivedDfe` em ~L951; DbSet novo), `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoiceSapLock.cs` (`HeaderFields`, `ResetSapFields`, `RestoreSapFields`, `ClearSapDocument`)
- Create: `SiagroB1.Domain/Entities/SapReceivedDocumentSyncState.cs`, migration `AddSapReceivedDocuments`
- Test: `SiagroB1.Application.Tests/Infra/AppDbContextModelTests.cs`, `SiagroB1.Application.Tests/PurchaseInvoices/PurchaseInvoiceSapLockTests.cs`

**Interfaces (Produces):**
```csharp
public enum ReceivedDfeSource { Sefaz = 0, SapAddon = 1 }
public enum ReceivedDfeCoverageSituation { None = 0, Partial = 1, Complete = 2 }
// ReceivedDfe (todas novas; default deixa as linhas do STANDALONE como estão)
public ReceivedDfeSource Source { get; set; }                 // default Sefaz
public long? AddonDocumentId { get; set; }                    // índice não único
public int? AddonStatusId { get; set; }
public int? Number { get; set; }
public string? Series { get; set; }                           // VARCHAR(3)
public string? Cfop { get; set; }                             // VARCHAR(10)
public string? OperationNature { get; set; }                  // VARCHAR(200)
public string? CardCode { get; set; }                         // VARCHAR(15)
public DateTimeOffset? OperationConfirmedAt { get; set; }
public int? SapDocEntry { get; set; }
public int? SapDocType { get; set; }
public bool SapIsDraft { get; set; }
public DateTime? SapPostedAt { get; set; }
public string? SapPostedBy { get; set; }                      // VARCHAR(100)
public ReceivedDfeCoverageSituation CoverageSituation { get; set; }
// [Table("SAP_RECEIVED_DOCUMENT_SYNC_STATE")] linha única, Key = 1
public class SapReceivedDocumentSyncState { int Key; long LastDocumentId; long LastEventId; long LastStatusHistoryId;
    DateTime? StartDate; DateTime? LastRunAt; DateTime? LastSuccessAt; string? LastError /* NVARCHAR(500) */; }
public DbSet<SapReceivedDocumentSyncState> SapReceivedDocumentSyncStates { get; set; }
// PurchaseInvoice
public bool SapAdopted { get; set; }   // servidor é dono: entra em HeaderFields; Reset/Restore/ClearSapDocument tratam junto de SapDocEntry
```

- [ ] **Step 1: testes que falham** — `AppDbContextModelTests.ReceivedDfes_has_addon_columns_and_index` (índice em `AddonDocumentId`; `Source` e `CoverageSituation` com padrão 0; `SapIsDraft` padrão false); `...SapReceivedDocumentSyncState_is_mapped`; `PurchaseInvoiceSapLockTests`: `ResetSapFields_clears_SapAdopted`, `RestoreSapFields_keeps_SapAdopted_from_database` (PATCH com `SapAdopted = true` vindo do cliente não grava), `ClearSapDocument_clears_SapAdopted`.
- [ ] **Step 2: rodar e ver falhar.**
- [ ] **Step 3: implementar** e gerar a migration (só `AddColumn`/`CreateTable`/`CreateIndex`; nenhuma coluna existente muda). Conferir que o EDM de `ReceivedDfes` expõe as colunas novas por convenção (teste de EDM existente continua verde).
- [ ] **Step 4:** `has-pending-model-changes` sem diferença; suíte inteira verde.
- [ ] **Step 5: commit** (`feat(invoice): colunas da caixa de recebidos do add-on e marca de nota adotada`, `DB: AddSapReceivedDocuments`).

### Task 2: Leitor do add-on

**Files:**
- Create: `SiagroB1.Application/Services/SAP/ReceivedDocuments/ISapReceivedDocumentSource.cs` (interface + records), `SapAddonReceivedDocumentSource.cs`, `UnavailableSapReceivedDocumentSource.cs`, `RawDeflateXml.cs`
- Modify: `SiagroB1.Web/Extensions/SapFiscalAddonExtensions.cs` (registro **fora** do `if` de `SAPB1:FiscalAddon`: com `ConnectionStrings:SapFiscalAddonDB` não vazia registra `SapAddonReceivedDocumentSource`; senão `Unavailable…`)
- Test: `SiagroB1.Application.Tests/Sap/ReceivedDocuments/RawDeflateXmlTests.cs`, `SapReceivedDocumentSourceRegistrationTests.cs`; `SiagroB1.Application.Tests/Support/FakeSapReceivedDocumentSource.cs`

**Interfaces (Produces):**
```csharp
public sealed record SapReceivedDocumentRow(long Id, string? AccessKey, int? CompanyId, int? StatusId, DateTime? DateAdd,
    DateTime? IssueDate /* DateReceived */, string? IssuerTaxId /* TaxId */, string? IssuerName /* NomeParceiroXml, senão CardName */,
    string? CardCode, decimal? Total, string? Cfop, string? OperationNature, int? DocTypeId, int? DocEntry, bool IsDraft,
    DateTime? SapPostedAt, string? SapPostedBy);   // número e série saem da chave, na cópia
public sealed record SapReceivedEventRow(long Id, long DocumentId, int? EventId, int? StatusId, DateTime? DateAdd);
public sealed record SapReceivedStatusRow(long Id, long DocumentId, int? StatusId, DateTime? DateAdd);
public interface ISapReceivedDocumentSource
{
    bool IsAvailable { get; }
    Task<IReadOnlySet<int>> CompanyIdsAsync(string sapDatabase, CancellationToken ct);            // SettingCompany.CompanyDb, sem caixa
    Task<long> FirstDocumentIdSinceAsync(DateTime startDate, CancellationToken ct);               // busca binária na PK; 0 se vazio
    Task<long> FirstEventIdSinceAsync(DateTime startDate, CancellationToken ct);
    Task<long> FirstStatusHistoryIdSinceAsync(DateTime startDate, CancellationToken ct);
    Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsAfterAsync(long afterId, int take, CancellationToken ct);   // XmlTypeId = 6, sem XmlFile, ORDER BY Id
    Task<IReadOnlyList<SapReceivedEventRow>> EventsAfterAsync(long afterId, int take, CancellationToken ct);
    Task<IReadOnlyList<SapReceivedStatusRow>> StatusHistoryAfterAsync(long afterId, int take, CancellationToken ct);
    Task<IReadOnlyList<SapReceivedDocumentRow>> DocumentsByIdAsync(IReadOnlyCollection<long> ids, CancellationToken ct); // lotes de 500
    Task<byte[]?> XmlAsync(long id, CancellationToken ct);                                        // XmlFile já descompactado; null se vazio
}
public static class RawDeflateXml { public static byte[]? Inflate(byte[]? compressed); public static string? ToText(byte[]? xml); }
// constantes do add-on, num lugar só: XmlTypeNfe = 6, StatusCancelledAtSefaz = 8, StatusDraft = 6,
// EventOperationConfirmation = 2, StatusOperationConfirmed = 13
```
`RawDeflateXml.ToText` detecta a codificação como `InvOneFiscalDocumentSource.ReadPurposeFromXml` (BOM FF FE → UTF-16LE; EF BB BF → UTF-8; segundo byte 0 → UTF-16LE; senão UTF-8) e devolve texto; `Inflate` devolve os bytes **reconvertidos para UTF-8 sem BOM** (o `SupplierNfeXmlReader` só lê UTF-8). `DocumentsAfterAsync` filtra `XmlTypeId = 6` **depois** da faixa (`WHERE Id > @after AND Id <= @after + @window`, janela 5.000, repetindo até juntar `take` ou passar do maior `Id`), para nunca varrer. Conexão aberta e fechada por chamada (padrão `CompanyDatabaseProbe`).

- [ ] **Step 1: colunas já conferidas pelo controlador em 26/12** (ver Decisões). Tipos reais: `DocReceived.Id`, `DocReceivedEventHist.Id`, `DocReceivedHist.Id` e `DocReceivedId` são `int`; `KeyNfe nvarchar(800)`; `TaxId nvarchar(40)`; `CardCode nvarchar(80)`; `CardName nvarchar(500)`; `NomeParceiroXml nvarchar(400)`; `DocTotal decimal`; `IsDraft bit` anulável; `XmlFile varbinary(max)`; `Cfop nvarchar(12)`; `NatOp nvarchar(200)`; `DateAdd`/`DateReceived`/`DataDeLancamentoSap datetime`; `UsuarioLancamentoSap nvarchar(200)`; `SettingCompany.CompanyDb nvarchar(256)`. As três tabelas só têm o índice clusterizado da PK. **O implementador não conecta no add-on real**: o SQL é provado na Tarefa 12, num banco local com o mesmo DDL. Truncar na cópia o que passar do tamanho da coluna do Siagro.
- [ ] **Step 2: testes que falham** — `RawDeflateXmlTests`: `Inflates_raw_deflate_utf8`, `Inflates_utf16_with_bom_and_returns_utf8`, `Inflates_utf16_without_bom`, `Returns_null_for_null_or_empty`, `Throws_DefaultException_for_corrupted_bytes` ("O XML guardado no add-on fiscal está corrompido."). `SapReceivedDocumentSourceRegistrationTests`: com `FiscalAddon = TaxPlusApi` e a conexão presente resolve `SapAddonReceivedDocumentSource`; sem a conexão, `Unavailable…` (`IsAvailable == false`, toda leitura lança `DefaultException("O banco do add-on fiscal (SapFiscalAddonDB) não está configurado.")`).
- [ ] **Step 3: implementar.** A busca binária: lê `MIN(Id)`/`MAX(Id)` (pela PK) e, a cada passo, `SELECT TOP 1 Id, DateAdd FROM … WHERE Id >= @mid ORDER BY Id`.
- [ ] **Step 4:** suíte inteira verde. O SQL fica para a Tarefa 12 (SQL Server real, banco local com o mesmo DDL).
- [ ] **Step 5: commit** (`feat(sap): leitor dos documentos recebidos do add-on fiscal`).

### Task 3: Cópia incremental e job

**Files:**
- Create: `SiagroB1.Application/Services/SAP/ReceivedDocuments/SapReceivedDocumentSyncService.cs`, `ReceivedDfeCoverageSituationCalculator.cs`, `SiagroB1.Application/Jobs/SapReceivedDocumentSyncJob.cs`, `SiagroB1.Domain/Entities/SapAddonCompany.cs`, migration `AddSapAddonCompanies`
- Estrutura nova desta tarefa: `[Table("SAP_ADDON_COMPANIES")] class SapAddonCompany { int CompanyId (PK, não gerada); string? RecipientTaxId VARCHAR(14); string? BranchCode VARCHAR(14); DateTime ResolvedAt; }`, `DbSet<SapAddonCompany> SapAddonCompanies`; e `SapReceivedDocumentSyncState.RecheckCursor` (`long`, padrão 0). Commit com `DB: AddSapAddonCompanies`.
- Modify: `SiagroB1.Application/Jobs/Companies/CompanyScopedJobRunner.cs` (constante `SapReceivedDocumentsSync = "sap-received-documents-sync"`, entrada no dicionário `Jobs`, método próprio `RunSapReceivedDocumentsSyncAsync` com `[AutomaticRetry(Attempts = 0)]` e `[DisableConcurrentExecution(timeoutInSeconds: 5)]`), `SiagroB1.Web/Program.cs` (registro no ramo SAPB1, cron `*/10 * * * *`; `RemoveIfExists` no `else`), `SiagroB1.Application/Services/SAP/SapIntegrationSettingsService.cs` (recusa sem conexão, em `ApplyCoverageAsync`), `ServiceCollectionExtensions.cs`
- Test: `SiagroB1.Application.Tests/Sap/ReceivedDocuments/SapReceivedDocumentSyncServiceTests.cs`, `ReceivedDfeCoverageSituationCalculatorTests.cs`, `Jobs/CompanyScopedJobRunnerTests.cs`, `Sap/SapIntegrationSettingsServiceTests.cs`

**Interfaces:**
- Consumes: `ISapReceivedDocumentSource` (Tarefa 2), `PurchaseCoverageSettings.TryReadAsync`, `SapServiceLayerOptions.SapDatabase`, `NfeText.Digits`.
- Produces:
```csharp
public sealed record SapReceivedSyncResult(int NewDocuments, int UpdatedDocuments, int Skipped, string? Error);
public class SapReceivedDocumentSyncService { public virtual Task<SapReceivedSyncResult> ExecuteAsync(CancellationToken ct = default); }
internal static class ReceivedDfeCoverageSituationCalculator
{ public static Task RefreshAsync(AppDbContext context, IReadOnlyCollection<int> purchaseInvoiceRowIds, CancellationToken ct); } // não salva
```

Algoritmo de `ExecuteAsync` (constantes: lote 500; no máximo 20 lotes de documentos por rodada):
1. Chave desligada, fonte indisponível ou empresa que não é a padrão do deploy → devolve resultado vazio sem tocar no estado.
2. Lê/cria a linha de estado. Se `StartDate` ≠ data da configuração: recalcula os três cursores (`First…SinceAsync − 1`) e grava a data.
3. `CompanyIdsAsync(SapDatabase)`; conjunto vazio → erro "Nenhuma empresa do add-on fiscal corresponde ao banco do SAP {0}.".
4. Documentos: antes de gravar o lote, resolve a filial de cada `CompanyId` do lote que ainda não tem `BranchCode` em `SAP_ADDON_COMPANIES` (um `XmlAsync` de um documento daquela empresa; `dest/CNPJ` × `Branch.TaxId`; XML ilegível ou sem `dest` → fica sem filial e tenta de novo na próxima rodada). Para cada linha de empresa do conjunto, com chave de 44 dígitos e filial resolvida → upsert por (`BranchCode`, `AccessKey`) preenchendo cabeçalho, `Source = SapAddon`, `Nsu = 0`, `AddonDocumentId`, `AddonStatusId`, `SapDocEntry`/`SapIsDraft`/`SapPostedAt`/`SapPostedBy`, `Situation = Cancelled` se `StatusId = 8` (nunca volta a `Authorized`). As demais são puladas. Linha existente com `Source = Sefaz` não é tocada. Avança `LastDocumentId` e salva a cada lote.
5. Só se os documentos foram drenados: eventos (confirmação aceita → `ManifestationStatus = Confirmed`, `OperationConfirmedAt = DateAdd`, por `AddonDocumentId`) e histórico de situação (relê os documentos tocados com `DocumentsByIdAsync` e reaplica o passo 4 para os que já estão na cópia; `Situation` passou a `Cancelled` e a linha tem `PurchaseInvoiceDocEntry` → grava no documento `SapPendingReason = "A NF-e foi cancelada na SEFAZ pelo emitente. Cancele o documento de entrada."`, se ele não está Cancelado).
5b. Releitura em rodízio (Decisões): até 2.000 linhas elegíveis com `AddonDocumentId > RecheckCursor`, por `DocumentsByIdAsync`; reaplica o passo 4; grava o cursor (zera ao não achar mais linhas).
6. `ReceivedDfeCoverageSituationCalculator.RefreshAsync` para as linhas `SapAddon` com `PurchaseInvoiceDocEntry`.
7. `LastRunAt`, `LastSuccessAt`; qualquer exceção: `LastError` (500 caracteres) e `LastRunAt`, sem relançar para as outras empresas.

- [ ] **Step 1: testes que falham** (`FakeSapReceivedDocumentSource` em memória):
  - `Copies_nfe_headers_of_the_sap_company_and_resolves_branch_from_one_xml_per_addon_company` (a fonte falsa conta as chamadas de `XmlAsync`: uma por empresa, não uma por documento)
  - `Company_without_matching_branch_is_skipped_and_retried_next_run`
  - `Number_and_series_come_from_the_access_key`
  - `Recheck_picks_up_a_note_posted_without_status_history` / `Recheck_rotates_and_wraps_around` / `Recheck_skips_entered_cancelled_and_posted_rows`
  - `Skips_other_companies_documents_without_branch_and_invalid_keys_and_still_advances_cursor`
  - `Confirmation_event_marks_row_confirmed` / `Event_for_unknown_document_is_ignored`
  - `Events_wait_until_documents_are_drained` (21 lotes: 1ª rodada não lê evento; 2ª lê)
  - `Status_history_updates_sap_doc_entry_and_draft_flag`
  - `Cancelled_at_sefaz_marks_row_and_warns_the_entered_document_without_cancelling_it`
  - `Second_run_is_idempotent` (mesmas contagens zero, nenhuma linha duplicada)
  - `Start_date_change_recomputes_cursors`
  - `Does_nothing_with_the_key_off` / `…_when_source_unavailable` / `…_outside_default_company`
  - `Source_failure_records_LastError_and_does_not_throw`
  - `Never_touches_sefaz_rows`
  - Calculadora: `None_without_live_links`, `Partial_when_some_kg_uncovered`, `Complete_within_tolerance`, `Producer_counts_counter_note_links_not_plans`, `Reversed_links_do_not_count`.
  - `SapIntegrationSettingsServiceTests.Purchase_coverage_requires_addon_connection` (texto das Decisões) e regressão `…_saves_with_connection_present`; os testes existentes que ligam a chave passam a informar a conexão no `TestConfiguration`.
  - `CompanyScopedJobRunnerTests`: a chave nova está no dicionário.
- [ ] **Step 2: rodar e ver falhar.** **Step 3: implementar.** **Step 4:** suíte inteira verde.
- [ ] **Step 5: commit** (`feat(sap): cópia incremental das NF-e recebidas do add-on`).

### Task 4: XML sob demanda e leitura da caixa

**Files:**
- Modify: `SiagroB1.Application/Services/Nfe/ReceivedDfeXmlService.cs`, `ReceivedDfesGetService.cs` (`ReceivedDfeXmlDto` ganha `string? BranchCode`), `SiagroB1.Web/Actions/Nfe/ReceivedDfesActionsController.cs`, `SiagroB1.Web/Controllers/ReceivedDfesController.cs`, `ODataConfigurations.cs`, `ServiceCollectionExtensions.cs`
- Create: `SiagroB1.Application/Services/SAP/ReceivedDocuments/SapReceivedDfesQueryService.cs`
- Test: `SiagroB1.Application.Tests/Nfe/ReceivedDfeXmlServiceTests.cs`, `Sap/ReceivedDocuments/SapReceivedDfesQueryServiceTests.cs`, teste de EDM

**Interfaces (Produces):**
```csharp
// ReceivedDfeXmlService: Source == SapAddon → busca em ISapReceivedDocumentSource.XmlAsync(AddonDocumentId), grava Xml + XmlDownloadedAt, devolve.
//   Não manifesta nada. XML ausente no add-on: DefaultException("O add-on fiscal não tem o XML desta NF-e.").
//   Source == Sefaz: caminho de hoje, intocado.
public sealed record SapReceivedDfeSyncStatusDto(bool Enabled, DateTime? LastRunAt, DateTime? LastSuccessAt, string? LastError);
public class SapReceivedDfesQueryService
{
    public IQueryable<ReceivedDfe> Query();                       // Source == SapAddon && ManifestationStatus == Confirmed; vazio com a chave desligada
    public Task<SapReceivedDfeSyncStatusDto> StatusAsync(CancellationToken ct = default);
}
```
OData: entity set `SapReceivedDfes` (`GET odata/SapReceivedDfes`, `[EnableQuery]`, mesmo tipo `ReceivedDfe`, `Xml` e `ManifestationProcEventXml` continuam ignorados); função `SapReceivedDfesSyncStatus()`; ação `SapReceivedDfesSyncNow()` (roda `SapReceivedDocumentSyncService.ExecuteAsync` e devolve `SapReceivedSyncResult`; só SAPB1, senão 404). `ReceivedDfesXml(Id)` passa a devolver também `BranchCode`.

- [ ] **Step 1: testes que falham** — `ReceivedDfeXmlServiceTests`: `Addon_row_fetches_xml_from_source_stores_it_and_does_not_manifest`, `Addon_row_with_stored_xml_does_not_hit_the_source`, `Addon_row_without_xml_refuses`, regressão `Sefaz_row_keeps_today_path` (os testes atuais sem mudar asserção). `SapReceivedDfesQueryServiceTests`: `Lists_only_confirmed_addon_rows`, `Cancelled_rows_are_listed_and_filterable_by_situation`, `Empty_with_key_off`, `Status_reports_last_error`. EDM: conjunto, função e ação novos.
- [ ] **Step 2–4:** falhar, implementar, suíte verde.
- [ ] **Step 5: commit** (`feat(invoice): caixa de NF-e recebidas do SAP e XML sob demanda`).

### Task 5: Leitura da nota do SAP para adoção

**Files:**
- Modify: `SiagroB1.Domain/Entities/SAP/SapPurchaseInvoiceLine.cs` (mapear `Price`, `unitMsr`, `Dscription`), `SiagroB1.Infra/Context/SapErpDbContext.cs` se preciso, `SiagroB1.Application/Services/SAP/SapPurchaseInvoiceReader.cs`
- Test: `SiagroB1.Application.Tests/Sap/SapPurchaseInvoiceReaderTests.cs`, `Infra/SapPurchaseInvoiceQueriesSqlTranslationTests.cs`, `Sap/PurchaseInvoiceSapScenario.cs` (`AddNote` aceita `bplId`, `accessKey`; `AddLine` aceita `usage`, `price`, `unit`)

**Interfaces (Produces):**
```csharp
public sealed record SapAdoptableNote(int DocEntry, int DocNum, string? Canceled, string? CardCode, int? BranchId,
    int? Serial, string? SeriesStr, decimal? DocTotal, DateTime? DocDate, string? AccessKey) { bool IsLive; }
public sealed record SapAdoptableLine(int LineNum, string? ItemCode, string? ItemName, decimal Quantity, decimal Price,
    decimal LineTotal, string? Unit, int? Usage);
// SapPurchaseInvoiceReader (virtuais)
Task<SapAdoptableNote?> FindAdoptableAsync(int docEntry, CancellationToken ct = default);
Task<IReadOnlyList<SapAdoptableLine>> ReadAdoptableLinesAsync(int docEntry, CancellationToken ct = default);   // ORDER BY LineNum
```
- [ ] **Step 1: testes que falham** — `FindAdoptable_returns_branch_and_access_key`, `…_returns_null_for_missing`, `ReadAdoptableLines_returns_unit_price_and_usage_in_line_order`, e os dois na tradução para SQL.
- [ ] **Step 2–4:** falhar, implementar, suíte verde. **Step 5: commit** (`feat(sap): leitura da nota de entrada do SAP com unidade e preço`).

### Task 6: Prévia do "Dar entrada"

**Files:**
- Create: `SiagroB1.Application/Services/SAP/ReceivedDocuments/ReceivedDfeEntryPreviewService.cs`
- Modify: `ReceivedDfesActionsController.cs` (ou controller novo em `SiagroB1.Web/Functions/`), `ODataConfigurations.cs`, `ServiceCollectionExtensions.cs`
- Test: `SiagroB1.Application.Tests/Sap/ReceivedDocuments/ReceivedDfeEntryPreviewServiceTests.cs`, EDM

**Interfaces:**
- Consumes: `ISapReceivedDocumentSource.DocumentsByIdAsync`, `SapPurchaseInvoiceReader.FindAdoptableAsync`/`FindLiveBySupplierNoteAsync`, `SapPurchaseInvoicePostService.LinkedToAnotherDocumentQuery`, `SapRuralProducerNoteRule.StaysInSiagroAsync`.
- Produces:
```csharp
public enum ReceivedDfeEntryMode { Adopt = 0, Post = 1, Producer = 2, Blocked = 3 }
public sealed record ReceivedDfeEntryPreviewDto(int Id, string Mode, int? SapDocEntry, int? SapDocNum, string? Message, string? Warning);
public class ReceivedDfeEntryPreviewService { public Task<ReceivedDfeEntryPreviewDto> ExecuteAsync(int id, CancellationToken ct = default); }
```
Regra, nesta ordem: linha não é `SapAddon`/`Confirmed` → `NotFoundException("NF-e recebida não encontrada.")`; `Situation == Cancelled` → `Blocked`, "Esta NF-e foi cancelada na SEFAZ."; já tem entrada (`PurchaseInvoiceDocEntry`) → `Blocked`, "Esta NF-e já tem documento de entrada."; **relê a linha do add-on** (`DocumentsByIdAsync`) e atualiza a cópia; nota efetiva (`SapDocEntry` e não rascunho) → `Adopt` com `SapDocNum`; sem `SapDocEntry` no add-on mas `FindLiveBySupplierNoteAsync` (parceiro do emitente, número, série) acha nota viva → `Adopt` com ela (cobre a nota lançada à mão fora do TaxPlus); duas vivas → `Blocked`, `SapPurchaseInvoicePostService.TwoLiveNotesMessage`; fornecedor é produtor que fica no Siagro → `Producer`; senão `Post`. Rascunho → `Warning` das Decisões. Emitente sem parceiro no SAP → `Blocked`, "Nenhum parceiro cadastrado com o CNPJ/CPF {0} do emitente.". Função OData `ReceivedDfesEntryPreview(Id)`; 403 sem a permissão.

- [ ] **Step 1: testes que falham** — um por ramo: `Adopt_when_addon_has_effective_doc_entry`, `Adopt_when_only_sap_has_the_live_note`, `Preview_rereads_the_addon_row_before_deciding` (cópia sem `SapDocEntry`, add-on com → `Adopt`), `Post_with_draft_warning`, `Post_when_nothing_in_sap`, `Producer_when_note_stays_in_siagro`, `Blocked_cancelled`, `Blocked_already_entered`, `Blocked_two_live_notes`, `Blocked_unknown_issuer`, `Refuses_with_key_off`; controller: 403 sem permissão.
- [ ] **Step 2–4:** falhar, implementar, suíte verde. **Step 5: commit** (`feat(invoice): prévia da entrada de NF-e recebida`).

### Task 7: Adoção

**Files:**
- Create: `SiagroB1.Application/Services/SAP/ReceivedDocuments/ReceivedDfeAdoptService.cs`
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesConfirmService.cs` (método novo, abaixo), `ReceivedDfesActionsController.cs`, `ODataConfigurations.cs`, `ServiceCollectionExtensions.cs`
- Test: `SiagroB1.Application.Tests/Sap/ReceivedDocuments/ReceivedDfeAdoptServiceTests.cs`, `PurchaseInvoices/PurchaseInvoicesConfirmSapTests.cs`

**Interfaces:**
- Consumes: Tarefas 1, 4, 5, 6; `SupplierNfeXmlReader.Read`, `PurchaseInvoicesCreateService.ExecuteAsync`, `PurchaseInvoiceReceivedDfeLink.LinkAsync`, `SapAmountTolerance.Of`, `ReceivedDfeCoverageSituationCalculator`.
- Produces:
```csharp
// PurchaseInvoicesConfirmService
/// Confirma sem lançar: grava SapDocEntry/SapDocNum/SapAdopted e aplica os efeitos da confirmação. Trava do documento já tomada por quem chama.
public Task ConfirmAdoptedAsync(Guid key, int sapDocEntry, int sapDocNum, string userName);
public class ReceivedDfeAdoptService { public Task<Guid> ExecuteAsync(int receivedDfeId, string userName, CancellationToken ct = default); }
```
`ConfirmAdoptedAsync` passa pelas mesmas guardas de `ConfirmCoreAsync` que não dependem de envio (Pendente, período, contábil) e **não** chama `erp.PostAsync`/`EnsureCanPostAsync`; recusa se outro documento não cancelado já tem aquele `SapDocEntry` (`NoteOfAnotherDocumentMessage`).

`ReceivedDfeAdoptService`: refaz a prévia (tem de dar `Adopt`, senão `DefaultException` com a `Message` dela); aplica as conferências das Decisões, cada uma com a diferença na mensagem:
- "A nota {num} do SAP está cancelada."
- "A nota {num} do SAP é de outro fornecedor ({cardCode})."
- "A nota {num} do SAP é de outra filial."
- "A nota {num} do SAP não confere com a NF-e: total no SAP {a}, total da NF-e {b}."
- "A nota {num} do SAP não tem linhas com produto."

Monta `PurchaseInvoice` (`IssuerType = ThirdParty`, `InvoiceType = Normal`, `TaxDocumentKind = Nfe`, `BranchCode` da linha da caixa, chave/número/série/emissão do XML, `XmlData`/`XmlFileName`, `TotalDocumentValue = vNF`) com uma linha por linha do SAP (`ItemCode`, `ItemName`, `Quantity`, `UnitPrice = Price`, `UnitOfMeasureCode` pela regra das Decisões, `UsageCode = Usage`); cria por `PurchaseInvoicesCreateService` (Pendente), toma a trava `nfe:{Key}`, chama `ConfirmAdoptedAsync`, recalcula a `CoverageSituation` da linha da caixa. Se a confirmação falhar, apaga o documento recém-criado (`PurchaseInvoicesDeleteService`) e relança: não fica Pendente órfão. Ação OData `ReceivedDfesAdopt(Id)` → `Guid`; 403 sem a permissão.

- [ ] **Step 1: testes que falham** — `Adopts_live_note_creating_confirmed_document_with_sap_lines_and_no_service_layer_call` (`FakeSapServiceLayerClient` sem nenhuma chamada), `Adopted_document_links_the_inbox_row_and_stores_xml`, uma por conferência (`Refuses_cancelled_note`, `…_other_supplier`, `…_other_branch`, `…_total_mismatch` com a diferença no texto, `…_note_without_item_lines`), `Refuses_note_already_linked_to_another_document`, `Total_within_tolerance_passes`, `Unit_falls_back_to_inventory_uom_when_sap_unit_is_long`, `Failure_after_create_leaves_no_pending_document`, `Second_adoption_of_same_row_refuses` (já tem entrada), `Refuses_with_key_off`; no confirm: `ConfirmAdopted_runs_coverage_activation_and_accounting_effects`, `ConfirmAdopted_refuses_non_pending`.
- [ ] **Step 2–4:** falhar, implementar, suíte verde. **Step 5: commit** (`feat(invoice): adoção da nota de entrada já lançada no SAP`).

### Task 8: Ciclo de vida do documento adotado

**Files:**
- Modify: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesCancelService.cs` (guarda junto de `EnsureNoCounterNoteInSap`, ~L77, e em `EnsureCanCancelAsync`), `PurchaseInvoicesReverseConfirmService.cs` (ponto de decisão ~L70-81)
- Test: `SiagroB1.Application.Tests/PurchaseInvoices/PurchaseInvoicesCancelSapTests.cs`, `PurchaseInvoicesReverseSapTests.cs`, `Sap/SapPurchaseInvoiceSyncServiceTests.cs`

Comportamento: Cancelar documento `SapAdopted` → `DefaultException("Esta nota foi lançada no SAP pelo fiscal. Cancele-a no SAP; o Siagro acompanha.")`, antes de qualquer efeito ou chamada. Estornar `SapAdopted`: aplica só os efeitos do Siagro (o ramo "sem SAP"), depois `PurchaseInvoiceSapLock.ClearSapDocument` (que limpa `SapAdopted`), sem chamar `erp.CancelAsync`. O estorno vindo da sincronização (`sapAlreadyCancelled: true`) segue o caminho de hoje e também termina sem `SapAdopted`.

- [ ] **Step 1: testes que falham** — `Cancel_refuses_adopted_document_and_calls_nothing`, `EnsureCanCancel_refuses_adopted`, `Reverse_of_adopted_does_not_cancel_in_sap_and_clears_sap_fields`, `Reverse_of_adopted_reverses_purchase_links` (interceptor: `Reversed`, "Confirmação estornada"), `Pending_after_reverse_can_be_deleted_and_frees_the_inbox_row`, `Confirming_again_after_reverse_refuses_as_duplicate` (nota do fiscal viva → `DuplicateMessage`), `Sync_follows_adopted_note_cancelled_in_sap` (vai a Pendente, `SapAdopted == false`), regressão `Reverse_of_posted_document_still_cancels_in_sap` e `Cancel_of_posted_document_still_cancels_in_sap` (testes atuais sem mudar asserção).
- [ ] **Step 2–4:** falhar, implementar, suíte verde. **Step 5: commit** (`feat(invoice): nota adotada nunca é cancelada no SAP pelo Siagro`).

### Task 9: Produtor — confirmar e gerar a contranota; menu

**Files:**
- Create: `SiagroB1.Application/Services/PurchaseInvoices/PurchaseInvoicesProducerEntryService.cs`, `SiagroB1.Web/Actions/PurchaseInvoices/PurchaseInvoicesConfirmWithCounterNoteController.cs`, migration Common `AddSapReceivedDfesMenu`
- Modify: `ODataConfigurations.cs`, `ServiceCollectionExtensions.cs` (`AddSapPurchaseInvoiceDocument`), `SiagroB1.Security/Services/MenuService.cs` (`SapOnlyMenuKeys` ganha `"sapReceivedDfes"`)
- Test: `SiagroB1.Application.Tests/PurchaseInvoices/PurchaseInvoicesProducerEntryServiceTests.cs`, `Security/MenuServiceSapOnlyTests.cs`, EDM

**Interfaces (Produces):**
```csharp
public sealed record ProducerEntryResultDto(Guid ProducerInvoiceKey, Guid? CounterNoteKey, string? Message);
public class PurchaseInvoicesProducerEntryService { public Task<ProducerEntryResultDto> ExecuteAsync(Guid key, string userName); }
```
Regra: o documento tem de ser Terceiro, Normal, NF-e e `SapRuralProducerNoteRule.StaysInSiagroAsync` verdadeiro, senão "Este documento não é de produtor rural em filial que emite contra-nota."; se Pendente, `PurchaseInvoicesConfirmService.ExecuteAsync(key, userName, enforceAccountingAssignment: true)`; depois `PurchaseInvoicesCounterNoteCreateService.ExecuteAsync`. As duas chamadas são **em sequência** (cada uma toma e solta a própria trava `nfe:{Key}`, que não é reentrante). Contranota recusada depois da confirmação: devolve `CounterNoteKey = null` e `Message = "Documento confirmado. A contra-nota não foi gerada: {motivo}"` (não desfaz a confirmação). Ação `PurchaseInvoicesConfirmWithCounterNote(Key)`; 403 sem a permissão.

Menu (SQL idempotente, no formato de `SeedFiscalAdjustmentManagePermissionAndMenu`): `MENU_ITEMS` `Key = 'sapReceivedDfes'`, `Title = 'NF-e recebidas'`, ícone `sap-icon://folder-blank`, pai `purchases`, `Order = 18`, `StandaloneOnly = 0`; `ROLE_MENUS` para ADMIN com Guid fixo novo. `Down` apaga os dois.

- [ ] **Step 1: testes que falham** — `Confirms_in_siagro_only_and_creates_counter_note` (nenhuma chamada à Service Layer; planos de cobertura viram vínculos `Pending` da contranota), `Already_confirmed_only_creates_counter_note`, `Counter_note_refusal_keeps_document_confirmed_and_reports_reason`, `Refuses_non_producer_document`, `Uses_non_reentrant_lock_without_nesting` (`FakeNfeNumberReservationService.NonReentrant`, `ReentrantRefusals` vazio); `MenuServiceSapOnlyTests`: `sapReceivedDfes` aparece em SAPB1 e some em STANDALONE.
- [ ] **Step 2–4:** falhar, implementar, suíte verde.
- [ ] **Step 5: commit** (`feat(invoice): confirmar e gerar contra-nota na entrada do produtor`, `DB: AddSapReceivedDfesMenu`).

### Task 10: Frontend — tela da caixa

Criar o worktree do frontend antes (ver Global Constraints).

**Files:**
- Create: `webapp/view/sapReceivedDfes/Main.view.xml`, `webapp/controller/sapReceivedDfes/Main.controller.ts`, `webapp/helpers/SapReceivedDfeHelpers.ts`, `webapp/test/unit/helpers/SapReceivedDfeHelpers.qunit.ts`
- Modify: `webapp/manifest.json` (rota `sapReceivedDfes`, padrão `sap-received-dfes`, alvo nível 1, `clearControlAggregation: true`), `webapp/model/ServerRoutes.ts`, `webapp/test/unit/unitTests.qunit.ts`

Modelo de tela: `legacyNfes` (lista filtrável, filtro puro testado). Tabela `sap.ui.table.Table` sobre `/SapReceivedDfes`, `$count`, ordenada por `IssueDate desc`, seleção de uma linha.

**Interfaces (Produces, `SapReceivedDfeHelpers.ts`):**
```ts
export interface SapReceivedDfeFilter { BranchCode: string; DateFrom: string; DateTo: string; Issuer: string; Number: string;
  AccessKey: string; CoverageSituations: string[]; Posted: "" | "yes" | "no"; IncludeCancelled: boolean; }
export function sapReceivedDfeListFilter(f: SapReceivedDfeFilter): string;      // $filter cru
export function coverageSituationText(v: string): string;   // None → "Sem vínculo", Partial → "Parcial", Complete → "Concluído"
export function coverageSituationState(v: string): string;  // None → "Warning", Partial → "Information", Complete → "Success"
export function sapPostingText(docEntry: number | null, isDraft: boolean): string; // "" | "Lançada" | "Rascunho"
export function syncStatusText(s: { LastSuccessAt?: string; LastError?: string }): string; // "Última atualização em dd/MM/yyyy HH:mm" [+ " — falhou: …"]
export function canEnter(row: { Situation: string; PurchaseInvoiceDocEntry: number | null } | null, canManage: boolean): boolean;
```
Filtro: filial sempre presente (padrão = filial da sessão; o servidor não filtra por filial); cancelada fica fora, salvo `IncludeCancelled`; `Issuer` busca em `IssuerName`, `IssuerTaxId` e `CardCode`; `Posted` = `SapDocEntry ne null and SapIsDraft eq false` / o contrário; datas `IssueDate ge|lt` como a `receivedDfes` faz; enum por `anyOfFilter`.

FilterBar: Filial, Emissão de/até, Fornecedor (nome, CNPJ ou código), Número, Chave de acesso, Situação do vínculo (MultiComboBox), Lançada no SAP (Todas/Sim/Não), Mostrar canceladas. Colunas: Emissão, CNPJ, Emitente, Número, Série, Valor, CFOP, Lançada no SAP, Situação do vínculo (ObjectStatus), Entrada (link "Ver entrada", como a `receivedDfes`). Barra: texto do `syncStatusText`, "Atualizar agora" (`SapReceivedDfesSyncNow`, depois refresh), "Baixar XML", "Dar entrada" (Tarefa 11), "Exportar Excel".

- [ ] **Step 1: QUnit que falha** — `sapReceivedDfeListFilter`: filial obrigatória, canceladas fora por padrão, `Posted` sim/não, situações múltiplas, emitente nas três colunas, aspas escapadas; os quatro formatadores; `canEnter` (sem linha, cancelada, já com entrada, sem permissão).
- [ ] **Step 2–3:** falhar, implementar (permissão por `requestFiscalCoverageOptions()` → `CanManage`; com `PurchaseEnabled` falso a tela mostra MessageStrip "A cobertura fiscal de compra está desligada na Integração SAP." e não consulta).
- [ ] **Step 4:** `yarn ts-typecheck`, `yarn lint`, QUnit. **Step 5: commit** (`feat(invoice): tela de NF-e recebidas do SAP`).

### Task 11: Frontend — dar entrada, adoção e documento adotado

**Files:**
- Modify: `webapp/controller/sapReceivedDfes/Main.controller.ts`, `webapp/controller/purchaseInvoices/Add.controller.ts` (L74-104 e `onCancel` L416), `webapp/controller/purchaseInvoices/Detail.controller.ts`, `webapp/view/purchaseInvoices/Detail.view.xml`, `webapp/helpers/PurchaseInvoiceNfeHelpers.ts`, `webapp/model/ServerRoutes.ts`
- Test: `webapp/test/unit/helpers/PurchaseInvoiceNfeHelpers.qunit.ts`, `SapReceivedDfeHelpers.qunit.ts`

Fluxo de "Dar entrada" (`onEnter`): GET `ReceivedDfesEntryPreview(Id)`;
- `Blocked` → MessageBox com `Message`;
- `Adopt` → confirmação "Esta NF-e já está lançada no SAP (nota {SapDocNum}). O Siagro vai criar o documento de entrada com as linhas da nota do SAP, sem lançar outra. Continuar?" → POST `ReceivedDfesAdopt` → `navTo("purchaseInvoicesDetail", {id})`;
- `Post`/`Producer` → se há `Warning`, MessageBox de confirmação com ele; depois `navTo("purchaseInvoicesAdd", {"?query": {dfe: Id, from: "sap"}})`.

`Add.controller.ts`: usa o `BranchCode` devolvido por `ReceivedDfesXml` como filial do rascunho **quando vier preenchido** (o vínculo com a caixa é por filial + chave); com `from === "sap"`, `onCancel` volta para `sapReceivedDfes`. Sem `from`, tudo como hoje.

**Interfaces (Produces, `PurchaseInvoiceNfeHelpers.ts`):**
```ts
export function canConfirmWithCounterNote(doc: {InvoiceStatus: string; IssuerType: string; InvoiceType: string; TaxDocumentKind: string},
  sapMode: boolean, branchIssuesCounterNote: boolean, isRuralProducer: boolean, canManage: boolean): boolean;
export function isAdoptedSapNote(doc: { SapAdopted?: boolean; SapDocEntry?: number | null }): boolean;
```
`Detail`: botão "Confirmar e gerar contra-nota" (`canConfirmWithCounterNote`; os dois booleanos de filial e produtor vêm de onde o `canCreateSapCounterNote` de hoje os obtém) → POST `PurchaseInvoicesConfirmWithCounterNote`; com `CounterNoteKey` abre o detalhe da contranota, senão mostra `Message` e relê. No cabeçalho, junto do "Nota no SAP: n", o texto "Lançada pelo fiscal" quando `isAdoptedSapNote`. "Cancelar Documento" some para documento adotado (o servidor recusa de qualquer forma). `SapAdopted` entra no `$select`.

- [ ] **Step 1: QUnit que falha** — `canConfirmWithCounterNote` (Pendente + Terceiro + Normal + NF-e + SAP + filial + produtor + permissão = true; cada condição falsa = false; Confirmado = false), `isAdoptedSapNote`; teste de view-XML: o botão novo e a visibilidade do "Cancelar Documento" usam `===` e `targetType: 'any'`.
- [ ] **Step 2–3:** falhar, implementar. Regressão manual descrita no relatório: abrir `purchaseInvoicesAdd?dfe=Id` sem `from` continua voltando para `receivedDfes`.
- [ ] **Step 4:** `yarn ts-typecheck`, `yarn lint`, QUnit. **Step 5: commit** (`feat(invoice): dar entrada e adotar a NF-e recebida do SAP`).

### Task 12: Verificação

Documento: `docs/superpowers/verification/2026-12-26-gac-1226-fiscal-coverage-purchase-a2.md` (commitado). Um build/suíte por vez. Servidor que o verificador sobe é parado só pelo PID.

- [ ] **12a — SQL Server real (cópias locais).** Aplicar as migrations em cópia com `--connection` explícito. Criar um banco local `ADDON_FAKE_GAC1226A2` com o DDL de `DocReceived`, `DocReceivedEventHist`, `DocReceivedHist`, `SettingCompany` (colunas do §4; **só a PK**, como o real) e massa sintética (≥ 50 mil documentos, `XmlFile` em DEFLATE cru, mistura de `XmlTypeId`, empresas e situações). Apontar o leitor para ele e provar: cada método do leitor; plano de execução sem varredura da tabela (`SET STATISTICS IO`, leituras lógicas proporcionais à faixa); busca binária em ≤ 20 passos; carga inicial e segunda rodada idempotente; índice único (filial + chave) com duas linhas do add-on na mesma chave; consultas novas sobre OPCH/PCH1 e `RECEIVED_DFES` traduzem.
- [ ] **12b — empresas de teste do add-on real (só leitura, só `CompanyDb` de teste).** O leitor real lista os 8 documentos de 2023 e descompacta o XML de um deles; `SupplierNfeXmlReader.Read` lê o resultado.
- [ ] **12c — navegador, SAP de mentira local.** Caixa lista, filtra e mostra a última atualização; XML baixa; "Dar entrada" nos três modos (adoção cria documento Confirmado sem chamada ao SAP; não lançada abre a inclusão com a filial da caixa; produtor: "Confirmar e gerar contra-nota"); vínculo feito na seção "Cobertura fiscal" muda a situação na caixa depois de "Atualizar agora"; documento adotado: Cancelar recusa, Estornar não chama o SAP; chave desligada: tela avisa e não consulta. STANDALONE: `receivedDfes` e o "Dar entrada" de lá iguais (um caminho feliz).
- [ ] **12d — pendente de autorização do usuário, não executar sem ela:** ler linhas de produção do add-on para conferir a caixa com dado real; adotar uma nota real na `SBO_YOKOTOBI_YJ_TST`. Registrar como "não verificado" se não houver autorização.
- [ ] **Commit** do documento (`docs(invoice): verificação do plano A2 da cobertura fiscal de compra`).

---

## Pontos para o usuário conferir

1. A entrada de NF não lançada usa a tela de inclusão de hoje (produto, unidade e utilização conferidos à mão), não a montagem automática com conversão a kg do §7.1.
2. NF-e cancelada na SEFAZ depois da entrada só avisa no documento; não cancela nem estorna vínculo sozinha.
3. Contranota já emitida à mão no SAP pelo fiscal continua recusando "Gerar contra-nota" (adoção de contranota ficou fora).
4. Devolver à caixa uma NF adotada são dois passos: Estornar e depois excluir **ou cancelar** o documento Pendente (documento que já teve vínculo de cobertura não pode ser excluído; cancelar libera a NF-e).
5. Situação do vínculo na caixa atualiza a cada 10 minutos ou no "Atualizar agora".
6. Com a chave de compra ligada, gravar a Integração SAP passa a exigir a conexão `SapFiscalAddonDB`.
7. Item de menu "NF-e recebidas" em Compras, só para ADMIN até liberar nos perfis.
8. Só roda na empresa padrão da instalação.
