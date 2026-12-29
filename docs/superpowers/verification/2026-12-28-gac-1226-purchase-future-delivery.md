# Verificação — GAC-1226 entrega futura na compra (3-B)

Data: 28/12/2026. Branch `feature/gac-1226-purchase-future-delivery`. Registro da Tarefa 14a: o que os testes em EF InMemory
não alcançam, conferido em SQL Server local.

| Passo | O que é | Estado |
|---|---|---|
| 14a | SQL Server local, com SAP e add-on de mentira | **feito** (este documento) |
| 14b | Navegador, com Service Layer e SAP de mentira | **feito** (seção "14b" no fim) |
| Demais | Service Layer e SAP real | **não executado aqui** |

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
rodada contra SQL Server. Depois do F7 e da guarda de linha (`1e4af431`): 13.389 verdes, 0 falhas.
Depois da revisão final (`c94a555b`): 13.405 verdes, 0 falhas.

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
   Excluir só a **linha** referenciada tinha o mesmo defeito, reproduzido na cópia para as duas referências (origem e linha
   complementada): 500. **Corrigido em `1e4af431`**, também ao salvar o documento sem a linha. `DELETE` da linha, `PUT` e `PATCH`
   do documento respondem 400 "Esta linha é referenciada por outro documento de entrada (nº DE000999). Exclua ou desvincule o
   documento que a referencia antes de excluir."; a linha não referenciada sai com 204.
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

## 14b — navegador com SAP de mentira

Data: 28/12/2026. Backend `1374dc15`, frontend `6107acd`. Tela real (Chromium por Playwright, 1500×950) contra Gateway, Web e
Reports locais, com Service Layer, TaxPlus, SAP e add-on de mentira. Nenhum código de produção foi alterado.

| Cenário | Resultado |
|---|---|
| A. Recurso desligado (cobertura off e `Erp=STANDALONE`) | PASS, com F8 |
| B. Naturezas em Integração SAP | PASS, com F9 |
| C. NF mãe por XML | PASS |
| D. Remessas | PASS nas regras; vincular à entrega só com o contorno do F5 |
| E. Excesso e falta | PASS, com F10 |
| F. Quatro ações manuais | PASS |
| G. Recusas | PASS; exclusão conferida pela API, pois a tela não tem esse botão |
| H. NF-e recebidas | PASS |
| I. Navegação | FAIL parcial: F6. O resto passou |
| J. Extrato do Contrato | PASS quando a linha da nota tem contrato; F7 quando só há vínculo de cobertura (corrigido em `af75dd8f`) |

**Nenhum defeito bloqueia os dados gravados. F5 merece correção antes da entrega ao usuário; F7 foi corrigido em `af75dd8f`.**

### Ambiente e prova do isolamento

- Conexões, URL da Service Layer e do TaxPlus por variável de ambiente, em um lançador que aborta se algum alvo não for local;
  `ASPNETCORE_ENVIRONMENT=FdVerify`, que não tem `appsettings` próprio. O `appsettings.Yokotobi-Development.json` não é lido.
- Prova: `sys.dm_exec_sessions` dos processos só mostrou os quatro bancos `_GAC1226FD`; o `netstat` só mostrou conexões
  locais; o login chegou ao registro da Service Layer de mentira com `CompanyDB = SAP_FAKE_GAC1226FD`; as notas lançadas
  (110962 a 111006) existem só lá.
