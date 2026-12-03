# GAC-1226 fase B, fatia 4: contra-nota do produtor emitida pelo SAP

Data: 02/12/2026. Depende das fatias 1 a 3 e do pacote da API do TaxPlus, todos em `main` (backend `eb9e2e35`,
frontend `9c29f2c`). Só modo SAPB1; o STANDALONE não muda.

## 1. Intenção

Na Yokotobi toda entrada própria de grão é **contra-nota**: o produtor rural já emitiu a nota dele, e a empresa
emite uma NF-e de entrada que a referencia. Hoje essa contra-nota é digitada no SAP e transmitida pelo add-on
fiscal (TaxPlus/InvOne). No Siagro, em SAPB1, um documento Próprio confirma localmente e não chega ao SAP.

No STANDALONE (CEAGUI) o fluxo já existe: a nota do produtor entra como Documento de Entrada **Terceiro**,
"Gerar contra-nota" cria o documento **Próprio** que aponta para ela (`ProducerInvoiceKey`), e "Emitir NF-e"
transmite; a autorização confirma o documento.

Decisões do cliente (02/12/2026):

1. **Operação igual ao STANDALONE.** O documento Próprio fica Pendente; "Emitir NF-e" cria a contra-nota no SAP;
   o add-on transmite sozinho; a autorização confirma o documento no Siagro.
2. **Só a contra-nota vai para o SAP.** A nota do produtor entra no Siagro como Terceiro e **fica só no
   Siagro** (não é lançada no SAP pela fatia 3).
3. **Contra-nota é regra de filial.** Emitem contra-nota Pilar, Itaberá, Shangrilá e Arapoti; **não emitem Loja,
   Sorriso e Uberlândia**. Nas filiais que não emitem, e para fornecedor que não é produtor rural (outra
   cerealista, por exemplo), a nota de Terceiro é lançada no SAP como na fatia 3 e não há contra-nota.
4. **O SAP escolhe o código de imposto** pela utilização (o Siagro não manda `TaxCode`).
5. **Retenção (Funrural/Senar):** o Siagro manda só os códigos de retenção, sugeridos pela **última contra-nota do
   produtor no SAP**; o SAP calcula base e valor e grava a `PCH5` (é dela que sai o REINF).
6. **Payload da seção 7 aprovado** pelo cliente (02/12/2026). O cliente delegou as decisões restantes do desenho
   e da implementação (marcadas "decisão do desenho") e confere o código depois.

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- Em SAPB1, "Gerar contra-nota" a partir da nota do produtor (Terceiro, confirmada, só no Siagro).
- "Emitir NF-e" da contra-nota cria a nota de entrada (OPCH) no SAP, na sequência própria da filial, com a chave
  do produtor em `U_ChaveAcesso` e os códigos de retenção por linha.
- O Siagro acompanha a NF-e (Enviada ao SAP → Autorizada ou Rejeitada), confirma o documento na autorização e
  baixa XML e DANFE pela API do TaxPlus.
- "Cancelar NF-e" no Siagro cancela a NF-e pelo TaxPlus e a nota no SAP, como na venda.
- A nota do produtor confirmada em SAPB1 não vai para o SAP quando o parceiro é produtor rural **e** a filial
  emite contra-nota.

Não objetivos
- Entrada própria que não é contra-nota (complemento, devolução de compra: fatia 5), CT-e, outras compras.
- O Siagro calcular imposto ou o valor da retenção em SAPB1.
- Carta de correção e inutilização pelo Siagro.
- Mudar a configuração fiscal do SAP (códigos de imposto das utilizações: tarefa da consultoria, seção 10).
- Deploy e versão (só ao final das fatias).

Anti-objetivos
- Duas notas no SAP para o mesmo grão (nota do produtor lançada como externa **e** contra-nota).
- Duas contra-notas no SAP para o mesmo documento (timeout, duplo clique, nova tentativa).
- Documento Confirmado sem NF-e autorizada, ou NF-e autorizada com documento Pendente, sem aviso.
- Qualquer mudança no STANDALONE ou nos fluxos das fatias 1 a 3 fora do ponto da seção 6.1.

