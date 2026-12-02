# GAC-1226 fase B, fatia 3: entrada de terceiro lançada no SAP pela confirmação

Data: 01/12/2026. Depende das fatias 1 e 2 e do pacote da API do TaxPlus, todos em `main`
(backend `f0afa5d8`, frontend `622f59c`). Só modo SAPB1; o STANDALONE não muda.

## 1. Intenção

Hoje, em SAPB1, o Documento de Entrada de terceiro (nota emitida pelo fornecedor) é digitado no Siagro e a mesma
nota é digitada de novo no SAP. Confirmar o documento no Siagro só muda a situação: não toca o SAP.

Decisões do cliente (01/12/2026):

1. **Lançamento direto.** "Confirmar" cria e efetiva a nota de entrada no SAP na mesma ação.
2. O Siagro **lê de volta o imposto que o SAP calculou** e o guarda no documento. **Não confronta com o XML** do
   fornecedor nesta fase.
3. **Corrigir é estornar e confirmar de novo.**
4. Escopo: **só NF-e de mercadoria** (modelo 55). CT-e, NFS-e, energia e comunicação ficam fora.

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- Em SAPB1, "Confirmar" de um Documento de Entrada de terceiro, NF-e, lança a nota de entrada (OPCH) no SAP com
  número, série, chave e data de emissão do fornecedor.
- O documento mostra o número interno do SAP e o imposto calculado pelo SAP, por linha.
- "Estornar" cancela a nota de entrada no SAP e devolve o documento a Pendente.
- A sincronização acompanha a nota cancelada direto no SAP.
- Falha do SAP fica visível no documento, com a mensagem do SAP, e o documento continua Pendente.

Não objetivos
- Entrada própria (NF-e emitida pela empresa; fatia 4), devolução de compra (fatia 5), complementos.
- CT-e, NFS-e e demais modelos; "Outras compras".
- Confronto do imposto com o XML; cálculo de imposto pelo Siagro em SAPB1; Funrural (não ocorre em nota de
  terceiro na Yokotobi: nenhuma das externas de grãos tem retenção).
- Financeiro: o título a pagar continua nascendo no SAP; os títulos firmes do Siagro (conciliação fiscal) não
  mudam.
- Deploy e versão (só ao final das fatias).

Anti-objetivos
- Duas notas de entrada no SAP para o mesmo documento (reenvio depois de timeout, duplo clique, nova tentativa).
- Lançar no SAP uma nota que já foi digitada lá à mão (transição).
- Documento Confirmado no Siagro sem nota no SAP, ou nota viva no SAP com documento Pendente, sem aviso.
- Qualquer mudança de comportamento no STANDALONE ou no fluxo de venda/devolução das fatias 1 e 2.

## 3. Restrições

- Empresa do SAP para teste: só `SBO_YOKOTOBI_YJ_TST`. Nada em produção.
- Nenhum campo de usuário novo no SAP (`U_ChaveAcesso` já existe em OPCH e pode ser preenchido).
- Toda escrita passa pela guarda existente da Service Layer (`SapServiceLayerOptions.EnsureWritable`).
- Mudança de appsettings exige atualizar o instalador. Esta fatia não prevê chave nova.
- Identificadores em inglês; texto de tela e mensagens em pt-BR.

## 4. Fatos levantados no SAP de teste (leitura, 01/12/2026)

- Nota de terceiro em OPCH: `SeqCode = -2`, `Serial` = número do fornecedor (int), `SeriesStr` = série,
  `Model = 39` (NF-e 55), `U_ChaveAcesso` = chave, `TaxDate` = emissão, `DocDate` = lançamento (diferem).
  É a mesma forma do esboço externo da fatia 2 (`SapSalesReturnDraftBuilder.BuildExternal`).
- Linhas **sem documento base** em 100% das notas de entrada (25 mil em 12 meses); `Usage`, `WhsCode`, preço
  unitário; unidade KG nos grãos; item de grão movimenta estoque (`InvntItem = Y`) e não usa lote.
