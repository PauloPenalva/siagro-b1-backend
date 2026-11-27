# GAC-1226 fase B — Nota de venda criada no SAP pela Service Layer (fatia 1: venda a partir da carga)

Data: 26/11/2026. Cliente: Yokotobi. Modo `Erp = SAPB1`, com um ponto que também muda o STANDALONE (observações
da nota, seção 9). Sucede a série `2026-11-16…2026-11-24-gac-1226-*`: **o vínculo manual daquelas specs é
desligado** (seção 2A) e, onde este documento as contradiz, vale este. A nota passa a nascer no Siagro; para a
nota que ainda nascer no SAP, o usuário digita o número em "Informar Nota Fiscal".

Marcação usada abaixo: **[usuário]** = decisão do usuário nesta data; **[proposta]** = escolha minha, a conferir na
leitura.

## 1. Intenção

Hoje a Yokotobi digita a mesma operação duas vezes: a carga no Siagro e a nota no SAP (cliente, item, quantidade,
transportadora, placa), e depois vincula uma à outra. O vínculo do GAC-1226 conferiu a consistência, mas não tirou
a digitação; as frentes de divergência existem em parte para administrar a diferença entre os dois lançamentos.

A logística passa a operar **as mesmas telas e ações do modo STANDALONE** — "Faturar" na carga, "Transmitir NF-e"
no documento de saída — e o Siagro cria a nota no SAP pela Service Layer. Imposto, numeração, transmissão à SEFAZ
e SPED continuam no SAP e no add-on fiscal InvOne. **[usuário]**

## 2. Escopo: cinco fatias, esta spec cobre a primeira

1. **Venda a partir da carga (esta spec).** Fixa também a arquitetura comum das outras.
2. Devolução de venda (A/R Credit Memo baseado na nota de origem).
3. Entrada de terceiro (escrituração no "Confirmar").
4. Entrada de emissão própria (na Yokotobi é a maioria das entradas de grãos).
5. Devolução de compra.

Cada fatia tem spec própria e é verificada na base de teste do SAP antes da seguinte. **[usuário]**

## 2A. Fatia 0 — desligar o vínculo e reabilitar "Informar Nota Fiscal"

O vínculo de NF do SAP não se mostrou eficiente e é desligado. **[usuário]** Ele está na `main` e nunca foi
implantado na Yokotobi, então não há documento vinculado em produção.

**Sai junto com a fatia 1, numa entrega só.** **[usuário, 27/11/2026]** Consequência: até essa entrega, a `main`
não pode ser implantada na Yokotobi, ou o vínculo vai junto.

O "Faturar" em SAPB1 oferece o seletor "Tipo de documento" com **"NF-e"** e **"Outros / Sem NF"**. **[usuário]**
Quando for NF-e em filial ligada, número, série, chave e autorização são preenchidos sozinhos pelo retorno do
SAP, como no STANDALONE (seções 8.4 a 8.6); "Informar Nota Fiscal" fica para o documento "Outros" e para a nota
emitida à mão no SAP em filial desligada.

- **Carga:** os botões "Vincular NF do SAP" e "Desvincular NFs do SAP" e a tabela de divergências saem da tela.
  As ações do backend (`ShipmentLoadsLinkSapInvoice`, `ShipmentLoadsUnlinkSapInvoices`, as funções de lista e de
  prévia) passam a recusar com "Vínculo de NF do SAP desativado". **[proposta: desligar, sem apagar código nem
  tabelas; a remoção fica para depois que a fatia 1 estiver em produção]**
- **"Faturar" em SAPB1:** deixa de forçar "Outros / Sem NF" (`ShipmentBillingCreateSalesInvoiceService` 83-96). O
  documento nasce com o tipo escolhido no seletor; o aviso "use Vincular NF do SAP" sai do diálogo e nenhum
  aviso entra no lugar. Em filial desligada, o documento NF-e nasce sem número, à espera do "Informar Nota
  Fiscal", como era antes do GAC-1226. **[proposta]**