## 3. Restrições

- Empresa do SAP para teste: só `SBO_YOKOTOBI_YJ_TST`. Nada em produção.
- Nenhum campo de usuário novo no SAP. `U_ChaveAcesso` já existe.
- Toda escrita passa pela guarda da Service Layer (`SapServiceLayerOptions.EnsureWritable`).
- Mudança de appsettings exige atualizar o instalador. Esta fatia não prevê chave nova (a configuração nova fica
  no banco, tela "Integração SAP").
- A SEFAZ de homologação confere se a chave referenciada existe (rejeição 267): teste real só referenciando uma
  NF-e que exista em homologação.
- Identificadores em inglês; texto de tela e mensagens em pt-BR.

## 4. Fatos levantados no SAP de teste (02/12/2026)

Leitura por SQL:
- Contra-notas por filial (desde 01/2025, vivas): Pilar (filial 3, SP, sequência 44 "NFe-P2") 13.719, em uso;
  Shangrilá (filial 6, SP, sequência 41 "NFe-Sh") 865, desde 18/02/2026; Arapoti (filial 7, PR, sequência 52
  "NFe-Ar") 555, última em 14/09/2026. Itaberá (filial 4) emite segundo o cliente, sem contra-nota no teste. Loja,
  Sorriso e Uberlândia não emitem. Modelo 39. Das contra-notas de 2026 nas sequências 44/52, só 4 têm nota
  externa viva com a mesma chave: **a Yokotobi lança só a contra-nota**.
- A sequência própria é a mesma da venda na filial (OINV e OPCH usam a mesma por filial):
  `Branch.SapNfSequenceCode` serve.
- `U_ChaveAcesso` = chave da NF-e do produtor; `TaxDate` = data da nota do produtor (anterior a `DocDate` em 2/3
  das notas); `Comments` no formato "REF. A NF <n> DO DIA <dd/mm/aaaa>."
- **Produtor rural = grupo do parceiro no SAP** 112 "PROD RURAL 1,63%", 113 "PROD RURAL 0,2%" ou 114 "PROD
  RURAL/AGRO 0,25". 652 dos 667 parceiros das contra-notas estão em 112/113. Cerealistas e demais empresas estão
  em 101 FORNECEDORES, 110 PJ GERAL e 111 SIMPLES NACIONAL (16.023 notas externas em 2026). As 38 notas externas
  de produtor rural em 2026 são todas da Shangrilá, de 12 a 18/02: a semana em que ela passou a emitir
  contra-nota (transição, não exceção recorrente).
- **O grupo não define a retenção:** no grupo 112, desde 06/2026, 812 contra-notas retiveram só E009 e 483
  retiveram E008+E009+E010. 381 de 407 produtores usaram sempre o mesmo conjunto; 26 alternaram.
- Códigos de retenção: E008 1,32%, E009 0,2%, E010 0,11% (E008+E009+E010 = 1,63%), E026 0,25%.
- Utilizações nas contra-notas (desde 06/2026): 56 remessa de compra (2.095, praticamente sem retenção),
  146 compra p/ exportação (696), 47 revenda (606), 62 compra futura / simples faturamento (288), 54 (18); todas
  essas, menos a 56, com retenção.
- O cadastro do parceiro no SAP não tem retenção (WTLiable N, sem CRD4): sem o Siagro mandar os códigos, o SAP
  aplica só o padrão da empresa (E009).

Sondagem com gravação (autorizada, documentos "TESTE SIAGRO GAC-1226"):
- Esboço `oPurchaseInvoices` com `SequenceCode 44`, `U_ChaveAcesso`, `TaxDate`, linha com utilização e depósito →
  efetivação → o add-on transmitiu sozinho em 5 a 10 s → autorizada em homologação (NF 198247, OPCH 139138);
  XML e DANFE pela API (`consultar/xml`, `consultar/pdf`); cancelada pela API (`cancelar`, status 8 → 10) e depois
  `PurchaseInvoices(n)/Cancel` (204). Lote TaxPlus = entidade (`93` no teste) + `18` + DocEntry.
