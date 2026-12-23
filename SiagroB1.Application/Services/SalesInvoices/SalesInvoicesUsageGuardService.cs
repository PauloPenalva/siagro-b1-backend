using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.StorageDeposits;
using SiagroB1.Application.Services.Taxes;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Domain.Models;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.SalesInvoices;

/// <summary>Natureza de operação já resolvida de uma linha do documento.</summary>
public sealed record SalesInvoiceItemUsage(SalesInvoiceItem Item, UsageModel Usage);

/// <summary>
/// Obrigatoriedade condicional do documento de saída, dirigida pela natureza de operação.
///
/// A natureza é de LINHA, como no SAP: cada item tem a sua, e por isso cada item resolve o
/// próprio CFOP e produz o próprio efeito no contrato. Um documento pode misturar naturezas.
///
/// Validado AQUI, e não na tela: os campos do formulário são todos visíveis, e quem recusa o
/// documento incompleto é o serviço — em qualquer caminho que o crie ou confirme.
///
/// Devolve a natureza de cada linha para o chamador não buscá-la de novo. Indexado pela
/// INSTÂNCIA do item, e não pela chave: na criação os itens ainda não têm chave.
///
/// A lista devolvida pode ser PARCIAL: a linha de romaneio para a qual não há natureza padrão
/// fica de fora, e é isso que desliga a resolução de CFOP dela a jusante.
/// </summary>
public class SalesInvoicesUsageGuardService(
    IUsage usageService, IConfiguration? configuration = null, NfeIssuanceGate? issuanceGate = null)
{
    public async Task<IReadOnlyList<SalesInvoiceItemUsage>> ValidateAsync(SalesInvoice invoice)
    {
        var resolved = new List<SalesInvoiceItemUsage>();
        var cache = new Dictionary<int, UsageModel>();

        // Em SAPB1 o documento que entra no fluxo de NF-e do Siagro (carga, Normal, NF-e, filial vinculada ao SAP) emite
        // a nota por aqui e a natureza do SAP (OUSG) não traz efeito nenhum. Resolvido uma vez; sem o portão não há
        // exceção. Em STANDALONE nunca se aplica: lá a natureza precisa dos efeitos.
        var effectsOptional = ErpMode.IsSapB1(configuration)
            && issuanceGate is not null
            && await issuanceGate.IsActiveForDocumentAsync(invoice);

        foreach (var item in invoice.Items)
        {
            var usage = await ResolveForItemAsync(item, cache);

            // Sem natureza resolvida — base sem natureza padrão. A linha nasce sem natureza
            // e sem CFOP em vez de derrubar o documento.
            if (usage is null)
            {
                continue;
            }

            // O caminho de romaneio resolve a natureza padrão aqui; gravar de volta é o que
            // faz a linha nascer com ela (a coluna só é nulável por causa do legado).
            item.UsageCode = usage.Code;

            ValidateItem(item, usage, effectsOptional, invoice.InvoiceType.IsFiscalOnly());

            resolved.Add(new SalesInvoiceItemUsage(item, usage));
        }

        StorageDepositRules.EnsureSalesRoles(invoice, resolved);
        ValidateWeight(invoice, resolved);

        return resolved;
    }

    private async Task<UsageModel?> ResolveForItemAsync(
        SalesInvoiceItem item, Dictionary<int, UsageModel> cache)
    {
        if (item.UsageCode is not { } usageCode)
        {
            return await ResolveDefaultUsageAsync();
        }

        if (cache.TryGetValue(usageCode, out var cached))
        {
            return cached;
        }

        var usage = await usageService.GetByIdAsync(usageCode)
                    ?? throw new DefaultException("Natureza de operação não encontrada.");

        cache[usageCode] = usage;

        return usage;
    }

    private static void ValidateItem(SalesInvoiceItem item, UsageModel usage, bool effectsOptional, bool fiscalOnly)
    {
        if (usage.Inactive)
        {
            throw new DefaultException($"Natureza de operação {usage.Name} está inativa.");
        }

        // Natureza sem efeito CONFIGURADO é barrada em vez de valer "não altera nada".
        // Em SAPB1 as naturezas chegam do OUSG sem efeito nenhum: deixá-las passar faria o
        // documento nascer sem tocar no contrato, em silêncio — exatamente o default
        // silencioso que o desenho proíbe. Exceção: o documento de carga em SAPB1 que entra no
        // fluxo de NF-e do Siagro, cuja baixa do contrato vem da carga, não da natureza.
        if (!effectsOptional && !usage.HasConfiguredEffects)
        {
            throw new DefaultException(
                $"Natureza de operação {usage.Name} está sem efeito configurado. " +
                "Configure o efeito no cadastro de Naturezas de Operação antes de usá-la.");
        }

        // Complemento e devolução fiscal (GAC-1226 parte A, spec §5.1): a linha nasce SEM contrato por desenho — o vínculo
        // com o contrato é o rateio (FISCAL_COVERAGE_LINKS), e o documento não mexe em saldo. A natureza herdada da NF
        // citada (ex.: VENDA DE PRODUCAO) exige contrato para a venda, não para o ajuste. Só esta exigência é dispensada.
        if (usage.RequiresContract && item.SalesContractKey is null && !fiscalOnly)
        {
            throw new DefaultException(
                $"Natureza de operação {usage.Name} exige contrato de venda no item {item.ItemCode}.");
        }

        if (usage.RequiresQuantity && item.Quantity <= 0)
        {
            throw new DefaultException(
                $"Natureza de operação {usage.Name} exige quantidade no item {item.ItemCode}.");
        }
    }

    /// <summary>
    /// Peso é do CABEÇALHO, então basta UMA linha exigir para o documento ter que informá-lo.
    /// Complemento e devolução fiscal (GAC-1226 parte A, spec §6) ficam de fora pelo TIPO: não movem mercadoria — o
    /// complemento vai ao SAP com pesos zero; a devolução fiscal leva o peso pelo fator de kg quando há, mas a dispensa
    /// não depende disso.
    /// </summary>
    private static void ValidateWeight(
        SalesInvoice invoice, IReadOnlyList<SalesInvoiceItemUsage> resolved)
    {
        if (invoice.InvoiceType.IsFiscalOnly())
            return;

        var demanding = resolved.FirstOrDefault(r => r.Usage.RequiresWeight);

        if (demanding is not null && (invoice.GrossWeight <= 0 || invoice.NetWeight <= 0))
        {
            throw new DefaultException(
                $"Natureza de operação {demanding.Usage.Name} exige peso bruto e peso líquido.");
        }
    }

    /// <summary>
    /// Linha sem natureza escolhida usa a marcada como padrão. Vale para QUALQUER caminho: o
    /// faturamento de romaneio não escolhe natureza em tela, e o retorno de documento de saída
    /// nasce da cópia do original, cujas linhas chegam aqui sem natureza.
    ///
    /// Não havendo natureza padrão, devolve <c>null</c> e o documento nasce sem natureza —
    /// a natureza deixou de ser obrigatória no documento avulso.
    /// É o retrato do modo SAPB1: a identidade vem do OUSG e o efeito de <c>USAGE_EFFECTS</c>,
    /// tabela do Siagro que nasce vazia — nenhuma natureza é padrão numa base recém-implantada,
    /// e recusar aqui travava a tela de Faturamento de Expedição inteira.
    ///
    /// Tolerar é seguro porque este caminho não consulta os efeitos da natureza: quem debita o
    /// contrato é <c>SalesContractsAllocationCreateService</c>, dirigido pela ORIGEM do
    /// documento. O que fica em branco é metadado fiscal, não saldo.
    /// </summary>
    private async Task<UsageModel?> ResolveDefaultUsageAsync()
    {
        var usages = await usageService.GetAllAsync();

        return usages.FirstOrDefault(u => u is { IsDefault: true, Inactive: false });
    }
}
