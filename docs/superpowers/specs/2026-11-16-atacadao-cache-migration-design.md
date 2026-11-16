# Migração do Siagro legado (Caché) para o SiagroB1 — Atacadão da Grama

Data: 2026-11-16 · Modo: STANDALONE · Instância: VPS `129.121.53.204`, portas 57000-2

## 1. Intenção

O primeiro Siagro "standalone" roda em InterSystems Caché 2011.1.2 (namespace `ATACADAO`, pacote `Dados`,
tudo em classes persistentes, acessível por SQL/JDBC). Está sem desenvolvimento há ~8 anos e o custo de
mantê-lo no ar é alto. O objetivo é **desligar o Caché**: o cliente passa a emitir NF-e e a controlar contas
a pagar no SiagroB1, e o passado continua consultável.

O que ainda é usado no legado hoje (medido em 16/11/2026):

- emissão de NF-e das empresas 1 (Atacadão da Grama BH) e 4 (Gramas MG) — última nota em 11/11/2026;
- contas a pagar e baixas da empresa 1 — último lançamento em 10/11/2026, vencimentos até 2030.

Documento de entrada (parado em 2018), contas a receber (2016), contratos, pesagem e estoque não são usados.

## 2. Objetivos, não-objetivos, anti-objetivos

**Objetivos**

1. Cópia integral e conferida de todas as tabelas do legado, suficiente para desligar o Caché.
2. Cadastros vivos no SiagroB1: empresas (filiais), pessoas, produtos, naturezas de operação, unidades,
   centros de custo, contas financeiras, condições de pagamento.
3. Histórico de NF-e (2.551 notas, 2014–2026) só para leitura: consultar, reimprimir DANFE, baixar/enviar XML.
4. Histórico completo de títulos a pagar e a receber, com baixas, como títulos de verdade no SiagroB1.
5. Virada: a partir de uma data de corte, notas e contas a pagar passam a ser feitos no SiagroB1.

**Não-objetivos**

- Migrar como dado vivo: documentos de entrada, contratos, frota, folha, cheques, CT-e, estoque. Ficam só
  na cópia integral.
- Cancelar, devolver ou corrigir nota antiga pelo SiagroB1.
- Recriar saldo de conta bancária: o legado só registra débitos de baixa, não tem saldo confiável.
- Cadastro de motoristas (`TRUCK_DRIVERS`) a partir das pessoas do legado.
- Limpar títulos velhos em aberto: entram como estão; o usuário decide depois (decisão dele em 16/11).

**Anti-objetivos** (falha mesmo que "funcione")

- Nota histórica aparecer em relatório fiscal, SPED, financeiro ou estoque do SiagroB1.
- Importação que só roda uma vez: o legado segue em uso até a virada, então tudo precisa ser reexecutável
  sem duplicar.
- Dado pessoal real ou credencial versionados no git.
- Qualquer escrita no Caché.

## 3. Restrições e fatos do legado

- Caché 2011: sem REST nem JSON nativo. Leitura por JDBC (`cachejdbc.jar`, porta 1972 liberada só para o IP
  de origem). Usuário de leitura; nunca gravar.
- **`SELECT *` não serve**: o pacote `Dados` tem 284 classes e 290 propriedades calculadas (69 classes);
  algumas dependem de `%session` e derrubam a consulta (`Dados.ContasPagar.TotalPagoConciliacao`). Toda
  leitura lista só colunas gravadas (`%Dictionary.CompiledProperty`, `Calculated = 0`).
