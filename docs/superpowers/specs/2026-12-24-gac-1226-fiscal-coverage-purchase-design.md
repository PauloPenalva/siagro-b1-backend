# GAC-1226: cobertura fiscal, projeto 3, parte A (caixa de recebidos, entrada e vínculos da compra)

Data: 24/12/2026. Só `Erp=SAPB1` (Yokotobi). Parte dos projetos 1 e 2, que estão em `main` e não foram implantados.
O deploy do chamado inteiro acontece só depois do projeto 4 [usuário, 24/12].

Marcação: **[usuário]** = decidido pelo usuário ou escrito nos requisitos da Yokotobi; **[proposta]** = escolha minha,
a corrigir na leitura.

## 1. Intenção

Fazer na compra o que os projetos 1 e 2 fizeram na venda: separar a NF recebida do que ela acoberta. Hoje a
Conciliação Fiscal de Compras liga a linha da NF de entrada ao romaneio só em kg, sem histórico (o vínculo é apagado)
e sem R$. E em SAPB1 a NF do fornecedor só existe no Siagro se alguém a digitar: o fiscal da Yokotobi manifesta e
lança a entrada pelo TaxPlus, e o Siagro não vê nada disso.

A ideia do usuário (24/12): **um documento com confirmação da operação na manifestação do destinatário recebe a entrada
direto no Siagro, já amarrado ao contrato e a tudo que a conciliação fiscal precisa** [usuário].

### As três partes do projeto 3 [proposta, aceita em 24/12]

- **A (este desenho):** caixa de recebidos (RE1); entrada a partir dela, lançando no SAP ou adotando o lançamento
  existente (RE2); vínculos em kg e R$ com estorno e histórico; regra da contranota (RE3) e da NF de empresa (RE4);
  bloqueio da troca (RE8); visão no contrato de compra.
- **B:** entrega futura, NF mãe × remessas (RE5, RE6).
- **C:** devolução e complemento de compra com rateio (RE7).

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- O Siagro mostra as NF-e recebidas com confirmação da operação, com situação de vínculo: sem vínculo, parcial, concluído.
- "Dar entrada" em uma NF da caixa cria o Documento de Entrada pelo XML e os vínculos com contrato de compra e
  entregas, em kg e R$. Uma NF cobre várias entregas e mais de um contrato.
- NF ainda não lançada no SAP: o Siagro lança. NF que o fiscal já lançou pelo TaxPlus: o Siagro adota, sem criar outra.
- Todo vínculo de compra pode ser estornado e refeito, com motivo, usuário e data (RG5, RG12).
- Os vínculos da Conciliação Fiscal de Compras existentes são convertidos; fica uma só fonte de "NF × entrega".
- O contrato de compra mostra contratado, entregue, coberto por NF e saldo em kg e R$.

Não objetivos
- Entrega futura (parte B). Devolução e complemento de compra com rateio (parte C).
- Manifestar pelo Siagro: a API do TaxPlus não tem rota de manifesto; a manifestação continua no TaxPlus.
- CT-e, NFS-e e resumos de NF-e na caixa.
- STANDALONE: nada muda (decisão de 21/12). A caixa do STANDALONE (Distribuição DF-e da SEFAZ) continua como está.
- Visões consolidadas e financeiro coberto × adiantamento (projeto 4).
- Deploy e versão.

Anti-objetivos
- Duas notas no SAP para a mesma NF do fornecedor (a lançada pelo TaxPlus e outra pelo Siagro).
- Duas fontes de cobertura da compra com saldos diferentes.
- Consulta que varra a tabela do add-on no servidor do SAP a cada tela aberta.
- Gravar qualquer coisa no banco do add-on. Só leitura.
- Vínculo fiscal mexer em saldo de contrato, alocação, armazém.

## 3. O que já existe e é reaproveitado

- `FISCAL_COVERAGE_LINKS` / `FiscalCoverageLink`, com `Kind`, `Origin`, `Status`, estorno e `ReplacesLinkKey`; serviços
  em `SiagroB1.Application/Services/FiscalCoverage/`. Hoje só venda: `SalesContractKey` e `DeliveryItemKey` obrigatórios.