- Capturas, scripts, registros e PDFs: `C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\fd14b\`
  (temporário, fora do repositório). Os nomes de arquivo citados abaixo são dessa pasta.

**Preparado por SQL, só nas cópias:** usuários de teste (removidos no fim); contratos B14-01 a B14-08 e B14-03M com romaneios e
alocações; naturezas 62 e 63 no SAP de mentira; filial 3 com `IssuesNfe = 1`; sincronização de notas desligada; seis NF-e no
add-on (15001 a 15006) com nota, linhas, `isIns` e `PCH21`; contrato B14-06 encerrado (recusa do F); remessa pendente apontando
para outro documento (recusa do G, desfeita). Para o STANDALONE: natureza, produto e endereço de parceiro, e regime da filial 3.
**Feito pela tela:** todos os documentos 14001 a 14013, 14021, 14022, 14031 e 15004; as adoções 15001, 15002, 15003 e 15006; os
vínculos, títulos, dação, encerramento e reabertura.

### A. Recurso desligado — PASS

- Cobertura desligada: importar NF-e 5922 não mostra "Entrega futura" nem "NF mãe" (`A1-off-form-mae.png`). O 14009 foi gravado
  com `FutureDeliveryRole: "None"` e sem seção de cobertura (`A2-off-salvo.png`). Mãe e contrato já existentes não mostram nada
  novo (`A3-off-mae-existente.png`, `A4-off-contrato.png`). A caixa mostra o aviso de cobertura desligada, mas continua com a
  coluna e o filtro (F8, `A5-off-caixa.png`).
- `Erp=STANDALONE`: detalhe da mãe, edição de mãe pendente e contrato sem nenhum texto novo; caixa fora do menu. NF-e 5922
  importada e gravada como documento comum, DE000993 (`A6-standalone-*.png`, `A7-standalone-form.png`, `A8-standalone-salvo.png`).

### B. Integração SAP — PASS

`POST SapIntegrationSettingsSave` 200 com 62 e 63; mantidos ao recarregar e ao salvar sem mexer; limpar a de remessa envia
`null` e preserva a da mãe. Zero e −5 respondem 400 "O código da utilização da entrega futura deve ser maior que zero.", testados
por requisição direta porque o campo só aceita a lista de valores (`B0` a `B4`).

### C. NF mãe por XML — PASS

- O CFOP 5922 sugere "NF mãe" e "COMPRA ENTREGA FUTURA"; a linha incluída depois recebe a mesma natureza. **A coluna mostra só
  o nome; o código 62 aparece apenas na requisição.**
- Confirmar lançou a nota 110962 com `ReserveInvoice: "tYES"`. O diálogo de vínculo só oferece "só o contrato" e "Distribuir nas
  entregas" não aparece. Nasceu o título FN000830, de R$ 210.000,00. Situação "Sem remessa" (`C1` a `C9`).

### D. Remessas — PASS nas regras

- XML 5117 com a chave da mãe: Remessa, mãe 14001 e natureza 63 sugeridas. Com a mãe ainda Pendente: Remessa sem mãe.
- À mão: a lista filtra `CardCode`, papel `Mother` e `Confirmed`; trocar o emitente limpa a mãe; sem emitente, avisa.
- Confirmar envia a referência à nota da mãe (`PCH21`). O seletor traz só o contrato da mãe. Nenhuma remessa gerou título.
- A mãe passou de "Em andamento" a "Concluída". No contrato, as duas entregas aparecem "Conciliado", com 14002-1 e 14010-1.
- Mãe sem contrato: "A NF mãe desta remessa não cobre nenhum contrato que esta linha possa usar." (`T1-mae-sem-contrato.png`).
- Leitura da mãe derrubada no navegador: aviso "Não foi possível consultar os contratos da NF mãe…" e lista completa (7
  contratos); reaberto sem a falha, some o aviso e fica só o B14-03 (`T2-falha-leitura-mae.png`, `T3-reaberto-normal.png`).
- Trocar o papel não sobrescreve a natureza já preenchida (`T4-troca-papel.png`).
- **O vínculo com a entrega só foi possível marcando e desmarcando "Só o contrato" (F5).**

### E. Excesso e falta — PASS

- Mãe 14005 (soja 10 t, milho 5 t) e remessa 14006 (soja 12 t, milho 5 t): "Pendente de complemento", tabela por produto com a
  soja destacada em −2.000 kg e −R$ 4.200,00, na mãe e na remessa (`E5`, `E6`). Mãe de um produto não mostra essa tabela.
- Mãe 14007 (50 t) com remessa de 20 t: o encerramento do contrato foi recusado com título aberto (400, regra de antes). Depois
  da dação encerrou, e a mãe e o contrato passaram a "Pendente de devolução", 30.000 kg (`E13`, `E15`, `E16`).
- A tabela do contrato traz os totais da mãe inteira, mesmo quando ela cobre dois contratos (B14-03 e B14-03M).

### F. Ações manuais — PASS

Todas dentro do `$batch`, em `POST PurchaseInvoices(<chave>)/Default.<ação>`:

| Ação | Corpo | Resposta | Recusa provocada (400, um só diálogo de erro) |
|---|---|---|---|
| `PurchaseInvoicesMarkAsFutureDeliveryMother` | `{}` | 204 | "Reabra o contrato B14-06 antes de marcar como NF mãe."; "Estorne os vínculos com entregas antes de marcar como NF mãe." |
| `PurchaseInvoicesCloseFutureDeliveryRemittances` | `{"Reason":"Fornecedor não vai remeter o saldo"}` | 204 | "As remessas desta NF mãe já estão encerradas." |
| `PurchaseInvoicesReopenFutureDeliveryRemittances` | `{}` | 204 | "As remessas desta NF mãe não estão encerradas." |
| `PurchaseInvoicesSetFutureDeliveryMother` | `{"MotherKey":"1ab94bec-…"}` | 204 | "O produto P000802 não consta na NF mãe nº 14001." |

- **Marcar:** 14011, comum, confirmada e já vinculada. Sem recarregar: papel "NF mãe", bloco "Sem remessa", sai "Distribuir nas
  entregas" e nasce o título FN000835, de R$ 63.000,00 (`F1`, `F2`, `F5-marcada.png`).
- **Encerrar:** motivo vazio ou só espaços não envia nada e mostra "Informe o motivo."; depois, "Remessas encerradas por e2eadm em
  28/12/2026 18:12. Motivo: …" e "Pendente de devolução". Na recusa o diálogo fica aberto com o texto digitado (`F6`, `F7`, `F9`).
- **Informar NF mãe:** o aviso "Remessa sem NF mãe no Siagro…" some. Mãe com remessas encerradas é aceita, como manda a spec §8.
- As recusas de encerrar e reabrir foram provocadas mudando o estado por outra requisição, com o diálogo já aberto.
- Clique duplo gerou uma só requisição nas quatro. "Encerrar" não é oferecido a quem não é mãe.
- Sem `FISCAL_COVERAGE_MANAGE`: bloco visível só em documento com papel e nenhum botão; "Encerrar" por chamada direta dá 403 (`K1`, `K2`).

### G. Recusas — PASS

- Trocar o papel com vínculo vivo: `PATCH {"FutureDeliveryRole":"None"}` 400 "Estorne os vínculos de cobertura deste documento
  antes de alterar a entrega futura." (`G1-recusa-papel.png`).
- Confirmar remessa sem mãe: 400 "Informe a NF mãe desta remessa antes de confirmar.".
- Excluir mãe referenciada: 400 "Este documento é referenciado por outro documento de entrada (nº DE000977)…". **Feito por
  `DELETE` direto.** Pela tela, estornar e cancelar a mãe dão 400 "Esta NF mãe tem remessas vinculadas (nº 14006)…".
- Confirmado pela URL `/edit`: papel e mãe somente leitura. O formulário abre com "Salvar" ativo, e gravar outro campo dá 400
  "Somente documento pendente pode ser alterado…" (`G4*.png`).

### H. NF-e recebidas — PASS

- Coluna "Entrega futura"; filtro com um papel, com dois e limpo. O Excel traz a coluna com "NF mãe" e "Remessa" (`caixa.xlsx`).
- Adoção: 15001 (`isIns = 'Y'`) virou NF mãe; 15002 (com `PCH21`) já nasceu ligada a ela; 15003 e 15006 (sem `PCH21`) nasceram com
  o aviso e "Informar NF mãe" (`H5` a `H9`). As não lançadas 15004 e 15005 abrem o formulário com papel e natureza certos.

### I. Navegação — FAIL parcial

- Com a leitura do bloco atrasada em 1,5 s, a sequência mãe → remessa → outra mãe → comum → mãe nunca mostrou o bloco anterior.
- Voltar do navegador com a confirmação aberta: o diálogo permanece, e os botões funcionam depois. Com a **lista de NF mãe**
  aberta, Voltar e Avançar tiram o filtro do emitente (F6).
- Nenhum "Must not change a property before it has been read" e nenhum 404 de propriedade.
- Respostas 4xx: só as recusas acima, o 403 sem permissão, validações de preenchimento e o 401 antes do login.
- Console: as recusas; o aviso de `selectionChange` (F5); "Request canceled: POST PurchaseInvoices" ao importar XML ou
  cancelar; `value`/`editable` em `sap.m.Text`. Mais o ruído do ambiente: `Component-preload.js`, `i18n_pt_BR`, cachebuster,
  LREP e `market/module` 404, `/odata/` 405 e política de `unload`.

### J. Extrato do Contrato — PASS com ressalva

PDF real, `POST /reports/ContractStatement/purchase/<chave>/print` 200. No B14-02, com o contrato escolhido na linha das notas: 14021
"Normal" com 10.000 kg e R$ 21.000,00; 14022 "Remessa" com quantidade, preço e valor em branco; total igual ao da mãe
(`J-extrato-B14-02.pdf`). No B14-01 e no B14-04, cobertos só por vínculo, as notas não apareciam (F7).

### Defeitos (14b)

| # | Gravidade | Defeito | Onde olhar |
|---|---|---|---|
| F5 | Média-alta; já existe na `main` | No diálogo "Vincular saldo", escolher o contrato não busca as entregas e a tela afirma "Este contrato não tem entrega (romaneio) para vincular.". `sap.m.Select` não tem o evento `selectionChange`; o certo é `change`. Contorno: marcar e desmarcar "Só o contrato". Reproduzir: remessa confirmada → Vincular saldo → contrato com romaneio | `PurchaseCoverageLinkDialog.fragment.xml` (frontend) |
| F6 | Baixa-média | A lista de NF mãe perde o filtro do emitente e mostra mães de outros fornecedores. Reproduzir: abrir a lista, Voltar e Avançar no navegador; a segunda consulta sai sem `CardCode`. Não foi testado escolher uma dessas mães | `BaseController.ts` (`selectFutureDeliveryMother`), `DialogHelper.ts` |
| F7 | Média; a consulta já é assim na `main` | O extrato só lê notas com contrato na linha. Nota coberta só por vínculo não aparece: B14-01 mostra faturado 0 e diferença fiscal × financeiro de −R$ 210.000,00 | `ContractStatementReportService.cs`. **Corrigido em `af75dd8f`**, ver abaixo |
| F8 | Baixa | Com a cobertura desligada, a caixa continua com a coluna e o filtro "Entrega futura" | `view/sapReceivedDfes/Main.view.xml` |
| F9 | Baixa | A API aceita natureza inexistente (99999 → 200). A tela não permite | `SapIntegrationSettingsService.cs` |
| F10 | Baixa | Encerrar ou reabrir o contrato não atualiza a tabela "Entrega futura" dele; só ao entrar de novo | `purchaseContracts/Detail.controller.ts` |
| F11 | Cosmética | "Vincular saldo" e a coluna Situação passam da borda em 1500 px com o menu aberto; a remessa aparece como "Normal" em "NFs do contrato"; o rótulo "NF mãe" não está ligado ao campo; a lista de NF mãe reabre com a linha antiga marcada | telas de entrada e de contrato |

### F7 — correção (`af75dd8f`)

**Causa:** a consulta do bloco fiscal filtrava só `PurchaseInvoiceItem.PurchaseContractKey` e não lia
`FISCAL_COVERAGE_LINKS`. A NF mãe nunca precisa do contrato na linha: ela cobre o contrato pelo vínculo. A aba "Entregas"
(`CoverageSql`, `CoverageLinksSql`) não tem o defeito.

**Regra:** vale o contrato do vínculo `Active` (spec de 24/12, §7.2), de `Kind` 0 ou 5.

- Linha sem este contrato: entra pelo kg e R$ vinculados a ele.
- Linha com este contrato: entra inteira, com ou sem vínculo com ele, menos o que está vinculado a outros contratos.
- Remessa: listada, em branco. Vínculo `Pending` ou `Reversed`: não conta.

Serviço do extrato lido na cópia, antes e depois:

| Forma | Contrato | Faturado antes | Faturado depois | Fiscal × financeiro antes → depois |
|---|---|---|---|---|
| Mãe + remessas, só vínculo | B14-01 | 0 | 100.000 kg, R$ 210.000,00 | −210.000,00 → 0,00 |
| Mãe + remessa, só vínculo | B14-04 | 0 | 50.000 kg, R$ 105.000,00 | −105.000,00 → 0,00 |
| Só a mãe, vínculo | B14-05 | 0 | 30.000 kg, R$ 63.000,00 | −63.000,00 → 0,00 |
| Nota comum, só vínculo (sem entrega) | B14-06 | 0 | 30.000 kg, R$ 63.000,00 | 0,00 → 63.000,00 |
| Mãe + remessa com contrato na linha | B14-02 | 10.000 kg, R$ 21.000,00 | igual | igual |
| Nota comum com contrato na linha, sem vínculo | 00004436 | 90.950 kg, R$ 193.805,00 | igual | igual |
| Contrato na linha e vínculo com ele | 00004438 | 115.000 kg, R$ 241.500,00 | igual | igual |
| Contrato na linha, vínculo com outro | 00001161 | 81.810 kg, R$ 163.620,00 | 49.560 kg, R$ 99.120,00 | 77.180,00 → 12.680,00 |
| O outro contrato do caso acima | 00003697 | 55.000 kg, R$ 111.375,00 | 87.250 kg, R$ 175.875,00 | 46.875,00 → 111.375,00 |
| Só vínculo estornado (comum; mãe) | FD611108; FD620490 | 0 | 0 | igual |

- **Muda números já vistos na parte A:** nota comum vinculada só pela cobertura passa a contar, e a vinculada a contrato
  diferente do da linha muda de contrato. Sem vínculo, nada muda.
- No B14-06 a diferença nova é real: nota comum vinculada sem entrega não gera título.
- NF do produtor com contranota, linha em outra unidade e PDF: ver "Revisão final — correções".

### Revisão final — correções

| Item | Premissa | Resultado |
|---|---|---|
| I1. Extrato mistura kg e a unidade da linha | Confirmada | Corrigido em `e5be9cd6` |
| I2. NF do produtor e contranota contam duas vezes | Confirmada | Corrigido em `e5be9cd6` |
| M1. Remessa lançada sem a referência da mãe | **Falsa** | Nada mudou |
| M2. Remessa sem aviso quando a mãe é cancelada no SAP | Confirmada | Corrigido em `c94a555b` |
| M3. Papel barra o firme antigo com a cobertura desligada | Confirmada | Corrigido em `ecdd3ac5` |

**I1.** A parte vinculada sai na unidade da linha, na proporção do R$, com o preço da linha.

**I2.** O par conta uma vez:

- Contranota confirmada com contrato na linha: conta ela, e a linha do produtor sai.
- Contranota sem contrato na linha: conta a parte vinculada dela, e a linha do produtor fica só com o que falta vincular. Sem
  vínculo nenhum, a do produtor conta inteira: tirá-la faria a compra sumir do extrato.
- Contranota pendente ou cancelada: conta a do produtor, e a pendente não soma com ela.

Serviço do extrato lido na cópia, antes e depois. Os contratos `FDR-*` foram criados por SQL na cópia para este teste:

| Caso | Contrato | Faturado antes | Faturado depois | Fiscal × financeiro antes → depois |
|---|---|---|---|---|
| Mãe de 1.000 SC, só vínculo | FDR-SC1 | 60.000 a R$ 2,10 | 1.000 SC a R$ 126,00 | 0,00 → 0,00 |
| Linha de 100 SC, 40 vinculadas a outro contrato: o da linha | FDR-SC2 | 60 SC a R$ 120,00 | igual | igual |
| O outro contrato do caso acima | FDR-SC3 | 2.400 a R$ 2,00 | 40 SC a R$ 120,00 | igual |
| Par no contrato X, contranota vinculada a Y: X | FDR-AX | 1.000 kg | 0 | 2.000,00 → 0,00 |
| O contrato Y do caso acima | FDR-AY | 1.000 kg | igual | igual |
| Contranota sem contrato, vinculada ao do produtor | FDR-BX | 2.000 kg | 1.000 kg | 4.000,00 → 2.000,00 |
| Pares reais | 00001352 | 136.660 kg, R$ 269.903,50 | 73.330 kg, R$ 144.826,75 | 171.153,50 → 46.076,75 |

- No 00001352 saíram as NFs do produtor 6001, 6002 e 6003 e a contranota pendente DE000045; ficou a NF 6005, dela.
- B14-01, 00001161 e 00003697: sem mudança.
- **Muda números já vistos:** todo contrato com NF de produtor e contranota passa a mostrar menos.

**M1.** `SapPurchaseInvoiceDraftBuilder.Build` recusa a remessa com mãe sem `DocEntry`, com "Lance a NF mãe no SAP antes da
remessa.": nenhum caminho monta o esboço sem a referência. `EnsureCanPostAsync` e `PostAsync` recusam antes, inclusive na nova
tentativa com esboço que sobrou. A adoção de uma nota já lançada não monta esboço. Os quatro caminhos já têm teste em
`SapPurchaseInvoiceFutureDeliveryPostingTests`.

**M2.** Quando a sincronização devolve a mãe a Pendente, as remessas não canceladas recebem "A NF mãe desta remessa foi
cancelada." em `SapPendingReason`, o campo que a faixa do documento já mostra.

- Há um aviso por documento: o que já está lá fica, e o da mãe aparece quando a sincronização tira o outro.
- Sai quando a mãe é confirmada de novo ou a remessa troca de mãe. Com a cobertura desligada, não é gravado.
- Se o Siagro recusar o estorno (mês fechado, título baixado), a mãe continua Confirmada e as remessas não avisam.

**M3.** Com a cobertura desligada, a conciliação antiga ignora o papel gravado. Três testes desta branch fixavam o contrário e
foram ajustados.

**PDF.** Gerado pelo serviço de relatórios local para B14-01, FDR-SC1 e 00001352 e conferido na imagem: linhas e totais iguais
aos do serviço. No FDR-SC1 o cabeçalho mostra R$ 2,10 porque o contrato de teste foi copiado do B14-01.

**Não verificado nesta rodada:** o aviso do M2 no navegador e contra SQL Server, e o M3 contra SQL Server. Os dois têm só
testes com banco em memória.

### Não verificado (14b)

- SAP, Service Layer e TaxPlus reais: a resposta é de mentira e não prova nomes de campo nem regras do SAP.
- Contranota de produtor rural (fora do escopo) e telas de celular ou tablet.
- Exclusão da mãe pela tela: não há botão "Excluir" em Documentos de Entrada.
- "Extrato com Lotes": não foi gerado.

## 14b-2 — passada final no navegador

28/12/2026, 19:41–20:20. Backend `2b3ca293` (Debug recompilado) e frontend `51233ba` (`ui5 serve`, sem build), usuário de
teste com o perfil ADMIN na Filial Pilar, 1500×950. Capturas (`22-*`, `21-*`…) e logs em
`C:\Users\Penalva\AppData\Local\Temp\claude\s\907668927193\scratchpad\fd14b\`.

| Item | Resultado |
|---|---|
| 1. Diálogo de vínculo (F5) | PASS |
| 2. Voltar com lista aberta (F6) | PASS em (a) a (d); (e) com um erro de console (F12) |
| 3. NF-e recebidas (F8) | PASS; exportação com a cobertura desligada NÃO VERIFICADA |
| 4. Encerrar e reabrir contrato (F10) | PASS |
| 5. Larguras 1366 e 1500 (F11) | PASS |
| 6. Correções da revisão final | PASS |
| 7. Confirmações abertas no Voltar | Observado: F13 |
| 8. Correções do backend pelas telas | PASS; ver F14 |
| 9. Quatro ações manuais | PASS |
| 10. Suíte unit+OPA | FAIL no comando pedido: OPA 0/1 (F15); unit 1244/1245 |

### Prova do isolamento (14b-2)

- O lançador parou em "ok" para as cinco conexões e as duas URLs do SAP, todas em `localhost`/`127.0.0.1`.
- `sys.dm_exec_sessions` por PID, antes dos cenários e de novo no fim deles: só bancos `_GAC1226FD`.
- Conexões TCP estabelecidas dos processos: só endereços locais. Nenhum `192.168` nos logs.
- A Service Layer só é chamada ao lançar nota. No primeiro uso (reconfirmação da 14021, 20:02:39) `Login`, `Drafts`,
  `SaveDraftToDocument` e a consulta da nota chegaram ao servidor de mentira em 127.0.0.1:50850.

### Evidências

**1. F5.** Escolher o contrato chama `GET PurchaseCoverageLinkableDeliveries(...)` → 200 e lista a entrega com "Só o contrato"
ainda desmarcado.

- Remessa 14006, soja, B14-03: B14-03-E1 listada e vinculada (`POST PurchaseCoverageCreateLink` → 200).
- NF comum 14009: trocar B14-08 por B14-02 e voltar troca a lista a cada escolha; vínculo → 200.
- NF mãe 14021: sem caixa de seleção, sem entregas e sem requisição de entregas.
- Capturas `21-14006-soja.png`, `21-14009-comum.png`, `21-14021-mae.png`.

**2. F6.** Camada de bloqueio e diálogos foram contados no DOM: 1 e 1 com a lista aberta, 0 e 0 depois do Voltar.

- (a) Remessa 14004 em edição: Voltar fecha a lista e a página de baixo responde. Avançar e reabrir: só as 7 mães confirmadas
  do emitente F024900 (o banco tem milhares de outros), com `CardCode eq 'F024900'` no `$filter`.
- (b) Fornecedor e Produto em Contratos de Compra, Produto em Cargas, Depositante em Lotes e Emitente no Documento de Entrada:
  Voltar, reabrir e escolher; o valor entra no campo.
- (c) Cancelar, navegar, voltar e escolher: o valor entra, nos mesmos campos.
- (d) "Novo adiantamento": Cancelar e Esc na lista de contrato ou de conta não fecham o diálogo pai; o contrato escolhido entra.
  Com a lista de conta aberta, o Voltar fecha só a lista; o diálogo pai continua aberto (já conhecido).
- (e) Nenhum erro de controle destruído ou ID duplicado. Também foi feito o Voltar em Produto, Natureza e Contrato da linha da
  entrada e em quatro campos do Documento de Saída. O único erro novo é o F12.
- Capturas `22-*.png`.

**3. F8.** Ligada: coluna e filtro presentes; "NF mãe" gera `FutureDeliveryRole eq 'Mother'` e só mostra mães; o Excel tem a
coluna "Entrega futura" (3.337 linhas). Desligada: coluna e filtro ausentes, com a faixa de cobertura desligada.

- A tela recusa desligar com vínculos ("já existem vínculos de compra"), por isso o desligamento foi por SQL na cópia, desfeito
  em seguida.
- Capturas `23-on-mae.png`, `23-off.png`.

**4. F10.** B14-04, NF mãe 14007, sem sair da página: Encerrar (200) → `GET PurchaseCoverageForContract` e "Pendente de
devolução"; Reabrir (200) → "Em andamento". Capturas `24-encerrado.png`, `24-reaberto.png`.

**5. F11.** A 1366 px as quatro colunas "da linha" e "vinculado" descem para baixo da linha; a 1500 px, só as duas de
"vinculado". Largura excedente 0 nas duas tabelas. "Vincular saldo" inteiro na célula em NF comum (14009) e mãe (14021).
No contrato B14-01, a 14001 aparece como "NF mãe" e as 14002 e 14010 como "Remessa". Capturas `25-*.png`.

**6. Revisão final.**

- "Encerrar remessas" na 14021, Voltar para a 14007: diálogo fechado, nenhum POST, com e sem motivo digitado. Depois, o
  encerramento normal na 14021 → 204. A trava da confirmação não chegou a ser exercida: o diálogo já fecha na troca de rota.
- Papel "NF mãe" e Salvar em 0,6 s (14041): o POST leva `FutureDeliveryRole: Mother` e `UsageCode: 62`; aviso e navegação
  normais. Na edição seguinte o PATCH leva só `Comments`.
- "Incluir Item": a natureza já está na linha no mesmo instante, e o POST da linha leva `UsageCode: 62`.
- 14004 com mãe, papel em "Não": `PATCH {"FutureDeliveryRole":"None","PurchaseInvoiceOriginKey":null}` → 204.

**7. Confirmações abertas no Voltar.** "Reabrir remessas" (14021 → 14007) e "Marcar como NF mãe" (14012 → 14013): a
confirmação continua aberta sobre o outro documento. "Sim" não envia nada e nenhum dos dois documentos muda: F13.

**8. Backend pelas telas.**

- Extrato, PDF aberto pelo botão e conferido na imagem (`ext-*.png`): B14-01 com 100.000 kg e R$ 210.000,00, diferença 0;
  FDR-SC1 com 1.000 SC a R$ 126,00; 00001352 com 73.330 kg e R$ 144.826,75, diferença de R$ 46.076,75. A mãe sai com o tipo
  "Normal" no PDF.
- Linha referenciada (referência de complemento criada por SQL na 14004 e desfeita): o `DELETE` responde 400 com "Esta linha é
  referenciada por outro documento de entrada (nº DE000977)…", em um só diálogo, e a linha continua no documento. Ver F14.
- Mãe cancelada no SAP: 14021 cancelada por SQL no SAP de mentira; "Atualizar situação" (`POST PurchaseInvoicesRefreshSapStatus`
  → 200) devolve a mãe a Pendente e a 14022 mostra "A NF mãe desta remessa foi cancelada." Confirmada de novo (nota 111008),
  a faixa sai. Capturas `28-remessa-aviso.png`, `28-remessa-sem-aviso.png`.

**9. Ações manuais.** Todas em `POST PurchaseInvoices(chave)/Default.…`, dentro do `$batch`:

| Ação | Documento | Resposta |
|---|---|---|
| `PurchaseInvoicesCloseFutureDeliveryRemittances` | 14021 | 204 |
| `PurchaseInvoicesReopenFutureDeliveryRemittances` | 14021 | 204 |
| `PurchaseInvoicesMarkAsFutureDeliveryMother` | 14012 | 400 com o contrato B14-06 encerrado; 204 depois de reaberto |
| `PurchaseInvoicesSetFutureDeliveryMother` | 15007 | 204 |

A 15007 foi criada por SQL no SAP e no add-on de mentira e adotada pela tela.

**10. Suíte.** Com a stack parada, `ui5-test-runner --url http://localhost:8080/test/testsuite.qunit.html`: unit 1244/1245 (só a
falha conhecida `PaymentReleaseExportHelpers`), OPA 0/1, "Opa timeout after 15 seconds". Rodada extra com `--parallel 1`: OPA 1/1
e unit 1244/1245.