- **"Informar Nota Fiscal" volta em SAPB1.** **[usuário]** O botão e o diálogo foram removidos da lista de
  Documentos de Saída no commit `c9cd231` do frontend; a ação `SalesInvoicesSetDocumentNumber` continua no
  backend. Restaurar botão, diálogo (`NotaFiscalDialog.fragment.xml`), auxiliares e testes a partir daquele
  commit, visíveis **só em SAPB1**. Em STANDALONE o botão continua oculto (decisão de 16/11).
- **Sincronização:** o job e a tela "Integração SAP" ficam; passam a servir à fatia 1.
- **Frentes 2 a 6 de divergência:** canceladas junto com o vínculo. O registro de divergência deixa de receber
  linhas.

Verificação: lista de Documentos de Saída em SAPB1 com o botão e o diálogo gravando número, série e chave;
"Faturar" em SAPB1 gerando documento NF-e sem número; carga sem os botões de vínculo; STANDALONE sem mudança.

## 3. Objetivos

- Em filial ligada, "Faturar" da carga cria um **esboço de nota de saída** no SAP e confirma o documento no
  Siagro. Se o SAP recusar, nada é gravado e o erro aparece na tela. **[usuário]**
- "Transmitir NF-e" **efetiva o esboço em nota**; o InvOne transmite. A logística faz isso desde o primeiro dia,
  sem etapa de conferência do Fiscal. **[usuário]**
- O Siagro mostra "aguardando autorização" e depois número, série, chave e protocolo, lidos de volta do SAP.
- A seção "Complemento Fiscal" do contrato de venda funciona em SAPB1 (natureza e condição de pagamento do SAP).
  **[usuário]**
- Sequência de nota fiscal e depósito são escolhidos de listas vindas do SAP e gravados no Siagro. **[usuário]**
- As observações da nota passam a levar motorista, local de entrega, local de carregamento e reboque, **nos dois
  modos**. **[usuário]**
- A ligação é por filial: filial desligada continua exatamente como hoje.

## 4. Não-objetivos

- Fatias 2 a 5. Em SAPB1, "Devolver", complemento de ICMS, recusa de carga e todo o Documento de Entrada
  continuam como estão hoje.
- O Siagro calcular imposto ou falar com a SEFAZ em SAPB1. (Alternativa avaliada e descartada: seção 7.)
- Cancelamento, carta de correção, inutilização e complemento pelo Siagro em SAPB1: continuam no SAP. O
  cancelamento feito no SAP já volta para o Siagro pelo job existente.
- Mostrar no Siagro os tributos calculados pelo SAP, o DANFE ou o XML; enviar e-mail da NF-e.
- Contrato em dólar e documento com mais de um item.
- Documento de saída avulso (sem carga) em SAPB1: continua como hoje, sem NF-e. **[proposta]**
- Mais de uma empresa do SAP no mesmo deploy (seção 8.2).
- Pedido do cliente (`xPed`/`nItemPed`) em SAPB1.
- Apagar o código e as tabelas do vínculo e da divergência (a fatia 0 só desliga).
- Conferir saldo de estoque no SAP antes de enviar. **[usuário: ignorar]**

## 5. Anti-objetivos

- Nota ou esboço em dobro no SAP por repetição de clique, timeout ou queda no meio.
- Documento confirmado no Siagro, em filial ligada e do tipo NF-e, sem esboço correspondente no SAP.
- Qualquer mudança de comportamento do STANDALONE além das observações da nota (seção 9). Em especial, o serviço
  que hoje emite as notas da CEAGUI (`NfeIssueServiceBase` e subclasses) **não é alterado**.
- Siagro e SAP discordarem em silêncio sobre quantidade ou valor da nota.
- Senha do SAP gravada no repositório.

## 6. Fatos levantados (26/11/2026)

Lidos pela Service Layer na cópia de teste `SBO_YOKOTOBI_YJ_TST` (cópia da produção de ~17/11/2026, SAP 10.0,
`https://192.168.1.144:50000/b1s/v2`):

