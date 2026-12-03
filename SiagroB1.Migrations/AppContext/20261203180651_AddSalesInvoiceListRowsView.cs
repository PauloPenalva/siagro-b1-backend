using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SiagroB1.Migrations.AppContext
{
    /// <summary>
    /// View da lista unificada de Documentos de Saída: os documentos do Siagro mais as NF-e importadas
    /// do legado (LEGACY_NFES, vazia em SAPB1). Só cria a view: nenhuma tabela ou dado é alterado.
    /// </summary>
    public partial class AddSalesInvoiceListRowsView : Migration
    {
        /// <summary>
        /// Status do legado traduzido para os enums do Siagro (int no banco):
        /// 1 autorizada → InvoiceStatus.Confirmed (1) / NfeStatus.Authorized (2);
        /// 2 cancelada → Cancelled (2) / Cancelled (5); 3 inutilizada → Cancelled (2) / Voided (6).
        /// <para>
        /// O parceiro do legado é achado pelo CNPJ/CPF do destinatário (coluna U_YKT_CNPJ_CPF = BusinessPartner.TaxId) (OUTER APPLY TOP 1, para nunca
        /// duplicar a linha quando dois cadastros têm o mesmo documento).
        /// </para>
        /// <para>
        /// WITH (NOLOCK): leitura de exibição, como em STORAGE_TRANSACTIONS_LOAD_LINKS.
        /// Mudou a regra? Crie OUTRA migration com o CREATE OR ALTER novo; não edite esta.
        /// </para>
        /// </summary>
        public const string ViewSql = """
            CREATE OR ALTER VIEW SALES_INVOICE_LIST_ROWS AS
            SELECT S.[Key] AS [Key],
                   CAST('Siagro' AS varchar(10)) AS Origin,
                   S.BranchCode,
                   S.InvoiceNumber,
                   S.InvoiceDate AS InvoiceDate,
                   COALESCE(S.InvoiceDate, S.CreatedAt) AS SortDate,
                   S.RowId,
                   -- status nulo no Siagro aparece como Pendente (0), como na lista antiga
                   COALESCE(S.InvoiceStatus, 0) AS InvoiceStatus,
                   S.NfeStatus,
                   S.CardCode,
                   S.CardName,
                   S.TaxDocumentNumber,
                   S.TaxDocumentSeries,
                   S.ChaveNFe,
                   CAST(NULL AS decimal(18,2)) AS LegacyTotalAmount
            FROM SALES_INVOICES S WITH (NOLOCK)
            UNION ALL
            SELECT L.[Key],
                   CAST('Legacy' AS varchar(10)),
                   L.BranchCode,
                   NULL,
                   L.IssueDate,
                   L.IssueDate,
                   NULL,
                   -- legado: 1 autorizada = Confirmed; qualquer outro (cancelada/inutilizada) = Cancelled
                   CASE L.Status WHEN 1 THEN 1 ELSE 2 END,
                   -- ELSE 0: status desconhecido do legado fica como NfeStatus 0 (não autorizada)
                   CASE L.Status WHEN 1 THEN 2 WHEN 2 THEN 5 WHEN 3 THEN 6 ELSE 0 END,
                   BP.CardCode,
                   L.RecipientName,
                   CAST(L.Number AS varchar(20)),
                   CAST(L.Series AS varchar(20)),
                   L.AccessKey,
                   L.TotalAmount
            FROM LEGACY_NFES L WITH (NOLOCK)
            OUTER APPLY (
                SELECT TOP 1 B.CardCode
                FROM BUSINESS_PARTNERS B WITH (NOLOCK)
                WHERE B.U_YKT_CNPJ_CPF = L.RecipientTaxId
                ORDER BY B.CardCode
            ) BP
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ViewSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP VIEW IF EXISTS SALES_INVOICE_LIST_ROWS");
        }
    }
}