- **Retenção:** a do cabeçalho (`WithholdingTaxDataCollection`) é ignorada; só funciona por linha
  (`DocumentLines[].WithholdingTaxLines: [{"WTCode": ...}]`); cabeçalho e linha juntos dão -5002. Linha de
  remessa (56) precisa de `"WTLiable": "tNO"`, senão leva E009 e o total fica negativo. `WTAmount` e
  `TaxableAmount` mandados são aceitos sem conferência; `Rate` é ignorado. Mandando só os códigos, **o esboço já
  volta com a retenção calculada** (E008+E009+E010 sobre R$ 125: `WTAmount` 2,04, `DocTotal` 122,96). Efetivada,
  a `PCH5` é gravada pelo SAP como numa nota digitada (OPCH 139138, NF 198247: E008 1,32% base 125,00 valor 1,65;
  E009 0,20% valor 0,25; E010 0,11% valor 0,14; `Category` I, `BaseType` G; chave da `PCH5` = `AbsEntry` +
  `LineNum`). O documento de cancelamento (139139, `CANCELED = 'C'`) copia a `PCH5` com `BaseAbsEnt` = 139138.
- XML autorizado: finNFe 1, tpNF 0, `refNFe` = chave do produtor, natOp do SAP, CST ICMS 51.
- Códigos de imposto atuais das utilizações de compra (1102-F01, 1501-F01 ...) não têm IBS/CBS e a homologação
  rejeita (1115); a produção ainda autoriza. Os `RTE-*` têm.

## 5. Abordagens consideradas

1. **Igual ao STANDALONE** (escolhida). Documento Pendente; "Emitir NF-e" cria e efetiva a contra-nota no SAP; a
   autorização volta pela sincronização e confirma. Reaproveita o lançamento da fatia 3 (esboço + efetivação +
   adoção) e o retorno da venda (fatia 1 + API do TaxPlus).
2. Confirmar primeiro e emitir depois, como na venda. Em SAPB1 dá quase no mesmo (o add-on transmite sozinho),
   mas a entrada passaria a funcionar diferente do STANDALONE.
3. Só o esboço, para o Fiscal adicionar no SAP. A emissão continuaria manual no SAP.

Sobre a nota do produtor: (a) **fica só no Siagro como Terceiro** (escolhida, mantém o elo nota ↔ contra-nota do
STANDALONE); (b) contra-nota digitada direto com chave e data do produtor, sem documento de Terceiro (descartada).

Retenção: (a) **o Siagro escolhe os códigos, o SAP calcula** (escolhida: com base no total da nota, mandar o
valor não acrescenta nada e abre espaço a um valor errado que o SAP não confere); (b) o Siagro manda também o
valor e a base (possível, a sondagem provou; não adotado). Sugestão dos códigos: (i) **última contra-nota do
produtor no SAP** (escolhida); (ii) tabela grupo → códigos (descartada: o grupo não define a retenção, seção 4);
(iii) a consultoria cadastrar a retenção em cada produtor (`CRD4`, `WTLiable`) e o SAP preencher sozinho
(descartada: mais de 3 mil cadastros e não cobre quem alterna de conjunto).

## 6. Comportamento

### 6.1 Nota do produtor em SAPB1 (mudança na fatia 3)

Duas configurações novas, só SAPB1:
- **Filial:** marca "Emite contra-nota de produtor" (`Branch.IssuesProducerCounterNote`) no cadastro de filiais,
  junto dos campos do SAP que já existem lá. Valores da Yokotobi, feitos na tela após o deploy: ligada em Pilar,
  Itaberá, Shangrilá e Arapoti; desligada em Loja, Sorriso e Uberlândia.
- **Grupos de produtor rural:** lista de grupos de parceiro do SAP na tela "Integração SAP"
  (`SapIntegrationSettings.RuralProducerGroupCodes`, escolhidos da lista de `OCRG` de fornecedores). Valor da
  Yokotobi: 112, 113 e 114.