- `PURCHASE_FISCAL_RECONCILIATIONS`: linha da NF de entrada × romaneio (tipos 8/9/10/16/17), só kg; serviço
  `PurchaseFiscalReconciliationService` (`SuggestAsync` + `PurchaseFiscalReconciliationPlanner`; teto da linha, mesmo
  produto, romaneio alocado no contrato da linha **quando a linha tem contrato**, recusa
  contranota/custódia/complemento — hoje o vínculo de produtor rural fica na **NF do produtor**); o título firme a pagar nasce do vínculo (`FinancialDocumentsFirmSyncService`,
  origem `PurchaseFiscalReconciliation`), proporcional ao total da linha menos o Funrural.
- `PurchaseFiscalReconciliationCleanupInterceptor` (Infra): com NF ou romaneio vinculado, recusa trocar produto,
  contrato, tipo ou emitente e reduzir a quantidade abaixo do vinculado; recalcula o firme quando o valor da linha
  muda; apaga os vínculos quando a NF ou o romaneio é cancelado.
- `FinancialDocument.OriginKey` do título firme guarda a `Key` do vínculo da conciliação (`PurchaseFirmPayableRules`).
- `PurchaseInvoiceItem.PurchaseContractKey`: referência, sem efeito em saldo. Quem baixa o contrato de compra é a
  alocação do romaneio (`PURCHASE_CONTRACTS_ALLOCATIONS`).
- Entrada de terceiro no SAP (`SapPurchaseInvoicePostService`: esboço → OPCH), com `SapPurchaseInvoiceReader` que acha
  nota viva de mesmo número, série e fornecedor para não duplicar ou adotar.
- Contranota (`ProducerInvoiceKey`, `SapCounterNoteIssueService`): regra de 02/12 — emite contranota a filial com
  `Branch.IssuesProducerCounterNote` quando o parceiro é produtor rural (`BusinessPartner.IsRuralProducer`); a nota do
  produtor fica só no Siagro e só a contranota vai ao SAP. Nos demais casos a nota de terceiro é lançada no SAP.
- `RECEIVED_DFES` / `ReceivedDfe` e a tela `receivedDfes`: a caixa do STANDALONE.
- `PurchaseTransactionsChangeSupplierService`: troca de fornecedor do romaneio; na troca total leva a NF e os vínculos
  da conciliação para o romaneio novo.
- Configuração em `SapIntegrationSettings`: `FiscalCoverageEnabled`, `FiscalCoverageStartDate`,
  `CoverageRequireSameItem`, tolerâncias. Permissão `FISCAL_COVERAGE_MANAGE`.

## 4. Fonte da caixa: o banco do add-on (levantamento de 24/12)

A API do TaxPlus não expõe documentos recebidos: sem documentação, ~28 nomes de rota testados devolvem 404 e
`consultar?chave=` de uma NF recebida devolve "Nenhum documento encontrado". A Invent não respondeu. O usuário decidiu
**ler a caixa direto do banco do add-on** [usuário].

Banco `DBInvOne` (já é a `ConnectionStrings:SapFiscalAddonDB`), compartilhado entre produção e teste:

- `DocReceived` (129 mil linhas; **só o índice da PK `Id`**): `Id`, `KeyNfe`, `CompanyId`, `StatusId`, `XmlTypeId`,
  `ImportSourceId`, `DateAdd`, `DateReceived`, `TaxId`, `CardCode`, `CardName`, `ParceiroXml`, `NomeParceiroXml`,
  `DocNum`, `Serie`, `DocTotal`, `Cfop`, `NatOp`, `XmlFile`, `DocTypeId`, `DocEntry`, `IsDraft`,
  `DataDeLancamentoSap`, `UsuarioLancamentoSap`.
- `XmlFile`: o `nfeProc` completo (com `protNFe`) em DEFLATE cru (sem cabeçalho; `DeflateStream`). Presente em todos os
  documentos confirmados conferidos.
- `XmlTypeId`: 6 = NF-e 4.00 (a única que interessa); 8 = resumo; 12 = CT-e.
- `StatusId` é só a **última** situação: 13 "Manifesto Vinculado (Confirmação da Operação)" tem 38 linhas porque,
  importada a nota no SAP, vira 4 "Importado" (93,7 mil). 8 = "Cancelado (Sefaz)". 6 = "Importado - Rascunho".
- `DocReceivedEventHist` (`Id`, `DocReceivedId`, `EventId`, `StatusId`, `DateAdd`, `UserName`, `ProtocoloEvento`):
  o histórico de manifesto. Confirmação aceita = `EventId` 2 com `StatusId` 13 (72 mil documentos).
