# GAC-1226 fase B, fatia 2: devolução de venda confirmada primeiro, nota depois (dois modos) e emissão pelo SAP

Data: 30/11/2026 (reescrito no mesmo dia após o ajuste do cliente). Depende da fatia 1 (venda pela carga) e do
pacote da API do TaxPlus, ambos em `main`.

## 1. Intenção

Hoje a devolução de venda com NF-e só movimenta saldo quando a NF-e de devolução é autorizada: no STANDALONE a
recusa de carga fica pendente e a carga travada até lá; em SAPB1 a recusa é síncrona, sem nota nenhuma.

Decisão do cliente (30/11/2026), **regra única para STANDALONE e SAPB1**:

1. A devolução é **confirmada primeiro** e movimenta o saldo na hora, como já acontece na venda ("confirma e
   depois transmite").
2. A nota vem **depois**, por um de dois jeitos excludentes: **emitida** pela própria empresa ("Transmitir NF-e")
   ou **informada** quando o cliente emite a dele ("Informar Nota Fiscal": número, série, chave).
3. Um **relatório** mostra as devoluções confirmadas que ainda estão sem nota.
4. Em SAPB1 quem emite e escritura é o SAP, pela Service Layer (esboço primeiro, efetivação depois), e o Siagro
   grava no SAP também a nota do cliente.

O roteiro de tela é o mesmo nos dois modos.

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- Recusa de carga conclui na hora nos dois modos; a carga não fica travada à espera de nota.
- Devolução confirmada sem nota é um estado visível ("Nota pendente"), com duas saídas: Transmitir ou Informar.
- Relatório "Devoluções com nota pendente", nos dois modos, em PDF e Excel.
- Em SAPB1: nota de crédito no SAP para os dois jeitos; XML, DANFE e Cancelar para a nota própria.

Não objetivos
- Conferência de devolução do cliente por quebra de balança (`CUSTOMER_RETURNS`): outro processo, não move saldo.
- Em SAPB1, devolução de venda que não foi emitida pelo Siagro no SAP: continua como hoje (sem acompanhamento de
  nota).
- Documento de Entrada e devolução de compra (fatias 3 a 5). Deploy e versão (só ao final das fatias).

Anti-objetivos
- Movimentar o saldo duas vezes (na confirmação e de novo na autorização da NF-e).
- Duas notas para a mesma devolução (emitir e também informar).
- Quebrar as recusas que estiverem pendentes no momento do deploy (CEAGUI em produção).
- Criar campo de usuário no SAP.

## 3. Como é hoje (lido no código em 30/11/2026)

- `ShipmentLoadsRefuseService.ExecuteAsync` decide por `gate.IsActiveAsync(load.BranchCode) &&
  IsNfeRefusal(lines)`, com `gate` = `TaxCalculationGate` (só STANDALONE):
  - verdadeiro → `RegisterDeferredAsync`: recusa `Pending`, uma devolução `IsNfeReturn` **Pendente** por
    documento (montada por `SalesInvoiceNfeReturnBuilder`), carga `RefusalPending`; a conclusão vem de
    `SalesInvoicesConfirmService` → `ShipmentLoadRefusalCompleteService.ApplyAsync` quando a NF-e autoriza;
  - falso → caminho síncrono: `ReturnAsync` cria e **confirma** a devolução (via `SalesInvoiceReturnFactory`, sem
    marca de NF-e) e `ShipmentLoadRefusalEffectsService` aplica o destino. **SAPB1 cai sempre aqui.**
- "Devolver" no documento de saída (`SalesInvoicesNfeReturnCreateService`, venda sem carga): cria a devolução
  Pendente; "emitir é o que confirma".
- Na venda já vale "confirma e depois transmite": o retorno da SEFAZ só confirma documento ainda Pendente, então
  um documento Confirmado que autoriza não repete o lançamento. É a base que a devolução passa a usar.
- Emissão: `ISalesInvoiceNfeIssuer` (STANDALONE: SEFAZ; SAPB1: `SapSalesInvoiceIssueService`).
  `NfeIssuanceGate.IsActiveForDocumentAsync` em SAPB1 exclui a devolução (`!isNfeReturn`).
- Esboço no SAP: `ISalesInvoiceErpDraft` / `SapSalesInvoiceDraftService` + `SapSalesInvoiceDraftBuilder`, só nota
  de saída.
- "Informar Nota Fiscal" existe em SAPB1 na lista de documentos de saída (`NotaFiscalDialog`).

## 4. O que o SAP de teste mostrou (leitura, 30/11/2026)

Notas de crédito (`ORIN`) da `SBO_YOKOTOBI_YJ_TST`, todas modelo 39 = NFe (55):

| Caso | Sequência | Baseada na nota de saída | Chave |
|---|---|---|---|
| Nota própria | a da filial (44 "NFe-P2" na filial 3) | sim: `BaseType 13`, `BaseEntry`, `BaseLine` | não fica em `ORIN` (está no add-on) |
| Nota do cliente | `-2` (externa) | não (`BaseType -1`) | `U_ChaveAcesso` (campo de usuário **já existente**) |

Pela Service Layer (`GET CreditNotes(n)`):
- Própria 18779: `SequenceCode 44`, `SequenceSerial 198206`, `SeriesString "1"`, `SequenceModel "39"`; linha
  `BaseType 13 / BaseEntry 309658 / BaseLine 0`, `Usage 82`, `CFOPCode 1202`; o SAP preenche
  `TaxExtension.NFRef` ("Baseado em Notas Fiscais de Saída 198051-1--NFe (55)."); transporte copiado da venda.
- Cliente 18777: `SequenceCode -2`, `SequenceSerial 175245`, `SeriesString "7"`, `SequenceModel "39"`,
  `U_ChaveAcesso` com 44 dígitos, `TaxDate` = data da nota do cliente; linha sem base, `Usage 70`,
  `CFOPCode 1504`, depósito "02"; `Comments` "DEV REF NF 197933.".
- CFOP e imposto são do SAP, a partir da `Usage`; o Siagro manda só a `Usage`.

### 4.1 Sondagem real (30/11/2026, base de teste, pela Service Layer como manager)

- **Esboço baseado:** `POST Drafts` com `DocObjectCode oCreditNotes`, `SequenceCode 44` e linha só com
  `BaseType 13 / BaseEntry 310026 / BaseLine 0 / Quantity 40 / Usage 70 / WarehouseCode "02"` → 201 (esboço 131421).
  O SAP copiou item e preço da nota, aceitou a quantidade parcial (40 de 100), definiu `CFOPCode 1504`, reservou o
  número (`SequenceSerial 198240`) e copiou o transporte da venda. `TaxExtension.NFRef` recebeu o texto de
  `Comments`.
- **Esboço externo:** `SequenceCode -2`, `SequenceSerial 999001`, `SeriesString "7"`, `SequenceModel "39"`,
  `TaxDate` diferente de `DocDate`, `U_ChaveAcesso` com 44 dígitos, linha com `ItemCode`, `Quantity`, `UnitPrice`,
  `Usage`, `WarehouseCode` → 201 (esboço 131422), `CFOPCode 1504`.
- **Efetivar** (`DraftsService_SaveDraftToDocument`) → 204 nos dois; o esboço fica `bost_Close`.
- **Nota do cliente (18784):** o TaxPlus não criou processo ("Nenhum documento encontrado") — não tenta transmitir.
- **Nota própria (18785):** o TaxPlus transmitiu sozinho; lote `931418785` (**tipo 14 confirmado**, entidade 93);
  a SEFAZ rejeitou com 267 "Chave de Acesso referenciada inexistente" porque a nota base de teste (310026) nunca
  foi autorizada — ou seja, o add-on referencia a chave da nota base por conta própria.
- **Cancelar:** `POST CreditNotes(n)/Cancel` → 204; a nota fica `Cancelled tYES` e nasce outra `ORIN` de estorno
  (`CancelStatus csCancellation`), como em `OINV`. Repetir → 400 código `-5002`. A nota de saída base continuou
  aberta.
- Sobras na base de teste: notas de crédito 18784 e 18785 canceladas (estornos 18786 e 18787); número de NF
  198240 consumido.

Ainda não visto: devolução própria **autorizada** (precisa de venda autorizada viva; fica para o teste real) e
o cancelamento da NF-e de devolução pelo TaxPlus.

## 5. Caminhos considerados

1. **Regra única: confirma primeiro, nota depois (escolhido pelo cliente).** Um fluxo só, igual ao da venda.
   Custo: sai a trava que impedia saldo devolvido sem nota; o controle passa a ser o relatório.
2. **Opção por recusa** entre o fluxo novo e o de dois tempos. Dois fluxos para manter; descartado.
3. **Manter os dois tempos e levar para o SAPB1.** Era o desenho anterior; descartado pelo ajuste.

Para o SAP: esboço primeiro e efetivação depois (caminho A, já decidido), em vez de nota de crédito direta.

## 6. Parte A — devolução confirmada primeiro (STANDALONE e SAPB1)

### 6.1 Quando a devolução entra no acompanhamento de nota

A devolução nasce marcada para nota (`IsNfeReturn`) quando a filial emite pelo fluxo do Siagro e a venda de
origem tem NF-e **autorizada pelo fluxo do Siagro**: em STANDALONE, a regra de hoje do
`SalesInvoiceNfeReturnBuilder`; em SAPB1, origem emitida pelo Siagro no SAP (`SapDraftEntry` e `SapDocEntry`).
Fora disso (papel/talão, MH Agro, venda antiga do SAP) nada muda. Recusa que mistura os dois tipos continua
recusada ("recuse separadamente").

### 6.2 Recusa de carga

`ShipmentLoadsRefuseService` passa a ter **um caminho só de conclusão**: cria as devoluções, **confirma** e
aplica o destino na mesma transação, como o caminho síncrono de hoje. A diferença, para as devoluções de 6.1, é
que elas são montadas pelo `SalesInvoiceNfeReturnBuilder` (natureza de devolução, referência à origem; em
STANDALONE, impostos pelo motor) e ficam **Confirmadas com nota pendente**. A carga não entra em
`RefusalPending`; o registro `ShipmentLoadRefusal` é gravado já `Completed`, para manter o vínculo
recusa → devoluções que as telas e o "desfazer" usam.

**Legado:** recusas `Pending` existentes no deploy continuam concluindo pelo caminho atual
(`ShipmentLoadRefusalCompleteService`, "Cancelar Recusa"). Esse código fica; só deixa de nascer recusa pendente.

### 6.3 "Devolver" no documento de saída (venda sem carga)

Cria a devolução Pendente como hoje (o usuário pode revisar) e passa a oferecer **"Confirmar"**, que movimenta
o saldo. A emissão deixa de ser o que confirma. Transmitir a partir de Pendente continua aceito e confirma na
autorização (comportamento atual), para não quebrar documento pendente existente.

### 6.4 Estado "Nota pendente" e as duas saídas

Devolução Confirmada, marcada para nota, sem NF-e autorizada/em processamento e sem nota informada. Mostrado
como situação da NF-e "Nota pendente" no documento, na lista e na seção de devoluções da carga.

- **"Transmitir NF-e"** (emissão própria): o fluxo de emissão de hoje, agora a partir de documento Confirmado.
  Autorizada → só grava a NF-e (não confirma de novo, não movimenta saldo). Rejeitada → continua Confirmada com
  nota pendente e o motivo visível; corrige e transmite de novo.
- **"Informar Nota Fiscal"** (emissão do cliente): número, série, chave de 44 dígitos e data de emissão.
  Validação: dígito verificador, modelo 55, número e série batendo com a chave, CNPJ emitente da chave = CNPJ do
  cliente quando o cadastro tem CNPJ. Grava no documento e marca a nota como **emitida por terceiro**; sai do
  relatório. Desfazer: "Remover nota informada", que volta a "Nota pendente".
- Excludentes: com NF-e em processamento/autorizada não se informa; com nota informada não se transmite.

### 6.5 Desfazer

- Devolução com nota pendente: **"Cancelar"** reverte saldo e destino pelas regras de hoje (as mesmas do
  cancelamento de devolução de recusa concluída: `ShipmentLoadRefusalReopenService` e a devolução substituta
  quando o físico já andou). "Estornar" a confirmação segue as regras atuais da devolução.
- Devolução com NF-e própria autorizada: cancela-se a NF-e (2b), que cancela o documento, como hoje.
- Devolução com nota informada: remove-se a nota informada e então cancela.
- Financeiro (revisão residual R2, 01/12/2026): o título da devolução nasce na confirmação já compensado contra o firme
  da venda de origem (encontro de contas automático). Essa compensação **não impede** o cancelamento: em todo caminho
  (Cancelar, pós-NF-e, cancelamento pelo Siagro em SAPB1 e o acompanhamento vindo do SAP) o cancelamento a estorna (o par
  inteiro) e cancela o título da devolução, devolvendo o saldo ao firme da venda, na mesma transação. Baixa de verdade
  (recebimento, compensação com outro título) continua barrando. "Estornar" continua recusando com a compensação viva.
- O firme da venda (a outra ponta da compensação) — decisão do usuário em 01/12/2026: **composto** num provisório →
  recusa "O título <firme> da venda está composto no título <provisório>: desfaça a composição antes de cancelar a
  devolução <código>."; com **baixa financeira** real viva, parcial ou total (recebimento, dação, compensação com outro
  título; não conta a compensação com títulos de devolução da mesma venda nem baixa já estornada) → recusa "O título
  <firme> da venda possui baixa financeira: estorne a baixa antes de cancelar a devolução <código>.". As duas recusas
  acontecem no ensaio de todo caminho, antes da SEFAZ, do TaxPlus e do SAP, e de novo no passo final. Vindo do SAP pela
  sincronização (a nota de crédito já cancelada lá), a recusa vira pendência no documento com o mesmo texto, repetida a
  cada rodada, sem estornar nada.