- **Nota real de venda de soja** (filial 3, depósito 02): `SequenceCode` 44, `SeriesString` "1", `SequenceModel`
  "39"; linha com `Usage` 70 (CFOP 5502), `TaxCode` RTS-0001; `TaxExtension` com `Incoterms` "0", `Carrier`,
  `Vehicle`, `VehicleState`; pesos zerados; sem documento base; `PaymentGroupCode` -1 ("À Vista") com vencimento
  ajustado à mão para 3 dias depois.
- **`ClosingRemarks` é digitado à mão** e traz base legal, local de entrega (terminal, CNPJ, endereço), contrato da
  trading, motorista (nome, CPF, CNH), placas do reboque e local de carregamento.
- **Esboço mínimo aceito** (`POST /Drafts`, criado e apagado no levantamento): `DocObjectCode: "oInvoices"`,
  `CardCode`, `BPL_IDAssignedToInvoice`, linha com `ItemCode`, `Quantity`, `UnitPrice`, `WarehouseCode`, `Usage`.
  O SAP determinou sozinho `TaxCode`, `CFOPCode`, CST e IBS/CBS a partir da utilização. **Não** preenche a
  sequência (o modelo deriva dela; `SequenceCode` 1 não é NF-e) nem o transporte; ambos foram aceitos por `PATCH`.
- **Erro visto:** `1320000258 - Select business partner assigned to specified branch` (cliente não atribuído à
  filial no SAP).
- Itens de grãos são item de estoque, sem lote, em KG; a empresa bloqueia estoque negativo.
- 45 condições de pagamento (`PaymentTermsTypes`); filiais 1, 3, 4, 5, 6, 7, 8 com depósito padrão próprio.
- A sequência de nota fiscal (tabela `NFN1`) **não tem entidade na Service Layer**: leitura por SQL.
- **Efetivar o esboço foi exercitado em 27/11/2026:** `POST DraftsService_SaveDraftToDocument` com
  `{"Document":{"DocEntry":131416}}` respondeu 204, sem corpo e sem `Location`; o esboço ficou fechado e nasceu
  a nota 310026 (NF 198233, série 1, modelo 39). O estoque não barrou nem se moveu. A nota não informa o esboço
  de origem pela Service Layer. `Comments` é copiado do esboço para a nota e aceita
  `$filter=contains(Comments,'…') and CardCode eq '…'` nas duas entidades (conferido).
- O InvOne transmite sozinho a nota criada. **[usuário]** O banco do InvOne é o mesmo para produção e
  homologação. **[usuário]**
- O usuário de integração é o `manager`, por orientação da consultoria SAP. **[usuário]** O usuário `idx` da
  Service Layer não enxerga nem grava documentos.
- O InvOne da base de teste aponta para a homologação da SEFAZ. **[usuário]**

No código (branch `main` em 26/11/2026):

- O backend não grava nada no SAP. `B1SLayer` 2.1.2 está referenciado em `SiagroB1.Infra.csproj` e nunca foi
  usado; `SAPB1:ServiceLayerUrl` existe nos appsettings da Yokotobi e no instalador, e ninguém o lê.
- Em STANDALONE, "Faturar" (`ShipmentBillingCreateSalesInvoiceService`) cria o documento e já o deixa
  **Confirmado**; "Transmitir NF-e" (`SalesInvoicesIssueNfe`) exige Confirmado.
- Em SAPB1 o mesmo serviço força `TaxDocumentKind = Other` e `WithoutTaxDocument = true` (linhas 83-96).
- `TaxCalculationGate` (STANDALONE **e** `Branch.IssuesNfe`) responde, em 19 arquivos, a duas perguntas
  diferentes: "o Siagro calcula imposto?" e "esta filial emite pelo fluxo do Siagro?".
- O Complemento Fiscal do contrato (`SalesContractFiscalComplement`) já valida a natureza pelo `IUsage` (que em
  SAPB1 lê o `OUSG`); a condição de pagamento é validada na tabela local; a tela esconde a seção por
  `ui>/standalone`.
- `SapInvoiceSyncService` só preenche a chave e trata cancelamento; não toca `NfeStatus`, número nem série.
- A filial do Siagro corresponde à do SAP por convenção: `Branch.Code == BPLId` em texto.

## 7. Abordagens

