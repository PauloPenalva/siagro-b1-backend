# Verificação — GAC-1226 ajustes fiscais de venda, parte A (complemento e devolução fiscal)

Data: 23/12/2026. Branch `feature/gac-1226-fiscal-adjustments` nos dois repositórios (backend a partir de `bf94a5a8`,
frontend a partir de `42e91d2`). Plano: `docs/superpowers/plans/2026-12-22-gac-1226-fiscal-adjustments-part-a.md`;
desenho: `docs/superpowers/specs/2026-12-21-gac-1226-fiscal-adjustments-design.md`.

## Resumo

A parte A permite, só em SAPB1 e atrás de uma chave desligada por padrão, emitir **complemento** (de valor, ou de
quantidade e valor) e **devolução fiscal** própria, pela carga e por uma tela avulsa. Os dois são notas só fiscais: não
mexem em saldo de contrato, romaneio, quantidade faturada da carga nem estoque. Nascem com esboço no SAP, seguem o
caminho normal de transmitir, sincronizar e cancelar, e o valor pode ser rateado entre entregas de vários contratos
(o que não foi rateado fica como saldo a ratear). O título a receber é do documento, não do rateio.

**Esta verificação termina sem a conferência no SAP real**: o passo 3 da tarefa 16 **não foi feito** e espera a
autorização do usuário (seção "Não verificado"). Tudo o que está registrado abaixo rodou contra um SAP de mentira local.

Estado ao fim da verificação:

| Repositório | HEAD | Commits no branch |
|---|---|---|
| backend | `a910a317` | 37 |
| frontend | `18ece25` | 17 |

Totais, cada um com o commit em que foi medido:

| Medida | Resultado | Medido em |
|---|---|---|
| Build da solução (`dotnet build SiagroB1.sln`) | 0 erros (501 avisos já existentes) | `a910a317` (HEAD) |
| `SiagroB1.Application.Tests` | 11.872 / 11.872 | `a910a317` (HEAD) |
| `SiagroB1.Fiscal.Tests` | 456 / 456 | `a910a317` (rodado de novo em 23/12, com este documento já commitado; a suíte da aplicação também foi repetida: 11.872 / 11.872) |
| Frontend `ts-typecheck` e `lint` | 0 e 0 | `18ece25` (HEAD) |
| Frontend QUnit (unit) | 1.074 / 1.075 | `18ece25` (HEAD) |

A única falha do QUnit é `PaymentReleaseExportHelpers ▶ linha do Excel ▶ cabeçalhos dos departamentos na ordem da lista`.
O ledger a julga anterior ao branch (o teste foi alterado depois do helper que ele testa, os dois em 26/10/2026) e não
tocada por este trabalho; ela **não foi rodada na `main`** durante a execução, a conclusão é por leitura do histórico.
O OPA (0/1) também falha desde antes (relato da onda 2 do frontend). O limite de cobertura de 50% do `yarn test` é falha
conhecida do projeto e não foi tratado aqui.

Medidas anteriores, para o histórico: backend `d1abfa4d` 11.784 e 456 (passo 1 da tarefa); `6cc75674` 11.809;
`e45d458b` 11.818; `d26460b3` 11.826; `a35d64ec` 11.865 e 456. Frontend `a05d15b` 1.046/1.047; `ada3ca9` 1.060/1.061.

A reconferência (revisão restrita) de `a910a317`, o último commit, terminou depois da primeira versão deste
documento: aprovada, sem achado crítico nem importante. Foi só leitura de código; o revisor não rodou testes.

## Ambiente

Tudo em localhost; nada tocou a empresa de teste do SAP real nem produção.

- Código dos worktrees `gac-1226-fiscal-adjustments/backend` e `/frontend`. Cada passe rodou com o HEAD vigente na hora
  (ver a tabela por passe abaixo). O relatório do passe 1 diz "frontend = mesmo worktree"; o ledger e os demais
  relatórios mostram que o frontend tem worktree próprio. Divergência de redação, sem efeito.
- Processos: Web `:50810`, Gateway `:50820`, servidor UI5 `:50880` e o **SAP de mentira** (Service Layer + TaxPlus, em
  Python) em `127.0.0.1:50850`. Iniciados e parados por PID em todos os passes.
- Modo SAPB1 (empresa 0002, filial 3, usuário `idx`, papel ADMIN) na maior parte; STANDALONE em Web/Gateway reiniciados
  com `Erp=STANDALONE` nas mesmas cópias, para o cenário 8 e as conferências de "nada novo".
- Bancos, todos cópias locais por Integrated Security: `IDX_SIAGRO_DEV_GAC1226FC` e `IDX_SIAGRO_COMMON_GAC1226FC`
  (App e Common); `STUB_SBO_GAC1226FC` e `STUB_INVONE_GAC1226FC` (SAP e add-on fiscal de mentira);
  `IDX_SIAGRO_DEV_GAC1226FC_MIG` e `IDX_SIAGRO_COMMON_GAC1226FC_MIG` (só o teste da migration do menu, passe 4).
  Backups COPY_ONLY `<banco>_PRE_P2E2E.bak` das quatro primeiras antes do passe 1.
- Configuração só por variáveis de ambiente (`run-p2.sh`); os endereços remotos dos appsettings foram sobrescritos e os
  alvos efetivos impressos com senhas mascaradas antes de subir. Appsettings commitados intocados.
- O stub (`fake_sap.py`, no passe 2 em diante `fake_sap2.py` com `/__fake/slow_draft/<s>` para atrasar o POST de esboço):
  responde Drafts, Invoices, CreditNotes, Cancel e SaveDraftToDocument; **valida `DocumentReferences`** e grava `INV21`;
  monta a nota de crédito com as linhas de `INV1`; simula o TaxPlus (tipos 13 e 14); tem flag para recusar o esboço
  uma vez. O preço da linha é gravado com **6 casas** no modelo do stub: isso é suposição do stub, não conferida no SAP.
- Banco com `READ_COMMITTED_SNAPSHOT` desligado (RCSI OFF) em todas as cópias; não foi alterado.
- Migrations aplicadas nas cópias por `dotnet ef database update --no-build --context … --connection <cópia>`, nunca com o
  profile `db-migration`. No passe 1 foram aplicadas `AddSalesInvoiceItemSapLineTotal` (do projeto 1, a cópia ainda não
  a tinha) e `AddFiscalAdjustments` (App) e `SeedFiscalAdjustmentManagePermissionAndMenu` (Common).

Passes de navegador (Playwright), cada um com um relatório:

| Passe | Data | Backend | Frontend | Foco |
|---|---|---|---|---|
| 1 | 22/12 | `d1abfa4d` | `a05d15b` | cenários do plano |
| 2 | 22/12 | `6cc75674` | `a05d15b` | correções do passe 1 e o que ele não rodou |
| 3 | 22/12 | `d26460b3` | `ada3ca9` | correções da onda 2 e concorrência |
| 4 | 22–23/12 | `a35d64ec` | `18ece25` | onda final de correções |

Os passes 2 e 3 rodaram no mesmo conjunto de bancos, acumulando dados de teste; os resíduos estão no fim.

## Cenários do plano (passo 2, itens 1–8)