- Data: a devolução no Siagro guarda a data da confirmação; a nota (NF-e própria ou nota de crédito do SAP) sai com a
  data do dia em que sai, e é essa a data fiscal (livros, SPED, estoque fiscal).

### 6.6 Fiscal no STANDALONE

- NF-e própria de devolução: nada muda na montagem (finalidade 4, referência no item, conferência contra a
  venda). A data de emissão é a do dia da transmissão, não a da devolução; a exigência "data = hoje" passa a
  olhar a data da NF-e e não a do documento confirmado dias antes.
- Nota informada: entra na escrituração como documento **de terceiro** (emissão de terceiros, chave informada),
  com os valores que o Siagro calculou para a devolução. Livros e SPED leem o emitente por esse campo.
- Devolução confirmada sem nota **não entra** em livro nem SPED enquanto estiver pendente; o estoque fiscal
  (kardex) também só recebe a entrada com a nota. O saldo comercial (carga, contrato, armazém) é o que anda na
  confirmação.
- Contabilização automática da devolução (610/620): só quando a nota existe — NF-e própria autorizada ou nota do
  cliente informada —, junto com a escrituração fiscal e pela data da nota. Devolução confirmada sem nota não aparece
  no contábil. O estorno (630/635) só existe se houve lançamento: cancelar devolução nunca contabilizada não lança nada;
  remover a nota informada estorna; cancelar a NF-e estorna como hoje. Decisão do cliente em 30/11/2026.

