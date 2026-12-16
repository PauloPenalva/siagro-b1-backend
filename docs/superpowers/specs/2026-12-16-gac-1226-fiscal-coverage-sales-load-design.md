# GAC-1226: cobertura fiscal, projeto 1 (núcleo de vínculos e saída pela carga)

Data: 16/12/2026. Aprovado pelo usuário em 16/12/2026. Só `Erp=SAPB1` (Yokotobi). Parte das cinco fatias da fase B, que estão em `main` e não foram implantadas.

Marcação: **[usuário]** = decidido pelo usuário ou escrito nos requisitos da Yokotobi; **[proposta]** = escolha minha,
a corrigir na leitura.

## 1. Intenção

Hoje a linha da NF de saída é a própria entrega: ela baixa o saldo do contrato e recebe a conferência. Não há como
dizer que uma NF cobre vários contratos, entregas e cargas, nem quanto falta ou sobra de NF. A Yokotobi quer separar a
NF do que ela acoberta [usuário]:

- **Real** = kg confirmado × preço do contrato que de fato recebeu a entrega.
- **Fiscal** = NFs normais + complementos − devoluções, pelos vínculos.
- **Saldo** = Real − Fiscal, em kg e em R$, controlados separadamente. Positivo: falta NF. Negativo: sobra NF.

E quer emitir a NF pela carga antes da expedição, porque o porto exige a nota para agendar a descarga [usuário].

### Os quatro projetos

1. **Este**: núcleo de vínculos e saldo; NF antecipada pela carga; visão básica da carga e do contrato de venda.
2. Complemento e devolução só fiscais, pela carga (RS3) e pela tela avulsa (RS6 a RS12), inclusive a devolução da sobra.
3. Entrada (RE1 a RE8).
4. Visões consolidadas e financeiro (RV1 a RV7).

Cada um tem desenho próprio. A divisão é [proposta].

## 2. Objetivos, não objetivos, anti-objetivos

Objetivos
- Toda NF de saída de carga gera seus vínculos sozinha; o usuário pode estornar e refazer (RG5).
- A carga mostra faturado, expedido, descarregado, conferido e o saldo em kg e R$.
- Carga planejada, sem romaneio, emite NF-e (RS1), e a sobra fica visível até ser resolvida (RS2).
- Cancelamento, pelo Siagro ou direto no SAP, estorna os vínculos e reabre a carga (RG7, RG8).
- Mover a entrega de contrato recalcula a divergência com o preço novo (RS5).

Não objetivos
- Complemento e devolução só fiscais: projeto 2. Neste projeto, a sobra se resolve cancelando a NF e emitindo outra.
- Carta de correção (RG11): depende de a API da Invent oferecer. Não apareceu no levantamento de 30/11.
- STANDALONE (CEAGUI e demais): nada muda. `PURCHASE_FISCAL_RECONCILIATIONS` não é tocada.
- Transferência e armazenagem: só não impedir (fase 4 do cliente).
- Reenvio de NF rejeitada pelo Siagro: segue como hoje, corrigida no SAP, com a situação voltando pela sincronização.
  Isso cumpre a RG6 no que importa (não duplica documento no SAP).

Anti-objetivos
- Vínculo fiscal alterar saldo de contrato, de liberação, de armazém ou título financeiro.
- Dois números para a mesma coisa: o Real é lido da alocação existente, nunca gravado à parte.
- Apagar vínculo. Estorno é registro, não exclusão.
- NF vinculada acima do próprio saldo, em kg ou em R$.

## 3. Como funciona hoje (o que o desenho toca)

- `SALES_CONTRACTS_ALLOCATIONS` (`SalesContractAllocation`): movimento assinado do item da NF por contrato e liberação.
  O consumo efetivo é `SalesContractsRecalculateBalanceService.EffectiveVolume` (volume − quebra apurada na conferência,
  na linha dona). Linhas são apagadas no cancelamento.
