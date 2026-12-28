# GAC-1226 — Projeto 3, parte B: entrega futura na compra (RE5, RE6)

Data: 28/12/2026 · Chamado: GAC-1226 (Yokotobi) · Modo: só `Erp=SAPB1`, com a cobertura fiscal de compra ligada.
Desenho anterior (parte A): `2026-12-24-gac-1226-fiscal-coverage-purchase-design.md`.

Marcação: **[usuário]** = decidido pelo usuário; **[proposta]** = escolha minha, a conferir na leitura.

## 1. Intenção

Na compra para entrega futura o fornecedor fatura antes de entregar. A **NF mãe** (simples faturamento) cobre o
contrato e gera o financeiro; depois cada **remessa** cobre uma entrega, consome o saldo da NF mãe e não gera
financeiro (RE5). A NF mãe só fica concluída quando as remessas a cobrem por inteiro; se faltar, devolução; se sobrar,
complemento (RE6) [usuário, requisitos do chamado].

Hoje o Siagro não distingue as duas: a mãe e a remessa entrariam como duas NF comuns, a mesma mercadoria contaria duas
vezes na cobertura do contrato e as duas gerariam título firme a pagar.

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- O Documento de Entrada sabe se é NF mãe, remessa ou nota comum, e a remessa sabe qual é a sua mãe.
- A mãe cobre o contrato (kg e R$) e gera o título firme; a remessa cobre as entregas e não gera financeiro.
- O saldo mãe × remessas é do Siagro, em kg e R$, visível no documento da mãe e no contrato de compra (parte da RV1).
- Pendência visível: remessas a maior → "pendente de complemento"; contrato encerrado com remessas a menor →
  "pendente de devolução" (critério de aceite do chamado).
- No SAP: a mãe nasce como nota de entrada de entrega futura e a remessa leva a "Referência NF" da mãe preenchida pelo
  Siagro; na adoção, o Siagro lê essas duas informações do que o fiscal já lançou.

Não objetivos
- Emitir ou vincular a devolução e o complemento que resolvem a pendência (parte C).
- Entrega futura na **venda** (mãe em nota de saída, remessa em Entrega no SAP).
- STANDALONE: nada muda.
- Converter documentos antigos em lote: notas já lançadas continuam como nota comum, salvo marcação manual (6.3).
- Entrega futura de produtor rural em filial que emite contranota (6.2).
- Visões consolidadas (projeto 4). Deploy e versão.

Anti-objetivos
- A mesma mercadoria contada duas vezes na cobertura do contrato (mãe + remessa).
- Dois títulos firmes para a mesma compra (um da mãe, outro da remessa).
- Depender do status da nota no SAP para o saldo da mãe.
- Remessa solta, sem mãe, que ninguém amarra depois.

## 3. O que existe e é reaproveitado

- `PurchaseInvoice.PurchaseInvoiceOriginKey` e `PurchaseInvoiceItem.PurchaseInvoiceItemOriginKey` já existem e estão
  documentados como "a NF de remessa aponta a NF de venda futura que a antecipou". Hoje só os fluxos de devolução os
  usam. É o ponteiro remessa → mãe.
- Vínculo só de contrato (`FiscalCoverageLink` de compra sem `StorageTransactionKey`): é o vínculo da mãe.
- `SupplierNfeXmlReader` já lê o CFOP da linha e `NFref/refNFe` (`ReferencedKeys`). O CFOP não chega hoje ao rascunho
  do Documento de Entrada; `ReferencedKeys` só é usado por `LinkStorageRemittancesAsync` (remessas de armazenagem da
  venda), com o qual a busca da mãe tem de conviver sem mudar o comportamento dele.
- `SapDraftRequest.DocumentReferences` (`SapDraftDocumentReference(RefDocEntr, RefObjType, LinkRefTyp)`) já é enviado
  ao SAP no complemento de valor da venda.
- `FinancialDocumentsFirmSyncService.EnqueueCoverageSyncAsync`: hoje só gera firme de vínculo `Active` **com**
  romaneio; em SAPB1 toda linha com utilização conta como "gera financeiro".
- `PurchaseCoverageSummaryService.ForContractAsync`: hoje soma em "coberto" **todo** vínculo `Active`, inclusive o só
  de contrato.