Documento de Terceiro cuja filial **emite contra-nota** e cujo parceiro está num **grupo de produtor rural**
**não é lançado no SAP** ao confirmar: confirma só no Siagro, como os documentos não acompanhados. O predicado da
fatia 3 (`PurchaseInvoiceSapTracking.IsTrackedKind` e o `PostsOnConfirmAsync`) passa a excluí-lo. Qualquer outro
Terceiro (filial que não emite, cerealista, empresa) segue a fatia 3 sem mudança.

A decisão é tomada no Confirmar (lê a marca da filial e o grupo do parceiro naquele momento). Documento já lançado no SAP continua
acompanhado pela sincronização da fatia 3 como hoje, mesmo que o grupo do parceiro mude depois. (Decisão do
desenho.)

### 6.2 Gerar contra-nota em SAPB1

O "Gerar contra-nota" existente (`PurchaseInvoicesCounterNoteCreateService`) passa a valer em SAPB1 quando a
filial da nota do produtor está ligada para emissão (`NfeIssuanceGate.IsActiveAsync`: SAPB1, empresa padrão,
`Branch.IssuesNfe`, `SapNfSequenceCode` e `SapWarehouseCode` preenchidos) **e** emite contra-nota
(`IssuesProducerCounterNote`). Regras atuais mantidas (Terceiro,
Normal, Confirmada, NF-e com chave de 44 dígitos, uma contra-nota válida por nota) e uma nova: a nota do produtor
**não pode estar lançada no SAP** (`SapDocEntry` vazio), senão a contra-nota duplicaria a entrada: "Esta nota já
está lançada no SAP (nota de entrada <DocNum>): a contra-nota duplicaria a entrada."

Diferenças em SAPB1 (decisões do desenho):
- **Utilização:** a marca "permite contra-nota" (`Usage.AllowsCounterNote`) só existe na natureza do STANDALONE; em
  SAPB1 a linha usa a utilização do SAP (`OUSG`), sem essa marca. Em SAPB1 não há restrição por utilização (a
  Yokotobi usa 56, 146, 47, 62 e 54).
- **CFOP na nota do produtor:** não é exigido em SAPB1 (ninguém calcula imposto da nota do produtor, que não vai ao
  SAP). A CFOP da contra-nota vem do SAP na emissão.
- **Unidade:** linha da nota do produtor cuja unidade não é a unidade de estoque do item no SAP é recusada já no
  "Gerar contra-nota" (a contra-nota copia a unidade e a linha fica travada; a conversão não entra nesta fatia).
- Como no STANDALONE, a contra-nota é só o documento fiscal: contrato e financeiro do Siagro continuam na nota do
  produtor. O título a pagar no SAP nasce da contra-nota no SAP (é o que acontece hoje).

Em SAPB1 a contra-nota nasce sem imposto calculado pelo Siagro (o SAP calcula) e com a **retenção sugerida**
(seção 6.4) a partir da última contra-nota do produtor no SAP.

### 6.3 Emitir NF-e

Contra-nota **acompanhada** = SAPB1 **e** `IssuerType = Own` **e** `InvoiceType = Normal` **e**
`TaxDocumentKind = Nfe` **e** `ProducerInvoiceKey` preenchido **e** filial ligada (`NfeIssuanceGate.IsActiveAsync`).
Outros documentos Próprios em SAPB1 continuam como hoje (confirmam localmente).

"Emitir NF-e" em SAPB1 (sem escolha de série: a sequência é a do SAP), sob a trava `nfe:{Key}`:
1. Pré-condições: documento Pendente; `NfeStatus` Nenhuma; sem nota viva no SAP para o documento; nota do
   produtor Confirmada, com chave de 44 dígitos e sem `SapDocEntry`; retenção escolhida (seção 6.4); toda linha
   com item, quantidade, preço e utilização; unidade da linha = unidade de estoque do item no SAP; sem frete,
   seguro, desconto ou outras despesas na linha (mesmas recusas da fatia 3); mês do estoque fiscal aberto.
2. Tentativa anterior: mesma regra da fatia 3 (procura nota pela referência e pelo `draftKey`; nota achada e
   conferida → adota; esboço que sobrou → apaga e recria; pedido incerto recente → espera).
