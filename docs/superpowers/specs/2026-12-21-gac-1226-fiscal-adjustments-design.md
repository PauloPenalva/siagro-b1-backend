# GAC-1226: cobertura fiscal, projeto 2 (complemento, devolução só fiscal e ajuste contábil)

Data: 21/12/2026. Só `Erp=SAPB1` (Yokotobi); STANDALONE não muda [usuário, 21/12]. Continua o projeto 1
(`2026-12-16-gac-1226-fiscal-coverage-sales-load-design.md`), que está em `main` e não foi implantado.

Marcação: **[usuário]** = decidido pelo usuário ou escrito nos requisitos da Yokotobi; **[proposta]** = escolha minha,
a corrigir na leitura.

## 1. Intenção

O projeto 1 mostra o saldo (Real − Fiscal) de cada entrega, em kg e em R$, mas a única saída para zerá-lo é cancelar a
NF e emitir outra. O projeto 2 dá os documentos que zeram o saldo [usuário]:

- Falta NF (saldo positivo): **complemento**.
- Sobra NF (saldo negativo): **devolução só fiscal**, emitida pela Yokotobi ou pelo cliente.
- Cliente não manda a devolução da quebra: **ajuste por lançamento contábil**, sem NF.

Dois caminhos de emissão [usuário]:

- **Pela carga (RS3)**: o faturamento emite o que o destino exige para descarregar, sem depender do fiscal.
- **Tela avulsa do fiscal (RS6 a RS12)**: sem partir de carga, rateando entre contratos, entregas e cargas, podendo
  emitir primeiro e ratear depois.

### Como a Yokotobi faz hoje (lido na `SBO_YOKOTOBI_YJ_TST`, grãos, 2026)

| Documento | Notas | Forma |
|---|---|---|
| Complemento "EXP Qtde e Vl" (utilização 87) | 906 | kg e valor |
| Complemento "EXP Valor" (165) | 206 | quantidade 1, só valor |
| Complementos 164, 171, 172 | 64 | internos e de quantidade |
| Nota de crédito de venda (devolução) | ~2.300 | maioria nota do cliente (sequência −2); o resto, própria, baseada na venda |

Todo complemento é uma nota de saída **sem base** em outro documento e com **exatamente uma** NF referenciada
(tabela `INV21`, 1.176 de 1.176). Bate com a RS7: o cliente cita uma NF, mesmo quando o complemento cobre outras.

### Duas partes, cada uma com plano e revisão próprios [usuário, 21/12]

- **Parte A**: complemento e devolução fiscal própria, pela carga e pela tela avulsa, com rateio (RS3, RS6, RS7, RS11,
  RS12).
- **Parte B**: devolução emitida pelo cliente, rateio com linhas a mais e a menos, ajuste contábil (RS8, RS9, RS10).

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- Emitir complemento (de valor, ou de quantidade e valor) e devolução fiscal pelo mesmo caminho da venda: esboço no SAP,
  nota, TaxPlus, sincronização, cancelamento.
- Ratear o documento entre entregas de vários contratos e cargas; o que não foi rateado fica visível como saldo a ratear.
- O título a receber acompanha o documento e o rateio [usuário, opção A de 21/12].
- Pesquisar entregas pelo número do contrato do cliente, que fica no campo `Complement` do contrato de venda [usuário].
- Registrar a devolução do cliente pela chave de acesso e ratear com sinais mistos (parte B).
- Encerrar divergência definitiva por lançamento contábil, com motivo e referência (parte B).

Não objetivos
- Entrada (projeto 3) e visões consolidadas e pendências do fiscal (projeto 4, RV4).
- Caixa de documentos recebidos (RE1) e importação de XML da devolução do cliente: a parte B recebe a chave digitada.
- Carta de correção (RG11): segue dependendo da Invent.
- Baixa do título da venda quando a divergência é encerrada por lançamento contábil: o financeiro faz como hoje.
- As tabelas `CUSTOMER_RETURNS` e `CUSTOMER_RETURNS_ITEMS` (migration de 04/08, sem código): ficam como estão, sem uso.
- Complemento de ICMS (`SalesInvoiceType.IcmsComplement`): é do STANDALONE e não muda.

Anti-objetivos
- Documento só fiscal mexer em saldo de contrato, liberação, romaneio, armazém ou no faturado/situação da carga. Quem
  devolve saldo é a conferência de entrega [proposta aceita sem objeção em 21/12].