- Depósito: um por filial nas entradas de grãos (filial 3 → `02`, filial 7 → `07`), igual ao
  `Branch.SapWarehouseCode` já usado na venda.
- Utilizações de grãos em nota de terceiro (filiais 3 e 7): 56 Remessa de Compra (CFOP 1117/2117), 47 Compra
  p/ Revenda (1102/2102), 62 S.F. Compra Futura (1922/2922), 132 Transf. Filiais (1152).
- **Remessa de compra (56) entra com `DocTotal = 0`** embora a linha tenha valor: a utilização tem
  `OUSG.FreeChrgBP = 'Y'` (sem cobrança). É comportamento do SAP; o lançamento contábil é estoque × conta
  transitória.
- Imposto por linha em `PCH4` (tipo, alíquota, base, valor, código); `PCH1.TaxCode` e `PCH1.CFOPCode`.
- Parcelas em `PCH6`; nas amostras, uma parcela, `GroupNum = -1`, `DocDueDate` informado.
- Quase todas as notas nascem de esboço hoje (`OPCH.draftKey` preenchido). Cancelamento vira outra linha
  (`CANCELED = 'C'`), como em OINV/ORIN.
- Nenhum código do Siagro lê ou grava OPCH/PCH1 hoje.

### 4.1 Sondagem que gravou no SAP de teste (01/12/2026, autorizada pelo cliente)

Pela Service Layer, como `manager`, com documentos marcados "TESTE SIAGRO GAC-1226":
1. `POST Drafts` com `DocObjectCode = "oPurchaseInvoices"`, `SequenceCode -2`, `SequenceSerial`, `SeriesString`,
   `SequenceModel "39"`, `TaxDate`, `U_ChaveAcesso`, `TaxExtension` e uma linha com preço, utilização 47 e
   depósito `02`: **aceito** (esboço 131430). A resposta traz `DocTotal`, `DocObjectCode` e, por linha,
   `TaxCode` ("1102-F01") e `CFOPCode` ("1102").
2. `DraftsService_SaveDraftToDocument`: 204; nasceu a OPCH 139120 com `draftKey = 131430`, `Comments`
   preservado (começa por "SIAGRO <ref>"), esboço `bost_Close`. O add-on fiscal **não criou processo** (nota de
   terceiro). `GET PurchaseInvoices?$filter=contains(Comments,'SIAGRO <ref>')` acha a nota.
3. **Data de lançamento retroativa aceita:** `DocDate` = ontem, `TaxDate` = três dias atrás.
4. Utilização 56 (remessa): esboço com `DocTotal = 0`, linha com `LineTotal` cheio, `TaxCode` "1117-F01".
5. **Número repetido do mesmo fornecedor: o SAP ACEITA** (esboço 131431 → OPCH 139121, mesmo número, série e
   chave). Não há trava no SAP: a de 6.2 (passo 2) é a única.
6. `POST PurchaseInvoices(n)/Cancel`: 204; repetido → 400 código -5002; `Cancelled = tYES`. O estorno vira outra
   linha (`CANCELED = 'C'`, `draftKey` nulo, mesmo `Comments`), como em OINV/ORIN.
7. Por SQL depois de efetivar: `PCH1.TaxCode`, `CFOPCode`, `CSTCode` (ICMS), `CSTfPIS`, `CSTfCOFINS`; `PCH4` com
   uma linha por imposto (ICMS, IPI, PIS, COFINS: alíquota, base, valor).
Sobras na base de teste: OPCH 139120 e 139121 canceladas (estornos 139122 e 139123), número 992115 série 7 do
fornecedor F022920. Unidade: 100% das linhas de grãos em KG (`OITM.InvntryUom = KG`, sem grupo de unidades).
Hábito: em 38% das notas de terceiro das filiais 3 e 7 a data de lançamento é anterior ao dia da digitação.

## 5. Abordagens consideradas