- `DocReceivedHist` (`Id`, `DocReceivedId`, `StatusId`, `DateAdd`): histórico de situação.
- `SettingCompany`: `CompanyId` → `CompanyDb` e ambiente. A filial do Siagro se liga pelo CNPJ da entidade, como a
  resolução de entidade emissora já faz (mesmo CNPJ aparece em produção e teste: filtrar por `CompanyDb` = o banco do
  SAP configurado).
- ~93% das NF-e recebidas têm `DocEntry`: o fiscal lança pelo TaxPlus.

Restrições:
- A estrutura não é documentada e pode mudar numa atualização do add-on. Todo o acesso fica em **um** leitor isolado.
- As empresas de teste quase não têm recebidos (8 documentos de 2023). Conferir com dado real exige ler linhas de
  produção, e isso só com autorização do usuário dada na hora.

## 5. Caminhos considerados

Caixa:
1. **Cópia incremental dos dados, XML sob demanda (escolhido pelo usuário em 24/12).**
2. Cópia completa com XML: carga inicial pesada e banco maior, sem ganho para o usuário.
3. Sem cópia, lendo o add-on a cada consulta: varre a tabela no servidor de produção a cada filtro. Descartado.

Vínculos:
1. **Mesma tabela de cobertura da venda, ampliada (escolhido pelo usuário em 24/12; é a "tabela única" de 16/12).**
2. Manter `PURCHASE_FISCAL_RECONCILIATIONS` com R$, situação e histórico: duas estruturas e regras duplicadas.

## 6. Caixa de recebidos

### 6.1 Leitor do add-on

`ISapReceivedDocumentSource` (só registrado em `AddSapServices`), implementação única sobre `SapFiscalAddonDB`, só
`SELECT`, `READ UNCOMMITTED`, com tempo limite curto. Três leituras, todas por faixa de `Id` (busca pela PK):

- documentos novos: `DocReceived` com `Id > último lido`, `XmlTypeId = 6`, das `CompanyId` do banco do SAP configurado,
  em lotes (500) — **sem** a coluna `XmlFile`;
- eventos novos: `DocReceivedEventHist` com `Id > último lido`;
- situações novas: `DocReceivedHist` com `Id > último lido`; para cada documento tocado, relê a linha de `DocReceived`
  (situação, `DocEntry`, `IsDraft`, `DataDeLancamentoSap`) por `Id`;
- XML de um documento: `XmlFile` por `Id`, descompactado.

Falha do leitor (coluna ausente, banco fora do ar): a sincronização registra o erro e a caixa mostra "Última
atualização em … — falhou: …"; nada mais para.

### 6.2 Cópia no Siagro

A cópia fica em `RECEIVED_DFES`, que ganha por migration [proposta]: `Source` (`Sefaz` | `SapAddon`),
`AddonDocumentId`, `AddonStatusId`, `Number`, `Series`, `Cfop`, `OperationNature`, `CardCode`,
`OperationConfirmedAt`, `SapDocEntry`, `SapDocType`, `SapIsDraft`, `SapPostedAt`, `SapPostedBy`,
`CoverageSituation` (`None` | `Partial` | `Complete`). `Xml` continua existindo e fica nula até a entrada (6.4).
Índice único (`BranchCode`, `AccessKey`) já existe; índice novo em `AddonDocumentId`.

Cursores (último `Id` lido de cada uma das três tabelas) em uma linha de `SAP_RECEIVED_DOCUMENT_SYNC_STATE`.

Job recorrente `sap-received-documents-sync` (Hangfire, a cada 10 min [proposta]), só em SAPB1 e só com a chave da
seção 11 ligada. Carga inicial: começa do primeiro `Id` com `DateAdd >=` data de início da chave, achado por busca
binária na PK (não varre).

### 6.3 O que aparece

Entra na caixa a NF-e (`XmlTypeId` 6) das filiais da empresa que tem **confirmação da operação aceita no histórico de
manifesto**, qualquer que seja a situação atual, **exceto cancelada na SEFAZ** [usuário]. Documento só com ciência, sem
manifesto, desconhecido ou "operação não realizada" não aparece. Cancelada na SEFAZ depois de entrar: sai da lista
padrão e, se já tem entrada, aplica 8.4.

A caixa mostra **todas** as confirmadas; o usuário filtra [usuário]. Filtros: filial, fornecedor (nome/CNPJ/código),
número, chave, período de emissão, situação de vínculo, "já lançada no SAP" (sim/não), produto (depois da entrada).

Tela: a `receivedDfes` existente ganha o modo SAPB1 (colunas e ações próprias; sem "Manifestar") [proposta].