### 6.7 Relatório "Devoluções com nota pendente"

Menu Relatórios, nos dois modos. Filtros: período da devolução, filial, cliente, e "incluir já resolvidas" (para
auditoria: mostra como a nota foi resolvida e em quantos dias). Uma linha por devolução: nº do documento, data,
cliente, NF de venda de origem (número/série), carga, produto, quantidade, valor, motivo, usuário, **dias em
aberto**, situação (pendente, rejeitada com o motivo, em processamento; ou emitida/informada + data). Totais por
filial. Saídas: PDF (FastReport, padrão dos relatórios existentes) e Excel.

## 7. Parte B — SAPB1: nota de crédito pelo SAP

### 7.1 Esboço na confirmação

Quando a devolução de 6.1 é confirmada em SAPB1, o Siagro cria no SAP o **esboço da nota de crédito** (`Drafts`,
`DocObjectCode = oCreditNotes`): cliente e filial da venda, sequência da filial (`Branch.SapNfSequenceCode`),
linhas **baseadas na nota de saída** (`BaseType 13`, `BaseEntry` = `SapDocEntry` da origem, `BaseLine` = linha da
nota achada pelo item), quantidade devolvida, `Usage` = natureza de devolução, depósito da filial, `Comments`
"SIAGRO <ref> DOC <nº> …" com o texto da recusa, e o transporte e os **pesos da própria devolução** no `TaxExtension`
(os mesmos campos da venda; sem eles o SAP herdava os pesos da nota de origem — revisão residual R3). O `DocDate` desse
esboço é a data da devolução. Falha ao criar o esboço desfaz a confirmação (na recusa, desfaz a recusa inteira), como no
faturamento. Cancelar/estornar/excluir a devolução apaga o esboço.

