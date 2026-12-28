# Verificação — GAC-1226 entrega futura na compra (3-B)

Data: 28/12/2026. Branch `feature/gac-1226-purchase-future-delivery`. Registro da Tarefa 14a: o que os testes em EF InMemory
não alcançam, conferido em SQL Server local.

| Passo | O que é | Estado |
|---|---|---|
| 14a | SQL Server local, com SAP e add-on de mentira | **feito** (este documento) |
| Demais | Navegador, Service Layer e SAP real | **não executado aqui** |

## 1. Resultado

Backend verificado: `4f6fbb0e`; a partir da verificação 3, `a7a527e4`, que corrige o defeito 1.
Os defeitos 2 e 3 foram corrigidos em `803cb50d` e `41503d1e`; depois deles rodaram de novo a verificação 2, a corrida "vincular
remessa × estornar o vínculo da mãe", o cenário (b) e a suíte.

| # | Verificação | Resultado |
|---|---|---|
| 1 | Migrations (subir, desfazer, subir) | PASS |
| 2 | Restrições reais do banco | PASS, depois de corrigir o defeito 2 |
| 3 | Tradução das consultas e serviços | PASS, depois de corrigir o defeito 1 |
| 4 | Volume e planos | PASS; nenhuma consulta nova exige índice; observações na §4.4 |
| 5 | JSON do esboço para o SAP | PASS na montagem; nomes de campo da Service Layer NÃO PROVADOS |
| 6 | Concorrência com travas reais | (a) e (b) PASS; (c): a janela do vínculo foi fechada (defeito 3); a da gravação continua, por decisão (defeito 4) |
| 7 | `READ_COMMITTED_SNAPSHOT` | desligado nos quatro bancos |

## 2. Ambiente

Tudo em `localhost` (SQL Server 2019 Developer, autenticação do Windows), com as conexões por variável de ambiente e um
lançador que aborta se algum destino não for local. Service Layer e TaxPlus apontavam para uma porta local sem nada
escutando. Nenhum acesso a SAP real, VPN, produção, TaxPlus ou SEFAZ.

**Bancos criados** (apagar só quando o mantenedor mandar):

| Banco | Uso |
|---|---|
| `IDX_SIAGRO_DEV_GAC1226FD`, `IDX_SIAGRO_COMMON_GAC1226FD` | cópias dos `*_GAC1226A2` |
| `SAP_FAKE_GAC1226FD`, `ADDON_FAKE_GAC1226FD` | cópias do SAP e do add-on de mentira do A2 |