- Conciliação de Entregas (`SalesContractsReallocationCreateService` / `...DeleteService`): par −/+ entre contratos.
- `ShipmentLoadsBillingGuardService`: recusa carga `Planned` e quantidade acima do saldo físico.
- `ShipmentLoadsAttachTransactionsService` e `ShipmentLoadsShipService`: recusam romaneio em carga já faturada.
- `ShipmentLoadsDetachTransactionsService` / `ShipmentLoadsCompositionGuardService`: recusam mudar composição com nota viva.
- `ShipmentLoadsRecalculateInvoicedService`: escritor único do status e dos termos do saldo da carga.
- `ShipmentLoadPlannedSalesContract.PlannedQuantity`: quantidade planejada por liberação, opcional e informativa.
- `TicketDeliveredQuantity` (ticket de descarga) e `DeliveredQuantity`/`QuantityLoss`/`DeliveryStatus` (conferência).
- Cancelamento: `SapSalesInvoiceCancelService` → `SalesInvoicesCancelService.CancelAfterNfeAsync`. Cancelada no SAP:
  `SapInvoiceSyncService` chega ao mesmo serviço. `RefreshOneAsync` consulta um documento na hora.
- `SALES_INVOICE_DIVERGENCES` e `InvoiceDivergenceQuantity`: do vínculo de NF do SAP, desligado em 27/11. Ficam como
  estão e **não** são usados aqui.
- `CUSTOMER_RETURNS`: devolução emitida pelo cliente, já sem efeito em saldo. Será a base da RS8 no projeto 2.

## 4. Caminhos considerados

1. **Tabela única de cobertura, separada da alocação física (escolhido pelo usuário em 16/12).** Mais trabalho inicial;
   em troca, o fiscal nunca mexe no físico, o histórico é completo e compra/transferência cabem depois.
2. **Ampliar `SALES_CONTRACTS_ALLOCATIONS`.** Menos tabelas, mas toda linha dali mexe no saldo: devolver a quebra
   descontaria duas vezes; o estorno apaga; não atende compra.
3. **Uma tabela por lado (venda e compra).** Cada lado mais simples, com regras duplicadas e uma terceira tabela para
   transferência.

## 5. Vínculo de cobertura

### 5.1 Estrutura

Tabela `FISCAL_COVERAGE_LINKS` (entidade `FiscalCoverageLink`), no `AppDbContext`:

| Campo | Conteúdo |
|---|---|
| `SalesInvoiceItemKey` | a linha da NF que cobre |
| `SalesContractKey` | contrato coberto |
| `DeliveryItemKey` | entrega coberta: a linha do documento de saída que levou a mercadoria |
| `ShipmentLoadKey` | carga coberta; nula em documento sem carga |
| `Quantity` | kg, com sinal: NF normal +, devolução − |
| `Amount` | R$, com sinal |
| `Kind` | `Invoice`, `Return` (projeto 2 acrescenta complemento, devolução só fiscal e ajuste contábil) |
| `Origin` | `System` ou `Manual` |
| `Status` | `Pending`, `Active`, `Reversed` |
| `CreatedAt/By`, `ReversedAt/By`, `ReversalReason` | histórico (RG5, RG12) |
| `ReplacesLinkKey` | vínculo estornado que este substitui |

Na NF normal de carga, a linha que cobre e a entrega coberta são a mesma. No projeto 2 elas se separam: a linha do
complemento aponta a entrega de outra NF.

O projeto 3 acrescenta as colunas de compra (linha da NF de entrada, contrato de compra, romaneio) por migration. Não
criar agora colunas sem uso [proposta].

### 5.2 Regras

- **Imutável**: depois de gravado, só muda de situação (`Pending → Active → Reversed`). Alterar quantidade ou contrato é
  estornar e criar outro.
- **Teto (RG2)**: a soma dos vínculos não estornados de uma linha de NF não passa da quantidade em kg nem do valor da
  linha, com tolerância de 0,001 kg e zero centavo. O resíduo de arredondamento do R$ fica no maior vínculo. Vale com
  duas gravações simultâneas: a trava é por linha de NF, no banco.
