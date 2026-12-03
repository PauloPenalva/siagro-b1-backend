# Notas do legado na lista de Documentos de Saída (opção C)

Data: 03/12/2026 · Aprovado pelo usuário em 03/12/2026 · Cliente motivador: Atacadão da Grama (migração do Caché)

## Intenção

O usuário quer ver as NF-e emitidas no Siagro legado (Caché), hoje só na tela "Histórico de NF-e"
(`LEGACY_NFES`), **na mesma lista** dos Documentos de Saída, misturadas às notas do SiagroB1.

## Abordagens consideradas

| | Abordagem | Troca |
|---|---|---|
| A | Aba "Legado" dentro do Documento de Saída | barata e segura, mas listas separadas |
| B | Gravar as notas antigas como `SALES_INVOICES` reais | lista nativa, mas faltam dados obrigatórios e todo relatório fiscal/SPED/Kardex/financeiro teria de excluí-las |
| **C (escolhida)** | **Lista única por uma view que une as duas origens, só consulta** | lista misturada sem tocar nos números fiscais; a tela troca de fonte |

## Objetivos

- Uma lista só com notas do Siagro e do legado, coluna/filtro "Origem" (Siagro / Legado).
- Paginação, filtros, ordenação e Excel continuam no servidor (OData sobre a view).
- Nota do legado é só consulta: "Visualizar" abre o detalhe do histórico (DANFE/XML).

## Não-objetivos / anti-objetivos

- SPED, Conferência Fiscal, Kardex, financeiro e relatórios continuam vendo só `SALES_INVOICES`.
- Nenhuma operação (cancelar, retornar, informar NF, devolução, CC-e) sobre nota do legado.
- A tela "Histórico de NF-e" continua existindo.
- Anti-objetivo: qualquer regressão na lista das notas do Siagro (é a tela mais usada).

## Desenho

- **Banco:** view `SALES_INVOICE_LIST_ROWS` = `SALES_INVOICES` (colunas que a lista usa hoje) `UNION ALL`
  `LEGACY_NFES` mapeada, com `Origin` ('Siagro' | 'Legacy'). Chave `Key` (Guid, único nas duas tabelas).
- **Colunas calculadas (ajuste de 03/12, achado no plano):** Total geral e pesos são `[NotMapped]` calculados em C#
  e não cabem numa view. A view leva só colunas gravadas de identificação; nas linhas do Siagro o resto vem da
  navegação `SalesInvoice` (mesma chave), e os filtros só do Siagro filtram por ela (linha do legado não tem
  documento e sai do resultado, como pede o desenho). O total do legado é coluna da view (`LegacyTotalAmount`).
- **Backend:** entidade só leitura mapeada para a view, entity set OData com `Branch` navegável e as
  propriedades que a lista e o Excel usam; sem POST/PATCH/DELETE.
- **Mapeamento da nota do legado:** Filial, Emissão, Cliente, Total, Nota Fiscal, Série, Chave vêm do legado;
  Status (enum `InvoiceStatus`, que não tem "Encerrado"): autorizada → `Confirmed`, cancelada/inutilizada → `Cancelled` (o filtro padrão esconde cancelados e
  status nulo sumiria da lista); Situação NF-e: Autorizada/Cancelada/Inutilizada; Tipo "Legado"; pesos, placa e
  doc. SAP nulos.
- **Filtros:** filial, NF, série, chave, período, cliente, status e situação valem para as duas origens;
  Tipo, Doc. fiscal, Veículo e Sem NF são só do Siagro (preenchidos, mostram só Siagro). Filtro novo "Origem".
- **Ações:** "Visualizar" desvia para o detalhe do histórico na nota do legado; Cancelar, Retornar e Informar
  NF recusam com "Nota do legado é só consulta."

## Restrições

- Funciona nos dois modos (SAPB1 e STANDALONE); em SAPB1 `LEGACY_NFES` existe vazia.
- Verificar coluna por coluna e filtro por filtro com notas do Siagro, nos dois modos, antes do merge.

## Deixado ao implementador

Nomes exatos de colunas da view, como expor o mapeamento de status/tipo no EDM, e o roteamento para o detalhe
do histórico, seguindo os padrões existentes.
