# Roteiro da virada: Atacadão da Grama sai do Siagro legado (Caché)

Data: 16/11/2026 · Instância `atacadao` na VPS (portas 57000/57001/57002), modo STANDALONE
Desenho: `docs/superpowers/specs/2026-11-16-atacadao-cache-migration-design.md` (entregas 2 a 5)
Plano: `docs/superpowers/plans/2026-11-16-atacadao-cache-migration.md`

> Este documento é instrução. Nada aqui foi executado na VPS. Cada passo que toca a VPS exige
> aprovação do usuário no momento. Nenhuma senha, chave ou dado pessoal entra neste arquivo: os
> segredos ficam em `/root/atacadao-secrets.env` (VPS) e nas variáveis de ambiente de quem roda.

Legenda de quem: **Dev** (opera o deploy e as cargas), **Usuário** (decide e aprova),
**Contabilidade** (revisa o fiscal), **Cliente** (Atacadão da Grama).

---

## A. Pré-requisitos e o que já está ensaiado

Tudo abaixo foi ensaiado em banco local descartável (`ATACADAO_ENSAIO` e `ATACADAO_ENSAIO_COMMON`),
nunca na VPS.

| Item | Ensaio local | Onde está |
|---|---|---|
| Cópia integral do Caché | snapshot de 16/11/2026: 461 tabelas, 149 com dados, 374.487 linhas, 74 MB | `C:\Projetos\SiagroB1\dados-atacadao\LEIAME.md` (fora do git) |
| Cadastros | 4 filiais, 9 unidades, 36 centros, 48 contas (47 + `LEGADO`), 25 condições, 82 produtos, 23 naturezas, 2.221 pessoas; 3ª execução: 0 criados, 2.448 `=` | `dados-atacadao\cadastros\importar.mjs` |
| Histórico de NF-e | 2.526 notas = 2.336 autorizadas + 170 canceladas + 20 inutilizadas; 2.680 itens; 188 eventos; reexecução: 0 inseridas | `dados-atacadao\nfe\carregar-historico.mjs` |
| Títulos e baixas | CP 28.401 (R$ 45.796.471,90) e CR 9.257; 0 erros de API | `dados-atacadao\titulos\importar-titulos.mjs` |
| Tempo dos títulos | 1ª carga completa ~19 min (1.126 s, mais lenta com o tempo); reexecução com `SIAGRO_CONN`: 44 s (cache frio) e 4–5 s | relatório da Task 10 |
| Código no produto | tabelas `LEGACY_NFES/ITEMS/EVENTS`, OData só leitura, DANFE do histórico (`POST /reports/Danfe/legacy/{key}/print`), serviço de importação de títulos, tela "Histórico de NF-e" | branch `feature/atacadao-cache-migration` (backend e frontend) |

Pré-requisitos antes de começar:

1. **Usuário** aprova a fusão das branches `feature/atacadao-cache-migration` (backend e
   `siagro-b1-frontend-atacadao`) na `main`. Fusão e push são do usuário, nunca do Dev.
2. A pasta principal de cada repositório termina na `main`; a instalação sai dela, e `main` presa
   em worktree gera versão velha.
3. Acesso SSH à VPS e permissão do Usuário para o deploy (a VPS divide o SQL Server com a produção
   de outros clientes e tem pouca RAM: nada de carga pesada fora de janela combinada).
4. Janela combinada com o Cliente para o dia do corte (E.3).
5. Decisões em aberto da seção F respondidas, ao menos as bloqueantes (F.10).

Verificação: lista acima conferida item a item e registrada pelo Dev antes do passo B.

---

## B. Deploy da versão nova na instância `atacadao` (VPS)

Quem: Dev, com aprovação do Usuário. Quando: antes de qualquer carga, em dia sem emissão.
Mecânica: a instância foi criada em 16/11 com binários copiados da CEAGUI e o roteiro
`/root/create-atacadao.sh` (+ `.log`); atualizar como a CEAGUI. Disparar roteiro longo por paramiko
prende a sessão mesmo com `setsid nohup`: acompanhar pelo log em outra conexão.

