# Verificação — GAC-1226 cobertura fiscal de compra, plano A1

Data: 25/12/2026. Branch `feature/gac-1226-fiscal-coverage-purchase` nos dois repositórios. Plano:
`docs/superpowers/plans/2026-12-24-gac-1226-fiscal-coverage-purchase-a1.md`; desenho:
`docs/superpowers/specs/2026-12-24-gac-1226-fiscal-coverage-purchase-design.md` (a seção §15 prevalece).

Este documento é o registro da Tarefa 19 do plano: o que foi verificado, como, o que passou, o que falhou e foi
corrigido, o que **não** foi verificado e as decisões que o mantenedor precisa conhecer. Os relatórios completos, com
prints e logs, ficam na pasta `.superpowers/sdd/2026-12-24-gac-1226-fiscal-coverage-purchase-a1/` (não versionada):
`task-19a-report.md` (suítes e SQL Server), `task-19b-report.md` (navegador) e `progress.md` (diário de execução).

## 1. Escopo e estado

O plano A1 cobre o **lado da compra** da cobertura fiscal, só em SAPB1 e atrás da chave **"Cobertura fiscal de compra"**
(tela de Integração SAP):

- vínculo de cobertura de **Documento de Entrada** (NF de terceiro) com contrato de compra e, opcionalmente, romaneio
  ("Vincular saldo", "Distribuir nas entregas", "Estornar"), com título firme (a pagar) por vínculo;
- **plano de cobertura** da NF de produtor rural, que vira vínculo da contra-nota ao gerá-la;
- ativação dos vínculos ao confirmar a NF (lançamento no SAP) e estorno ao cancelar/estornar;
- **conversão** da conciliação fiscal de compras antiga para vínculos de cobertura, e a tela de conciliação passando a
  ler a cobertura quando a chave está ligada;
- travas (RE8) para trocar/cancelar/estornar/excluir romaneio, alocação, documento ou contrato com NF vinculada;
- frontend: seção "Cobertura fiscal" no detalhe do Documento de Entrada, diálogos, conciliação, aba Entregas e painel do
  contrato de compra, campos de configuração.

Estado:

| | HEAD | Base |
|---|---|---|
| Backend | `5058cdf8` | `0b9414d2` (32 commits no intervalo `0b9414d2..HEAD`, do desenho `cee91c61` ao `5058cdf8`) |
| Frontend (`...\gac-1226-fiscal-coverage-purchase\frontend`) | `3ca1330` | `a72c948` (5 commits, listados abaixo) |

Commits do frontend (`a72c948..HEAD`): `c969d41` helpers; `05b398f` seção no Documento de Entrada; `bf46825` diálogo não
fica preso em ocupado; `c393939` conciliação, contrato e configuração; `3ca1330` layout da aba Entregas e releitura.

Commits do backend (`0b9414d2..HEAD`), por área: estrutura e chave (`5b3fc64e`, `5779fe97`, `3f5688f2`); regras e firme
(`8169b2f9`, `1fa3c12a`, `6a7cfd23`, `0f495502`); vincular/estornar/distribuir (`6177f382`, `8b81c7ce`, `f0c975c5`,
`e4681d8d`); confirmação e interceptor (`331e9379`, `a056fc83`, `2451e247`, `0388001a`); plano e contra-nota
(`6ca75d06`, `0d31f073`); travas de exclusão e troca (`482e5726`, `982802a7`, `00278454`, `3be9c9a2`); conversão
(`296c5a0b`, `ffc7c8ca`); conciliação (`1a60027f`, `a7836d7f`, `68569097`); resumos e ações OData (`1ed22730`,
`4f47503a`, `3fd0d269`); correção da verificação (`5058cdf8`).

Nada foi **mesclado, enviado (push), versionado (número de versão) nem implantado**. STANDALONE continua inalterado
(conferido no item 7 do Passo 3, com o limite descrito lá). Tudo fica atrás da chave "Cobertura fiscal de compra", que
nasce **desligada**.

## 2. Ambiente da verificação

Tudo local: SQL Server `localhost` (autenticação do Windows) e SAP/TaxPlus de mentira em `127.0.0.1`. Nenhum acesso a SAP
real, TaxPlus, DBInvOne, servidor da Yokotobi ou VPN. Nenhuma escrita em `IDX_SIAGRO_DEV`, `IDX_SIAGRO_COMMON` nem em
cópias de outros ramos (das cópias `*_GAC1226FC*` só saíram backups `COPY_ONLY`). Nenhum `appsettings.json` editado
(configuração por variáveis de ambiente, com lançador que aborta se algum destino não for local).

Por que cópias e não `IDX_SIAGRO_DEV`: o banco compartilhado está antigo (última migration `20261117…`, 367 entradas, sem
`FISCAL_COVERAGE_LINKS`); as cópias `FC` estão na base do branch.

**Bancos criados** (todos novos; apagar só quando o mantenedor mandar):

| Banco | Uso |
|---|---|
| `IDX_SIAGRO_DEV_GAC1226PC` + `IDX_SIAGRO_COMMON_GAC1226PC` | cópia FC com dados; migrations do branch aplicadas; teste de DI |
| `IDX_SIAGRO_DEV_GAC1226PC_REAL` + `IDX_SIAGRO_COMMON_GAC1226PC_REAL` | cópia FC_REAL (volume real), migrada; `ForContractAsync`; chave de compra ligada |
| `IDX_SIAGRO_DEV_GAC1226PC_TESTS` | restaurado do PC já migrado e esvaziado: alvo da suíte da feature em SQL Server |
| `IDX_SIAGRO_DEV_GAC1226PC_CONV` | restaurado do REAL migrado + 2.171 linhas antigas sintéticas (conversão com volume) |
| `IDX_SIAGRO_DEV_GAC1226PCB` + `IDX_SIAGRO_COMMON_GAC1226PCB` | cópia usada pelo navegador (389 migrations, última `20261224180021_AddPurchaseFiscalCoverage`) |
| `STUB_SBO_GAC1226PCB` + `STUB_INVONE_GAC1226PCB` | SAP e InvOne de mentira (bancos) para o navegador |