A. **Esboço e efetivação imediata, na mesma ação** (escolhida). Reaproveita o caminho da nota do cliente da
   fatia 2: registro do pedido com referência, busca por referência depois de timeout, conferência pelo
   `draftKey`, limpeza de esboço órfão. O esboço é o que dá a proteção contra duplicidade quando o SAP não
   responde.
B. `POST PurchaseInvoices` direto, sem esboço. Mais curto, mas sem o ponto intermediário: um timeout deixa a
   dúvida "criou ou não" sem esboço para apagar, e a proteção teria de ser refeita do zero.
C. Esboço para o Fiscal conferir e efetivar no SAP. Descartada pelo cliente (quer lançamento direto).

## 6. Comportamento

### 6.1 Quando o Siagro lança no SAP

Documento de Entrada **acompanhado** = modo SAPB1 **e** `IssuerType = ThirdParty` **e** `InvoiceType = Normal`
**e** `TaxDocumentKind = Nfe` **e** a filial ligada (mesma chave da venda: `Branch.IssuesNfe`, empresa padrão do
deploy, `Branch.SapWarehouseCode` preenchido; a sequência de NF da filial não é exigida, pois a nota é externa).
Os demais documentos continuam exatamente como hoje (confirmar só muda a situação).

Documento confirmado antes de a filial ser ligada, ou antes do deploy, não é acompanhado: não ganha nota no SAP
nem é tocado pela sincronização.

### 6.2 Confirmar

Ordem, sob a trava do documento (`nfe:{Key}`, a mesma da venda):
1. Validações do Siagro que já existem, mais as do lançamento: número, série e chave preenchidos; chave com 44
   dígitos, dígito verificador certo, modelo 55, e número/série/CNPJ da chave batendo com o documento e com o
   fornecedor (reuso do validador de chave da fatia 2); data de emissão não posterior a hoje; toda linha com
   item, quantidade, preço e utilização.
2. **Duplicidade no SAP:** procurar em OPCH nota viva do mesmo fornecedor com o mesmo número, série e modelo.
   Se existir e não for deste documento, recusar: "A nota <número>/<série> deste fornecedor já está lançada no
   SAP (nota de entrada <DocNum>)." (leitura por SQL.) **Decisão do cliente (01/12): recusar, sem adotar.** O
   documento fica Pendente até alguém cancelar a nota no SAP (e então confirmar) ou cancelar o documento no
   Siagro. A procura ignora notas canceladas e as linhas de estorno.
3. Criar o esboço (seção 7) e conferir o total devolvido pelo SAP com o do Siagro (tolerância R$ 0,01). Quando
   todas as linhas usam utilização sem cobrança (`OUSG.FreeChrgBP = 'Y'`), o total esperado do SAP é zero e a
   conferência compara a soma das linhas. Divergência: apagar o esboço e recusar com os dois valores.
4. Efetivar o esboço.
5. Ler de volta e gravar no documento: `SapDocEntry`, número do documento no SAP, e por linha CFOP, código de
   imposto e os valores de ICMS, PIS e COFINS (base, alíquota, valor), de `PCH1`/`PCH4`.
6. Situação `Confirmed`.

Falha:
- SAP recusa a criação ou a efetivação: o documento continua Pendente; a mensagem do SAP aparece na tela e fica
  no documento (faixa de erro, como na venda). Esboço que tenha ficado é apagado; se não der para apagar, fica
  para a limpeza de órfãos.
- SAP não responde (timeout): o pedido fica "incerto". A próxima tentativa de Confirmar primeiro procura a nota
  e o esboço pela referência e pelo `draftKey`: achou a nota → adota e conclui; achou só o esboço aberto →
  efetiva; não achou nada → espera o tempo mínimo já usado na venda antes de criar outro.
- A nota foi efetivada no SAP mas a gravação no Siagro falhou: a tentativa seguinte adota a nota (mesma regra).

### 6.3 Estornar