- Usar `SalesContractAllocation` para esses documentos: toda linha dali mexe em saldo.
- Devolução fiscal cair no caminho da devolução física (fatia 2): reverteria romaneio sem grão ter voltado.
- Vínculo acima do saldo do documento, em kg ou em R$ (RG2). Apagar vínculo.

## 3. Como funciona hoje (o que o desenho toca)

- `FISCAL_COVERAGE_LINKS`: `Kind` só `Invoice` e `Return`; `SalesInvoiceItemKey` obrigatório.
- `FiscalCoverageLinkSync` (Infra): só cria vínculo para documento `Normal` e `Return`, com pesos tirados do ledger de
  alocações. Antes desse filtro, para qualquer tipo, estorna vínculo de documento morto e passa `Pending` a `Active`.
- `FiscalCoverageSummaryService`: Fiscal = soma dos vínculos `Active`, com o próprio sinal, sem filtrar `Kind`. Entrega
  = linha de documento `Normal` (por carga) ou linha com ledger no contrato.
- `FiscalCoverageCreateLinkService`: a NF que cobre precisa ser `Normal`; já aceita NF e entrega em documentos
  diferentes; exige R$ proporcional ao kg (`EnsureProportional`).
- `NfeIssuanceGate.IsActiveForDocumentAsync`: em SAPB1 só emite documento **de carga**, `Normal` ou `Return` marcado.
- `SapSalesInvoiceDraftBuilder`: só `Normal`, item único. A utilização da linha é sobrescrita pelo complemento fiscal do
  contrato (`SalesInvoicesFiscalComplementApplier`). `SapDraftRequest` não tem NF referenciada.
- `SapSalesReturnDraftBuilder`: `BuildBased` (nota própria, `BaseType 13` numa única nota) e `BuildExternal` (nota do
  cliente, sequência −2).
- Devolução em SAPB1 só nasce pela recusa de carga. A confirmação (`SalesInvoicesConfirmService`) fecha itens, marca a
  origem, grava alocação negativa, recalcula `ReturnedQuantity`, liberações e carga.
- Título firme (`FinancialDocumentsSalesFirmSyncService`): por linha × contrato, repartido pelo ledger; sem ledger, tudo
  para o contrato da linha. Devolução compensa sozinha o firme da linha de origem
  (`FinancialDocumentsNettingService`). Linha sem contrato: `FinancialDocumentsSalesNoContractService`, que deixa
  devolução de fora.
- `SalesInvoiceDependents`: recusa cancelar NF com devolução viva (RG9).
- Permissão `FISCAL_COVERAGE_MANAGE`; chaves em `SAP_INTEGRATION_SETTINGS`.

## 4. Caminhos considerados

1. **Estender o documento de saída (escolhido pelo usuário em 21/12).** Complemento e devolução fiscal são
   `SalesInvoice`; emissão, cancelamento, arquivos fiscais, título e sincronização já existem.
2. **Entidade própria de ajuste fiscal.** Separa bem, mas duplica tudo isso e contraria a opção A do financeiro.
3. **Só adotar a nota lançada no SAP e ratear.** Não atende a RS3 e repete o vínculo de NF do SAP desligado em novembro.

## 5. Modelo

### 5.1 Documentos

| Documento | Como se grava | No SAP |
|---|---|---|
| Complemento | `SalesInvoiceType.Complement = 3` (novo) | nota de saída sem base, com uma NF referenciada |
| Devolução fiscal própria | `SalesInvoiceType.FiscalReturn = 4` (novo), `IsNfeReturn = true` | nota de crédito baseada na NF devolvida |
| Devolução do cliente (parte B) | `FiscalReturn`, `TaxDocumentIssuedByThirdParty = true` | nota de crédito externa (sequência −2) |

Tipo novo em vez de marca na devolução [proposta]: todo código que hoje trata `Return` (recusa, romaneio, alocação,
`ReturnedQuantity`, liberações, carga, conferência, relatórios, cancelamento) passa a **não** enxergar a devolução
fiscal, e só entra nela quem for ligado de propósito (montador do SAP, emissão, título, dependentes, situação do
vínculo). É o inverso mais seguro para o anti-objetivo: esquecer um ponto deixa de fazer algo, em vez de mexer em saldo.