1. **Backup antes de tudo.** Backup completo de `ATACADAO_SIAGRO` e `ATACADAO_SIAGRO_COMMON`
   (`.bak` com data no nome, no container do SQL Server) e cópia da pasta
   `/opt/apps/atacadao/siagrob1` (binários e appsettings atuais).
   Verificação: `RESTORE VERIFYONLY` sem erro nos dois `.bak`; tamanho diferente de zero.
2. **Gerar os bundles** a partir da `main` já fundida, um por contexto (o nome do contexto comum é
   `CommonDbContext`), com `dotnet ef migrations bundle --context <Contexto>` apontando para o
   projeto `SiagroB1.Migrations`:
   - `AddLegacyNfeHistory` no `AppDbContext` (tabelas `LEGACY_NFES`, `LEGACY_NFE_ITEMS`,
     `LEGACY_NFE_EVENTS`);
   - `AddLegacyNfeMenu` no `CommonDbContext` (item "Histórico de NF-e" no menu Fiscal).
   Conferir antes, com `dotnet ef migrations list --context <Contexto>` contra um banco igual ao da
   instância, que só essas migrations aparecem como pendentes.
   Verificação: bundles gerados; lista de pendentes bate.
3. **Aplicar os bundles ANTES de subir o Web novo.** O `SiagroB1.Web` recusa subir com migration
   pendente (`PendingMigrationsGuard`). Com o Web parado, aplicar `CommonDbContext` e depois
   `AppDbContext`, cada um com a connection string do respectivo banco da instância (login
   `atacadao_siagro`, senha lida de `/root/atacadao-secrets.env`, sem gravar em histórico de shell
   nem em arquivo versionado). Não usar `Migrations:AllowPendingOnStartup=true` como atalho.
   Verificação: `__EFMigrationsHistory` dos dois bancos lista as duas migrations novas; as três
   tabelas `LEGACY_*` existem, vazias; o item de menu existe em `MENU_ITEMS`.
4. **Build e publicação** do backend (Gateway, Web, Reports) e do frontend (`yarn build`; nenhum
   outro comando de build, por causa do carimbo do manifest). Copiar para
   `/opt/apps/atacadao/siagrob1` como na CEAGUI, preservando o `appsettings` da instância (portas,
   `Financial:*`, Trading e e-mail desligados).
5. **Ligar a importação** só para a carga: `Migration:LegacyImportEnabled=true` no `appsettings` do
   Web da instância. Volta a `false` em D.5.
6. **Subir** as units `atacadao_siagro_{web,reports,gateway}` e conferir.
   Verificação: 3 units `active`; `:57000` responde 200 na tela de login e 401 nas rotas protegidas
   sem sessão; CEAGUI, MH Agro e RODOSIL seguem em 200 (VPS compartilhada); login do admin
   funciona; menu Fiscal mostra "Histórico de NF-e" vazio.

---

## C. Cópia integral final do Caché e onde as cargas rodam

Quem: Dev. Ferramentas (fora do git): `C:\Projetos\SiagroB1\dados-atacadao\tools\CacheExport.java` e
`tools\load_sqlserver.py`, descritas em `C:\Projetos\SiagroB1\dados-atacadao\LEIAME.md`.

### C.1 Exportar e carregar no banco de arquivo

1. **Exportar do Caché** (só `SELECT`; a porta 1972 do Caché só aceita o IP de origem liberado, então
   a máquina que exporta precisa estar liberada). Credenciais só por variáveis de ambiente
   (`CACHE_URL`, `CACHE_USER`, `CACHE_PWD`), nunca em arquivo:
   `CacheExport snapshot-AAAAMMDD <schemas>` com `Dados`, `Dados_Custom`, `Dados_Custom_Temp`,
   `Dados_Temp`, `Modelos_Custom`, `pkg` e os `cte_*` (comando completo no LEIAME).
   Verificação: sem erro; contagens próximas de 461 tabelas / 374.487 linhas (sobem um pouco com o
   uso até o corte).
