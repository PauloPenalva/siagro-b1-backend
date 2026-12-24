# Verificação — GAC-1226 ajustes fiscais de venda, parte B (devolução do cliente e ajuste contábil)

Data: 23/12/2026. Branch `feature/gac-1226-fiscal-adjustments-part-b` nos dois repositórios: backend em `447bd65b`
(20 commits sobre `main`), frontend em `d7d5239` (5 commits sobre `main`). Plano:
`docs/superpowers/plans/2026-12-23-gac-1226-fiscal-adjustments-part-b.md`; desenho:
`docs/superpowers/specs/2026-12-21-gac-1226-fiscal-adjustments-design.md`.

## Resumo

A parte B acrescenta, só em SAPB1 e atrás da mesma chave "Ajustes fiscais" da parte A:

- a **devolução do cliente**: a NF-e de devolução que o próprio cliente emitiu. Vira uma nota de crédito no SAP com
  sequência externa (−2), com ou sem uma NF de origem citada;
- o **ajuste contábil**: um vínculo de cobertura sem nota (Kind 4), com motivo e referência contábil, que zera o saldo
  de uma entrega já apurada em definitivo.

Tudo rodou contra um SAP e um TaxPlus de mentira locais e contra cópias locais dos bancos. Resultado: **as regras de
negócio passaram**. Foram achados **5 defeitos**:

- 1 bloqueia o uso em tela de até ~1600 px com o menu aberto (D-2);
- 1 é dado histórico perdido (D-4, regra anterior à parte B);
- 1 é promessa de interface que o código não cumpre (D-1);
- 2 são cosméticos.

**A conferência na base SAP de teste real não foi feita**: espera a autorização do usuário (seção própria abaixo).