O índice único de `SapDocEntry` é separado (migration `SplitSalesInvoiceSapDocEntryUniqueIndex`): a devolução marcada
(`IsNfeReturn = 1`) guarda o DocEntry da nota de crédito (ORIN), que o SAP numera à parte da nota de saída (OINV).

### 7.2 "Transmitir NF-e"

Efetiva o esboço; a devolução fica "Aguardando autorização do SAP"; a sincronização acha a nota de crédito (pela
referência e por `ORIN.draftKey`), lê número e série e consulta a situação pela fonte fiscal de nota de crédito
(API do TaxPlus com o tipo 14, ou InvOne). Autorizada → grava a NF-e. Rejeitada → nota pendente com o motivo.

**A nota de crédito leva a data do dia em que sai** (revisão final D1). O "Transmitir" garante, sob a trava do documento
e com a mesma troca de esboço do "Informar", um esboço BASEADO de hoje antes de efetivar: baseado de hoje efetiva; de
outro dia, o externo de um "Informar" que falhou, ou aberto sem referência é apagado (com a nota procurada de novo
depois do DELETE) e trocado por um baseado com `DocDate`/`TaxDate`/`DocDueDate` = hoje; sem esboço, cria o de hoje.
Esboço que já virou nota de crédito é adotado (baseado) ou recusado (externo: conclui-se pelo "Informar"), nunca apagado
e recriado. Tudo o que pode recusar sem o SAP (venda de origem emitida, período do estoque fiscal na data de hoje,
linhas do INV1, montagem do esboço) vem antes do DELETE. O esboço recriado leva referência datada
(`"T" + yyMMdd + 5 hex`): é por ela que o próximo "Transmitir" sabe que o esboço já é de hoje; o da confirmação vale pela
data da devolução. A data da devolução no Siagro não muda. A regra "data do documento = hoje" continua só para a venda.