- **Só autorizada conta (RG1)**: `Pending` aparece na tela e não entra no Fiscal.
- **Mesmo produto (RG4)**: recusa vínculo entre produtos diferentes. Chave `RequireSameItem` na configuração, ligada.
- **Unidade**: kg pelo mesmo fator da conciliação de compras (`PurchaseFiscalReconciliationRules.KgFactor`). Unidade
  sem fator: recusa com mensagem que nomeia o produto e a unidade.
- **Valor**: `GrandTotal` da linha não serve; usa-se `Total` (quantidade × preço), o valor da mercadoria [proposta].
- Documento "Outros / Sem NF" não gera vínculo.

### 5.3 Vínculos automáticos

Um serviço só (`FiscalCoverageSyncService`) compara, por documento, os vínculos vigentes com os esperados e grava a
diferença (estorna e cria). É idempotente. Esperado = a distribuição do item por contrato na alocação física, sem a
quebra de conferência: a NF continua valendo o que foi emitido.

Roda na mesma transação de quem muda o fato:

| Fato | Efeito |
|---|---|
| Documento confirmado | cria `Pending` |
| NF-e autorizada | `Pending → Active` |
| Nota informada à mão | fica `Pending` até o TaxPlus confirmar a chave como autorizada; sem chave, continua pendente [proposta]. Exige consulta nova por chave: a API aceita `consultar?chave=` (levantamento de 30/11, 3.2), mas o cliente atual só consulta por lote, e a sincronização não lê documento sem esboço |
| NF-e rejeitada ou denegada | continua `Pending` |
| Devolução (recusa) confirmada | cria `Return` negativo, `Pending` até a nota da devolução existir: autorizada ou a do cliente informada |
| Documento cancelado, por qualquer caminho | `Reversed`, motivo "NF cancelada" |
| Nota cancelada no SAP, mas o Siagro recusa cancelar o documento (título baixado, mês fechado, devolução viva, quebra lançada na compra) | `Reversed` do mesmo jeito: a NF não existe mais. O documento fica com a pendência de hoje, e a carga não emite outra NF até ela ser resolvida |
| Confirmação estornada | `Reversed`, motivo "Confirmação estornada" |
| Entrega movida de contrato, ou a movimentação estornada | estorna e recria nas novas proporções, motivo "Entrega movida do contrato X para o Y" (RS5) |

A movimentação de contrato reparte também os vínculos manuais daquela entrega, na mesma proporção.

### 5.4 Estornar e refazer à mão

Seção "Cobertura fiscal" no detalhe do Documento de Saída: vínculos vigentes e estornados, saldo da NF em kg e R$, e as
ações:

- **Estornar vínculo**: motivo obrigatório. Não cancela a NF: devolve o saldo dela e reabre a pendência.
- **Vincular saldo**: escolhe entrega (e, com ela, contrato e carga), kg e R$. Cria com a situação da NF.

O vínculo estornado à mão não é recriado pela sincronização enquanto a NF continuar viva. Permissão própria,
`FISCAL_COVERAGE_MANAGE`, para as duas ações; administrador passa [proposta].

## 6. Real, Fiscal e Saldo

Calculados na leitura, nunca gravados. Escopos: entrega, carga e contrato de venda.

- **Fiscal** = Σ dos vínculos `Active`, kg e R$.
- **Real kg** = consumo efetivo da alocação física (`EffectiveVolume`, incluídas as devoluções), o mesmo número que o
  saldo do contrato usa. **Real R$** = esse kg × preço confirmado do contrato de cada linha
  (`SalesContractsFixedVolumeService.ConfirmedUnitPriceAsync`).
- Contrato sem preço confirmado ou em dólar: Real R$ vazio e Saldo só em kg, com o aviso "sem preço em R$" (mesma
  decisão de 25/11).

