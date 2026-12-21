using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Infra;
using SiagroB1.Infra.Sap;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Infra.Context;

namespace SiagroB1.Application.Services;

public class BranchService(
    AppDbContext context,
    IConfiguration configuration,
    SapServiceLayerOptions? serviceLayer = null,
    SapIssuanceLookupService? lookups = null) : IBranchService
{
    public async Task<Branch> CreateAsync(Branch entity)
    {
        var existingBranch = await context.Branchs
            .FirstOrDefaultAsync(b => b.Code == entity.Code);
        
        if (existingBranch != null)
        {
            throw new DefaultException($"Branch {entity.Code} already exists.");
        }

        ValidatePisCofinsRegime(entity);
        ValidateNfeCancellationDeadline(entity);
        ValidateNfeIssuance(entity);
        await ValidateSapIssuanceAsync(entity);
        await ValidateThirdPartyReturnUsageAsync(entity);
        await ValidateIssuerFieldsAsync(entity);

        await context.Branchs.AddAsync(entity);
        await context.SaveChangesAsync();
        return entity;
    }

    public async Task<bool> DeleteAsync(string key)
    {
        var entity = await context.Branchs.FindAsync(key);
        if (entity == null)
        {
            return false;
        }

        context.Branchs.Remove(entity);
        await context.SaveChangesAsync();
        return true;
    }

    public IQueryable<Branch> QueryAll()
    {
        return context.Branchs.AsNoTracking();
    }

    public async Task<IEnumerable<Branch>> GetAllAsync()
    {
        return await context.Branchs.ToListAsync();
    }

    public async Task<Branch?> GetByIdAsync(string key)
    {
        return await context.Branchs.FindAsync(key);
    }

    public async Task<Branch?> UpdateAsync(string key, Branch entity)
    {
        ValidatePisCofinsRegime(entity);
        ValidateNfeCancellationDeadline(entity);
        ValidateNfeIssuance(entity);
        await ValidateSapIssuanceAsync(entity, isUpdate: true);
        await ValidateThirdPartyReturnUsageAsync(entity);
        await ValidateIssuerFieldsAsync(entity);

        context.Entry(entity).State = EntityState.Modified;

        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            if (!EntityExists(key))
            {
                throw new KeyNotFoundException("Entity not found.");
            }
            else
            {
                throw new DefaultException("Error updating entity.");
            }
        }

        return entity;
    }
    
    /// <summary>
    /// Com a chave ligada, o cálculo de tributos depende do CRT e da UF da filial. Validado
    /// enquanto a chave está ligada (não só na virada), para ninguém apagar o CRT depois.
    /// Só em STANDALONE: em SAPB1 a chave nem aparece na tela.
    /// </summary>
    private void ValidateNfeIssuance(Branch entity)
    {
        if (!entity.IssuesNfe || !ErpMode.IsStandalone(configuration))
            return;

        if (entity.TaxRegime is null || string.IsNullOrWhiteSpace(entity.StateCode))
            throw new DefaultException(
                "Para emitir NF-e pelo Siagro, informe o regime tributário e a UF da filial.");
    }

    /// <summary>
    /// Em SAPB1, com a chave ligada, a filial precisa de sequência de NF e depósito que existam no SAP
    /// (alimentam o esboço criado pela Service Layer) e a gravação no SAP precisa estar liberada.
    /// Serviço não registrado conta como não configurado: nunca pula a validação em silêncio.
    /// </summary>
    private async Task ValidateSapIssuanceAsync(Branch entity, bool isUpdate = false)
    {
        if (!entity.IssuesNfe || !ErpMode.IsSapB1(configuration))
            return;

        // Na alteração só valida quem mexe no estado de emissão pelo SAP (liga a chave ou troca sequência/
        // depósito): filial antiga com a chave ligada e sem campos do SAP continua salvando o resto do cadastro,
        // sem depender da Service Layer nem do banco do SAP. O estado salvo vem de consulta AsNoTracking por
        // chave (estado do banco), pois a entidade recebida pode já estar rastreada com os valores novos.
        if (isUpdate)
        {
            var stored = await context.Branchs.AsNoTracking()
                .Where(b => b.Code == entity.Code)
                .Select(b => new { b.IssuesNfe, b.SapNfSequenceCode, b.SapWarehouseCode })
                .FirstOrDefaultAsync();

            if (stored is { IssuesNfe: true }
                && stored.SapNfSequenceCode == entity.SapNfSequenceCode
                && string.Equals(stored.SapWarehouseCode, entity.SapWarehouseCode, StringComparison.Ordinal))
                return;
        }

        if (serviceLayer is null || lookups is null)
            throw new DefaultException("A integração com o SAP não está disponível para validar a emissão de NF-e pelo Siagro.");

        if (serviceLayer.WriteBlockReason is { } reason)
            throw new DefaultException(reason);

        if (entity.SapNfSequenceCode is null || string.IsNullOrWhiteSpace(entity.SapWarehouseCode))
            throw new DefaultException(
                "Para emitir NF-e pelo Siagro com o SAP, informe a sequência de nota fiscal e o depósito do SAP.");

        var sequenceCode = entity.SapNfSequenceCode.Value.ToString();
        // Código numérico (BPLId): só as sequências da filial ou da empresa toda.
        if (!(await lookups.NfSequencesAsync(entity.Code)).Any(s => s.Code == sequenceCode))
            throw new DefaultException($"A sequência de nota fiscal {sequenceCode} não existe no SAP para a filial {entity.Code}.");

        var warehouseCode = entity.SapWarehouseCode.Trim();
        if (!(await lookups.WarehousesAsync(entity.Code)).Any(w => string.Equals(w.Code, warehouseCode, StringComparison.OrdinalIgnoreCase)))
            throw new DefaultException($"O depósito {warehouseCode} não existe no SAP, está inativo ou não pertence à filial {entity.Code}.");
    }

    /// <summary>Prazo de cancelamento da NF-e da filial (GAC-1226): nulo usa o da empresa; informado, a mesma regra dele.</summary>
    private static void ValidateNfeCancellationDeadline(Branch entity)
    {
        if (entity.NfeCancellationDeadlineHours < 1)
            throw new DefaultException(SapIntegrationSettingsService.DeadlineBelowOneMessage);
    }

    /// <summary>Regime de PIS/COFINS da filial precisa ser um valor conhecido do enum.</summary>
    private static void ValidatePisCofinsRegime(Branch entity)
    {
        if (!Enum.IsDefined(entity.PisCofinsRegime))
            throw new DefaultException("Regime de PIS/COFINS inválido.");
    }

    /// <summary>
    /// Natureza de devolução de compra de terceiro: precisa ser de Saída e ativa.
    /// </summary>
    private async Task ValidateThirdPartyReturnUsageAsync(Branch entity)
    {
        if (entity.ThirdPartyPurchaseReturnUsageCode is not { } code)
            return;

        var usage = await context.Usages.AsNoTracking().FirstOrDefaultAsync(u => u.Code == code);

        if (usage is null || usage.Inactive || usage.Direction != UsageDirection.Outgoing)
            throw new DefaultException("A natureza de devolução de compra de terceiro precisa ser de Saída e ativa.");
    }

    /// <summary>
    /// Coerência dos dados do emitente (só STANDALONE): o município dá o cUF/cMun do XML e tem de
    /// ser da UF da filial; o CEP vai sem máscara. Nada aqui é obrigatório — quem exige o cadastro
    /// completo é a prontidão da emissão.
    /// </summary>
    private async Task ValidateIssuerFieldsAsync(Branch entity)
    {
        if (!ErpMode.IsStandalone(configuration))
            return;

        if (!string.IsNullOrWhiteSpace(entity.ZipCode) && !System.Text.RegularExpressions.Regex.IsMatch(entity.ZipCode, "^[0-9]{8}$"))
            throw new DefaultException("O CEP da filial deve ter 8 dígitos, sem traço.");

        if (string.IsNullOrWhiteSpace(entity.MunicipalityCode))
            return;

        var municipality = await context.Municipalities.AsNoTracking()
                               .FirstOrDefaultAsync(m => m.Code == entity.MunicipalityCode)
                           ?? throw new DefaultException($"Município {entity.MunicipalityCode} não encontrado.");

        if (!string.Equals(municipality.StateAbbreviation, entity.StateCode, StringComparison.OrdinalIgnoreCase))
            throw new DefaultException(
                $"O município {municipality.Name} é de {municipality.StateAbbreviation}, mas a UF da filial é {entity.StateCode}.");
    }

    private bool EntityExists(string key)
    {
        return context.Branchs.Any(e => e.Code == key);
    }
}
