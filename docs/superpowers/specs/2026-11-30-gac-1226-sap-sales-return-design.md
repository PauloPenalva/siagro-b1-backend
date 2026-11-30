# GAC-1226 fase B, fatia 2: devolução de venda em SAPB1 emitida pelo SAP

Data: 30/11/2026. Depende da fatia 1 (venda pela carga) e do pacote da API do TaxPlus, ambos em `main`.

## 1. Intenção

Em SAPB1 a recusa de carga hoje é síncrona: a devolução nasce confirmada, sem nota fiscal, e o saldo volta na
hora. A nota de devolução é lançada à mão no SAP. A Yokotobi quer que a devolução siga **o mesmo roteiro de tela
do STANDALONE**, com o SAP emitindo ou escriturando a nota:

- **Nota própria:** a Yokotobi emite a NF-e de entrada referenciando a nota de saída.
- **Nota do cliente:** o cliente manda a NF-e dele; o usuário informa número, série e chave no Siagro, e o Siagro
  escritura a nota de crédito no SAP, sem emissão.

Decisões do cliente (30/11/2026): esboço primeiro e efetivação depois (caminho A, como na venda); o Siagro grava
no SAP também a nota do cliente; os dois jeitos são excludentes por devolução; **roteiro igual ao STANDALONE
inclusive no momento do saldo e na trava da carga** (o saldo só volta quando a nota de devolução sai).

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- "Registrar Recusa" na carga e "Devolver" no documento de saída funcionam em SAPB1 como em STANDALONE: devolução
  Pendente, "Transmitir NF-e", conclusão na autorização.
- Um passo a mais, só em SAPB1, para a nota do cliente: "Informar Nota Fiscal" na devolução pendente.
- XML, DANFE e "Cancelar" da devolução de nota própria, pela API do TaxPlus (mesma base da venda).
- STANDALONE sem mudança de comportamento.

Não objetivos
- Devolução de documento que não foi emitido pelo Siagro no SAP (venda antiga ou vinculada à mão): continua no
  fluxo síncrono de hoje.
- Conferência de devolução do cliente por quebra de balança (`CUSTOMER_RETURNS`): outro processo, não move saldo.
- Cancelar pelo Siagro a nota do cliente escriturada (não há NF-e nossa a cancelar): fica no SAP; o monitor
  acompanha.
- Cálculo de imposto pelo Siagro; entrada de terceiro, entrada própria e devolução de compra (fatias 3 a 5).
- Deploy e versão (só ao final das fatias).

Anti-objetivos
- Devolver saldo de carga, contrato ou armazém antes de existir a nota de crédito efetivada no SAP.
- Duas notas de crédito para a mesma devolução (emitir e também escriturar).
- Criar campo de usuário no SAP.

## 3. Como é hoje (lido no código em 30/11/2026)

- `ShipmentLoadsRefuseService.ExecuteAsync`: decide o modo por
  `gate.IsActiveAsync(load.BranchCode) && IsNfeRefusal(lines)`, onde `gate` é o **`TaxCalculationGate`** (só
  STANDALONE). Verdadeiro → `RegisterDeferredAsync` (recusa `Pending`, uma devolução `IsNfeReturn` Pendente por
  documento, carga `RefusalPending`); falso → caminho síncrono (`ReturnAsync` cria e confirma). **SAPB1 cai sempre
  no síncrono.**
- A devolução pendente é montada por `SalesInvoiceNfeReturnBuilder` (exige origem com NF-e autorizada e chave de
  44 dígitos; natureza de devolução por `USAGES.ReturnUsageCode`).
- A conclusão já é independente de modo: `SalesInvoicesConfirmService` chama
  `ShipmentLoadRefusalCompleteService.ApplyAsync` quando a devolução é confirmada; "Cancelar Recusa" e o
  cancelamento de devolução reavaliam por `TryCompleteAsync`.
- "Devolver" no documento de saída: `SalesInvoicesNfeReturnCreateService` (venda sem carga).
- Emissão: `ISalesInvoiceNfeIssuer`; em SAPB1 `SapSalesInvoiceIssueService`. `NfeIssuanceGate
  .IsActiveForDocumentAsync` em SAPB1 só aceita `ShipmentLoadKey != null && InvoiceType == Normal &&
  !IsNfeReturn && Kind == Nfe`: **devolução fica de fora**.
