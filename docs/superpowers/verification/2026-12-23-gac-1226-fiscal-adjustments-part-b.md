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

- **Linha citada em SC** (fator de unidade): a cópia só tem NF confirmada em KG.
- **Recusa do teto de 2.000 da busca de entregas**: nenhum cliente da cópia chega perto (máximo de 35 definitivas). O teto está coberto por teste de unidade.
- **SEFAZ e TaxPlus reais**: a chave do cliente é conferida só na estrutura (veja a pergunta em aberto). O TaxPlus de mentira só foi chamado pela conferência de chaves das notas próprias.
- **Tudo o que depende do SAP real**:
  - o CFOP efetivamente gravado pelo SAP;
  - o `OINM` do depósito de entrega direta;
  - a numeração externa aceita pela Service Layer real.

### Conferência real (pendente de autorização do usuário)

**Não feita.** O passo 4 da tarefa 15 grava na base de teste `SBO_YOKOTOBI_YJ_TST` e só pode rodar com autorização dada
na hora. Ao pedir a autorização, avisar que **limpar a nota de crédito de terceiro exige cancelá-la direto no SAP**: o app não
cancela devolução do cliente.

Roteiro previsto:

1. Uma devolução do cliente sem NF citada e outra citando a NF 198241 (ou a que o usuário indicar).
2. Conferir na `ORIN`:
   - sequência externa, número, série e `U_ChaveAcesso`;
   - ausência de `OINM` (depósito de entrega direta);
   - CFOP gravado de volta no Siagro;
   - total do SAP contra o valor digitado.
3. Cancelar cada nota de crédito no SAP e ver a sincronização acompanhar. Nesse ponto, confirmar também o D-4 com dado real.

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