Apuração (RS4), por entrega:

| Situação | Quando | Kg usado no Real |
|---|---|---|
| Sem apuração | sem ticket e sem conferência | nenhum: mostra só faturado × expedido |
| Provisória | há ticket | `TicketDeliveredQuantity` |
| Definitiva | conferência encerrada | o efetivo, que substitui o do ticket |

**Saldo só compara o que foi apurado.** A entrega sem apuração fica fora dos dois lados (Real e Fiscal) e aparece numa
linha própria, "Sem apuração: n NFs, kg, R$". Sem isso, um contrato com 10 NFs e 3 conferidas mostraria sobra falsa.

Dois avisos separados, porque têm causas e soluções diferentes [proposta]:

- **NF acima do expedido** = faturado vigente − expedido, quando há romaneio. É a sobra da NF antecipada (2.000 no
  exemplo) e é resolvida cancelando. É este que marca a carga e o filtro da lista neste projeto.
- **Divergência** = o Saldo (2.100 no exemplo, com os 100 de quebra de trajeto). Tem tolerância configurável em kg e R$,
  de início zero. Aparece no detalhe; a fila de pendências do fiscal é do projeto 4.

**Expedido por NF.** O romaneio não aponta NF. Com mais de uma NF na carga, o expedido é repartido na proporção da
quantidade de cada uma, com o resto do arredondamento na maior [proposta].

Numa entrega dividida entre contratos, a diferença provisória segue a regra da definitiva: cai inteira no contrato da
linha dona.

**Defeito confirmado na leitura do código; será corrigido antes, em separado (usuário, 16/12), e este projeto parte da
correção.** A devolução parcial seguida de conferência
desconta duas vezes. NF de 40.000, 12.000 devolvidos, 28.000 entregues: o contrato fica com 16.000 consumidos em vez de
28.000. A devolução lança −12.000 e a conferência apura quebra sobre os 40.000 cheios. O mesmo cálculo alimenta a
liberação de entrega e a quebra lançada no contrato de compra CIF. O Real depende desse número. O ticket já vem líquido
da devolução e não pode descontá-la de novo.

## 7. NF antecipada pela carga

### 7.1 Emitir

A carga `Planned` do tipo Normal aceita "Faturar" quando:

- a emissão antecipada está ligada na configuração;
- a carga tem placa, motorista e transportadora;
- a liberação escolhida está em "Contratos Planejados" da carga **com quantidade**;
- a quantidade da NF não passa do planejado daquela liberação menos o já faturado por ela na carga.

O documento ganha `IsAdvanceBilling = true`. A NF baixa contrato e liberação na emissão, como hoje [aprovado pelo
usuário]. Esboço no SAP, transmissão e observações seguem iguais; os pesos são os planejados.

Com ao menos um romaneio na carga, vale a regra de hoje: o teto é o expedido menos o faturado [proposta].

### 7.2 Situação "Faturada antecipada"

Novo valor `AdvanceInvoiced = 11` em `ShipmentLoadStatus` (persistido como int: entra no fim). Vale para carga sem
volume expedido e com nota viva. Precisa aparecer em todo lugar que lista situações: formatadores, filtros, painel,
relatório de logística e log.

Nessa situação:
- "Expedir" e "Vincular romaneio" funcionam;
- recusa de carga e transbordo são recusados até haver romaneio;
- outra NF antecipada é aceita, para outra liberação planejada ou para o resto da mesma;
- placa, produto e data ficam travados, como na carga já carregada; trocar a placa exige cancelar a NF;
- ticket de descarga e conferência são recusados: "A carga ainda não foi expedida";
- cancelar ou excluir a carga exige cancelar a NF antes, como hoje.

### 7.3 Depois de expedir

- Romaneio entra em carga faturada **enquanto o expedido for menor que o faturado** e houver NF antecipada viva. Cobre a
  carga com mais de um romaneio. Fora disso, a recusa de hoje continua.