## 4. O que o SAP de teste mostra (levantamento de 28/12, só leitura, `SBO_YOKOTOBI_YJ_TST`)

| Papel | No SAP | Linhas |
|---|---|---|
| NF mãe | `OPCH.isIns = 'Y'`, CFOP 1922/2922, utilização 62 "S.F. Compra Futura" | ~4.450 |
| Remessa | `OPCH.isIns = 'N'`, CFOP 1117/2117, utilização 56 "Remessa de Compra" | ~26.900 |
| Referência | `PCH21` com `RefObjType = 18` e `RefDocEntr` = `DocEntry` da mãe | ~14.800 remessas |

- A remessa é nota avulsa: não é copiada da mãe (`BaseType`), só referenciada. Quase metade não tem referência.
- A mãe paga fica fechada no financeiro e aberta no estoque (`InvntSttus = 'O'`), sem relação com as remessas.
- Exceções nos dados: CFOP 1922 sem a marca (91 linhas), 1117 com a marca (29). O papel pelo CFOP é sugestão.
- O usuário confirma: o fiscal lança as duas no módulo Nota Fiscal de Entrada, a mãe com a marca, e preenche a
  "Referência NF" da remessa à mão; o add-on leva essa chave para o XML [usuário].

## 5. Caminhos considerados

1. **Papel no documento e referência de documento para documento** — escolhido [usuário, 28/12]. Espelha o SAP; a
   referência vai e volta sem tradução; a cobertura continua uma só.
2. Consumo vínculo a vínculo (cada vínculo da remessa aponta o da mãe). Permite uma remessa em duas mães, mas o SAP não
   tem esse nível e a adoção não teria de onde ler.
3. Tabela própria de consumo (linha × linha). Cria uma terceira fonte de saldo ao lado da cobertura.

Decisões anteriores do usuário que valem aqui: o papel sai do XML/CFOP com correção em tela; a falta vira pendência de
devolução no **encerramento do contrato**, e a sobra vira pendência de complemento na hora.

## 6. Papel do documento

`PurchaseInvoice.FutureDeliveryRole`: `None` (0, padrão), `Mother` (1), `Remittance` (2). Migration `AppDbContext`.
Não é um `PurchaseInvoiceType` (o tipo continua `Normal`).

A remessa aponta a mãe em `PurchaseInvoiceOriginKey`. Uma remessa aponta **uma só** mãe [usuário].

### 6.1 De onde vem a sugestão

| Entrada | Mãe | Remessa | Mãe da remessa |
|---|---|---|---|
| XML do fornecedor (CFOP de saída) | todas as linhas 5922/6922 | todas as linhas 5116/5117/6116/6117 | `refNFe` → Documento de Entrada da mesma filial com essa chave, papel `Mother`, não cancelado |
| Adoção de nota do SAP | `OPCH.isIns = 'Y'` | `isIns = 'N'` e todas as linhas com CFOP 1116/1117/2116/2117 | `PCH21` (`RefObjType = 18`) → Documento de Entrada com esse `SapDocEntry`; se não houver, pela chave de acesso da referência |

CFOP misturado no mesmo documento → sem sugestão (`None`) [proposta]. As listas de CFOP são constantes no código.

`PurchaseInvoicesImportXml` passa a devolver no rascunho o papel sugerido e a mãe sugerida (chave, número). O usuário
confirma ou troca os dois campos no formulário: "Entrega futura" (Não / NF mãe / Remessa) e "NF mãe" (busca entre as
mães do mesmo fornecedor, não canceladas e ainda não concluídas).

### 6.2 Regras

- Papel e mãe são editáveis enquanto o documento está Pendente. Documento Confirmado não muda de papel, salvo pela
  ação "Marcar como NF mãe" (6.3); para trocar a mãe de uma remessa confirmada: estornar a confirmação, corrigir,
  confirmar [proposta].
- Não pode ser mãe nem remessa: devolução, complementos, nota de custódia, CT-e/NFS-e.
- **Remessa sem mãe não confirma:** "Informe a NF mãe desta remessa antes de confirmar." [proposta aceita na conversa].
  Salvar como Pendente é permitido.
- A mãe da remessa tem de ser: papel `Mother`, mesmo fornecedor (mesmo CNPJ/CPF, qualquer código de parceiro),
  Confirmada e não cancelada. A filial pode ser outra [proposta].