**Backups (`.bak`) criados** em `C:\Program Files\Microsoft SQL Server\MSSQL15.MSSQLSERVER\MSSQL\Backup\`:
`IDX_SIAGRO_DEV_GAC1226FC_T19PC.bak`, `IDX_SIAGRO_COMMON_GAC1226FC_T19PC.bak`,
`IDX_SIAGRO_DEV_GAC1226FC_REAL_T19PC.bak`, `IDX_SIAGRO_COMMON_GAC1226FC_REAL_T19PC.bak`,
`IDX_SIAGRO_DEV_GAC1226PC_POSTMIG.bak`, `IDX_SIAGRO_DEV_GAC1226PC_REAL_POSTMIG.bak`, `STUB_SBO_GAC1226FC_T19PCB.bak`,
`STUB_INVONE_GAC1226FC_T19PCB.bak`.

**Como o app foi apontado para as cópias:** o `COMPANIES.ConnectionString` do banco Common de cada cópia foi trocado para
apontar o App da própria cópia; Web (`:50810`, `ASPNETCORE_ENVIRONMENT=Yokotobi-Development`, porque `Development` puro
não sobe em SAPB1 — ver §11), Gateway (`:50820`) e `ui5 serve` (`:50880`, proxy para o Gateway) subiram só com variáveis
de ambiente. SAP + TaxPlus de mentira: `fake_sap4.py` na porta `50850` (cópia ajustada do `fake_sap3.py`, com
`oPurchaseInvoices`, `PurchaseInvoices(n)/Cancel` e `/__fake/authorize18/<DocEntry>` para simular a autorização).
Usuários de teste (`e2eadm`, ADMIN; `e2enocov`, ADMIN sem `FISCAL_COVERAGE_MANAGE`) só na cópia Common e removidos no
fim. Filial 3 "Filial Pilar". Viewport 1366×768 (e 1920×1080 onde indicado).

**Ajustes nas MINHAS cópias do stub:** tabelas e colunas que o modelo do SAP exige e o stub não tinha (OPCH/PCH1/…,
`OCRD.GroupCode`, `OITM.InvntryUom` etc.), parceiros de teste (terceiro F024757, produtor F024773, mais F024839 na
reconferência). **Incidente meu:** criar `OUSR` vazia no stub fez o `SapUserSyncService` desativar usuários na subida da
Web; reativei os usuários e apaguei `OUSR`. O log tem `Invalid object name 'OUSR'` do job de usuários — é do ambiente,
não defeito do produto.

**Onde ficam o material e os prints:** pasta de rascunho `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\`
— **é temporária**; um reinício ou limpeza pode apagá-la. Harnesses de SQL Server em `p3-t19\` (`sqltests`, `diweb`,
`harness`, scripts `b-constraints.sql`, `f-generate.sql`, `f-noise.sql` e saídas `*.txt`); navegador em `p3-t19b\`
(`shots\*.png`, logs `web-sap.log`, `gateway-sap.log`, `fakes\requests.log`, `ui5.log`). Se algo for precisar ser guardado,
copiar antes. Nenhum desses arquivos está em repositório.

## 3. Passo 1 — suítes

Rodadas no backend `3fd0d269` e frontend `c393939` (antes das correções da §7; ver nota abaixo).

| Item | Resultado |
|---|---|
| `dotnet build SiagroB1.sln` | **0 erros**, 518 avisos |
| `SiagroB1.Application.Tests` | **12.532/12.532** |
| `SiagroB1.Fiscal.Tests` | **456/456** |
| `yarn ts-typecheck` | exit 0 |
| `yarn lint` | exit 0 |
| `yarn test` — unit | **1148/1149** |
| `yarn test` — OPA | **0/1** |
| `yarn test` — gate de cobertura global (50%) | falha: linhas 28,12% / funções 32,16% / ramos 24,97% / instruções 28,46% |

**Três itens não verdes, todos pré-existentes.** Rodei o mesmo `yarn test` na `main` (`a72c948`, worktree temporário já
removido): unit **1118/1119**, OPA **0/1**, gate falha (27,61% / 31,56% / 24,63% / 27,94%). Ou seja, iguais, e o branch
sobe um pouco a cobertura:

1. unit: `PaymentReleaseExportHelpers - linha do Excel ▶ cabeçalhos dos departamentos na ordem da lista` (falha nos dois);
2. OPA: `App Journey ▶ A aplicação inicia e renderiza a casca` — "Opa timeout after 15 seconds" (sem backend), nos dois;
3. gate de cobertura global abaixo de 50%, nos dois.

Notas: na `main` o `yarn test` estourou o tempo de espera duas vezes (o `ui5-test-runner` espera 5 s por padrão); rodei a
mesma linha com `--start-timeout 120000`. O runner não consegue matar o `ui5 serve` (`spawn wmic ENOENT`: o Windows 11 não
tem `wmic`); matei cada um pelo PID.

**Nota (corrigida na revisão final):** depois das correções da §7 (backend `5058cdf8`, frontend `3ca1330`) a suíte do
backend (`SiagroB1.Application.Tests`, 12.532) e os testes unitários do frontend (1.149/1.150) **foram** rodados de novo; o
que não se repetiu foi a passada no SQL Server real (§4). As correções vieram com testes próprios (o commit do frontend
inclui teste de `purchaseReverseDescription`; o do backend ajusta `PurchaseCoverageRulesTests`) e a reconferência no
navegador (§7).

## 4. Passo 2 — SQL Server real

Resultado geral: **nenhum FAIL de produto**. Itens do checklist:

| # | Item | Resultado |
|---|---|---|
| a | Migrations sobre cópia COM dados | **PASS** |
| 1 | CHECK | **PASS** |
| 2 | Índices únicos | **PASS** |
| 3 | Trava de "Vincular saldo" | **PASS** |
| 4 | Consultas sem exceção de tradução, contagens iguais ao InMemory | **PASS** (com 21 falhas de semeadura do harness, abaixo) |
| 5 | Cascata do plano e FK Restrict × guarda | **PASS** |
| — | Transações reais (rollback depois do SAP, numeração) | **PASS** |
| — | Conversão com volume | **PASS** (volume sintético) |
| — | Visão do contrato e DI | **PASS**, com 1 achado pré-existente fora da feature |

**a) Migrations.** `dotnet ef database update --connection` explícito nas cópias PC (22 s) e PC_REAL (23,7 s), código 0.
131 vínculos de venda antes e depois na PC (23 na PC_REAL), todos `Side=0`, mesma distribuição de tipo/situação/origem
(inclusive 9 vínculos Kind 4 sem linha). Depois: índice único de venda `([Status]<>2 AND [Origin]=0 AND [Side]=0)`; de
compra `([Side]=1 AND [Status]<>2 AND [Origin]=0)`; CHECK `CK_FISCAL_COVERAGE_LINKS_Side` confiável; plano → linha
CASCADE; índice único do plano (linha, contrato, romaneio); `PurchaseCoverageEnabled=0`, início NULL. Common: nada
pendente. Linhas antigas de compra (tabela antiga) em todos os bancos locais: **0**. *Down* **não testado** (sabidamente
falha).

**1) CHECK** (sondas em `BEGIN TRAN … ROLLBACK`, contagem continuou 131): vínculo de compra com contrato de venda → erro
547; vínculo de venda sem `DeliveryItemKey` → 547; ajuste contábil de venda (Kind 4 sem linha) aceito; compra sem
contrato → 547.

**2) Índices.** Único de compra: dois `System` vivos no mesmo trio (linha, contrato, romaneio) → 2601; mesmo trio
`Manual` aceito; `System` vivo + `System` estornado aceito; dois `System` vivos em linhas diferentes aceitos. Único de
venda: duplicado `System` vivo → 2601. **Estornar e recriar o mesmo trio num único `SaveChanges`** (com os interceptores
de produção): `System→Manual`, `Manual→Manual` e `System→System` gravaram sem colisão. Observação sem efeito hoje: no SQL
Server NULL conta como igual no índice, então dois `System` vivos "só contrato" (romaneio NULL) na mesma linha+contrato
dariam 2601; hoje só a conversão cria vínculo `System` de compra, sempre com romaneio, e o plano faz upsert pelo trio.
**A tabela antiga aceita duas linhas para a mesma linha de NF × romaneio? Não** (índice UNIQUE em
`PurchaseInvoiceItemKey, StorageTransactionKey`): a colisão que o ledger temia na conversão (correção de premissa
"System = 0, Manual = 1") não pode ocorrer.

**3) Trava** (`NfeNumberReservationService` real, `sp_getapplock`, contextos e conexões separados):
- A segura a trava, B no mesmo documento → recusa com `BusyMessage` ("Outra operação está em andamento neste documento.
  Tente novamente em instantes."); solta A, B de novo → recusa pelo teto ("O vínculo passa do saldo da NF…");
- 20 corridas simultâneas (linha de 30.000 kg, dois pedidos de 20.000 kg): sempre 1 vínculo vivo, teto nunca estourou;
- ramo de conflito (estorno com o firme alterado por outra conexão entre a leitura e a gravação) →
  `ConcurrencyConflictMessage`, vínculo continua `Active`.

**4) Consultas.** Suíte da feature recompilada contra SQL Server (filtro: `PurchaseCoverage.*`,
`PurchaseFiscalReconciliations.*`, `FiscalCoverageSideIsolationTests`, `PurchaseContractsGetAllocationsByContract*`,
`PurchaseFiscalReconciliationReportServiceTests`, `FinancialDocumentsFirmCoverageSyncTests`): **481 testes, 460
aprovados, 21 falhas — nenhuma de tradução de LINQ e nenhuma de produto** (todas passam no InMemory). As asserções do
InMemory passam no SQL, inclusive `PurchaseCoverageSummarySqlTranslationTests`, as duas variantes de SQL cru de
`PurchaseContractsGetAllocationsByContract`, o relatório de conciliação (chave ligada e desligada) e a visão do
contrato. As 21 falhas são do harness/semeadura: 9 × FK `FK_FISCAL_COVERAGE_LINKS_PURCHASE_CONTRACTS` (semeadura usa
contrato inexistente); 7 × índice `IX_FINANCIAL_DOCUMENTS_Code` (o `FakeDocNumberSequenceService` repete código entre
instâncias); 3 × índice único de compra (semeaduras gravam dois `System` vivos no mesmo trio, o que no produto é `Manual`);
1 × teste que usa dois bancos nomeados ao mesmo tempo; 1 × truncamento de string na semeadura; 1 ×
`Save_failure_after_sap_posting…` (IDENTITY de `USAGES` não reinicia; a prova que ele deixava foi feita no item E1
abaixo). **Concessão do harness:** as FKs *fora* da feature ficam `NOCHECK` nesse banco (as semeaduras InMemory não criam
cadastros); todas as FKs, CHECKs, índices e cascatas de `FISCAL_COVERAGE_LINKS`, `PURCHASE_COVERAGE_PLANS` e
`PURCHASE_FISCAL_RECONCILIATIONS` ficam ligadas e confiáveis.

**5) Cascata e FK.** Excluir a linha do produtor (serviço real, com guarda e interceptores) → planos 0 (cascata
funciona). Documento pendente só com vínculo **estornado**: `PurchaseInvoicesDeleteService` recusa com
`PurchaseCoverageDeleteGuard.DocumentMessage` antes do banco; sem a guarda (DELETE cru) o banco dá **547** em
`FK_FISCAL_COVERAGE_LINKS_PURCHASE_INVOICES_ITEMS_PurchaseInvoiceItemKey` — a guarda é o que evita o 547.

**Transações reais.**
- E1 rollback depois do SAP: confirmar em SAPB1 com o SAP falso efetivando a nota e a gravação chegando ao SQL e
  falhando → mensagem "A nota de entrada foi lançada no SAP, mas o Siagro não conseguiu gravar a confirmação…", 1
  rollback. Lido de outra conexão: vínculo `Pending`, **0 firmes**, documento `Pending`.
- E2 numeração (Dapper) dentro da transação: com `DocNumberSequenceService` real, 1 begin/1 commit, 173 ms, sem
  bloqueio; firme `FN000400` de R$ 1.500,00, vínculo `Active`. Num rollback o número consumido não volta (furo na
  série, não duplicidade).
- Contra-nota: o INSERT linha → vínculo no primeiro `SaveChanges` passa no SQL com a FK ligada.

**Conversão com volume** (não há linha antiga em nenhum banco local, então a cópia CONV ganhou 2.171 linhas
**sintéticas**, uma por alocação real tipo 8/confirmada/KG: 2.171 NFs, 325 contratos, 165 fornecedores, ~309,7 mil
toneladas; chave ligada por SQL; serviço chamado como o gancho chama, com numeração real, modo SAPB1, regra do produtor
nula = tudo "Self"):
- rodada limpa: 2.171 convertidas em 34,3 s (63,3 linhas/s), 0 avisos; segunda rodada: 0 convertidas, 0,1 s;
- rodada com ruído (240 linhas estragadas de propósito): 2.001 convertidas em 45,2 s (44,2 linhas/s), 1.931 firmes (um por
  vínculo ativo, valor igual ao do vínculo), 170 sem converter com avisos por motivo (50× "kg passariam do kg da linha";
  50× "romaneio não está alocado… e a linha não tem contrato"; 50× "o valor da linha (R$ 0) já está todo coberto"; 20×
  documento complemento de valor); resultado 1.931 `Active`, 20 `Pending`, 50 `Reversed`; segunda rodada idempotente (0
  convertidas, os mesmos 170 avisos, 1,2 s);
- custo medido: **~16–23 ms por linha antiga**, ~1 min para 2–3 mil linhas.

**Visão do contrato** (`ForContractAsync` na PC_REAL, chave ligada, comparado com SQL direto): contrato KG `00001770` (165
entregas): contratado e entregue 6.000.000 (= soma das 165 alocações), coberto 0, R$ 0,01/kg, 7,1 s na primeira chamada
(fria). Contrato JG `00000018`: 288.120, 73 ms, sem preço por kg nem R$ (o produto só tem fator para SC, não JG; a
quantidade fica na unidade do contrato — comportamento documentado no código).

**DI** (ambiente Development, `ValidateOnBuild` + `ValidateScopes`, hosts montados pelo `Program.cs` via
`WebApplicationFactory`): Web STANDALONE valida e resolve os 8 serviços novos e os 2 controllers
(`PurchaseCoverageSummariesController`, `PurchaseCoverageActionsController`); Reports em SAPB1 e STANDALONE valida.
Web SAPB1: `ValidateOnBuild` recusa `NfeEmailSendService` e `NfeEmailDispatchJob` (achado **pré-existente**, §11);
suprindo esse registro no harness, o resto valida e os 8 serviços + 2 controllers resolvem.

## 5. Passo 3 — navegador com SAP de mentira (SAPB1)

Dados: NFs de terceiro DE000022–DE000027 (F024757) e NF de produtor DE000028 (F024773) criadas pela API com chaves NF-e
válidas; contratos 00001161, 00003697 e 00001352. Resultado da **primeira rodada** (backend `3fd0d269`, frontend
`c393939`) e, onde houve correção, o da reconferência (§7).

| # | Item | Primeira rodada | Depois das correções |
|---|---|---|---|
| 1 | Chave sobre conciliação existente → conversão | **PASS** (ressalva de dado) | — |
| 2 | NF de terceiro: vincular, confirmar, distribuir, estornar | **PASS** com defeitos (D2 não é defeito; D3) | D3 reconferido **PASS** |
| 3 | Produtor rural: plano → contra-nota → `Active` | **PASS** | D3 reconferido na contra-nota |
| 4 | Estorno da confirmação e cancelamento no SAP | **PASS** (observação O3) | — |
| 5 | RE8: excluir alocação, trocar fornecedor, cancelar romaneio | **PARCIAL** | **PASS** |
| 6 | Conciliação, aba Entregas, quadro do contrato | **PASS** com defeito D1 | D1 reconferido **PASS** (N1 novo) |
| 7 | Chave desligada e STANDALONE | **PASS** (limite de dados no STANDALONE) | chave desligada reconferida na aba Entregas |

**Item 1.** Campos "Cobertura fiscal de compra" e "Início da cobertura de compra" presentes; desabilitados com a base
desligada. Ligar sem data é recusado na tela e no servidor ("Informe a data de início da cobertura fiscal de compra.").
Com data 01/12/2026: "Configuração salva." em 2,6 s; log "Conversão da conciliação: 3 linha(s) da conciliação antiga
convertida(s)."; 3 vínculos `Side=1`, `Origin=0` (System), `Active` (5001↔2250 43.220 kg R$ 86.440,00; 5003↔2254 6.340
kg R$ 12.680,00; 5002↔4233 32.250 kg R$ 64.500,00 no contrato 3697, o do romaneio); os firmes (FN000401–403) ficaram
ligados pela chave do vínculo (o de 5002↔4233 é firme novo); `PURCHASE_FISCAL_RECONCILIATIONS` intacta (3 linhas).
Desligar de novo é recusado ("…já existem vínculos de compra."). **Ressalva:** a linha antiga "romaneio em outro
contrato" **não se cria pela tela** (a conciliação antiga recusa); foi **semeada por SQL** (`CreatedBy='t19b-seed-sql'`)
e a conversão a tratou usando o contrato do romaneio, sem aviso.

**Item 2** (NF 5004, 40.000 kg a R$ 2,025). A seção mostra "Saldo da NF" e "Vínculos"; o diálogo abre com contrato,
romaneios e kg/R$ pré-preenchidos; kg→R$ proporcional (35.000 kg → R$ 70.875,00). Recusas locais ("O valor não
corresponde a 5.000 kg desta linha. Esperado: R$ 10.125,00."; "O kg passa do saldo da linha…") e do servidor ("O vínculo
passa do saldo da NF. Disponível: 4.000,000 kg e R$ 8.100,00.", dentro do diálogo, que continua aberto). Vínculo com
romaneio e vínculos só de contrato nascem `Pending`. Corrida do checklist da Tarefa 17 (marcar "Só o contrato" logo ao
abrir; abrir, fechar com Esc e reabrir "Distribuir") sem problema. Confirmar lançou no SAP falso e os vínculos viraram
`Active`; firme só para o vínculo **com romaneio** (os só de contrato não geram firme, por desenho). Distribuir um
vínculo só de contrato: o original `Reversed` ("Distribuído nas entregas"), o novo `Active` com `ReplacesLinkKey` e firme.
Estornar sem motivo recusa; com motivo, `Reversed` com o texto. Sem `FISCAL_COVERAGE_MANAGE`: vê a seção sem botões;
`PurchaseCoverageCreateLink` responde 403 ("Você não tem permissão para alterar a cobertura fiscal."); leitura 200.

**Item 3** (NF de produtor 6001). Aviso "NF de produtor sem contra-nota: a escolha fica como plano e vira vínculo ao gerar
a contra-nota."; botão "Planejar cobertura"; planos de 30.000 kg em 1621 e 7.330 kg só de contrato. "Gerar contra-nota"
criou DE000029: 2 vínculos `Pending` na contra-nota, planos apagados. "Emitir NF-e" sem retenção recusa; com FUN1 envia
ao SAP falso ("Aguardando autorização"). Autorização simulada + "Atualizar situação": vínculos `Active`; firme FN000406
(R$ 59.250,00) com `PurchaseInvoiceKey` = **NF do produtor** (não a contra-nota). A NF do produtor mostra "A cobertura
desta NF fica na contra-nota DE000029." e o link "Abrir contra-nota".

**Item 4.** Estornar a confirmação de DE000027: pergunta cita o cancelamento da nota 100106 no SAP; vínculos `Reversed`
("Confirmação estornada"), firme FN000407 cancelado. Cancelar a nota 30103 no SAP falso e "Sincronizar agora": log "Nota
de entrada 30103 cancelada no SAP…"; vínculo convertido `Reversed`, firme FN000401 cancelado. (O3: o motivo gravado é o
mesmo do estorno manual — "Confirmação estornada" — e perde a informação de que veio do SAP.)

**Item 5.**
- Cancelar o romaneio 00004315 com vínculos vivos: recusado com a mensagem da RE8; depois de estornar, a RE8 deixa passar e
  quem recusa é a trava pré-existente (em inglês, O5). "Estornar" o romaneio 00004233 (vínculo convertido vivo): recusado
  com a mensagem da RE8.
- **Excluir alocação e trocar fornecedor: NÃO FEITOS na primeira rodada** (os romaneios com NF eram pernas de Expedição de
  Grãos e travas antigas respondem antes). **Feitos na reconferência (PASS):** excluir alocação — "Estornar Entrega" do
  romaneio 00002145 com vínculo da NF 7002 → recusado ("…Estorne o vínculo de cobertura antes de continuar."); depois de
  estornar o vínculo, passou e a alocação sumiu. Trocar fornecedor (`PurchaseTransactionsChangeSupplier`, parcial de
  10.000 kg do 00002204) → recusado com a mesma mensagem; depois do estorno, passou (200, devolução 00002217, romaneio
  novo 00002236). Massa: dois romaneios de compra criados pela API do app, fornecedor F024839 cadastrado no stub.

**Item 6.** Gravar 5005-1 ↔ 4315 (sugestão de 10.000 kg): vínculo `Pending`, `Origin=Manual`. Regravar com 8.000 kg: o
anterior `Reversed` ("Removido na conciliação"), o novo com `ReplacesLinkKey`; a tabela antiga não ganhou linha. Diálogo
"NFs vinculadas": colunas R$, Situação e Contrato; "Estornar" por linha (recusa sem motivo; "Vínculo estornado." com
motivo). Aba Entregas do contrato 00003697: painel "Cobertura fiscal" (Contratado, Entregue, Coberto por NF, Pendente,
Saldo, em kg e R$), lista "NFs do contrato", coluna "NFs de cobertura" com popover por romaneio. **Painel sem R$:** não
feito na primeira rodada; feito na reconferência (**PASS**): com `StandardPrice` do contrato 00004438 posto a 0 por SQL
(depois restaurado a 2,10), o painel mostra só kg e a nota "Contrato sem preço em R$: saldo só em kg."

**Item 7.**
- Chave desligada (SAPB1), feito antes do item 1: Documento de Entrada sem a seção "Cobertura fiscal" e sem chamada
  `PurchaseCoverageForInvoice` (só `FiscalCoverageOptions()`); conciliação com as colunas antigas e "Desvincular"
  funcionando; aba Entregas sem painel e sem a coluna "NFs de cobertura"; nenhuma função `PurchaseCoverage*` na rede.
  Reconferida depois da correção D1 (aba igual à `main`: sem vão e sem chevron).
- STANDALONE (Web/Gateway reiniciados com `Erp=STANDALONE`, mesma cópia): Documento de Entrada sem a seção; contrato sem
  painel nem coluna; a rede só chamou `FiscalCoverageOptions()` (`Enabled:false`); leituras diretas respondem
  `Enabled:false` e listas vazias. **Limites:** a tela da conciliação não pôde ser filtrada (o value help de fornecedor
  não acha F024757, que só existe no stub do SAP); a home mostrou "Não foi possível carregar o painel. Tente atualizar."
  — atribuído ao banco ser de uma empresa SAPB1, **não investigado**.

## 6. Passo 4 — conferência na `SBO_YOKOTOBI_YJ_TST`: NÃO FEITA

Exige autorização do usuário **pedida na hora**; ela ainda não foi pedida. Nenhum acesso a SAP real, ao servidor da
Yokotobi ou a VPN foi feito. Fica registrada como não feita.

## 7. Defeitos encontrados na verificação e o que foi feito

| # | Gravidade | Situação |
|---|---|---|
| D1 | alta | corrigido (frontend `3ca1330`) e reconferido |
| D2 | — | **não é defeito** (regra do desenho) |
| D3 | média/baixa | corrigido (frontend `3ca1330`) e reconferido |
| D4 | baixa | corrigido (backend `5058cdf8`) e reconferido |
| O2 | observação | corrigido (frontend `3ca1330`) e reconferido |
| N1 | baixa | **aberto**, achado na reconferência |

- **D1 — aba Entregas do contrato de compra quebrava o layout com a cobertura ligada.** O painel e a tabela de entregas
  eram blocos da mesma subseção do ObjectPage, que distribui blocos em colunas: a tabela ficava num trecho estreito sobre
  a lista de NFs (1366 e 1920). Correção: cada um passou a ter a própria subseção; a do painel fica oculta com a chave
  desligada. Reconferido em 1366×768 e 1920×1080 (painel e lista no topo em largura total, tabela abaixo em largura
  total; popover funciona) e com a chave desligada (igual à `main`). As colunas da tabela ainda truncam em 1366 ("Yo…"),
  como já acontecia com a chave desligada.
- **D2 — vincular/distribuir aceita cobrir um romaneio além do entregue: NÃO é defeito.** O desenho (linha 279) diz "sem
  teto pelo peso do romaneio (como hoje): a sobra ou falta aparece no saldo". Exemplo observado: o romaneio 4315 tinha
  31.700 kg entregues e acabou com 39.000 kg e depois 47.000 kg de NF; os firmes FN000404 + FN000405 somam R$ 78.975,00
  contra R$ 64.192,50 do entregue; o painel do contrato mostra "Saldo −7.300 kg / −13.976,25" e o diálogo "Distribuir"
  mostra "kg saldo −3.300". O limite que existe é o **da linha da NF** (teto em kg e R$), não o do romaneio. **O mantenedor
  deve saber:** nasce título firme (a pagar) por vínculo, então o a pagar pode passar do valor do que foi entregue. Se a
  regra mudar, é decisão de produto (hoje a única proteção é o saldo negativo visível). Relacionado (O1): o cabeçalho do
  diálogo da conciliação mostra "Parcial" quando o fiscal passa do físico (só existem as situações Sem NF / Parcial /
  Conciliado, pré-existentes).
- **D3 — a seção "Cobertura fiscal" do Documento de Entrada não relia depois de Confirmar / Estornar / Cancelar / Emitir.**
  A tela mostrava "Pendente" e botões velhos até recarregar (o banco já estava `Active`/`Reversed`). Correção: a releitura
  do documento (`requestRefreshQuietly`, usada por todas as ações, inclusive nas falhas) passou a reler a seção também.
  Reconferido sem recarregar: confirmar (vínculos viram Ativo), estorno recusado pelo SAP (seção continua Ativo),
  "Atualizar situação", estorno aceito (vínculos estornados e botões voltam), emitir NF-e na contra-nota (continua
  Pendente, coerente) e "Atualizar situação" após autorização (vira Ativo, botões de DANFE/XML/Cancelar/Devolver); 1 GET
  por ação; parado por 15 s, 0 GETs (não há laço).
- **D4 — texto da RE8 dizia "antes de trocar" em qualquer operação.** Corrigido para "antes de continuar" (fonte única
  `SwapRefusal`). Reconferido ao cancelar o romaneio 00004233.
- **O2 — estorno de vínculo só de contrato dizia "romaneio -".** Agora "sem romaneio" ("Contrato 00004438, sem romaneio:
  10.000 kg e R$ 21.000,00."). Reconferido.
- **N1 — aberto (novo).** Com a chave ligada, a âncora "ENTREGAS" da barra de seções ganha um chevron cujo menu abre com
  **duas entradas em branco**, porque a seção agora tem duas subseções sem título (`Detail.view.xml` do contrato, linhas
  ~321–332). Sugestão do verificador: uma subseção só com um VBox (painel + alocações), ou dar título às subseções. Não
  corrigido; o efeito é só visual.

Outras observações da verificação, **não corrigidas**: O3 (cancelamento no SAP grava o motivo "Confirmação estornada"); O4
(espaço antes da interrogação em "Gerar contra-nota ?" etc., padrão de telas antigas); O5 (trava antiga de cancelamento
de romaneio em inglês); O6 (NFs só de contrato não aparecem no popover por entrega, coerente); O7 (um "Uncaught (in
promise)" do controller antigo de romaneios ao estornar um romaneio recusado); O8 (nenhum 5xx da aplicação; os 400 são
recusas esperadas); O9 (tempos: confirmar com SAP falso 2–3 s, contra-nota 2,2 s, salvar a Integração SAP com conversão
2,6 s); O10 (em 1366×768 a tabela "Saldo da NF" corta a última coluna "R$ disponível" e pede rolagem horizontal).

## 8. O que NÃO foi verificado

- A conferência na `SBO_YOKOTOBI_YJ_TST` (Passo 4) e qualquer coisa contra SAP, TaxPlus ou SEFAZ reais: só stubs.
- A conversão sobre linhas antigas **reais**: não existem linhas da conciliação antiga em nenhum banco local; o volume
  medido é sintético (derivado das alocações reais). O volume em produção (Yokotobi) é desconhecido.
- O ramo "NF de produtor → contra-nota/plano" **da conversão** em volume: depende da regra do SAP
  (`SapRuralProducerNoteRule`, consulta ao SAP), proibida aqui; com a regra nula tudo vira "Self". Está coberto pelos
  testes de conversão em SQL Server (4 testes de produtor).
- O *Down* das migrations (sabidamente falha).
- Hosts no ar por HTTP no Passo 2 (DI validada por `WebApplicationFactory`); o navegador (Passo 3) usou Web/Gateway
  reais, em `Yokotobi-Development`.
- Linha antiga "romaneio em outro contrato" criada pela tela (não é criável; foi semeada por SQL) e romaneio dividido em
  dois contratos (não existe na base).
- STANDALONE: tela de conciliação filtrada e home com erro (não investigada); o resto só confere a ausência de recursos
  novos.
- Passada no SQL Server real **depois** das correções da §7 (as suítes do backend, 12.532, e os testes unitários do
  frontend, 1.149/1.150, foram rodados de novo depois delas).
- Ramo de ativação da confirmação com firme composto/baixado em contrato diferente do vínculo convertido (ver §10).
- Visual de 1366×768 com a chave desligada além da aba Entregas,.
- Excluir/ alterar contrato com NF vinculada pela tela (a guarda de contrato foi provada só por teste de serviço).
- Busca de `Remove`/`ExecuteDelete` de `PurchaseContract`/`PurchaseInvoice` fora de `Services/PurchaseInvoices`
  (controllers OData, importação): não feita (fica para a revisão final).

## 9. Decisões tomadas durante a execução que o usuário precisa conhecer

**Para confirmar (textos fora do plano).** Duas mensagens da conciliação não estavam no plano e precisam da sua
confirmação: "O romaneio {código} não está alocado em nenhum contrato." e "Não há saldo em R$ na linha da NF … Corrija os
vínculos da linha pelo Documento de Entrada." Efeito: **uma linha de NF com valor ZERO (bonificação, preço 0) não pode ser
vinculada pela conciliação** com a chave ligada (nem um vínculo minúsculo cujo R$ arredonda a 0,00); o caminho é o
Documento de Entrada.

**Conversão da conciliação antiga.**
- Roda **dentro da gravação** da tela de Integração SAP (ao ligar a chave), não em segundo plano. Medido em volume
  sintético: 44–63 linhas/s (~16–23 ms por linha; 2.171 linhas em 34–45 s; ~1 min para 2–3 mil linhas). **Decisão em
  aberto (sua):** isso é aceitável ou vira tarefa em segundo plano? Depende de quantas linhas a Yokotobi tem na
  conciliação de compras em produção (desconhecido). A causa é o N+1 (9–11 consultas por linha + trava por documento),
  deliberadamente não otimizado.
- Idempotente: segunda rodada não converte nada e repete os avisos das linhas que não converteu.
- Não há rodada automática: só roda ao gravar a tela com a chave ligada; falha de linha vai para o log (e para os avisos).
- **O que fica sem converter e por quê:** linha que passaria do kg da linha da NF; romaneio sem alocação e linha sem
  contrato; linha cujo valor já está todo coberto; documento que é complemento de valor (não se concilia com romaneio).
  Documento pendente converte para `Pending`; documento cancelado converte como estornado.
- Romaneio alocado em outro contrato que o da linha: o vínculo vai para o **contrato do romaneio** (o 5002↔4233 do item 1).
- **O firme a pagar acompanha o contrato do vínculo:** ao converter/ativar, um firme solto é movido para o contrato do
  vínculo (com registro no change-log); firme **composto ou baixado recusa**. Vale para todos os chamadores. A conversão
  cria firme novo quando não havia.
- Contrato em **JG** (ou unidade sem fator): sem fator de conversão, a quantidade e as colunas "kg" ficam na unidade do
  contrato e não há R$ (contrato PAF, em USD ou unidade sem fator mostra o saldo só em kg).
- Decisão de conversão de unidade das alocações: mantida pelo fator da unidade do contrato (o volume da alocação já está
  na unidade do contrato; no dado real há 2.175 alocações KG×KG e 3 JG×JG, nenhuma com unidade diferente). Custo se
  errado: saldo escalado pelo fator num contrato cuja unidade difere da do romaneio (não existe no dado real).

**Valores e origem dos vínculos.**
- Valor calculado pelo sistema usa a regra proporcional existente (`FiscalCoverageRules.ProportionalAmount`, arredonda
  meio-centavo para cima; o último vínculo leva o resto). O arredondamento "para o par" do plano fica só para valor
  digitado. Custo se errado: 1 centavo em meio-centavo.
- Vínculo criado pela tela de conciliação e pela distribuição nasce `Origin = Manual`; `System` só para a conversão
  (evita colisão no índice único ao estornar e recriar no mesmo `SaveChanges`).
- Não existe teto pelo peso do romaneio (D2, §7).

**Conciliação com a chave ligada.**
- Gravar a conciliação exige vínculo vivo de cobertura; a lista mostra pendentes próprios e esconde NF-e morta; um
  romaneio alocado em mais de um contrato e uma linha sem contrato **recusam** (vincula-se pelo Documento de Entrada).
- **Estornar um vínculo com romaneio limpa a marca "conciliado"** (`FiscalReconciledAt/By`) do romaneio, como já faz a
  chave desligada; sem isso o romaneio ficaria "Conciliado" com kg descoberto. Custo: o usuário remarca.
- Editar só o valor de uma linha-base com vínculo de romaneio e sem fator kg passa a **recusar** (antes deixava o firme
  desatualizado em silêncio); o texto reaproveita o da regra R3 e não descreve bem o ato.
- Contra-nota cancelada: os vínculos estornam e o plano não volta; vincula-se de novo na contra-nota nova.
- O firme do vínculo da contra-nota aponta o documento do produtor (número e chave dele), não a contra-nota.

**Travas (RE8).** Recusam trocar fornecedor, cancelar/estornar romaneio, excluir alocação, excluir documento/linha/contrato
e sincronizar descarga com vínculo vivo; valem também para devolução (tipo 9) e quebra de descarga (tipo 16), **inclusive ao
reabrir a Conferência de Entregas** (exige estornar o vínculo antes, mesmo para romaneio com vínculo e sem alocação); só olha
o contrato da alocação removida. Não há guarda de exclusão de romaneio de pesagem (nenhum serviço exclui romaneio; só
`TechnicalLoss` em lote, não vinculável). Não foi guardado `PurchaseContractsReturnReleaseAllocationSync:181`
(tipos nunca vinculáveis).

**Outras.** A chave de compra **não desliga** depois do primeiro vínculo de compra (e, com ela ligada, a cobertura de
venda também não desliga). Ao ligar, é obrigatória a data de início. Desligar a cobertura base na tela desliga a de compra
(mantém a data). A seção "Cobertura fiscal" aparece só no **detalhe** do Documento de Entrada; na criação (pelo XML) é a
A2. Removi o parâmetro `firmSync` de `FiscalCoverageReverseLinkService` que o plano pedia (o `CancelLooseFirms` já cancela o
firme; parâmetro morto). Cada serviço novo é registrado em `ServiceCollectionExtensions.cs` na tarefa que o cria.
**Corrigidas no código durante a execução:** `OptionsAsync.PurchaseEnabled` não depende da data da venda (`4f47503a`) e
`CanManage` com só a compra ligada (`3fd0d269`) — as duas eram falhas de permissão/opção da chave.

## 10. Pendências menores anotadas para a revisão final

**Estrutura/testes.** `Assert.Equivalent` tolerante nos índices simples; default de `PurchaseCoverageEnabled` pouco
provado; testes de sweep/resumo que não provam o filtro de lado em InMemory (provados em SQL Server na T19);
`AuthorizeReverseAsync` e `DeleteGuard` sem `Side`; falta teste de "linha intacta após recusa" nas configurações;
`OwnershipTransfersCancelService` sem teste de cascata; RED do teste do applier da contra-nota não reobservado; série
fixa "-1" em dois testes; wrapper `IsChangeReturn` talvez sobrando; indentação.

**Cobertura e vínculos.** Distribuição pode sair com parte de R$ 0,00 em valor absurdo (5 kg / R$ 0,01 em duas partes);
kg das partes é reescalado quando a sobra ≤ 0,001 é absorvida (6.000 → 6.000,001), sem teste; mensagem "sem saldo em R$"
quando acabou o kg; `EnsureWithinLine` final redundante; documento com NF-e morta recebe vínculo `Pending` por chamada
direta; `Linked` não conta planos (relatório "NF livre" superestima em produtor sem contra-nota); lista esconde NF de
produtor com contra-nota "por dado" enquanto o resolver devolve Self se `StaysInSiagro` falso; split após clamp pode dar
parte R$ 0,00.

**Firme e conversão.** `EnqueueCoverageSyncAsync` só é idempotente após o `SaveChanges` (chamar uma vez por vínculo por
gravação); `PurchaseContractKey ?? throw NotFoundException` é invariante; devolução contra a linha da própria contra-nota
não tratada; firme composto pode barrar a **confirmação** da NF quando vínculo convertido `Pending` está em contrato
diferente do firme (a conversão não avisa); com a chave ligada `FinancialDocumentsFirmUnwind` sai cedo, então firme de
linha antiga **não convertida** não seria cancelado; linha não convertida por firme composto mantém o firme antigo;
`LockAsync` com erro que não é `DefaultException` aborta a rodada (o gancho loga); resolvedor roda 2× por linha; números
de documento perdidos em lote que falha; gancho sem `CancellationToken`; após rollback do SAP o vínculo rastreado fica
`Active` em memória (igual a `InvoiceStatus` hoje); `CreatedAt = DateTime.Now` (conferir convenção).

**Serviços e DI.** `reservation`/`configuration` opcionais no ctor de `PurchaseInvoicesCounterNoteCreateService`
(reservation nula com a chave ligada pula a trava em silêncio; só instância montada à mão); `PurchaseContractsGetAllocationsByContractService`
ganhou `AppDbContext?` opcional; queries síncronas no `SavingChangesAsync` e uma leitura de settings por save relevante
em SAPB1; guarda de troca consulta `FISCAL_COVERAGE_LINKS` também em STANDALONE; `GroupBy(l => 1)` dos tetos
(conferido em SQL Server, passa); `Deliveries` O(n·m) em memória e `Contains` com listas grandes; `ForContract` inclui
entregas de romaneio cancelado; texto da recusa "sem fator" não descreve bem o ato; variante SQL cru frágil (type
initializer); Task faltada/cancelada fica em cache no `_coverage`; filtro/projeção duplicados numa query.

**Frontend.** Recusa de distribuição acima de total+0,0005 (backend aceita até +0,001); linha de 0,0004 kg entra no
payload (backend recusa); entrega duplicada não validada no front; `nullableText` alias; `purchaseContractBoard(null)`
lança; texto da contra-nota com número vazio; texto do estorno fala em "reabrir a pendência da entrega" e a recusa do
estorno sai em `MessageBox`; `runCoverageAction` e formatador quem/quando duplicados do controller da venda;
`LatestRequest.isBusy` sem uso; `try/finally` depende de `sendJson` nunca rejeitar; lista de NFs do contrato mostra
`TaxDocument` (DTO sem chave de acesso) e só vínculos vivos (estornados não aparecem no contrato); painel do contrato só
relê em `route match`; modo misto (linhas com e sem `Amount`) cai no "Remover" antigo por linha; N1 e O10 (§7).

## 11. Para o deploy

- **Duas migrations novas do App**, além das anteriores deste ticket (cobertura de venda e ajustes fiscais; conferir pelo
  `git log --grep '^DB:'` o que já foi implantado): **`AddFiscalCoverageSide`** (coluna `Side`, chaves de venda
  anuláveis, índices únicos por lado, CHECK) e **`AddPurchaseFiscalCoverage`** (colunas de compra nos vínculos, tabela
  `PURCHASE_COVERAGE_PLANS`, campos `PurchaseCoverageEnabled` e data de início nas configurações). O Web **recusa subir**
  com migration pendente: aplicar antes de subir. A migration roda sobre os vínculos de venda existentes sem alterá-los
  (testado: 131 e 23 vínculos iguais antes e depois). *Down* não testado. Banco Common: nada novo.
- **A chave "Cobertura fiscal de compra" nasce desligada.** Ligar exige data de início e **converte a conciliação fiscal
  de compras antiga** (dentro da gravação da tela; ver §9 sobre o tempo) — a tabela antiga fica intacta. Depois do
  primeiro vínculo de compra a chave não desliga mais. Recomenda-se medir quantas linhas a conciliação tem em produção
  antes de ligar.
- Em produção a conferência em `SBO_YOKOTOBI_YJ_TST` (Passo 4) ainda não foi feita.
- **Achado pré-existente, fora desta feature (SAPB1):** em ambiente `Development` com `ValidateOnBuild`, o contêiner de DI
  recusa `NfeEmailSendService` e `NfeEmailDispatchJob`: falta `INfeEmailRecipientResolver`, registrado só em
  `AddStandAloneServices` (`SiagroB1.Web/Extensions/ServiceCollectionExtensions.cs:138`). Igual na `main`. Só aparece com
  `ValidateOnBuild` (por isso a verificação usou `Yokotobi-Development`) ou ao resolver o envio de e-mail em SAPB1; vale
  checar se o e-mail automático da NF-e funciona em produção SAPB1.
- Bancos `*_GAC1226PC*`, `*_GAC1226PCB` e os `.bak` listados na §2 podem ser apagados quando o mantenedor mandar.

## 12. Pontos para o usuário conferir

1. **A chave de compra não desliga depois do primeiro vínculo de compra** (e, com ela ligada, a cobertura de venda
   também não desliga). *Observado:* a tela recusa desligar após a conversão ("A cobertura fiscal de compra não pode ser
   desligada: já existem vínculos de compra.").
2. **O firme do vínculo na contranota aponta o documento do produtor** (número e chave dele), não a contranota.
   *Observado:* FN000406 com `PurchaseInvoiceKey` da NF do produtor (6001-1, F024773).
3. **RE8 recusa também devolução (9) e quebra de descarga (16), inclusive ao reabrir a Conferência de Entregas; e só olha o
   contrato da alocação removida.** *Observado:* só cancelar/estornar romaneio, excluir alocação e trocar fornecedor
   foram exercitados no navegador (todos recusam com a mensagem e passam depois do estorno); devolução, quebra de
   descarga e reabrir a Conferência foram cobertos só por testes.
4. **Contranota cancelada: os vínculos estornam e o plano não volta; vincula-se de novo na contranota nova.** *Observado:*
   nada no navegador (cancelamento da contra-nota); só testes.
5. **Contrato PAF, em USD ou com unidade sem fator mostra o saldo só em kg.** *Observado:* contrato JG sem fator mostra o
   número em JG nas colunas "kg" e sem R$ (SQL Server); contrato sem preço mostra só kg com a nota "Contrato sem preço em
   R$: saldo só em kg." (navegador). PAF e USD não foram vistos.
6. **A conversão só roda ao gravar a tela de Integração SAP com a chave ligada (não há rodada automática); falha vai para o
   log.** *Observado:* convertidas 3 linhas ao salvar (2,6 s); com volume sintético 34–45 s para 2.171 linhas (decisão em
   aberto na §9).
7. **Na conciliação com a chave ligada, romaneio alocado em mais de um contrato e linha sem contrato recusa: vincula-se pelo
   Documento de Entrada.** *Observado:* não exercitado pela tela (não há romaneio dividido na base); coberto por testes.
8. **A seção "Cobertura fiscal" aparece só no detalhe do Documento de Entrada, não na criação** (a criação pelo XML é da
   A2). *Observado:* conferido no detalhe; D3 (releitura) foi corrigido.

## Correções da revisão final

Depois da revisão final do branch inteiro (backend `096e5a01`), numa onda só, com teste que reproduzia cada achado antes da
correção:

- **I1 — plano vira vínculo sem revalidação.** "Gerar contra-nota" passa cada plano pelas regras do vínculo
  (`PurchaseCoverageLinkRules.EnsureAsync`) contra a linha da contra-nota que o recebe, somando os planos já transferidos
  na mesma criação; plano que não cabe recusa a criação com "Plano de cobertura da linha {n}: " + a recusa da regra, sem
  gravar nada. Reproduzido antes: plano de 500 kg numa linha editada para 400 kg virava vínculo de 500 kg e o firme saía
  R$ 62.500,00 sobre uma linha de R$ 50.000,00 (125%). O interceptor conta os planos no teto de kg da linha do produtor;
  NF do produtor cancelada (chave ligada) apaga os planos dela; o "vinculado" da lista de NFs da conciliação e da linha
  "NF livre" do relatório soma os planos.
- **I2 — conversão reconvertia linha antiga cujo plano sumiu.** `PURCHASE_FISCAL_RECONCILIATIONS.ConvertedAt` (migration
  **`AddPurchaseReconciliationConvertedAt`**, só a coluna, anulável) é gravado no mesmo SaveChanges do vínculo/plano;
  candidata = `ConvertedAt` nulo (o anti-join pela chave ficou como segunda trava). Corrigido o comentário errado sobre o
  índice único (`System = 0` está nele).
- **I3 (parcial, por decisão) — conciliação antiga órfã.** Com a chave ligada, excluir linha ou documento (serviços de
  exclusão e edição do Documento de Entrada) leva junto as linhas antigas já convertidas e recusa, se houver alguma não
  convertida, com "Esta NF tem conciliação antiga ainda não convertida para a cobertura fiscal. Grave a Integração SAP
  para converter e tente de novo." A conversão termina com uma linha de resumo do que ficou sem converter, por motivo.
  Fica em aberto (dono do projeto): o firme das linhas antigas não convertidas e qualquer tela para o resultado da conversão.
- **I4 — estorno manual não limpava "conciliado".** Estornar vínculo de compra com romaneio pela NF ou pelo contrato limpa
  `FiscalReconciledAt/By`, pelo mesmo helper (`PurchaseReconciledStamp`) usado pela conciliação e pelo interceptor.
- **Dependências opcionais falham alto em SAPB1/chave ligada** (`InvalidOperationException`): trava de emissão na criação da
  contra-nota, conversão no `SapIntegrationSettingsService`, regra do produtor no `PurchaseCoverageCarrierResolver`,
  `AppDbContext` na aba Entregas. O `PurchaseCoverageActionsController` já deixava a `InvalidOperationException` virar 500.

- **Ajuste do I1 após a re-revisão.** Validar o plano com todas as regras do vínculo na transferência recusava planos
  válidos: a conversão precifica cada plano pela linha inteira (6 × 1.000 kg numa linha de 6.000 kg / R$ 20.000,00 dá
  R$ 3.333,33 cada) e a proporção pelo saldo esperava R$ 3.333,35 no último (0,02 fora), travando a contra-nota inteira;
  e contrato encerrado depois da entrega também travava. Na transferência o plano agora revalida só o que pode ter mudado
  por baixo dele: teto de kg e de R$ da linha que recebe (R$ com folga de 0,01), contrato existente, produto, romaneio
  (cancelado, alocação no contrato do plano). Proporção e aprovação do contrato não. Os seis vínculos do exemplo somam
  **R$ 19.999,98**, não R$ 20.000,00 (arredondamento da conversão, não alterado). A recusa de reduzir a quantidade abaixo
  do coberto passou a dizer "vínculos ou planos de cobertura".

Estas correções foram verificadas **só pela suíte InMemory** (`SiagroB1.Application.Tests`) e pelo build: **não** passaram
pelo SQL Server real nem pelo navegador. No SQL Server falta conferir: a migration nova, as consultas novas (lista no
relatório da onda, `final-fix-be-report.md`) e a exclusão com linha antiga (FK Restrict) de ponta a ponta.
