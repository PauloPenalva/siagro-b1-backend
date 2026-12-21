# Verificação ponta a ponta — GAC-1226 cobertura fiscal das notas de venda (tarefa 16)

Data: 17/12/2026. Branch `feature/gac-1226-fiscal-coverage` nos dois repositórios
(backend a partir de 236c32ad, frontend a partir de 3c7e1a6).

## Ambiente

- Tudo em localhost:
  - Web 50810, Gateway 50820 e servidor UI5 50880 (código dos worktrees);
  - SAP Service Layer + TaxPlus **de mentira**, em Python, na 127.0.0.1:50850.
- Modo SAPB1, empresa 0002, filial 3 (Pilar), usuário com o papel ADMIN.
- Bancos, todos cópias locais:
  - `IDX_SIAGRO_DEV_GAC1226FC` e `IDX_SIAGRO_COMMON_GAC1226FC` (App/Common com as migrations do branch);
  - `STUB_SBO_GAC1226FC` e `STUB_INVONE_GAC1226FC` (SAP e addon fiscal de mentira);
  - `IDX_SIAGRO_DEV_GAC1226FC_MIG` e `IDX_SIAGRO_COMMON_GAC1226FC_MIG` (teste de aplicação das migrations).
- Nenhum servidor remoto, base SAP de teste, Service Layer real ou API TaxPlus real foi usado.

## Resultado por etapa

| Etapa | Resultado |
|---|---|
| 1. Testes automatizados | **OK**: `SiagroB1.Application.Tests` 11393/11393; `SiagroB1.Fiscal.Tests` 456/456 |
| 2. Migrations + modelo | **OK**: `has-pending-model-changes` sem pendência nos dois contextos; 6 migrations App + 2 Common aplicadas sem erro em cópias restauradas; padrões corretos |
| 3. Concorrência (HTTP simultâneo, SQL Server real) | **OK**, 5 de 5 cenários (abaixo) |
| 4. Navegador pelo Gateway | **OK**, com 2 defeitos corrigidos (D1, D2) e 2 achados em aberto (F1, F2) |
| 5. Cobertura desligada e STANDALONE | **OK**: nada novo na tela; só a chamada `FiscalCoverageOptions()` |
| 6. Tempos e plano | **OK** (abaixo) |

## Etapa 3 — concorrência

As requisições saíram juntas do navegador (`Promise.all`) e passaram pelo Gateway.

1. **Dois "Vincular saldo" de 30.000 kg na mesma linha de 40.000** (NF 000002454):
   - um gravou (200);
   - o outro foi recusado: "Outra operação está em andamento neste documento. Tente novamente em instantes."
   - Ao repetir o segundo depois, veio a recusa do teto: "O vínculo passa do saldo da NF. Disponível: 10.000,000 kg e R$ 20.000,00."
2. **Duas NF antecipadas de 40.000 kg na mesma liberação** (CG000028):
   - uma gravou;
   - a outra recebeu: "A carga CG000028 foi alterada por outra operação enquanto o documento era emitido. Nada foi gravado...";
   - só um esboço foi criado no SAP.
3. **"Vincular saldo" ao mesmo tempo que o cancelamento da NF** (NF 000002454):
   - as duas chamadas deram 200 (vínculo gravado, depois a nota cancelada);
   - o cancelamento estornou todos os vínculos ("NF cancelada");
   - nenhum vínculo Ativo ficou em nota cancelada.
4. **Dois desvinculamentos simultâneos de romaneio**:
   - Cenário: carga CG000028 com NF antecipada de 40.000 e romaneios de 20.000 e 18.000.
   - Um desvinculou (total 18.000, NF acima do expedido 22.000); o outro recebeu "A carga CG000028 foi alterada por outra operação... Nada foi gravado".
   - Romaneio recusado continuou na carga, consistente.
   - Repetido em seguida: total 0 e a carga voltou a "Faturada antecipada" (11).
5. **Mover entrega e desfazer (índice único filtrado dos vínculos do sistema)**, na NF 000002453, com vínculo de origem Sistema:
   - mover 10.000 kg para o contrato 00000457, desfazer e mover de novo;
   - depois **duas exclusões simultâneas** do remanejamento e **dois remanejamentos simultâneos**: em cada par, um 200 e um 400 "Outra operação está em andamento...".
   - No fim, os vínculos Ativos (549: 30.000, 457: 10.000) batem com as alocações vigentes.
   - Nenhuma violação do índice; os antigos ficaram estornados com o motivo "Entrega movida...".

