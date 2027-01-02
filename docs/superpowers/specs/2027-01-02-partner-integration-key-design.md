# Chave de integração no parceiro de negócio — desenho curto

**Por quê:** a Tagui Brasil troca o Siagro Java pelo Siagro B1 (STANDALONE) em 04/01/2027. O cadastro de
participantes de lá tem `chave_integracao` (código do parceiro no ERP anterior, ex.: `201000002`), que o
cliente quer continuar enxergando no cadastro migrado.

**O que entra:** `BusinessPartner.IntegrationKey` (`VARCHAR(20)` nulo, índice não único) em
`BUSINESS_PARTNERS`; exposto no `BusinessPartnerModel` (criar, alterar, ler, listar). Opcional. Espaços nas
pontas são cortados e vazio vira nulo. O serviço recusa uma chave já usada por outro parceiro. Na tela: campo
"Chave de integração" no formulário (só STANDALONE), coluna na lista e participação na pesquisa.

**O que não entra:** nada em modo SAPB1 (o parceiro vem do OCRD); nenhuma integração lê a chave — é informativa.

**Abordagens consideradas:**
1. Campo próprio (escolhida pelo usuário): pesquisável, não muda o código do parceiro.
2. Usar a chave como `CardCode`: sem mudança de sistema, mas o código é imutável e mistura papéis.
3. Guardar em Observações: sem estrutura, não pesquisável, e o campo tem 100 caracteres de uso livre.

**Decisões minhas (não do usuário):** unicidade validada no serviço e não por índice único filtrado (evita a
armadilha de `QUOTED_IDENTIFIER` em índice filtrado e mantém mensagem de negócio); tamanho 20 (a origem usa
até 10).