| # | Cenário | Resultado | Passe | Evidência |
|---|---|---|---|---|
| 1 | Complemento de valor emitido pela carga, rateado, transmitido, autorizado; saldo em R$ da entrega zera | PASS | 1; refeito sem contorno no 2; regressão nos 3 e 4 | Complemento `000002459` ativo e autorizado; payload com um `DocumentReferences` {`RefDocEntr` = DocEntry da NF citada, `rot_SalesInvoice`, `lrt_00`} e `INV21` gravado; `Comments` "SIAGRO <ref> DOC <n> [CARGA <c>]"; texto em `ClosingRemarks`; só valor sai com Quantity 1 × valor. No passe 1 só passou com a utilização 70 trocada (D1); no 2, complementos `000002464` (R$ 100, só valor) e `000002465` (1.000 kg / R$ 50) com a 70 |
| 2 | Complemento com quantidade pela tela avulsa, citando uma NF, rateado em dois contratos (RS7) | PASS | 1 | Coleções paralelas por HTTP real: 1 item (cenários 1 e 3) e 2 itens (cenário 2) gravaram os vínculos corretos. Ressalva F3 (centavos, abaixo) |
| 3 | Devolução fiscal da sobra de uma NF antecipada; saldo zera; contrato, romaneio e faturado da carga iguais | PASS com contorno de D1 no passe 1; PASS sem contorno no 2 | 1, 2 | Passe 1: `000002456`; totais da carga antes = depois (Invoiced 40.000, Total 38.000, Discharged 37.920, contratos e alocações iguais). Passe 2: `000002463` na utilização 70 (exige contrato): esboço 7506 → ORIN 9103 autorizada, vínculo −2.100 kg / −R$ 4.200, `FN000305` compensa `FN000285`, base inalterada |
| 4 | Emitir sem ratear, ratear depois, estornar, refazer | PASS | 1; regressão 3 (A6, A9) | Vínculo estornado com motivo aparece em "Rateios estornados"; "Ratear" de novo → 204 |
| 5 | Cancelar cada documento: vínculos estornados, títulos cancelados | PASS | 1; cancelar entrega com rateio no 2 | Vínculos em Status 2 "NF cancelada"; título do complemento cancelado; devolução fiscal: título cancelado e `FN000285` descompensado (4.200 → 0); esboço não transmitido: `DELETE Drafts`. Passe 2: NF `2453` cancelada com rateios dos complementos 2464 e 2465 → vínculos "Entrega cancelada", 2464 volta a "a ratear" R$ 100 e re-ratear funciona |
| 6 | Cancelar a NF citada com complemento vivo é recusado | PASS | 1; mensagem corrigida e reconferida no 2 | Recusa com a lista de dependentes (NF 2453: trava de dependentes; NF 2447: trava financeira, que vem antes). F4 (aviso contraditório) corrigido, ver defeitos |
| 7 | Chave desligada: botões somem, documento existente segue operando | PASS | 1; reforçado no 4 | Desligar a cobertura desliga a chave; criação direta pela API: "Os ajustes fiscais não estão ligados." |
| 8 | STANDALONE: nenhuma tela, botão ou menu novo | **FAIL** no passe 1 (D3: menu aparecia); PASS depois | 1; 2; 4 | Passe 2: item ausente do menu STANDALONE; passe 4: filtro "Tipo" da lista e relatórios sem os tipos 3 e 4 (após D3/I4) |

## Além do plano

- **Atomicidade** (SQL Server, passe 1): recusa do esboço da nota de crédito e do complemento deixa tudo como estava
  (contagens de documentos, vínculos, títulos e baixas iguais antes e depois). Um 400 de validação antes do SAP não gasta
  esboço.
- **Emissões simultâneas** (passes 2 e 3, requisições juntas pelo navegador, atraso de 5 s no POST de esboço):
  - passe 2, rodada 2: A 200, B **HTTP 500 sem corpo** (D-B, corrigido);
  - passe 3 B1, 5 rodadas de duas devoluções fiscais de 9.000 kg na mesma linha: sempre um 200 e um 400
    "A devolução passa do que resta da NF: 8.797,500 KG.", nunca 500, um só esboço por rodada, só o título do vencedor;
  - B2, duas de 5.000 kg (cabem as duas): as duas 200, serializadas (10,2 s e 5,1 s), dois esboços.
- **Dois "Ratear" simultâneos** (passe 3 B3): um 204 e um 400 "Outra operação está em andamento neste documento…",
  nunca acima do documento; repetido depois: "O rateio passa do saldo do documento. Disponível: 2.000,000 kg e R$ 4.000,00."
- **Trava de linha, prova no SQL Server por harness fora da suíte** (backend, onda 2; não é teste de navegador):
  o segundo pedido espera em `LCK_M_U` até o fim do primeiro (2,8–2,9 s); a trava esgotada em 20 s vira a recusa
  "Outro ajuste fiscal da mesma NF está sendo emitido…"; o `SET LOCK_TIMEOUT` não vaza; o deadlock 1205 foi reproduzido
  (vítima = a devolução fiscal) e o `RollbackAsync` na transação zumbi não lançou; sem resíduo (2.455 linhas antes e depois).
- **Devolução física depois da onda final** (passe 4, SAPB1): recusa de carga parcial e total, rastreada e não rastreada
  (docs 2495–2498), cancelar devolução (reabre a recusa, `DELETE Drafts`), cancelar com substituta (2499 → 2500),
  "Retornar" legado (NF 2359, doc 2517), "Confirmar" de devolução pendente. Nenhuma passou por "A trava da linha da NF
  citada exige transação aberta." A tela oferece só o resto da linha com fiscal viva (1.000 viva → oferece 16.800; 16.801
  barrado no cliente); o 400 do servidor "A NF 000198301 tem devoluções fiscais …: cancele-as antes de devolver esta
  quantidade." aparece no diálogo; cancelar a fiscal reabre a quantidade; total = linha (40.000). Corridas: fiscal ×
  recusa (A 200 em 5,4 s, B 400 com mensagem de negócio) e recusa × fiscal ("…resta da NF: 0,000 KG.").
- **Permissão pela carga** (passe 4 B1): `e2enoadj` (sem `FISCAL_ADJUSTMENT_MANAGE`) emitiu a devolução fiscal `2518`
  rateando entregas da própria carga; entrega de outra carga e POST cru sem `ShipmentLoadKey` → 403 "Você não tem
  permissão para ajustes fiscais."; entrega repetida → 400 "A entrega 000198301 aparece mais de uma vez no rateio."; com
  permissão, rateio cruzado entre cargas passou (doc 2519). Passe 1: sem a permissão, List/Allocate/ReverseLink → 403 e
  botões ocultos.
- **"Informar Nota Fiscal"** (passe 4 B2): na devolução fiscal o botão some e o POST cru recebe "A devolução fiscal sai
  pela nota do SAP; devolução emitida pelo cliente ainda não é atendida."
- **Migration idempotente do menu** (passe 4 C, só na cópia `_MIG`): Down até a migration anterior remove as 4 linhas;
  inserção à mão do menu e do ADMIN; Up sem erro e sem duplicata; Down/Up de novo e o SQL do Up rodado duas vezes sem erro.
- **Condição de pagamento do SAP** (passe 4 D1): o Select traz "A da NF citada" mais as opções do SAP (33 "72 horas",
  −1 "À Vista"); −1 e 33 chegam ao POST e ao esboço (`PaymentGroupCode` −1 no doc 2520, 33 no doc 2521); vazio não vai no
  POST; falha de leitura mostra só "A da NF citada" e tenta de novo ao reabrir.
