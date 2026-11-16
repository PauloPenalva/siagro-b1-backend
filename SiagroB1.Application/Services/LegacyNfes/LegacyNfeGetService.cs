using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.LegacyNfes;

/// <summary>
/// Leitura (somente leitura) do histórico de NF-e do sistema legado. O XML é nvarchar(max): a lista e as
/// sub-coleções NUNCA o carregam — projetam <c>Xml = null</c> e só <c>HasXml</c> viaja. O XML sai apenas por
/// <see cref="GetXmlAsync"/>.
/// </summary>
public class LegacyNfeGetService(IUnitOfWork db)
{
    public IQueryable<LegacyNfe> Query()
    {
        return db.Context.LegacyNfes.AsNoTracking()
            .Select(x => new LegacyNfe
            {
                Key = x.Key,
                IssuerTaxId = x.IssuerTaxId,
                IssuerName = x.IssuerName,
                BranchCode = x.BranchCode,
                Number = x.Number,
                Series = x.Series,
                IssueDate = x.IssueDate,
                AccessKey = x.AccessKey,
                Protocol = x.Protocol,
                Status = x.Status,
                RecipientName = x.RecipientName,
                RecipientTaxId = x.RecipientTaxId,
                UsageName = x.UsageName,
                TotalAmount = x.TotalAmount,
                AdditionalInfo = x.AdditionalInfo,
                Xml = null,
                HasXml = x.Xml != null
            });
    }

    public IQueryable<LegacyNfeItem> QueryItems(Guid key) =>
        db.Context.LegacyNfeItems.AsNoTracking().Where(i => i.LegacyNfeKey == key);

    public IQueryable<LegacyNfeEvent> QueryEvents(Guid key)
    {
        return db.Context.LegacyNfeEvents.AsNoTracking().Where(e => e.LegacyNfeKey == key)
            .Select(e => new LegacyNfeEvent
            {
                Key = e.Key,
                LegacyNfeKey = e.LegacyNfeKey,
                Type = e.Type,
                Sequence = e.Sequence,
                EventDate = e.EventDate,
                Description = e.Description,
                Xml = null
            });
    }

    public async Task<(string FileName, string Xml)> GetXmlAsync(Guid key)
    {
        var row = await db.Context.LegacyNfes.AsNoTracking()
            .Where(x => x.Key == key)
            .Select(x => new { x.Number, x.Series, x.Xml })
            .FirstOrDefaultAsync();

        if (row?.Xml == null)
            throw new NotFoundException("XML da NF-e não encontrado.");

        return ($"{row.Number}-{row.Series}.xml", row.Xml);
    }
}
