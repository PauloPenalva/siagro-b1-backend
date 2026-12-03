using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OData.Query;
using Microsoft.AspNetCore.OData.Routing.Controllers;
using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Infra.Context;

namespace SiagroB1.Web.Controllers;

/// <summary>
/// Lista unificada de Documentos de Saída (Siagro + NF-e do legado): SOMENTE LEITURA, sobre a view
/// <c>SALES_INVOICE_LIST_ROWS</c>. Não há POST/PATCH/PUT/DELETE de propósito — a escrita continua em
/// <c>SalesInvoices</c>.
/// </summary>
public class SalesInvoiceListRowsController(AppDbContext context) : ODataController
{
    /// <summary>
    /// Include de SalesInvoice.Items pelo mesmo motivo do SalesInvoicesGetService.QueryAll: os totais
    /// (GrandTotal etc.) são [NotMapped] e calculados dos itens, então o $expand precisa deles carregados.
    /// <para>
    /// ⚠️ HandleNullPropagation = True é obrigatório: com IQueryable do EF o OData desliga a checagem de
    /// nulo por padrão, e $expand=SalesInvoice($select=GrandTotal) — propriedade calculada no cliente —
    /// estoura NullReferenceException nas linhas do legado (SalesInvoice nulo) no meio da resposta.
    /// </para>
    /// </summary>
    [EnableQuery(MaxExpansionDepth = 3, HandleNullPropagation = HandleNullPropagationOption.True)]
    public ActionResult<IQueryable<SalesInvoiceListRow>> Get()
        => Ok(context.SalesInvoiceListRows
            .AsNoTracking()
            .Include(x => x.SalesInvoice)
            .ThenInclude(x => x!.Items));
}