**Quem emite.** (a) O Siagro emite pela SEFAZ e escritura no SAP: descartada — duplicaria a tributação que vive no
SAP, exigiria gravar no banco do InvOne e criaria dois emissores no mesmo CNPJ. (b) **O Siagro cria o documento no
SAP e o InvOne emite: escolhida.** **[usuário]**

**Onde o código do SAP se encaixa.**

1. *Um serviço de emissão com a transmissão trocável.* Reorganiza `NfeIssueServiceBase`. Quase todos os passos
   dele são da SEFAZ (série, certificado, numeração, XML, assinatura); sobra pouco em comum e a mudança mexe no
   código que emite as notas da CEAGUI.
2. ***Serviço próprio do SAP atrás das mesmas telas e ações: escolhida.*** **[usuário]** A versão SEFAZ ou SAP de
   cada serviço é registrada por modo na inicialização, como já ocorre com `IUsage`, `IAgentService` e
   `ISapFiscalDocumentSource`. O código do STANDALONE não é tocado. Custo: algumas pré-condições ficam repetidas.
3. *Fila em segundo plano.* Resiste a SAP fora do ar, mas o erro só aparece depois do clique, o que contraria
   "Faturar falha na tela se o SAP recusar".

## 8. Desenho

### 8.1 Duas perguntas, dois portões

- `TaxCalculationGate` fica como está: o Siagro calcula imposto (STANDALONE e `IssuesNfe`).
- Novo `NfeIssuanceGate.IsActiveAsync(branchCode)`: a filial emite pelo fluxo do Siagro. Verdadeiro quando
  `Branch.IssuesNfe`, nos dois modos; em SAPB1 exige ainda sequência e depósito do SAP preenchidos na filial.
  **[proposta]**

Só os pontos da venda normal passam a perguntar ao portão novo nesta fatia:

| Ponto | Hoje | Passa a |
|---|---|---|
| `ShipmentBillingCreateSalesInvoiceService` 83-96 (força "sem NF" em SAPB1) | sempre em SAPB1 | removido na fatia 0; com o portão novo ligado, cria o esboço (8.4) |
| `SalesInvoicesFiscalComplementApplier` (natureza, condição e texto do contrato) | portão de imposto | portão novo |
| `SalesInvoiceNfeLock.IsConfirmedFrozen` e seus quatro chamadores | portão de imposto | portão novo |
| `SalesInvoicesConfirmService` 189 (NF-e denegada/cancelada não confirma) | portão de imposto | portão novo |
| Exposição para a tela | `TaxCalculationIsActive` | acrescenta `NfeIssuanceIsActive` |

Os demais usos (devolução, complemento de ICMS, recusa em duas etapas, Documento de Entrada, financeiro) ficam no
portão de imposto e mudam nas fatias deles. `NfeIssueServiceBase` continua no portão de imposto.

**Alcance em SAPB1.** As regras novas valem só para o documento **nascido do "Faturar" da carga em filial
ligada**. Em filial desligada vale a fatia 0: o documento nasce sem número e o usuário usa "Informar Nota
Fiscal". O documento avulso não muda. **[proposta]**

"Informar Nota Fiscal" recusa documento emitido pelo Siagro (`SapDraftEntry` preenchido): número, série e chave
dele vêm do SAP.

### 8.2 Cliente da Service Layer

- `ISapServiceLayerClient` (interface em `SiagroB1.Domain/Interfaces`, implementação em `SiagroB1.Infra` sobre o
  `B1SLayer`), registrado só em `case "SAPB1"` do `Program.cs`. Operações desta fatia: criar esboço, apagar
  esboço, efetivar esboço, localizar documento pela referência.
- Configuração: `SAPB1:ServiceLayerUrl` (já existe), `SAPB1:CompanyDB`, `SAPB1:UserName`, `SAPB1:Password` e
  `SAPB1:AllowUntrustedCertificate` (o servidor usa certificado autoassinado). A senha entra por variável de
  ambiente ou pelo instalador, nunca no repositório. **O instalador (`ServiceSettingsMapper.cs`) é atualizado
  junto**, por regra do usuário para toda mudança de appsettings.