- Esboço no SAP: `ISalesInvoiceErpDraft` / `SapSalesInvoiceDraftService` + `SapSalesInvoiceDraftBuilder`, chamado
  no faturamento e apagado no estorno/cancelamento/exclusão. Tudo assume nota de saída (`Invoices`, `OINV`).
- "Informar Nota Fiscal" já existe em SAPB1 na lista de documentos de saída (`NotaFiscalDialog`), para documento
  sem nota do Siagro.
- Frontend: "Registrar Recusa", "Cancelar Recusa" e a seção "Recusa aguardando NF-e" da carga não dependem do
  modo; "Devolver" e "Transmitir NF-e" dependem de helpers de `NfeHelpers.ts`.

## 4. O que o SAP de teste mostrou (leitura, 30/11/2026)

Notas de crédito (`ORIN`) da base `SBO_YOKOTOBI_YJ_TST`, todas modelo 39 = NFe (55):

| Caso | Sequência | Baseada na nota de saída | Chave |
|---|---|---|---|
| Nota própria | a da filial (44 "NFe-P2" na filial 3; 45, 52, 60 nas outras) | sim: linha com `BaseType 13`, `BaseEntry`, `BaseLine` | não gravada em `ORIN` (fica no add-on) |
| Nota do cliente | `-2` (externa) | não (`BaseType -1`) | `U_ChaveAcesso` (campo de usuário **já existente**), 44 dígitos |

Exemplos pela Service Layer (`GET CreditNotes(n)`):
- Própria 18779: `SequenceCode 44`, `SequenceSerial 198206`, `SeriesString "1"`, `SequenceModel "39"`; linha
  `BaseType 13 / BaseEntry 309658 / BaseLine 0`, `Usage 82`, `CFOPCode 1202`, `TaxCode RTS-0003`; o SAP preenche
  `TaxExtension.NFRef` = "Baseado em Notas Fiscais de Saída 198051-1--NFe (55)."; transporte copiado da venda.
- Cliente 18777: `SequenceCode -2`, `SequenceSerial 175245`, `SeriesString "7"`, `SequenceModel "39"`,
  `U_ChaveAcesso` preenchido, `TaxDate` = data da nota do cliente; linha sem base, `Usage 70`, `CFOPCode 1504`,
  `WarehouseCode "02"`; `Comments` "DEV REF NF 197933.".
- Natureza e CFOP são do SAP (a partir da `Usage`); o Siagro manda só a `Usage`.

Não verificado: criar esboço de nota de crédito pela Service Layer (com base e sem base), efetivar, gravar
`U_ChaveAcesso`, e o lote da nota de crédito no TaxPlus (`docType 14` é o código do add-on para `ORIN`,
conferido só no banco do add-on de produção em 24/11). A consulta por lote `<entidade>14<DocEntry>` de duas
notas antigas respondeu "Nenhum documento encontrado" — pode ser entidade de produção na cópia. Vai para o
teste real (seção 8).

## 5. Caminhos considerados

1. **Mesma máquina da venda, generalizada para nota de crédito (escolhido).** O esboço da nota de crédito nasce
   com a devolução pendente; "Transmitir NF-e" efetiva; a sincronização lê a nota e a autorização e confirma a
   devolução, o que conclui a recusa. A nota do cliente troca o esboço por um de sequência externa e efetiva na
   hora.
2. **Nota de crédito direta, sem esboço.** Menos passos, mas perde a conferência no SAP antes de emitir e a
   reconciliação por referência que a fatia 1 construiu. Descartado pelo cliente (caminho A).
3. **Manter a recusa síncrona e só acrescentar a nota depois.** Era o desenho anterior; descartado em 30/11 por
   divergir do roteiro do STANDALONE.

## 6. Desenho

### 6.1 Quando o roteiro em dois tempos vale em SAPB1