- **Contrato** (passe 4 D2): filtro `Approved or Finished` com cliente limpo sem herdar o cliente anterior; o contrato
  181, semeado como Finished, aparece. (O handler real foi chamado com evento montado no console, não por clique.)
- **Linha em unidade diferente de KG** (passes 2 e 3): item semeado em SC mostra "Saldo da carga: … kg. Informe a
  quantidade em SC da NF."; complemento de 35 SC (fator 60) → vínculo de 2.100 kg; um só `ItemsGetComplement` por item;
  sem complemento do produto: 204, sem aviso, kg sem teto, e o servidor recusa com "O produto … não tem conversão de SC
  para kg…" (número queimado).
- **Proposta de rateio capada pelo documento** (passe 3 A1–A3, A5, A7): carga com saldo −2.100 kg / −R$ 7.990 propõe
  2.100 / R$ 4.200,00 e emite na primeira tentativa (doc 2475, nenhum número queimado); complemento a partir da carga
  propõe 7.375 / 10.960; "Preencher pelo saldo" na tela avulsa e "Ratear" respeitam o que falta; carga com várias NFs
  citáveis recapa pela NF escolhida.
- **Outros do passe 2**: carga com 22 cópias de NF (23 citáveis): ajuda de valor mostra 20 + "Mais"; carga sem NF do
  Siagro no SAP: mensagem própria; sem `SapDocEntry`: botão some; Esc durante "Emitir" (stub lento de 8 s) ignorado,
  um só documento; teto em R$ pelo `SapLineTotal` (R$ 100 e 99,01 → 400 "Disponível: 50,000 kg e R$ 99,00."; 99,00
  aceito); cancelar complemento com título baixado recusado ("possui baixa financeira (título FN000309)"); devolução
  fiscal de NF com recebível todo baixado: crédito em aberto sem compensação, e cancelar não estorna nada espúrio;
  filtro "Com saldo a ratear" (16 ajustes; filtrado, 4).
- **`SapLineTotal` de ajuste sem rateio** (passe 3 B5): complemento só valor R$ 123,45, complemento 100 kg / R$ 50 e
  devolução fiscal de 20 kg, depois de "Sincronizar agora" 2×: 123,45 / 50,00 / 40,00, iguais ao `LineTotal` do stub; a
  segunda rodada não acha candidato.
- **Arredondamento**, com os números:

| Caso | Siagro (qtd × preço de 8 casas) | Stub (preço de 6 casas) | Efeito |
|---|---|---|---|
| R$ 1.000,00 / 30.000 kg (passes 1 e 2, doc 2473) | 0,03333333 → 1.000,00 | 0,033333 → 999,99 | título 1.000,00; rateado 1.000,00 sobre linha de 999,99 |
| R$ 2.500,00 / 37.000 kg (passe 2, doc 2474) | 0,06756757 → 2.500,00 | 0,067568 → 2.500,02 | 0,02 fica "a ratear" para sempre e aparece no filtro |
| 2,5 × 2,01 (passe 3 A8, doc 2480) | 5,02 (meio para o par) | stub arredonda meio para cima: 5,03 | dentro da tolerância; título 5,02 |

- **Passe 4 B4** (escala de casas): valores 1000.1, 0.3, 1234567.89, 0.1, 0.7, 1.15, 1000.01 e 33333.33 passam; 2.675 e 3
  casas → 400 "Informe o valor com até 2 casas decimais."; quantidade com 4 casas → 400 "Informe a quantidade com até 3
  casas decimais."; texto com mais de 5.000 caracteres → 400 "O texto fiscal passa de 5.000 caracteres." sem gastar número
  nem esboço. Pela tela, 100,0004 kg / R$ 200,005 saem como 100 / 200 e o servidor aceita (doc 2522).
- **Textos por host e chave desligada** (passe 4 D4): tela avulsa "…nesta tela"; carga "peça a quem tem acesso…" sem
  permissão; chave desligada: faixa na tela e carga sem o botão; duplo clique em "Novo complemento": um diálogo.
- **Regressão fim a fim** (passe 3 A9): devolução fiscal 2475 transmitida (ORIN 9105) e autorizada, link "NF 000198301"
  leva ao detalhe, cancelamento estorna vínculo, título e compensação; complemento 2476 transmitido (OINV 20118),
  estorno com motivo, novo rateio, cancelamento.
- **Quadro físico**: a carga e os contratos não mudaram em nenhum emitir ou cancelar de ajuste (conferido por SQL).

## Defeitos encontrados e o que foi feito

Em ordem de descoberta. "Browser" diz em que passe a correção foi vista funcionando.