### 6.4 XML

Buscado no add-on quando o usuário abre "Dar entrada" (ou "Ver XML"), descompactado e gravado em `RECEIVED_DFES.Xml`
daquele documento. Daí em diante o Siagro não depende mais do add-on para ele.

## 7. Dar entrada

Ação "Dar entrada" na caixa, exige `FISCAL_COVERAGE_MANAGE` [proposta] e abre o Documento de Entrada já preenchido.

### 7.1 Montagem do documento

Pelo XML: fornecedor (pelo CNPJ/CPF do emitente → parceiro do SAP; `CardCode` do add-on como sugestão), filial (CNPJ do
destinatário), número, série, chave, datas, e uma linha por `det`.

- **NF já lançada no SAP** (`SapDocEntry` de nota efetiva, não rascunho): produto, quantidade, unidade, utilização e
  valores de cada linha vêm das linhas do lançamento (OPCH/PCH1), que já estão no cadastro do SAP [proposta]. O
  documento nasce Confirmado e **adotado**: grava `SapDocEntry`/`SapDocNum`, não envia nada ao SAP.
  Conferência antes de adotar: a nota do SAP está viva (`CANCELED = 'N'`), é do mesmo fornecedor e filial, e o total
  bate com o do XML dentro de `SapAmountTolerance`. Se não bater, recusa com a diferença.
- **NF ainda não lançada:** o usuário confirma o produto de cada linha (sugerido pelo contrato escolhido) e a
  utilização; o Siagro converte a quantidade do XML para kg por `PurchaseFiscalReconciliationRules.KgFactor` (unidade
  sem fator: recusa nomeando produto e unidade). O Confirmar segue o fluxo de hoje: lança no SAP
  (`SapPurchaseInvoicePostService`) ou, para produtor rural em filial que emite contranota, fica só no Siagro e
  aguarda a contranota (7.3).
- **Rascunho do TaxPlus** (`SapIsDraft`): tratado como ainda não lançada, com aviso "Existe um rascunho desta nota no
  SAP (nº …)". O usuário decide com o fiscal [proposta].
- A mesma chave não recebe duas entradas: `RECEIVED_DFES.PurchaseInvoiceDocEntry` + a conferência de chave já existente.

A NF que não chega pela SEFAZ (talão de produtor) continua entrando pelo Documento de Entrada digitado, com a mesma
seção de vínculos (7.2).

### 7.2 Vínculos na entrada

Seção "Cobertura fiscal" do Documento de Entrada (na criação e no detalhe). Por linha da NF, o usuário escolhe:

- o **contrato de compra** (do mesmo fornecedor; `CoverageRequireSameItem` exige mesmo produto);
- as **entregas** cobertas: romaneios de compra (tipos 8/9/10/16/17) alocados naquele contrato, com kg e R$;
- ou **só o contrato**, quando a entrega ainda não existe: o vínculo nasce sem romaneio e o usuário o reparte depois
  entre as entregas (estorna e refaz, ou "Distribuir nas entregas") [proposta].

Sugestão automática: a do `PurchaseFiscalReconciliationService.SuggestAsync` de hoje (romaneios do contrato ainda não cobertos, do
mais antigo para o mais novo), com R$ = kg × (total da linha ÷ kg da linha).

Uma NF pode ter linhas em contratos diferentes, e uma linha pode ser repartida entre contratos (RE2). **O contrato que
vale é o do vínculo.** `PurchaseInvoiceItem.PurchaseContractKey` continua existindo como contrato principal da linha
(sugestão inicial e referência nos relatórios de hoje) e não restringe mais os vínculos: a regra "romaneio alocado no
contrato" passa a olhar o contrato do vínculo [proposta].

### 7.3 Contranota (RE3) e NF de empresa (RE4)

- **Produtor rural em filial que emite contranota** [usuário: "SAPB1 → contranota"]: quem carrega a cobertura é a
  **contranota**. Na entrada da NF do produtor o usuário já escolhe contrato e entregas; essa escolha fica guardada
  como vínculos `Pending` **na linha da contranota** assim que ela é gerada ("Gerar contra-nota", uma por NF do
  produtor, mesmo com vários contratos) e passa a `Active` quando a NF-e da contranota é autorizada — o mesmo evento que já confirma o documento Próprio em
  SAPB1 (fatia 4: Enviada ao SAP → Autorizada, lido do TaxPlus). Enquanto a
  contranota não existe, a escolha fica como **plano de cobertura** do documento do produtor (7.5), que não conta.
  A NF do produtor nunca tem vínculo próprio. "Nunca as duas."