### Defeitos (14b-2)

- **F12 — baixa.** Documento de Entrada → Incluir, abrir a lista do Emitente e usar o Voltar do navegador: a lista fecha, mas o
  console mostra `TypeError: Cannot read properties of undefined (reading 'checkSuspended')` em `openIssuerValueHelp`
  (`controller/purchaseInvoices/BaseController.ts`). A lista agora responde ao navegar, e o método lê o documento novo que o
  Voltar já descartou. Repetido duas vezes; sem efeito visível, e reabrir e escolher funciona. O campo só foi testado assim na
  inclusão.
- **F13 — baixa.** Confirmar "Reabrir remessas" ou "Marcar como NF mãe" depois do Voltar não faz nada e não avisa o usuário. O
  console mostra `TypeError … (reading 'bindContext')` em `invokeFutureDeliveryAction`. Nenhum documento errado é alterado, e as
  ações seguintes funcionam.
- **F14 — média-baixa.** Quando o servidor recusa a exclusão da linha, o erro aparece junto com o aviso "Documento alterado." e a
  tela volta para o detalhe. `Edit.controller.ts` decide pelo `hasPendingChanges`, que é falso porque a exclusão recusada é
  desfeita. Pelo código, vale para qualquer recusa de exclusão de linha; só esta foi vista. O trecho não é das correções desta
  rodada.