| Id | Gravidade | O que era | Desfecho | Reconferido no navegador |
|---|---|---|---|---|
| D1 | Alta | Natureza com `RequiresContract` (a 70 da Yokotobi) recusava devolução fiscal e complemento: a linha nasce sem contrato por desenho | Corrigido em `cc4b95a6` (isenta pelo tipo, só a checagem de contrato) | Sim, passe 2 (e regressão: NF comum sem contrato continua recusada) |
| D1 (2a) | Média (decisão do controlador) | A mesma isenção para natureza que exige peso: o complemento vai com peso zero | Corrigido em `6cc75674` | Sim, passe 2 (complementos 2464/2465 na 70, RW=1) |
| D3 | Média | Menu "Ajustes fiscais de venda" aparecia no STANDALONE | Corrigido em `9f56bd8c` (`SapOnlyMenuKeys`) | Sim, passes 2 e 4. "SAPB1 sem a permissão" não foi rodado (ver não verificado) |
| F1 | Média | Texto da devolução fiscal não ia ao SAP (`ClosingRemarks` nulo) | Corrigido em `049fba3b` | Sim, passe 2 (texto editado chegou igual); devolução física: só teste unitário de payload inalterado |
| F3 / D-C | Baixa (efeito em R$) | Preço de 8 casas no Siagro × 6 no SAP: nota e título diferem em centavos, "a ratear" preso | **Não corrigido: decisão do usuário** (revisão final recomenda preço de 6 casas e recusa) | — |
| F2 | Baixa | Recusa depois de gastar o número interno (queima numeração) | Não corrigido, conhecido (a validação de casas e de texto reduz os casos) | Reapareceu nos passes 2 e 3 |
| F4 | Baixa | Aviso de cancelamento dizia "serão estornados" e "será recusado" juntos | Corrigido em `16f95aee` (com dependentes, a lista de estornos vai vazia) | Sim, passe 2 |
| F5 | Cosmético | Sinal diferente entre lista e detalhe; "ratear depois nesta tela" para quem não tem a tela; mensagem enganosa com parâmetro OData desconhecido | Textos corrigidos em `18ece25` (M4); sinal e mensagem de parâmetro: não corrigidos | Textos, passe 4 D4 |
| D-A | Média | Proposta de devolução fiscal pela carga em R$ acima do documento → recusa e número queimado | Corrigido em `082a5ea`, `f889d93`, `ada3ca9` | Sim, passe 3 A1 |
| Onda 2 do frontend (revisão): "Preencher pelo saldo" não preenchia, meio para cima × meio para o par, kg em linha não-KG sem proposta | Crítico / Importantes | Achados da revisão, não do navegador | Corrigidos em `ada3ca9` | Sim, passe 3 A2, A4, A5, A8 |
| D-B | Média | Dois "Emitir" juntos: o perdedor recebia HTTP 500 vazio; teto em kg não serializado | Corrigido em `96c800c5` (trava de linha com `UPDLOCK` dentro da transação + tradução do conflito) | Sim, passe 3 B1 (5/5) e B2 |
| O1 | Baixa | `SapLineTotal` só era gravado quando o ajuste tinha vínculo | Corrigido em `e45d458b` | Sim, passe 3 B5 |
| Impasse 1205 (revisão da onda 2) | Importante | Deadlock da devolução fiscal × confirmação física subia como 500 | Corrigido em `d26460b3` (1205 vira recusa) | Reproduzido por harness no SQL Server; a mensagem **não** foi provocada por HTTP |
| D-C (O-A8) | Baixa | Meio centavo: par no Siagro, para cima no stub | Não corrigido: família D-C, decisão do usuário e conferência no SAP | — |
| D-P3-1 | Média | Durante a chamada ao SAP da emissão, a tela da carga e a da NF citada esperam (18,5 s com stub de 20 s) por leitura bloqueada com RCSI OFF | **Não corrigido**: padrão que já existia (`SalesInvoicesConfirmService` e faturamento da carga seguram a transação durante a chamada ao SAP); mitigação = RCSI em produção | Medido no passe 3 (B4 FAIL) |
| O-A5 | Baixa | Linhas preenchidas pelo saldo não são refeitas ao digitar o documento | Não corrigido (o cliente recusa no Emitir, nada errado chega ao servidor) | — |
| I1 (backend, revisão final) | Importante | Tetos da devolução física ignoravam a devolução fiscal viva (130% devolvido, falha no SAP depois dos efeitos físicos) | Corrigido em `922267f5` (`PhysicalReturnFiscalGuard`, 4 pontos) | Sim, passe 4 A1–A3 |
| I2 (backend) | Importante | `FISCAL_ADJUSTMENT_MANAGE` contornável pela carga (rateio em entregas de outras cargas); entrega repetida | Corrigido em `140f7517` | Sim, passe 4 B1 |
| I3 (backend) | Importante | "Informar Nota Fiscal" aceitava a devolução fiscal (caminho da parte B) | Corrigido em `5c32b5d3` | Parcial, passe 4 B2: devolução fiscal confirmada; na devolução física o POST só chegou à validação da chave |
| I4 (backend) | Importante | D-C: manter o preço de 8 casas (ruling da tarefa 3) | **Não corrigido: decisão do usuário antes do deploy** | — |
| I5 (backend) | Importante | Realocação presa pela compensação da devolução fiscal, com mensagem que não a nomeia | Mensagem corrigida em `ce166b53`; permitir ou não a realocação é decisão de produto, pendente | **Não** reconferido (firme a receber desligado na cópia) |
| I6 (backend) | Importante | Parcela única no vencimento do documento em SAPB1 contra o §7 do desenho | **Não corrigido: decisão do usuário** | — |
| T8 e T6 (revisão final) | Importante (testes) | Dois testes que passavam com a sincronização desligada; falta de asserções de data, resto de rateio e ledger | Corrigidos em `1279336a`; prova por mutação do código de sincronização | n/a (teste) |
| M3 e M5 (backend) | Menores | Texto fiscal sem limite; valor e quantidade arredondados em silêncio | Corrigidos em `5a401d4b` (5.000 caracteres; 2 e 3 casas) | Sim, passe 4 B4 |
| M6 (backend) | Menor | Semente do menu não idempotente | Corrigida em `a35d64ec` | Sim, passe 4 C (cópia `_MIG`) |
| I1 (frontend, revisão final) | Importante | Condição de pagamento do complemento inutilizável em SAPB1 (value help lê `/PaymentConditions` = 400; código só com dígitos) | Corrigido em `d15d60e` | Sim, passe 4 D1 |
| I2 e I3 (frontend) | Importantes | Value help de contrato só "Aprovado" e com o cliente anterior preso | Corrigidos em `8bb9351` | Sim, passe 4 D2 (com a ressalva do handler) |
| I4 (frontend) e M1 | Importante / menor | STANDALONE mostrava os dois tipos no filtro e no formulário; relatórios sem as chaves 3 e 4 | Corrigidos em `2e89469` | Sim, passe 4 D3; PDF não gerado |
| M4, M6, M7, M8, M10, casas decimais, código morto (frontend) | Menores | Textos, estado entre aberturas, duplo clique, bindings, identificador em português, arredondamento como o servidor | Corrigidos em `18ece25` | Parcial, passe 4 D4 (ver não verificado) |
| D-P4-1 | Média | Duas recusas físicas da mesma linha: deadlock 1205 e texto cru do EF em inglês | Corrigido **só a mensagem** em `a910a317` ("Outra operação está em andamento nesta NF…"); o deadlock continua a acontecer porque a trava é tomada depois dos inserts (decisão: não mover a trava) | **Não** reconferido: `a910a317` é posterior ao passe 4 |
| D-P4-2 | Média | Enquanto um ajuste espera o SAP, qualquer criação de documento de saída espera (5,2 s contra 206 ms; 15 s com stub de 15 s) | **Não corrigido**: família do D-P3-1, depende do RCSI | Medido no passe 4 (A3 R5 FAIL) |

Não corrigidos e sem entrada própria acima (relatados nas revisões): ver "Pendências" e "Não verificado".

## Não verificado

Cada item com o motivo.

### Conferência no SAP real (passo 3 da tarefa 16): **NÃO FEITA**

Aguarda a autorização do usuário para a empresa de teste do SAP (`SBO_YOKOTOBI_YJ_TST`). Tudo o que está acima passou
por um SAP **de mentira** que eu mesmo modelei; a forma como o SAP real reage a cada item abaixo é suposição. A conferência
deve cobrir os itens 1, 2, 3 e 5 do passo 2 (complemento de valor, complemento com quantidade, devolução fiscal da sobra
de uma NF antecipada, cancelamento de cada um), cancelar tudo o que criar, e olhar:

1. `DocumentReferences` / `INV21` gravado pelo **esboço** do complemento: uma linha, `RefDocEntr` = DocEntry da NF citada.
   O stub aceita o formato lido na Service Layer real (nota 309604, utilização 165, só leitura em 22/12). Se a Service
   Layer recusar a coleção no esboço: parar, registrar e levar ao usuário a alternativa do §6 do desenho (texto em
   `Comments`).
2. O XML da nota com a NF referenciada e a finalidade da utilização.
3. Se a nota de crédito baseada da devolução fiscal mexe no estoque do SAP (`OINM`), e se é o que a Yokotobi quer.
4. Escala do preço: o SAP grava a linha com 6 casas ou 8? Diferenças de centavos que o stub só supõe: R$ 1.000,00 /
   30.000 kg → 999,99; R$ 2.500,00 / 37.000 kg → 2.500,02. Se o `LineTotal` pode ser mandado explícito (resolveria o
   complemento com quantidade). Complemento com quantidade cuja divisão não é exata (recomendação da revisão final).
5. `ClosingRemarks` da devolução fiscal chegando à `infCpl` da NF-e e o **limite de tamanho** desse campo no SAP: nenhum
   montador trunca; o limite de 5.000 caracteres é o da coluna do Siagro, não o do SAP.