- **Fluxo da contranota** [usuário, 24/12]: a contranota é uma nota de entrada (A/P Invoice, OPCH) no SAP. Pelo XML
  da NF do produtor o Siagro cria o Documento de Entrada, e a contranota é integrada ao SAP e transmitida pelo Siagro,
  como o Documento de Saída. É o fluxo da fatia 4 (02/12): "Dar entrada" cria o documento do produtor (Terceiro, só no
  Siagro) e já gera a contranota Pendente na mesma ação [proposta]; "Emitir NF-e" a lança no SAP e o add-on transmite.
- **Guarda contra duplicidade:** antes de emitir, o Siagro procura no SAP nota de entrada viva com `U_ChaveAcesso` =
  chave do produtor (`LiveByAccessKeyAsync`, já existente). Se achar (contranota que o fiscal emitiu à mão), adota em
  vez de emitir outra, e os vínculos nascem nela.
- **NF de empresa** (não produtor, ou filial que não emite contranota): só vincula; os vínculos ficam na linha da
  própria NF. `Pending` até o documento ser Confirmado (lançado ou adotado no SAP); depois `Active`.

### 7.4 Situação do vínculo (RG1)

| Fato | Efeito |
|---|---|
| Documento de entrada de empresa Confirmado (lançado ou adotado) | `Active` |
| Contranota gerada, NF-e ainda não autorizada | `Pending` |
| Contranota autorizada | `Pending → Active` |
| Contranota rejeitada | continua `Pending` |
| Documento ou contranota cancelado, por qualquer caminho; nota cancelada no SAP; NF cancelada na SEFAZ | `Reversed`, motivo "NF cancelada" |
| Confirmação estornada | `Reversed`, motivo "Confirmação estornada" |

### 7.5 Plano de cobertura

A escolha de contrato e entregas feita antes de existir a linha que vai carregar a cobertura (caso da contranota) é
guardada em `PURCHASE_COVERAGE_PLANS` (linha da NF do produtor, contrato, romaneio opcional, kg, R$). "Gerar
contra-nota" a transforma em vínculos `Pending` da contranota e apaga o plano. Editar o plano é livre; ele não conta em
saldo nenhum [proposta].

## 8. Vínculo de cobertura da compra

### 8.1 Estrutura

`FISCAL_COVERAGE_LINKS` ganha por migration:

| Campo | Conteúdo |
|---|---|
| `Side` | `Sale` (todas as linhas de hoje) ou `Purchase` |
| `PurchaseInvoiceItemKey` | a linha da NF de entrada (ou da contranota) que cobre |
| `PurchaseContractKey` | contrato de compra coberto |
| `StorageTransactionKey` | entrega coberta: o romaneio de compra; nulo no vínculo só de contrato |

`SalesContractKey` e `DeliveryItemKey` passam a aceitar nulo. `CHECK` no banco: `Side = Sale` exige `SalesContractKey`
e `DeliveryItemKey` (`SalesInvoiceItemKey` continua nula no ajuste contábil) e proíbe as de compra; `Side = Purchase` exige `PurchaseInvoiceItemKey` e `PurchaseContractKey` e proíbe as de venda.
`Kind` na parte A: só `Invoice`. `Origin`: `Manual` (escolha do usuário) ou `System` (conversão e troca de contrato).

Toda consulta existente do lado da venda passa a filtrar `Side = Sale` [proposta]; é a principal fonte de regressão e
tem teste próprio por serviço.

### 8.2 Regras

As da venda (5.2 do desenho de 16/12), aplicadas à linha da NF de entrada:

- imutável; alterar é estornar e criar outro;
- teto (RG2): a soma dos vínculos não estornados de uma linha não passa do kg nem do valor da linha (0,001 kg; zero
  centavo; resíduo do R$ no maior vínculo), com trava por linha no banco;
- mesmo produto entre linha, contrato e romaneio (`CoverageRequireSameItem`);
- o romaneio tem de estar alocado no contrato do vínculo, e o sentido NF × romaneio é o da conciliação de hoje;
- continuam recusados: linha de custódia, complemento e o estorno de troca;
- valor = `Total` da linha (quantidade × preço), sem frete, sem Funrural;
- sem teto pelo peso do romaneio (como hoje): a sobra ou falta aparece no saldo.