- Cada linha da remessa precisa de uma linha de mesmo produto na mãe (`PurchaseInvoiceItemOriginKey` preenchido pelo
  sistema: a linha da mãe com o mesmo produto; havendo mais de uma, a de maior saldo). Sem linha correspondente, recusa:
  "O produto {0} não consta na NF mãe nº {1}."
- Cancelar ou estornar a confirmação da mãe com remessa não cancelada apontando para ela é recusado: "Esta NF mãe tem
  remessas vinculadas (nº …). Cancele ou desvincule as remessas antes."
- Mãe cancelada **no SAP** (sincronização): o documento segue a regra de cancelamento de hoje; as remessas continuam
  apontando e passam a mostrar o aviso "A NF mãe desta remessa foi cancelada." Não são canceladas sozinhas.
- **Devolução de mãe ou de remessa** (documento de devolução cuja origem tem papel `Mother` ou `Remittance`): recusada
  até a parte C, que define rateio, título e devolução de saldo: "Devolução de NF de entrega futura ainda não está
  disponível." [proposta]
- **Produtor rural em filial que emite contranota:** fora da parte B [usuário, 28/12]. O documento do produtor cuja
  nota fica no Siagro (`SapRuralProducerNoteRule.StaysInSiagroAsync`) não pode ser mãe nem remessa: "Entrega futura
  ainda não está disponível para NF de produtor rural com contranota." A sugestão pelo CFOP não é aplicada a ele.

### 6.3 Mães já lançadas ("Marcar como NF mãe") [usuário, 28/12]

Documentos antigos não são convertidos sozinhos. Para a mãe que já estava lançada como nota comum (inclusive adotada)
e ainda vai receber remessas, o detalhe do Documento de Entrada **Confirmado** de papel `None` oferece "Marcar como NF
mãe" (permissão `FISCAL_COVERAGE_MANAGE`):

- só quando o documento pode ser mãe (6.2) e **não tem vínculo vigente com romaneio**; se tiver: "Estorne os vínculos
  com entregas antes de marcar como NF mãe.";
- muda o papel para `Mother` e passa os vínculos vigentes só de contrato para `Kind = FutureDeliveryInvoice`, o que
  gera o título firme deles (9) e os tira do "coberto" das entregas (7.3);
- não grava nada no SAP (a marca `isIns` de uma nota já lançada é assunto do fiscal no SAP);
- sem desfazer: para voltar atrás, estornar a confirmação.

## 7. Cobertura

### 7.1 Mãe

- Só aceita vínculo **só de contrato**. Vínculo com romaneio e "Distribuir nas entregas" são recusados: "NF mãe de
  entrega futura cobre o contrato; as entregas são cobertas pelas remessas."
- Os vínculos da mãe nascem com `Kind = FutureDeliveryInvoice` (valor novo do enum, 5). É o que permite às consultas
  separá-los sem olhar o documento.
- Demais regras da parte A valem: teto da linha em kg e R$, mesmo produto, contrato aprovado do mesmo fornecedor,
  estorno com motivo, permissão `FISCAL_COVERAGE_MANAGE`.

### 7.2 Remessa

- Vínculos como os de uma nota comum (`Kind = Invoice`): contrato + romaneio, ou só contrato para distribuir depois.
- O contrato do vínculo da remessa tem de ter vínculo vigente (`Pending` ou `Active`) da **sua** mãe. Senão: "A NF mãe
  nº {0} não cobre o contrato {1}."
- Não há teto pelo saldo da mãe: remessa acima do saldo é aceita, com aviso, e vira pendência de complemento [usuário].
- Contrato encerrado não recebe vínculo novo (regra de hoje: contrato `Approved`). Remessa que chega depois do
  encerramento confirma e abate o saldo da mãe, mas para cobrir a entrega o contrato tem de ser reaberto [proposta].
- Estornar o vínculo da mãe com um contrato enquanto houver vínculo vigente de remessa dela nesse contrato é recusado:
  "Estorne antes os vínculos das remessas desta NF mãe no contrato {0}." [proposta]

### 7.3 Onde cada um conta