Para cada documento recusado/devolvido: filial ligada no `NfeIssuanceGate`, e a venda de origem **emitida pelo
Siagro no SAP** (`SapDraftEntry` e `SapDocEntry` preenchidos, NF-e autorizada). Recusa com documentos de origens
misturadas (uns emitidos pelo Siagro, outros não) é recusada com a mesma mensagem de hoje para NF-e × outro tipo
("recuse separadamente"). Fora disso, o caminho síncrono atual.

`ShipmentLoadsRefuseService` passa a perguntar a uma regra única ("esta recusa é em dois tempos?") que responde
pelos dois modos, em vez do `TaxCalculationGate` direto. `NfeIssuanceGate.IsActiveForDocumentAsync` passa a
aceitar a devolução (`IsNfeReturn`) cuja origem foi emitida pelo Siagro no SAP, com ou sem carga.

### 6.2 Devolução pendente e esboço

- A devolução é montada pelo mesmo `SalesInvoiceNfeReturnBuilder` (quantidades, natureza de devolução,
  referência à origem). Em SAPB1 não há cálculo de imposto.
- Ao gravar a devolução pendente, o Siagro cria no SAP o **esboço da nota de crédito** (`Drafts` com
  `DocObjectCode = oCreditNotes`): cliente e filial da venda, sequência da filial (`Branch.SapNfSequenceCode`),
  linhas **baseadas na nota de saída** (`BaseType 13`, `BaseEntry` = `SapDocEntry` da origem, `BaseLine` = linha
  correspondente), quantidade devolvida, `Usage` = natureza de devolução, depósito da filial, `Comments` com a
  referência "SIAGRO <ref> DOC <nº> …" e o texto da recusa.
- Falha ao criar o esboço desfaz o registro da recusa/devolução (nada fica pela metade), como no faturamento.
- Estornar/cancelar/excluir a devolução pendente e "Cancelar Recusa" apagam o esboço (mesmo contrato do
  `ISalesInvoiceErpDraft`).
- A linha da nota de saída no SAP correspondente a cada item do Siagro é resolvida lendo as linhas da nota
  (`INV1`) pelo item; divergência (item não achado ou ambíguo) recusa a devolução com mensagem clara.

### 6.3 "Transmitir NF-e" (nota própria)

Igual à venda: efetiva o esboço (`SaveDraftToDocument`), a devolução fica "Aguardando autorização", a
sincronização acha a nota de crédito (pela referência e por `ORIN.draftKey`), lê número e série, e consulta a
situação pela fonte fiscal (`GetForCreditMemosAsync`; na API, lote com `docType 14`). Autorizada → a devolução é
**confirmada** (`SalesInvoicesConfirmService`), o que conclui a recusa e devolve saldo/destino pelo caminho já
existente. Rejeitada → fica Pendente com o motivo; o usuário corrige no SAP ou cancela a devolução.

### 6.4 "Informar Nota Fiscal" (nota do cliente)

Na devolução **pendente e ainda não transmitida**, em SAPB1, a ação "Informar Nota Fiscal" (mesmo diálogo que já
existe: número, série, chave de 44 dígitos, data de emissão):

1. valida a chave (44 dígitos, DV, modelo 55, CNPJ emitente = cliente da devolução quando o cadastro tem CNPJ;
   número e série batendo com a chave);
2. apaga o esboço baseado e cria outro de **sequência externa**: `SequenceCode -2`, `SequenceSerial` = número,
   `SeriesString` = série, `SequenceModel "39"`, `TaxDate` = data de emissão, `U_ChaveAcesso` = chave, linhas
   **sem base**, mesma `Usage`, depósito e quantidades; `Comments` "SIAGRO <ref> … DEV REF NF <nº da venda>.";
3. efetiva o esboço na hora (não há transmissão);
4. grava na devolução número, série e chave, com `TaxDocumentKind` de terceiro/sem emissão própria, e
   **confirma** a devolução — o que conclui a recusa.

Depois de transmitida (6.3), "Informar Nota Fiscal" não é mais oferecida; depois de informada, "Transmitir NF-e"
não é mais oferecida. Falha em qualquer passo do SAP deixa a devolução pendente com o erro visível e o esboço
anterior restaurado ou ausente — nunca dois esboços.

### 6.5 Sincronização e monitor