6. `SapLineTotal` da **devolução fiscal** (lido de `RIN1`): o teste unitário só cobre o complemento (`INV1`); contra o
   stub foi lido (R$ 4.200), contra o SAP real não.
7. Direção do meio centavo: Siagro e cliente arredondam para o par; o stub, para cima (5,02 × 5,03). O SAP real decide.
8. Recusa (devolução física) depois de uma devolução fiscal: o SAP aceita ou rejeita uma nota de crédito baseada acima
   da quantidade em aberto? O guard do I1 impede no Siagro; a reação do SAP não foi vista.
9. Complemento só de valor e a ordem de `DocumentReferences` com outros campos; e a transmissão real (TaxPlus/SEFAZ)
   dos dois tipos.

### Fluxos e caminhos não rodados no navegador

- **Devolução física em STANDALONE** (recusa e "Devolver"): a cópia é de empresa SAPB1, sem NF-e autorizada nem cadastro
  fiscal local (recusa: "não tem NF-e autorizada" e depois "sem natureza de operação"); só 4 testes unitários cobrem.
  "Devolver" do detalhe só aparece em STANDALONE, e emitir transmitiria à SEFAZ.
- **Mensagem da realocação presa pela devolução fiscal** (I5, "…cancele a devolução fiscal {doc} antes de realocar"):
  `Financial:SalesFirmReceivablesCutoverDate` não está configurado na cópia, firme a receber desligado. Só teste unitário
  (3 casos).
- **PDFs dos relatórios** com os tipos 3 e 4 e o relatório de devoluções (que não lista a devolução fiscal, M7): serviço
  Reports fora dos scripts.
- **Lista com mais de 500 ajustes**: não exercido (exigiria semear 500+ documentos); o corte foi lido no código, e
  com `OnlyUnallocated` a consulta não corta antes (M2).
- **Tempo esgotado da trava (1222) e deadlock 1205 por HTTP**: a mensagem "Outro ajuste fiscal da mesma NF está sendo
  emitido…" e as traduções do 1205 (Emitir, Ratear e a física) só foram provadas por teste unitário e, o 1205, por
  harness; no passe 3 o stub de 5 s não chega aos 20 s. O deadlock real da física (D-P4-1) aconteceu no passe 4, antes
  da correção da mensagem, e a mensagem nova não foi reconferida.
- **RCSI ligado**: as cópias têm RCSI OFF e não foram alteradas. O comportamento da trava de linha com RCSI é
  raciocínio (o `UPDLOCK` continua bloqueando; a releitura do teto é um instantâneo da instrução, tirado depois da
  trava), não execução. Sob isolamento SNAPSHOT de transação seria diferente; o projeto não o usa.
- **Escrita de outro tipo na mesma linha durante a trava** (B4 do passe 3): não rodada; a mesma escrita está coberta por
  B1/B2.
- **Menu do SAPB1 para usuário sem a permissão**: exige recriar usuário, papel e perfil; coberto por
  `MenuServiceSapOnlyTests` e pelos 403 do passe 1.
- **Devolução física sem `ClosingRemarks`** no navegador: no passe 2 não rodou (fluxo de recusa invasivo); no passe 4 os
  caminhos físicos rodaram, mas os relatórios não registram a conferência do campo no payload. Só o teste de payload
  inalterado.
- **"Desvincular NFs do SAP"** não confirma devolução física (recusa carga com devolução viva), logo não foi exercitado.
- **"Informar Nota Fiscal" com nota do cliente gravada de verdade** na devolução física: só chegou à validação da chave.
- **Texto "34,9996 SC × 60"** (arredondamento em linha não-KG) e a frase "Os ajustes fiscais não estão ligados nesta
  empresa.": a cópia não tem NF com linha fora de KG, e o ramo de `Enabled=false` só aparece em STANDALONE ou com a
  cobertura desligada; só teste unitário.
- **Aplicar as migrations em banco do tamanho da produção** e o `Down` da `AddFiscalAdjustments` em dado real: só nas
  cópias; o Down/Up do menu só na cópia `_MIG`.
- **Frontend novo contra backend antigo** (ordem de deploy violada): a revisão espera que "Integração SAP → Salvar"
  falhe com 400 por parâmetro desconhecido; não foi verificado.
- **Revisões finais**: os revisores não rodaram build nem testes (os totais são do ledger); não avaliaram desempenho em
  volume de produção; a revisão restrita de `a910a317` foi só leitura (aprovada).
- **Frontend sem teste automatizado**: o estado do diálogo entre aberturas (seed, `Proposing`, tokens), a ligação
  `onLoadInvoicesChange` → botão e a obsolescência de `refreshCitedInvoice` ao trocar de documento depressa.
- **Acessibilidade**: nome acessível nos inputs de rateio, `valueState` no campo errado (a validação é por caixa de
  mensagem), utilização inativa no value help, filtro de situação com valores que não existem para esses documentos.

## Decisões tomadas durante a execução

Todas as linhas `Ruling:` do ledger, na ordem em que aparecem, com o que custa se estiver errada (como o ledger
registra; "não registrado" quando não há custo escrito).