2. **Carregar**: `python tools/load_sqlserver.py snapshot-AAAAMMDD ATACADAO_LEGADO` (autenticação do
   Windows; outro servidor pela variável `LEGADO_CONN`). Recria cada tabela e grava
   `migracao.COPIA_TABELAS`.
   Verificação (aceite da entrega 1): em `migracao.COPIA_TABELAS`, 100% das tabelas com linhas
   lidas = linhas copiadas. Em 8 tabelas o `COUNT(*)` do Caché é menor que o lido (índice
   desatualizado do legado): vale o que foi lido, e os IDs lidos são distintos. O acento aparece
   trocado no terminal, mas o dado está correto.
3. Guardar o `snapshot-AAAAMMDD` e um `.bak` de `ATACADAO_LEGADO` com o Cliente: é o arquivo que
   substitui o Caché depois do desligamento. Contém dado real: nunca versionar.

### C.2 Por onde as cargas chegam à VPS (DECIDIR COM O USUÁRIO)

Os scripts leem de `ATACADAO_LEGADO` e escrevem no destino de dois jeitos: cadastros e títulos pela
API do Gateway (`GATEWAY_URL`, `SIAGRO_USER`, `SIAGRO_PWD`); histórico de NF-e e o pré-filtro de
reexecução dos títulos por SQL direto (`SIAGRO_CONN`). Os scripts recusam destino fora de localhost
sem `ATACADAO_ALLOW_REMOTE=1`. Não há, no que foi documentado, um caminho definido até a VPS; as
opções abaixo são hipóteses, nenhuma decidida:

- (a) Rodar de uma máquina com acesso ao Gateway da VPS (porta 57000) e ao SQL Server da VPS (a
  porta do SQL provavelmente não está exposta: túnel SSH ou regra de firewall, decisão do Usuário),
  com `ATACADAO_ALLOW_REMOTE=1` só nessa execução.
- (b) Restaurar `ATACADAO_LEGADO` na própria VPS e rodar as cargas lá (exige Node; RAM curta e SQL
  dividido com a produção de outros clientes).
- (c) Cadastros e títulos pela API a partir da máquina do Dev; histórico de NF-e (SQL direto) por
  túnel ou na VPS.

Registrar aqui a escolha antes do passo D.

---

## D. Ordem das cargas, reexecução e conferência

Quem: Dev; conferência final com o Usuário. Ordem fixa: cadastros, histórico de NF-e, títulos.
Todas são reexecutáveis sem duplicar (chaves: `migracao.MAPA`, `AccessKey`, `Code`
`LEG-CP-<id>`/`LEG-CR-<id>`). Sempre `--dry-run` primeiro, lendo a saída.

1. **Cadastros** (`cadastros/importar.mjs`; `--so=filiais,contas,...` para parcial). A execução
   completa e real escreve `relatorio-revisao.csv` e `importar.log`; a parcial escreve arquivos com
   sufixo, sem sobrescrever os completos.
   Verificação: contagens da seção A; segunda execução com 0 `+` e 0 `!`; `relatorio-revisao.csv`
   com 88 linhas no ensaio (11 conta, 24 pessoa, 53 natureza), que segue para a Contabilidade (E.1).
2. **Histórico de NF-e** (`nfe/carregar-historico.mjs`). Sem `--xml-dir` carrega só dados (como no
   ensaio). Com `--xml-dir=<pasta>` anexa o XML das notas de 2026 (`<chave>.xml`) e, se existirem,
   eventos (`<chave>-can.xml`, `<chave>-cce-<seq>.xml`, `<chave>-inut.xml`; esses nomes são
   convenção do script, ajustar se a exportação vier diferente). A pasta vem do servidor do Caché (F.6).
   Verificação: o resumo mostra `notas com XML=N eventos com XML=M` e dá `AVISO` se ambos forem 0;
   no ensaio: 2.526 notas, 0 chaves repetidas, 0 órfãos; as excluídas ficam em `relatorio-nfe.csv`
   (23 de homologação e 2 de status 0 no snapshot de 16/11).