- **Uma empresa do SAP por deploy.** O banco do SAP já é por deploy (`ConnectionStrings:SapDB`;
  `Company.SapCompanyDb` existe e não é usado). O portão novo só liga na empresa padrão do deploy, e o cliente
  recusa gravar se `SAPB1:CompanyDB` for diferente do banco de `ConnectionStrings:SapDB`. Isso impede que um
  ambiente de homologação do Siagro, que hoje lê o SAP de produção, crie nota na produção. **[proposta]**
- Sessão reaproveitada entre chamadas e renovada quando expira (30 min no servidor).
- Erro do SAP vira exceção de negócio com a mensagem original, prefixada por "O SAP recusou:".

### 8.3 Registro do pedido e referência (idempotência)

- Tabela nova `SAP_DOCUMENT_REQUESTS` (entidade `SapDocumentRequest`): documento do Siagro (tipo e chave),
  operação (criar esboço, efetivar, apagar), referência única, estado, `SapDraftEntry`, `SapDocEntry`, último
  erro, usuário e datas.
- O registro é gravado **fora da transação de negócio**, antes da chamada ao SAP, para sobreviver ao rollback.
- **Nenhum campo novo é criado no SAP.** **[usuário]** O elo fica no Siagro: `SapDraftEntry` (esboço) e
  `SapDocEntry`/`SapDocNum` (nota), no documento de saída.
- A referência única vai no texto de `Comments` do esboço, no formato fixo `SIAGRO <referência>` seguido do
  número do documento e da carga; o SAP copia `Comments` para a nota. Antes de repetir uma chamada de resultado
  desconhecido (timeout), e para achar a nota depois de efetivar, o Siagro procura no SAP por
  `contains(Comments,'SIAGRO <referência>')` e o cliente. **[proposta]**
- O job de sincronização apaga esboços órfãos: pedido com esboço criado cujo documento do Siagro não existe.

### 8.4 "Faturar" em filial ligada

O esboço acompanha o estado Confirmado: nasce quando o documento fica Confirmado e é apagado quando deixa de
estar (8.8). `ISalesInvoiceErpDraft.CreateAsync(invoice)` é chamado, **antes do commit**, em dois lugares:

- `ShipmentBillingCreateSalesInvoiceService`, depois de confirmar o documento e alocar o contrato;
- `SalesInvoicesConfirmService`, quando um documento nascido de carga, normal e do tipo NF-e, é confirmado de novo
  depois de um estorno e está sem `SapDraftEntry`. Sem isso o documento reconfirmado nunca poderia ser
  transmitido. **[proposta]**

Em STANDALONE e em filial desligada a implementação é nula. Em SAPB1:

1. Recusa cedo, com mensagem própria: contrato em dólar, mais de um item, documento que não é NF-e normal.
2. Monta e envia o esboço:

   | Campo do SAP | Origem no Siagro |
   |---|---|
   | `DocObjectCode` | `oInvoices` |
   | `CardCode` | cliente da nota (seção 8.7) |
   | `BPL_IDAssignedToInvoice` | `Branch.Code` convertido |
   | `DocDate` | data de emissão do documento |
   | `PaymentGroupCode` | condição de pagamento do Complemento Fiscal do contrato |
   | `SequenceCode` | `Branch.SapNfSequenceCode` |
   | linha: `ItemCode`, `Quantity` (KG), `UnitPrice` (por KG) | item do documento |
   | linha: `WarehouseCode` | `Branch.SapWarehouseCode` |
   | linha: `Usage` | natureza do Complemento Fiscal do contrato |
   | `TaxExtension.Incoterms` | frete: Cif → "0", Fob → "1", Ter → "2", sem frete → "9" |
   | `TaxExtension.Carrier`, `Vehicle`, `VehicleState` | transportadora, placa e UF do veículo |
   | `TaxExtension.NetWeight`, `GrossWeight` | pesos do documento **[proposta: enviar, embora hoje saiam zerados]** |
   | `ClosingRemarks` | observações do documento (`TaxPayerComments`, seção 9) |
   | `Comments` | `SIAGRO <referência>` (8.3), número do documento e código da carga no Siagro |