**Travas de edição.** Com vínculo de compra não estornado, valem as travas que o
`PurchaseFiscalReconciliationCleanupInterceptor` aplica hoje (produto, tipo, emitente, quantidade abaixo do vinculado),
agora lendo `FISCAL_COVERAGE_LINKS`; a troca de contrato da linha deixa de ser travada (7.2). No cancelamento da NF ou
do romaneio o interceptor **estorna** (`Reversed`) em vez de apagar. Como ele não enxerga a configuração, a regra é
pelo dado: olha as duas tabelas, e só há vínculo novo onde a chave foi ligada [proposta].

### 8.3 Estornar e refazer

No detalhe do Documento de Entrada: vínculos vigentes e estornados, saldo da NF em kg e R$, "Estornar vínculo" (motivo
obrigatório; não cancela a NF) e "Vincular saldo". Permissão `FISCAL_COVERAGE_MANAGE`.

### 8.4 Cancelamento

A sincronização de entradas (`SapPurchaseInvoiceSyncService`) já acompanha a nota no SAP; passa a incluir os documentos
adotados. Nota cancelada no SAP ou NF cancelada na SEFAZ (situação 8 do add-on): os vínculos viram `Reversed`, o
documento segue a regra de cancelamento de hoje, e a NF volta a "sem vínculo" na caixa (ou sai dela, se cancelada na
SEFAZ).

### 8.5 Título firme a pagar

Continua acompanhando o vínculo [proposta]: `FinancialDocumentsFirmSyncService` passa a ler os vínculos `Active` de
compra com romaneio (em vez de `PURCHASE_FISCAL_RECONCILIATIONS`), com a mesma proporção de hoje. Vínculo só de
contrato não gera firme. A origem do título continua `PurchaseFiscalReconciliation` (não renomear dado gravado) e o
`OriginKey` é a `Key` do vínculo.

Duas consequências, a conferir pelo usuário [proposta]:
- **Momento:** hoje o firme nasce ao gravar a conciliação, mesmo com a NF de terceiro ainda Pendente. Passa a nascer
  quando o vínculo fica `Active` (documento confirmado; contranota autorizada), que é a RG1.
- **Valor no produtor rural:** o vínculo muda da NF do produtor para a contranota, mas o valor do firme tem de ser o
  mesmo que a regra de hoje daria para aquela NF (total da linha menos o Funrural). O plano confere onde o Funrural
  fica gravado em SAPB1 (o SAP é quem calcula a retenção) antes de escolher a linha de onde o valor sai.

## 9. Conversão da Conciliação Fiscal de Compras

- Conversão: cada linha de `PURCHASE_FISCAL_RECONCILIATIONS` vira um vínculo `Side = Purchase`,
  `Kind = Invoice`, `Origin = System`, com o kg da conciliação e R$ = kg × (total da linha ÷ kg da linha), resíduo no
  maior. **A `Key` é preservada**, para os títulos firmes existentes (`OriginKey`) continuarem ligados. `CreatedAt`
  preservado; `CreatedBy` nulo vira "conversão".
- Situação: `Active` se o documento está Confirmado, `Pending` se não (7.4).
- Contrato: o da linha, quando ela tem contrato e o romaneio está alocado nele; senão, o da alocação do romaneio; com
  mais de uma alocação e linha sem contrato, rateia o kg na proporção das alocações (a `Key` original fica no maior).
- Produtor rural (hoje o vínculo está na NF do produtor): se a NF tem contranota viva, o vínculo vai para a linha
  correspondente da contranota (as linhas são 1:1), `Active` só se ela está autorizada; se não tem contranota, vira
  plano de cobertura (7.5) e o firme daquele vínculo é desfeito pela regra de hoje. A conversão lista esses casos no
  log, com NF e romaneio.
- É um passo idempotente executado ao **ligar a chave** da seção 11 (como o backfill do projeto 1), não uma migration
  de dados: a migration não lê configuração, e em STANDALONE nada pode mudar.
- Com a chave desligada (e em STANDALONE), a conciliação segue exatamente como hoje, na tabela antiga.
- A tabela antiga fica, sem escrita nova, até o projeto 4 [proposta]: não se apaga dado na mesma versão que o converte.
- Com a chave ligada, a tela e as rotas `PurchaseFiscalReconciliation*` continuam, lendo e gravando pela estrutura nova
  ("Remove" passa a estornar com o motivo "Removido na conciliação"). Confirmar/desconfirmar romaneio não mudam.

## 10. Bloqueio da troca (RE8)