3. **Títulos e baixas** (`titulos/importar-titulos.mjs`; `--so=pagar|receber`, `--lote=500`). Com
   `SIAGRO_CONN`, pré-filtra o que já existe no destino e só envia o que falta. Exige
   `Migration:LegacyImportEnabled=true`. O campo `direction` do OData é numérico (Receivable=0,
   Payable=1); string dá 400 "Lote vazio".
   Verificação: `titulos/conferencia.mjs` (por empresa e direção: quantidade e soma de títulos e de
   baixas, legado x destino) e os arquivos `excecoes-titulos-pagar.csv` / `-receber.csv`.
4. **Reexecução incremental** (dia do corte, E.3): refazer C.1 e rodar de novo 1, 2 e 3; só o que
   mudou entra. Título já importado não é atualizado depois da 1ª carga: baixas novas entram (por
   `reference`), mas valor ou vencimento alterados no legado não. Conferir pela divergência de somas.
5. **Desligar a importação**: `Migration:LegacyImportEnabled=false`, reiniciar o Web.
   Verificação: `POST /odata/FinancialLegacyImport/Import` passa a responder 404.

### Critérios de aceite (valores do ensaio de 16/11; os reais mudam com o corte)

- Notas: total do destino = notas do legado menos as exclusões documentadas (2.551 − 23 homologação
  − 2 status 0 = 2.526). Homologação e status 0 ficam fora de propósito (sem validade fiscal);
  seguem em `ATACADAO_LEGADO`.
- Títulos: por empresa e direção, quantidade e soma iguais (CP 28.401 e CR 9.257 no ensaio).
  Exceções aceitas:
  - **218 baixas órfãs** (1 CP, 217 CR; soma R$ 284.584,25): baixa cujo título não existe no
    legado; ficam no relatório de exceções;
  - **5 títulos de valor 0** (CP-25605, 26506, 26889, 28660, 30354): legado os mostra abertos, o
    destino liquidados (saldo 0 ≥ valor 0); comportamento do backend;
  - **centavos de arredondamento**: cada valor é arredondado a 2 casas na carga. No ensaio, a soma
    arredondada por linha bateu em tudo, exceto CR filial 01 baixas (−0,38), meio centavo de
    convenção de arredondamento (nenhuma baixa com diferença > 0,005 linha a linha).
- Qualquer outra diferença é bloqueante: investigar antes de seguir.
- Títulos antigos em aberto entram como estão (decisão do Usuário) e aparecem como vencidos no
  painel e nos relatórios financeiros: efeito esperado.

---

## E. Passos da virada (entrega 5)

### E.1 Contabilidade revisa as naturezas (antes do dia do corte)
Quem: Contabilidade, com o `relatorio-revisao.csv`. A emissão pelo SiagroB1 fica bloqueada até isto.
- Preencher IBS/CBS e cBenef (as naturezas migradas saem sem eles).
- **13 naturezas** de saída ficaram sem CST de PIS/COFINS (o legado usa 99 em saída, que o SiagroB1
  recusa; 49 seria a tradução natural, não assumida).
- CSOSN **500, 101 e 201** (usados no legado) não são aceitos pelo validador (só 900, 102, 103,
  300, 400): ficaram em branco. Há também 4 naturezas com ICMS parcial e divergências por produto.
- Condições de pagamento: o meio de pagamento (`03` cartão de crédito / `99` outros) foi palpite;
  confirmar (condições de débito seriam `04`; "À VISTA" poderia ser `01`).
Verificação: Contabilidade devolve o relatório marcado; Dev corrige as naturezas; uma nota de teste
em homologação passa por cada natureza usada.