**Backups** (`COPY_ONLY`, dos quais as cópias saíram): `<nome da cópia>_SRC.bak`, quatro arquivos em
`C:\Program Files\Microsoft SQL Server\MSSQL15.MSSQLSERVER\MSSQL\Backup\`.

**Alterações de preparação, só nas cópias:**

- `COMPANIES.ConnectionString` da cópia do Common apontava para `IDX_SIAGRO_DEV_GAC1226A2`; passou a apontar para a cópia
  nova. Quem copiar estes bancos de novo precisa repetir isso, senão a sessão grava no banco errado.
- Filial 3 com `IssuesNfe = 0`: a confirmação não chama a Service Layer. **Por isso o lançamento da mãe e da remessa no SAP
  ao confirmar não foi verificado.**
- `SAP_FAKE`: criadas a coluna `OPCH.isIns` e a tabela `PCH21`, que o SAP de mentira não tinha.
- Contratos, romaneios e alocações de teste clonados por SQL. Documentos, vínculos e títulos dos cenários saíram dos
  serviços reais; o volume da §4.4 foi clonado deles por SQL.

**Material** (pasta temporária, fora do repositório):
`C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\fd14a\` — scripts na raiz, programa em `harness\`,
saídas em `out\`. O programa usa a injeção de dependência da Web e a API por HTTP em memória.

## 3. Suíte

`SiagroB1.Application.Tests` completa em `41503d1e`, com EF InMemory: 13.377 verdes, 0 falhas (em `a7a527e4`: 13.363). Não foi
rodada contra SQL Server.

## 4. Verificações

### 4.1 Migrations — PASS

`dotnet ef database update` com `--connection` explícito para a cópia.

| Passo | Observado |
|---|---|
| App: subir até o fim | exit 0, 7,8 s; repetir: exit 0, nada a fazer |
| App: desfazer até `AddReceivedDfeInboxIndexes` | exit 0, 7,2 s; esquema, contagens e checksums iguais aos de antes |
| App: subir de novo | exit 0, 20 s; esquema igual ao da primeira subida |
| Common | nenhuma migration desta branch; exit 0 |
| `has-pending-model-changes` | nenhuma mudança pendente nos dois contextos |

O que as duas migrations criam:

- `PURCHASE_INVOICES`: `FutureDeliveryRole` (int, não nulo, padrão 0), `FutureDeliveryClosedAt`, `FutureDeliveryClosedBy`
  (100) e `FutureDeliveryClosedReason` (500).
- `RECEIVED_DFES.FutureDeliveryRole` (int, não nulo, padrão 0).
- `SAP_INTEGRATION_SETTINGS`: `FutureDeliveryMotherUsageCode` e `FutureDeliveryRemittanceUsageCode`.
- `IX_RECEIVED_DFES_PurchaseInvoiceDocEntry` recriado com `FutureDeliveryRole` no `INCLUDE`.

**Nenhum CHECK e nenhum índice filtrado novos.** A armadilha do `QUOTED_IDENTIFIER` não vem destas migrations, mas
`PURCHASE_INVOICES` já tem índices filtrados: um `UPDATE` por `sqlcmd` sem `-I` falha com o erro 1934 (aconteceu aqui).

### 4.2 Restrições reais — PASS depois da correção

Cada comando rodou em transação desfeita no fim.

| Tentativa por SQL direto | Observado |
|---|---|
| Papel 9 em `PURCHASE_INVOICES` ou `RECEIVED_DFES` | **aceito**: não há CHECK |
| Papel nulo | recusado (coluna não aceita nulo) |
| Remessa sem NF mãe | **aceito**: a regra só existe no serviço |
| Motivo do encerramento com 501 caracteres | recusado (truncamento) |
| `Kind` 99 no vínculo | **aceito**: não há CHECK de `Kind` |
| Vínculo da mãe com romaneio | **aceito**: a regra só existe no serviço |
| Vínculo de compra sem contrato, ou com lado de venda | recusado por `CK_FISCAL_COVERAGE_LINKS_Side` |
| NF mãe ou linha de origem inexistente | recusado pela FK |
| Chave de NF-e repetida | recusado por `IX_PURCHASE_INVOICES_ChaveNFe` |
| Excluir a mãe, ou a linha dela, com remessa apontando | recusado pela FK |

`DELETE /odata/PurchaseInvoices(chave)` da mãe pendente:

| Situação | Antes | Depois de `803cb50d` |
|---|---|---|
| Sem remessa | 204 | 204 |
| Com remessa **cancelada** | **500**, texto do EF em inglês | 400, com a mensagem abaixo |
| Com remessa confirmada (nota da mãe cancelada no SAP) | **500**, o mesmo texto | 400, com a mensagem abaixo |

"Este documento é referenciado por outro documento de entrada (nº DE000649). Exclua ou desvincule o documento que o
referencia antes de excluir." A mãe não é apagada em nenhum dos dois casos.

### 4.3 Tradução das consultas e serviços — PASS depois da correção

45 conferências, todas PASS no fim (40 do ciclo e 5 da caixa). Nenhum `could not be translated` e nenhum erro de SQL.

- **Ciclo:** mãe pendente com vínculo não gera título; confirmada, gera um de R$ 210.000,00. Remessa com entrega não gera
  título. Estornar o vínculo ou cancelar a mãe cancela o título.
- **Saldo:** `ForMotherAsync`, `ForContractAsync`, `LinesAsync`, excesso (`PendingComplement`) e devolução do saldo ao
  cancelar a remessa.
- **Escolha da linha de origem** numa mãe com duas linhas do mesmo produto.
- **Recusas:** mãe pendente, sem mãe, produto fora da mãe, mãe com romaneio, cancelar ou estornar mãe com remessa viva,
  troca de papel com vínculo vivo ou em documento confirmado.
- **Resumos** da cobertura no documento e no contrato, contratos e entregas vinculáveis.
- **Aba Entregas** (`CoverageSql` e `CoverageLinksSql`): entrega coberta pela remessa aparece conciliada com o número da
  NF; a outra, "Sem NF".
- **Quatro ações por HTTP** (marcar mãe, encerrar, reabrir, informar mãe): aqui apareceu o defeito 1.
- **Caixa e adoção:** nota com `isIns = 'Y'` vira mãe; nota com CFOP 1117 e referência na `PCH21` vira remessa ligada à
  mãe; o filtro de papel devolve a mesma contagem do SQL.

### 4.4 Volume e planos — PASS

Semeados por SQL em conjunto: 300 contratos, 5.000 mães, 30.000 remessas, com linhas, vínculos, títulos, 30.000 romaneios
alocados e 35.000 NF-e na caixa. Fornecedor principal com 772 mães. Tempo: média de 5 chamadas aquecidas, incluindo a
aplicação. Leituras lógicas e tempo por instrução pela diferença de `sys.dm_exec_query_stats` (no lugar de
`SET STATISTICS IO, TIME`, que não alcança as conexões do serviço); acesso lido do plano em cache.

| Consulta | ms | Leituras | Acesso |
|---|---|---|---|
| Soma da cobertura de entrega do contrato | 30 | 383 | seek |
| Saldo de uma mãe | 18 | 86 | seek |
| Saldo das 17 mães do contrato (102 remessas) | 23 | 1.985 | seek |
| Cobertura no documento: mãe | 36 | 613 | seek, menos `FINANCIAL_DOCUMENTS` |
| Cobertura no documento: remessa | 28 | 498 | idem |
| Cobertura no contrato | 45 | 4.918 | seek nas três instruções mais caras |
| Contratos vinculáveis | 13 | 179 | scan de `PURCHASE_CONTRACTS` (163 leituras) |
| Entregas vinculáveis | 13 | 18 | seek |
| Remessas vivas da mãe | 3 | 21 | seek |
| Value help da NF mãe (772 ou 17 mães) | 62 / 54 | 6.582 | **scan** de `PURCHASE_INVOICES`, duas vezes |
| Caixa sem filtro de papel | 47 | 589 | seek |
| Caixa, NF mãe | 62 | 5.333 | seek com lookup; a contagem varre um índice |
| Caixa, NF mãe, 30 dias | 48 | 1.517 | scan de `RECEIVED_DFES` (1.268 leituras) |
| Caixa, mãe ou remessa | 89 | 1.021 | seek; a contagem varre um índice (42,6 ms) |
| Aba Entregas do contrato (102 entregas) | 342 | 7.329 | ver abaixo |

**Nenhuma migration de índice foi criada**: nenhum custo chega perto de centenas de ms por causa de um scan.

- **Value help da NF mãe:** a lista e a contagem varrem `PURCHASE_INVOICES` inteira (3.243 páginas, cerca de 15 ms cada).
  Só roda ao abrir o diálogo, mas cresce com a tabela. Se pesar, o índice é `(CardCode, FutureDeliveryRole,
  InvoiceStatus, IssueDate DESC)`.
- **Cobertura no documento:** a busca do código do título varre `FINANCIAL_DOCUMENTS` a cada abertura (369 leituras,
  1,8 ms). O filtro `OriginType`/`OriginKey` não usa os índices filtrados existentes. Índice proposto: `(OriginKey)`.
- **Aba Entregas:** a consulta principal leva 19 ms. O resto são 311 instruções por chamada: o nome do fornecedor e o do
  armazém são buscados no SAP linha a linha. É o código da própria aba, não as consultas da cobertura.

### 4.5 JSON do esboço — PASS na montagem

`SapPurchaseInvoiceDraftBuilder.Build` com documentos lidos da cópia, impresso com o `System.Text.Json` padrão. **Não
foi conferido se o cliente da Service Layer omite os campos nulos.** Nomes e valores (`ReserveInvoice`, `DocumentReferences`,
`RefDocEntr`, `RefObjType`, `LinkRefTyp`) **não provados**: esperam o SAP real.

NF mãe:

```json
{
  "DocObjectCode": "oPurchaseInvoices",
  "CardCode": "F024839",
  "BPL_IDAssignedToInvoice": 3,
  "DocDate": "2026-12-28",
  "SequenceCode": -2,
  "PaymentGroupCode": null,
  "Comments": "SIAGRO siagro:14a DOC DE000090",
  "ClosingRemarks": null,
  "TaxExtension": {
    "Incoterms": "0", "Carrier": null, "Vehicle": null, "VehicleState": null, "NetWeight": 0.000, "GrossWeight": 0.000
  },
  "DocumentLines": [
    {
      "ItemCode": "P026031", "Quantity": 10000.000, "UnitPrice": 2.10000000, "WarehouseCode": "02", "Usage": 47,
      "BaseType": null, "BaseEntry": null, "BaseLine": null, "WithholdingTaxLines": null, "WTLiable": null
    }
  ],
  "TaxDate": "2026-12-28",
  "DocDueDate": "2026-12-28",
  "SequenceSerial": 618784,
  "SeriesString": "1",
  "SequenceModel": "39",
  "DiscountPercent": null,
  "DocumentReferences": null,
  "ReserveInvoice": "tYES",
  "U_ChaveAcesso": "41261239039039000158550010000618784091936066"
}
```

Remessa:

```json
{
  "DocObjectCode": "oPurchaseInvoices",
  "CardCode": "F024839",
  "BPL_IDAssignedToInvoice": 3,
  "DocDate": "2026-12-28",
  "SequenceCode": -2,
  "PaymentGroupCode": null,
  "Comments": "SIAGRO siagro:14a DOC DE000091",
  "ClosingRemarks": null,
  "TaxExtension": {
    "Incoterms": "0", "Carrier": null, "Vehicle": null, "VehicleState": null, "NetWeight": 0.000, "GrossWeight": 0.000
  },
  "DocumentLines": [
    {
      "ItemCode": "P026031", "Quantity": 4000.000, "UnitPrice": 2.10000000, "WarehouseCode": "02", "Usage": 47,
      "BaseType": null, "BaseEntry": null, "BaseLine": null, "WithholdingTaxLines": null, "WTLiable": null
    }
  ],
  "TaxDate": "2026-12-28",
  "DocDueDate": "2026-12-28",
  "SequenceSerial": 618785,
  "SeriesString": "1",
  "SequenceModel": "39",
  "DiscountPercent": null,
  "DocumentReferences": [
    { "RefDocEntr": 990005, "RefObjType": "rot_PurchaseInvoice", "LinkRefTyp": "lrt_00" }
  ],
  "ReserveInvoice": null,
  "U_ChaveAcesso": "41261239039039000158550010000618785012857427"
}
```

### 4.6 Concorrência — (a) e (b) PASS; (c) com uma janela fechada e uma aberta

Duas tarefas, cada uma com seu escopo e sua conexão, soltas por uma barreira, com atraso aleatório pequeno para varrer as
janelas. 40 repetições por cenário, salvo indicação. Nenhum deadlock e nenhum erro de SQL.

| Cenário | Desfechos | |
|---|---|---|
| (a) duas remessas de 70 t contra mãe de 100 t | 40x as duas confirmam; saldo −40 t, `PendingComplement`, sem vínculo repetido e sem título | PASS |
| (a) a mesma mãe confirmada duas vezes | 40x uma confirma e a outra é recusada (26 "somente pendente", 14 trava); sempre um título | PASS |
| (b) marcar mãe × vincular só o contrato | 30x as duas em sequência (`Kind` 5, um título); 10x uma recusada pela trava, com o papel, o `Kind` e o título coerentes | PASS |
| (b) marcar mãe × vincular entrega | 13x recusa pela trava; 27x recusa pela regra; nunca as duas; `Kind` e título certos | PASS |
| (c) vincular remessa × estornar o vínculo da mãe, antes da correção | 26x e 11x uma recusa a outra; **3x as duas passam** | **FAIL** (defeito 3) |
| O mesmo, depois de `41503d1e` (80 repetições) | 54x a remessa é recusada (49 pela regra, 5 pela trava); 26x o estorno é recusado (19 e 7); **0x as duas passam** | PASS |
| (c) gravar remessa × cancelar a mãe | 13x e 12x uma recusa a outra; **15x as duas passam** | **FAIL** (defeito 4) |
| (c) confirmar remessa × mãe estornada pela sincronização | 27x as duas passam (previsto no desenho: a remessa fica); 13x a remessa é recusada | sem erro de SQL |

Na primeira rodada, o (b) com entrega acusou FAIL por erro da conferência: ela esperava zero título na NF comum com
entrega, que gera um. Corrigida a conferência, o (b) rodou de novo e é esse o resultado da tabela.

As frequências do (c) são de um teste feito para forçar a colisão, não uma estimativa de uso. A causa era que cada operação
travava só o próprio documento. Desde `41503d1e`, criar vínculo de remessa toma também a trava da mãe, a mesma que o estorno do
vínculo dela toma, e só depois lê os vínculos da mãe. Gravar a remessa continua sem a trava da mãe (defeito 4).

Só a criação do vínculo à mão foi posta em corrida. Distribuição, conciliação e conversão usam a mesma trava, provada nos
testes em InMemory.

Depois da correção, o (b) rodou de novo com 80 repetições por variante: PASS nas duas.

### 4.7 `READ_COMMITTED_SNAPSHOT`

`is_read_committed_snapshot_on = 0` e isolamento de snapshot desligado nos quatro bancos, como nas origens. Leitura espera
escrita; os resultados da §4.6 valem para essa configuração. A da produção não foi consultada.

## 5. Defeitos

1. **Ações da entrega futura não funcionavam na aplicação real — corrigido em `a7a527e4`.** O modelo OData tem namespace
   `SIAGROB1` (`Program.cs`), mas a rota e a tela chamam `Default.X`, que não existia no `$metadata`. Pela URL da tela, o
   corpo do POST não era lido: "Encerrar remessas" respondia sempre "Informe o motivo." e "Informar NF mãe" nunca recebia a
   NF. O teste das ações montava o modelo sem namespace, em que `Default` é o padrão, e passava. As quatro ações agora são
   declaradas no namespace `Default` e o teste usa o do `Program.cs`. O frontend não muda, mas **falta conferir as quatro
   ações no navegador**.
2. **Excluir documento referenciado por outro respondia 500 — corrigido em `803cb50d`.** O usuário chegava lá sem nada incomum:
   cancelava a remessa, estornava a confirmação da mãe e a excluía. A exclusão agora recusa quando outro documento, em
   qualquer status, aponta para este ou para uma linha dele. A mesma guarda cobre a origem de devolução e a linha
   complementada, que tinham a mesma FK sem guarda; nesses dois casos o 500 não foi reproduzido no SQL Server.
   Excluir só a **linha** referenciada (`PurchaseInvoicesItemsDeleteService`) continua sem essa guarda; visto no código, não
   reproduzido.
3. **Remessa vinculada a contrato que a mãe deixou de cobrir, só em corrida — corrigido em `41503d1e`.** A entrega ficava
   coberta e sem título.
4. **Remessa pendente apontando para mãe cancelada, só em corrida — aberto por decisão do coordenador.** Consequência: a
   remessa fica pendente e não avança, porque confirmar é recusado com "A NF mãe informada não é uma NF mãe confirmada
   deste fornecedor.".

## 6. Não verificado aqui

- Service Layer: criação do esboço, `ReserveInvoice`, `DocumentReferences` e lançamento ao confirmar.
- `OPCH.isIns` e `PCH21` do SAP real: a estrutura de mentira foi criada a partir do que o código lê, então só prova que as
  consultas rodam contra ela.
- Telas no navegador.
- Produtor rural com contranota (fora do escopo da 3-B).
