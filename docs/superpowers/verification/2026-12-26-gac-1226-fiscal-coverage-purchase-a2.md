# Verificação — GAC-1226 cobertura fiscal de compra, plano A2

Data: 26/12/2026. Branch `feature/gac-1226-purchase-inbox`. Este documento é o registro da Tarefa 12 do plano A2 (cópia das
NF-e recebidas do add-on fiscal, caixa "NF-e recebidas" e "Dar entrada").

| Passo | O que é | Estado |
|---|---|---|
| 12a | SQL Server local, com add-on e SAP de mentira | **feito** (este documento) |
| 12b | Add-on real, só leitura | **feito em parte** (§5): só as empresas de teste |
| 12c | Navegador, com add-on e SAP de mentira | **feito** (§6): 11 PASS, 1 FAIL |
| 12d | Só com autorização do mantenedor | **não executado** (sem autorização) |

## 1. Escopo e estado

O 12a verifica o que os testes em EF InMemory não alcançam: migrations sobre dados, SQL cru do add-on, tradução de LINQ,
índices, travas, transações e concorrência. Backend verificado: `8df87021`. Nenhum código de produção foi alterado; os
defeitos estão relatados na §7, sem correção.

**Resultado: 113 PASS e 3 FAIL.** Os três FAIL são os defeitos 1, 2 e 5 da §7. Nenhum deles perde ou duplica nota no uso
normal; o defeito 1 só aparece se a migration for desfeita.

## 2. Ambiente

Tudo em `localhost` (SQL Server 2019 Developer, autenticação do Windows). A configuração foi por variáveis de ambiente, com
um lançador que aborta se algum destino não for local. TaxPlus e Service Layer apontavam para uma porta local sem nada
escutando. Nenhum acesso ao add-on real, ao SAP real, à VPN ou à produção. Nenhuma escrita em `IDX_SIAGRO_DEV`,
`IDX_SIAGRO_COMMON` ou nos bancos `*_GAC1226PCB`; destes últimos só saíram backups `COPY_ONLY`.

**Bancos criados** (apagar só quando o mantenedor mandar):

| Banco | Uso |
|---|---|
| `IDX_SIAGRO_DEV_GAC1226A2`, `IDX_SIAGRO_COMMON_GAC1226A2` | cópias dos `*_GAC1226PCB`, migradas; todas as verificações |
| `IDX_SIAGRO_DEV_TESTS_GAC1226A2` | cópia da anterior: `Down` das migrations do App e testes do projeto (esvaziada por eles) |
| `SAP_FAKE_GAC1226A2` | SAP de mentira: 25.553 OPCH, 25.549 PCH1, 207 parceiros |
| `ADDON_FAKE_GAC1226A2` | add-on de mentira com volume |
| `ADDON_EMPTY_GAC1226A2` | add-on para os casos de borda |