Comum aos três [proposta]:
- Um cliente, uma filial, **uma linha, um produto** (o montador do SAP já exige item único).
- **NF citada** em `SalesInvoiceOriginKey`: obrigatória no complemento e na devolução própria, opcional na do cliente.
  Precisa ser `Normal`, do mesmo cliente, com nota no SAP (`SapDocEntry`) e viva. É dado fiscal: não decide o rateio
  (RG3).
- `ShipmentLoadKey` preenchido só quando emitido pela carga; serve para listar o documento na carga.
- Nenhuma linha em `SALES_CONTRACTS_ALLOCATIONS`. `SalesContractKey` da linha fica nulo.

Complemento:
- O operador escolhe a **utilização** entre as do SAP [usuário]. Ela não é sobrescrita pelo complemento fiscal do
  contrato.
- Produto, unidade e fator de kg são os da linha da NF citada; o operador não escolhe produto [proposta].
- Informa valor e quantidade. **Quantidade zero = só de valor**: a linha é gravada com quantidade 1, preço igual ao
  valor e a marca `ValueOnly` (coluna nova em `SALES_INVOICES_ITEMS`); o teto em kg do rateio é zero e o kg da linha
  no resumo é zero [proposta, pelo padrão das utilizações 165 e 171].
- Com quantidade, o preço é valor ÷ quantidade, como na venda.

Devolução fiscal própria:
- Sai de **uma** NF (a que sobra) e de uma linha dela (`SalesInvoiceItemOriginKey`). Preço = o da NF.
- Teto: quantidade da linha da NF menos as devoluções vivas dela, físicas e fiscais. Se a devolução passar do que a NF
  tem de sobra (vínculos da NF acima do Real das entregas dela), a tela avisa e não bloqueia [proposta].
- Confirmação e cancelamento não têm nada de físico: nem marcar origem, nem romaneio, alocação, `ReturnedQuantity`,
  liberações ou recálculo da carga. Só contabilização, título, esboço no SAP e vínculos.

A nota avulsa que já existe, com efeito no contrato (`SalesContractAllocationOrigin.FiscalAdjustment`), **não muda**:
segue fora da cobertura, como no projeto 1, e não aparece na tela nova. Em SAPB1 ela não emite no SAP [proposta].

### 5.2 Vínculos

`FiscalCoverageKind` ganha `Complement = 2`, `FiscalReturn = 3`, `AccountingAdjustment = 4`. A situação do vínculo
(`FiscalCoverageRules.StateOf`) passa a tratar os dois tipos novos de documento como trata `Normal` e `Return`.

| Regra | Como fica |
|---|---|
| Quem cria | Sempre a tela, com a proposta de rateio que o usuário confirma; `Origin = Manual`. A sincronização nunca cria vínculo desses tipos. |
| Sinal | Complemento: positivo. Devolução própria: negativo. Devolução do cliente: livre por linha (RS9). |
| Teto (RG2) | Soma dos vínculos não estornados ≤ kg e ≤ R$ da linha do documento. Na devolução do cliente vale a soma **com sinal**: está toda rateada quando fecha com a NF. |
| Kg × R$ | Independentes. `EnsureProportional` não se aplica a esses tipos. |
| Entrega aceita | A mesma do projeto 1: `Normal`, confirmada ou devolvida, a partir da data de início, mesmo cliente, mesmo produto (`CoverageRequireSameItem`), contrato com volume na entrega. |
| Acima da falta ou sobra da entrega | O servidor aceita; a tela avisa que o saldo da entrega vai inverter. |
| Situação (RG1) | `Pending` até a NF autorizar; a sincronização passa a `Active`. Devolução do cliente: `Active` com número e chave, como hoje. |
| Estorno (RG5) | Como no projeto 1: motivo, usuário e data; reabre o saldo a ratear. |
| Documento cancelado | A sincronização estorna os vínculos (já faz para qualquer tipo). |
| Entrega cancelada | Vínculos de ajuste que apontam para ela são estornados pelo sistema, motivo "Entrega cancelada"; o documento volta a ter saldo a ratear. |
| Entrega movida de contrato (RS5) | Os vínculos de ajuste acompanham: estorna e recria nas proporções novas, como os da NF normal. |

**Saldo a ratear** de um documento = linha − vínculos não estornados, em kg e em R$. É o que permite emitir primeiro e
ratear depois (RS6).

### 5.3 Ajuste contábil (parte B, RS10)