| # | Decisão | Custo se errada |
|---|---|---|
| 1 | Pré-voo: executar a tarefa 7 antes da 3 (a 3 usa o `AddAsync` da 7 diretamente, sem espaço reservado) | nenhum |
| 2 | Pré-voo: executar a tarefa 4 antes da 3 (a 3 precisa do montador do esboço do complemento) | não registrado |
| 3 | Tarefa 2: documento só fiscal pula a guarda de custódia, `CustodyRole = None` | não registrado |
| 4 | Tarefa 7 despachada enquanto a re-revisão da 4 rodava (arquivos disjuntos) | um rebase de uma correção pequena |
| 5 | Tarefa 3: preço unitário = valor ÷ quantidade com 8 casas contra 6 no SAP; mantido. O total da nota pode diferir em centavos, dentro da `SapAmountTolerance`; recusar bloquearia complementos legítimos | recebível e NF diferem em centavos; **reportar ao usuário; a conferência real deve mostrar** |
| 6 | Tarefa 6: em SAPB1 o recebível sem contrato é **uma parcela**, valor cheio, vencendo na data do documento (a condição de pagamento local não existe em SAPB1); STANDALONE inalterado. Defeito do plano: o §7 diz "pela condição de pagamento" | vencimento diferente do prazo do SAP; **reportar ao usuário** (desvio do §7; também troca "Normal sem contrato" em SAPB1 de exceção para um título) |
| 7 | Tarefa 11: a lista de ajustes exige `FISCAL_ADJUSTMENT_MANAGE` (§9: "tudo na tela avulsa exige"); `SearchDeliveries` fica só autenticado (a tela da carga usa) | usuário sem a permissão não vê a lista (é o pretendido) |
| 8 | Tarefa 14: `seed.quantity` é sempre em kg; o diálogo limpa o padrão e mostra "Saldo da carga: {kg} kg. Informe a quantidade em {unidade} da NF." quando a linha citada não é KG | o usuário digita a quantidade à mão |
| 9 | D1: documento só fiscal é isento de `RequiresContract` (a linha não tem contrato por desenho; o vínculo é o rateio) | uma natureza feita para forçar contrato deixa passar um ajuste (que não tem efeito físico) |
| 10 | D3: `salesFiscalAdjustments` entra em `SapOnlyMenuKeys` (usuário: "STANDALONE vamos manter como está") | não registrado |
| 11 | F1: a devolução fiscal manda `TaxPayerComments` como `ClosingRemarks` na nota de crédito baseada; a devolução física não muda | não registrado |
| 12 | F3: **não mudado**; levado ao usuário com opções (recusar o que não é exato, ou aceitar centavos). F2 e F5: reportar, adiados | — |
| 13 | Onda do E2E: isenção também para `RequiresWeight`; natureza de "remessa para depósito" continua recusada; `BuildExternal` não recusar `FiscalReturn` fica para a parte B | não registrado (o ledger só relata a decisão) |
| 14 | D-A: a proposta é capada pelo valor do documento (kg × preço unitário da NF citada na devolução fiscal; valor digitado no complemento) | não registrado |
| 15 | D-B: serializar o teto com trava de atualização na linha citada dentro da transação e traduzir `DbUpdateConcurrencyException`; mesma trava no Ratear | espera extra de trava em caminho raro |
| 16 | O1: candidatos incluem linhas só fiscais sem vínculo | não registrado |
| 17 | Onda 2 do frontend: dimensão desconhecida = sem teto (preenche pelo saldo), nunca 0; o cliente arredonda meio para o par como `FiscalCoverageRules.LineAmount`; reverter a guarda de código negativo da condição de pagamento (fora de escopo) | não registrado |
| 18 | D-P3-1: não corrigir na parte A (a transação cobrir a chamada ao SAP é arquitetural, para atomicidade); depende do RCSI de produção e da latência real do SAP | telas da carga congelam alguns segundos enquanto alguém emite um ajuste |
| 19 | Onda final do backend: corrigir I1, I2, I3, I5, T8, T6, M3, M5, M6; **não** corrigir I4, I6 (usuário), M1, M2, M4, M7–M11 | não registrado; os itens adiados estão em Pendências |
| 20 | Onda final do frontend: corrigir I1–I4, M1, M4, M6, M7, M8, M10, apagar `changeType` (M2) e arredondar quantidade a 3 e valor a 2 casas meio para o par; **não** corrigir M2 (tipo imposto pela carga), M3 (aviso do §5.1), M5 (carga com vários clientes), M9, M11 | não registrado; ver Pendências |
| 21 | D-P4-1: traduzir 1205 e trava ocupada na física com texto neutro; **não** mover a trava para antes dos inserts | uma recusa dupla rara recebe "tente de novo em instantes" |

Rulings com que os revisores finais **discordaram**:

- **#5 (preço de 8 casas)** — revisão do backend (I4): recomenda preço de 6 casas só para os tipos 3 e 4 e recusa quando
  `round(qtd × preço6, 2) ≠ valor`, com mensagem que sugere "só de valor"; para um complemento o valor **é** o documento,
  então o centavo é visível ao cliente e ao contador. Decidir antes do deploy, não antes do merge.
- **Parte do #7 aplicada à criação** (a carga dispensa a permissão e o rateio não era limitado) — revisão do backend (I2):
  "limitado pela regra 5" limitava a NF citada, não as entregas rateadas. Levou ao ajuste do #19.
- **#6 (parcela única)** — o revisor do backend não discorda da engenharia, mas diz que muda uma frase do desenho
  vinculante e precisa ser decisão do usuário (I6). O revisor do frontend acrescenta que, com esse ruling, a condição de
  pagamento do diálogo não molda o título, só chega ao esboço do SAP: "ou o campo vai ao usuário como 'só chega à nota
  do SAP', ou sai".
- **#17, "reverter a guarda e tratar o assunto como fora de escopo"** — revisão do frontend: reverter foi certo, tratar
  como fora de escopo não, porque o ramo adicionou um campo que depende disso (I1 do frontend, depois corrigido).
- **O não oferecer troca de tipo na carga** (ruling implícito, nunca escrito como decisão) — revisão do frontend (M2): o
  desenho diz "sugerido pelo saldo da carga" e o diálogo impõe o tipo.
- **"Vazamento do DialogHelper é anterior → adiar"** — revisão do frontend (I3): o mecanismo é anterior, o gatilho é novo.