- Expedido maior que o faturado: "Faturada Parcial", com o resto disponível para outra NF.
- Expedido menor que o faturado: "Faturada", com **sobra** = faturado − expedido. A quantidade disponível nunca aparece
  negativa.
- Desvincular romaneio é permitido com NF antecipada viva, desde que o expedido restante cubra as notas que não são
  antecipadas. Sem romaneio, a carga volta a "Faturada antecipada".

### 7.4 Recusa de carga com sobra

A recusa total de um documento maior que o expedido devolve ao destino a quantidade **expedida**, não a da NF. Com mais de
uma NF na carga, vale a parte do expedido que cabe a cada uma (seção 6): a soma nunca passa do que saiu. Mesma
decisão de 25/11 para a NF divergente. Sem isso, o armazém receberia grão que nunca saiu. A recusa parcial move só o
informado. O mesmo vale para transbordo e quebra de trajeto vindos da recusa.

### 7.5 Quebra lançada na compra

A conferência lança no contrato de compra CIF a diferença entre a quantidade da NF e o conferido
(`PurchaseDischargeAllocationPlanner`). Com NF de 40.000, expedição de 38.000 e 37.900 conferidos, o fornecedor seria
debitado em 2.100, quando a quebra real é de 100. Em carga com NF antecipada, a base passa a ser o **expedido** que cabe
à NF. Nas demais cargas nada muda [proposta].

## 8. Cancelamento

- **Pelo Siagro (RG7)**: o fluxo atual (TaxPlus → SAP → Siagro) passa a estornar os vínculos. A carga volta à situação
  calculada: sem romaneio, "Planejada".
- **Dependentes (RG9)**: recusa cancelar NF com devolução viva, listando número e situação de cada uma. O projeto 2
  acrescenta os complementos.
- **Aviso antes de confirmar (RG10)**: há quanto tempo a NF foi autorizada, se passou do prazo, e se a carga já foi
  expedida ou descarregada. O texto é configurável. **Avisa, não bloqueia**: quem recusa por prazo é a SEFAZ.
- **Direto no SAP (RG8)**: a sincronização continua. Além dela, o Siagro consulta SAP e SEFAZ na hora:

| Antes de | Sem resposta do SAP ou TaxPlus |
|---|---|
| Emitir outra NF na carga | recusa, pede para tentar de novo |
| Cancelar | recusa |
| Encerrar o contrato de venda | recusa |
| Encerrar a conferência que conclui a carga | segue, e avisa que não foi possível conferir |

  Nos três primeiros são conferidas as NFs vivas envolvidas; no encerramento do contrato, só as autorizadas há no máximo
  7 dias no TaxPlus (a API atende uma nota por vez) e todas no SAP [proposta].
- **Achou cancelada**: aplica o cancelamento, interrompe a ação e mostra "A NF 198300 foi cancelada no SAP. Os vínculos
  foram estornados e a carga foi reaberta." A carga guarda esse aviso em faixa no topo até ser refaturada ou o usuário
  dispensar [proposta]. Só a NF-e cancelada, com a nota viva no SAP, continua sendo pendência, como hoje.

## 9. Telas

Carga, detalhe. Substitui a subseção "Divergências":

```
Cobertura fiscal                                  Apuração: Definitiva
                      kg            R$
Faturado          40.000     80.000,00     1 NF autorizada, 0 pendente
Expedido          38.000
Descarregado      37.920                   ticket
Conferido         37.900     75.800,00     Real
Fiscal            40.000     80.000,00
Saldo             −2.100     −4.200,00     NF acima do expedido: 2.000. Quebra: 100

NF       Situação     Tipo    Contrato   kg       R$          Vínculo
198300   Autorizada   Normal  CV000045   40.000   80.000,00   Ativo
```

- Cabeçalho da carga e lista de cargas: marca "NF acima do expedido"; a lista ganha filtro por ela.
- Contrato de venda, detalhe: seção "Cobertura fiscal" com Real, Fiscal e Saldo, e as entregas com NF, carga, kg, R$,
  apuração e saldo.