Vínculo sem NF: `SalesInvoiceItemKey` passa a aceitar nulo; colunas novas `AdjustmentReason` (obrigatório) e
`AccountingReference` (obrigatória, texto livre: número do lançamento no SAP). `Active` ao gravar, estornável.

- Só em entrega com apuração **definitiva** [proposta].
- Quantidade e valor = o saldo da entrega no contrato, por padrão, editáveis, com o sinal do saldo.
- No resumo entra numa soma própria: **Saldo = Real − Fiscal − Ajustes**. O Fiscal continua sendo só NF. A tolerância
  (`WithinTolerance`) olha o Saldo novo.
- Não gera título nem documento no SAP.
- Sem NF, o vínculo vale por si: `Active` até ser estornado; o resumo e a sincronização não podem supor que há linha de
  NF. A coluna anulável e as duas colunas novas entram já na migration da parte A, para não haver duas.

### 5.4 Resumo

`FiscalCoverageSummaryDto` e a entrega ganham `Adjustments` (kg e R$) e, por documento, o saldo a ratear. Os vínculos
listados mostram o tipo novo. O Fiscal passa a somar complemento (+) e devolução fiscal (−) sem mudança de fórmula.

## 6. Emissão no SAP

- `NfeIssuanceGate`: passa a aceitar `Complement` e `FiscalReturn`, com ou sem carga.
- Complemento: montador próprio, no molde do da venda. Nota de saída sem base, utilização da linha, sem transporte nem
  pesos. A NF citada vai como documento referenciado.
  Formato lido na Service Layer do SAP de teste em 22/12 (nota 309604, utilização 165, só leitura): coleção
  `DocumentReferences` do documento, um item com `RefDocEntr` = `DocEntry` da NF citada,
  `RefObjType = "rot_SalesInvoice"` e `LinkRefTyp = "lrt_00"`; o SAP preenche sozinho número, série, modelo, data e
  CNPJ. `SapDraftRequest` ganha essa coleção. A gravação pelo esboço e o XML com a NF referenciada e a finalidade da
  utilização se conferem na conferência real (§11); se a Service Layer recusar a coleção no esboço, a alternativa é o
  texto em `Comments`, como a devolução já faz.
- Texto padrão, editável: "COMPLEMENTO PARA PAGAMENTO REFERENTE A NOTA FISCAL Nº {número}". Vai nas informações
  complementares (`TaxPayerComments` → `ClosingRemarks`), como na venda; o `Comments` do SAP continua levando a
  referência do Siagro, de que a recuperação de esboço depende.
- Devolução fiscal própria: `SapSalesReturnDraftBuilder.BuildBased`, sem mudança.
- Devolução do cliente (parte B): registrar no Siagro também lança a nota de crédito externa no SAP, por
  `BuildExternal` e `SapSalesReturnTaxDocumentService` [usuário, 22/12].
- Faturar, Transmitir, sincronização, arquivos fiscais e cancelamento: os mesmos da venda. A tolerância de valor é a
  `SapAmountTolerance`. O valor do SAP (`SapLineTotal`) vale como teto em R$, como no projeto 1.

## 7. Financeiro [usuário: opção A em 21/12; título por documento em 22/12]

O título é **do documento, não do rateio** [usuário, 22/12]:

- **Complemento**: títulos a receber do documento, sem contrato, pela condição de pagamento informada nele, pelo
  mecanismo que já existe (`FinancialDocumentsSalesNoContractService`, que passa a aceitar `Complement`). Nascem na
  confirmação, como na venda.
- **Devolução fiscal própria**: título de devolução repartido pelos contratos da linha da NF devolvida (o ledger dela),
  compensando sozinho o firme dessa linha, que é o que a devolução já faz hoje.
- **Devolução do cliente sem NF citada**: título de devolução do documento, sem contrato e sem compensação automática.
- Criar, estornar ou mover vínculo **não mexe em título**. Assim o rateio é sempre possível, antes ou depois do
  pagamento, e o ajuste fiscal não cria bloqueio novo no cancelamento nem na realocação de entregas.
- Ajuste contábil: sem título.

Custo desta forma: o valor do complemento não aparece no saldo a receber de cada contrato, só no do cliente.
Alternativa descartada pelo usuário em 22/12: título por contrato seguindo o rateio. Mostra o complemento no contrato, mas todo
vínculo passaria a depender de o título estar solto: complemento pago antes do rateio não poderia mais ser rateado sem
estornar a baixa.