## Etapa 4 — navegador (o principal)

Números da carga CG000026 iguais aos do exemplo do desenho (§9):

- faturado 40.000 kg / R$ 80.000,00;
- expedido 38.000; descarregado 37.920 (ticket); conferido 37.900;
- Real 37.900 / R$ 75.800,00 e Fiscal 40.000 / R$ 80.000,00;
- Saldo −2.100 / −R$ 4.200,00, com a explicação "NF acima do expedido: 2.000 kg. Quebra: 100 kg.";
- Apuração Definitiva.

Conferido e funcionando:

- **Integração SAP**: a data de início é obrigatória; os dados são gravados e relidos.
- **Filial**: o prazo de cancelamento "1,5" e "0" é recusado ao gravar com a mensagem em pt-BR e não chega a gravar; "abc" não entra no campo numérico.
- **Lista de cargas**:
  - coluna e filtro "NF acima do expedido" (`InvoiceExcessQuantity gt 0`);
  - o filtro aparece também numa recarga do zero (a mudança tardia do `visible` renderiza).
- **Romaneios de Embarque**: o `$expand` da carga leva `InvoiceExcessQuantity`; as colunas da carga continuam preenchidas.
- **Tela de vincular romaneios** (`attach`) abre numa carga Faturada antecipada sem erro (late property).
- **Faturamento antecipado**:
  - sugere o planejado restante;
  - o excesso tem aviso local;
  - a carga vai a "Faturada antecipada" e o vínculo fica Pendente;
  - depois da autorização, o vínculo fica Ativo.
- Na carga Faturada antecipada não aparecem transbordo, transferência nem troca de liberação.
- **Painel**: a raia "Faturada antecipada" aparece logo depois de "Planejada".
- **Expedir 38.000**: status Faturada e "NF acima do expedido: 2.000,000 KG".
- **Quadro da carga**: atualiza depois de ticket, conferência, cancelamento e dispensa (depois da correção D1).
- **Contrato**:
  - aba Cobertura Fiscal com o aviso "Entregas anteriores a 01/12/2026 não entram.";
  - linha "Sem apuração" e lista de entregas.
- **Documento de saída**:
  - saldo por linha, vínculos vigentes e estornados;
  - estornar exige motivo e devolve o saldo;
  - "Vincular saldo" valida enquanto se digita (kg acima do falta, valor acima do falta, texto inválido, zero) e bloqueia o botão.
- **Sem FISCAL_COVERAGE_MANAGE** (usuário de teste com perfil sem a permissão, criado e removido na cópia Common):
  - nenhum dos botões aparece;
  - o servidor responde 403 "Você não tem permissão para alterar a cobertura fiscal."
- **Aviso de cancelamento**:
  - horas desde a autorização, prazo, mercadoria descarregada e texto configurado;
  - documento com dependentes: bloqueio com a lista dos dependentes.
- **Cancelamento pelo Siagro**: vínculo estornado ("NF cancelada"); a carga volta a Planejada.
- **Cancelamento no SAP** (atualizar situação):
  - vínculo estornado e carga reaberta;
  - a faixa de aviso fiscal aparece (depois da correção D2);
  - "Dispensar" remove a faixa e grava "Aviso fiscal" no log.
- **Recusa total com sobra** (faturado 40.000, expedido 38.000):
  - a devolução de 40.000 gera vínculo de devolução Pendente −40.000;
  - a carga fica com status 5 e InvoiceExcess 0.
- **Mover entrega e desfazer pela tela** (conciliação do contrato de venda): o vínculo manual é estornado e recriado na proporção.

Não exercitado:

- **"Conferir chave"**: exige nota informada à mão no SAP (sem esboço) com vínculo Pendente, cenário que o SAP de mentira não produz.

## Defeitos encontrados e corrigidos (frontend)

- **D1 — o quadro da carga não relia ao gravar ou excluir descarga**: `refreshDischarges` não chamava o refresh da cobertura. Teste novo falhou antes e passou depois. Commit `299d3c2`.
- **D2 — abrir carga com aviso fiscal dava "... is not a valid boolean value"**: no V4, a parte `${FiscalAlert}` da expressão era convertida para boolean. Passou a `targetType: 'any'`. Teste novo falhou antes e passou depois. Commit `f98038c`.