3. Cria o esboço (seção 7) e confere o total (seção 7, último item). Divergência: apaga o esboço e recusa com os
   dois valores.
4. Efetiva o esboço; localiza a nota pela referência.
5. Grava `SapDocEntry`, `SapDocNum`, número (`SequenceSerial`) e série (`SeriesString`) em `TaxDocumentNumber`/
   `TaxDocumentSeries`, imposto por linha lido de `PCH1`/`PCH4` (mesma leitura da fatia 3), a retenção lida de
   `PCH5` (seção 6.4), `NfeStatus = Processing` e o motivo "Nota enviada ao SAP. Aguardando autorização." O
   documento **continua Pendente**.
6. Logo depois tenta uma leitura da situação (como a venda).

Falha do SAP na criação ou efetivação: documento Pendente, `NfeStatus` Nenhuma, mensagem do SAP na faixa de erro
(registro de pedidos, como nas fatias anteriores).

### 6.4 Retenção

No documento (contra-nota em SAPB1), campo **"Retenção (SAP)"**:
- Preenchido ao gerar a contra-nota com os códigos da **última contra-nota viva do produtor no SAP** (OPCH de
  `CardCode` igual, `CANCELED = 'N'`, sequência de contra-nota de qualquer filial = `SapNfSequenceCode` das filiais
  que emitem contra-nota, a de maior `DocDate`/`DocEntry`; códigos da `PCH5`). Contra-nota anterior sem retenção
  → sugere "Sem retenção". Produtor sem contra-nota no SAP → vazio. (Decisão do desenho: o histórico vale entre
  filiais.)
- Editável enquanto o documento está Pendente e sem nota no SAP: escolha múltipla dos códigos de retenção
  ativos do SAP (`OWHT`, mostrando código, nome e alíquota) ou "Sem retenção".