"Se a entrega já tiver NF de entrada vinculada, bloquear a troca e pedir o estorno do vínculo antes" [usuário].
Com a chave ligada, recusam quando o romaneio tem vínculo de compra não estornado, listando NF e contrato:

- `PurchaseTransactionsChangeSupplierService` (total e parcial) — hoje a troca total **leva** a NF e os vínculos junto;
  passa a recusar;
- `PurchaseContractsAllocationDeleteService` e a alteração da alocação do romaneio para outro contrato;
- o estorno/exclusão do romaneio.

Mensagem: "O romaneio … tem a NF … vinculada ao contrato …. Estorne o vínculo de cobertura antes de trocar."
Com a chave desligada, o comportamento de hoje.

## 11. Configuração e permissão

Em `SapIntegrationSettings` (tela Integração SAP), nascendo desligado:

- `PurchaseCoverageEnabled` — "Cobertura fiscal de compra". Exige `FiscalCoverageEnabled`.
- `PurchaseCoverageStartDate` — a caixa só carrega documentos a partir dela; o que é anterior segue como hoje.

Ao ligar: converte a conciliação (9) e agenda a carga inicial da caixa. Permissão: a `FISCAL_COVERAGE_MANAGE` existente
cobre dar entrada, vincular e estornar [proposta]. Ver a caixa: item de menu próprio em SAPB1 (migration de menu no
`CommonDbContext`).

## 12. Visão no contrato de compra

Na aba de alocações/entregas do contrato de compra: contratado, entregue (alocado efetivo), **coberto por NF**
(Σ vínculos `Active`), **pendente** (Σ `Pending`) e **saldo** = entregue − coberto, em kg e R$ (R$ do entregue =
kg × preço do contrato; contrato sem preço em R$: saldo só em kg). Por entrega: kg, NFs que a cobrem e saldo. Abre a
lista de NFs com número, chave, tipo, situação e valor rateado (RV7). O consolidado é do projeto 4.

## 13. Verificação

- Unidade (xUnit + InMemory): regras do vínculo de compra, teto, conversão, situação por fato, bloqueios, leitor do
  add-on com fonte falsa, descompactação do XML, adoção (bate/não bate).
- Regressão da venda: suíte inteira; teste por serviço de que `Side = Sale` isola as consultas.
- SQL Server real (cópia local): `CHECK`, índices, trava do teto com duas gravações.
- App com SAP de mentira local: caixa, entrada, vínculos, contranota, troca bloqueada.
- SAP de teste real (`SBO_YOKOTOBI_YJ_TST`), com autorização do usuário: lançamento de uma entrada, adoção de uma
  entrada lançada à mão, contranota. Leitura de linhas de produção do add-on para conferir a caixa: só com autorização.

## 14. Pendências fora desta parte

- Invent: rota de documentos recebidos na API (se vier, troca-se só o leitor da 6.1).
- Partes B e C.

## 15. Ajustes depois do levantamento de código (24/12)

O mapeamento do código para o plano mostrou pontos em que o desenho partia de algo que não existe. Valem estes
ajustes [proposta], que prevalecem sobre as seções anteriores onde houver conflito.

### 15.1 Dois planos

A parte A é executada em dois planos, cada um entregando software que funciona sozinho:

- **A1 — vínculos da compra:** `Side` e colunas de compra na tabela de cobertura; vínculo, estorno e "vincular saldo"
  no Documento de Entrada; a Conciliação Fiscal de Compras lendo e gravando a estrutura nova; conversão ao ligar a
  chave; contranota carregando a cobertura e o plano de cobertura; título firme; bloqueios (RE8); guardas de exclusão;
  chave e data de início; visão no contrato de compra.
- **A2 — caixa e entrada:** leitor do add-on, cópia incremental e tela da caixa; "Dar entrada" pelo XML; adoção da nota
  já lançada no SAP; entrada de produtor gerando a contranota na mesma ação.

### 15.2 Tabela de cobertura (A1)

- O índice único filtrado de hoje (`SalesInvoiceItemKey, DeliveryItemKey, SalesContractKey, ShipmentLoadKey`) ganha
  `AND [Side] = 0` no filtro: no SQL Server nulos são iguais em índice único, e o segundo vínculo de compra de origem
  `System` o violaria. Índice único próprio da compra: (`PurchaseInvoiceItemKey`, `StorageTransactionKey`,
  `PurchaseContractKey`) com `Side = 1 AND Status <> 2 AND Origin = 0`.