- Outros pacotes persistentes: `cte` (175 classes), `Modelos` (1), `pkg` (1).
- XML e PDF das notas **não estão no banco**: ficam em pastas do servidor
  (`...\c2011\csp\ATACADAO\nfe\{autorizado,pdf}` e, para as empresas 3 e 5, `...\siagro\csp\SISTEMA\nfe\`).
- Acentuação veio trocada na leitura de teste (`DEVOLU��O`): conferir a codificação na extração antes de
  qualquer carga.
- Volumes: 2.590 pessoas, 82 produtos, 23 naturezas (+176 itens de tributação), 9 unidades, 36 centros de
  custo, 43 contas, 4 empresas; 2.551 notas (2.711 itens, 205 cancelamentos, 12 CC-e, 12 inutilizações);
  28.397 títulos a pagar (29.260 baixas), 9.257 a receber (9.372 baixas).
- 1.409 pessoas não têm CPF nem CNPJ; 1.040 delas têm título. Nenhuma nota aponta para pessoa sem documento.
- Empresa do Simples Nacional (CRT 1): tributação em CSOSN 102/400/500/900, PIS/COFINS 07/99; sem IBS/CBS.
- SiagroB1: `Web` recusa subir com migration pendente; migrations sempre por bundle no servidor; a VPS tem
  pouca RAM e divide o SQL Server com produção de outros clientes.

## 4. Abordagens consideradas

| Ponto | Opções | Escolha |
|---|---|---|
| Fonte das importações | (A) cópia integral primeiro e importar a partir dela · (B) direto do Caché | **A** (usuário, 16/11): libera o desligamento e torna as cargas reexecutáveis sem o Caché |
| Histórico de NF-e | (A) tela de leitura própria · (B) documentos de saída autorizados · (C) só pastas | **A** (usuário): só consulta, DANFE e XML; não toca fiscal nem financeiro |
| Títulos | (A) só em aberto · (B) histórico completo com baixas | **B** (usuário): pagar e receber, tudo |
| Empresas 1 e 4 | (A) um banco, duas filiais · (B) dois bancos | **A** (usuário): caixa único, cadastros compartilhados. Exceção consciente à regra do spec de multi-empresa de 16/10 |
| Títulos velhos em aberto | cancelar · migrar como estão | **Migrar como estão** (usuário) |

## 5. Desenho

Cinco entregas independentes, nesta ordem. Cada uma termina com conferência de contagens e somas.

### Entrega 0 — Instância

Instância `atacadao` na VPS no lugar da demo Tagui Brasil (autorizado pelo usuário): portas 57000/57001/57002,
bancos `ATACADAO_SIAGRO` e `ATACADAO_SIAGRO_COMMON`, login `atacadao_siagro`, segredos em
`/root/atacadao-secrets.env`, binários iguais aos da CEAGUI, módulo Trading desligado, e-mail desligado.
Bancos da Tagui guardados em `.bak` antes de apagar.

### Entrega 1 — Cópia integral (`ATACADAO_LEGADO`)

- Banco SQL Server de arquivo, um schema por pacote (`Dados`, `cte`, `Modelos`, `pkg`), uma tabela por classe,
  mesmos nomes de coluna, tudo anulável, sem FK. Tabelas filhas (`NotaFiscalItens`, ...) mantêm o `ID` composto
  e a coluna do pai.
- Ferramenta fora do produto: lê o dicionário do Caché, monta o `SELECT` só com colunas gravadas, cria a
  tabela e copia em lotes. Reexecutável (recria a tabela).
- Manifesto `migracao.COPIA_TABELAS`: tabela, linhas no Caché, linhas copiadas, data, colunas calculadas
  deixadas de fora. A entrega só fecha com 100% das tabelas batendo.
- Pastas `nfe\` (XML e PDF) de 2026 copiadas do servidor antes da virada e guardadas junto do backup do
  banco de arquivo. As de anos anteriores ficam por conta do cliente, fora do escopo.
- Desenvolvimento e conferência numa cópia local; o banco definitivo fica na VPS.

### Entrega 2 — Cadastros

Carga pela API do Gateway (OData), no molde de `dados-tagui/siagro-import.mjs`: login, `ensure()` (GET pela
chave, POST se faltar), log `+`/`=`. Lê do `ATACADAO_LEGADO`. Toda flag vai explícita (lição das unidades com
`Locked` nulo).

| Legado | SiagroB1 | Regra |
|---|---|---|
| `Empresas` 1 e 4 | `BRANCHS` 01 e 02 | CNPJ, IE, endereço, CRT Simples; `IssuesNfe=false` até a virada |
| `Empresas` 3 e 5 (inativas) | `BRANCHS` 03 e 05 | mantidas (decisão do usuário, 16/11) para os ~1.090 títulos antigos terem filial; `IssuesNfe=false` sempre. A filial não tem marcação de inativa, então aparecem para seleção nas telas |
| `Pessoas` | `BUSINESS_PARTNERS` + endereço | entra quem tem CPF/CNPJ **ou** título **ou** nota. Uma pessoa do legado = um parceiro. `Tipo` 1 (cliente) → `C`; demais → `S`. Documento só dígitos; física/jurídica pelo documento preenchido, não por `TipoPessoa` |
| `Produtos` | `ITEMS` | `ItemCode` = ID do legado; NCM, origem, unidade |
| `UnidadeMedida` | `UNITS_OF_MEASURE` | `Code` = sigla; `Locked='N'` |
| `NaturezaOperacao` + `Itens` | `USAGES` | par dentro/fora do estado vira uma natureza (ex.: 5102+6102); CSOSN e PIS/COFINS dos itens quando uniformes por natureza; divergências por produto vão para relatório de revisão |
| `CentroCusto` | `COST_CENTERS` | código = ID |
| `Contas` | `FINANCIAL_ACCOUNTS` | todas as 43; banco = `Bank`, sem banco = `Cash`; mais a conta `LEGADO` para baixa sem conta |
| `CondicoesPagamento` | `PAYMENT_CONDITIONS` | as usadas em notas |

Tabela `migracao.MAPA` no banco de arquivo guarda legado → SiagroB1 (pessoa → `CardCode`, etc.); é a chave de
idempotência e a referência das entregas 3 e 4. Em `USAGES` e `PAYMENT_CONDITIONS` o código é identity, então
ali a idempotência vem só do `MAPA`, não de um GET pela chave. `UNITS_OF_MEASURE.Code` tem 4 caracteres; as
nove siglas do legado cabem.

`BUSINESS_PARTNERS.TaxId` não é único nem validado na criação, então parceiros sem documento e documentos
repetidos entram sem tratamento especial.

Naturezas saem sem IBS/CBS e sem cBenef: precisam de revisão da contabilidade antes da primeira emissão. Isso
não bloqueia a migração, bloqueia a virada.

### Entrega 3 — Histórico de NF-e (leitura)

Código novo no produto, só STANDALONE:

- Tabelas `LEGACY_NFES` (cabeçalho: emitente CNPJ/razão, filial quando houver, número, série, emissão, chave,
  protocolo, status, destinatário nome/documento, natureza, totais, inf. adicionais, XML autorizado),
  `LEGACY_NFE_ITEMS` (produto, descrição, CFOP, CST/CSOSN, quantidade, valores, tributos) e
  `LEGACY_NFE_EVENTS` (cancelamento, CC-e, inutilização, com XML quando existir). Chave de acesso única.
- OData só de leitura (sem POST/PATCH/DELETE).
- Tela "Histórico de NF-e" no menu Fiscal: lista com filtro por emitente, período, número, destinatário e
  status; detalhe com itens e eventos; botões DANFE e XML.
- DANFE: entrada pública nova no Reports que chama o `Render(xml, cancelled)` do `DanfeReportService` (hoje
  `private`); no frontend, `openDanfeViewer`. Sai sem o logo da instância, porque o emitente pode ser
  qualquer uma das quatro empresas. Nota sem XML na pasta aparece na lista com DANFE desabilitado.
- **XML e PDF só das notas de 2026** (decisão do usuário, 16/11). As notas de 2014–2025 entram só com os
  dados das tabelas: aparecem na lista e no detalhe, com DANFE e XML desabilitados. Isso elimina o risco de
  leiaute antigo (2.00/3.10) no `Render`. Se algum XML de 2026 não carregar, a tela serve o PDF do legado.
- No ensaio da migração os arquivos não entram: carrega-se só os dados das tabelas.
- "Exportar XML/DANFE" (ZIP por período) passa a incluir a pasta `Historico/`.
- Carga direto por SQL a partir do banco de arquivo + pastas de XML (tabela passiva, sem regra de negócio),
  reexecutável pela chave de acesso.
- Nada em `LEGACY_*` é lido por SPED, EFD, conferência fiscal, Kardex, financeiro ou relatórios existentes.

### Entrega 4 — Títulos e baixas

- Cada título vira `FINANCIAL_DOCUMENTS` com `OriginType=Manual`, `Nature=Firm`, direção pagar/receber,
  `Code` fixo `LEG-CP-<id>` / `LEG-CR-<id>` (idempotência), emissão e vencimento originais, `NetAmount` =
  `Valor`, filial pela empresa, centro de custo, `Titulo`/`Documento` no número do documento, `Historico` em
  `Comments` (cortado em 500; o texto inteiro fica no arquivo).
- Cada baixa vira `FINANCIAL_SETTLEMENTS` (`Origin=Manual`): data, conta, `Valor` → `Amount`,
  `Acrescimo`/`Juros` → `InterestAmount`, `Desconto` → `DiscountAmount`.
- `SettledAmount` e `Status` saem do `FinancialDocumentsRecalculateBalanceService`, nunca gravados à mão.
- Carga por um serviço de importação em lote no backend, restrito a admin e ligado por configuração
  (`Migration:LegacyImportEnabled`), que não gera lançamento contábil nem usa série de numeração e aceita
  o que as telas recusam em dado antigo (vencimento anterior à emissão, baixa maior que o saldo). O que
  ainda assim não couber vai para relatório de exceções, com contagem.
- **As baixas entram nas contas reais** (decisão do usuário, 16/11), não numa conta única. Como o legado só
  registrou saídas, cada conta nasce com saldo negativo sem sentido; na virada entra um lançamento de ajuste
  por conta, na data de corte, para o saldo passar a valer dali em diante.
- `Valor` da baixa é o principal; acréscimo, juros e desconto ficam fora de `Amount` (conferir na amostra).
- Baixa maior que o título não quebra o recálculo: `SettledAmount >= NetAmount` dá `Settled`.
- Contabilidade fica desligada nesta instância (`AccountingSettings.CutoverDate` vazio). Se um dia for
  ligada, a data de corte tem de ser posterior à migração, para que pagar ou cancelar um título importado
  não tente estornar lançamento que nunca existiu.
- Os títulos importados em aberto aparecem no painel e nos relatórios financeiros como vencidos; é o efeito
  esperado de "migrar como estão".
- Os ~1.000 lançamentos de conta que não são baixa ficam só no arquivo.
- Conferência: por empresa e direção, quantidade e soma de títulos, quantidade e soma de baixas, e lista de
  títulos em que `Liquidado` do legado diverge do status recalculado.

### Entrega 5 — Virada

1. Contabilidade revisa as naturezas (IBS/CBS, cBenef).
2. Certificado A1 e série/próximo número de NF-e por filial (a partir de `NotaFiscalSequenciaNumeracao`).
3. Dia do corte: usuários param de lançar no legado; roda-se de novo a cópia integral e as cargas 2–4 (só o
   que mudou entra); conferência final.
4. `IssuesNfe=true` nas filiais 01 e 02; datas de corte `Financial:*` ajustadas.
5. Caché fica ligado só para consulta por um período de conferência e depois é desligado.

## 6. Decisões minhas (para o usuário conferir)

- Ferramentas e dados da migração ficam em `C:\Projetos\SiagroB1\dados-atacadao\`, fora do git, como nas
  importações anteriores.
- Uma pessoa do legado = um parceiro, sem juntar duplicados por documento (preserva o vínculo dos títulos).
- Contabilidade desligada na instância.
- DANFE do histórico sem logo; PDF do legado como reserva quando o XML não carregar.
- Títulos entram por serviço de importação próprio, e não pelas telas/ações normais.
- Histórico de NF-e entra por SQL direto; cadastros entram pela API.
- Conta financeira `LEGADO` para baixas sem conta.
- Motoristas não são migrados para o cadastro próprio.

## 7. Fica para quem implementa

- Mapeamento de tipos Caché → SQL Server e tamanho de lote da cópia.
- Como `Endereco_Municipio`/`Endereco_Uf` do legado se ligam ao código IBGE (`Municipios.Codigo`).
- Série de numeração dos parceiros (C/F) e formato do `CardCode`.
- Regra exata de pareamento das naturezas e o formato do relatório de revisão.
- Nome e contrato da entrada de DANFE do histórico; desenho da tela (lista + detalhe).
- Contrato do serviço de importação de títulos e tamanho de lote.
- Como os eventos (cancelamento, CC-e) são achados nas pastas de XML.