### E.2 Certificado A1 e numeração por filial
Quem: Dev e Cliente. O Cliente entrega o certificado A1 de cada empresa emissora (arquivo e senha
por canal seguro, nunca neste repositório). Cadastrar nas filiais 01 e 02.
Série e próximo número vêm de `Dados.NotaFiscalSequenciaNumeracao` em `ATACADAO_LEGADO`, **lidos
no dia do corte** (o número muda a cada nota). A numeração da NF-e é compartilhada entre venda e
compra: configurar uma vez por filial. Conferir que o próximo número é maior que o último
autorizado no legado (E.3, após a nova cópia).
Verificação: uma nota em homologação em cada filial, autorizada, com número e série esperados.

### E.3 Dia do corte (janela combinada)
Quem: Dev, Cliente, Usuário.
1. O Cliente para de lançar no legado (nota e contas a pagar). Registrar a hora do corte.
2. Refazer C.1 (nova cópia integral) e rodar D.1, D.2 e D.3 (ligar `LegacyImportEnabled` só agora;
   desligar em D.5). Copiar de novo a pasta `nfe\` de 2026 (F.6) e usar `--xml-dir`.
3. Conferência final de D com o Usuário. Sem aceite, não segue: ver G.

### E.4 Liberar a emissão e ajustar as datas
Quem: Dev, logo após o aceite.
- `IssuesNfe=true` nas filiais **01 e 02**. As filiais 03 e 05 ficam `false` sempre.
- Ajustar as datas `Financial:*` do `appsettings` da instância (hoje 16/11/2026) para a data de
  corte; reiniciar o Web.
Verificação: primeira nota real com o Cliente presente; DANFE e retorno da SEFAZ conferidos.

### E.5 Ajuste de saldo por conta na data de corte
Quem: Dev e Usuário. As baixas importadas entraram nas contas reais, mas o legado só registrou
saídas: cada conta nasceu com saldo negativo sem sentido. Em cada conta financeira, lançar um ajuste
de saldo na data de corte. Os saldos vêm do Cliente (extrato ou caixa do dia do corte); o legado não
tem saldo confiável.
Verificação: saldo de cada conta no SiagroB1 na data de corte = saldo informado pelo Cliente.

### E.6 Segurança
- Trocar a senha do `admin` (o padrão semeado `admin/1234` não pode ficar). Criar os usuários reais
  e os perfis.
- **Rotacionar as senhas expostas**: credenciais do Caché usadas na exportação e qualquer segredo
  que tenha aparecido em log, histórico de shell ou conversa (incluindo, se tiverem circulado fora
  de `/root/atacadao-secrets.env`, o login `atacadao_siagro` do SQL). Lista exata a definir com o
  Usuário.
- Confirmar `Migration:LegacyImportEnabled=false`.

### E.7 Caché só consulta, depois desligado
Quem: Cliente e Usuário. O Caché fica ligado **somente para consulta** durante um período de
conferência (duração a definir; sugestão: 30 dias, passando um fechamento mensal). Ninguém lança
nele. Ao fim: nova exportação final, backup de `ATACADAO_LEGADO` com o Cliente (com o snapshot) e
desligar o servidor do Caché.
Verificação: uma nota e um título antigos consultados no SiagroB1 sem recorrer ao Caché.

---

## F. Riscos e decisões em aberto (Usuário)

1. **Notas de homologação e status 0 excluídas** do histórico (23 + 2): decisão do implementador
   (documentos sem validade fiscal; seguem em `ATACADAO_LEGADO`). Confirmar. Incluir depois custa
   uma flag no script.
2. **Filiais 03 e 05 mantidas** (resposta "2) sim, vamos manter") com `IssuesNfe=false`, para os
   ~1.090 títulos antigos terem filial. Não existe marcação de inativa na filial: aparecem nas telas
   de seleção. O nome da filial 03 contém um CPF (campo do legado): dado real no destino.
3. **CardCode** dos parceiros: `C` ou `F` + id do legado com 6 dígitos (`C000012`); não consome a
   série automática; cadastros novos pela tela seguem a série e pulam códigos ocupados. Se a pessoa
   mudar de tipo entre execuções, o prefixo muda. Confirmar o formato.
4. **`direction` do OData só numérico** (0 receber, 1 pagar): string dá 400 "Lote vazio" silencioso.
   Endpoint não foi ajustado; quem o chamar por fora precisa saber.
5. **Carga final lenta?** A 1ª carga de títulos levou ~19 min na máquina do Dev e degradou com o
   tempo (causa não investigada). Medir na VPS e reservar janela; a reexecução incremental é rápida.
6. **XML/PDF de 2026 a copiar do servidor do Caché antes do corte**
   (`...\c2011\csp\ATACADAO\nfe\{autorizado,pdf}` e, para as empresas 3 e 5,
   `...\siagro\csp\SISTEMA\nfe\`). Sem isso, DANFE e XML ficam desabilitados em todas as notas.
   De 2014 a 2025 só dados (decisão do Usuário). Guardar a cópia junto do backup de
   `ATACADAO_LEGADO`.
7. **PDF do legado como reserva**: previsto no desenho para quando o XML de 2026 não carregar.
   Não consta nos relatórios das tarefas que isso tenha sido implementado: confirmar na tela antes
   de contar com ele.
8. **Divergências conhecidas** a explicar ao Cliente: o total da nota no histórico é aproximado (o
   legado grava `TotalNota` = 0; calculado dos itens, sem IPI/ST); data de cancelamento e de
   inutilização = data de emissão (o legado não guarda a do evento; só a CC-e tem); títulos de valor
   0 liquidados; títulos velhos em aberto como vencidos.
9. **Verificações pendentes**: clique em DANFE e abertura de eventos reais no navegador (só
   verificados em teste unitário e de view); transação SQL real do serviço de importação de títulos
   (rollback só provado com falha injetada); nomes dos XML de eventos são palpite; `yarn test`
   completo do frontend não fecha por problemas anteriores a esta entrega.
10. **Decidir com o Usuário (bloqueantes marcados com \*)**: caminho das cargas até a VPS (C.2) \*;
    fusão das branches \*; margem na numeração da NF-e (E.2); duração da consulta do Caché (E.7);
    lista das senhas a rotacionar (E.6); descartar ou não os bancos `ATACADAO_ENSAIO*` e o schema
    `migracao_ensaio` no SQL local.
11. Contas de sistema 9000+ (5) e contas de banco sem número (6, gravadas com "0"): conferir com o
    Cliente quais seguem em uso antes de E.5.
12. Contabilidade segue desligada na instância (`AccountingSettings.CutoverDate` vazio). Se ligar um
    dia, a data de corte deve ser posterior à migração.

---

## G. Rollback

O Caché segue ligado e é a fonte da verdade até o aceite de E.3: qualquer falha antes de E.4 é
reversível sem prejuízo ao Cliente.

| Quando falha | O que fazer |
|---|---|
| Deploy (B) | Parar os 3 serviços; restaurar a pasta `/opt/apps/atacadao/siagrob1` e, se algum bundle já foi aplicado, os `.bak` de `ATACADAO_SIAGRO` e `ATACADAO_SIAGRO_COMMON` do passo B.1; subir. Restaurar só os binários não basta se o banco já recebeu as migrations. |
| Cargas (D) | Desligar `Migration:LegacyImportEnabled` e reiniciar o Web. Se a carga deixou dado errado: restaurar os `.bak` do passo B.1 (a instância não tinha dado de produção antes da migração) e repetir. As cargas são reexecutáveis; corrigir a causa e rodar de novo costuma bastar. |
| Conferência (E.3) reprovada | Não liberar a emissão; o Cliente volta a lançar no Caché; corrigir e repetir o corte em outra janela. |
| Depois de E.4 (já emitiu no SiagroB1) | Não restaurar banco: notas autorizadas na SEFAZ existem só no SiagroB1. Corrigir para frente. Se for inevitável voltar ao Caché, relançar lá o que nasceu depois do corte e avançar a numeração do legado para depois do último número emitido, para não repetir. Decisão do Usuário. |

Nunca escrever no Caché. Voltar `IssuesNfe=false` nas filiais 01 e 02 interrompe a emissão pelo
SiagroB1 sem afetar o histórico.