- Guardado como os códigos escolhidos (`SapWithholdingCodes`, texto "E008,E009,E010"; marcador `NONE` para "Sem
  retenção"; vazio = não escolhido).
- Vazio bloqueia o "Emitir NF-e": "Escolha a retenção (SAP) da contra-nota."
- Falha de leitura do SAP ao sugerir não impede gerar a contra-nota: o campo fica vazio.

Na emissão, cada linha leva `WithholdingTaxLines` com os códigos escolhidos, exceto linhas cuja utilização é sem
cobrança (`OUSG.FreeChrgBP = 'Y'`, a remessa 56), que vão com `WTLiable = "tNO"` e sem códigos. "Sem retenção":
todas as linhas com `WTLiable = "tNO"`. Nada no cabeçalho.

O SAP calcula. O Siagro lê de volta o valor retido (`PCH5`, soma por código) e o mostra no documento ("Retido no
SAP"), sem gravar nos campos de Funrural por linha (que continuam zerados em SAPB1). O líquido a pagar exibido
desconta esse valor.

### 6.5 Retorno da NF-e (sincronização)

A rodada da sincronização de compra (`SapPurchaseInvoiceSyncService`) ganha o ramo das contra-notas com
`SapDocEntry` e `NfeStatus` Processing ou Rejected, lendo a situação pela fonte fiscal do SAP
(`ISapFiscalDocumentSource`, método novo para nota de entrada; na API do TaxPlus, tipo 18):
- **Autorizada:** grava chave, protocolo, data de autorização, número e série se faltarem; `NfeStatus =
  Authorized`; em seguida **confirma o documento** (regras do Confirmar, sem lançar nada no SAP). A trava
  `nfe:{Key}` não é reentrante: a rodada toma a trava do documento uma vez, em volta da leitura e da confirmação, e
  chama a entrada de confirmação sem trava (seção 8). Falha na confirmação: NF-e fica Autorizada, o erro vai para
  `NfeConfirmationError` e o "Concluir confirmação" existente refaz (como no STANDALONE).
- **Rejeitada ou denegada:** `NfeStatus = Rejected` (ou Denied) com o motivo. A nota continua no SAP: a correção
  e a retransmissão são feitas pelo Fiscal no SAP/InvOne, como na venda; quando autorizar, a rodada confirma.
- **Nota cancelada no SAP sem NF-e autorizada** (rejeitada e abandonada): o documento volta a Pendente limpo
  (`Sap*`, número, série e situação da NF-e apagados, aviso "A contra-nota foi cancelada no SAP em <data>"), e
  pode ser corrigido e emitido de novo.
- **NF-e autorizada cancelada fora do Siagro:** `NfeStatus = Cancelled` e o documento segue o caminho de
  cancelamento depois da NF-e que o STANDALONE já usa.
- "Atualizar situação" no documento executa o mesmo para um documento só.
- O ramo da fatia 3 que estorna documento Confirmado cuja nota foi cancelada no SAP **não** se aplica à
  contra-nota (ela segue os itens acima).

### 6.6 Cancelar NF-e, estornar, excluir, editar

- **Cancelar NF-e** (contra-nota Autorizada): justificativa de 15 a 255 caracteres; pede o cancelamento ao TaxPlus,
  acompanha até cancelada, cancela a nota no SAP e então cancela o documento no Siagro (mesmo desenho do
  `SapSalesInvoiceCancelService`, com retomada pela rodada).
- Com nota no SAP (`SapDocEntry` preenchido), **estornar, excluir, cancelar documento e editar ficam bloqueados**
  no Siagro em qualquer situação da NF-e (como na venda, 8.8 da spec da fatia 1). Correção de nota rejeitada é no
  SAP; desistir é cancelar a nota no SAP (volta pela rodada, 6.5).
- Sem nota no SAP: Pendente editável e excluível como hoje; esboço que sobrou é apagado.
- Contra-nota válida continua impedindo estornar ou cancelar a nota do produtor (regra existente).

### 6.7 XML e DANFE

Contra-nota Autorizada: baixar XML (`<chave>-procNFe.xml`) e DANFE (`<chave>.pdf`) pela API do TaxPlus, como na
venda. O envio automático de e-mail segue o que a venda faz em SAPB1.

## 7. O que vai para o SAP

Esboço `oPurchaseInvoices` (montador novo, ao lado do da fatia 3):
- `CardCode` do produtor; `BPL_IDAssignedToInvoice` = código da filial.
- `DocDate` = data de emissão do documento (hoje); `TaxDate` = data de emissão da nota do produtor (prática da
  Yokotobi); `DocDueDate` = `DocDate` quando não houver condição de pagamento; `PaymentGroupCode` = condição do
  documento quando preenchida.
- `SequenceCode` = `Branch.SapNfSequenceCode`; sem `SequenceSerial`, `SeriesString`, `SequenceModel` (o SAP
  numera).
- `U_ChaveAcesso` = chave da NF-e do produtor.
- `Comments` = "SIAGRO <referência> DOC <número do Documento de Entrada>. REF. A NF <número do produtor> DO DIA
  <dd/mm/aaaa>." (a referência é por onde o Siagro reencontra; o resto é o texto que a Yokotobi usa).
- Transporte (`TaxExtension`): mesmos campos da fatia 3.
- Linhas: item, quantidade, preço unitário, utilização, depósito da filial, retenção conforme 6.4. Sem
  `TaxCode`, sem documento base.
- Conferência de total: soma das linhas do Siagro = `DocTotal` + `WTAmount` do esboço (tolerância R$ 0,01);
  linhas sem cobrança entram com zero na soma esperada (como na fatia 3).

Exemplo aprovado pelo cliente (valores do SAP de teste; chave, documento, transportadora e placa fictícios):

`POST /b1s/v1/Drafts`

```json
{
  "DocObjectCode": "oPurchaseInvoices",
  "CardCode": "F008055",
  "BPL_IDAssignedToInvoice": 3,
  "DocDate": "2026-12-02",
  "TaxDate": "2026-11-30",
  "DocDueDate": "2026-12-02",
  "SequenceCode": 44,
  "U_ChaveAcesso": "35261112345678000199550010000003361000003369",
  "Comments": "SIAGRO P112115 DOC 1532. REF. A NF 336 DO DIA 30/11/2026.",
  "TaxExtension": { "Incoterms": "9", "Carrier": "T000123", "Vehicle": "ABC1D23", "VehicleState": "SP",
                    "NetWeight": 30000, "GrossWeight": 30000 },
  "DocumentLines": [
    { "ItemCode": "P000803", "Quantity": 500, "UnitPrice": 125.00, "WarehouseCode": "02", "Usage": 146,
      "WithholdingTaxLines": [ { "WTCode": "E008" }, { "WTCode": "E009" }, { "WTCode": "E010" } ] }
  ]
}
```

`POST /b1s/v1/DraftsService_SaveDraftToDocument` com `{ "Document": { "DocEntry": <esboço> } }`.

Linha de remessa (utilização sem cobrança): `"WTLiable": "tNO"` e sem `WithholdingTaxLines`.

## 8. Mudanças no Siagro

Backend
- Antes de tudo, **dividir `SapPurchaseInvoicePostService`** (1.428 linhas) em partes com uma responsabilidade
  cada (criação/efetivação/adoção comum, leitura de volta, regras do Terceiro), sem mudar comportamento; a
  contra-nota reaproveita as partes comuns.
- **Confirmar sem trava** (`ConfirmAfterNfe`): entrada do `PurchaseInvoicesConfirmService` para quem já detém
  `nfe:{Key}` (a rodada e o "Concluir confirmação"), sem lançar no SAP.
- **Porta de emissão da compra**, no molde de `ISalesInvoiceNfeIssuer`: STANDALONE = o
  `PurchaseInvoicesNfeIssueService` atual; SAPB1 = serviço novo de emissão da contra-nota.
  `PurchaseInvoicesIssueNfeController` passa a chamar a porta.
- `PurchaseInvoicesConfirmService`: em SAPB1, contra-nota acompanhada só confirma com NF-e Autorizada ("Confirme
  emitindo a NF-e."), como o STANDALONE faz com `TaxCalculationGate`.
- `PurchaseInvoicesCounterNoteCreateService`: portão SAPB1 (6.2), regra do `SapDocEntry`, retenção sugerida.
- Fatia 3: predicado do acompanhamento exclui o Terceiro de produtor rural (6.1).
- `SapMarketingDocumentInfo.TaxPlusDocType(PurchaseInvoice)` = 18; `TaxPlusInvoiceProbeBuilder` lê OPCH para nota
  de entrada; `ISapFiscalDocumentSource` ganha a leitura de nota de entrada (TaxPlus obrigatório; InvOne pode
  devolver vazio, deixando o documento em Processando com aviso — decisão do desenho).
- Variantes de compra para arquivos fiscais (XML/DANFE) e cancelamento da NF-e, extraindo o comum dos serviços
  da venda em vez de copiar.
- `Branch.IssuesProducerCounterNote` (cadastro de filial, só SAPB1) e `SapIntegrationSettings.RuralProducerGroupCodes`
  ("Integração SAP"); leituras de `OCRD.GroupCode`, `OCRG`, `OWHT`, `PCH5` e da última contra-nota do produtor no
  contexto do SAP (só leitura).
- `PurchaseInvoice`: colunas novas `SapWithholdingCodes` (6.4) e `SapWithheldAmount` (lido do SAP, só exibição).
  Uma migration (AppDbContext) com as quatro colunas.

Frontend (só SAPB1, Documento de Entrada)
- Nota do produtor: botão "Gerar contra-nota" visível em SAPB1 nas mesmas condições do STANDALONE mais as de 6.2.
- Contra-nota: campo "Retenção (SAP)" (6.4); botão "Emitir NF-e" sem escolha de série; faixa da situação da NF-e
  (Enviada ao SAP / Autorizada / Rejeitada com motivo); "Atualizar situação"; "Retido no SAP"; XML/DANFE;
  "Cancelar NF-e"; botões bloqueados conforme 6.6.
- Cadastro de filial (SAPB1): marca "Emite contra-nota de produtor".
- "Integração SAP": grupos de produtor rural.
- Nada muda nas telas em STANDALONE.

## 9. Verificação

- Testes de unidade com Service Layer e fonte fiscal falsas: montagem do esboço (sequência, chave, datas,
  comentário, retenção por linha, remessa com `tNO`, "Sem retenção"), conferência de total com retenção, cada
  falha de 6.3, idempotência (nunca duas notas), autorizada → confirma sem trava, rejeitada, cancelada no SAP
  antes e depois de autorizar, cancelamento pelo Siagro, bloqueios de 6.6, nota do produtor rural não lançada no
  SAP, recusa de contra-nota de nota lançada no SAP. STANDALONE, venda e Terceiro comum inalterados.
- Navegador em SAPB1 contra `SBO_YOKOTOBI_YJ_TST`, referenciando uma NF-e real de homologação: nota do produtor
  confirmada sem ir ao SAP; gerar contra-nota; emitir; ver autorizar e confirmar; baixar XML/DANFE; cancelar NF-e;
  remessa (56) sem retenção; rejeição refletida. Regressão em STANDALONE (cópia da CEAGUI). Prints enviados ao
  cliente.

## 10. Em aberto / riscos

- **Códigos de imposto sem IBS/CBS:** enquanto a consultoria não apontar as utilizações de compra para os
  códigos `RTE-*`, a homologação rejeita (1115). Até lá o teste no navegador prova o caminho da rejeição; a
  autorização depende da consultoria. A produção ainda autoriza com os códigos atuais.
- Rejeição é corrigida no SAP pelo Fiscal; o Siagro só reflete (mesma regra da venda).
- O texto de informações complementares (Funrural etc.) vem do SAP/add-on; o Siagro só manda o comentário.
- Transição: enquanto a filial não estiver marcada ou os grupos não estiverem configurados, a nota do produtor é
  lançada no SAP pela fatia 3 e não admite contra-nota. A configuração (filiais e grupos) entra no checklist do
  deploy, antes de liberar o uso.
- Documento Próprio confirmado antes do deploy não é tocado.

## 11. Teste real (03/12/2026, SAP de teste `SBO_YOKOTOBI_YJ_TST`)

Siagro em SAPB1 com cópia local (`IDX_SIAGRO_DEV_GAC1226`), filial 3 marcada e grupos 112/113/114; prints em
`integracao nfe sap/teste-2026-12-03-contranota-sapb1`.
- Nota do produtor (F004181, grupo 113) confirmada **sem** OPCH nova.
- "Gerar contra-nota" → DE000018 Próprio Pendente com retenção sugerida E009 = PCH5 da última contra-nota do
  produtor (OPCH 139071).
- "Emitir NF-e" (sem série) → OPCH 139143, sequência 44, NF 198251, `TaxDate` 30/11, `U_ChaveAcesso` do produtor,
  `Comments` "SIAGRO … DOC DE000018. REF. A NF 198241 DO DIA 30/11/2026.", E009 por linha, PCH5 R$ 0,25,
  DocTotal 124,75; faixa "Nota enviada ao SAP. Aguardando autorização.".
- Homologação rejeitou com 1115 (sem IBS/CBS no código 1501-F01, como previsto na seção 10) → "Rejeitada" com o motivo.
- OPCH cancelada no SAP → "Atualizar situação" → Pendente limpo com "A contra-nota foi cancelada no SAP em
  03/12/2026.", retenção mantida; nova emissão → outra OPCH (139145) com outra referência.
- Chave do produtor com OPCH viva no SAP (139140) → "Gerar contra-nota" recusado com a nota do SAP.
- Remessa (56) → OPCH 139146 com `WtLiable` N, DocTotal 0, sem PCH5.
- Não testado: autorização, XML/DANFE e "Cancelar NF-e" de nota autorizada — dependem dos códigos `RTE-*`
  (consultoria). Ao final nenhuma OPCH deste teste ficou viva (139143/139145/139146 canceladas).
- Observação: as OPCH 139140–139142 (F008055, payload de exemplo da seção 7) foram criadas no SAP de teste em
  02/12 às 17h33–17h49 pelo usuário manager, fora do Siagro; continuam vivas.