### 7.3 "Informar Nota Fiscal"

Depois de validar (6.4): apaga o esboço baseado, cria outro de **sequência externa** (`SequenceCode -2`,
`SequenceSerial` = número, `SeriesString` = série, `SequenceModel "39"`, `DocDate` = hoje (o lançamento no SAP),
`TaxDate` = data de emissão da nota do cliente (as duas diferem, como no exemplo real do SAP),
`U_ChaveAcesso` = chave, linhas sem base, mesma `Usage`, depósito e quantidades, `Comments` "SIAGRO <ref> … DEV
REF NF <nº da venda>.") e **efetiva na hora**. Só então grava a nota no documento. Falha em qualquer passo deixa
a devolução com nota pendente, o erro visível e no máximo um esboço — e o "Transmitir" continua possível (troca o
externo ou recria o baseado). "Remover nota informada" não existe em SAPB1 depois de efetivada: cancela-se a nota de
crédito no SAP e o monitor trata.

Nos dois modos o "Informar" recusa a devolução cuja NF-e própria rejeitada guarda o número reservado da série própria
(cNF gravado, ou rejeitada com o número no documento): cancela-se a devolução, inutiliza-se a numeração e registra-se
outra devolução. Número e série informados são gravados no formato da NF-e própria (9 dígitos; série sem zeros).

### 7.4 Sincronização e monitor

`SapInvoiceSyncService` passa a tratar a devolução contra `ORIN`: adoção pelo esboço, número/série, total
divergente, situação da NF-e (só nota própria), pendências, janela de 7 dias, esboço órfão. Nota de crédito
cancelada no SAP (`ORIN.CANCELED = 'Y'`) → a devolução é cancelada pelo caminho de 6.5 (reverte saldo).

### 7.5 XML, DANFE e Cancelar

Devolução de nota própria autorizada: mesmos botões da venda, com o lote de nota de crédito. "Cancelar": NF-e
pelo TaxPlus, depois `CreditNotes(n)/Cancel`, depois o documento. Nota do cliente: os três não aparecem.

### 7.6 Generalização da fatia 1

Ganha o tipo do documento do SAP (nota de saída × nota de crédito): cliente da Service Layer
(criar/achar/efetivar/cancelar), montagem do esboço, busca por `draftKey`, `SapRequestDocumentType`, lote do
TaxPlus (13 × 14), ramos da sincronização. `SapDocEntry` da devolução guarda o `DocEntry` da nota de crédito.
`NfeIssuanceGate.IsActiveForDocumentAsync` passa a aceitar a devolução de 6.1.

## 8. Decisões minhas (para conferir)

- Na recusa a devolução é confirmada automaticamente (evento físico, como o caminho síncrono de hoje); no
  "Devolver" o usuário confirma.
- "Remover nota informada" no STANDALONE, para corrigir digitação.
- Devolução sem nota fica fora de livro, SPED e kardex fiscal até a nota existir; a data da NF-e própria é a da
  transmissão.
- Nota informada é escriturada como emissão de terceiros com os valores calculados pelo Siagro (STANDALONE).
- Contabilização da devolução só com a nota — decisão do cliente em 30/11/2026 (o 610/620 nasce com a NF-e
  autorizada ou a nota informada, não na confirmação).
- Em SAPB1 o acompanhamento de nota só vale para devolução de venda emitida pelo Siagro no SAP; a nota do
  cliente vai sem base na nota de saída, como a Yokotobi lança hoje; e não se cancela pelo Siagro.
- Migration prevista: campos da nota informada na devolução (emitente terceiro, data de emissão informada) se os
  atuais não bastarem; o plano confirma. O backfill não toca documento existente.

## 9. Testes e verificação

- Unidade: recusa conclui na hora com devolução Confirmada e nota pendente (dois modos); saldo movimentado uma
  vez só (confirmação) e não na autorização; excludência Transmitir × Informar; validação da chave; desfazer em
  cada estado; recusa `Pending` legada ainda conclui; relatório (filtros, dias em aberto, resolvidas); esboço
  baseado e externo (payload exato); falha do SAP em cada passo; nota de crédito cancelada no SAP reverte.
  Testes existentes do fluxo em dois tempos mudam onde o comportamento muda, um a um, com justificativa.
- Navegador, STANDALONE (`CEAGUI_SIAGRO_DEV`, homologação SEFAZ): recusar carga, ver saldo e carga livres,
  relatório com a pendência, transmitir a devolução, relatório limpo; repetir informando a nota.
- Sondagem real antes de implementar a Parte B (grava na base de teste; precisa de autorização): esboço de nota
  de crédito baseado e externo, efetivar, ler, cancelar.
- Real, `SBO_YOKOTOBI_YJ_TST`: vender pela carga, recusar, transmitir a devolução; repetir informando a nota do
  cliente; cancelar uma devolução própria pelo Siagro.

## 10. Em aberto

- ~~Devolução própria autorizada de ponta a ponta e o cancelamento dela~~ — verificados no SAP real em 01/12/2026 (§11).
- CEAGUI: o Fiscal precisa concordar com devolução confirmada sem nota fora dos livros até a nota existir.
- Ordem de entrega: a Parte A pode ir sozinha para a CEAGUI antes da Parte B.

## 11. Verificado no SAP real em 01/12/2026 (base de teste)

- Venda 000002442: esboço 131423 → nota de saída OINV 310035, NF 198241.
- Devolução própria no mesmo dia, 000002443: esboço 131424 → nota de crédito ORIN 18788, NF 198242 autorizada (CFOP 1504,
  finNFe 4).
- Devolução própria em dia posterior, 000002444: a troca do esboço funcionou — DELETE do 131425, novo 131426 → ORIN 18789,
  NF 198243, dhEmi 01/12.
- Nota do cliente, 000002445: esboço externo 131428 → ORIN 18790.
- Terceira execução (cancelamento e pesos): a devolução 000002443 foi cancelada pelo Siagro — cancelamento da NF-e
  autorizado (protocolo 135260011096860), ORIN 18788 cancelada no SAP, títulos FN000280 (firme da venda) e FN000281 (devolução)
  com a compensação estornada e o título da devolução cancelado; pesos da própria devolução provados na NF 198244 (ORIN
  18792); relatório "Devoluções com nota pendente" conferido.
- Pendências achadas e tratadas na rodada residual: o cancelamento da devolução de recusa com NF-e própria autorizada era
  barrado pela compensação automática do título (R2, ver 6.5); a NF-e de devolução saía com os pesos da venda inteira (R3,
  ver 7.1).