- `CHECK` declarado no modelo (`HasCheckConstraint`), não em SQL à mão na migration.
- Das consultas de venda, as que mudam de comportamento com vínculo de compra são: o estorno manual
  (`FiscalCoverageReverseLinkService` acha o dono pelo documento de saída: para compra rodaria sem trava), a trava da
  data de início (`SapIntegrationSettingsService`: `AnyAsync()` global) e a varredura (`FiscalCoverageSweepService`).
  Essas ganham ramo ou filtro por `Side`; as demais já filtram pela linha de saída e seguem iguais.
- Trava: vincular e estornar à mão travam pela chave do Documento de Entrada (a mesma trava de documento da venda,
  `AcquireEmissionLockAsync`, que não espera) e releem depois dela.
- Guardas de exclusão para compra: excluir linha ou Documento de Entrada, contrato de compra ou romaneio com vínculo
  não estornado recusa com mensagem de negócio (as FKs novas são `Restrict` e o vínculo nunca é apagado).

### 15.3 Conciliação, interceptor e exclusões (A1)

- Hoje os vínculos são apagados em três lugares: `Remove`/`Save` com quantidade zero, o
  `PurchaseFiscalReconciliationCleanupInterceptor` e o `FinancialDocumentsFirmUnwind` chamado por
  `PurchaseContractsAllocationDeleteService.ExecuteAsync`. Com a chave ligada os três estornam.
- A recusa da RE8 fica em `PurchaseContractsAllocationDeleteService.ExecuteAsync`, porque cinco cascatas o chamam sem
  passar pelos guardas de `ExecuteWithTransactionAsync`.
- "Confirmação estornada → `Reversed`" é regra nova: hoje estornar a confirmação não mexe em vínculo.
- O interceptor pode ler a configuração (o `FiscalCoverageSyncInterceptor` já lê); decide pela chave, não pelo dado.
- Há dois SQL crus que leem `PURCHASE_FISCAL_RECONCILIATIONS` pelo nome; entram na troca.
- As rotas da conciliação não checam permissão hoje. Com a chave ligada, gravar e remover exigem
  `FISCAL_COVERAGE_MANAGE`; com a chave desligada, como hoje.

### 15.4 Título firme (A1)

Hoje o firme exige o contrato na **linha**, usa o contrato da linha e vale `GrandTotal − FunruralValue` proporcional ao
kg. Passa a usar o **contrato do vínculo**. O valor continua o da regra de hoje; no vínculo que está na contranota, a
base é a linha da NF do produtor (`ProducerInvoiceItemKey`), porque a contranota nasce sem Funrural.

### 15.5 Adoção (A2)

- Não existe adoção de nota avulsa hoje: a nota de entrada digitada no SAP com o mesmo fornecedor, número e série é
  **recusada** como duplicada, e a contranota achada pela chave também. A adoção é método novo.
- Documento adotado é marcado (`SapAdopted`). O Siagro nunca cancela no SAP a nota que não lançou: "Cancelar" recusa
  com "Esta nota foi lançada no SAP pelo fiscal. Cancele-a no SAP; o Siagro acompanha.", e a sincronização segue o
  cancelamento. Estornar a confirmação só desfaz a entrada no Siagro e devolve a NF à caixa.
- Linhas da nota adotada: a leitura de PCH1 mapeada hoje não tem unidade nem preço; a leitura é ampliada.

### 15.6 Caixa e contranota (A2)

- O banco do add-on só tem contexto registrado quando `SAPB1:FiscalAddon = InvOne`; a Yokotobi usa `TaxPlusApi`. O
  leitor da caixa abre a conexão `SapFiscalAddonDB` por conta própria, e a chave de configuração exige que ela exista.
- A empresa do add-on se resolve por `SettingCompany.CompanyDb` = banco do SAP; a filial, pelo CNPJ do destinatário ×
  `Branch.TaxId`.
- A tela `receivedDfes` usa a filial da sessão e o menu dela é só do STANDALONE: em SAPB1 entra item de menu próprio.
- "Gerar contra-nota" exige o documento do produtor Confirmado e a unidade da linha igual à unidade de estoque do
  produto: "Dar entrada" de produtor confirma o documento só no Siagro e então gera a contranota.
- A contranota passa a `Active` pela autorização lida do TaxPlus (com o add-on InvOne não haveria esse retorno para
  nota de entrada).
- No STANDALONE o "Dar entrada" é feito no frontend; em SAPB1 a montagem pelo XML é serviço do backend.