3. Grava `SalesInvoice.SapDraftEntry` e copia para o item o `CFOPCode` que o SAP devolveu.
4. Confere o total devolvido pelo SAP com o do documento; diferença acima de R$ 0,01 apaga o esboço e recusa o
   "Faturar". **[proposta]**
5. Commit. Se o commit falhar, apaga o esboço; se isso também falhar, a limpeza de órfãos resolve.

O vencimento não é enviado: o SAP o calcula pela condição de pagamento (por exemplo, "72 horas" no lugar do
ajuste manual de hoje). **[usuário: condição como no STANDALONE]**

A natureza do `OUSG` não tem linha em `USAGE_EFFECTS`, e no faturamento de carga quem move saldo é a origem. Hoje
o `SalesInvoicesUsageGuardService` recusa natureza sem efeito, sem exceção (linhas 92-97); o vínculo só escapa
porque grava a natureza depois da criação. No caminho novo o Complemento Fiscal grava a natureza **antes** do
guard, então a exceção precisa ser construída: documento de carga em SAPB1 não exige efeito configurado.
**[proposta]**

Se o usuário escolher tipo de documento "Outro" no diálogo, nada vai ao SAP (como no STANDALONE).

### 8.5 "Transmitir NF-e" em SAPB1

A ação `SalesInvoicesIssueNfe` passa a depender de `ISalesInvoiceNfeIssuer`. Em STANDALONE o registrado é um
adaptador fino sobre `SalesInvoicesNfeIssueService` (sem mudança de comportamento); em SAPB1,
`SapSalesInvoiceIssueService`:

1. Pré-condições: portão novo ligado; documento normal, Confirmado, tipo NF-e, com `SapDraftEntry` e sem
   `SapDocEntry`; `NfeStatus` Nenhuma; data do documento igual a hoje, com a mesma mensagem de correção do
   STANDALONE **[proposta]**; período de estoque aberto.
2. Efetiva o esboço (`DraftsService_SaveDraftToDocument`). A chamada não devolve o número da nota: o Siagro a
   localiza pela referência em `Comments` (8.3).
3. Grava `SapDocEntry`, `SapDocNum`, `TaxDocumentNumber` (`SequenceSerial`), `TaxDocumentSeries`
   (`SeriesString`) e `NfeStatus = Processing`.
4. Se o SAP recusar (por exemplo, estoque negativo), o documento continua Confirmado com o esboço, `NfeStatus`
   Nenhuma, e o erro fica no pedido e aparece no documento. O usuário corrige e transmite de novo.

Depois que a nota existe no SAP, "Transmitir" não volta a ficar disponível: rejeição da SEFAZ é tratada pelo
Fiscal no SAP/InvOne e o Siagro só reflete a situação. É a única diferença de operação em relação ao STANDALONE.

### 8.6 Retorno do SAP

`SapInvoiceSyncService` é estendido para os documentos emitidos pelo Siagro (`SapDraftEntry` preenchido):

- **Processing → Authorized** quando o InvOne marca autorizada: grava chave, protocolo e data; completa número e
  série se faltarem.
- **Processing → Rejected** quando o InvOne marca rejeitada, denegada ou erro, com o motivo disponível.
- **Cancelada no SAP:** o caminho que a sincronização usa hoje (`SalesInvoicesCancelService.ExecuteAsync`) recusa
  documento com `NfeStatus` Processing ou Authorized. Para o documento emitido pelo Siagro a sincronização marca
  `NfeStatus = Cancelled` e usa `CancelAfterNfeAsync`, que é o caminho do STANDALONE depois do cancelamento da
  NF-e.
- **Esboço ainda não efetivado que sumiu do SAP:** se existe nota originada dele (alguém adicionou pelo SAP), o
  Siagro a adota como se tivesse transmitido; se não existe, marca pendência com o motivo, usando os campos
  `SapCancelPending*` existentes.
- Logo após o "Transmitir" o serviço tenta uma leitura; a tela ganha "Atualizar situação" no documento, que roda
  a sincronização só daquele documento. **[proposta]**

As leituras continuam por SQL (`SapErpDbContext`, `InvOneDbContext`); mapear o que faltar (`ODRF`,
`OINV.draftKey`).