1. Regras do Siagro que já existem.
2. Documento acompanhado com `SapDocEntry`: cancelar a nota de entrada no SAP
   (`PurchaseInvoices(n)/Cancel`). Recusa do SAP (por exemplo, título já pago): o estorno não acontece e a
   mensagem do SAP aparece. Resposta "já cancelada" (-5002) conta como sucesso depois de conferir.
3. Limpar no documento `SapDocEntry`, o esboço e o imposto lido do SAP; situação `Pending`.

Depois de estornado, o documento pode ser editado e confirmado de novo, gerando outra nota no SAP.

### 6.4 Cancelar e excluir

- Cancelar um documento acompanhado e Confirmado: mesmo passo do estorno no SAP, depois o cancelamento no
  Siagro. Cancelar um Pendente não toca o SAP.
- Excluir só existe para Pendente; se houver esboço aberto do documento (resto de tentativa), apaga-o.

### 6.5 Edição

Documento Confirmado já não é editável hoje. Nada muda. Em Pendente, os campos do SAP (`Sap*`, imposto lido)
não são graváveis pelo cliente (PATCH restaura).

### 6.6 Sincronização (monitor)

A rodada existente passa a olhar também os Documentos de Entrada acompanhados:
- Nota de entrada **cancelada no SAP** com o documento Confirmado: o documento volta a **Pendente**, com aviso
  visível "A nota de entrada foi cancelada no SAP em <data>: confira e confirme de novo, ou cancele o
  documento." Equivale a um estorno feito por fora (**decisão do cliente, 01/12**). Passa pelas mesmas regras do
  Estornar, sem chamar o SAP; se alguma recusar (mês do estoque fiscal fechado, por exemplo), o documento
  **continua Confirmado** e fica só o aviso, com o motivo, repetido a cada rodada até resolver.
- Pedido incerto antigo: procura a nota pelo `draftKey`/referência e adota; esboço órfão vai para a limpeza
  existente, que passa a conhecer o tipo novo.
- "Atualizar situação" no documento executa o mesmo para um documento só.

## 7. O que vai para o SAP

Esboço `oPurchaseInvoices`:
- `CardCode` do fornecedor; filial (`BPL_IDAssignedToInvoice` = código da filial).
- `DocDate` = data de entrada do documento (`PostingDate`), que é a que o estoque fiscal do Siagro usa; `TaxDate` =
  data de emissão; `DocDueDate` = data de entrada quando não houver condição. Período fechado no SAP: o SAP
  recusa e a mensagem aparece. (Decisão do desenho; a Yokotobi já lança com data retroativa.)
- `SequenceCode = -2`, `SequenceSerial` = número (int), `SeriesString` = série sem zeros à esquerda,
  `SequenceModel = "39"`, `U_ChaveAcesso` = chave.
- `PaymentGroupCode` = condição de pagamento do documento, quando preenchida; em branco, o SAP usa a do
  fornecedor.
- `Comments` = "SIAGRO <referência> DOC <número do Documento de Entrada>" (é por onde o Siagro reencontra).
- Transporte (`TaxExtension`): incoterms pelo tipo de frete, transportadora, veículo, pesos bruto e líquido do
  documento, pelos mesmos campos da venda.
- Linhas: item, quantidade, preço unitário, utilização (`UsageCode` da linha, que em SAPB1 é o código do OUSG),
  depósito da filial. Sem documento base.
- **Unidade:** a unidade da linha precisa ser a unidade de estoque do item no SAP (`OITM.InvntryUom`; KG nos
  grãos). Diferente (nota em TON ou SC vinda do XML): o Confirmar recusa pedindo para ajustar quantidade e preço
  para a unidade de estoque — a conferência de total não pega esse erro. (Decisão do desenho.)
- Frete, seguro, desconto e outras despesas da linha do Siagro: **fora desta fatia**; documento com algum
  desses valores diferente de zero é recusado no Confirmar com mensagem ("lance esta nota no SAP"), porque o
  esboço atual não tem esses campos e o total não bateria. (Decisão do desenho.)