## Achados em aberto (decisão do usuário)

- **F1 — o prazo "1,5" em Integração SAP é gravado como 1 sem aviso**:
  - O StepInput arredonda antes da validação.
  - Na filial a recusa funciona.
  - Recomendação: `displayValuePrecision`/validação no `change` do StepInput, ou trocar por Input como na filial.
- **F2 — no contrato, a explicação do saldo chama tudo de "Quebra" (2.100 kg)**:
  - O servidor devolve `InvoiceExcessQuantity` 0 no resumo do contrato, então os 2.000 kg de NF acima do expedido aparecem como quebra.
  - Na carga a divisão está certa.
  - Recomendação: o servidor somar o excesso das cargas por contrato (na proporção da NF) ou a tela do contrato mostrar só a divergência, sem dividir.

## Observações (provavelmente anteriores ao branch)

- A navegação inicial da lista de cargas pede o mesmo GET `ShipmentLoads` duas vezes no `$batch`.
- Ao abrir outra carga, o primeiro `$batch` ainda pede a carga anterior (reuso da view).
- O detalhe do documento pede `PaymentConditions(-1)` (400/404) quando a condição é −1.
  - O branch não mexe nisso.
- Mensagem em inglês: "The reported volume is greater than the available balance on the purchase contract."
- Com a cobertura desligada, a seção "Divergências" também não aparece, porque `SAP_INVOICE_LINK_ENABLED` é `false` na main.

## Etapa 5 — cobertura desligada e STANDALONE

- **Cobertura desligada (SAPB1)**:
  - Lista, carga, documento e contrato sem nada novo.
  - Única chamada nova: `FiscalCoverageOptions()`.
  - O `$select` da lista leva `InvoiceExcessQuantity`, como previsto.
- **STANDALONE** (Web e Gateway reiniciados com `Erp=STANDALONE` nas mesmas cópias):
  - `FiscalCoverageOptions()` devolve `Enabled=false`;
  - nenhuma chamada `FiscalCoverageFor*` nem `SalesInvoicesGetCancellationWarning`;
  - nada novo nas telas.
  - O console só tem ruído do servidor de desenvolvimento (preload, cachebuster, lrep).
- Não conferido: os diálogos de cancelamento em STANDALONE.

## Etapa 6 — tempos e volume

Volume da cópia: 37 cargas, 2.439 documentos/linhas, 21 vínculos.

Tempos medidos no navegador, pelo Gateway; quatro chamadas, primeira e depois as quentes:

| Chamada | Tempo |
|---|---|
| Lista de cargas com `InvoiceExcessQuantity` | 54 / ~20 ms |
| Com o filtro `gt 0` | 41 / ~20 ms |
| Sem o campo | 30 / ~20 ms |
| `FiscalCoverageForContract` do contrato com mais linhas (00000496, 415 linhas, todas anteriores ao início) | 473 / ~100 ms |
| `FiscalCoverageForContract` do 00000549 | 110 / ~45 ms |
| `FiscalCoverageForLoad` | 106 / ~45 ms |

Plano do filtro `InvoiceExcessQuantity > 0`:

- Clustered Index Scan + Sort.
- Não há índice na coluna, e não faz falta neste volume.
- Rever se a lista de cargas passar de dezenas de milhares de linhas.

## Dados alterados nas cópias (só nas GAC1226FC)

- Cargas CG000026–CG000029, documentos 000002447–000002454, NF de mentira (DocEntry 20101–20108), vínculos e remanejamentos de teste.
- Ajustes de preparação:
  - contrato 00000549 com preço 2,0;
  - contrato de compra 00003408 com −200.000 em `ShippedQuantity` da liberação e em `AllocatedVolume`.
- Cobertura ligada nas configurações (estado final: ligada).
- Usuário/perfil/papel de teste sem permissão: criados e removidos.

## Conferência real de 21/12/2026

Conferência contra o SAP de teste. Três defeitos achados; o dono do produto decidiu a regra de cada um.