O revisor do backend concordou com D1 e a isenção de peso, D3, F1, D-A, D-B, O1, o seed em kg (#8) e não corrigir D-P3-1;
e aceitou o #7 para a lista e para `SearchDeliveries`.

## Pendências para o usuário

### Decisões antes do deploy

1. **Centavo do complemento com quantidade** (D-C, F3, I4, O-A8): manter o preço de 8 casas e aceitar nota e título
   diferentes em centavos, ou recusar o que não fecha em 6 casas (com sugestão de "só de valor"). A conferência real diz
   a escala e a direção do arredondamento.
2. **Parcela única no vencimento do documento em SAPB1** contra o §7 ("pela condição de pagamento informada nele"): um
   complemento com prazo de 30 dias aparece vencido no dia seguinte no recebível do Siagro, com o SAP certo. Se a
   decisão for outra, os vencimentos podem ser lidos das parcelas da nota do SAP na sincronização. Decidir também o que
   fazer com o campo "condição de pagamento" do diálogo, que hoje só chega ao esboço.
3. **Realocação bloqueada por devolução fiscal**: a compensação automática deixa baixa no título firme da entrega
   de origem e a realocação é recusada (hoje a mensagem manda cancelar a devolução fiscal). O §7 diz que o ajuste não cria
   bloqueio novo; pode-se querer permitir a realocação refazendo a repartição dos títulos da devolução. Só atua onde o
   firme a receber está ligado.
4. **Tipo imposto pela carga** (M2): uma carga com falta líquida mas uma NF com sobra não consegue a devolução fiscal
   pela carga, e quem fatura (RS3) não acessa a tela avulsa.
5. **Aviso do §5.1** ("a devolução passa do que a NF tem de sobra") não tem código (falha do plano): na tela avulsa uma
   devolução digitada acima da sobra e emitida sem rateio não recebe aviso.
6. **Carga com vários clientes** (M5): a tela propõe entregas que o servidor recusa na hora de emitir (queima número).
   Não se sabe se uma carga pode mesmo ter NFs de vários clientes.

### Para o deploy

- **Ordem**: migrations → backend → frontend (o Web se recusa a subir com migration pendente; o frontend novo com
  backend antigo some a funcionalidade, e "Integração SAP → Salvar" pode dar 400).
- **Migrations**: `AddFiscalAdjustments` (`AppDbContext`: `SALES_INVOICES_ITEMS.ValueOnly`,
  `FISCAL_COVERAGE_LINKS.SalesInvoiceItemKey` anulável, `AdjustmentReason`, `AccountingReference`,
  `SAP_INTEGRATION_SETTINGS.FiscalAdjustmentsEnabled`) e `SeedFiscalAdjustmentManagePermissionAndMenu`
  (`CommonDbContext`: permissão `FISCAL_ADJUSTMENT_MANAGE`, item de menu `salesFiscalAdjustments`, vínculo ao papel ADMIN).
  Os commits que as contêm levam o trailer `DB:`. A segunda foi tornada idempotente em `a35d64ec`: só foi provada nas
  cópias `_MIG`, nunca em banco com menu inserido por script de verdade.
- **Menu da Yokotobi**: repetir o script de menu de costume no deploy.
- **Chave `FiscalAdjustmentsEnabled`**: desligada por padrão; exige a cobertura fiscal ligada e só barra **criar**
  (listar, ratear, estornar, transmitir e cancelar seguem).
- **Permissão** `FISCAL_ADJUSTMENT_MANAGE`: tela avulsa, lista, ratear e estornar; a emissão pela carga não a exige, mas
  rateia só entregas da própria carga.
- **RCSI**: conferir `is_read_committed_snapshot_on` no banco de produção. Com RCSI OFF, leituras que varrem
  `SALES_INVOICES` esperam a chamada ao SAP inteira (D-P3-1, D-P4-2: 5–18 s com stub lento); a trava de linha também fica
  presa durante a chamada ao SAP (confirmação ou cancelamento de devolução física da mesma NF espera até o tempo de
  comando de 30 s).
- **Frontend**: buildar só com `yarn build` (carimbo do manifesto).
- Antes de tudo: a conferência no SAP real.

### Menores residuais conhecidos

- Documento de várias linhas: a lista de recusáveis pode oferecer uma quantidade que a recusa rejeita (só falso positivo
  de recusa); `AlreadyReturnedQuantity` da lista de recusáveis continua só física.
- O texto de ocupado da devolução física ("Outra operação está em andamento nesta NF…") foi separado do texto do ajuste,
  mas o deadlock em si continua; um 1205 do lado físico fora da guarda chega como texto cru.
- A ordem das checagens vaza "NF não encontrada" contra "não é desta carga".
- "Ratear depois" ainda soma duplicados e arredonda sem avisar; `CanCreateAdjustmentAsync` está morto.
- 1205 como segundo item de `AggregateException` não é reconhecido; rollback depois de 1205 durante `SaveChanges` só
  provado na leitura.
- A recusa registra a recusa de negócio como `fail:` no log (provavelmente anterior).
- Frontend: "Novo complemento" espera a leitura das condições do SAP sem indicador de ocupado; 3 cliques → 3 GETs de
  `PaymentConditionOptions`; valores digitados são arredondados em silêncio (campo mantém "34,9996"); `loadKgFactor` com
  `bindContext` fora do `try`; caixa de erro duplicada em vários 400 de diálogo; guarda da rota de edição sem `replace`;
  cancelar devolução física que gera substituta só diz "cancelado com sucesso", sem avisar da substituta (carga ficou com
  38.000 para uma NF de 40.000).
- Adiados das revisões das tarefas: `FiscalStockPeriodGuard` ainda vale na confirmação de tipos fora do estoque fiscal;
  sem teste de exclusão de ajuste Pendente; sinal de
  `FiscalReturn` em `ContractStatementReportService:245` (inalcançável hoje, a parte B decide); `SalesReturnsReportService`
  só lista `Return` (M7).

### Fora de escopo, vistas pelo caminho

- `GET PaymentConditions(n)` devolve 400 em SAPB1 (`PaymentConditionsController` recusa todo GET fora do STANDALONE); toda
  abertura de documento com condição de pagamento dispara o 400, e agora também o complemento.
- `FinancialDocumentsTransportService` (títulos de CT-e) usa o planejador local sem guarda de ERP: mesmo problema do
  `GroupNum` em SAPB1.
- A falha do QUnit `PaymentReleaseExportHelpers` e o OPA 0/1.
- **Trailers de commit**: 13 commits do backend e 4 do frontend (os feitos por subagentes nas ondas de correção) levam
  `Co-Authored-By: Claude Opus 5.5` e não o `Claude Fable 5.2` pedido; os subagentes recusaram escrever uma atribuição
  que não era a do modelo que fez o trabalho. A revisão final recomendou deixar como está (reescrever história de 37
  commits é pior que o nome do modelo). Os demais (24 no backend, 13 no frontend) levam Fable 5.2.
- Erros do stub nos logs do Web (`OPCH`, `OUSR` ausentes) e ruído do servidor de desenvolvimento no console.

## Onde está o material

Nada abaixo faz parte do repositório.

- **Pasta de trabalho dos passes de navegador** (scratchpad, **temporária**; um reinício ou a limpeza do sistema a apaga):
  `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\p2-e2e\`
  - `fakes\fake_sap.py` e `fake_sap2.py` (o SAP de mentira, com `requests.log`), `run-p2.sh`, `ui5-p2.yaml`;
  - `notes.md`, `notes-pass2.md`, `notes-pass3.md`, `notes-pass4.md` (passo a passo com horários e ids);
  - `shots\` (passe 1, `p2-00…p2-85`), `shots\pass2\` (`p3-*`), `shots\pass3\` (`p4-00…p4-22`), `shots\pass4\`
    (`p5-01…p5-04`); logs `web*.log`, `gateway*.log`; `p4-dmv-a3.txt`.
- Scripts da corrida do passe 4: `C:\Projetos\SiagroB1\.playwright-mcp\race4.js`.
- Harness da prova de trava no SQL Server e saída: `…\scratchpad\db-lock-proof\` (`proof-output-fu1-final.txt`, ~45 s;
  `dotnet run -c Debug`), `…\scratchpad\o1-sql\`, saídas RED/GREEN (`db-red.txt`, `o1-red.txt`, `fu1-red.txt` e afins).
- Backups COPY_ONLY `<banco>_PRE_P2E2E.bak` no diretório padrão de backup do SQL Server local.
- Relatórios de cada passe, das ondas de correção e das revisões finais: pasta `.superpowers\sdd\2026-12-22-gac-1226-fiscal-adjustments-part-a\`
  do worktree do backend (`progress.md`, `task-16-e2e*-report.md`, `e2e-fixes*-report.md`, `final-fixes-*-report.md`,
  `final-review-*.md`). **A pasta `.superpowers` é ignorada pelo git e some junto com o worktree**: este documento é a
  única cópia versionada do que foi verificado.

### Resíduos e dados nas cópias locais

Só nas cópias `*_GAC1226FC`: documentos 000002455–000002524 (quase todos cancelados), títulos `FN000298` em diante,
esboços e notas no stub. Estado de `IDX_SIAGRO_DEV_GAC1226FC` ao fim do passe 4: carga `CG000026` com Status 1 e
Invoiced 23.300 (começou em 6 e 40.000) por causa da devolução física substituta 2524 (16.700) viva; `FN000285`
com Settled 77.800 (começou em 44.400); devoluções 2495/2496 com título compensado, que impede estornar. Chave
"Ajustes fiscais" desligada ao fim; `DOC_NUMBERS(8).NextNumber` 2525. Sementes temporárias (USAGE_EFFECTS, preços,
CFOP/endereços no stub, usuário `e2enoadj`) foram restauradas ou apagadas e conferidas por SQL. Reaproveitar essas
cópias para outro teste exige restaurar dos backups ou repor esses itens.

## Conferência real de 23/12/2026

Autorizada pelo usuário no dia. Base SAP de teste `SBO_YOKOTOBI_YJ_TST` (Service Layer e TaxPlus de teste, SEFAZ em
homologação); bancos do Siagro = cópias locais `IDX_SIAGRO_DEV_GAC1226FC_REAL` e `IDX_SIAGRO_COMMON_GAC1226FC_REAL`, com
as duas migrations deste branch aplicadas. O SAP só foi gravado pelo app, com uma exceção registrada abaixo. Evidências
(XMLs, telas, SQL, `notes.md`, `README.md`): `C:\Projetos\SiagroB1\integracao nfe sap\teste-2026-12-23-ajustes-fiscais-sapb1\`.
NF citada em todos os itens: NF 198241 (documento `000002442`, OINV 310035), viva desde 01/12 e deixada como estava.

Esta seção substitui o item "conferência real: não feita" da seção de não verificado. Foi feita em duas rodadas: a
primeira no commit `d7e60974`, a segunda no `ba41eb66` (correção do achado D-R1).

| Item | Resultado | Evidência |
|---|---|---|
| Devolução fiscal (150 kg, tela avulsa) | PASS | `000002454`: esboço 131483 → ORIN 18793 baseada (BaseType 13, BaseEntry 310035, BaseLine 0), R$ 297,50; NF 198269 autorizada, `finNFe` 4, `refNFe` = chave da 198241; `SapLineTotal` 297,50; título `FN000292` compensa `FN000280`; sem `OINM` |
| Recusa física com devolução fiscal viva | PASS | teto oferecido 1.750 (3.000 − 1.100 − 150); 1.751 barrado na tela; devolução fiscal sem "Informar Nota Fiscal" |
| Texto fiscal longo | PASS | 2.000 e 4.900 caracteres chegam inteiros a `ClosingRemarks` e à `infCpl`; o TaxPlus acrescenta " Vendedor: -Nenhum vendedor-" (28 caracteres) |
| Complemento só de valor (R$ 100,00, utilização 165) | FAIL na 1ª rodada (D-R1); PASS na 2ª | `000002456`: esboço 131485 → OINV 310048 sem base, 1 linha em `INV21` (RefDocEntr 310035, RefObjType 13); CFOP nasce nulo e vira 5502 com a resposta do esboço; NF 198271 autorizada, `finNFe` 2, `refNFe` = chave da 198241; sem `OINM` |
| Complemento de quantidade e valor (30.000 kg, R$ 1.000,00, utilização 87) | Emitido no SAP; **rejeitado pela SEFAZ** | `000002457`: OINV 310049, preço 0,033333, total 999,99 (aceito pela tolerância); NF 198272 rejeitada: "Cód. 930 - Rejeição: CST com benefício fiscal e não informado o código de benefício fiscal [nItem: 1]" |
| Cancelamento de tudo | PASS com ressalva | devoluções fiscais e complemento de valor cancelados pelo app (SEFAZ e SAP); o complemento rejeitado só saiu por `POST Invoices(310049)/Cancel` direto na Service Layer de teste |

Estado final no SAP, conferido por SQL: ORIN 18793 e 18794 `CANCELED=Y`; OINV 310048 e 310049 `CANCELED=Y`; esboços
fechados; OINV 310035 com OpenQty 2.400 e PaidToDate 1.190, como no início.

### Achados da conferência real

| Id | Gravidade | O que é | Situação |
|---|---|---|---|
| D-R1 | Alta | Nenhum complemento saía em SAPB1: as utilizações de complemento do SAP não têm CFOP (lá o CFOP vem do código de imposto) e o Siagro recusava. O SAP de mentira tinha CFOP semeado | Corrigido em `ba41eb66` (só tipos fiscais, só SAPB1); revisado; reconferido no SAP real (complemento de valor) |
| D-R4 | Alta, fora do Siagro | O TaxPlus não preenche `cBenef` no CST 41 da utilização 87 (preenche na 165 com o mesmo código de imposto): o complemento de quantidade é rejeitado pela SEFAZ (930) | Não corrigido: é cadastro do TaxPlus. Conferir a produção antes de usar complemento de quantidade |
| D-R5 | Média | Título do Siagro × parcelas do SAP: condição de 2 parcelas (`INV6` 2 × 50,00, 07/01 e 22/01/2027) e o Siagro cria um título de 100,00 vencendo na data do documento; no complemento de quantidade o título fica 1 centavo acima da nota (1.000,00 × 999,99) | Decisão do usuário pendente (já estava aberta) |
| D-R6 | Média | Complemento rejeitado pela SEFAZ não se cancela pelo app ("cancele a nota no SAP…", `SalesInvoiceNfeLock`); o número 198272 fica sem inutilização | Não corrigido |
| D-R2 | Média | Com os 28 caracteres do TaxPlus, texto do Siagro acima de ~4.972 passaria dos 5.000 da SEFAZ; o Siagro aceita até 5.000 | Não provocado, não corrigido |
| D-R7 | Baixa | `INV21.LinkRefTyp` sai NULL; os complementos reais do SAP têm '00' | Não corrigido; a SEFAZ autorizou assim |
| D-R3 | Baixa | Na recusa física, a mensagem da tela não nomeia a devolução fiscal (o teto já vem reduzido) | Não corrigido |
| D-R8 | Baixa | Detalhe do documento fica em "Processando" depois da sincronização, até recarregar | Não corrigido |

Confirmado por leitura do SAP real: `PriceDec` = 6 (R$ 1.000,00 / 30.000 kg = 999,99, como no SAP de mentira); o
depósito 02 da filial Pilar é de entrega direta (`DropShip='Y'`), então venda, complemento e nota de crédito ali não
geram `OINM`. Tempos: emitir 2 a 10 s; durante uma emissão o resumo de cobertura da NF citada esperou 2,87 s.

Continua sem conferência no SAP real: XML autorizado do complemento de quantidade (rejeitado), caso de meio centavo,
mensagem do servidor na recusa física acima do teto (só a trava da tela foi exercitada) e devolução fiscal pela carga
(a carga usada não tinha saldo de cobertura; saiu pela tela avulsa).

Suíte no commit final `ba41eb66`: `SiagroB1.Application.Tests` 11.878 / 11.878 (relato do implementador), build 0 erros.

## Decisões do usuário depois da conferência real (23/12/2026)

| Assunto | Decisão | Efeito no código |
|---|---|---|
| Centavos do complemento com quantidade (D-C / I4 / D-R5, parte do 1 centavo) | Adotar a recomendação | `b781ad5f` e `1b0f5a06`: preço com 6 casas (as do SAP) e recusa, antes de numerar e de chamar o SAP, do valor que não fecha com quantidade × preço — inclusive quando o produto cai em meio centavo (1.500,04 / 15.000), porque a direção do arredondamento do SAP nesse empate não foi conferida. Mensagem: "O valor R$ … não fecha com a quantidade …: com preço de 6 casas a nota sairia por R$ …. Ajuste o valor ou emita um complemento só de valor." |
| Título × parcelas da nota do SAP (I6 / D-R5) | Fica como está | Uma parcela, valor cheio, vencendo na data do documento |
| Complemento rejeitado pela SEFAZ (D-R6) | Fica como está | Cancela-se a nota no SAP; o Siagro acompanha pela sincronização (mesma regra de toda nota emitida no SAP) |
| Realocação bloqueada por devolução fiscal, tipo imposto pela carga, aviso do desenho §5.1 ausente, trailers "Opus 5.5" | Ficam como estão | Nenhum |

`b781ad5f` foi revisado (um achado importante, o empate de meio centavo, fechado em `1b0f5a06`, cujo diff o controlador
leu). Nenhum dos dois foi conferido no navegador nem no SAP real. Suíte no commit final de código `1b0f5a06`:
`SiagroB1.Application.Tests` 11.882 / 11.882 e build 0 erros (relato do implementador).
