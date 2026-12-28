using System.Reflection;
using System.Text.RegularExpressions;
using SiagroB1.Application.Services.PurchaseContracts;

namespace SiagroB1.Application.Tests.PurchaseContracts;

/// <summary>
/// A aba "Entregas" do contrato de compra travava (timeout de 30 s) atrás de qualquer escrita em andamento:
/// o banco roda READ COMMITTED com RCSI desligado e só uma tabela tinha NOLOCK. Estes testes garantem que
/// TODA tabela referenciada (FROM/JOIN, inclusive nas subconsultas do OUTER APPLY) leva <c>WITH (NOLOCK)</c>.
/// As constantes são privadas e o projeto não tem InternalsVisibleTo, então são lidas por reflexão.
/// </summary>
public class PurchaseContractsGetAllocationsByContractSqlTests
{
    private static readonly Regex TableReference = new(
        @"\b(FROM|JOIN)\s+(\w+)(?:\s+(?!WITH\b|ON\b|LEFT\b|JOIN\b|WHERE\b|OUTER\b)(\w+))?\s*(WITH\s*\(\s*NOLOCK\s*\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string ReadSql(string field) =>
        (string)typeof(PurchaseContractsGetAllocationsByContractService)
            .GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

    // Remove comentários de linha (-- ...) para não confundir "FROM"/"JOIN" citados em texto.
    private static string StripComments(string sql) => Regex.Replace(sql, @"--[^\r\n]*", "");

    [Theory]
    [InlineData("SQL")]
    [InlineData("LinksSql")]
    [InlineData("TransshipmentExitsSql")]
    [InlineData("TransshipmentOriginPurchasesSql")]
    [InlineData("CoverageSql")]
    [InlineData("CoverageLinksSql")]
    public void Every_table_reference_has_nolock_hint(string field)
    {
        var sql = StripComments(ReadSql(field));
        var matches = TableReference.Matches(sql);

        Assert.NotEmpty(matches);
        var missing = matches.Where(m => !m.Groups[4].Success).Select(m => m.Groups[2].Value + " " + m.Groups[3].Value).ToList();
        Assert.True(missing.Count == 0, $"{field}: tabelas sem WITH (NOLOCK): {string.Join(", ", missing)}");
    }

    [Fact]
    public void Main_query_references_all_expected_tables()
    {
        var sql = StripComments(ReadSql("SQL"));
        // 1 FROM + 19 LEFT JOIN + 3 do 1o OUTER APPLY (PFR, PII, PI) + PA2 + RG = 25 referências.
        Assert.Equal(25, TableReference.Matches(sql).Count);
    }

    /// <summary>
    /// GAC-1216: a coluna "Carga" da aba Entregas. O romaneio de compra não carrega ShipmentLoadKey —
    /// a carga é a da perna de venda da Expedição. Quando a liberação da carga foi trocada
    /// (GAC-1177) a perna original sai da carga, e o elo passa a ser o documento da troca; os
    /// romaneios de quebra/sobra de descarga chegam à carga pela nota conferida.
    /// </summary>
    [Fact]
    public void Main_query_resolves_the_load_code_of_each_delivery()
    {
        var sql = StripComments(ReadSql("SQL"));

        Assert.Matches(@"ELSE COALESCE\(SLOAD\.Code, CHGLOAD\.Code, DLOAD\.Code\)\s+END AS LoadCode", sql);
        Assert.Contains("SLOAD.[Key] = SALES.ShipmentLoadKey", sql);
        Assert.Contains("CHG.[Key] = COALESCE(ST.ReplacedByShippingReleaseChangeKey, ST.ShippingReleaseChangeKey)", sql);
        Assert.Contains("CHGLOAD.[Key] = CHG.ShipmentLoadKey", sql);
    }

    /// <summary>
    /// GAC-1212: a coluna "Quantidade" mostra o sinal do ledger — o que abate o contrato (Compra,
    /// Compl.Qtd., Sobra Descarga) positivo e o que devolve saldo (Dev.Compra, Quebra Descarga)
    /// negativo, como no contrato de venda. Antes a consulta invertia o sinal das devoluções e a
    /// conferência do saldo exigia ler o tipo de cada linha.
    /// </summary>
    [Fact]
    public void Main_query_shows_the_allocation_volume_with_its_ledger_sign()
    {
        var sql = StripComments(ReadSql("SQL"));

        Assert.Contains("PA.Volume AS Volume", sql);
        Assert.DoesNotContain("PA.Volume * -1", sql);
    }

    /// <summary>
    /// GAC-1214 rodada 3: devolução e reentrega vêm do próprio ledger (alocações derivadas da liberação
    /// de devolução). O gerador 12 é "Devolução"/LoadRefusal; o 7/13/12 que consome a liberação é
    /// "Reentrega"/ReturnRedelivery. A liberação do gerador é filtrada pelo contrato da linha, para que
    /// um gerador com liberações em vários contratos não duplique nem contamine as linhas.
    /// </summary>
    [Fact]
    public void Main_query_labels_sales_return_rows()
    {
        var sql = StripComments(ReadSql("SQL"));

        Assert.Contains("'Devolução'", sql);
        Assert.Contains("'Reentrega'", sql);
        Assert.Contains("'LoadRefusal'", sql);
        Assert.Contains("'ReturnRedelivery'", sql);
        Assert.Matches(@"SHIPMENT_RELEASES\s+\w+\s+WITH\s*\(\s*NOLOCK\s*\)", sql);
        Assert.Contains("RG.PurchaseContractKey = PA.PurchaseContractKey", sql);
        Assert.Contains("RCON.PurchaseContractKey = PA.PurchaseContractKey", sql);
        Assert.Contains("RefusedFromShipmentLoadKey", sql);
    }

    /// <summary>Uma linha de saída por linha do ledger: o DISTINCT não pode fundir duas alocações iguais.</summary>
    [Fact]
    public void Main_query_selects_the_allocation_key()
    {
        Assert.Contains("PA.[Key] AS AllocationKey", StripComments(ReadSql("SQL")));
    }

    [Fact]
    public void Main_query_checks_derived_rows_before_the_transaction_type()
    {
        var sql = Regex.Replace(StripComments(ReadSql("SQL")), @"\s+", " ");

        Assert.Contains("CASE WHEN RGEN.ReleaseKey IS NOT NULL THEN N'Devolução' WHEN RCON.[Key] IS NOT NULL THEN N'Reentrega' WHEN ST.TransactionType = 8", sql);
        Assert.Contains("CASE WHEN RGEN.ReleaseKey IS NOT NULL THEN 'LoadRefusal' WHEN RCON.[Key] IS NOT NULL THEN 'ReturnRedelivery' WHEN ST.TransactionType = 16", sql);
    }

    [Fact]
    public void Redelivery_reason_falls_back_when_the_generator_code_is_missing()
    {
        var sql = StripComments(ReadSql("SQL"));

        Assert.Contains("N'Saída da devolução ao armazém'", sql);
        Assert.DoesNotContain("COALESCE(STGEN.Code, N'')", sql);
    }

    [Fact]
    public void Returns_side_query_is_gone()
    {
        Assert.Null(typeof(PurchaseContractsGetAllocationsByContractService)
            .GetField("ReturnsSql", BindingFlags.NonPublic | BindingFlags.Static));
    }

    /// <summary>
    /// GAC-1233: a saída pela liberação de transbordo não debita o contrato (o volume já foi baixado pela
    /// Compra na saída do fornecedor) e por isso não tem linha no ledger. A aba lista esses romaneios como
    /// linhas informativas, com quantidade ZERO, para que a soma da coluna continue batendo com o alocado.
    /// </summary>
    [Fact]
    public void Transshipment_exits_query_lists_only_informative_rows_of_the_contract()
    {
        var sql = Regex.Replace(StripComments(ReadSql("TransshipmentExitsSql")), @"\s+", " ");

        Assert.Contains("SR.Origin = 3", sql);
        Assert.Contains("SR.PurchaseContractKey = @purchaseContractKey", sql);
        Assert.Contains("ST.TransactionType IN (7, 12, 13)", sql);
        Assert.Contains("ST.TransactionStatus <> 2", sql);
        Assert.Contains("CAST(0 AS decimal(18,3)) AS Volume", sql);
        Assert.Contains("'TransshipmentExit' AS Origin", sql);
        Assert.Matches(@"NOT EXISTS \( SELECT 1 FROM PURCHASE_CONTRACTS_ALLOCATIONS PA WITH \(NOLOCK\) WHERE PA\.StorageTransactionKey = ST\.\[Key\] AND PA\.PurchaseContractKey = SR\.PurchaseContractKey \)", sql);
    }

    /// <summary>
    /// GAC-1233: a linha da saída de transbordo aponta o romaneio de COMPRA que baixou o contrato, para a
    /// trilha da mercadoria. O caminho é liberação -> romaneio gerador -> transbordo -> carga -> perna de
    /// venda -> par de compra, filtrado pela alocação NESTE contrato (a carga pode ter outros contratos).
    /// </summary>
    [Fact]
    public void Origin_purchases_query_walks_from_the_release_to_the_purchase_of_the_same_contract()
    {
        var sql = Regex.Replace(StripComments(ReadSql("TransshipmentOriginPurchasesSql")), @"\s+", " ");

        Assert.Contains("SR.Origin = 3", sql);
        Assert.Contains("SR.PurchaseContractKey = @purchaseContractKey", sql);
        Assert.Contains("SR.GeneratedByStorageTransactionKey IN (T.EntryStorageTransactionKey, T.LotExitStorageTransactionKey)", sql);
        Assert.Contains("S.ShipmentLoadKey = T.ShipmentLoadKey", sql);
        Assert.Contains("SHT.SalesStorageTransactionKey = S.[Key]", sql);
        Assert.Contains("P.[Key] = SHT.PurchaseStorageTransactionKey", sql);
        Assert.Contains("PA.PurchaseContractKey = SR.PurchaseContractKey", sql);
        Assert.Contains("P.TransactionStatus <> 2", sql);
        Assert.Contains("ST.TransactionType IN (7, 12, 13)", sql);
    }

    /// <summary>
    /// GAC-1226 A1: com a cobertura de compra ligada, o fiscal da aba vem dos vínculos de compra vivos DO CONTRATO DA LINHA
    /// (FISCAL_COVERAGE_LINKS, Side = 1, Status ≠ 2) e não da conciliação antiga; o resto da consulta é o mesmo.
    /// </summary>
    [Fact]
    public void Coverage_main_query_reads_the_live_purchase_links_of_the_contract()
    {
        var legacy = Regex.Replace(StripComments(ReadSql("SQL")), @"\s+", " ");
        var sql = Regex.Replace(StripComments(ReadSql("CoverageSql")), @"\s+", " ");

        Assert.DoesNotContain("PURCHASE_FISCAL_RECONCILIATIONS", sql);
        Assert.Contains("FROM FISCAL_COVERAGE_LINKS FCL WITH (NOLOCK)", sql);
        Assert.Contains("FCL.StorageTransactionKey = ST.[Key]", sql);
        Assert.Contains("FCL.Side = 1 AND FCL.Status <> 2 AND FCL.PurchaseContractKey = PA.PurchaseContractKey", sql);
        Assert.Contains("SUM(FCL.Quantity) AS FiscalQuantity", sql);
        Assert.Contains("PURCHASE_FISCAL_RECONCILIATIONS PFR WITH (NOLOCK)", legacy);
        // Fora o bloco do fiscal, as duas variantes são a mesma consulta.
        Assert.Equal(legacy[..legacy.IndexOf("OUTER APPLY ( SELECT SUM(", StringComparison.Ordinal)],
            sql[..sql.IndexOf("OUTER APPLY ( SELECT SUM(", StringComparison.Ordinal)]);
        Assert.Equal(legacy[legacy.IndexOf(") FIS", StringComparison.Ordinal)..], sql[sql.IndexOf(") FIS", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void Coverage_links_query_lists_the_invoices_of_the_live_purchase_links_with_transaction_of_the_contract()
    {
        var sql = Regex.Replace(StripComments(ReadSql("CoverageLinksSql")), @"\s+", " ");

        Assert.DoesNotContain("PURCHASE_FISCAL_RECONCILIATIONS", sql);
        Assert.Contains("FROM FISCAL_COVERAGE_LINKS FCL WITH (NOLOCK)", sql);
        Assert.Contains("FCL.Side = 1 AND FCL.Status <> 2 AND FCL.PurchaseContractKey = @purchaseContractKey", sql);
        Assert.Contains("FCL.StorageTransactionKey IS NOT NULL", sql);
        Assert.Contains("PII.[Key] = FCL.PurchaseInvoiceItemKey", sql);
    }

    /// <summary>
    /// GAC-1226 parte B, spec §7.3: a coluna do fiscal e as NFs da aba contam só <c>Kind = Invoice</c>, nunca a NF mãe de
    /// entrega futura. O número no SQL é o do enum: mudar um sem o outro quebra aqui.
    /// </summary>
    [Theory]
    [InlineData("CoverageSql")]
    [InlineData("CoverageLinksSql")]
    public void Coverage_queries_count_only_the_invoice_kind(string field)
    {
        var sql = Regex.Replace(StripComments(ReadSql(field)), @"\s+", " ");

        Assert.Contains($"AND FCL.Kind = {(int)SiagroB1.Infra.FiscalCoverage.PurchaseCoverageRules.DeliveryCoverageKind}", sql);
        Assert.Equal(Regex.Matches(sql, "FROM FISCAL_COVERAGE_LINKS").Count, Regex.Matches(sql, @"FCL\.Kind = ").Count);
    }

    [Fact]
    public void Variant_follows_the_purchase_coverage_settings()
    {
        var on = PurchaseContractsGetAllocationsByContractService.Queries(
            new SiagroB1.Infra.FiscalCoverage.PurchaseCoverageSettings(new DateTime(2026, 12, 1), true));
        var off = PurchaseContractsGetAllocationsByContractService.Queries(null);

        Assert.Equal((ReadSql("CoverageSql"), ReadSql("CoverageLinksSql")), on);
        Assert.Equal((ReadSql("SQL"), ReadSql("LinksSql")), off);
    }

    /// <summary>
    /// Revisão final: em SAPB1 sem o AppDbContext a leitura da chave da compra dava "desligada" em silêncio e a aba Entregas
    /// mostraria a conciliação antiga com a cobertura ligada. Falha alto antes de qualquer SQL.
    /// </summary>
    [Fact]
    public async Task Sapb1_without_the_context_fails_loudly_before_any_sql()
    {
        var service = new PurchaseContractsGetAllocationsByContractService(null!, null!,
            SiagroB1.Application.Tests.Support.TestConfiguration.Erp("SAPB1"), context: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(Guid.NewGuid()));
    }
}