**Situação depois das ondas de correção** (backend `58d3d94a`, frontend `948be8c`; detalhes em "Reconferência das
correções (rodada final)", no fim):

| # | Situação |
|---|---|
| D-1 | corrigido e reconferido pelo contrato, pela carga e pela tela avulsa (esta depois do R-1) |
| D-2 | corrigido e reconferido |
| D-3 | corrigido e reconferido |
| D-4 | corrigido e reconferido |
| D-5 | corrigido e reconferido nos quatro campos (frontend `b85973e`, "R-1 corrigido") |
| R-1 | corrigido e reconferido: os três diálogos abrem, sem erro de `Form` no console (frontend `b85973e`) |

| Medida | Resultado |
|---|---|
| Build da solução (`dotnet build SiagroB1.sln`) | 0 erros, 504 avisos (parte A: 501; os 3 novos estão abaixo) |
| `SiagroB1.Application.Tests` | 12.101 / 12.101 (3 min 05 s) |
| `SiagroB1.Fiscal.Tests` | 456 / 456 |
| `yarn ts-typecheck` / `yarn lint` | sem erros |
| QUnit (unidade) | 1.104 / 1.105 |
| Cenários do plano (S1–S9) | 9 de 9 passaram |
| Itens das listas "Para conferir" (tarefas 13 e 14) | todos passaram, com 4 exceções: 3 com defeito (D-2, D-4, D-5) e 1 não feito (linha em SC) |
| Banco (concorrência e falhas) | (a), (b), (c) e (d) passaram |

Os avisos novos do build:

- `FiscalCoverageEdmTests.cs:208` e `FiscalCoverageEdmTests.cs:218` (`SiagroB1.Application.Tests/FiscalCoverage/`) — 2 avisos CS0618, uso de API obsoleta em teste;
- o terceiro não foi identificado.

A única falha do QUnit é "PaymentReleaseExportHelpers - linha do Excel ▶ cabeçalhos dos departamentos na ordem da
lista". É de outra funcionalidade: a parte B não toca nesse arquivo.

## Ambiente

- **Bancos** (todos locais, autenticação do Windows):

  | Banco | Uso |
  |---|---|
  | `IDX_SIAGRO_DEV_GAC1226FC` | dados do Siagro (empresa 0002 aponta para ele) |
  | `IDX_SIAGRO_COMMON_GAC1226FC` | usuários e empresas |
  | `STUB_SBO_GAC1226FC` | o SAP de mentira |
  | `STUB_INVONE_GAC1226FC` | o add-on fiscal de mentira |

  - Nenhuma migration pendente (a Web conferiu ao subir).
  - Os backups `_PRE_P2E2E.bak` são anteriores às migrations da parte A e não servem para restaurar. As cópias foram usadas como estavam, com os resíduos da parte A.
  - RCSI desligado nas cópias, como na produção.
- **Aplicativos**, todos rodados a partir do worktree do backend com `dotnet run --no-build`:

  | Aplicativo | Porta | Observação |
  |---|---|---|
  | Web | 50810 | `ASPNETCORE_ENVIRONMENT=Yokotobi-Development` |
  | Gateway | 50820 | `Yokotobi`; destinos do YARP trocados por variável de ambiente |
  | `ui5 serve` do frontend | 50880 | proxy para o Gateway |

  - Strings de conexão e `SAPB1__*` foram passadas por variável de ambiente, nunca editando o `appsettings`.
  - O lançador aborta se algum destino não for localhost.
  - Modo `Erp=SAPB1`. No fim, também `STANDALONE`.
- **SAP e TaxPlus de mentira**: um script Python em `127.0.0.1:50850`, `fake_sap3.py`, derivado do `fake_sap2.py` da parte A. O que mudou nele:
  - aceita esboço de nota de crédito com sequência −2 (`SequenceCode`, `SequenceSerial`, `SeriesString`, `SequenceModel` 39, `U_ChaveAcesso`) e recusa o esboço se faltar algum desses campos;
  - efetiva o esboço gravando `ORIN`/`RIN1` com `U_ChaveAcesso` e `TaxDate`;
  - para nota de terceiro, não grava a linha de processo da NF-e;
  - cancela a nota de crédito por `CreditNotes(n)/Cancel` (`CANCELED='Y'` + linha 'C');
  - modos de falha de uma vez só: `refuse_credit_draft`, `refuse_convert`, `convert_then_500` (o SAP lança a nota e responde 500), `slow_draft/<s>`, além dos da parte A.
- **O stub espelha as armadilhas do cadastro real**, a lição da conferência real da parte A:
  - utilizações **sem CFOP** nas devoluções. A 71 e a 9 ficaram sem `CFOPIIS`/`CFOPIOS` durante o teste, e o CFOP 1201 voltou do SAP;
  - preço com 6 casas;
  - depósito 02 com `DropShip='Y'` (coluna criada no stub só para o teste);
  - parceiro sem endereço de faturamento (`CRD1` vazio), que só foi semeado para o complemento da parte A (S8).
- **Chaves de acesso dos clientes**: geradas com o dígito verificador correto (módulo 11), com o CNPJ do cliente no
  stub, modelo 55, AAMM 2612, números 900101 a 900106. Uma chave com dígito errado, uma de outro CNPJ e uma de modelo 65
  serviram para os testes de recusa.
- **Usuário temporário** `e2epb` (perfil ADMIN, empresa 0002) no banco comum. Foi apagado no fim.
- **Sementes temporárias**, todas desfeitas e conferidas por SQL no fim:
  - `FiscalCoverageStartDate` passou a 01/05/2026 para alcançar as NFs da cópia e voltou a 01/12/2026;
  - chave "Ajustes fiscais" ligada; voltou a desligada, como estava;
  - colunas `ORIN.U_ChaveAcesso`, `ORIN.TaxDate` e `OWHS.DropShip` no stub, removidas;
  - CFOPs das utilizações 9/70 no stub, restaurados;
  - `CRD1` do C004587, apagado;
  - restrição de teste `CK_E2EPB_FAIL_STORE`, removida logo após o teste.

## Banco: concorrência, falhas e consultas (SQL Server)

| Item | Resultado | Evidência |
|---|---|---|
| (a) duas devoluções do cliente ao mesmo tempo, mesma chave | **passou** | veja abaixo |
| (b) dois ajustes contábeis ao mesmo tempo, mesma entrega | **passou** (texto genérico) | veja abaixo |
| (c) SAP recusa o esboço | **passou** | veja abaixo |
| (c) SAP recusa a efetivação | **passou** | veja abaixo |
| (c) SAP efetiva a nota e responde 500 | **passou** | veja abaixo |
| (c) banco falha depois da efetivação | **passou** | veja abaixo |
| (d) busca de entregas `OnlyFinalWithBalance` | **passou** | veja abaixo |
| (d) recusa do teto de 2.000 | **não forçada** | veja abaixo |
| Consultas novas (resumos e lista) | **passou** | veja abaixo |
| Sincronização, varredura, recuperação e conferência de chaves | **passou** | veja abaixo |

**(a) Mesma chave em paralelo**

- Chave 900104: uma devolução gravou (200, doc 000002533). A outra foi recusada (400): "Esta chave de acesso já está em outro documento (000002533)."
- Com o esboço atrasado em 3 s, chave 900105:
  - a 1ª gravou em 3.107 ms (doc 000002534);
  - a 2ª esperou a trava (applock) e recusou em 2.799 ms com o mesmo texto.
- Ficou um esboço por chave no SAP. A chamada ao SAP dentro da transação não travou a si mesma.

**(b) Ajustes contábeis em paralelo** (entrega 186406)

- Um gravou: link `F7AA5829`.
- O outro foi recusado em 48 ms com "Outra operação está em andamento neste documento. Tente novamente em instantes." É o texto genérico da trava do documento, não um texto próprio do ajuste. Observação, não defeito.
- A 3ª tentativa recebeu "não tem saldo a ajustar".

**(c) SAP recusa o esboço**

- Mensagem: "O SAP recusou: Recusa simulada do esboço…".
- Nada gravado no Siagro. O log `SAP_DOCUMENT_REQUESTS` registra CreateDraft com status Failed e o motivo.

**(c) SAP recusa a efetivação**

- O Siagro lê o esboço e o apaga (`DELETE Drafts(7559)`).
- O log registra CreateDraft OK, ConvertDraft Failed e DeleteDraft OK. Nada gravado no Siagro.

**(c) SAP efetiva a nota e responde 500**

- A compensação acha a nota 9113 pelo comentário e a cancela (9113 `CANCELED=Y`, mais a linha 9114 'C').
- O log grava "Nota de crédito 9113 cancelada ao desfazer a devolução do cliente."
- Mensagem ao usuário: "O SAP recusou: fake: falha simulada depois da efetivação". Observação: diz "recusou", mas o SAP lançou a nota e o Siagro a cancelou.

**(c) Banco falha depois da efetivação** (restrição CHECK temporária)

- Mensagem: "Não foi possível gravar a devolução do cliente depois de lançada no SAP. O Siagro tenta cancelar a nota de crédito: confira no SAP antes de registrar de novo."
- A nota 9115 foi cancelada (9116 'C') e o ConvertDraft ficou Unknown.
- Nada gravado no Siagro: 2.502 documentos, 353 títulos e 115 vínculos, os mesmos de antes.
- Observação: cada tentativa desfeita consome um número de `DOC_NUMBERS`. Os números 2527–2532 ficaram sem documento.

**(d) Busca de entregas** (`FiscalAdjustmentsSearchDeliveries`, HTTP 200 em todos)

| Cliente | Só definitivas com saldo | Sem filtro |
|---|---|---|
| C004702 | 454 ms (1 linha) | 423 ms (200 linhas) |
| C007044 | 159 ms (35 linhas) | 213 ms (173 linhas) |
| C020057 | 123 ms (7 linhas) | 226 ms (61 linhas) |
| C004587 | 99 ms (4 linhas) | 125 ms (27 linhas) |

- A recusa do teto de 2.000 não foi forçada: o maior cliente da cópia tem 35 entregas definitivas. O teto está coberto pelos testes de unidade.

**Consultas novas** (todas 200; nenhuma exceção de tradução de LINQ no log da Web, que só tem o ruído conhecido de `OPCH`/`OUSR` do stub)

| Consulta | Escopo | Tempo |
|---|---|---|
| `FiscalCoverageForContract` | contrato 00000496 (396 entregas) | 740 ms |
| `FiscalCoverageForContract` | contrato 00000281 (101 entregas) | 196 ms |
| `FiscalCoverageForContract` | contrato 00000341 (25 entregas, 9 vínculos) | 118 ms |
| `FiscalCoverageForLoad` | carga CG000026 | 111 ms |
| `FiscalCoverageForInvoice` | uma entrega | 77 ms |
| `FiscalCoverageForInvoice` | uma devolução do cliente | 114 ms |
| `FiscalAdjustmentsList` | sem filtro | 93 ms |
| `FiscalAdjustmentsList` | por contrato | 123 ms |
| `FiscalAdjustmentsList` | por nº do contrato do cliente | 117 ms |
| `FiscalAdjustmentsList` | só com saldo a ratear | 59 ms |

**Sincronização**

- "Sincronizar agora" inicial: criou 40 vínculos que faltavam, sem falha.
- As sincronizações seguintes (varredura, recuperação e conferência de chaves) rodaram com ajustes contábeis gravados, ou seja, com vínculos sem linha de nota, sem nenhuma "Falha na …" no log.
- Cancelamento das notas de crédito pelo stub: veja S5.

## Cenários do plano (passo 3, navegador, SAPB1 com o SAP de mentira)

| # | Cenário | Resultado |
|---|---|---|
| S1 | Devolução do cliente sem NF citada e sem rateio; rateio depois, com sinais + e − | **passou** |
| S2 | Devolução citando NF, rateada no ato | **passou** |
| S3 | Recusas: chave repetida, dígito errado, outro emitente, data antes da NF citada e outras | **passou** (via API; repetida também pela tela) |
| S4 | SAP recusa / falha depois da efetivação | **passou** (veja (c)) |
| S5 | Nota de crédito cancelada no SAP → a sincronização acompanha | **passou** (com o defeito D-4) |
| S6 | Ajuste contábil: zera o saldo; Estornar; cancelar a entrega; realocar | **passou** (com os defeitos D-1, D-2 e D-3) |
| S7 | "Informar Nota Fiscal" numa devolução fiscal | **passou** |
| S8 | Complemento e devolução fiscal própria da parte A iguais | **passou** |
| S9 | Chave desligada: botões somem; STANDALONE: nada novo | **passou** |

**S1**

- Documento 000002525: emitido pelo cliente, NF 000900101/1. A chave foi colada com pontos e espaços e foi aceita.
- Linha com utilização 71 e CFOP 1201, devolvido pelo SAP.
- Nota de crédito 9111: série externa 900101, série 1, modelo 39, `U_ChaveAcesso` e `TaxDate` preenchidos.
- Título FN000365: a receber, natureza devolução, R$ 2.000, sem contrato e sem compensação.
- Não há botão Cancelar no documento.
- Rateio feito depois, pela página do documento: −1.500 kg / −R$ 3.000 numa entrega e +500 / +R$ 1.000 em outra. Resposta "Rateio gravado."

**S2**

- Documento 000002526 cita a NF 5161: 2.000 kg / R$ 4.416,67, rateado no ato.
- Produto e Utilização viram só leitura.
- Nota de crédito 9112 com o comentário "DEV REF NF 5161.", utilização 9 e preço 2,208335.
- Título FN000366 compensado com o firme FN000246.
- O teto da recusa física da carga caiu de 30.000 para 28.000.

**S3** — todas as recusas devolveram 400, e nada foi gravado. Mensagens:

- "Esta chave de acesso já está em outro documento (…)."
- "dígito verificador não confere."
- "não é de uma nota emitida pelo cliente desta devolução."
- "O número e a série informados não conferem com a chave de acesso."
- Data futura, ou anterior ao início da cobertura: recusada.
- Data anterior à da NF citada: recusada.
- Modelo 65: recusado.
- Chave de 43 dígitos: recusada.
- "A NF 000005161 é de outro cliente."
- "A devolução passa do que resta da NF: 28.000,000 KG."
- Valor que não fecha com o preço de 6 casas: recusado.
- Rateio fora da faixa: recusado.

**S5** — as notas de crédito 9111 e 9112 foram canceladas no stub, e "Sincronizar agora" rodou:

- os documentos 2525 e 2526 passaram a Cancelado;
- os vínculos passaram a Estornado, com o motivo "NF cancelada";
- os títulos FN000365 e FN000366 foram cancelados;
- a compensação do firme FN000246 foi desfeita (liquidado 0, situação Aberto).

**S6**

- O diálogo da tela avulsa propõe o saldo da entrega.
- Ajuste gravado: na página do documento aparece "Ajuste contábil" com motivo e referência.
- Estornar → "Vínculo estornado."
- Pela linha da tabela Entregas do contrato 00000341, o diálogo abre já no par entrega/contrato.
- Quadro do contrato: Real 291.040 / Fiscal −1.000 / Ajustes contábeis 135.320 / Saldo 156.720. A regra Saldo = Real − Fiscal − Ajustes confere, também em R$.
- O ajuste estornado não aparece na lista do contrato.
- Cancelar a entrega 000000711: o aviso lista o ajuste contábil. Depois do cancelamento o vínculo fica Estornado com "Entrega cancelada".
- Realocar 1.000 kg para o contrato 00000477: o vínculo fica Estornado com "Entrega realocada".
- Na seção de cobertura da carga CG000026, o botão de linha grava o ajuste, e o quadro ganha a linha "Ajustes contábeis" com Saldo 0.

**S7**

- No documento de devolução fiscal própria 000002463 não aparece o botão "Informar Nota Fiscal".
- A API responde: "A devolução fiscal própria sai pela nota do SAP; a devolução emitida pelo cliente se registra em Ajustes fiscais de venda → Registrar devolução do cliente."

**S8**

- "Novo complemento" (cliente C004587, NF 2447, utilização 70, só valor, R$ 50): "Complemento emitido." Documento 000002535, esboço de NF de saída 7564, título FN000376.
- Antes do complemento, foi preciso semear o endereço de faturamento e os CFOPs de saída no stub, como na parte A. Sem isso: "Parceiro C004587 está sem UF no endereço de faturamento."
- Devolução fiscal própria (10 kg): documento 000002536, não emitido pelo cliente, esboço de nota de crédito 7565 baseado na NF, título FN000377.

**S9**

- Com a chave desligada pela tela "Integração SAP":
  - os 4 botões somem da tela de ajustes;
  - "Registrar devolução do cliente" e "Ajuste contábil" recusam com "Os ajustes fiscais não estão ligados.";
  - Ratear continua funcionando;
  - no contrato some o botão de linha, e a lista e o quadro continuam visíveis.
- Em STANDALONE, com as mesmas cópias:
  - a tela de ajustes mostra "Os ajustes fiscais não estão ligados nesta empresa.";
  - as ações recusam;
  - `FiscalCoverageForContract` devolve `Enabled=false`;
  - o contrato não tem a aba de cobertura nem nada do ajuste contábil.

### Listas "Para conferir" das tarefas 13 e 14

| Item | Resultado |
|---|---|
| Botão "Registrar devolução do cliente" (chave + ADMIN); filial da sessão pré-preenchida | passou |
| Value help da NF citada filtra `BranchCode` da filial; o filtro não vaza para "Nova devolução fiscal" da parte A | passou |
| Produto e Utilização só leitura com NF citada; colar a chave com pontos e espaços | passou |
| Rodapé do rateio "Total rateado / A ratear" com sinais; rateio misto + e − | passou |
| Tipo "Devolução do cliente" na lista; Ratear pela ação de linha da lista (parcial misto) | passou |
| Cancelar oculto no detalhe da devolução do cliente | passou |
| Data de emissão: data máxima = hoje | passou |
| `ariaLabelledBy` das tabelas aponta id existente | passou |
| Linha citada sem utilização recusada pelo diálogo, sem requisição | passou |
| Chave repetida pela tela | passou |
| Ícone de limpar da NF citada | **falhou** — D-5 |
| Linha citada em SC (fator de unidade) | **não feito**: a cópia só tem NF confirmada em KG |
| Botão "Ajuste contábil" na tela avulsa; busca por cliente; faixa do teto; escolha da entrega propõe kg/R$ | passou |
| Contrato: botão de linha, linha do quadro, lista de ajustes | passou (lista sem a entrega — D-3) |
| Carga: botão só com chave + permissão; quadro e vínculos | passou |
| Documento da entrega: vínculo "Ajuste contábil" e "Estornar vínculo" | passou em 1920 px; **falhou** em ≤ ~1600 px — D-2 |
| Formatter por `core:require` (`canAdjustAccountingRow`) | passou (os botões aparecem só nas definitivas com saldo) |
| Reabrir o diálogo do ajuste limpa a seleção anterior | **não conferido** à parte (o diálogo foi reaberto várias vezes sem sobra visível, mas sem teste dirigido) |

### Console e rede

Todos os erros de console das sessões (`shots/pb-console-errors.txt` na pasta de trabalho) se explicam:

- 400 e 500 provocados de propósito pelos testes de recusa (o 500 veio da trigger de teste descartada);
- 404 do servidor de desenvolvimento (`Component-preload`, i18n, lrep, cachebuster, `/market/module`);
- 401 antes do login;
- `PaymentConditions(-1)` 400 no diálogo de complemento, já conhecido da parte A.

Não há erro de JavaScript da aplicação.

## Defeitos encontrados

| # | Gravidade | Defeito |
|---|---|---|
| D-1 | dado errado (decidir) | O diálogo do ajuste contábil promete "Kg e R$ ficam dentro do saldo e com o mesmo sinal", mas ninguém confere |
| D-2 | bloqueia uso (≤ ~1600 px com menu aberto) | "Vínculos vigentes" do documento: coluna Motivo com largura 0 e "Estornar vínculo" fora da tela |
| D-3 | cosmético | Lista "Ajustes contábeis" do contrato não mostra a entrega |
| D-4 | dado errado (histórico) | Devolução do cliente cancelada pela sincronização perde a NF do cliente |
| D-5 | cosmético | Ícone "Anular" da NF citada limpa e abre o value help |

### D-1 — saldo e sinal do ajuste contábil não são conferidos

**Reprodução**

1. Em "Ajuste contábil" (tela avulsa), cliente C020057, escolher a entrega 186378. O saldo é 37.440 kg / R$ 80.808,00.
2. Trocar o kg para 40.000 e Gravar.

**Evidência**

- O ajuste gravou (link `467B3215`, 40.000 kg) e o saldo da entrega ficou negativo.
- Pela API, 50.000 kg / R$ 1 na entrega 186267 (saldo 47.320) também gravou, e o saldo ficou −2.680 kg.

**Causa provável**

- `AccountingAdjustmentDialog.fragment.xml:216` promete "Kg e R$ ficam dentro do saldo e com o mesmo sinal".
- `validateAccountingAdjustment` (`webapp/helpers/AccountingAdjustmentHelpers.ts:53-64`) só confere motivo, referência, número e "não ambos zero". O comentário diz que "O servidor confere o resto (definitiva, sinal, teto)".
- O servidor, por desenho, não confere sinal nem tamanho contra o saldo: `FiscalAccountingAdjustmentsCreateService.cs:16-17` e plano, linha 51.

**Decisão do usuário**: ou a regra é conferir, no diálogo ou no servidor, ou o texto do diálogo e o comentário precisam deixar de prometê-la.

### D-2 — "Vínculos vigentes" do documento inutilizável em tela de até ~1600 px

**Reprodução**

1. Janela de 1600×1000 com o menu lateral aberto.
2. Abrir o documento de uma entrega com ajuste contábil (000000701) e ir à aba "Cobertura fiscal".

**Evidência**

- A coluna Motivo fica com 0 px. O texto quebra letra a letra e a linha chega a 538 px de altura.
- O botão "Estornar vínculo" fica em x=1633, cortado pelo contêiner do ObjectPage (`overflow-x: hidden`), sem rolagem.
- A tabela vale para todos os vínculos, e é o único lugar para estornar um ajuste contábil.
- Em 1920 px cabe: Motivo com 72 px, linha com 106 px. Capturas `pb-11` (1600) e `pb-12` (1920).

**Causa provável**

- `webapp/view/salesInvoices/fragments/SalesInvoiceFiscalCoverage.fragment.xml:102-114`.
- A parte B acrescentou Motivo (sem largura) e Referência (10rem) a colunas de largura fixa que já somavam cerca de 93rem, mais do que a área de conteúdo.

### D-3 — lista "Ajustes contábeis" do contrato sem a entrega

**Evidência**

- A lista mostra Contrato, Carga, kg, R$, Motivo e Referência.
- Não mostra a NF ou entrega ajustada, que é justamente onde o ajuste se estorna (decisão do usuário: Estornar só na página do documento da entrega). Captura `pb-16`.

**Causa provável**: `webapp/view/salesContracts/fragments/SalesContractFiscalCoverage.fragment.xml:126-161`, colunas em 140-147.

### D-4 — devolução do cliente cancelada pela sincronização perde a NF do cliente

**Reprodução**: S5. Cancelar no SAP a nota de crédito da devolução do cliente e sincronizar.

**Evidência**

- Os documentos 2525 e 2526 ficam Cancelados, como deveriam.
- Mas também perdem número, série, chave de acesso, data de emissão e a marca "emitida pelo cliente".
- Na lista passam a aparecer como "Devolução fiscal" sem a NF citada. O histórico de qual NF do cliente foi devolvida se perde.

**Causa provável**: `SiagroB1.Application/Services/SalesInvoices/SalesInvoicesCancelService.cs:249-256`.

- Essa regra limpa os campos da NF de terceiro quando o SAP cancela a nota de crédito.
- É anterior à parte B (commit `3f22f4c7`, de 01/12) e não distingue a devolução do cliente da parte B.

### D-5 — "Anular" da NF citada também abre o value help

**Reprodução**: no diálogo "Registrar devolução do cliente" com NF citada, clicar no ícone "Anular" do campo NF citada.

**Evidência**: a NF é limpa, e o value help da NF abre em seguida. Captura `pb-21`.

**Causa provável**: `webapp/view/salesFiscalAdjustments/fragments/CustomerReturnDialog.fragment.xml:98-105`. O campo tem `valueHelpOnly="true"` e `showClearIcon="true"` ao mesmo tempo, e o clique no campo só de value help abre o diálogo.

### Observações (não defeitos)

- "Atualizar situação" numa devolução do cliente responde "a nota ainda não foi transmitida".
- A falha depois da efetivação aparece como "O SAP recusou".
- A trava do ajuste contábil usa o texto genérico do documento.
- `DOC_NUMBERS` pula um número a cada tentativa desfeita.
- O diálogo de estorno e o aviso de cancelamento usam o texto genérico de "NF" ou "rateio" para o ajuste contábil.
- `@odata.context` expõe a URL interna da Web (já existia antes).

## Não verificado

- **Linha citada em SC** (fator de unidade): nem a cópia nem o SAP de teste têm caminho para isso. Todas as linhas
  confirmadas da cópia estão em KG, e os oito itens que integram com o Siagro no SAP de teste vendem em KG
  (`NumInSale` 1). Veja S-4 da conferência real.
- **Recusa do teto de 2.000 da busca de entregas**: nenhum cliente da cópia chega perto (máximo de 35 definitivas). O teto está coberto por teste de unidade.
- **SEFAZ e TaxPlus reais**: a chave do cliente é conferida só na estrutura (veja a pergunta em aberto). Na conferência
  real, a devolução do cliente não chamou o TaxPlus nem a SEFAZ (`NfeStatus` 0).
- **Cancelamento no SAP acompanhado pela sincronização (R4) e D-4 com dado real**: depende de cancelar as notas de
  crédito no SAP, o que só o usuário faz. O código foi lido (veja a conferência real).
- **Sinais mistos no "Ratear" com dado real**: o cliente da NF 198241 tem uma só entrega rateável na cópia.

A conferência real no SAP de teste foi feita em 23/12/2026; está na seção "Conferência real no SAP de teste (parte B)",
no fim deste documento. Ela respondeu o CFOP gravado pelo SAP, o `OINM` do depósito de entrega direta e a numeração
externa aceita pela Service Layer real.

## Decisões registradas

- **`ContractStatementReportService` — sem mudança.**
  - A consulta (`SiagroB1.Reports/Services/ContractStatementReportService.cs:233-245`) filtra `i.SalesContractKey == key`.
  - A linha de documento só fiscal tem contrato nulo. Por isso o sinal de `FiscalReturn` nunca é alcançado, nem pela devolução própria nem pela do cliente.
  - `SalesReturnsReportService` continua listando só a devolução física (decisão do usuário; plano, linha 53).
- **Pergunta em aberto: conferência da chave pelo TaxPlus.**
  - A chave de acesso da devolução do cliente é conferida só na estrutura: 44 dígitos, dígito verificador, modelo 55, CNPJ do cliente, número/série e data. A conferência fica num ponto só (`CustomerTaxDocumentChecks.EnsureAsync`), com guarda de chave global (saídas e entradas).
  - Não consulta o TaxPlus, porque `GetDocumentByKeyAsync` só serve documento emitido pela própria empresa.
  - Se o usuário quiser a conferência no TaxPlus (ou na SEFAZ), a troca mexe só em `EnsureAsync`. A pergunta continua sem resposta (plano, linha 39).

## Onde está o material

Nada abaixo faz parte do repositório. A pasta de trabalho é temporária:
`C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\pb-e2e\`.

- `checklist.md`: passo a passo com ids, mensagens e tempos.
- `pids.txt`: processos iniciados e parados, sementes e restaurações.
- `run-pb.sh`: o lançador.
- `key.py`: o gerador de chaves.
- `q.py`: consultas SQL.
- `fakes\fake_sap3.py` e `fakes\requests.log`.
- Logs `web.log`, `gateway.log`, `web-sa.log` e `gateway-sa.log`.
- Saídas das suítes `s1-*.txt`.
- `shots\pb-01…pb-23` e `shots\pb-console-errors.txt`.

O que mostra cada captura:

| Capturas | Conteúdo |
|---|---|
| `pb-01` | diálogo da devolução do cliente |
| `pb-09` e `pb-14` | diálogo do ajuste contábil |
| `pb-11` e `pb-12` | seção de cobertura do documento com ajuste |
| `pb-15` e `pb-16` | seção de cobertura do contrato com ajuste |
| `pb-18` | seção de cobertura da carga com ajuste |

O relatório da tarefa fica em `.superpowers\sdd\2026-12-23-gac-1226-fiscal-adjustments-part-b\task-15-report.md`, no
worktree do backend. Essa pasta é ignorada pelo git, então este documento é a cópia versionada.

### Resíduos nas cópias locais

Só nas cópias `*_GAC1226FC` ficaram:

- os documentos 000002525–000002536 (2525 e 2526 cancelados);
- os títulos FN000365–FN000377;
- os vínculos e ajustes contábeis do teste;
- a entrega 000000711 cancelada;
- a realocação de 1.000 kg da entrega 186267 (contrato 00000341 → 00000477);
- as notas de crédito 9111–9120 no stub;
- os vínculos criados pela recuperação enquanto o início da cobertura estava em 01/05.

Reaproveitar essas cópias exige considerar esses dados.

## Reconferência das correções (rodada final)

Data: 23/12/2026. Medido em backend `58d3d94a` e frontend `948be8c` (branch `feature/gac-1226-fiscal-adjustments-part-b`
nos dois, HEADs conferidos antes de começar). Mesmo ambiente da verificação acima: mesmas cópias locais, `fake_sap3.py`
em `127.0.0.1:50850`, Web `:50810` (`Yokotobi-Development`, `Erp=SAPB1`), Gateway `:50820`, `ui5 serve` `:50880`. Strings
de conexão e `SAPB1__*` por variável de ambiente; as conexões da Web foram conferidas em `sys.dm_exec_sessions` (só as
cópias `*_GAC1226FC`). Nenhuma requisição saiu do localhost.

**Resultado: uma regressão bloqueante (R-1).** A correção do D-5 colocou um `HBox` dentro de `Form` com `ColumnLayout`
nos dois diálogos novos, e o UI5 recusa renderizar: "Registrar devolução do cliente", "Ajuste contábil" pela tela
avulsa e "Ratear" de uma devolução do cliente não abrem mais. O resto das correções passou.

### Suítes

| Suíte | Resultado |
|---|---|
| `dotnet test SiagroB1.Application.Tests` (com build) | 12.107 / 12.107 (3 min 04 s), build 0 erros |
| `yarn ts-typecheck` | sem erros |
| `yarn lint` | sem erros ("expression bindings ok") |
| QUnit (unidade) | 1.116 / 1.117; a falha é a conhecida `PaymentReleaseExportHelpers - linha do Excel ▶ cabeçalhos dos departamentos na ordem da lista` |

### Itens

| Item | Resultado |
|---|---|
| D-2/F-1 — "Vínculos vigentes" em 1280/1440/1600/1920 × menu aberto/fechado, com e sem ajuste | **passou** |
| D-2/F-1 — estornar um ajuste contábil em 1440 px com o menu aberto | **passou** |
| D-1/F-2 — dica nova; acima do saldo pede confirmação; "Não" mantém o diálogo e não grava; "Sim" grava | **passou** (modo par: contrato e carga) |
| D-1/F-2 — sinal oposto só no R$; igual ao saldo sem pergunta; duplo clique = 1 confirmação e 1 vínculo | **passou** (modo par) |
| D-1/F-2 — pela tela avulsa (modo busca) | **falhou**: o diálogo não abre (R-1) |
| D-5/F-3 — os quatro campos com botão X | **falhou**: os diálogos não abrem (R-1) |
| D-3/F-5 — lista "Ajustes contábeis" do contrato com a NF como link | **passou** |
| F-4 — nota do Saldo da carga com ajuste; carga sem ajuste | **passou** |
| F-6 — contrato e carga sem permissão / com a chave desligada | **passou** |
| F-6 — value help de cliente do ajuste com inativo | **não feito**: o diálogo não abre no modo busca (R-1) e o stub não tem cliente inativo |
| F-7 — linha em SC | **não feito**: depende do diálogo da devolução do cliente (R-1), e a cópia não tem NF em unidade ≠ KG |
| D-4 — S5 de novo | **passou** |
| D-4 — devolução física com nota do cliente informada, cancelada pelo SAP | **não feito** no navegador (sem o cenário pronto); coberto pelo teste `SapInvoiceSyncSalesReturnTests.Customer_note_credit_memo_cancelled_in_sap_clears_the_informed_note_and_cancels_the_return`, verde na suíte |
| M-1 — busca por cliente com produto, "mesmo produto" desligado | **passou** |
| M-2 — busca por cliente sem permissão → 403; por documento/linha → resultados | **passou** (API pelo Gateway com a sessão do usuário) |
| Sondagem de concorrência (chaves diferentes, esboço lento) | informação, veja abaixo |
| S1 | **passou pela API**; pela tela não dá (R-1) |
| S2 | **passou pela API**; pela tela não dá (R-1) |
| S6 | **passou** pela seção da carga e pela linha do contrato; pela tela avulsa não dá (R-1) |
| S8 | **passou** ("Novo complemento" pelo diálogo da parte A) |
| S9 | **passou** |
| Console e rede | só o R-1 e ruído conhecido, veja abaixo |

**D-2/F-1** — documentos 000000701 (entrega 186378, com ajuste contábil) e 000002442 (NF 198241, sem ajuste). Medido
pela largura real da tabela, no navegador:

| Janela | Menu | Tabela | Colunas em pop-in (com ajuste) | Sem ajuste |
|---|---|---|---|---|
| 1280 | aberto | 960 px | Carga, Tipo, Origem, Criado, Lançamento contábil | Carga, Tipo, Origem, Criado |
| 1280 | fechado | 1.152 px | Origem, Criado, Lançamento contábil | Origem, Criado |
| 1440 | aberto | 1.120 px | Origem, Criado, Lançamento contábil | Origem, Criado |
| 1440 | fechado | 1.312 px | Origem, Criado, Lançamento contábil | Origem, Criado |
| 1600 | aberto | 1.280 px | Origem, Criado, Lançamento contábil | Origem, Criado |
| 1600 | fechado | 1.440 px | Lançamento contábil | nenhuma (10 colunas, como a parte A) |
| 1920 | aberto | 1.568 px | Lançamento contábil | nenhuma |
| 1920 | fechado | 1.760 px | nenhuma (11 colunas) | nenhuma |

- Em todas as 16 combinações, "Estornar vínculo" fica dentro da tela e recebe o clique (`elementFromPoint` cai no botão).
- Nenhuma coluna com 0 px, e a linha tem 41 a 58 px (antes, 538 px).
- O pop-in lê como rótulo + valor em bloco, por exemplo: "Origem: Manual / Criado: e2epb em 23/12/2026 17:24 /
  Lançamento contábil: E2E parte B S6: quebra definitiva aceita / Ref.: LC-E2E-S6b".
- Sem ajuste, a coluna "Lançamento contábil" não existe. Em 1600 com o menu fechado e em 1920 a tabela tem as 10
  colunas da parte A, como em `pb-12`. Abaixo disso, Origem e Criado descem para a linha.
- Com o usuário sem permissão de ajustes, o documento com ajuste mostra a coluna, sem botão de estorno.
- Estorno em 1440 com o menu aberto: botão em x=1252–1367 → diálogo → "Vínculo estornado."; o vínculo passa à tabela dos
  estornados com o motivo digitado.
- Capturas: `f1-adj-*`, `f1-normal-*`, `f1-reverse-dialog-1440-menu`, `f1-after-reverse-1440-menu`, `f1-noadj-doc-701`.

**D-1/F-2** (contrato 00000341, botão de linha; e carga CG000026):

- A dica diz "Proposta: o saldo do par, com o sinal. Se kg ou R$ passarem do saldo ou tiverem o sinal oposto, o Siagro
  pede confirmação."
- kg 40.000 contra saldo 37.440: "kg: 40.000 kg passa do saldo de 37.440 kg. Gravar mesmo assim?". "Não": o diálogo
  continua aberto e nenhuma linha nova em `FISCAL_COVERAGE_LINKS`.
- R$ −80.808,00 com kg igual ao saldo: "R$: R$ -80.808,00 tem o sinal oposto ao do saldo (R$ 80.808,00)." Só o R$.
- Duplo clique em Gravar, mais um terceiro clique, com 40.000 kg: uma confirmação só. "Sim" → "Ajuste contábil
  gravado." e um vínculo só (`34597BE2`).
- Entrega 186149, igual ao saldo (47.880 / R$ 103.341,00): gravou sem pergunta e o saldo foi a 0.
- Pela carga, saldo negativo (−83.600 / R$ −40.491,00): gravou sem pergunta. Mesmo sinal do saldo.

**D-3/F-5** — no contrato 00000341, a 1ª coluna da lista é "NF", com "186378" como link, e abre o documento
000000701. Os ajustes estornados (`F7AA5829`, `52E3AC8B`, `467B3215`) não aparecem. Depois de estornar o único vigente,
a lista some (`visible=false`, 0 itens), e o quadro perde a linha "Ajustes contábeis". Com dois ajustes novos, a
lista volta com as duas NFs. Quadro: Real 242.160 − Fiscal (−10) − Ajustes 87.880 = Saldo 154.290; em R$, 522.662 + 20
− 184.149 = 338.533.

**F-4** — carga CG000026:

- Antes de refazer o ajuste: Saldo −83.600 e a nota "Quebra: 83.600 kg."
- Depois do ajuste pelo botão da linha: aparece a linha "Ajustes contábeis −83.600 / R$ −40.491,00", Saldo 0, e a nota
  continua "Quebra: 83.600 kg.", que é a divergência de antes do ajuste.
- Cargas sem ajuste (T15-M3, CG000027) não têm nota nem linha de ajuste. A fórmula com ajuste 0 é a de antes.
- Capturas: `f4-load-CG000026-board`, `s6-f4-load-board-after`, `f4-load-no-adjustment`.

**F-6**

- Usuário sem a permissão de ajustes, só com `FISCAL_COVERAGE_MANAGE`: a tabela Entregas do contrato tem 8 colunas, e a
  coluna do botão fica oculta. Com a chave desligada, o mesmo acontece para o usuário com permissão.
- Carga sem ajuste vigente: "Vínculos" sem Motivo/Referência. Com ajuste vigente, as duas colunas aparecem.
- Capturas: `f6-noadj-contract-deliveries`, `f6-load-CG000026-links`.

**D-4** (S5 repetido)

1. Duas devoluções do cliente registradas pela API: 000002537 (NF 900111, sem citar) e 000002538 (NF 900112, citando
   a NF 5161, rateada −100 kg / R$ −220,83).
2. As notas de crédito 9121 e 9122 foram canceladas no SAP de mentira, e "Sincronizar agora" rodou.
3. Os dois documentos passaram a Cancelado e **mantêm** número (000900111/000900112), série 1, chave, data 23/12/2026,
   a marca de emitido pelo cliente, utilização e CFOP 1201.
4. A lista mostra os dois como "Devolução do cliente … Cancelada", e a 000002538 com a NF citada 000005161.
5. O vínculo passou a Estornado ("NF cancelada"). Os títulos FN000378 e FN000379 foram cancelados, e a compensação do
   firme FN000246 foi desfeita (liquidado 220,83 → 0, situação Aberto).
6. Documento cancelado aberto: sem botão Cancelar. `SalesInvoicesCancel` e `SalesInvoicesCancelNfe` respondem 400
   "Documento já está cancelado."
7. A mesma NF do cliente (900111, mesma chave) registrou de novo: documento 000002539, nota de crédito 9125.
8. O filtro do value help da NF citada (`InvoiceType eq 'Normal' and InvoiceStatus eq 'Confirmed' …`, rodado pela API)
   não traz 2537/2538. O diálogo em si não abre (R-1).
9. Guarda da recusa física da carga T15-L7 (NF 5161, 30.000 kg): com 2526 e 2538 canceladas, o recusável é 30.000. Uma
   devolução do cliente nova citando a 5161 com 50 kg (000002540) baixa para 29.950. A cancelada não conta.

**M-1** — busca por cliente C004702, que tem 4 produtos, com "mesmo produto" desligado durante o teste:

- com P000802: 84 entregas, todas P000802, conferido por SQL nas chaves devolvidas;
- com P013510: 6 entregas, todas P013510;
- sem produto: 200 entregas (teto da busca sem "só definitivas").

**M-2** — pelo Gateway, com a sessão do usuário sem permissão:

- só com `CardCode`, com ou sem produto: 403, valor "Você não tem permissão para ajustes fiscais.";
- `Key` de uma devolução do cliente: 200 (61 entregas);
- `OriginItemKey` da linha da NF 5161: 200 (61 entregas);
- sem caminho algum: 400 "Informe o documento de ajuste, a linha da NF citada ou o cliente.";
- o mesmo usuário não vê os 4 botões da tela de ajustes.

O diálogo da parte A da página da carga não foi aberto com esse usuário: a conferência ficou na API.

**S8** — "Novo complemento" pelo diálogo da parte A:

- C004587, NF 198301, utilização 70, só valor, R$ 50: documento 000002549, esboço 7576, título FN000390;
- o diálogo da parte A abre normalmente;
- precisou do mesmo seed do stub (CRD1 e CFOP de saída da 70), desfeito.

**S9** — chave desligada, página recarregada:

- a tela de ajustes mostra só Iniciar/Limpar/Ajustar filtros;
- `FiscalAdjustmentsRegisterCustomerReturn` e `FiscalAccountingAdjustmentsCreate`, com corpo completo, respondem 400
  "Os ajustes fiscais não estão ligados.";
- no contrato, a lista e o quadro de ajustes continuam e a coluna do botão some.

Observação: com corpo incompleto, a validação do controller vem antes da chave ("Data de emissão inválida.", "Informe
a entrega.").

### Defeitos novos e remanescentes

| # | Gravidade | Defeito |
|---|---|---|
| R-1 | **bloqueia uso** (regressão da correção do D-5) | "Registrar devolução do cliente", "Ajuste contábil" pela tela avulsa e "Ratear" de devolução do cliente não abrem |
| R-2 | menor, anterior à parte B | Tabela "Saldo da NF" do documento cortada em janela estreita; "Vincular saldo" fora da tela |

#### R-1 — os diálogos novos não abrem

**Reprodução**

1. Recarregar a página de "Ajustes fiscais de venda" (chave ligada, usuário ADMIN).
2. Clicar em "Ajuste contábil" ou em "Registrar devolução do cliente". Ou, na lista, clicar na ação "Ratear" da linha de
   uma devolução do cliente (000002534).

**Evidência**

- Nenhum diálogo abre e nada avisa o usuário.
- O console registra `Uncaught (in promise) Error: Element sap.m.HBox#__hbox1 is not a valid Form content! Only use
  valid content in Element sap.ui.layout.form.ColumnLayout#__layout1`. A pilha termina em
  `AccountingAdjustmentDialog.js:174` (`open`) e em `CustomerReturnDialog.js:196` (`open`).
- Pelo contrato e pela carga (modo par), o "Ajuste contábil" abre, porque o `Form` da busca está invisível e não é
  renderizado.
- Capturas: `r1-fresh-load-no-dialogs`, `r1-customer-return-button-no-dialog`; console em `pb2-console-errors.txt`.

**Consequências**

- Não há como registrar uma devolução do cliente pela tela, nem ratear uma já registrada.
- O ajuste contábil só sai pelos botões de linha do contrato e da carga.
- D-5/F-3, o modo busca do F-2, o cliente inativo do F-6 e o F-7 ficam sem conferência no navegador.

**Causa provável**

- `webapp/view/salesFiscalAdjustments/fragments/CustomerReturnDialog.fragment.xml:100` e `:222` (commit `948be8c`).
- `webapp/view/salesFiscalAdjustments/fragments/AccountingAdjustmentDialog.fragment.xml:51` e `:76` (commit `f73802d`).
- O `HBox` (Input + botão X) foi posto em `<f:fields>` de um `FormElement` de `Form` com `ColumnLayout`. O layout só
  aceita conteúdo de formulário válido, e o `HBox` não é.
- Os testes não pegam: não há teste que abra esses diálogos.

#### R-2 — "Saldo da NF" cortada em janela estreita

**Reprodução**: documento 000000701 ou 000002442, aba Cobertura fiscal, janela de 1280 px (menu aberto ou fechado) ou
de 1440 px com o menu aberto.

**Evidência**

- O contêiner do ObjectPage tem `scrollWidth` 1.320–1.336 px para `clientWidth` 1.024–1.216 px.
- Em 1280 com o menu aberto, a tabela vai até x=1561, e o botão "Vincular saldo" fica em x=1425–1528, fora da tela.
- Captura `f1-adj-1280-menu-saldo-da-nf`.

**Causa provável**: `webapp/view/salesInvoices/fragments/SalesInvoiceFiscalCoverage.fragment.xml:59-66`. As colunas de
largura fixa somam 80rem, sem pop-in. É a tabela da parte A, sem mudança nesta branch; o relatório da correção já a
apontava.

### Observações

- Em 1920 com o menu aberto, "Lançamento contábil" vai para o pop-in, embora a tabela (1.568 px) caiba nas 97rem
  (1.552 px). O degrau de 1600 px é um pouco alto. Cosmético.
- O detalhe da devolução do cliente mostra "Tipo: Devolução fiscal", e a lista mostra "Devolução do cliente".
- `HEAD /odata/` responde 405 ao abrir o app. O 401 só aparece antes do login. É ruído do modelo OData pelo proxy de
  desenvolvimento.

### Sondagem de concorrência (para decisão)

Duas "registrar devolução do cliente" com chaves **diferentes**, do mesmo cliente, a segunda 300 ms depois da
primeira, com o esboço do SAP de mentira atrasado.

**Esboço com 5 s**

- A 1ª gravou em 5.390 ms.
- A 2ª **esperou e gravou**, em 10.172 ms. O log do SAP de mentira mostra o esboço dela começando só depois que a 1ª
  efetivou (18:31:54,27 contra 54,19).

**Esboço com 20 s**

- A 1ª gravou em 20.365 ms; a 2ª em 40.384 ms, também com sucesso.
- Com três ao mesmo tempo: 20.414 ms, 40.529 ms e 40.225 ms, as três com sucesso. Depois da 1ª, a 2ª e a 3ª correram
  juntas.

**O que segura a 2ª**

- Não é a trava da chave (`sp_getapplock` é por chave).
- É a conferência de chave já usada, que fica em `LCK_M_S` sobre a linha que a 1ª inseriu em `SALES_INVOICES`
  (`SELECT TOP(1) … WHERE ChaveNFe = @accessKey AND InvoiceStatus <> 2`). A transação da 1ª fica aberta durante a
  chamada ao SAP, e a cópia está sem RCSI, como a produção.
- O usuário só vê a espera. Não houve 500 nem mensagem.
- Com o esboço acima de 30 s, quem estoura é a própria chamada ao SAP: a 1ª respondeu em 30.090 ms 400 "O SAP não
  confirmou o lançamento da nota de crédito da devolução do cliente. Nada foi gravado no Siagro: confira no SAP se a
  nota de crédito existe antes de registrar de novo."
- Nesse caso o número 000002543 ficou sem documento, e o esboço pode sobrar no SAP.
- Não houve espera por trava acima do tempo de comando de 30 s, porque a chamada ao SAP estoura antes.

### Processos, sementes e resíduos

- **Processos**, todos iniciados nesta rodada e parados por PID (lista em `pb-e2e2\pids.txt`):
  - `ui5 serve` do QUnit 79260, porta 50881;
  - SAP de mentira 69876 (pai 70632);
  - Web 76852 (pai 76000);
  - Gateway 80076 (pai 15312);
  - `ui5 serve` 75832.

  Portas 50810, 50820, 50850, 50880 e 50881 livres no fim, e navegador fechado.
- **Sementes**, todas desfeitas e conferidas por SQL:
  - no stub: colunas `ORIN.U_ChaveAcesso`/`TaxDate` e `OWHS.DropShip` (removidas), CFOPs de entrada da 9/70 (de volta a
    5101/6101), CFOP de saída da 70 (de volta a nulo), CRD1 do C004587 (apagado);
  - no app: `FiscalCoverageStartDate` voltou a 01/12/2026, a chave "Ajustes fiscais" voltou a desligada e
    `CoverageRequireSameItem` voltou a ligado;
  - no banco comum: usuários `e2epb` (ADMIN) e `e2enoadj`, mais papel e perfil `E2E_NOADJ` (só
    `FISCAL_COVERAGE_MANAGE`), todos apagados (0 linhas, nenhuma sessão órfã).
- **Resíduos novos**, só nas cópias `*_GAC1226FC`:
  - documentos 000002537–000002549 (2537 e 2538 cancelados; 2543 é número sem documento);
  - títulos FN000378–FN000390;
  - notas de crédito 9121–9133 no stub (9121/9122 canceladas);
  - ajustes contábeis `34597BE2` (186378, 40.000 kg) e o da 186149 (47.880 kg);
  - o ajuste da carga CG000026 refeito: `68A161C9` estornado e um novo no lugar;
  - `C3BF74B3` estornado.
- **Material**: `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\pb-e2e2\`, pasta temporária:
  - `checklist.md`, `pids.txt`;
  - saídas `a-app.txt`, `a-tsc.txt`, `a-lint.txt`, `a-qunit.txt`;
  - `shots\` (capturas, `pb2-console-errors.txt`, `pb2-network.txt`);
  - `fakes\requests.log`.

### R-1 corrigido

Data: 23/12/2026. Frontend `b85973e` (sobre `948be8c`), backend `6016fd3c` (código igual ao `58d3d94a`). Mesmo
ambiente da rodada final: as mesmas cópias `*_GAC1226FC`, `fake_sap3.py` em `127.0.0.1:50850`, Web `:50810`
(`Yokotobi-Development`, `Erp=SAPB1`), Gateway `:50820`, `ui5 serve` `:50880`. As conexões da Web foram conferidas em
`sys.dm_exec_sessions`: só as cópias. Nenhuma requisição saiu do localhost.

**A correção.** O Input e o botão X deixaram de ficar dentro de um `HBox` e viraram dois campos irmãos do mesmo
`FormElement`, cada um com `ColumnElementData`. O botão ocupa 2 células (rótulo em cima) ou 1 (rótulo ao lado). As
células do Input dependem da mesma condição da visibilidade do botão: 10/7 com o botão, 12/8 sem ele. Assim, sem a
chave, o Input volta à largura toda e não sobra buraco. O comportamento do F-3 não mudou: sem `showClearIcon`, o X só
aparece com a chave preenchida e usa os mesmos handlers e tooltips. Nenhum outro fragmento de `d7d5239..948be8c` pôs
controle que não é de formulário dentro de `FormElement`: os `VBox` novos ficam em células de tabela.

**Proteção automática.** O QUnit novo `test/unit/view/FiscalAdjustmentDialogFragments.qunit.ts` segue o padrão de
`DistributionRuleFragments.qunit.ts`. Ele carrega os dois fragmentos e confere que todo campo de `FormElement` é
`IFormContent`. Com os fragmentos do `948be8c` falha nos dois casos (1.116/1.119); com a correção passa.

| Suíte | Resultado |
|---|---|
| `yarn ts-typecheck` | sem erros |
| `yarn lint` | sem erros ("expression bindings ok") |
| QUnit (unidade) | 1.118 / 1.119 (+2 testes novos); a falha é a conhecida `PaymentReleaseExportHelpers ▶ cabeçalhos dos departamentos na ordem da lista` |
| `ui5lint` nos dois fragmentos | só o aviso antigo de `valueHelpOnly` obsoleto, que já existia em todo o projeto |

| Item | Resultado |
|---|---|
| "Registrar devolução do cliente" abre (tela avulsa) | **passou** |
| "Ajuste contábil" abre pela tela avulsa (modo busca) | **passou** |
| "Ratear" de devolução do cliente abre (página do documento 000002550) | **passou** |
| "Ajuste contábil" em modo par pelo contrato 00000341 | **passou** (abre no par, só leitura) |
| Console: sem "not a valid Form content" e sem erro novo | **passou** (só o ruído conhecido do servidor de desenvolvimento) |
| D-5/F-3 — NF citada: sem ícone no campo; X só com a NF; o X limpa a NF, a linha, o produto, a utilização e as 61 entregas buscadas; produto e utilização voltam a ser editáveis; o value help não abre | **passou** |
| D-5/F-3 — contrato da devolução: X só com o contrato; depois de limpar, a busca vai sem `SalesContractKey`; o value help não abre | **passou** |
| D-5/F-3 — produto do ajuste: o X limpa código e nome; a busca seguinte vai sem `ItemCode` | **passou** |
| D-5/F-3 — contrato do ajuste: o X limpa chave e código; a busca seguinte vai só com `CardCode` e `OnlyFinalWithBalance` | **passou** |
| D-5/F-3 — layout em 1280 e em 1920 px: Input e X alinhados; sem o X, o Input volta à largura toda | **passou**; veja a observação sobre o texto da NF citada |
| F-2 modo busca — dica nova | **passou** |
| F-2 modo busca — 1.500 kg com saldo de 1.000 pede confirmação ("kg: 1.500 kg passa do saldo de 1.000 kg.") | **passou** |
| F-2 modo busca — "Não" mantém o diálogo e não grava | **passou** |
| F-2 modo busca — "Sim" grava um único vínculo (`0A6CF2D0`, entrega 186267 / contrato 00000477) | **passou** |
| S1 pela tela — doc 000002550, NF 000900122, sem NF citada; nota de crédito 9134 com a chave; "Ratear" com −150/−300 e +50/+100 → "Rateio gravado." (dois vínculos Kind 3 ativos) | **passou** |
| S2 pela tela — doc 000002551, NF 000900123, cita a NF 5161 e rateia −10 kg / −R$ 22,08 no ato; nota de crédito 9135, utilização 9, CFOP 1201 | **passou** |
| F-6 — cliente inativo no value help do ajuste contábil | **passou**: o C999999 foi marcado `frozenFor='Y'` no stub e aparece na lista; a marca foi desfeita |
| F-7 — linha da NF citada em unidade ≠ KG | **não feito**: a cópia não tem NF em outra unidade, e criar uma não sai barato |

**Observações**

- Com o X visível, o Input da NF citada perde cerca de 17% da largura. O texto "NF 000005161 (documento 000002411)"
  fica cortado no fim, em 1280 e em 1920 px. A informação completa continua no value help e nos campos só leitura
  abaixo. Cosmético.
- No "Ratear" e na busca da devolução, as colunas "Saldo kg" e "Saldo R$" vêm vazias para as entregas listadas: o
  servidor não manda saldo fora de `OnlyFinalWithBalance`. Não investigado, e anterior a esta correção.
- No "Ajuste contábil" em 1920 px, a busca fica em 2 colunas e o terceiro grupo (Nº NF, Documento) desce. É o layout
  que já existia.

**Processos, sementes e resíduos**

- Processos iniciados nesta rodada e parados por PID (lista em `pb-e2e3\pids.txt`):
  - `ui5 serve` do QUnit 65168;
  - SAP de mentira 73548 (pai 65976);
  - Web 44380 (pai 66412);
  - Gateway 79352 (pai 54224);
  - `ui5 serve` 77660.

  Portas 50810, 50820, 50850, 50880 e 50881 livres no fim, e o navegador foi fechado.
- Sementes, todas desfeitas e conferidas por SQL:
  - no stub: colunas `ORIN.U_ChaveAcesso`/`TaxDate` e `OWHS.DropShip` (removidas), CFOPs de entrada da 9/70 (de volta
    a 5101/6101), `OCRD.frozenFor` do C999999 (de volta a `N`);
  - no app: `FiscalCoverageStartDate` voltou a 01/12/2026, e a chave "Ajustes fiscais" voltou a desligada;
  - no banco comum: os usuários `e2epb` e `e2enoadj` e o papel/perfil `E2E_NOADJ` foram apagados (0 linhas, nenhuma
    sessão órfã).
- Resíduos novos, só nas cópias: documentos 000002550 e 000002551, notas de crédito 9134 e 9135 no stub, e o ajuste
  contábil `0A6CF2D0`.
- Material em `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\pb-e2e3\`: `shots\` (24 capturas
  e `pb3-console.txt`), `pids.txt`, `qunit.txt`, `qunit-red.txt`.

### Índice da chave de acesso (I-1)

Data: 23/12/2026. A decisão sobre a sondagem de concorrência foi criar migrations de índice. A medição foi feita só
em SQL, sem a aplicação, na cópia `IDX_SIAGRO_DEV_GAC1226FC` (2.520 linhas em `SALES_INVOICES`, 1.359 sem chave,
sem RCSI).

**Como foi medido.** A sessão 1 abre uma transação e insere uma linha em `SALES_INVOICES` com a chave A (ou o número
A), sem commit. A sessão 2 roda, com `SET LOCK_TIMEOUT 3000`, o SQL que o EF gera (tirado com `ToQueryString`) com a
chave B (ou o número B), parametrizado por `sp_executesql`. No fim, rollback: nenhuma linha de teste sobrou.

| Consulta da sessão 2 | Antes | Depois |
|---|---|---|
| chave já usada, com o documento ignorado (`ChaveNFe = @accessKey AND [Key] <> @ignore AND (InvoiceStatus <> 2 OR IS NULL)`) | 3.025 ms, erro 1222 (Clustered Index Seek em faixas de `[Key]`, na prática uma varredura) | 1 ms, Index Seek em `IX_SALES_INVOICES_ChaveNFe` |
| chave já usada, sem o documento ignorado | 3.024 ms, erro 1222 (Clustered Index Scan) | 1 ms, Index Seek |
| número livre da criação (`EXISTS … InvoiceNumber = @c`) | 3.019 ms, erro 1222 (Clustered Index Scan) | 1 ms, Index Seek em `IX_SALES_INVOICES_InvoiceNumber` |
| mesma chave A | 3.022 ms, erro 1222 | 3.013 ms, erro 1222. Continua esperando de propósito: é a trava de unicidade |

**Por que são dois índices.** Na mesma transação da devolução do cliente, depois da conferência da chave,
`SalesInvoicesCreateService` confere se o número gerado está livre (`AnyAsync` por `InvoiceNumber`). Sem índice,
essa conferência também para na linha da outra devolução. Corrigida só a chave, a fila continuaria no mesmo lugar.

**O formato.**

- `IX_SALES_INVOICES_ChaveNFe` é filtrado por `[ChaveNFe] IS NOT NULL`. O plano real mostrou que o SQL Server usa o
  filtro com a chave parametrizada, com e sem o documento ignorado. Metade das linhas fica de fora (104 KB na
  cópia). A forma sem filtro não foi medida.
- `IX_SALES_INVOICES_InvoiceNumber` não tem filtro.
- Nenhum dos dois é único. A cópia já tem 4 chaves repetidas em documentos antigos, a numeração aceita número
  digitado, e um índice único derrubaria a migration no deploy.
- Tempo de criação na cópia: 37 ms e 20 ms. As duas migrations foram aplicadas com `dotnet ef database update
  --connection` apontando para a cópia.

**O que continua.**

- A mesma chave em paralelo espera, como deve.
- `PURCHASE_INVOICES` já tinha o índice único filtrado da chave, e ele casa com a consulta: com hint, 1 ms sem espera.
  Mesmo assim, com 23 linhas o otimizador prefere varrer a tabela. Com uma entrada não gravada na sessão 1, a metade
  "entrada" da conferência esperou 3.018 ms. Isso só acontece com um Documento de Entrada sendo gravado ao mesmo
  tempo, e o otimizador tende a buscar pelo índice quando a tabela cresce. Nada foi mudado.
- A sondagem pela aplicação (duas devoluções com o SAP de mentira lento) **não foi refeita**, porque exige refazer as
  sementes da rodada final. Outras leituras dentro da transação (confirmação, rateio, título) não foram medidas.
  - O número vem de `DOC_NUMBERS` numa conexão Dapper à parte, em autocommit, e não segura trava.
- Material em `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\idx\`: `probe.py`, `number.py`,
  `purchase.py`, saídas `before.txt`, `filtered.txt`, `after.txt`, `after2.txt`, `number-before.txt`,
  `number-after.txt`, `purchase.txt`.

## Conferência real no SAP de teste (parte B)

Feita em 23/12/2026, com autorização do usuário ("pode fazer a conferência real no SAP de teste"). O app rodou do
branch `feature/gac-1226-fiscal-adjustments-part-b` (backend 2f5b78f8, frontend b85973e), em modo `Erp=SAPB1`, sobre as
cópias locais da parte A. Todas as escritas no SAP saíram dos fluxos do próprio app. Da minha parte, só houve leitura
(GET na Service Layer e SELECT).

### Prova de ambiente (só nomes)

- Siagro: `localhost`, bancos `IDX_SIAGRO_DEV_GAC1226FC_REAL` e `IDX_SIAGRO_COMMON_GAC1226FC_REAL`.
  - `sys.dm_exec_sessions` da Web só nessas duas cópias.
  - "Nenhuma migration pendente". As migrations `AddSalesInvoiceAccessKeyIndex` e `AddSalesInvoiceNumberIndex` foram
    aplicadas na cópia DEV com `--connection` explícito.
- SAP, configuração efetiva lida do lançador e do log de subida da Web (senhas mascaradas):
  - `ConnectionStrings:SapDB` → `SBO_YOKOTOBI_YJ_TST`; `SapCommon` → `SBO-COMMON`; `SapFiscalAddonDB` → `DBInvOne`;
  - `SAPB1:CompanyDB` = `SBO_YOKOTOBI_YJ_TST`.
- Por SQL: `db_name()` = `SBO_YOKOTOBI_YJ_TST`; `OADM.CompnyName` "Z261117 Empresa Teste" (PriceDec 6, SumDec 2, QtyDec 4).
- Pela Service Layer: `CompanyService_GetAdminInfo` → "Z261117 Empresa Teste".
- O gateway de produção não foi chamado. A Web e o Gateway rodaram em portas próprias (51010, 51020) e o frontend em 51080.
- Nada foi transmitido à SEFAZ nem ao TaxPlus. As chaves de 44 dígitos das notas do cliente são sintéticas, com dígito
  verificador correto, número 9902xx e série 1.

### Resultado

| Item | Resultado | Resumo |
|---|---|---|
| R1 | **Passou** | Devolução sem NF citada (doc `000002458`, 100 kg, R$ 198,33): Confirmado, esboço 131487 efetivado em ORIN 18797, título FN000296 aberto, nenhum esboço sobrando. "Ratear" gravou −60 kg / −R$ 119,00. Sinais mistos **não exercitados**: o cliente só tem uma entrega rateável. |
| R2 | **Passou, com S-2** | Devolução citando a NF 198241 (doc `000002459`, 50 kg, R$ 99,17): produto e utilização vieram da NF, rateio no ato, ORIN 18798, título FN000297 quitado contra FN000280. Teto pela API: 1.851 kg → 400 "passa do que resta da NF: 1.850,000 KG". Sem item fora de KG para testar a conversão (S-4). |
| R3 | **Passou, com S-1** | Chave repetida → 400 "já está em outro documento (000002458)", inclusive contra chave de nota real da base. Nenhum documento, pedido ou número queimado nas recusas. Número/série repetidos com outra chave **foram aceitos** (doc `000002460`, ORIN 18799). Recusa vinda do próprio SAP: não provocada. |
| R4 | **Não feito — depende de cancelar no SAP** | Só leitura de código e log (abaixo). A rodada recorrente passou sem erro pelos documentos novos. |
| R5 | **Passou** | Ajuste contábil −1 kg / −R$ 1,98 criado (vínculo 82C4DBFA, Kind 4) e estornado pela tela. `SAP_DOCUMENT_REQUESTS` ficou em 128 antes e depois, sem chamada à Service Layer no log. Valor de sinal oposto ao saldo pediu confirmação, que foi recusada. |
| R6 | **Medido** | Esboço 2,66 s / 0,50 s / 0,39 s; efetivação 1,11 s / 0,88 s / 0,88 s (o primeiro esboço inclui o login na Service Layer). Recusa do teto: 174 ms. |

Para o R5, a cópia não tinha entrega definitiva (`DeliveryStatus` Closed) dentro da cobertura. A linha da NF 198241
(item `E5002C4D`) foi posta em Closed por SQL na cópia local só durante o teste e voltou a Open em seguida (conferido).

### O que o SAP gravou

Nota de crédito ORIN 18797 (devolução sem NF citada):

- `ObjType` 14; `SeqCode` −2 (externa); `Serial` 990201; `SeriesStr` "1"; `Model` 39 (= NF-e 55 em `ONFM`); `BPLId` 3.
- `DocDate` 23/12, `TaxDate` 22/12 (emissão do cliente), `DocDueDate` 23/12. `DocTotal` 198,33 = valor digitado; `VatSum` 0.
- `U_ChaveAcesso` = chave digitada. `Comments` "SIAGRO X… DOC 000002458". `Footer` NULL.
- `GroupNum` −1, uma parcela (`RIN6`) com vencimento no dia. `draftKey` 131487; o esboço ficou fechado (C).
- `RIN1`: 100 KG, `NumPerMsr` 1, `Price` 1,9833 (PriceDec 6), `LineTotal` 198,33, utilização 70, CFOP 1504, CST 0.41,
  depósito 02 (entrega direta), `BaseType` −1.
- `OINM` 0 linhas, `RIN21` 0 linhas.
- O CFOP 1504 voltou ao Siagro na linha. `SapLineTotal` ficou nulo, mesmo depois das rodadas da sincronização.
- O GET de `CreditNotes(18797)` repete `SequenceCode` −2, `SequenceSerial` 990201, `SeriesString` "1",
  `SequenceModel` "39", `Cancelled` tNO.

ORIN 18798 (citando a NF 198241) é igual, exceto:

- `Comments` termina com " DEV REF NF 198241.";
- **sem base nem referência à NF**: `RIN1.BaseType` −1 e `RIN21` vazio;
- a OINV 310035 seguiu com `OpenQty` 2400 e `PaidToDate` 1190.

ORIN 18799 repete o `Serial` 990201 / série 1 do mesmo cliente, com outra chave.

### Achados

- **S-1 (média) — número, série e modelo repetidos do mesmo cliente são aceitos com outra chave.**
  - O Siagro só confere a chave (`SiagroB1.Application/Services/FiscalCoverage/CustomerTaxDocumentChecks.cs:109-119`).
    Número e série só são conferidos contra a própria chave (l.47, l.69).
  - O SAP real também não barra: ORIN 18797 e 18799, ambas com Serial 990201 / série 1 / modelo 39 e C004587. A base de
    teste já tinha outro grupo repetido.
  - Resultado: dois lançamentos para o que pode ser a mesma nota digitada com um erro de chave.
- **S-2 (média, decisão de negócio) — no SAP, a nota de crédito não se liga à NF citada.**
  - `BuildExternal` (`SiagroB1.Application/Services/SAP/SapSalesReturnDraftBuilder.cs:127-166`) não manda base nem
    `DocumentReferences`. A citação vai só no texto `Comments`.
  - No Siagro, o título da devolução (FN000297) é compensado contra o título da NF (FN000280: quitado 2.181,67 → 2.280,84).
  - No SAP, a OINV 310035 fica com `PaidToDate` 1190 intacto, e a ORIN 18798 fica aberta como crédito avulso do cliente.
  - O financeiro dos dois lados diverge até alguém reconciliar à mão no SAP.
  - O SAP de mentira não modelava esse vínculo; o plano não o exigia.
- **S-3 (baixa) — o "Texto fiscal" digitado no diálogo não chega ao SAP.**
  - Fica no Siagro (Inf. contribuinte), mas a ORIN fica com `Footer` NULL, porque `ClosingRemarks: null` em
    `SapSalesReturnDraftBuilder.cs:158`.
  - É o que o plano previa (l.42), mas a tela oferece o campo sem avisar que ele não vai ao SAP.
- **S-4 (baixa, latente) — a quantidade vai ao SAP sem unidade.**
  - `SapDraftLine.Priced` não leva UoM (`SapSalesReturnDraftBuilder.cs:143-145`), e o SAP grava na unidade de venda do item.
  - No SAP de teste, todos os itens que integram com o Siagro (`U_YKT_Integra_Siagro` = "Sim") vendem em KG, com
    `NumInSale` 1. Por isso, hoje não há caminho para o erro, nem pela tela: o value help só lista esses itens.
  - Se entrar item em SC ou TON, os "kg" do Siagro seriam gravados como sacas/toneladas. Fica a questão l.38/F-7.
- **Observação — `SapLineTotal` não é preenchido na devolução do cliente.** Ficou nulo nas três linhas depois das rodadas
  da sincronização. Não verifiquei se o campo é esperado para nota de crédito externa.
- **Observação — DocEntries antigos colidem na cópia.** A cópia `_REAL` tem DocEntries do SAP de mentira que colidem com a
  numeração real, e a sincronização os ignora com "é da filial 1, mas o documento de saída … é da filial 3; ignorada"
  (27 avisos). A trava filial × `BPLId` funcionou como deve. É resíduo da cópia, não defeito.

### R4 — leitura do código

- **Filial × `BPLId`** (`SiagroB1.Application/Services/SAP/SapInvoiceSyncService.cs:720-727`): compara o texto de
  `OINV/ORIN.BPLId` com `SalesInvoice.BranchCode.Trim()`. Diferença = aviso e nada mais. Visto em ação no log.
- **Ramo de documento emitido pelo Siagro**: `SyncIssuedAsync` (l.1426). Com `CANCELED='Y'`, ele:
  1. confere se há nota viva do mesmo esboço (`CheckLiveSiblingAsync`, l.1367);
  2. depois vai para `FollowCreditMemoCancellationAsync` (l.1664).
- **Nota do cliente** (`IsCustomerNote`) cancelada: `SalesInvoicesCancelService.CancelForSapCancelledCreditMemoAsync`
  (`SalesInvoicesCancelService.cs:66`), sob a trava do documento.
  - Recusa de regra vira pendência (`MarkCancelPendingAsync`), com o documento intacto.
- **Não cancelada**: `SyncCustomerNoteAsync` (l.1705), sem consulta ao add-on fiscal.
- Nas rodadas até 22:44, os docs 2458–2460 não foram tocados pela sincronização: `UpdatedBy` ficou no usuário da tela, sem
  pendência.

### Documentos deixados em `SBO_YOKOTOBI_YJ_TST` (cancelar direto no SAP)

Todos do cliente C004587, filial/BPL 3. O app não cancela nota de crédito de terceiro.

| Objeto | DocEntry | DocNum | Valor | Siagro | Esboço |
|---|---|---|---|---|---|
| Nota de crédito (ORIN) | 18797 | 18797 | R$ 198,33 | `000002458` | 131487 (fechado) |
| Nota de crédito (ORIN) | 18798 | 18798 | R$ 99,17 | `000002459` | 131488 (fechado) |
| Nota de crédito (ORIN) | 18799 | 18799 | R$ 19,83 | `000002460` | 131489 (fechado) |

Nenhum esboço ficou aberto. O último ODRF é 131489 e a última ORIN é 18799.

Depois de cancelar no SAP, rodar a sincronização mostra o R4 e o D-4 com dado real. Os três documentos da cópia
`_REAL` devem ir para Cancelado, e os títulos FN000296–FN000298 também. FN000297 tem compensação contra FN000280.

### Resíduos e material

- **Cópias locais**:
  - migrations de índice aplicadas na DEV `_REAL` (permanente);
  - documentos 2458–2460, títulos FN000296–298, vínculos de rateio, e o ajuste contábil criado e estornado.
- **Desfeito e conferido**:
  - usuário descartável removido (0 linhas);
  - chave "Ajustes fiscais" desligada pela tela (`FiscalAdjustmentsEnabled` 0, demais chaves como antes);
  - linha `E5002C4D` de volta a Open.
- **Processos**: todos parados por PID, e as portas 51010/51020/51080 estão livres.
- **Material** em `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\pb-real\`:
  - `checklist.md`, `pids.txt`, `shots\pbr-01..04*.png`;
  - leituras `sql-0*.txt`, `sl-01-creditnote-18797.json`, `sap-before.txt`;
  - logs `web*.log` e `gateway.log`.

## Correções da conferência real (S-1, S-3, S-4)

Conferência das correções `c579112e` (S-1), `ba3d28c8` (S-3) e `c7f738c2` (S-4), em 24/12/2026. Backend `c7f738c2`,
frontend `b85973e` (sem mudança desde a última rodada verificada; QUnit não rodado de novo).

### Ambiente (só nomes)

- Siagro nas cópias locais `IDX_SIAGRO_DEV_GAC1226FC` e `IDX_SIAGRO_COMMON_GAC1226FC`. A migration
  `AddSalesInvoiceTaxDocumentNumberIndex` já estava em `__EFMigrationsHistory` da cópia: nada aplicado.
- SAP de mentira: SQL em `STUB_SBO_GAC1226FC` / `STUB_INVONE_GAC1226FC` e Service Layer/TaxPlus falsos em
  `127.0.0.1:50850`. Antes do primeiro registro, a configuração efetiva só tinha `localhost`/`127.0.0.1`, e
  `sys.dm_exec_sessions` mostrou a Web ligada só aos bancos locais acima. Nenhuma conexão da Web ou do Gateway para fora
  do localhost.
- Usuário descartável local; Web `:50810`, Gateway `:50820`, `ui5 serve` `:50880`.

### Resultado

| Item | Resultado |
|---|---|
| Suíte `SiagroB1.Application.Tests` com build | passou: 12.136/12.136, 0 falhas (8 min 23 s) |
| 0. Stub sem a coluna `OITM.SalUnitMsr` | o diálogo mostra só "Erro 500 ao comunicar com o servidor." (T-1). Nada gravado, nenhum pedido ao SAP de mentira, número não consumido |
| 1. Caminho feliz | passou. Pelo diálogo: doc 000002552, esboço 7578 → NC 9136. Pela API: "kg " (minúscula e espaço) no P000802 → doc 000002553 / NC 9137; citando a NF 5161 → doc 000002554 / NC 9138. Esboço e efetivação como antes |
| 2. S-3 `ClosingRemarks` | passou: com texto vai aparado; sem texto e com texto só de espaços o campo não vai (corpos abaixo) |
| 3. S-4 SC / vazio | passou: SC (sem e com NF citada), NULL, '' e '   ' recusados com as mensagens pedidas; 0 POST ao SAP de mentira, nenhum documento, título, vínculo ou pedido gravado, `DOC_NUMBERS` igual (próximo 2555 antes e depois). Também pelo diálogo |
| 4. S-1 número e série | passou: mesmo cliente com outra chave, "000900131"/"001" e " 900131"/"01" recusados ("Já existe uma nota do cliente com o número 000900131 e a série 1 registrada no documento 000002552. Confira o número informado."); nada gravado. Outro cliente (C020202) aceito (doc 000002555). NC 9136 cancelada no SAP de mentira + sincronização → doc 2552 Cancelado (mantém número e série) → o mesmo número registra de novo (doc 000002556). Recusa também pelo diálogo, citando o 000002556 |
| 5. Consultas no SQL Server | passou: as três conferências (chave, número, cliente/número/série) e a leitura de `SalUnitMsr` rodaram sem erro no SQL Server |
| 6a. "Informar Nota Fiscal" da devolução física | não feito: o material anterior não tem devolução física pronta para esse botão |
| 6b. Complemento da parte A pelo diálogo | passou: doc 000002558 (tipo 3), esboço oInvoices 7584, título FN000399 R$ 50,00 |
| 6c. Console e rede | passou: só as recusas provocadas (2× 400), o 500 do item 0, `PaymentConditions(-1)` 400 (conhecido da parte A), HEAD `/odata/` 405 e o ruído do servidor de desenvolvimento (404 de preload, cachebuster e lrep) |

### S-3: corpos recebidos pelo SAP de mentira

Sem segredo nos corpos. Com texto digitado no diálogo:

```
POST /b1s/v2/Drafts {"DocObjectCode":"oCreditNotes","CardCode":"C020057","BPL_IDAssignedToInvoice":3,"DocDate":"2026-12-24","SequenceCode":-2,"Comments":"SIAGRO X52C3F9BF6B3 DOC 000002552","ClosingRemarks":"Devolucao teste T0","DocumentLines":[{"ItemCode":"P026031","Quantity":100,"UnitPrice":2,"WarehouseCode":"02","Usage":71}],"TaxDate":"2026-12-23","SequenceSerial":900131,"SeriesString":"1","SequenceModel":"39","U_ChaveAcesso":"35261200000000000191550010009001311153150376"}
```

Texto com espaços nas pontas ("  Devolução por avaria, milho  "):

```
..."Comments":"SIAGRO X752AA075066 DOC 000002553","ClosingRemarks":"Devolu\u00E7\u00E3o por avaria, milho","DocumentLines":[{"ItemCode":"P000802",...
```

Sem texto (NF citada) e com texto só de espaços (outro cliente), sem `ClosingRemarks`:

```
..."Comments":"SIAGRO X2907B723FAA DOC 000002554 DEV REF NF 5161.","DocumentLines":[{"ItemCode":"P026031","Quantity":10,"UnitPrice":2.208,...
..."Comments":"SIAGRO X2F33B8F1F9A DOC 000002555","DocumentLines":[{"ItemCode":"P026031","Quantity":10,"UnitPrice":2,...
```

### SQL que a Web registrou (log do EF ligado só nesta rodada)

Uma leitura de unidade por registração (a devolução do cliente tem uma linha só). As conferências de chave e de número
rodam duas vezes: antes da transação e de novo depois da trava.

```
Executed DbCommand (2ms) [Parameters=[@itemCode='?' (Size = 50) (DbType = AnsiString)]
SELECT TOP(1) [o].[SalUnitMsr]
FROM [OITM] AS [o]
WHERE [o].[ItemCode] = @itemCode

Executed DbCommand (8ms) [Parameters=[@number='000900137' (Size = 9), @series='1' (Size = 3), @cardCode='C020057' (Size = 15)]
SELECT TOP(1) [s].[InvoiceNumber]
FROM [SALES_INVOICES] AS [s]
WHERE [s].[TaxDocumentNumber] = @number AND [s].[TaxDocumentSeries] = @series AND [s].[CardCode] = @cardCode
  AND [s].[TaxDocumentIssuedByThirdParty] = CAST(1 AS bit) AND ([s].[InvoiceStatus] <> 2 OR [s].[InvoiceStatus] IS NULL)
```

O plano da consulta de número não foi medido de novo nesta rodada. A medição com o índice é a do implementador.

### Unidades lidas na empresa de teste (`SBO_YOKOTOBI_YJ_TST`, só SELECT)

Prova do alvo por SQL: `db_name()` = `SBO_YOKOTOBI_YJ_TST`, empresa "Z261117 Empresa Teste". Leitura numa transação desfeita
no fim. Nenhuma chamada à Service Layer.

| Item (`U_YKT_Integra_Siagro` = Sim) | `SalUnitMsr` | `NumInSale` | `UgpEntry` | `SUoMEntry` | `InvntryUom` |
|---|---|---|---|---|---|
| P000802 Milho, P000803 Trigo, P000805 Feijão carioca, P000806 Feijão rosinha, P006719 Feijão preto, P012755 Sorgo, P013510 Triticale, P026031 Soja | `'KG'` (2 caracteres, sem espaço) | 1 | -1 | NULL | KG |

- As 3 notas de crédito da conferência real (ORIN 18797–18799, P026031) têm `RIN1.unitMsr` "KG", `NumPerMsr` 1,
  `UomEntry` -1 e `UomCode` "Manual".
- Itens vendáveis (`SellItem = 'Y'`), por `SalUnitMsr`: PC 51.416, UN 10.935, SC 1.383, PAR 751, MT 719, BAG 527,
  NULL 489, BD 429, GL 421, **KG 388**, … TON 116, SC40 135, '' 14 (49 valores distintos). Há grupos de unidade em
  uso no cadastro (OITM com `UgpEntry` ≠ -1: 1.223 de 94.903), mas nenhum nos 8 itens que integram.
- Conclusão: o valor literal é "KG", e a regra nova aceita os 8 itens que integram hoje. Um item novo em SC, TON ou
  sem unidade seria recusado na devolução do cliente.
- `ORIN.Footer` de 18797, 18798 e 18799: NULL nos três, como esperado (anteriores ao S-3).

### Achados novos

- **T-1, baixa.** Se a leitura de `OITM.SalUnitMsr` falha (coluna ausente no SAP de mentira; no SAP real, perda de
  conexão ou permissão), o usuário vê só "Erro 500 ao comunicar com o servidor.", sem dizer que o problema é a leitura do
  produto no SAP.
  - O registro não grava nada, e o número não é consumido.
  - Causa provável: a exceção do SQL sobe sem tratamento de `SapItemSalesUnitReader.SalesUnitAsync`
    (`SiagroB1.Application/Services/SAP/SapItemSalesUnitReader.cs:15`), chamada em `EnsureSoldInKgAsync`
    (`FiscalCustomerReturnCreateService.cs:230`), antes da transação.
  - No SAP real a coluna existe, então o caso é raro.
- **Observação.** O SAP de mentira local precisa da coluna `OITM.SalUnitMsr` para a devolução do cliente. Ela foi
  semeada só durante esta rodada e removida no fim. Quem usar o stub de novo precisa semeá-la.

### O que ainda depende de gravar no SAP real

- **S-3**: que a Service Layer real grave `ClosingRemarks` em `ORIN.Footer` (e em `ODRF.Footer`). Aqui só se provou que
  o pedido leva o campo.
- **S-1**: a recusa contra as notas reais. Na cópia `_REAL`, os documentos 2458 e 2460 já têm o mesmo número 990201/1:
  o par continua lá, e um terceiro seria recusado. Também falta provar o "registra de novo" depois de cancelar a ORIN no
  SAP real e a sincronização real marcar o documento.
- **S-4**: `RIN1.unitMsr`/`NumPerMsr`/`Quantity` de uma devolução aceita depois da correção. A leitura já mostra KG nos
  8 itens.

### Processos, sementes e resíduos

- **Processos**: fake, Web (duas vezes; a segunda com log de SQL), Gateway e `ui5 serve`, todos parados por PID. Portas
  50810/50820/50850/50880 livres, navegador fechado.
- **Sementes desfeitas e conferidas por SQL**:
  - stub: colunas `OITM.SalUnitMsr`, `ORIN.U_ChaveAcesso`/`TaxDate` e `OWHS.DropShip` removidas; `CRD1` C004587 apagada;
    `OUSG` 70 `CFOPOIS`/`CFOPOOS` de volta a NULL;
  - app: `FiscalCoverageStartDate` 2026-12-01, `FiscalAdjustmentsEnabled` False;
  - comum: usuários, papel e perfil temporários apagados, 0 sessões órfãs.
- **Resíduos nas cópias locais**: documentos 000002552–000002558 e os títulos deles; NCs 9136–9142 no stub (9136
  cancelada); esboço 7584 do complemento.
- **Material** em `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\pb-e2e4\`:
  - `checklist.md`, `pids.txt`;
  - `shots\` (t0-sem-coluna, s1-recusa-dialogo, s4-recusa-dialogo, console-errors.txt, network.txt);
  - `fakes\requests.log`, `web1.log`, `web.log`, `reg-sql.log`, `p2-out.txt`, `app-tests.txt`.

## Reconferência real das correções S-1, S-3 e S-4 (24/12)

Base `SBO_YOKOTOBI_YJ_TST`, backend `15c780ba`, chamadas pelo endpoint do app via Gateway
(sem frontend), cópias locais `_GAC1226FC_REAL`. Uma única gravação, autorizada pelo usuário.

- **Leitura prévia:** ORIN 18797–18799 abertas, não canceladas, `Footer` NULL. Os 8 itens
  com `U_YKT_Integra_Siagro = 'Sim'` vendem em KG (`NumInSale` 1, `UgpEntry` -1).
- **S-1 — passou:** número 990202 série 1 (do documento 000002459) com outra chave →
  HTTP 400 "Já existe uma nota do cliente com o número 000990202 e a série 1 registrada no
  documento 000002459. Confira o número informado." Nenhum esboço (ODRF) nem ORIN novos,
  nenhum pedido ao SAP, nenhum número do Siagro consumido.
- **S-3 — passou:** devolução 990301 série 1, 10 kg, R$ 19,83, sem NF citada, texto fiscal
  com espaços nas pontas → `ORIN.Footer` e `ODRF.Footer` com o texto aparado, acentos e
  travessão íntegros.
- **S-4 — passou:** `RIN1` em KG, `NumPerMsr` 1, `Quantity` 10, `LineTotal` 19,83, CFOP 1504;
  numeração externa, modelo 39, `U_ChaveAcesso` igual à digitada; sem movimento de estoque;
  título FN000299 aberto.
- **Tempos:** esboço 2,41 s (com login), efetivação 0,96 s.
- **Não feito:** cancelamento pela sincronização com dado real (nenhuma ORIN cancelada no
  SAP); a trava nova por cliente + número + série sob concorrência no SQL Server.
- **`SapLineTotal` vazio na devolução do cliente:** de propósito —
  `FiscalCoverageSapAmountService.Candidates` exclui `TaxDocumentIssuedByThirdParty`.
- **Resíduo no SAP de teste, para o usuário cancelar:** ORIN 18800 (R$ 19,83, documento
  000002461), além de 18797–18799; cliente C004587, filial 3.

## Cancelamento pela sincronização com dado real (24/12)

O usuário cancelou no SAP de teste a ORIN 18797 (o SAP gerou a 18801, baseada nela). A
sincronização (`SapInvoiceSyncService`, job recorrente da Web) rodou nas cópias `_REAL`,
sem gravação no SAP.

- **Documento 000002458 — passou:** virou `Cancelled` (`CanceledBy` sap-sync) mantendo número
  000990201, série 1, chave de acesso, data de emissão e a marca de nota do cliente.
- **Título FN000296 — passou:** `Canceled`.
- **Vínculo de cobertura do documento — passou:** estornado por sap-sync, motivo "NF cancelada".
- **Outros documentos — passou:** 000002459, 000002460, 000002461, seus títulos e vínculos intactos.
- **Idempotência — passou:** segunda rodada da sincronização sem nenhuma diferença nos
  instantâneos de documentos, títulos, vínculos e pedidos ao SAP.
- **Reaceitação (por consulta, sem registrar):** nenhuma nota não cancelada usa mais a chave
  da 000002458, então a chave volta a ser aceita. O número 000990201 série 1 continua
  recusado, corretamente, porque a 000002460 (viva) usa o mesmo número.
- **Observações:** o cancelamento grava `CanceledAt`/`CanceledBy` e não mexe em
  `UpdatedAt`/`UpdatedBy` (já era assim antes da parte B). `SapNoteCancelledAt` fica vazio
  porque marca documento VIVO com nota morta no SAP; aqui o próprio documento é cancelado.
- **Resíduo no SAP de teste:** ORIN 18798, 18799 e 18800 seguem abertas.
