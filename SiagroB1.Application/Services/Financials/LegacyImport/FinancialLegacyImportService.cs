using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Domain.Dtos.LegacyImport;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Infra;

namespace SiagroB1.Application.Services.Financials.LegacyImport;

/// <summary>
/// Carga em lote de títulos e baixas do sistema legado (Caché), restrita por configuração
/// (<c>Migration:LegacyImportEnabled</c>). Aceita o que as telas recusam em dado antigo (vencimento anterior à
/// emissão, baixa maior que o saldo) e NÃO gera lançamento contábil nem consome série de numeração: não chama o
/// serviço de contabilização nem o de numeração. SettledAmount/Status saem só do RecalculateAsync.
///
/// Isolamento: o lote é limitado a 500 itens e cada ITEM tem a sua transação. Um item ruim desfaz só a si mesmo
/// (rollback + limpeza do ChangeTracker) e vai para Errors; os vizinhos já comitados ficam.
/// </summary>
public class FinancialLegacyImportService(IUnitOfWork db, IConfiguration configuration)
{
    public const int MaxBatchSize = 500;
    public const string FallbackAccountCode = "LEGADO";
    private const string UserName = "legacy-import";

    public async Task<LegacyImportResult> ImportAsync(IReadOnlyList<LegacyTitleImportDto> batch)
    {
        if (!configuration.GetValue<bool>("Migration:LegacyImportEnabled"))
            throw new DefaultException("A importação do legado está desligada (Migration:LegacyImportEnabled).");
        if (batch.Count > MaxBatchSize)
            throw new DefaultException($"O lote excede {MaxBatchSize} títulos.");

        var result = new LegacyImportResult();
        var context = db.Context;

        var accountCodes = (await context.FinancialAccounts.AsNoTracking().Select(x => x.Code).ToListAsync()).ToHashSet();
        if (!accountCodes.Contains(FallbackAccountCode))
        {
            context.FinancialAccounts.Add(new FinancialAccount
            {
                Code = FallbackAccountCode, Name = "Legado", Type = FinancialAccountType.Bank, Currency = CurrencyType.Brl
            });
            await context.SaveChangesAsync();
            accountCodes.Add(FallbackAccountCode);
        }

        foreach (var item in batch)
        {
            // Contadores locais: só entram no resultado se o item comitar.
            int created = 0, skipped = 0, settlements = 0;
            try
            {
                await ValidateAsync(item);
                await db.BeginTransactionAsync();
                (created, skipped, settlements) = await ImportOneAsync(item, accountCodes);
                await db.CommitAsync();
                result.Created += created;
                result.Skipped += skipped;
                result.SettlementsCreated += settlements;
            }
            catch (Exception e)
            {
                await db.RollbackAsync();
                context.ChangeTracker.Clear();
                result.Errors.Add(new LegacyImportError { Code = item.Code, Message = e.Message });
            }
        }

        return result;
    }

    private async Task ValidateAsync(LegacyTitleImportDto item)
    {
        if (string.IsNullOrWhiteSpace(item.Code) || item.Code.Length > 50)
            throw new DefaultException("Code do título inválido.");
        if (item.Direction is not (FinancialDirection.Payable or FinancialDirection.Receivable))
            throw new DefaultException("Direção do título inválida.");
        if (item.NetAmount < 0m)
            throw new DefaultException("Valor do título negativo.");
        if (item.Settlements.Any(s => s.Amount < 0m))
            throw new DefaultException("Baixa com valor negativo.");
        if (!await db.Context.BusinessPartners.AnyAsync(x => x.CardCode == item.CardCode))
            throw new DefaultException($"Parceiro {item.CardCode} não encontrado.");
        if (!await db.Context.Branchs.AnyAsync(x => x.Code == item.BranchCode))
            throw new DefaultException($"Filial {item.BranchCode} não encontrada.");
    }

    private async Task<(int Created, int Skipped, int Settlements)> ImportOneAsync(
        LegacyTitleImportDto item, HashSet<string> accountCodes)
    {
        var context = db.Context;
        var existing = await context.FinancialDocuments.FirstOrDefaultAsync(x => x.Code == item.Code);
        var now = DateTime.Now;

        IEnumerable<LegacyAllocationDto> newSettlements = item.Settlements;
        Guid documentKey;
        int created = 0, skipped = 0;
        if (existing is null)
        {
            var partner = await context.BusinessPartners.AsNoTracking().FirstAsync(x => x.CardCode == item.CardCode);
            var document = new FinancialDocument
            {
                Key = Guid.NewGuid(),
                Code = item.Code,
                BranchCode = item.BranchCode,
                Direction = item.Direction,
                Nature = FinancialDocumentNature.Firm,
                Status = FinancialDocumentStatus.Open,
                CardCode = item.CardCode,
                CardName = partner.CardName,
                DocumentDate = item.DocumentDate,
                DueDate = item.DueDate,
                NetAmount = decimal.Round(item.NetAmount, 2, MidpointRounding.ToEven),
                OriginType = FinancialDocumentOrigin.Manual,
                TaxDocumentNumber = Cut(item.DocumentNumber, 50),
                Comments = Cut(item.Comments, 500),
                CostCenterCode = Cut(item.CostCenterCode, 20),
                CreatedAt = now, CreatedBy = UserName, UpdatedAt = now, UpdatedBy = UserName
            };
            context.FinancialDocuments.Add(document);
            documentKey = document.Key;
            created = 1;
        }
        else
        {
            documentKey = existing.Key;
            var known = (await context.FinancialSettlements.AsNoTracking()
                .Where(x => x.FinancialDocumentKey == documentKey && x.DocumentReference != null)
                .Select(x => x.DocumentReference!).ToListAsync()).ToHashSet();
            // Sem Reference não há como saber se a baixa já entrou: em título existente, só entram as identificáveis.
            newSettlements = item.Settlements.Where(s => !string.IsNullOrWhiteSpace(s.Reference) && !known.Contains(s.Reference!.Trim()));
            skipped = 1;
        }

        var added = 0;
        foreach (var s in newSettlements)
        {
            var account = !string.IsNullOrWhiteSpace(s.FinancialAccountCode) && accountCodes.Contains(s.FinancialAccountCode.Trim())
                ? s.FinancialAccountCode.Trim()
                : FallbackAccountCode;
            context.FinancialSettlements.Add(new FinancialSettlement
            {
                Key = Guid.NewGuid(),
                FinancialDocumentKey = documentKey,
                FinancialAccountCode = account,
                SettlementDate = s.Date,
                Amount = decimal.Round(s.Amount, 2, MidpointRounding.ToEven),
                InterestAmount = decimal.Round(s.InterestAmount, 2, MidpointRounding.ToEven),
                DiscountAmount = decimal.Round(s.DiscountAmount, 2, MidpointRounding.ToEven),
                Origin = FinancialSettlementOrigin.Manual,
                DocumentReference = Cut(s.Reference, 50),
                CreatedAt = now, CreatedBy = UserName, UpdatedAt = now, UpdatedBy = UserName
            });
            added++;
        }

        await context.SaveChangesAsync();
        await FinancialDocumentsRecalculateBalanceService.RecalculateAsync(context, documentKey);
        await context.SaveChangesAsync();
        return (created, skipped, added);
    }

    private static string? Cut(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        return value.Length <= max ? value : value[..max];
    }
}
