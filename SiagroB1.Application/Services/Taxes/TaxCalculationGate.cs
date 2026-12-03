using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.Taxes;

/// <summary>
/// A regra única da tributação da NF-e STANDALONE: ativa quando o modo é STANDALONE E a filial
/// do documento tem a chave "Emite NF-e pelo Siagro". Cálculo, trava, guardas e telas perguntam
/// AQUI — ninguém combina modo e chave por conta própria. Em SAPB1 a chave é ignorada mesmo
/// gravada no banco: o cálculo de impostos do Siagro nunca roda lá. A emissão pelo SAP (GAC-1226
/// parte B) tem regra própria, o <c>NfeIssuanceGate</c>, e é ela que liga as travas de NF-e nas
/// filiais SAPB1 ligadas. A MH Agro (STANDALONE sem NF-e) fica de fora por ter a chave desligada.
/// </summary>
public class TaxCalculationGate(IUnitOfWork db, IConfiguration configuration)
{
    public bool IsStandalone => ErpMode.IsStandalone(configuration);

    public bool IsSapB1 => ErpMode.IsSapB1(configuration);

    public async Task<bool> IsActiveAsync(string? branchCode)
    {
        if (!IsStandalone || string.IsNullOrWhiteSpace(branchCode))
            return false;

        return await db.Context.Branchs
            .AsNoTracking()
            .AnyAsync(b => b.Code == branchCode && b.IssuesNfe);
    }
}