- "Coberto por NF" e o saldo das entregas, no contrato e na caixa: **só** vínculos `Kind = Invoice` (como hoje). Os
  vínculos `FutureDeliveryInvoice` ficam fora dessas somas. É a principal fonte de regressão: toda consulta de compra
  que soma vínculos ganha o filtro e teste próprio.
- Situação da NF na caixa de recebidos (`ReceivedDfeCoverageSituationCalculator`): a mãe usa a régua da seção 8
  (concluída só quando as remessas a cobrem); a remessa usa a régua de hoje.

## 8. Saldo da NF mãe

Calculado, não gravado. Por linha da mãe (produto):

- **Faturado:** kg e R$ da linha da mãe (R$ = `Total` da linha, como na cobertura).
- **Remetido:** soma de kg e R$ das linhas de remessa que apontam essa linha, em documentos **Confirmados** e não
  cancelados. Conta o documento da remessa, tenha ou não vínculo com entrega [proposta]: o consumo é da nota, a
  cobertura da entrega é outro assunto.
- **A remeter:** faturado − remetido, em kg e em R$.

Situação da mãe (documento), pela pior linha:

| Situação | Quando |
|---|---|
| Sem remessa | nada remetido |
| Em andamento | falta remeter e algum contrato coberto pela mãe está aberto |
| Concluída | kg e R$ fechados (tolerância 0,001 kg e R$ 0,01) |
| Pendente de complemento | remetido maior que o faturado em kg ou em R$ |
| Pendente de devolução | falta remeter e (**todos** os contratos cobertos pela mãe estão encerrados, **ou** as remessas foram encerradas à mão) |

Preço da remessa diferente do da mãe: kg fechado e R$ aberto também é pendência (complemento se sobrou, devolução se
faltou e os contratos encerraram) [proposta aceita na conversa].

O encerramento do contrato de compra **não ganha trava nova** pela entrega futura: encerrar com mãe em aberto é o que
faz a pendência aparecer [usuário: opção 1]. Reabrir o contrato devolve a mãe a "em andamento". As travas de hoje
continuam: em especial, o contrato não encerra com título firme em aberto. Mãe de 100 t paga por inteiro com 60 t
remetidas encerra e fica pendente de devolução de 40 t; mãe paga só em parte não deixa o contrato encerrar.

**"Encerrar remessas"** [usuário, 28/12] cobre esse segundo caso: ação no detalhe da mãe (permissão
`FISCAL_COVERAGE_MANAGE`, motivo obrigatório) que grava no documento `FutureDeliveryClosedAt`, `…ClosedBy` e
`…ClosedReason`. Com isso a falta passa a "pendente de devolução" mesmo com o contrato aberto. Não mexe em título,
vínculo nem SAP. "Reabrir remessas" limpa os três campos. Remessa nova apontando uma mãe encerrada à mão é aceita, com
aviso, e abate o saldo normalmente.

## 9. Título firme a pagar

- **Mãe:** o vínculo `FutureDeliveryInvoice` `Active` gera o firme, mesmo sem romaneio. Valor pela regra de hoje
  aplicada ao kg do vínculo: `kg × (total da linha − Funrural) ÷ kg da linha`. Origem `PurchaseFiscalReconciliation`,
  `OriginKey` = chave do vínculo, contrato = o do vínculo (igual à parte A).
- **Remessa:** nenhum vínculo de documento com papel `Remittance` gera firme. Estorno e cancelamento seguem a regra de
  hoje (o firme solto é cancelado).
- Trocar o papel de um documento Pendente não tem efeito financeiro (vínculo `Pending` não gera firme).

## 10. SAP

### 10.1 Lançar

- **Mãe:** o rascunho da nota de entrada leva a marca de entrega futura (`ReserveInvoice = tYES` na Service Layer;
  nome do campo a confirmar na conferência real, 13).
- **Remessa:** o rascunho leva `DocumentReferences` com a mãe: `RefDocEntr` = `SapDocEntry` da mãe, `RefObjType` de
  nota de entrada (`rot_PurchaseInvoice`, a confirmar), `LinkRefTyp` como no complemento da venda. Mãe sem
  `SapDocEntry` (ainda não lançada) → recusa: "Lance a NF mãe no SAP antes da remessa."