- **F15 — baixa, só teste.** O OPA estoura 15 s quando o executor roda as duas páginas em paralelo, mesmo com a máquina livre, e
  passou com `--parallel 1` (uma rodada).

### Não verificado (14b-2)

- Exportação com a cobertura desligada: o botão fica desabilitado, porque a tela não consulta nada nesse estado.
- Aviso da mãe cancelada pela rodada automática: só pelo "Atualizar situação".
- SAP, Service Layer e TaxPlus reais.

## 14c — SAP de teste real

Feita em 28/12/2026, com autorização do usuário dada na hora ("pode"). Backend `78dbbdaa`, `Erp=SAPB1`. As duas escritas
no SAP saíram da confirmação do Documento de Entrada pela API da aplicação (Gateway local); da minha parte só houve
leitura (SELECT e GET na Service Layer). A tela não foi usada: ela já foi conferida na 14b.

### Prova do ambiente

- Siagro: cópias locais novas `IDX_SIAGRO_DEV_GAC1226FD_REAL` e `IDX_SIAGRO_COMMON_GAC1226FD_REAL`, tiradas das cópias
  `_GAC1226PC_REAL` e migradas com `--connection` explícito. Sessões SQL da Web só nessas duas.
- A linha de `COMPANIES` da cópia ainda apontava para o banco de origem; a Web recusou subir (migration pendente) e o
  apontamento foi corrigido na cópia antes de qualquer chamada.