## 8. Mudanças no Siagro

Backend
- `PurchaseInvoice`: colunas novas `SapDraftEntry`, `SapDocEntry`, `SapDocNum`, `SapPendingReason` e
  `SapPendingAt` (aviso da sincronização). Índice único filtrado em `SapDocEntry` (documento vivo). Uma
  migration (AppDbContext).
- Linha: guarda o código de imposto do SAP (coluna nova `SapTaxCode`); CFOP e valores de ICMS/PIS/COFINS usam
  os campos que já existem.
- `SapMarketingDocument` ganha `PurchaseInvoice` (entidade `PurchaseInvoices`, objeto `oPurchaseInvoices`,
  tabela OPCH); todo `switch`/ternário de dois tipos passa a tratar o terceiro explicitamente (lista no
  levantamento: registro de pedidos, busca por `draftKey`, cliente da Service Layer, limpeza de órfãos,
  sincronização). O TaxPlus não se aplica à nota de terceiro.
- `SapRequestDocumentType` ganha `PurchaseInvoice`; o registro de pedidos e "último erro" passam a servir ao
  Documento de Entrada.
- Leitura por SQL de OPCH/PCH1/PCH4 (entidades novas no contexto do SAP, só leitura).
- Porta nova no fluxo de compra, no molde da venda (`IPurchaseInvoiceErpDocument`, com implementação SAP e
  implementação nula para STANDALONE), chamada por Confirmar, Estornar, Cancelar e Excluir dentro de uma
  transação — o Confirmar de compra hoje não abre transação.
- Montador do esboço de entrada (`SapPurchaseInvoiceDraftBuilder`) e serviço de lançamento, reutilizando o
  núcleo de criação/efetivação/adoção da fatia 2 (extraindo o que for comum, sem copiar).
- Sincronização: ramo novo para o Documento de Entrada.

Frontend (Documento de Entrada, só em SAPB1)
- Detalhe: mostra "Nota no SAP: <DocNum>" e a faixa de erro/aviso; botão "Atualizar situação"; o imposto lido
  aparece nos campos de tributo já existentes da linha.
- Mensagens de Confirmar/Estornar dizem que a nota foi lançada/cancelada no SAP.
- Nada muda nas telas em STANDALONE.

## 9. Verificação

- Testes de unidade com a Service Layer falsa: payload, cada falha da seção 6.2, idempotência (nunca duas
  notas), estorno, sincronização; STANDALONE e venda inalterados.
- Navegador em SAPB1 contra `SBO_YOKOTOBI_YJ_TST`: confirmar compra p/ revenda e remessa de compra, ver a nota
  e o imposto no SAP e no Siagro, estornar, confirmar de novo, cancelar no SAP e ver o documento voltar a
  Pendente, nota duplicada recusada. Prints enviados ao cliente.

## 10. Em aberto / riscos

- Imposto calculado pelo SAP pode diferir da nota do fornecedor; nesta fase ninguém compara (decisão do
  cliente).
- Estorno recusado pelo SAP quando o título já foi pago ou o período está fechado: o documento fica Confirmado
  até resolver no SAP.
- Transição: enquanto as duas formas convivem, a trava de duplicidade (6.2, passo 2) é a única proteção contra
  lançar duas vezes.
- Nota do produtor (contra-nota) e o vínculo "REF. A NF … REF. A VF …" que a Yokotobi escreve no comentário da
  remessa: não reproduzido; o comentário leva só a referência do Siagro.

## 11. O que mudou na execução e o que foi verificado no SAP real (01/12/2026)