## 8. Cancelamento (RG9)

`SalesInvoiceDependents` passa a contar, além das devoluções, os **complementos vivos que citam a NF** e as **devoluções fiscais
vivas** da NF. O aviso antes de cancelar (RG10) lista também os vínculos de ajuste que
apontam para entregas da NF e serão estornados (§5.2).

## 9. Telas e permissão

Chave nova `FiscalAdjustmentsEnabled` em `SAP_INTEGRATION_SETTINGS`, desligada, que exige a cobertura ligada [proposta].
Ela só barra **criar** documento e ajuste contábil. Documento já criado segue transmitindo, sincronizando, cancelando e
aparecendo no resumo com a chave desligada.

**Carga (RS3)**: botão "Ajuste fiscal", visível com a chave ligada e NF viva na carga. Abre com:
- tipo já sugerido pelo saldo da carga (falta: complemento; sobra: devolução);
- NF citada ou devolvida, entre as da carga;
- utilização (complemento), quantidade e valor preenchidos com o saldo;
- rateio proposto entre as entregas da carga com saldo, editável.

Emitir pela carga, com o rateio feito no mesmo diálogo, usa a permissão de faturar a carga [proposta, pela RS3].
Ratear depois, estornar vínculo de ajuste e tudo na tela avulsa exigem `FISCAL_ADJUSTMENT_MANAGE` (ou ADMIN). Os
vínculos da NF normal continuam com `FISCAL_COVERAGE_MANAGE`.

**Tela avulsa (RS6, RS11, RS12)**: "Ajustes fiscais de venda", no menu Vendas.
- Lista os documentos de ajuste com tipo, NF, cliente, situação, valor e saldo a ratear. Filtros: cliente, contrato,
  número do contrato do cliente (`SalesContract.Complement`), situação, "com saldo a ratear".
- Novo complemento ou nova devolução fiscal sem carga; na parte B, "Registrar devolução do cliente" e "Ajuste contábil".
- Rateio: busca de entregas por cliente, contrato, número do contrato do cliente, NF e carga, mostrando falta e sobra
  de cada uma; o usuário informa kg e R$ por entrega. Pode gravar sem ratear.
- Permissão nova `FISCAL_ADJUSTMENT_MANAGE`, semeada para ADMIN, sem aprovação (RS12).

O detalhe do documento é o do documento de saída, com a seção de cobertura já existente mostrando o rateio.

**Devolução do cliente (parte B)**: chave de acesso (44 dígitos), número, série, data, produto, quantidade e valor; a
chave é conferida como no projeto 1 ("Conferir chave").

## 10. Banco

App: `SALES_INVOICES_ITEMS.ValueOnly`; `FISCAL_COVERAGE_LINKS.SalesInvoiceItemKey` anulável, `AdjustmentReason`,
`AccountingReference`; `SAP_INTEGRATION_SETTINGS.FiscalAdjustmentsEnabled`. Common: permissão e item de menu (o menu da
Yokotobi precisa do script de costume). Migrations antes do frontend.

## 11. Verificação

- Testes automatizados por regra do §5 ao §8, mais os critérios de aceite:
  - complemento de R$ 10 mil citando uma NF zera dois contratos de R$ 5 mil (RS7);
  - estornar e refazer vínculo não altera a NF e mantém histórico;
  - devolução fiscal não muda saldo de contrato, romaneio nem faturado da carga;
  - devolução do cliente com linhas a mais e a menos fecha com a NF (RS9).
- SAP de mentira local para o ciclo esboço → nota → cancelamento.
- Conferência real na `SBO_YOKOTOBI_YJ_TST`, com autorização do usuário: complemento de valor, complemento com
  quantidade, devolução fiscal da sobra de uma NF antecipada, cancelamento de cada um.

## 12. Em aberto

- Gravação da NF referenciada pelo esboço (o formato de leitura está no §6): confere-se na conferência real.
- Se a nota de crédito baseada da devolução fiscal mexe no estoque do SAP da Yokotobi, e se isso é o que ela quer.
- Invent: carta de correção. Contabilidade: prazos e texto do aviso de cancelamento.

## 13. Deixado a quem constrói

Nomes de serviços e DTOs, forma da busca de entregas, desenho exato dos diálogos, e se o montador do complemento é
classe nova ou ramo do montador da venda.