- SAP: `ConnectionStrings:SapDB` e `SAPB1:CompanyDB` = `SBO_YOKOTOBI_YJ_TST` (o lançador aborta se não forem);
  `db_name()` = `SBO_YOKOTOBI_YJ_TST`, empresa "Z261117 Empresa Teste".
- Add-on fiscal: banco local vazio. O `DBInvOne` não foi lido. O único erro no log da Web é a cópia das NF-e recebidas
  reclamando desse banco vazio.
- Nenhum pedido ao SAP estava pendente na cópia antes de subir. Nada foi transmitido à SEFAZ nem ao TaxPlus: as duas
  notas são de terceiro, com chave sintética de dígito verificador correto.
- Gateway de produção não chamado. Web 51110 e Gateway 51120, parados pelo PID; usuário descartável apagado.

### Resultado — PASS

| Documento | Siagro | SAP |
|---|---|---|
| NF mãe, 1.000 kg de P026031 a R$ 2,00, F022920, filial 3 | `DE000022`, Confirmado, papel NF mãe | Esboço 131491 → `OPCH` 139159 |
| Remessa, 400 kg, apontando a mãe | `DE000023`, Confirmado, papel Remessa | Esboço 131492 → `OPCH` 139160 |

NF mãe (`OPCH` 139159):

