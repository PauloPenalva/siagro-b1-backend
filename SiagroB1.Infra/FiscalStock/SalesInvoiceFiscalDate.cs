using System.Linq.Expressions;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;

namespace SiagroB1.Infra.FiscalStock;

/// <summary>
/// Data fiscal do documento de saída: a data em que ele conta em livro, SPED, estoque fiscal e contabilidade.
/// Documento comum: <c>InvoiceDate</c>. Devolução marcada para nota (<c>IsNfeReturn</c>, GAC-1226, spec 2026-11-30 §6.6):
/// a data da NOTA, porque ela confirma antes e a nota vem depois — a do cliente informada (<c>TaxDocumentIssueDate</c>) ou
/// a NF-e própria (<c>NfeAuthorizedAt</c>, a data gravada da NF-e; <c>InvoiceDate</c> só para dado antigo sem ela).
/// Devolução marcada ainda sem nota: nula — está confirmada, mas não tem efeito fiscal.
/// </summary>
public static class SalesInvoiceFiscalDate
{
    public static Expression<Func<SalesInvoice, DateTime?>> Selector { get; } = i =>
        !i.IsNfeReturn ? i.InvoiceDate
        : i.TaxDocumentIssuedByThirdParty ? i.TaxDocumentIssueDate
        : i.NfeStatus == NfeStatus.Authorized || i.NfeStatus == NfeStatus.Cancelled ? i.NfeAuthorizedAt ?? i.InvoiceDate
        : null;

    private static readonly Func<SalesInvoice, DateTime?> Compiled = Selector.Compile();

    /// <summary>A data fiscal do documento; a da nota da devolução vem sem a hora (a NF-e grava a hora da autorização).</summary>
    public static DateTime? Of(SalesInvoice invoice) => invoice.IsNfeReturn ? Compiled(invoice)?.Date : invoice.InvoiceDate;

    /// <summary>Linhas cujo documento tem data fiscal em [<paramref name="from"/>, <paramref name="toExclusive"/>).</summary>
    public static IQueryable<SalesInvoiceItem> Between(IQueryable<SalesInvoiceItem> source, DateTime from, DateTime toExclusive)
    {
        var item = Expression.Parameter(typeof(SalesInvoiceItem), "item");
        return source.Where(Range<SalesInvoiceItem>(item, Expression.Property(item, nameof(SalesInvoiceItem.SalesInvoice)), from, toExclusive));
    }

    /// <summary>Documentos com data fiscal em [<paramref name="from"/>, <paramref name="toExclusive"/>).</summary>
    public static IQueryable<SalesInvoice> Between(IQueryable<SalesInvoice> source, DateTime from, DateTime toExclusive)
    {
        var invoice = Expression.Parameter(typeof(SalesInvoice), "invoice");
        return source.Where(Range<SalesInvoice>(invoice, invoice, from, toExclusive));
    }

    private static Expression<Func<T, bool>> Range<T>(ParameterExpression parameter, Expression invoice, DateTime from, DateTime toExclusive)
    {
        var body = new ParameterReplacer(InRange.Parameters[0], invoice).Visit(InRange.Body);
        // Os limites pelo membro de um objeto (e não constante): o EF manda como parâmetro SQL.
        var bounds = Expression.Constant(new Bounds(from, toExclusive));
        body = new ParameterReplacer(InRange.Parameters[1], bounds).Visit(body);
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    /// <summary>
    /// O mesmo critério do <see cref="Selector"/>, em ramos sem CASE: o documento comum filtra a InvoiceDate pura (o índice
    /// dela continua valendo na Conferência e no kardex, que varrem toda a venda); só a devolução marcada paga a regra.
    /// </summary>
    private static readonly Expression<Func<SalesInvoice, Bounds, bool>> InRange = (i, b) =>
        (!i.IsNfeReturn && i.InvoiceDate >= b.From && i.InvoiceDate < b.ToExclusive)
        || (i.IsNfeReturn && i.TaxDocumentIssuedByThirdParty
            && i.TaxDocumentIssueDate >= b.From && i.TaxDocumentIssueDate < b.ToExclusive)
        || (i.IsNfeReturn && !i.TaxDocumentIssuedByThirdParty
            && (i.NfeStatus == NfeStatus.Authorized || i.NfeStatus == NfeStatus.Cancelled)
            && (i.NfeAuthorizedAt ?? i.InvoiceDate) >= b.From && (i.NfeAuthorizedAt ?? i.InvoiceDate) < b.ToExclusive);

    private sealed record Bounds(DateTime From, DateTime ToExclusive);

    private sealed class ParameterReplacer(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