1. **Valor do vínculo 1 centavo acima da nota do SAP.**
   - O que aconteceu: 40.000 kg × 1,98333333 deu R$ 79.333,33 no vínculo (Total do Siagro). A nota OINV 310038 vale R$ 79.333,32, porque o SAP grava o preço da linha com 6 casas.
   - Regra: com a nota do SAP existindo, o vínculo usa o valor dela; sem ela continua o valor do Siagro. Fica sem nota do SAP a nota informada à mão, a nota do cliente na devolução e o esboço ainda não efetivado.
   - Como ficou:
     - a sincronização grava em `SalesInvoiceItem.SapLineTotal` o `LineTotal` da linha (INV1, ou RIN1 da nota de crédito). É a mesma base do Total do Siagro: quantidade × preço, sem imposto nem frete;
     - os vínculos do sistema que ainda estão no valor do Siagro são estornados ("Valor ajustado ao da nota do SAP") e refeitos com o mesmo kg;
     - o vínculo que já está no valor da nota não muda;
     - migration `AddSalesInvoiceItemSapLineTotal`.
2. **"Conferir chave" aceitava a chave de outra nota.**
   - O que aconteceu: um documento de R$ 1.983,33 da Cargill ficou conferido com a chave de uma NF de outro cliente, de R$ 80.725,40.
   - Regra: além da situação autorizada, a nota precisa bater com o documento. Primeiro se confere a chave sem chamar o TaxPlus: CNPJ do emitente igual ao da filial, modelo 55, número e série. Depois a resposta do TaxPlus: CNPJ do emitente e `valorDocumento` a até R$ 0,01 do total do documento.
   - Se divergir: recusa em pt-BR que diz o que divergiu, nada é gravado e o vínculo continua pendente.
   - O destinatário não é conferido: a resposta traz só o `cardCode`, sem CNPJ/CPF.
3. **Vínculo estornado à mão não podia ser refeito por inteiro.**
   - O que aconteceu: a NF antecipada era de 40.000 kg, a carga expediu 38.000 e o ticket deu 37.920. A tela limitava o vínculo a 37.920, a falta da entrega.
   - Regra: quando o vínculo à mão recompõe um vínculo estornado da mesma linha da NF na mesma entrega e contrato, o teto é o saldo da linha da NF; nos demais casos não muda.
   - O servidor avisa a tela por `RestoresReversedLink` em `FiscalCoverageLinkableDeliveries`; a criação já limitava só pelo saldo da linha.

### Segunda conferência real de 21/12/2026

Mais dois defeitos, com a regra decidida pelo dono do produto.

4. **"Faturar" em SAPB1 recusava nota grande por arredondamento.**
   - O que aconteceu: 80.000 kg × 1,98333333 deu "O total calculado pelo SAP (R$ 158.666,64) difere do total do documento (R$ 158.666,67)". O Siagro manda o preço com 8 casas e o SAP grava 6, então a diferença cresce com a quantidade; a tolerância era de R$ 0,01 fixo.
   - Regra: tolerância = R$ 0,01 + 0,000001 × quantidade (soma das quantidades do documento; quantidade da linha no casamento de linha), num lugar só: `SiagroB1.Infra/Sap/SapAmountTolerance`. Em 40.000 kg o teto é R$ 0,05, e diferença de R$ 1,00 continua recusada.
   - Vale para toda comparação "valor do SAP × valor do Siagro" com a mesma causa: esboço da venda e da devolução, adoção da nota, conferência pulada na duplicidade, entrada própria, contra-nota, devolução de compra (total e linha a linha da releitura), casamento de linha da cobertura e o valor do "Conferir chave".
   - A unidade é a da linha, a mesma do preço; em sacas a quantidade é menor e o erro também, na mesma proporção.
5. **"Vincular saldo": mudar o kg não refazia o R$, e o servidor aceitava kg parcial com R$ cheio.**
   - O que aconteceu: digitado 20.000 kg numa linha com saldo de 30.000 kg / R$ 59.499,99, o R$ ficou cheio e o vínculo foi gravado com 20.000 kg / R$ 59.499,99.
   - Regra: o R$ segue o kg na proporção do saldo da linha (saldo R$ × kg ÷ saldo kg, 2 casas); o saldo inteiro em kg leva o saldo inteiro em R$, com o centavo que os parciais deixaram.
   - A tela recalcula o R$ quando o kg muda; o R$ continua editável, e fora da proporção a validação mostra o valor esperado.
   - O servidor recusa fora da proporção, com 1 centavo de folga: "O valor informado (R$ 59.499,99) não corresponde a 20.000 kg desta linha. Esperado: R$ 39.666,66."