- A utilização continua escolhida pelo usuário por linha. Duas chaves opcionais na Integração SAP, "Utilização da NF
  mãe de compra" e "Utilização da remessa de compra", só para **pré-preencher** as linhas quando o papel é definido
  [proposta]. Sem validação cruzada utilização × papel: o SAP devolve o CFOP e a conferência de hoje aponta divergência.

### 10.2 Adotar

`SapPurchaseInvoice` passa a mapear `isIns`; nova entidade de leitura para `PCH21`. `SapAdoptableNote` ganha
`IsReserve` e a referência (DocEntry e chave). A adoção grava o papel e a mãe pela tabela da 6.1. Remessa adotada cuja
mãe não está no Siagro: o documento nasce com papel `Remittance`, sem mãe, **Confirmado** (a nota já existe no SAP), com
o aviso "Remessa sem NF mãe no Siagro. Dê entrada na NF mãe nº {0} e vincule." e sem poder receber vínculo de cobertura
até a mãe ser informada [proposta; exceção à regra "remessa sem mãe não confirma", porque a adoção não pode recusar o
que o fiscal já lançou].

Informar a mãe depois, num documento Confirmado e adotado: ação própria "Informar NF mãe" (permissão
`FISCAL_COVERAGE_MANAGE`), que só preenche o ponteiro; não grava nada no SAP.

### 10.3 Sincronização

Nada novo: cancelamento no SAP já é acompanhado. A marca `isIns` e a referência não são relidas depois da entrada.

## 11. Telas

- **Formulário do Documento de Entrada:** campos "Entrega futura" e "NF mãe" (6.1), visíveis só com a cobertura de
  compra ligada.
- **Detalhe da mãe:** bloco "Entrega futura" com faturado, remetido, a remeter (kg e R$), a situação da seção 8 e a
  lista das remessas (número, data, kg, R$, situação do documento), com link.
- **Detalhe da remessa:** link para a mãe e o saldo dela depois desta remessa.
- **Seção "Cobertura fiscal":** na mãe, o diálogo de vínculo só oferece "só o contrato"; na remessa, o seletor de
  contrato lista só os contratos cobertos pela mãe.
- **Contrato de compra:** bloco "Entrega futura" na seção de cobertura fiscal: uma linha por mãe (número, faturado,
  remetido, a remeter, situação). As entregas continuam mostrando a cobertura pelas remessas.
- **Caixa de NF-e recebidas:** coluna "Entrega futura" (NF mãe / Remessa, pelo CFOP do XML quando ainda sem entrada,
  pelo documento depois) e filtro [proposta].

## 12. O que fica para quem constrói

- Nome e forma exatos do campo calculado/DTO do saldo da mãe e das rotas OData.
- Como o `CHECK` e os índices de `FISCAL_COVERAGE_LINKS` acomodam o `Kind` novo.
- Lista completa das consultas de compra que somam vínculos (7.3).
- Onde a contranota herda o papel (6.2).

## 13. Verificação

- Testes automatizados por regra (papel, mãe, recusas, somas com e sem `FutureDeliveryInvoice`, firme, saldo e as cinco
  situações, adoção com `isIns` e `PCH21`).
- SQL Server local com SAP de mentira: migrations, as consultas novas (tradução e plano), o rascunho enviado.
- Navegador com SAP de mentira: mãe → remessas → concluída; remessa a maior; contrato encerrado com falta; adoção das
  duas; STANDALONE igual.
- **Conferência real no SAP de teste, só com autorização do usuário dada na hora:** lançar uma mãe e uma remessa pela
  aplicação e conferir `OPCH.isIns = 'Y'` e a linha em `PCH21`. É o único ponto que o SAP de mentira não prova (nomes
  de campo da Service Layer para a marca e para a referência de nota de entrada).

## 14. Critérios de aceite

- NF mãe de 100 t com remessas de 60 t: contrato aberto → "em andamento"; contrato encerrado → "pendente de devolução"
  de 40 t.
- Remessas somando 105 t → "pendente de complemento" de 5 t, sem recusa.
- O contrato mostra as entregas cobertas pelas remessas e a mãe em bloco próprio; nada conta duas vezes.
- Um só título firme, o da mãe; nenhuma remessa gera financeiro.
- A remessa lançada pelo Siagro chega ao SAP com a "Referência NF" apontando a mãe.