- `isIns` = 'Y'; pela Service Layer, `ReserveInvoice` = "tYES". O nome do campo está certo e a marca sobrevive a
  `Drafts` + `SaveDraftToDocument`.
- Utilização 62, CFOP 1922, código de imposto `1922-F01`, depósito 02, `SeqCode` −2, modelo 39, `DocTotal` 2.000,00.
- `DocStatus` O, `InvntSttus` O, nenhuma linha em `OINM`: igual à mãe 139003 lançada pela Yokotobi.

Remessa (`OPCH` 139160):

- `isIns` = 'N', utilização 56, CFOP 1117, `1117-F01`, `DocTotal` 0,00, `DocStatus` C, sem `OINM`: igual às remessas
  reais (139085, 139086).
- `PCH21`: uma linha, `RefDocEntr` 139159, `RefObjType` 18 ("rot_PurchaseInvoice" na Service Layer), `RefType` S,
  com CNPJ, modelo, série e número da mãe preenchidos pelo SAP.

Uma rodada da sincronização passou depois dos dois lançamentos: os documentos seguiram Confirmados, com o papel e sem
aviso. O CFOP e o código de imposto voltaram do SAP para as linhas.

### Observado

- **A linha de `PCH21` difere das digitadas no SAP em duas colunas:** `ObjectType` 112 (o do esboço) em vez de 18, e
  `LinkRefTyp` nulo em vez de '00', embora o Siagro envie "lrt_00". O esboço já volta da Service Layer com
  `LinkRefTyp` nulo. As notas de venda com referência que o Siagro lança desde o projeto 2 ficam iguais (`INV21`, 4
  linhas com 112 e nulo). Não foi conferido se a aba "Referência NF" do SAP mostra a linha.
- `AccessKey` da referência fica nulo, como em todas as remessas reais menos uma.

### Não verificado (14c)

- A tela do SAP (aba Imposto, "Referência NF") para a nota 139160.
- Cancelamento de NF mãe e de remessa pelo Siagro no SAP real.
- Adoção de mãe e remessa lançadas direto no SAP, com dado real.
- Vínculo de cobertura e título no SAP real: as duas notas foram lançadas sem contrato.

### Deixado na `SBO_YOKOTOBI_YJ_TST`

`OPCH` 139159 (NF mãe) e 139160 (remessa), fornecedor F022920, comentários "SIAGRO … DOC DE000022/DE000023". Os esboços
131491 e 131492 ficaram fechados.