### 8.7 Cliente da nota

Na Yokotobi o contrato é feito num cliente e o faturamento pode sair em outro (regra de 18/11/2026). O diálogo de
"Faturar", em SAPB1, ganha o campo "Cliente da nota", preenchido com o cliente do contrato e editável. O saldo
continua baixando no contrato da liberação escolhida. **[proposta]**

### 8.8 Estorno e exclusão

- Documento com esboço ainda não efetivado: estornar, cancelar ou excluir no Siagro **apaga o esboço no SAP**; se
  o SAP falhar, a operação do Siagro falha.
- Documento emitido pelo Siagro cuja nota já existe no SAP (`SapDraftEntry` e `SapDocEntry` preenchidos):
  estornar, excluir e cancelar ficam **bloqueados** no Siagro, em qualquer `NfeStatus`, inclusive Rejeitada; o
  cancelamento é feito no SAP e volta pela sincronização. É trava nova: hoje `SalesInvoicesCancelService`,
  `SalesInvoicesDeleteService` e `SalesInvoicesReverseConfirmService` não olham `SapDocEntry`. **[proposta]**
- Quantidade e valor da nota são os do documento; não há registro de divergência.

### 8.9 Complemento Fiscal do contrato em SAPB1

- A seção passa a aparecer em SAPB1. Campos: natureza (do `OUSG`, já funciona), condição de pagamento e
  informações adicionais. Pedido e item do cliente ficam ocultos em SAPB1.
- Condição de pagamento por fonte dupla (`IPaymentConditionLookup`): tabela local em STANDALONE; condições do SAP
  (`OCTG`) em SAPB1. O código gravado em `PaymentConditionCode` é o do SAP.
- Contrato sem natureza e condição recusa o "Faturar", como no STANDALONE.

### 8.10 Cadastro da filial

- `Branch` ganha `SapNfSequenceCode` (int?) e `SapWarehouseCode` (texto curto?).
- Formulário da Filial: seção "Integração SAP", só em SAPB1, com os dois campos escolhidos de listas do SAP
  (sequências de `NFN1`, depósitos de `OWHS` da filial), e a chave "Emite NF-e pelo Siagro" visível também em
  SAPB1. Ligar a chave exige os dois campos e a Service Layer configurada. **[proposta para "onde salvar"]**

### 8.11 Dados novos

Uma migration do `AppDbContext` (aditiva, vale para todo banco de empresa, inclusive STANDALONE):
`SALES_INVOICES.SapDraftEntry`, `BRANCHS.SapNfSequenceCode`, `BRANCHS.SapWarehouseCode`,
`SHIPMENT_LOADS.TrailerPlates`, tabela `SAP_DOCUMENT_REQUESTS`. Nenhuma tela nova de menu.

### 8.12 Telas

- **Sinal na tela dividido em dois:** `ui>/taxLocked` continua valendo para campos de imposto calculado; um
  sinal novo (`ui>/nfeFlow`, vindo de `NfeIssuanceIsActive`) comanda botões e situação da nota.
- **Diálogo de "Faturar":** em filial ligada de SAPB1, tipo de documento NF-e por padrão, campos do Complemento
  Fiscal visíveis, "Cliente da nota", e o aviso "o Faturar gera documento sem NF-e" some.
- **Documento de saída:** "Transmitir NF-e" pelo sinal novo; situação "Aguardando autorização do SAP";
  "Atualizar situação"; faixa com o último erro do SAP. "Devolver" e "Complementar ICMS" não mudam.
- **Contrato de venda:** seção Complemento Fiscal em SAPB1.
- **Filial:** seção "Integração SAP".
- **Carga:** campo "Placas do reboque".
- **Lista de Documentos de Saída:** "Informar Nota Fiscal" (fatia 0) não se aplica a documento emitido pelo
  Siagro.

## 9. Observações da nota (os dois modos)

O texto que hoje é digitado à mão no SAP passa a ser montado pelo Siagro, e o mesmo texto vale para a CEAGUI.
**[usuário]**