`SapInvoiceSyncService` passa a tratar o documento de devolução contra `ORIN`:
- adoção da nota pelo esboço (referência / `draftKey`), número, série, total divergente;
- situação da NF-e pela fonte fiscal de nota de crédito (só nota própria);
- nota de crédito cancelada no SAP (`ORIN.CANCELED = 'Y'`) → cancela a devolução pelo caminho pós-NF-e, que
  reabre a recusa conforme as regras já existentes do STANDALONE (`ShipmentLoadRefusalReopenService`);
- pendências, janela de 7 dias e esboço órfão: as mesmas regras da venda.

A leitura por API de nota de crédito (`TaxPlusApiFiscalDocumentSource.GetForCreditMemosAsync`, hoje no padrão
vazio) é implementada com o tipo 14.

### 6.6 XML, DANFE e Cancelar

Para a devolução de nota própria autorizada: mesmos botões da venda, com o lote de nota de crédito. "Cancelar":
cancela a NF-e pelo TaxPlus e depois a nota de crédito pela Service Layer (`CreditNotes(n)/Cancel`), e a
devolução é cancelada. Para a nota do cliente: os três botões não aparecem.

### 6.7 Tela

- Carga: "Registrar Recusa", "Cancelar Recusa", estado `RefusalPending` e a seção "Recusa aguardando NF-e"
  passam a valer em SAPB1 nas condições de 6.1.
- Documento de saída: "Devolver" (venda sem carga) e, na devolução, "Transmitir NF-e" como em STANDALONE, sem a
  escolha de série (a sequência é do SAP). A mais: "Informar Nota Fiscal" na devolução pendente, só em SAPB1.
- O texto de espera é o da venda ("Aguardando autorização do SAP").

### 6.8 Generalização da fatia 1

O que hoje é só de nota de saída ganha o tipo do documento do SAP (nota de saída × nota de crédito): cliente da
Service Layer (criar/achar/efetivar/cancelar), montagem do esboço, busca por `draftKey`, registro de pedidos
(`SapRequestDocumentType`), localização do lote no TaxPlus (13 × 14) e os ramos da sincronização. O campo
`SapDocEntry` da devolução guarda o `DocEntry` da nota de crédito. Sem migration se os campos atuais bastarem; o
plano confirma.

## 7. Decisões minhas (para conferir)

- A recusa em dois tempos só vale para venda emitida pelo Siagro no SAP; o resto segue síncrono, como hoje.
- A nota do cliente é informada **na devolução**, pelo diálogo "Informar Nota Fiscal" que já existe.
- A nota do cliente é escriturada **sem base** na nota de saída, como a Yokotobi faz hoje no SAP, com a
  referência à venda no texto.
- A devolução da nota do cliente não pode ser cancelada pelo Siagro; cancela-se a nota de crédito no SAP e o
  monitor cancela a devolução.

## 8. Testes e verificação

- Unidade, com os falsos da Service Layer e da API: regra de 6.1 nos dois modos; esboço baseado e esboço externo
  (payload exato); falha do SAP em cada passo; exclusividade Transmitir × Informar; autorização confirma e
  conclui a recusa; rejeição; nota de crédito cancelada no SAP reabre a recusa; validação da chave; STANDALONE
  inalterado (suíte atual verde sem editar).
- Sondagem real antes de implementar (escreve na base de teste; precisa de autorização): criar esboço de nota de
  crédito baseado e externo, efetivar, ler de volta, apagar/cancelar. Fecha os "não verificado" da seção 4.
- Real, na `SBO_YOKOTOBI_YJ_TST`: vender pela carga, recusar, transmitir a devolução própria até autorizar, ver
  saldo e carga; repetir com a nota do cliente informada; cancelar uma devolução própria pelo Siagro.

## 9. Em aberto

- Se a Service Layer aceita esboço de nota de crédito com sequência `-2` e número digitado, e se o add-on
  interfere (validação da chave, tentativa de transmissão).
- Tipo do lote da nota de crédito no TaxPlus (14) e a entidade emissora.
- Devolução parcial baseada: se o SAP aceita quantidade menor que a da linha de origem no esboço (esperado: sim).
- Destinos da recusa (armazém, transbordo, perda): os efeitos são os do STANDALONE; nenhum é específico do SAP.