- A NF abre o documento; o documento mostra número, chave, tipo, situação e valor vinculado.
- Visualização liberada a quem vê a carga, o contrato ou o documento.

## 10. Configuração

Tela "Integração SAP" (`SAP_INTEGRATION_SETTINGS`), seção "Cobertura fiscal":

| Campo | Padrão |
|---|---|
| Cobertura fiscal ligada | não |
| Início da cobertura (data) | vazio, obrigatório para ligar |
| Emitir NF antes da expedição | não |
| Exigir mesmo produto no vínculo | sim |
| Tolerância da divergência (kg e R$) | 0 |
| Prazo regular de cancelamento (horas) | 24 |
| Texto do aviso de cancelamento | texto da RG10 |

Na filial: prazo de cancelamento próprio, opcional, porque o prazo varia por estado [proposta]. A contabilidade da
Yokotobi confirma os valores [usuário].

**Início da cobertura** responde à pergunta do cliente sobre o passado: documento com data anterior não gera vínculo, e a
entrega dele fica fora do Real e do Saldo. Os saldos começam zerados naquele dia, e não errados. Contrato com entregas
antigas mostra "Entregas anteriores a dd/mm/aaaa não entram" [proposta]. A data não pode mudar depois de existir vínculo.

## 11. Banco e implantação

- `AppDbContext`: tabela nova, colunas em `SAP_INTEGRATION_SETTINGS`, `SALES_INVOICES.IsAdvanceBilling`, prazo na filial
  e o aviso da carga. Só aditiva. Todo cliente recebe a migration (o Web recusa subir sem ela); com a chave desligada ou
  em STANDALONE nada muda.
- `CommonDbContext`: permissão `FISCAL_COVERAGE_MANAGE`.
- Entra junto com a fase B, migrations antes do frontend. Deploy e versão são decisão do usuário.

## 12. Testes e verificação

Aceite
- NF autorizada na carga cria vínculo ativo; pendente e rejeitada não contam no Fiscal.
- Estornar e refazer um vínculo não altera a NF e mantém o histórico.
- Entrega movida de contrato recalcula a divergência com o preço novo; estornar a movimentação volta ao que era.
- NF cancelada no SAP aparece cancelada no Siagro, com vínculos estornados e carga reaberta.
- NF de 40.000 antes da expedição; romaneio de 38.000: sobra de 2.000. Romaneio de 45.000: 5.000 a faturar.
- Dois romaneios de 20.000 entram na carga com NF antecipada de 40.000.
- Recusa total com sobra devolve 38.000 ao armazém, não 40.000.
- Duas gravações simultâneas não passam do saldo da NF (SQL Server real: o InMemory não mostra).
- Com a chave desligada e em STANDALONE: suíte atual verde, sem mudança de tela.

No navegador, com SAP de mentira local; depois, na base `SBO_YOKOTOBI_YJ_TST`, com autorização do usuário para gravar:
emitir pela carga planejada, expedir, conferir, e cancelar pelo Siagro e direto no SAP.

## 13. Fica a critério de quem constrói

- Forma da trava por linha de NF e de chamar a sincronização dos vínculos (serviço explícito ou interceptor), desde que
  todos os caminhos da tabela 5.3 passem por ela.
- Consultas do Real e do Saldo. A lista de cargas tem de filtrar no servidor sem ficar lenta.
- Nomes de serviços, índices e DTOs; disposição fina das telas, seguindo o padrão do detalhe da carga.

## 14. Pendências fora deste projeto

- **Invent**: a API oferece carta de correção e lista de documentos recebidos? Decide a RG11 e a RE1.
- **Contabilidade da Yokotobi**: prazos e texto do aviso de cancelamento.
- **Yokotobi**: origem dos pagamentos da RV6 (Siagro ou SAP), para o projeto 4.