- No "Faturar", o servidor acrescenta ao fim de `TaxPayerComments` (depois do texto do contrato e do que o
  operador digitou) um bloco com os dados da carga, separado por " | ":
  `LOCAL DE ENTREGA: …` (parceiro de entrega: nome, CNPJ, endereço), `MOTORISTA: nome, CPF, CNH` (do cadastro do
  motorista), `PLACA REBOQUE: …` e `LOCAL DE CARREGAMENTO: …` (origem da carga). Parte sem dado é omitida.
  **[proposta: montar no servidor na criação, e não como sugestão editável no diálogo]**
- O bloco só entra em documento do tipo NF-e, em filial com o portão novo ligado. Filial que não emite pelo
  Siagro (MH Agro, Rodosil, filial SAPB1 desligada) e documento "Outro" não mudam. **[proposta]**
- O bloco fica gravado no documento: o que aparece nele é o que vai para a nota. Em STANDALONE segue para o
  `infCpl` pelo caminho de hoje; em SAPB1, para `ClosingRemarks`.
- Reboque: campo novo e livre na carga, `TrailerPlates` (por exemplo `AAA1B23/CCC4D56`). **[proposta: texto livre
  em vez de reaproveitar o conjunto de veículos do CT-e/MDF-e]**
- O texto padrão da natureza continua só no STANDALONE (a natureza do SAP não tem texto); em SAPB1 a base legal
  vai nas informações adicionais do Complemento Fiscal do contrato.
- Limite de 5.000 caracteres mantido; excedente recusa o "Faturar" com mensagem clara.

## 10. Implantação

Ordem: migration → backend → frontend. Além disso: appsettings da Yokotobi e instalador com as chaves novas;
senha do `manager` no ambiente; por filial, escolher sequência e depósito e
ligar a chave. Filial desligada não muda de comportamento, então o backend pode subir antes de qualquer filial
ser ligada.

## 11. Verificação

- **Testes de unidade** com cliente falso da Service Layer: montagem do esboço; recusa do SAP no "Faturar" sem
  nada gravado; queda entre criar o esboço e o commit; repetição sem duplicar; efetivar; retorno autorizado,
  rejeitado e cancelado; estorno apagando o esboço; filial desligada idêntica a hoje. Os testes atuais de NF-e do
  STANDALONE continuam verdes sem alteração, salvo os de observações.
- **Navegador com SAP de mentira local** (`STUB_SBO_GAC1226`, `STUB_INVONE_GAC1226`): retorno e telas.
- **Navegador em STANDALONE** (`CEAGUI_SIAGRO_DEV`): observações novas no XML em homologação e nada mais mudou.
- **Teste real obrigatório** na base de teste do SAP: faturar uma carga, ver o esboço no SAP, transmitir, InvOne
  autorizar em homologação, Siagro receber número e chave, cancelar no SAP e o Siagro cancelar. Sem esse teste a
  entrega não é dada como verificada.

## 12. Pendências externas

- Acesso de leitura por SQL à base de teste do SAP: o login SQL `idx` não abre `SBO_YOKOTOBI_YJ_TST`, e o Siagro
  lê cadastros (cliente, natureza, sequência, depósito) por SQL. O banco do InvOne é único (`DBInvOne`), já
  acessível; falta confirmar como ele distingue a empresa de teste da de produção na tabela `Process`.

## 13. Fica para quem implementa

- Nomes e colunas reais de `NFN1`, `OWHS`, `OCTG`, `ODRF` e das colunas de data e motivo da tabela `Process` do
  InvOne (conferir no banco; não foram lidos por SQL neste levantamento).
- Como o `B1SLayer` aceita certificado autoassinado e reaproveita sessão (consultar a documentação atual).
- Conversão do preço do contrato para preço por KG e o arredondamento que reproduz o total do SAP.
- Consumidores de `SalesInvoice.PaymentConditionCode` que assumem a tabela local (financeiro) em SAPB1.
- Armadilhas já registradas no projeto: `Rollback`/`Commit` sem transação é silencioso; `CommitMode.Deferred`
  desliga os ganchos de recálculo; serviços novos são registrados à mão em `AddApplicationServices`.
