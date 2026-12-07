# GAC-1226 fase B, fatia 5: devolução de compra emitida pelo SAP

Data: 03/12/2026. Depende das fatias 1 a 4, todas em `main` (backend `8ea54397`). Só modo SAPB1; o STANDALONE não
muda.

## 1. Intenção

A Yokotobi devolve compras pelo SAP: digita uma **nota de crédito de fornecedor** (`ORPC`) baseada na nota de entrada
(`OPCH`), na sequência própria da filial, e o add-on fiscal (TaxPlus/InvOne) transmite a NF-e de devolução. No
Siagro, em SAPB1, o "Devolver" do Documento de Entrada não existe para esse caso: o portão de emissão recusa tudo que
não é contra-nota (`SapCounterNoteIssueService.OnlyCounterNoteMessage`, "Em SAPB1 só a contra-nota do produtor é
emitida pelo Siagro.").

No STANDALONE o fluxo já existe: "Devolver" (`PurchaseInvoicesNfeReturnCreateService`, ação
`PurchaseInvoicesCreateNfeReturn`) cria um Documento de Entrada Próprio, `InvoiceType = Return`, `IsNfeReturn = true`,
apontando para a origem (`PurchaseInvoiceOriginKey` e, por linha, `PurchaseInvoiceItemOriginKey`), Pendente; "Emitir
NF-e" (finNFe 4) transmite e a autorização confirma.

Decisões do cliente (03/12/2026):

1. **Operação igual ao STANDALONE** (vale para todas as fatias). "Devolver" cria a devolução Pendente; "Emitir NF-e"
   cria a nota no SAP; o add-on transmite; a autorização confirma a devolução no Siagro. Rejeição é corrigida no SAP
   pelo Fiscal; "Cancelar NF-e" pelo TaxPlus e pelo SAP.
2. **Só se devolve pelo Siagro o que o Siagro pôs no SAP:** nota de Terceiro lançada pela fatia 3 e contra-nota emitida
   pela fatia 4 (ambas com `SapDocEntry`). Origem que não está no SAP pelo Siagro (legado) é devolvida direto no SAP:
   o Siagro recusa.

Decisões do desenho (aceitas pelo usuário para seguir; o cliente confere depois):

3. A devolução é **baseada nas linhas da OPCH de origem** (`BaseType 18`, `BaseEntry` = `SapDocEntry` da origem,
   `BaseLine` = linha da origem), quantidade = quantidade devolvida (parcial permitida).
4. Nota de Terceiro de produtor rural que ficou só no Siagro (fatia 4, 6.1, sem `SapDocEntry`) não oferece "Devolver"
   em SAPB1: devolve-se a contra-nota ("Devolva pela contra-nota.").
5. Nota de Terceiro no SAP é devolvida na sequência própria da filial, como NF-e própria de devolução baseada na OPCH
   externa (a Yokotobi já faz assim).
6. **Retenção da devolução = códigos da `PCH5` da origem**, lidos do SAP, mandados por linha, sem escolha do usuário;
   linha sem cobrança (remessa) vai com `WTLiable = tNO`.

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- Em SAPB1, "Devolver" num Documento de Entrada com nota no SAP pelo Siagro (Terceiro da fatia 3 ou contra-nota da
  fatia 4), escolhendo itens e quantidades como no STANDALONE.
- "Emitir NF-e" da devolução cria a nota de crédito de fornecedor (`oPurchaseCreditNotes`, `ORPC`) baseada na OPCH de
  origem, na sequência própria da filial, com a retenção da origem.
- O Siagro acompanha a NF-e (Enviada ao SAP → Autorizada ou Rejeitada), confirma a devolução na autorização, baixa XML
  e DANFE pela API do TaxPlus e cancela pelo TaxPlus + SAP.

Não objetivos
- Devolver origem que não está no SAP pelo Siagro (legado, nota digitada direto no SAP).
- Devolução de mercadoria sem nota de crédito (`oPurchaseReturns`, `ORPD`).
- Complemento de valor/ICMS, custódia (armazenagem), CT-e, outras compras: recusas atuais do STANDALONE mantidas.
- O Siagro calcular imposto ou retenção em SAPB1; escolher outra retenção que a da origem.
- Carta de correção e inutilização pelo Siagro. Deploy e versão (só ao final das fatias).

Anti-objetivos
- Devolver mais do que a origem tem (saldo devolvível somado entre Siagro e SAP).
- Duas notas de crédito no SAP para a mesma devolução (timeout, duplo clique, nova tentativa).
- Devolução Confirmada sem NF-e autorizada, ou NF-e autorizada com devolução Pendente, sem aviso.
- Qualquer mudança no STANDALONE ou nos fluxos das fatias 1 a 4.

## 3. Restrições

- Empresa do SAP para teste: só `SBO_YOKOTOBI_YJ_TST`. Nada em produção.
- Nenhum campo de usuário novo no SAP; nenhuma chave de appsettings nova (não mexe no instalador).
- Toda escrita passa pela guarda da Service Layer (`SapServiceLayerOptions.EnsureWritable` / `WriteBlockReason`).
- A SEFAZ de homologação só autoriza se a origem estiver autorizada (a devolução referencia a chave da origem).
- Identificadores em inglês; texto de tela e mensagens em pt-BR.

## 4. Fatos levantados no SAP de teste (03/12/2026)

Leitura por SQL:
- 202 devoluções de compra vivas (`ORPC`) em 2026: filial 3 sequência 44 (96 de produtor + 33 outras), filial 1
  sequência 45 (58), filial 6 sequência 41 (11), filial 7 sequência 52 (4). A sequência é a mesma da venda e da
  contra-nota: `Branch.SapNfSequenceCode` serve.
- 117 baseadas em OPCH (`BaseType 18`), 85 sem base (legado/manual).
- Devoluções de produtor costumam ter retenção (66 de 109; `RPC5`, ex. E009 109,77; E008+E009+E010).
- `Comments` reais: "REF. A NF 78 DO DIA 13/11/2026. Baseado em Notas fiscais de Entrada 138876." / "DEVOLUÇÃO
  INTEGRAL REFERENTE A NOTA FISCAL Nº 82.543 DO DIA 12/11/2026."
- Linhas baseadas mantêm o código de imposto da origem (1102-F01, 1922-F01, 2556-001), CFOP 5202/6202/5949/6556, CST
  IPI 99 e a utilização da origem.

Sondagem com gravação (autorizada, documentos "TESTE SIAGRO GAC-1226"):
- O objeto certo é **`oPurchaseCreditNotes`** (entidade `PurchaseCreditNotes`, tabelas `ORPC`/`RPC1`/`RPC5`).
  `oPurchaseReturns` é `ORPD` (devolução de mercadoria) e falha (-5002 "[RPD1.CSTfIPI] Linked value 49 does not
  exist"): não usar.
- Esboço `oPurchaseCreditNotes` com `SequenceCode 44`, `BPL 3`, linha `{BaseType 18, BaseEntry 139151, BaseLine 0,
  Quantity 40}` de uma OPCH 100 × 1,25 (utilização 47, 1102-F01, E009): o esboço herda `TaxCode` 1102-F01, CFOP 5202,
  `CSTforIPI` 99 e o `U_ChaveAcesso` da origem (cabeçalho).
- **A retenção não é herdada:** sem `WithholdingTaxLines` → sem `DRF5`; com `WithholdingTaxLines [{WTCode E009}]` na
  linha → `DRF5` E009 base 50,00 valor 0,10, `DocTotal` 49,80, `WTAmount` 0,10.
- `DraftsService_SaveDraftToDocument` → ORPC 1687, sequência 44, número 198257, `RPC5` E009 50/0,10, `RPC1` com
  `BaseType 18`/`BaseEntry 139151`/`Quantity 40`/1102-F01/CST IPI 99.
- O add-on transmitiu sozinho: `DBInvOne` Process `DocType 19`, lote 93191687 (= entidade 93 + "19" + DocEntry);
  rejeitada (status 5) porque a própria OPCH de origem estava rejeitada (1102-F01 sem IBS/CBS, 1115) — mesma
  dependência dos `RTE-*` da fatia 4. Cancelamento: `PurchaseCreditNotes(1687)/Cancel` → 204.

## 5. Abordagens consideradas

1. **Igual ao STANDALONE, baseada na OPCH** (escolhida). Reaproveita o "Devolver" e o saldo devolvível do STANDALONE,
   o ciclo da nota de entrada no SAP (`SapPurchaseInvoiceDocumentCycle`) e o retorno da contra-nota
   (`SapCounterNoteStatusApplier`). O SAP herda imposto, CFOP, CST e chave de origem.
2. Nota de crédito sem base, por item e preço (como os 85 legados). Perde o vínculo no SAP (saldo, relatórios) e o
   Siagro teria de mandar código de imposto e chave referenciada. Descartada.
3. Só o esboço, para o Fiscal efetivar no SAP. A emissão continuaria manual. Descartada (decisão 1).

Retenção: (a) **códigos da `PCH5` da origem** (escolhida: a devolução estorna a retenção da compra; o SAP calcula
sobre a parte devolvida); (b) escolha do usuário como na contra-nota (descartada: abre espaço a retenção diferente da
compra); (c) sem retenção (descartada: o REINF ficaria com a retenção da compra inteira).

## 6. Comportamento

### 6.1 Quem pode ser devolvido em SAPB1

"Devolver" vale em SAPB1 quando a filial da origem está ligada (`NfeIssuanceGate.IsActiveAsync`) e a origem é:
- **Terceiro acompanhado** (`PurchaseInvoiceSapTracking.IsTrackedKind`), Confirmado, com `SapDocEntry`; ou
- **Contra-nota** (`PurchaseInvoiceSapTracking.IsCounterNoteKind`), Confirmada, `NfeStatus = Authorized`, com
  `SapDocEntry`.

Recusas novas em SAPB1, em `ValidateOriginAsync` (antes das regras atuais):
- Terceiro sem `SapDocEntry` cuja filial emite contra-nota e cujo parceiro é produtor rural (fatia 4, 6.1): "Esta nota
  do produtor não está no SAP: devolva pela contra-nota."
- Qualquer outra origem sem `SapDocEntry`: "Este documento não foi lançado no SAP pelo Siagro: faça a devolução
  direto no SAP."
- Própria que não é contra-nota: mesma mensagem (em SAPB1 só a contra-nota é emitida pelo Siagro).

Diferença do STANDALONE (decisão do desenho): lá a contra-nota **não** é devolvida ("A contra-nota não é devolvida: a
devolução parte da escrituração da NF-e do produtor.", por causa da rejeição 1194 da SEFAZ-SP). Em SAPB1 a nota do
produtor não está no SAP; a única OPCH é a contra-nota, e é dela que a Yokotobi devolve hoje (96 devoluções de
produtor na sequência 44 em 2026). A regra STANDALONE fica intacta; em SAPB1 ela é trocada pela de cima. Ver seção 10.

Regras mantidas do STANDALONE: complemento e custódia recusados; motivo obrigatório; quantidade > 0 e dentro do
saldo (`PurchaseInvoiceNfeReturnBalance`); unidade da origem. **Não se aplicam em SAPB1:** natureza de devolução da
filial/utilização (`ThirdPartyPurchaseReturnUsageCode`, `Usage.ReturnUsageCode`) e número do item na NF-e do
fornecedor — a linha baseada herda utilização, imposto e CFOP da OPCH (decisão do desenho; a utilização da linha da
devolução = a da linha de origem, para a tela mostrar).

**Saldo no SAP:** além do saldo do Siagro, o "Devolver" e o "Emitir NF-e" leem as `RPC1` vivas baseadas na OPCH de
origem (inclusive digitadas direto no SAP) e recusam quantidade acima de "comprado − devolvido no Siagro − devolvido
no SAP por fora": "O item <código> já tem <q> devolvido no SAP fora do Siagro; disponível <d>." (Devolução do Siagro
já no SAP conta uma vez só, pelo `SapDocEntry` dela.)

### 6.2 Emitir NF-e

Devolução **acompanhada** = SAPB1 **e** `IssuerType = Own` **e** `InvoiceType = Return` **e** `IsNfeReturn` **e**
`TaxDocumentKind = Nfe` **e** origem com `SapDocEntry` **e** filial ligada. Predicado novo
`PurchaseInvoiceSapTracking.IsPurchaseReturnKind`. Outros Próprios que não são contra-nota nem devolução continuam
recusados com a mensagem atual.

"Emitir NF-e" em SAPB1 (sem série), sob a trava `nfe:{Key}`, no molde de `SapCounterNoteIssueService.IssueAsync`:
1. Pré-condições: Pendente; `NfeStatus` Nenhuma; sem nota viva no SAP para o documento; origem ainda viva no SAP
   (`OPCH.CANCELED = 'N'`) e, se contra-nota, Autorizada; saldo (6.1, no Siagro e no SAP); toda linha com
   `PurchaseInvoiceItemOriginKey` cuja linha de origem é achada na OPCH (6.3); mês do estoque fiscal aberto.
2. Tentativa anterior: mesmo ciclo (`SapPurchaseInvoiceDocumentCycle`: sonda por referência e `draftKey`, adota nota
   que confere, apaga e recria esboço que sobrou, espera pedido incerto recente), com textos da devolução.
3. Lê a retenção da origem (`PCH5`, códigos distintos) e monta o esboço (seção 7); confere o total. Divergência: apaga o
   esboço e recusa com os dois valores.
4. Efetiva; localiza a nota pela referência.
5. Grava `SapDocEntry`, `SapDocNum`, `TaxDocumentNumber`/`TaxDocumentSeries`, imposto por linha (`RPC1`/`RPC4`),
   `SapWithholdingCodes` (os códigos usados, só exibição) e `SapWithheldAmount` (`RPC5`), `NfeStatus = Processing`,
   "Nota enviada ao SAP. Aguardando autorização." A devolução continua Pendente.
6. Tenta uma leitura da situação logo depois.

Falha do SAP: Pendente, `NfeStatus` Nenhuma, mensagem do SAP (registro de pedidos, `SapDocumentRequestLog`).

### 6.3 Linha de origem no SAP

`BaseLine` é o `LineNum` da linha da OPCH. O Siagro não guarda o `LineNum` por linha; achar pela leitura da OPCH
(`SapPurchaseInvoiceReader`, `PCH1` por `LineNum`) usando a **posição da linha de origem** no documento de origem
(ordem com que a fatia 3/4 montou o esboço, a mesma que a conferência de adoção usa), conferida pelo `ItemCode` e pela
quantidade. Não confere → recusa: "A linha do item <código> não foi achada na nota de entrada <DocNum> do SAP."
(Decisão do desenho; diferente da venda, que procura pelo item porque lá o item não se repete. Se a implementação
mostrar que a ordem não é confiável, gravar `SapLineNum` na linha ao lançar — coluna nova, fica para o plano.)

### 6.4 Retenção

- Códigos = `PCH5` da OPCH de origem (`WTCode` distintos). Sem `PCH5` → todas as linhas `WTLiable = tNO`.
- Linha cuja utilização é sem cobrança (`OUSG.FreeChrgBP = 'Y'`) → `WTLiable = tNO`, sem códigos.
- O SAP calcula sobre a quantidade devolvida; o Siagro lê de volta (`RPC5`) e mostra "Retido no SAP". Não grava
  Funrural por linha (zerado em SAPB1, como na fatia 4). O campo "Retenção (SAP)" aparece só leitura na devolução.
- Falha ao ler a `PCH5` bloqueia a emissão (sem retenção a devolução sairia errada): "Não foi possível ler a retenção
  da nota de entrada <DocNum> no SAP: tente de novo."

### 6.5 Retorno da NF-e (sincronização)

O ramo C de `SapPurchaseInvoiceSyncService` passa a incluir as devoluções acompanhadas (`SapDocEntry`, `NfeStatus`
Processing ou Rejected). `SapCounterNoteStatusApplier` é generalizado (aplicador da nota própria de entrada) com
textos por tipo; a fonte fiscal (`ISapFiscalDocumentSource`) ganha a leitura de nota de crédito de fornecedor (TaxPlus
tipo 19):
- **Autorizada:** chave, protocolo, data, número/série; `NfeStatus = Authorized`; confirma a devolução sem trava
  (`ConfirmAfterNfe`), sem lançar nada no SAP. Falha: `NfeConfirmationError`, "Concluir confirmação" refaz.
- **Rejeitada/denegada:** reflete o motivo; o Fiscal corrige no SAP; quando autorizar, a rodada confirma.
- **Nota cancelada no SAP sem NF-e autorizada:** volta a Pendente limpa, "A devolução foi cancelada no SAP em
  <data>.", pode ser emitida de novo.
- **NF-e autorizada cancelada fora do Siagro:** `NfeStatus = Cancelled`, segue o cancelamento depois da NF-e.
- "Atualizar situação" faz o mesmo para um documento.

### 6.6 Cancelar NF-e, estornar, excluir, editar, arquivos

- **Cancelar NF-e** (Autorizada): `SapPurchaseInvoiceCancelService` (TaxPlus → `PurchaseCreditNotes(n)/Cancel` →
  cancela a devolução no Siagro), com retomada pela rodada.
- Com nota no SAP: estornar, excluir, cancelar documento e editar bloqueados (como 6.6 da fatia 4).
- Sem nota no SAP: Pendente editável (quantidades) e excluível como hoje.
- Origem com devolução viva não pode ser estornada nem cancelada (regra existente do saldo).
- XML (`<chave>-procNFe.xml`) e DANFE (`<chave>.pdf`): `SapPurchaseInvoiceFiscalFilesService`, tipo 19.

## 7. O que vai para o SAP

Esboço `oPurchaseCreditNotes` (montador novo, no molde de `SapSalesReturnDraftBuilder.BuildBased`):
- `CardCode` da origem; `BPL_IDAssignedToInvoice` = filial; `DocDate` = hoje; `DocDueDate` = `DocDate`.
- `SequenceCode` = `Branch.SapNfSequenceCode`; sem número, série nem modelo (o SAP numera).
- Sem `U_ChaveAcesso` (o SAP herda da origem; ver seção 10).
- `Comments` = "SIAGRO <referência> DOC <número da devolução>. REF. A NF <número da origem> DO DIA <dd/mm/aaaa>.
  <motivo>" (cortado no tamanho do campo). Na devolução de contra-nota, número e data são os da **nota do produtor**
  (é o que a Yokotobi escreve hoje: ORPC 1685 "REF. A NF 78 DO DIA 13/11/2026.", 78 = nota do produtor da OPCH 138876);
  na de Terceiro, os da nota do fornecedor (`TaxDocumentNumber`/`IssueDate` da origem).
- Transporte e pesos da própria devolução no `TaxExtension` (lição R3 da fatia 2: sem eles herda os da origem).
- Linhas: `SapDraftLine` baseada (`BaseType 18`, `BaseEntry`, `BaseLine`, `Quantity`, depósito da filial, utilização
  da origem) **com** retenção (6.4). Hoje `SapDraftLine.Based` não aceita retenção: fábrica nova `BasedWithholding`
  (mesmas regras de `PricedWithholding`).
- Conferência de total: `SapPurchaseInvoiceTotalCheck.Evaluate(..., mismatchMessage, withholding)` com `WTAmount` do
  esboço: Σ linhas devolvidas com cobrança = `DocTotal` + `WTAmount` (tolerância R$ 0,01).

Exemplo (valores da sondagem; documento fictício):

`POST /b1s/v1/Drafts`

```json
{
  "DocObjectCode": "oPurchaseCreditNotes",
  "CardCode": "F008055",
  "BPL_IDAssignedToInvoice": 3,
  "DocDate": "2026-12-03",
  "DocDueDate": "2026-12-03",
  "SequenceCode": 44,
  "Comments": "SIAGRO P112230 DOC DE000025. REF. A NF 198255 DO DIA 02/12/2026. Produto fora do padrão.",
  "TaxExtension": { "Carrier": "T000123", "Vehicle": "ABC1D23", "VehicleState": "SP",
                    "NetWeight": 40, "GrossWeight": 40 },
  "DocumentLines": [
    { "BaseType": 18, "BaseEntry": 139151, "BaseLine": 0, "Quantity": 40, "WarehouseCode": "02", "Usage": 47,
      "WithholdingTaxLines": [ { "WTCode": "E009" } ] }
  ]
}
```

`POST /b1s/v1/DraftsService_SaveDraftToDocument` com `{ "Document": { "DocEntry": <esboço> } }`. Resultado esperado
(sondagem): `DocTotal` 49,80, `WTAmount` 0,10, `RPC5` E009 50,00/0,10.

## 8. Mudanças no Siagro

Backend
- `SapMarketingDocument.PurchaseCreditNote` com `EntitySet` "PurchaseCreditNotes", `DocObjectCode`
  "oPurchaseCreditNotes", `TaxPlusDocType` 19, `FromDocObjectCode`. `SapRequestDocumentType.PurchaseReturn = 3`
  (coluna inteira, sem migration); `CancelInvoice` passa a mapear para `PurchaseCreditNotes(n)/Cancel`.
- `SapPurchaseInvoiceReader`: leituras de `ORPC`/`RPC1`/`RPC4`/`RPC5` (as mesmas da OPCH, parametrizadas pela tabela),
  `PCH5` da origem e `RPC1` vivas baseadas numa OPCH (saldo no SAP). `TaxPlusInvoiceProbeBuilder`/`TaxPlusBatchResolver`
  aceitam o tipo 19.
- `SapPurchaseInvoiceDocumentCycle`: parametrizar pelo `SapMarketingDocument` (hoje fixo em OPCH).
- `SapPurchaseReturnIssueService` (novo) + montador `SapPurchaseReturnDraftBuilder`; `SapDraftLine.BasedWithholding`.
- **Porta de emissão em SAPB1:** um despachante `IPurchaseInvoiceNfeIssuer` que chama `SapCounterNoteIssueService`
  (contra-nota) ou `SapPurchaseReturnIssueService` (devolução) e recusa o resto com `OnlyCounterNoteMessage` revisto
  ("Em SAPB1 o Siagro emite só a contra-nota do produtor e a devolução de compra.").
- `PurchaseInvoicesNfeReturnCreateService`: ramo SAPB1 em `ValidateOriginAsync`, sem `ResolveReturnUsagesAsync` e sem
  número do item; saldo do SAP.
- `PurchaseInvoicesConfirmService`: devolução acompanhada só confirma com NF-e Autorizada ("Confirme emitindo a
  NF-e.").
- Sync ramo C + aplicador de situação generalizados; cancelamento e arquivos fiscais aceitam a devolução.
- Bloqueios de `PurchaseInvoiceSapLock` (editar/excluir/estornar) valem para a devolução com `SapDocEntry`.
- Índice único de `SapDocEntry` em `PURCHASE_INVOICES`: ORPC e OPCH numeram à parte (como a venda,
  `SplitSalesInvoiceSapDocEntryUniqueIndex`) → filtrar por `IsNfeReturn`. **Uma migration** (AppDbContext), se o índice
  atual não já separar.

Frontend (só SAPB1, Documento de Entrada)
- "Devolver" visível nas condições de 6.1; o diálogo sem natureza de devolução nem número do item da NF-e.
- Devolução: "Emitir NF-e" sem série, faixa da situação, "Atualizar situação", "Retenção (SAP)" só leitura, "Retido no
  SAP", XML/DANFE, "Cancelar NF-e", bloqueios de 6.6 — os mesmos componentes da contra-nota.
- Nada muda em STANDALONE.

## 9. Verificação

- Testes de unidade com Service Layer e fonte fiscal falsas: recusas de 6.1 (legado, produtor só no Siagro, Própria
  comum), saldo com devolução por fora no SAP, montagem do esboço (objeto `oPurchaseCreditNotes`, base 18, `BaseLine`
  pela ordem conferida, retenção da `PCH5`, remessa `tNO`, origem sem retenção), conferência de total com `WTAmount`,
  idempotência, autorizada → confirma, rejeitada, cancelada no SAP antes e depois de autorizar, cancelamento pelo
  Siagro, bloqueios. STANDALONE (inclusive a recusa de devolver contra-nota), venda, Terceiro e contra-nota
  inalterados.
- Navegador em SAPB1 contra `SBO_YOKOTOBI_YJ_TST`: devolver parcial de um Terceiro da fatia 3 e de uma contra-nota da
  fatia 4; ver ORPC baseada, `RPC5`, faixa; rejeição refletida; cancelar no SAP → Pendente limpa; recusas de 6.1.
  Regressão em STANDALONE (cópia da CEAGUI).

## 10. Em aberto / riscos

- **Códigos `RTE-*`:** não se testou ORPC baseada numa OPCH com código `RTE-*` (a tentativa `ORPD` falhou no CST de IPI
  de linhas RTE-F01E/1501-F01; a ORPC com 1102-F01 pegou CST IPI 99 sozinha). Retestar quando a consultoria
  configurar os `RTE-*`. Até lá a homologação rejeita a origem e, por consequência, a devolução (1115).
- **Devolver a contra-nota (1194):** segundo o cliente (03/12/2026), desde 03/11/2026 a SEFAZ voltou a aceitar
  referenciar a chave da contra-nota; a `refNFe` sai do add-on. A regra do STANDALONE que recusa devolver contra-nota
  fica como está nesta fatia (revisão separada).
- `U_ChaveAcesso` herdado: na de Terceiro é a chave do fornecedor; na de contra-nota é a do produtor — igual à
  devolução real ORPC 1685 (conferido no SAP de teste).
- `BaseLine` pela ordem das linhas (6.3): validar na implementação; alternativa com coluna `SapLineNum`.
- Rejeição corrigida no SAP pelo Fiscal; o Siagro só reflete. Informações complementares vêm do add-on.
- Devoluções digitadas direto no SAP não aparecem no Siagro (só contam no saldo) — decisão do desenho aceita pelo cliente.

## 11. Respostas da revisão do desenho (03/12/2026)

- **Efeitos no Siagro ao confirmar a devolução autorizada (decisão do desenho):** os mesmos que o Confirmar de uma
  devolução já produz hoje em SAPB1 (`ConfirmAfterNfeAsync` → `ApplyEffectsAsync` do modo SAPB1: saldo de
  contrato/alocação e estoque fiscal), exatamente como a fatia 4 faz com a contra-nota — nada lançado no SAP pelo
  Confirmar (a ORPC já existe e é ela que mexe no contas a pagar do SAP). Onde o modo SAPB1 já não gera título
  financeiro no Siagro, continua não gerando. "Cancelar NF-e" desfaz pelo `CancelAfterNfeAsync`, como na fatia 4.
- **Número e data da nota do produtor no comentário (decisão do desenho):** vêm do documento de Terceiro do
  produtor no Siagro (`ProducerInvoiceKey` da contra-nota → `TaxDocumentNumber` sem zeros e `IssueDate`). Sem esses
  dados (não deveria acontecer: a contra-nota exige a nota do produtor), usa o número e a data da própria contra-nota.
- **Devolver contra-nota em SAPB1 e retenção copiada da `PCH5`:** confirmados com o cliente nesta conversa
  (SEFAZ aceita desde 03/11/2026; retenção sempre a da origem).

## 12. Desconto herdado na devolução baseada (conferido no SAP de teste em 07/12/2026)

- A nota de crédito baseada numa OPCH com retenção **herda um desconto de cabeçalho igual à retenção da origem**
  (40 × 1,25 de uma base com E009: `DiscountPercent` 0,2, `TotalDiscount` 0,10), mesmo com as linhas `WTLiable tNO`.
  Com a retenção por linha além disso, o valor é abatido duas vezes (DocTotal 49,80).
- As 117 devoluções baseadas reais de 2026 não têm desconto (`DiscSum` 0), só retenção: DocTotal = linhas − retenção.
- **Regra:** o esboço da devolução manda sempre `"DiscountPercent": 0` no cabeçalho. Sondagem: com E009 por linha →
  DocTotal 49,90, WTAmount 0,10, desconto 0; com `tNO` → DocTotal 50,00.
- A conferência do total (Σ linhas com cobrança = DocTotal + WTAmount) também recusa esboço que volte com
  `TotalDiscount` diferente de zero.
- Sobras da sondagem: nenhuma (OPCH 139155 cancelada, esboços apagados). O exemplo de DocTotal 49,80 da seção 4
  era justamente o caso do abatimento em dobro.

## 13. Teste real (07/12/2026, SAP de teste `SBO_YOKOTOBI_YJ_TST`)

Siagro em SAPB1 com cópia local (`IDX_SIAGRO_DEV_GAC1226`), código final do branch; prints em
`integracao nfe sap/teste-2026-12-07-devolucao-compra-sapb1`.
- **Devolução de nota de Terceiro** (DE000008, OPCH 139124, fornecedor sem retenção): "Devolver" visível; o diálogo
  em SAPB1 pede só quantidade e motivo (sem "Item na NF" nem natureza); devolução parcial de 40 → DE000020 Pendente,
  sem "Confirmar". "Emitir NF-e" (sem série) → ORPC 1689, sequência 44, NF 198259, linha baseada (BaseType 18 /
  139124 / linha 0 / 40), utilização 47, 1102-F01, CFOP 5202, CST IPI 99, sem desconto, sem retenção, DocTotal 50,00;
  `Comments` "SIAGRO … DOC DE000020. REF. A NF 993201 DO DIA 01/12/2026. <motivo>"; cabeçalho "Nota de crédito no
  SAP: 1689". Homologação rejeitou com 267 (a chave do fornecedor de teste é fictícia) → "Rejeitada" com o motivo.
  ORPC cancelada no SAP → "Atualizar situação" → Pendente limpo com "A devolução foi cancelada no SAP em 07/12/2026."
- **Devolução de contra-nota com retenção**: contra-nota DE000018 emitida (OPCH 139157, E009, 1501-F01; rejeitada
  1115 como na fatia 4) e **marcada como autorizada à mão na cópia local** só para liberar o "Devolver". Devolução de
  40 → ORPC 1691: DocTotal 49,90, retenção E009 0,10 (RPC5 base 50,00), **desconto 0** (seção 12), chave do
  produtor herdada, `Comments` com a nota do produtor ("REF. A NF 198241 DO DIA 30/11/2026."), linha baseada na OPCH
  139157 com utilização 146 / 1501-F01. No Siagro: "Retido no SAP" 0,10, retenção E009 gravada.
- O lote do TaxPlus da devolução é resolvido com a entidade da base de teste (93 + 19 + DocEntry); existe no add-on
  uma linha de outra empresa com o mesmo tipo e DocEntry, que não foi confundida.
- **Não testado:** autorização da devolução, confirmação pela rodada, XML/DANFE e "Cancelar NF-e" — a homologação
  não autoriza enquanto a origem não existir lá (267) ou enquanto faltarem os códigos `RTE-*` (1115).
- Sobras no SAP de teste: nenhuma (ORPC 1689 e 1691 e OPCH 139157 canceladas; nenhum esboço aberto). A OPCH 139124
  (DE000008, da fatia 3) continua viva, como antes.