Decisões tomadas durante a execução (prevalecem sobre o texto acima onde divergirem):
- **Esboço que sobrou de tentativa anterior nunca é efetivado** (o §6.2 dizia "achou só o esboço aberto → efetiva"): é sempre apagado com a guarda (procura a nota por referência e por `draftKey` antes e depois do DELETE) e recriado do documento atual, porque o documento é editável enquanto Pendente e a nota no SAP é irreversível.
- **Nota adotada é conferida** por número, série, fornecedor, chave de acesso e linha a linha (item, quantidade com tolerância de 0,005, total com R$ 0,01), e não pode estar vinculada a outro documento.
- **A sincronização e o "Atualizar situação" só adotam**, nunca lançam nota nova; a sincronização só estorna se o documento ainda aponta a nota que ela viu cancelada.
- **Cancelar ou Excluir um documento Pendente com nota viva de tentativa anterior é recusado.**
- **Com tentativa em aberto** (nota viva, esboço aberto ou pedido incerto recente), emissor, tipo, modelo e filial do documento Pendente não podem ser alterados.
- **Validador da chave:** o da compra (`SupplierNfeKeyGuard`, aceita CPF de produtor), não o da fatia 2.
- **CST do ICMS:** o SAP devolve "<origem>.<CST>" ("0.51"); o Siagro grava o CST com dois dígitos e a origem em `GoodsOrigin`, como nos demais fluxos. Texto ou número lido do SAP que não caiba na coluna fica vazio e o documento confirma com aviso.
- **Natureza da linha em SAPB1:** as telas de Incluir/Editar passaram a oferecer a natureza (utilizações do SAP) para o tipo acompanhado; o Detalhe dá acesso só de leitura aos tributos da linha. O servidor grava o nome da utilização.
- **Limpeza de esboços órfãos:** toma a trava do documento; apaga, depois de 15 minutos, também o esboço do Siagro cujo comentário ou fornecedor foi editado no SAP, desde que a conferência pelo `draftKey` esteja disponível.

Verificado no navegador contra `SBO_YOKOTOBI_YJ_TST` (evidências em `integracao nfe sap\teste-2026-12-01-entrada-terceiro-sapb1\`):
- Compra p/ revenda (utilização 47): DE000014 → OPCH 139126; CFOP 1102, CST 51, origem 0, código de imposto 1102-F01.
- Remessa de compra (56): DE000015 → OPCH 139127, total zero no SAP aceito; CFOP 1117.
- Estornar (139126 cancelada), editar para 120 KG e confirmar de novo: nota nova 139129, total 150,00; Cancelar documento confirmado (139129 cancelada).
- Duplicidade: mesma nota já lançada → recusa citando a nota, sem chamada ao SAP.
- Recusas antes do SAP: dígito verificador, unidade diferente da de estoque, frete na linha.
- Filial desligada: confirma como antes, sem nota.
- Adoção: DE000008 e DE000009, que tinham ficado Pendentes com as notas 139124 e 139125 vivas, foram confirmados pela sincronização adotando as notas, sem criar outra.
- Nota cancelada direto no SAP (139127): a sincronização devolveu o DE000015 a Pendente com o aviso; confirmar de novo criou nota nova (139132), depois estornada.
- Regressão em STANDALONE (cópia da CEAGUI): nenhum elemento do SAP, textos antigos, nenhuma chamada nova, fluxo de confirmar/estornar/cancelar inalterado.

Não exercitado no SAP real: adoção pelo Confirmar do usuário (a sincronização adotou antes); SAP recusando o cancelamento (título pago, período fechado); SAP sem resposta; nota com várias linhas e nota mista (56 + 47); faixa de erro técnico na tela.

Para a implantação: a chave que liga é a mesma da venda (filial já ligada passa a lançar entrada no primeiro Confirmar depois do deploy); Pendentes cuja nota já foi digitada no SAP ficam inconfirmáveis (confirmar antes do deploy); o Fiscal não pode corrigir cancelando e redigitando a nota no SAP; a rodada da compra só roda com a sincronização ligada. Pendências para as próximas fatias: dividir `SapPurchaseInvoicePostService`; um `ConfirmAfterNfe` sem trava para a entrada própria; janela e índice para o trabalho por rodada da sincronização.