**Backups** em `C:\Program Files\Microsoft SQL Server\MSSQL15.MSSQLSERVER\MSSQL\Backup\`:
`IDX_SIAGRO_DEV_GAC1226PCB_T12A2.bak`, `IDX_SIAGRO_COMMON_GAC1226PCB_T12A2.bak`, `STUB_SBO_GAC1226PCB_T12A2.bak`,
`IDX_SIAGRO_DEV_GAC1226A2_TESTS.bak`.

**Material** (pasta temporária, fora do repositório):
`C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\a2-verify\`. Os scripts estão na raiz, o programa em
`harness\` e as saídas em `out\`. O programa usa os serviços reais, pela injeção de dependência da Web, e a API por HTTP em
memória com sessão de um usuário ADMIN.

**Add-on de mentira:** só a PK clusterizada em cada tabela.

- 60.000 documentos (17.967 páginas), Ids de 120.002 a 474.036, com buracos de 60.000 e 25.000.
- 3.769 `DateAdd` nulos, 3.000 deles seguidos.
- 74.633 eventos (Ids de 240.000.003 a 249.494.826, com um buraco de 2 milhões) e 99.626 linhas de histórico.
- Empresas: 101 e 102 com filial; 103 sem filial; 104 de outro banco SAP; 105 só com XML corrompido.
- Pares resumo + completo da mesma chave, chaves inválidas e nulas, canceladas, rascunhos e lançadas.

## 3. Suítes

A suíte InMemory não foi rodada de novo no 12a (último registro: 12.817 verdes, na Tarefa 9). O que foi rodado são as
classes da feature contra SQL Server; ver §4.8.

## 4. Passo 12a — SQL Server real

| # | Item | PASS | FAIL |
|---|---|---|---|
| 1 | Migrations sobre cópia com dados | 6 | 1 |
| 2 | Add-on de mentira | preparação, sem contagem | |
| 3 | Leitura do add-on (`SapAddonReceivedDocumentSource`) | 34 | 1 |
| 4 | Cópia (`SapReceivedDocumentSyncService`) | 15 | 1 |
| 5 | Consultas, API, prévia e leitor do SAP | 34 | 0 |
| 6 | Adoção, ciclo de vida e concorrência | 22 | 0 |
| 7 | Pendências do diário | 2 | 0 |

### 4.1 Migrations

Antes de migrar, a cópia recebeu 20.000 linhas da SEFAZ em `RECEIVED_DFES`. Comando: `dotnet ef database update` com
`--connection` explícito para a cópia.

| Verificação | Observado | |
|---|---|---|
| `AddSapReceivedDocuments` e `AddSapAddonCompanies` | exit 0, 9,0 s com a subida do EF | PASS |
| Dados preservados | 20.000 linhas e mesmo checksum das colunas antigas (1971209683); colunas novas com o padrão | PASS |
| `AddSapReceivedDfesMenu` | exit 0, 3,8 s; "NF-e recebidas" em `purchases`, ordem 18, ligada ao papel ADMIN | PASS |
| SQL do menu executado de novo | exit 0; 186 menus e 238 vínculos, sem mudança | PASS |
| `Down` e `Up` do menu, com vínculo de outro papel | item e vínculos saem (185/237) e voltam (186/238) | PASS |
| `Down` e `Up` das duas do App: esquema | exit 0 nos dois sentidos; 38.199 linhas em ambos | PASS |
| `Down` das duas do App: dados | as 18.198 linhas do add-on ficam na tabela e, no novo `Up`, viram `Source=0` (SEFAZ) | **FAIL** (defeito 1) |

### 4.2 Leitura do add-on

As leituras lógicas foram medidas pela diferença de `sys.dm_exec_query_stats` antes e depois de chamar a classe real, e
conferidas por `sqlcmd` com `SET STATISTICS IO ON` (`out\io.txt`):

| Consulta | Leituras lógicas | Plano |
|---|---|---|
| Janela de 5.000 Ids, `TOP 500` | 181 | Clustered Index Seek na PK |
| Um passo da busca binária | 3 | Clustered Index Seek na PK |
| Comparação: filtro direto por `DateAdd` | 18.871 | varre a tabela |

A leitura é proporcional à janela, não à tabela.

**Passos da busca binária.** O "≤ 20 passos" do plano está errado. O limite depende da faixa de Ids: ⌈log2(MAX − MIN + 1)⌉.

| Tabela | log2 da faixa | Passos medidos |
|---|---|---|
| Documentos | 18,4 | 16 a 18 |
| Eventos | 23,2 | 16 a 23 |
| Histórico | 21,2 | 16 a 21 |

Se os Ids reais começarem perto de 1 e forem até ~249 milhões, são até 28 passos. Cada passo custa 2 a 3 leituras. Quando a
busca cai na sequência de 3.000 datas nulas, o pior total foi de 971 leituras. O tempo total ficou entre 3 e 7 ms.

Também passaram:

- data antes da primeira linha, depois da última e dentro da sequência nula; tabela vazia; tabela só com datas nulas;
- mesmos Ids de um `TOP 500` direto; travessia do buraco de 60.000 Ids em 13 janelas e 232 leituras;
- `DocumentsByIdAsync` com 1.300 Ids, incluindo repetidos, inexistentes e maiores que `int`;
- XML descompactado e lido pelo `SupplierNfeXmlReader`; XML corrompido recusado com mensagem própria;
- leitura sem esperar uma transação aberta por outro processo.

O FAIL é o estouro de `int` perto do fim da faixa (defeito 5).

**Custo de buracos grandes:** a leitura por janela faz uma ida ao banco a cada 5.000 Ids. O buraco de 2 milhões nos eventos
custou 411 idas e 1.235 leituras: 72 ms aqui, mais em rede. A densidade real dos Ids precisa ser vista no 12b.

### 4.3 Cópia

Cada estado final foi comparado com uma consulta SQL independente sobre o add-on: faltantes, Id, confirmação e cancelamento.

**Carga inicial** (início em 15/10/2026):

| Rodadas | Tempo de cada uma | O que fizeram |
|---|---|---|
| 1 a 4 | 8,9 a 10,3 s | 31.529 notas criadas |
| 5 a 9 | 1,4 a 1,9 s | confirmações |
| 10 | 1,0 s | resto do histórico |

Numa execução anterior, as rodadas 1 a 4 levaram de 18 a 25 s. O total bateu com o esperado: 31.529 notas, sendo 351 chaves com
dois documentos e 22.668 confirmadas.

| Verificação | Observado | |
|---|---|---|
| Carga inicial igual à consulta independente | 0 faltando, 0 Id errado, 0 confirmação divergente | PASS |
| Segunda rodada | 0 novas, 0 alteradas | PASS |
| Lançamento sem linha no histórico | chegou pelo rodízio em 8 rodadas, com 14.380 linhas na fila (2.000 por rodada) | PASS |
| Atualização parcial preserva o `Xml` guardado | sim | PASS |
| Empresa 103, sem filial, resolvida depois | cursor voltou; 2.976 notas recuperadas; total 34.505 = esperado | PASS |
| Nota cancelada na SEFAZ | linha cancelada, aviso no documento, documento **não** cancelado (3 verificações) | PASS |
| Data de início para trás (15/09) | 46.436 = esperado | PASS |
| Data de início para frente (01/12) | nada apagado nem regredido | PASS |
| Data de início para trás de novo | 15 rodadas sem alterar nenhuma linha | PASS |
| Linhas da SEFAZ | 20.001 linhas, mesmo checksum antes e depois; uma tinha a mesma filial e chave de um documento do add-on | PASS |
| Coluna ausente no add-on | erro gravado em `LastError`, sem exceção | PASS |
| Add-on fora do ar | erro gravado, cursores parados | PASS |
| Add-on de volta | recuperou em 5 s, erro limpo | PASS |
| "XML" com o add-on fora do ar | exceção não tratada (500) | **FAIL** (defeito 2) |

Duplicatas de filial + chave: 0.

**Rodada sem novidade** (roda a cada 10 minutos): 135 a 219 ms, 357 ms na primeira. No add-on foram ~10.600 leituras, quase
todas da releitura de 2.000 documentos por Id. No Siagro, 12 comandos e duas varreduras de `RECEIVED_DFES`, de ~5.070 leituras
cada com 51 mil linhas (observação A da §7).

**Falhas do meu programa, já corrigidas e fora da contagem:** as saídas `sync.txt` e `tail.txt` têm FAIL que não são do
produto. O programa parava de rodar a cópia na primeira rodada com 0/0, antes de esgotar os eventos; comparava o Id de forma
estrita depois de adiantar a data; e testava a coluna ausente sem evento novo para ler. As mesmas verificações passaram
depois, em `tail.txt` (datas) e `offline.txt` (falhas).

### 4.4 Consultas da caixa

Feitas por HTTP em `GET odata/SapReceivedDfes`, com o `$filter`, `$orderby`, `$count` e `$select` da tela, e a contagem
conferida em SQL. Todas passaram:

- padrão da tela, página 50, sem `$select`, com canceladas e filial em branco;
- período, emitente, CNPJ, número, chave e valor;
- situação do vínculo (enum), lançada sim e lançada não;
- 10 páginas seguidas sem repetir nem perder linha, com datas iguais.

Tempo de 100 a 190 ms por página com 66 mil linhas na tabela. A ordenação sai com desempate por `Id`:

```sql
SELECT ... FROM [RECEIVED_DFES] AS [r]
WHERE [r].[Source] = 1 AND [r].[ManifestationStatus] = 2 AND [r].[BranchCode] = @p AND [r].[Situation] <> 3
ORDER BY [r].[IssueDate] DESC, [r].[Id] OFFSET @s ROWS FETCH NEXT @t ROWS ONLY
```

Planos observados:

| Consulta | Plano |
|---|---|
| Lista, contagem e filtro por período | Clustered Index Scan da PK + Sort (5.570 a 5.849 leituras); `IX_IssueDate` **não** é usado |
| Cópia, busca por `AddonDocumentId` | Index Seek em `IX_RECEIVED_DFES_AddonDocumentId` + lookup |
| Rodízio (`TOP 2000`) e documentos com entrada (`DISTINCT`) | Clustered Index Scan + Sort |
| Situação do vínculo | scan de `FISCAL_COVERAGE_LINKS` (tabela pequena na cópia) + seeks por PK |

Também passaram: `SapReceivedDfesSyncStatus()`; `SapReceivedDfesSyncNow` (756 ms); com a chave desligada, lista vazia,
"Atualizar agora" recusado e tarefa sem rodar; XML sob demanda (48 ms); recusa quando só há resumo; e `ReceivedDfes`, a lista
do STANDALONE.

### 4.5 Prévia e leitor do SAP

A prévia respondeu o modo esperado nos oito casos:

| Caso | Modo |
|---|---|
| Lançada e viva; lançada sem chave no SAP (localizada por número e série) | Adopt |
| Add-on diz lançada, mas a nota não existe; não lançada só com resumo | Blocked |
| Nota cancelada no SAP; rascunho (com aviso); não lançada | Post |
| Emitente produtor rural | Producer |

`FindAdoptableAsync`, `ReadAdoptableLinesAsync` e `AllLiveByAccessKeyAsync` traduzem e leem `Price`, `unitMsr`, `Dscription`,
`U_ChaveAcesso` e `BPLId`. A busca da nota viva pela chave varre a OPCH de mentira quando só há PK (899 leituras). Com um índice
por `CardCode`, o plano passa a Index Seek + lookup. A existência desse índice no SAP real fica para o 12b.

### 4.6 Adoção e ciclo de vida

| Verificação | Observado | |
|---|---|---|
| Adoção por HTTP | documento Confirmado, `SapAdopted=1`, linha e impostos do SAP, XML guardado, ligado à caixa | PASS |
| Adotar de novo; sem `Id` | recusas com mensagem | PASS (2) |
| Falha provocada na confirmação | nem documento nem vínculo sobraram; nova tentativa funcionou | PASS (2) |
| Total divergente | recusado, sem documento | PASS |
| Vincular 4.000 kg e depois 6.000 kg de 10.000 | situação Parcial e depois Concluído, na rodada seguinte da cópia | PASS (2) |
| Cancelar documento adotado | recusa: cancelar no SAP | PASS |
| Estornar | Pendente, sem nota do SAP, vínculos estornados, situação "Sem vínculo" | PASS |
| Confirmar de novo | recusado: a nota já está lançada no SAP | PASS |
| Excluir documento que já teve vínculo | recusado pela regra, sem erro de FK | PASS |
| Cancelar o Pendente; adotar outra vez | a NF-e volta à caixa e pode ser adotada | PASS (2) |
| Estornar e excluir sem vínculo | a NF-e volta à caixa | PASS |
| Pedidos ao SAP (`SAP_DOCUMENT_REQUESTS`) | nenhum | PASS |

### 4.7 Travas e concorrência

| Verificação | Observado | |
|---|---|---|
| 20 linhas da caixa, com 2 ou 6 adoções simultâneas | 1 documento por linha; 20 sucessos e 60 recusas "Outra operação está em andamento neste documento. Tente novamente em instantes." | PASS |
| Travas de aplicação depois disso | nenhuma sobrou | PASS |
| 8 adoções com a cópia rodando junto | todas concluídas; vínculos da caixa preservados | PASS (2) |
| Duas cópias simultâneas desde a tabela vazia, 5 pares | resultado final igual ao esperado (18.198), sem duplicata | PASS |
| `LastError` ao final | limpo | PASS |

Nas duas primeiras duplas, uma das cópias falhou ao gravar e a outra seguiu. Não houve repetição de falhas: a rodada seguinte
continuou do ponto certo. O texto gravado em `LastError` foi o genérico do EF (defeito 3).

### 4.8 Pendências do diário e testes do projeto em SQL Server

- **Mesma NF-e digitada em paralelo** (12 chaves, 3 tentativas cada): 1 documento por chave (PASS) e caixa ligada ao documento
  (PASS). As tentativas perdedoras recebem `DbUpdateException` crua (defeito 4).
- **DEFLATE truncado:** a descompactação devolve o pedaço sem acusar erro. O leitor de XML recusou os dois cortes testados. No
  código, `ReceivedDfeXmlService` valida o XML antes de guardar, então o pedaço não é gravado.
- **Classes da feature contra SQL Server** (filtro `ReceivedDocuments` ou `ReceivedDfe`): 188 passaram e 42 falharam, de 230. Pelas
  mensagens, as 42 são da preparação dos testes para InMemory, não do produto: gravam `RowId` ou outra coluna de identidade à
  mão, ou usam CNPJ com máscara em `BRANCHS.TaxId`, que não cabe na coluna. Não entram na contagem de PASS/FAIL. A adoção, o
  cancelamento na SEFAZ e a empresa resolvida depois foram cobertos pelas §4.3 e §4.6 com dados reais.

## 5. Passo 12b — add-on real

Só leitura, só as linhas das empresas de teste do add-on (`CompanyDb = SBO_YOKOTOBI_YJ_TST`, empresas 96, 95, 91, 93, 94, 7 e 99)
e os metadados do banco de teste do SAP. Nenhuma linha de produção foi lida. Feito por script (PowerShell + `DeflateStream`),
não pelas classes do aplicativo.

| Verificação | Observado | Resultado |
|---|---|---|
| Linhas das empresas de teste | 9 linhas: 8 NF-e (`XmlTypeId` 6; 1 de 2022 e 7 de 2023) e 1 NFS-e (`XmlTypeId` 4) | PASS |
| `XmlFile` em DEFLATE cru | As 8 NF-e descompactam; raiz `nfeProc`; `dest/CNPJ` e `vNF` presentes | PASS |
| `DocTypeId` | 18 em todas as linhas, inclusive nas não lançadas (sem `DocEntry`) | informativo |
| Mesma chave em duas linhas | Nenhuma nas empresas de teste | informativo |
| Evento de confirmação (`EventId` 2) | **Nenhum** nas empresas de teste | não verificável |
| Colunas de `PCH1` no SAP de teste | `Price`, `unitMsr`, `Dscription`, `Usage`, `LineNum`, `ItemCode`, `LineTotal`, `TaxCode` existem com os tipos esperados | PASS |
| Colunas de `OPCH` no SAP de teste | `U_ChaveAcesso`, `BPLId`, `Serial`, `SeriesStr`, `Model`, `CANCELED`, `DocTotal`, `WTSum` existem | PASS |
| Índices de `OPCH` | PK em `DocEntry`; índices em `CardCode` e em (`NumAtCard`, `CardCode`); **nenhum em `U_ChaveAcesso`** — a busca por chave entra pelo índice de `CardCode` | informativo |

**Não verificado no 12b**

- As classes `SapAddonReceivedDocumentSource` e `SupplierNfeXmlReader` não foram executadas contra o add-on real (o equivalente foi feito por script).
- Como as empresas de teste não têm evento de confirmação, não há como saber com dado de teste se o add-on guarda o resumo e a NF-e
  completa na mesma linha ou em linhas diferentes. A cópia foi escrita para funcionar nos dois casos; só dado de produção responde.
- Densidade real dos Ids, tempo pela rede e volume: dependem de produção (12d).

## 6. Passos 12c e 12d

### 12c — navegador

**Resultado: 11 cenários PASS e 1 FAIL (cenário 2: data errada no Excel), de 12.** Backend `5d4d6a9b`, frontend `878eec4`. Nenhum
código foi alterado; os defeitos estão relatados abaixo, sem correção.

#### Ambiente

| Peça | Endereço | Como |
|---|---|---|
| Web | `localhost:50810` | binário compilado do worktree, `Erp` por variável de ambiente (`SAPB1` ou `STANDALONE`) |
| Gateway | `localhost:50820` | idem |
| Service Layer e TaxPlus de mentira | `localhost:50850` | programa local que registra cada pedido em log |
| Tela | `localhost:50880` | `ui5 serve` (sem build), navegador pelo Playwright, 1366×768 |

- **Bancos:** `IDX_SIAGRO_DEV_GAC1226A2` e `IDX_SIAGRO_COMMON_GAC1226A2` (cópias), `SAP_FAKE_GAC1226A2`, `ADDON_FAKE_GAC1226A2` e
  `INVONE_FAKE_GAC1226A2C` (criado agora, vazio). As cópias do App e do SAP foram restauradas antes do teste e o
  add-on de mentira foi refeito: **os dados de volume do 12a não existem mais nele**.
- **Segurança:** o lançador aborta se algum destino não for local. A cópia não tem certificado digital nem e-mail configurado.
  Nada foi à SEFAZ, ao SAP, ao add-on real ou à produção.
- **Usuários:** dois de teste, criados só na cópia do Common e apagados no fim: um com o papel ADMIN e um sem
  `FISCAL_COVERAGE_MANAGE`.
- **Dados:** 47 notas confirmadas na filial 3 e 8 na filial 7, com um número de NF-e por caso (8001 a 8403).
- **Imagens:** `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\a2-verify\shots\` (pasta temporária, fora do git).

#### Cenários

| # | O que foi feito e visto | Resultado | Imagens |
|---|---|---|---|
| 1 | "NF-e recebidas" aparece em Compras e abre com 47 linhas (igual à contagem feita à mão), `$count`, ordem por emissão decrescente e "Última atualização em …". Voltei à rota duas vezes sem erro. | PASS | 01, 02 |
| 2 | **Filtros, todos certos:** filial; emissão de/até (nota das 23:45 do último dia entra, a de 00:00 do dia seguinte não); fornecedor por nome com acento, CNPJ com e sem máscara e código; número; chave com espaços; vínculo com mais de uma opção; lançada Sim/Não; canceladas. **XML:** baixa; nota só com resumo mostra a recusa. **Excel:** 48 linhas e soma de R$ 1.566.110,00 iguais ao banco, mas **data errada** (defeito 1). | **FAIL** | 03 a 07 |
| 3 | Nota nova no add-on aparece depois de "Atualizar agora". Dois cliques rápidos geram um só pedido. Com a trava segura por outra sessão: "Já existe uma atualização em andamento.". Empresa sem filial: faixa de aviso com a quantidade 1. | PASS | 08 a 10 |
| 4 | Adoção de nota de 1 linha, de nota de 3 linhas sem chave no SAP e de nota que o add-on não sabia lançada. A pergunta traz o número do SAP; "Não" não faz nada. O documento abre Confirmado, com "Nota no SAP: n" e "Lançada pelo fiscal". Item, quantidade, preço, unidade e natureza iguais aos do SAP. **Nenhuma escrita na Service Layer.** Na caixa: "Ver entrada", e "Dar entrada" desabilitado. | PASS | 11, 13, 14 |
| 5 | Vínculo de 4.000 kg e depois do restante: a caixa passa a Parcial e a Concluído após atualizar. "Cancelar Documento" não aparece; a chamada direta é recusada com a mensagem prevista. "Estornar" não fala em cancelar no SAP, volta a Pendente, estorna os vínculos e nada vai à Service Layer. Confirmar de novo é recusado, porque a nota já está no SAP. Cancelado o Pendente, a linha fica livre e foi adotada outra vez. | PASS | 15 a 22 |
| 6 | Cada bloqueio com a sua mensagem: cancelada na SEFAZ (mudada só no add-on, depois da cópia); indicada como lançada e não achada; duas notas ativas; nota de outro fornecedor no DocEntry indicado (**não foi adotada**). Também: só resumo, emitente sem cadastro, nota de outra filial e total divergente. Nenhum documento sobrou das recusas. | PASS | 23, 24 |
| 7 | Nota fora do SAP abre a inclusão preenchida pelo XML; "Cancelar" volta à caixa. Salvar e confirmar gerou rascunho e nota na Service Layer de mentira, com 10.000 kg, preço e chave certos; a linha ganhou a entrada. Com a sessão na filial 3, a nota da filial 7 abriu e foi salva na 7. Rascunho no SAP: o aviso aparece antes. | PASS | 25 a 31 |
| 8 | Produtor: depois de salvar aparece "Confirmar e gerar contra-nota". Ele confirma, cria a contra-nota e abre o documento dela; o plano de 10.000 kg virou vínculo Pendente. Emitida e autorizada no serviço de mentira, o vínculo ficou Ativo e a caixa mostrou Concluído. Contra-nota recusada: "Documento confirmado. A contra-nota não foi gerada: …", e o documento ficou Confirmado. | PASS | 32 a 37 |
| 9 | Chave desligada: a mensagem prevista, botões desabilitados e nenhum pedido da lista. Ligar sem a conexão do add-on é recusado, citando `SapFiscalAddonDB`. Ligar com a conexão funciona e a caixa abre sem recarregar. | PASS | 39 a 41 |
| 10 | Sem a permissão: lista visível e "Dar entrada" desabilitado. Prévia, adoção e "confirmar e gerar contra-nota" chamadas direto respondem 403. "Atualizar agora" e o XML continuam liberados, como o código documenta para o primeiro. | PASS | 46 |
| 11 | Add-on de mentira fora do ar: XML, inclusão e adoção mostram "Não foi possível consultar o banco do add-on fiscal. Tente novamente em instantes.", e a adoção não deixa documento. "Atualizar agora" mostra "Falha ao ler o banco do add-on fiscal.", sem servidor, banco ou login. | PASS | 42 a 45 |
| 12 | `Erp=STANDALONE`: a aplicação sobe sem erro, o item "NF-e recebidas" não aparece e as ações do SAP respondem 404. Em "Manifestação do Destinatário", "Dar entrada" abre a inclusão, "Cancelar" volta para lá e salvar registra o documento. | PASS | 47 a 50 |

Preparação que não veio da tela: no cenário 9 a chave foi desligada por SQL, porque a tela recusa desligar quando já existem
vínculos ("A cobertura fiscal de compra não pode ser desligada: já existem vínculos de compra."). No cenário 12, o fornecedor e as
duas notas da SEFAZ foram inseridos por SQL.

#### Defeitos encontrados no 12c

| # | Severidade | Defeito | Onde |
|---|---|---|---|
| 1 | Média | **O Excel mostra o dia seguinte para nota emitida a partir das 21h.** A 8401, de 20/12 às 23:45, sai como 21/12 na planilha e 20/12 na tela. A planilha grava a hora em UTC. | `sapReceivedDfes/Main.controller.ts` (coluna "Emissão" do Excel, sem `utc: false`; `salesInvoices/BaseController.ts:473` já tem essa correção) |
| 2 | Média, **anterior ao A2** | **Escolher o produto troca a unidade do XML pela unidade comercial do cadastro, sem mudar quantidade nem preço.** 10.000 KG viraram 10.000 SC, e a cobertura passou a mostrar 600.000 kg. O Confirmar barra antes do SAP, mas a mensagem manda ajustar quantidade e preço, quando só a unidade está errada. Na nota de produtor, o documento é confirmado com SC e só a contra-nota é recusada. | `common/CommonController.ts:542` (já está na `main`) |
| 3 | Baixa | **Cada volta à caixa faz uma consulta a mais**, sem filtro, sem `$select` e de todas as filiais (até 131 linhas; 47 KB com 58 notas). O resultado não aparece na tela. | `sapReceivedDfes/Main.controller.ts` (`routeMatched`/`loadRows`); causa não isolada |
| 4 | Baixa, **anterior ao A2** | Erro no console ao abrir e ao cancelar a inclusão vinda do XML: `Request canceled: POST PurchaseInvoices`. Sem efeito visível; ocorre também em STANDALONE. | `purchaseInvoices/Add.controller.ts` (`resetChanges`) |

Reprodução:

1. Caixa com uma nota emitida entre 21:00 e 23:59, "Exportar Excel", comparar a coluna Emissão com a tela.
2. "Dar entrada" numa nota em KG fora do SAP e escolher um produto cujo complemento tenha unidade comercial SC (P026031).
3. Abrir a caixa, ir a "Documentos de Entrada", voltar e olhar o `$batch`: `GET SapReceivedDfes?$skip=0&$top=131`.
4. O mesmo "Dar entrada" do item 2, com o console aberto.

**Observações:**

- **Chave desligada com outra sessão aberta:** a tela lê a opção uma vez por sessão. Quem já estava dentro vê "Nenhuma NF-e
  encontrada." em vez do aviso, até recarregar.
- **Add-on fora do ar em nota fora do SAP:** depois da mensagem, o usuário fica numa inclusão vazia, e não na caixa.
- **Nota lançada pelo próprio Siagro** segue com "Lançada no SAP" em branco enquanto o add-on não informar o lançamento.
- **Tela a 1366×768 com o menu aberto:** as colunas do SAP, do vínculo e da entrada exigem rolagem horizontal, o rótulo do filtro de
  fornecedor fica cortado e "Lançada no SAP" começa em branco em vez de "Todas". Filial vazia mostra lista vazia sem explicar.

#### Não verificado no 12c

- **Confirmar em STANDALONE:** só salvei o documento, para não correr o risco de consultar a SEFAZ.
- **Contra-nota recusada pela Service Layer:** a recusa testada foi a do próprio Siagro (unidade diferente).
- **Frontend gerado por `yarn build`:** usei o servidor de desenvolvimento.
- **Volume real na tela** e **sincronização de usuários do SAP** (o banco de mentira não tem a tabela `OUSR`; fora o add-on desligado de propósito, é o único erro no
  log da Web).
- **Painel inicial em STANDALONE:** mostrou erro ao carregar uma vez, com o serviço de relatórios desligado; a causa não foi apurada.

### 12d — com autorização

**Não executado.** Não houve autorização do mantenedor para ler linhas de produção do add-on nem para adotar uma nota real na
`SBO_YOKOTOBI_YJ_TST`. Fica como não verificado: a caixa conferida com dado real, a ordem resumo → NF-e completa no add-on,
a densidade dos Ids e o tempo da carga inicial pela rede, e a adoção de uma nota real lançada pelo fiscal.

## 7. Defeitos encontrados

| # | Severidade | Defeito | Onde |
|---|---|---|---|
| 1 | Média (só ao desfazer a migration) | O `Down` remove `Source`, mas deixa as linhas do add-on em `RECEIVED_DFES`. Num novo `Up` elas viram linhas da SEFAZ. | `SiagroB1.Migrations/AppContext/20261226133234_AddSapReceivedDocuments.cs:139` |
| 2 | Baixa a média | "XML" com o add-on fora do ar estoura `SqlException` (500), em vez de uma mensagem. | `ReceivedDfesActionsController.cs:72`, `ReceivedDfeXmlService.cs:59` |
| 3 | Baixa | `LastError` guarda o texto cru, em inglês. Com o add-on fora do ar, mostra o nome do banco e o login do servidor na barra da tela e em "Atualizar agora". Com duas cópias simultâneas, mostra o texto genérico do EF, sem a causa. | `SapReceivedDocumentSyncService.cs:106` |
| 4 | Baixa | Mesma NF-e digitada ao mesmo tempo: o índice único impede a duplicata, mas o perdedor recebe a exceção do banco (500 pela API). | `PurchaseInvoicesCreateService.cs`, `PurchaseInvoicesController.cs:71` |
| 5 | Baixa | `@after + @window` estoura `int` quando o cursor passa de 2.147.478.647 (hoje ~249 milhões). | `SapAddonReceivedDocumentSource.cs:38`, `:52` e `:59` |

Reprodução:

1. Copiar notas do add-on, desfazer as duas migrations do App e aplicá-las de novo: todas as linhas ficam com `Source=0`. Como a
   cópia não toca em linha da SEFAZ com a mesma filial e chave (§4.3), essas notas não voltariam à caixa. Esta última parte é
   dedução; não rodei a cópia depois do novo `Up`. Contorno: apagar as linhas com `Source=1` antes do `Down`.
2. `ALTER DATABASE … SET OFFLINE` no add-on de mentira e `GET odata/ReceivedDfesXml(Id=…)` de uma linha sem XML guardado. A
   prévia e a lista continuam respondendo.
3. O mesmo cenário com `POST odata/SapReceivedDfesSyncNow`; ou duas execuções simultâneas de `ExecuteAsync`.
4. Três `PurchaseInvoicesCreateService.ExecuteAsync` simultâneos com a mesma chave.
5. Linha com Id 2.147.483.647 e cursor a menos de 5.000 dela.

**Observações** (não são erro de resultado):

- **A. Varreduras em `RECEIVED_DFES`.** A lista, a contagem, o rodízio e a busca dos documentos com entrada leem a tabela toda. Hoje
  custam de 100 a 200 ms, mas crescem com a tabela e com os XML guardados nela. Um índice que comece por `Source`,
  `ManifestationStatus`, `BranchCode` e `IssueDate` é o candidato para a lista; não foi testado.
- **B. Releitura demorada.** Registrar uma filial que faltava ou mudar a data de início faz os cursores voltarem. Com este volume
  foram de 10 a 15 rodadas, ou seja, de 1h40 a 2h30 com a tarefa a cada 10 minutos. Nesse período, notas e confirmações novas
  esperam a releitura chegar ao fim.
- **C. "Atualizar agora" e a tarefa não se excluem.** O resultado final fica certo, mas uma das duas pode terminar com erro.
- **D. Manifestação em linha do add-on** (só leitura de código): `ReceivedDfeManifestService` não olha `Source`. Uma chamada direta
  à API com o Id de uma linha do add-on seguiria para a SEFAZ. Não executei, para não chamar a SEFAZ.
- **E. Fora da empresa padrão** (só leitura de código): `ExecuteAsync` devolve zeros, e a verificação feita por "Atualizar agora" só
  olha a chave. O usuário veria zeros, como se tivesse rodado.
- **F.** O EF avisou 3 vezes, durante as adoções, de consulta com `Skip`/`Take` sem `OrderBy`. Não identifiquei a consulta.

## 8. Não verificado

- **Add-on real:** densidade dos Ids, tempo pela rede, índices além da PK e formato do XML. Fica para o 12b.
- **SAP real:** nomes das colunas `Price`, `unitMsr` e `Dscription` em PCH1, índices da OPCH e tempo da busca pela chave. No banco de
  mentira, essas colunas foram criadas por mim.
- **`PurchaseInvoicesConfirmWithCounterNote`** (confirmar e gerar contra-nota do produtor): não foi rodado em SQL Server no 12a;
  coberto no 12c (§6, cenário 8).
- **Situação do vínculo do produtor pela contra-nota:** a consulta traduz e roda, mas não havia dados no 12a para
  conferir o valor; conferido no 12c (§6, cenário 8).
- **Filial inativa** e **mais de 10.000 eventos por rodada em regime:** não testados à parte.
- **Tarefa agendada pelo Hangfire:** o serviço foi chamado direto; o agendamento e o `DisableConcurrentExecution` não rodaram.
- **Tela:** ver o 12c (§6).

## 9. Para o deploy

- As migrations do App e do Common precisam ser aplicadas antes de subir a Web.
- Se for preciso desfazer as migrations do App depois de a cópia ter rodado, apagar antes as linhas com `Source=1` (defeito 1).
- Escolher a data de início com cuidado: ela define quantas rodadas a carga inicial leva (observação B).
- Não reverter a migration `AddSapReceivedDocuments` com documentos adotados: sem a coluna `SapAdopted` o código antigo trataria a nota do fiscal como lançada pelo Siagro.

## 10. Correções após a 12a

Mesmos bancos locais e mesmo programa da §2 (cópia dele em `…\scratchpad\a2-fix\`, saídas em `out\`). O
`IDX_SIAGRO_DEV_TESTS_GAC1226A2` não foi usado. Esta seção vale sobre as §§7 a 9 onde divergir.

| Defeito (§7) | Estado | Como ficou |
|---|---|---|
| 1. `Down` deixa linhas do add-on | **corrigido** | O `Down` de `AddSapReceivedDocuments` apaga as linhas com `Source = 1` antes de tirar as colunas. |
| 2. Add-on fora do ar estoura 500 | **corrigido** | Toda falha de leitura vira uma recusa em português; o detalhe técnico vai só para o log. |
| 3. Texto cru em `LastError` | **corrigido** | Mensagens fixas em português. Uma execução por vez, com trava no SQL Server. |
| 4. Mesma NF-e digitada ao mesmo tempo | **corrigido** | O segundo recebe a mensagem de duplicidade que já existia. |
| 5. Estouro de `int` | **corrigido** | Ids e parâmetros em `bigint`. |

Das observações: A (varreduras), B (releitura demorada), C ("Atualizar agora" e tarefa), D (manifestação em linha do add-on) e E
(fora da empresa padrão) também foram tratadas. D só tem teste em InMemory. F continua em aberto.

### 10.1 O que foi rodado de novo

| Verificação | Resultado |
|---|---|
| `Up` de `AddReceivedDfeInboxIndexes` sobre 66.437 linhas | PASS |
| `Down` até antes do plano A2 e `Up` de novo, com 46.436 linhas do add-on: sobram 0 delas; as 20.001 da SEFAZ ficam iguais (soma de verificação) | PASS |
| Carga inicial e volta dos cursores, comparadas com a verdade em SQL; rodada ociosa sem alterações | 3 PASS |
| Duas execuções simultâneas (tarefa e "Atualizar agora"), 5 pares: uma roda, a outra avisa, nenhuma deixa erro, cópia certa | 10 PASS |
| "Atualizar agora" por HTTP com a tarefa rodando; estado não tocado; nenhuma trava sobrando; fora da empresa padrão | 5 PASS |
| Ids no topo do `int` (documentos, eventos, histórico, busca binária) e cópia inteira do documento 2.147.483.000 | 8 PASS |
| Add-on fora do ar e coluna ausente: `LastError`, "Atualizar agora", XML (400 com a mensagem), prévia e lista (200) | 3 PASS e conferência visual |
| Mesma NF-e em paralelo: um documento por chave, os demais com a mensagem de duplicidade | 2 PASS |
| Leitura do add-on (`source`), inclusive "faixa perto do teto do int", que antes falhava | 35 PASS |
| Lista da caixa por HTTP, com os índices novos | 8 PASS |

Na primeira execução do `source`, "tabela vazia" deu FAIL: a verificação dos Ids altos tinha deixado linhas no
`ADDON_EMPTY_GAC1226A2`. Limpas as tabelas, passou.

Suíte `SiagroB1.Application.Tests` (InMemory) completa: 12.852 aprovados, nenhuma falha.

### 10.2 Tempo da cópia

60.000 documentos no add-on, 50.564 deles dos tipos copiados; 46.436 linhas na cópia.

| | Antes | Depois |
|---|---|---|
| Carga inicial | 15 rodadas, 144,5 s de processamento (cerca de 2h20 com a tarefa a cada 10 minutos) | 1 rodada, 148,8 s |
| Volta dos cursores | 10 a 15 rodadas (§7, B) | 1 rodada, 20,0 s |

A rodada da tarefa lê por até 4 minutos e "Atualizar agora" por até 1 minuto, porque o Gateway corta a resposta em 100 s. O
processamento por documento não ficou mais rápido: um acúmulo que passe de 4 minutos ainda continua na rodada seguinte.

### 10.3 Índices

Leituras lógicas, com 66.437 linhas (tabela de cerca de 5.600 páginas):

| Consulta | Antes | Depois |
|---|---|---|
| Lista, página 1 | 5.852, varredura e ordenação | 321 a 348, busca no índice sem ordenação |
| Lista, página 50 | 5.852, varredura | 16.297, busca no índice (65 ms; antes, 91 ms) |
| Contagem | 5.572, varredura | 161, busca |
| Lista por período | 5.572, varredura | 321 a 348, busca; contagem 19 |
| Rodízio da releitura | 5.852, varredura | 34 para as chaves e 8.072 para 2.000 linhas pela PK, só buscas |
| Documentos com entrada (`DISTINCT`) | 5.572, varredura | 5, busca |
| Situação da cobertura, por lote | 5.572, varredura | 5, busca |

O rodízio e as páginas distantes leem mais páginas do que antes neste volume. O custo deles, porém, depende das linhas pedidas, e
o da varredura crescia com a tabela.

### 10.4 Para o deploy

- Aplicar também `AddReceivedDfeInboxIndexes` (App) antes de subir a Web. Ela vale para todos os bancos, inclusive STANDALONE.
- Desfazer as migrations do App não exige mais apagar linhas à mão. As notas do add-on voltam com a cópia, mas o vínculo com o
  documento de entrada já criado não volta. **Corrigido depois (§11, I1): a cópia religa a linha ao documento.**
- "Já existe uma atualização em andamento." vem no campo novo `Message` do resultado; a tela atual só mostra `Error`.

## 11. Correções após a revisão final

| Item | Commit | Como ficou |
|---|---|---|
| I1. NF-e copiada depois de o documento de entrada existir ficava "sem entrada" | backend `0349d9dc` | A cópia procura o documento por filial e chave (fora os cancelados), uma consulta por lote, e liga a linha. A cobertura é calculada na mesma rodada. |
| I2. Emissão no Excel com o dia seguinte | frontend `8b08af0` | Coluna em `EdmType.DateTime` com `utc: false`. Só o `utc: false` não bastava: o UI5 o descarta em `EdmType.Date`. |
| I3. Contra-nota digitada no SAP oferecida para adoção | backend `2a2bdbf1` | Produtor rural com nota viva no SAP: a prévia bloqueia com a mensagem própria e a adoção recusa. |
| M1. Releitura e cobertura fora do tempo da rodada | backend `c8520c4c` | A releitura para no tempo e continua do cursor. A cobertura vai das entradas mais novas para as mais antigas: o "Atualizar agora" para no tempo dele, o job sempre termina. |
| M2. Consulta a mais, sem filtro, a cada volta à caixa | frontend `8b08af0` | As linhas são soltas na primeira instrução do evento da rota. A causa vem da leitura do código, não de medição. |
| M3. Nome do banco do SAP na mensagem de erro | backend `c8520c4c` | Só no log. |
| M4. XML de linha do add-on com a cobertura de compra desligada | backend `c8520c4c` | Recusado. Linha da SEFAZ não muda. |
| M5. "Ver entrada" sem mensagem na falha de rede | frontend `8b08af0` | Mostra a mensagem de erro. |

Conferido só com testes automáticos (InMemory e tradução para SQL Server, QUnit). Nada desta seção rodou em SQL Server real nem no
navegador.

### 11.1 A conferir no navegador

- I2: exportar uma nota emitida depois das 21h e comparar o dia com o da tela.
- M2: abrir a caixa, ir a "Documentos de Entrada", voltar e olhar o `$batch`: não pode haver `GET SapReceivedDfes` sem `$filter`.
- M5: "Ver entrada" com a rede cortada mostra a mensagem e libera a tela.
