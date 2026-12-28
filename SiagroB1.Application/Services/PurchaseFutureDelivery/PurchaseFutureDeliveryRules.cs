using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SiagroB1.Application.Services.FiscalCoverage;
using SiagroB1.Application.Services.Nfe;
using SiagroB1.Application.Services.PurchaseCoverage;
using SiagroB1.Application.Services.PurchaseInvoices;
using SiagroB1.Application.Services.SAP;
using SiagroB1.Domain.Entities;
using SiagroB1.Domain.Enums;
using SiagroB1.Domain.Exceptions;
using SiagroB1.Domain.Interfaces;
using SiagroB1.Fiscal.Nfe;
using SiagroB1.Infra;
using SiagroB1.Infra.Context;
using SiagroB1.Infra.FiscalCoverage;

namespace SiagroB1.Application.Services.PurchaseFutureDelivery;

/// <summary>
/// Papel do Documento de Entrada na entrega futura da compra e a NF mãe da remessa (GAC-1226 parte B, spec §6.2).
/// Só age em SAPB1 com a cobertura fiscal de compra ligada: fora disso nada é validado, o papel não pode ser gravado e o que
/// já está gravado não é tocado.
/// </summary>
/// <remarks>
/// A regra do produtor rural é opcional porque só existe em SAPB1; ligada a cobertura, a falta dela é erro de montagem
/// (<see cref="InvalidOperationException"/>), como no <c>PurchaseCoverageCarrierResolver</c>. Os métodos não gravam: quem
/// chama faz o <c>SaveChanges</c>.
/// </remarks>
public class PurchaseFutureDeliveryRules(IUnitOfWork db, IConfiguration configuration, IBusinessPartnerService partners,
    SapRuralProducerNoteRule? ruralProducers = null, NfeNumberReservationService? reservation = null)
{
    public const string NotAllowedMessage = "Este documento não pode ser NF mãe nem remessa de entrega futura.";
    public const string ProducerNotAvailableMessage =
        "Entrega futura ainda não está disponível para NF de produtor rural com contranota.";
    public const string MotherRequiredMessage = "Informe a NF mãe desta remessa antes de confirmar.";
    public const string InvalidMotherMessage = "A NF mãe informada não é uma NF mãe confirmada deste fornecedor.";
    /// <summary>{0} = produto da linha, {1} = número da NF mãe.</summary>
    public const string ProductNotInMotherMessage = "O produto {0} não consta na NF mãe nº {1}.";
    public const string ConfirmedMessage = "Estorne a confirmação para alterar a entrega futura deste documento.";
    /// <summary>{0} = até <see cref="MaxListedRemittances"/> números, depois "…".</summary>
    public const string LiveRemittancesMessage =
        "Esta NF mãe tem remessas vinculadas (nº {0}). Cancele ou desvincule as remessas antes.";
    public const string ReturnNotAvailableMessage = "Devolução de NF de entrega futura ainda não está disponível.";
    public const string ClosedMotherMessage =
        "As remessas desta NF mãe estão encerradas. Reabra as remessas antes de alterar a entrega futura.";
    public const string LiveCoverageLinksMessage =
        "Estorne os vínculos de cobertura deste documento antes de alterar a entrega futura.";

    /// <summary>Aviso da remessa adotada do SAP sem NF mãe; sai quando ela é informada.</summary>
    public const string MissingMotherWarning = "Remessa sem NF mãe no Siagro. Dê entrada na NF mãe e vincule.";

    /// <summary>Aviso da remessa cuja NF mãe foi cancelada no SAP; sai quando a mãe é confirmada de novo ou a remessa troca de mãe.</summary>
    public const string CancelledMotherWarning = "A NF mãe desta remessa foi cancelada.";

    private const int MaxListedRemittances = 5;

    // ---------- sugestão pelo CFOP ----------

    /// <summary>XML do fornecedor: todas as linhas de um grupo de CFOP → esse papel; misturado ou sem linhas → nenhum.</summary>
    public static PurchaseFutureDeliveryRole SuggestFromXml(IEnumerable<string?> lineCfops)
    {
        var cfops = lineCfops.ToList();
        if (cfops.Count == 0)
            return PurchaseFutureDeliveryRole.None;
        if (cfops.All(PurchaseFutureDeliveryCfops.IsMotherXml))
            return PurchaseFutureDeliveryRole.Mother;
        return cfops.All(PurchaseFutureDeliveryCfops.IsRemittanceXml)
            ? PurchaseFutureDeliveryRole.Remittance
            : PurchaseFutureDeliveryRole.None;
    }

    /// <summary>Nota do SAP: a marca <c>isIns = 'Y'</c> é a mãe; sem ela, todas as linhas com CFOP de remessa → remessa.</summary>
    public static PurchaseFutureDeliveryRole SuggestFromSap(bool isReserve, IEnumerable<string?> lineCfops)
    {
        if (isReserve)
            return PurchaseFutureDeliveryRole.Mother;

        var cfops = lineCfops.ToList();
        return cfops.Count > 0 && cfops.All(PurchaseFutureDeliveryCfops.IsRemittanceSap)
            ? PurchaseFutureDeliveryRole.Remittance
            : PurchaseFutureDeliveryRole.None;
    }

    /// <summary>Sugestão do rascunho importado; a mãe só vem na remessa.</summary>
    public sealed record XmlSuggestion(PurchaseFutureDeliveryRole Role, Guid? MotherKey = null, string? MotherNumber = null);

    /// <summary>
    /// Rascunho do XML (spec §6.1): o papel pelos CFOPs, se o documento puder ter papel, e, na remessa, a NF mãe que o
    /// <c>NFref</c> aponta. Só sugere: nada é gravado e as regras valem de novo ao salvar e ao confirmar.
    /// </summary>
    /// <param name="recipientTaxId">CNPJ/CPF do <c>dest</c>: o rascunho de NF-e não traz filial, e é o destinatário do XML que a diz.</param>
    public async Task<XmlSuggestion> SuggestForXmlDraftAsync(string cardCode, PurchaseInvoiceType invoiceType,
        string? recipientTaxId, IEnumerable<string?> lineCfops, IReadOnlyList<string> referencedKeys)
    {
        var none = new XmlSuggestion(PurchaseFutureDeliveryRole.None);
        var role = SuggestFromXml(lineCfops);
        if (role == PurchaseFutureDeliveryRole.None || !await IsEnabledAsync())
            return none;

        var branchCodes = await BranchCodesByTaxIdAsync(recipientTaxId);

        // Sem filial reconhecida não há como perguntar pelo produtor com contranota: a gravação pergunta.
        foreach (var branchCode in branchCodes.DefaultIfEmpty(string.Empty))
        {
            var candidate = new PurchaseInvoice
            {
                BranchCode = branchCode, CardCode = cardCode, InvoiceType = invoiceType, FutureDeliveryRole = role,
            };
            if (await RoleRefusalAsync(candidate) is not null)
                return none;
        }

        if (role != PurchaseFutureDeliveryRole.Remittance || branchCodes.Count == 0 || referencedKeys.Count == 0)
            return new XmlSuggestion(role);

        var mothers = await MothersByAccessKeys(db.Context, branchCodes, referencedKeys.ToList()).ToListAsync();
        var mother = referencedKeys.Select(key => mothers.FirstOrDefault(m => m.ChaveNFe == key))
            .FirstOrDefault(m => m is not null);

        return mother is null
            ? new XmlSuggestion(role)
            : new XmlSuggestion(role, mother.Key, NumberOf(mother.TaxDocumentNumber, mother.InvoiceNumber));
    }

    // ---------- adoção de nota do SAP ----------

    /// <summary>
    /// Documento novo que espelha a nota do SAP (spec §6.1): recebe o papel dela, se puder ter papel. Não recusa por isso: o que
    /// não pode fica sem papel, como toda nota antes da entrega futura.
    /// </summary>
    public async Task ApplySapRoleAsync(PurchaseInvoice adopted, bool isReserve, IEnumerable<string?> lineCfops)
    {
        var role = SuggestFromSap(isReserve, lineCfops);
        if (role == PurchaseFutureDeliveryRole.None || !await IsEnabledAsync())
            return;

        adopted.FutureDeliveryRole = role;
        if (await RoleRefusalAsync(adopted) is not null)
            adopted.FutureDeliveryRole = PurchaseFutureDeliveryRole.None;
    }

    /// <summary>
    /// Documentos que podem ser a NF mãe da remessa adotada, na ordem em que devem ser tentados: referência a referência, primeiro
    /// pelo DocEntry (único no banco do SAP, por isso em qualquer filial), depois pela chave de acesso, na mesma filial.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> MotherCandidatesAsync(PurchaseInvoice remittance, IReadOnlyList<SapNoteReference> references)
    {
        var docEntries = references.Where(r => r.DocEntry is not null).Select(r => r.DocEntry!.Value).Distinct().ToList();
        var accessKeys = references.SelectMany(r => r.AccessKeys).Distinct().ToList();
        var byDocEntry = docEntries.Count == 0
            ? []
            : await MothersBySapDocEntries(db.Context, docEntries).ToListAsync();
        var byAccessKey = accessKeys.Count == 0 || remittance.BranchCode is not { } branchCode
            ? []
            : await MothersByAccessKeys(db.Context, [branchCode], accessKeys).ToListAsync();

        return references
            .SelectMany(r => byDocEntry.Where(m => m.SapDocEntry == r.DocEntry).Select(m => m.Key)
                .Concat(r.AccessKeys.SelectMany(key => byAccessKey.Where(m => m.ChaveNFe == key).Select(m => m.Key))))
            .Distinct().ToList();
    }

    /// <summary>
    /// Aponta a NF mãe e as linhas dela, pelas mesmas regras de quem a informa. Mãe que não vale (outro fornecedor, não confirmada,
    /// sem o produto): falso, e a remessa fica sem mãe. Chamar com a trava da mãe tomada.
    /// </summary>
    public async Task<bool> TrySetMotherAsync(PurchaseInvoice remittance, Guid motherKey)
    {
        remittance.PurchaseInvoiceOriginKey = motherKey;
        try
        {
            await EnsureMotherAsync(remittance);
            return true;
        }
        catch (DefaultException)
        {
            remittance.PurchaseInvoiceOriginKey = null;
            return false;
        }
    }

    /// <summary>
    /// Remessa adotada sem NF mãe: avisa no documento. Só ocupa o lugar vazio: há um aviso por documento, e a sincronização
    /// depende dos dela para se corrigir; quando o dela sai, ela chama aqui de novo.
    /// </summary>
    public static void WarnIfMotherMissing(PurchaseInvoice adopted, DateTime now)
    {
        if (adopted is
            {
                FutureDeliveryRole: PurchaseFutureDeliveryRole.Remittance, PurchaseInvoiceOriginKey: null, SapPendingReason: null,
            })
            PurchaseInvoiceSapTracking.SetPending(adopted, MissingMotherWarning, now);
    }

    /// <summary>
    /// O aviso da NF mãe que outro aviso podia estar cobrindo: a remessa adotada sem mãe ou, em qualquer remessa, a mãe que
    /// deixou de valer. Também só ocupa o lugar vazio. Quem chama confere que a cobertura de compra está ligada.
    /// </summary>
    public static async Task RestoreMotherWarningAsync(AppDbContext context, PurchaseInvoice remittance, DateTime now,
        CancellationToken ct = default)
    {
        if (remittance is not { FutureDeliveryRole: PurchaseFutureDeliveryRole.Remittance, SapPendingReason: null })
            return;

        if (remittance.PurchaseInvoiceOriginKey is not { } motherKey)
        {
            if (remittance.SapAdopted)
                WarnIfMotherMissing(remittance, now);
        }
        else if (await UndoneMothers(context, motherKey).AnyAsync(ct))
            PurchaseInvoiceSapTracking.SetPending(remittance, CancelledMotherWarning, now);
    }

    // ---------- NF mãe cancelada no SAP (spec §6.2) ----------

    /// <summary>As remessas não canceladas continuam apontando a mãe e passam a avisar; a que já tem outro aviso fica com ele.</summary>
    public async Task WarnRemittancesOfCancelledMotherAsync(Guid motherKey, DateTime now)
    {
        if (!await IsEnabledAsync())
            return;

        foreach (var remittance in await LiveRemittances(db.Context, motherKey).Where(i => i.SapPendingReason == null).ToListAsync())
            PurchaseInvoiceSapTracking.SetPending(remittance, CancelledMotherWarning, now);
    }

    /// <summary>A mãe foi confirmada de novo: o aviso das remessas dela sai.</summary>
    public async Task ClearCancelledMotherWarningsAsync(Guid motherKey)
    {
        if (!await IsEnabledAsync())
            return;

        foreach (var remittance in await LiveRemittances(db.Context, motherKey)
                     .Where(i => i.SapPendingReason == CancelledMotherWarning).ToListAsync())
            PurchaseInvoiceSapTracking.ClearPending(remittance);
    }

    // ---------- gravação ----------

    /// <summary>Criação: onde a entrega futura não existe, o papel do corpo é descartado em silêncio.</summary>
    public async Task NormalizeNewAsync(PurchaseInvoice invoice)
    {
        if (invoice.FutureDeliveryRole != PurchaseFutureDeliveryRole.None && !await IsEnabledAsync())
            invoice.FutureDeliveryRole = PurchaseFutureDeliveryRole.None;
    }

    /// <summary>
    /// A trava do documento quando a alteração troca o papel ou a NF mãe; nulo quando não troca. Tomada antes de ler o
    /// documento e não reentrante: quem chama não pode já tê-la.
    /// </summary>
    public async Task<IAsyncDisposable?> LockIfChangingAsync(Guid key, PurchaseInvoice incoming)
    {
        if (reservation is null || !await IsEnabledAsync())
            return null;

        var stored = await StoredStates(db.Context, key).FirstOrDefaultAsync();
        // O ponteiro da devolução (e do que vira devolução) não é entrega futura.
        var normal = stored is { InvoiceType: PurchaseInvoiceType.Normal } && incoming.InvoiceType == PurchaseInvoiceType.Normal;
        if (stored is null || (stored.FutureDeliveryRole == incoming.FutureDeliveryRole
                               && (!normal || stored.PurchaseInvoiceOriginKey == incoming.PurchaseInvoiceOriginKey)))
            return null;

        return await FiscalCoverageManualGuard.LockAsync(reservation, key);
    }

    /// <summary>
    /// Documento Confirmado: outro papel ou outra NF mãe no corpo recebem a mensagem própria. O valor padrão (papel nenhum,
    /// ponteiro nulo) é o de quem não conhece os campos e cai na recusa geral do documento confirmado, sem mudar nada.
    /// </summary>
    public async Task EnsureNotChangingConfirmedAsync(PurchaseInvoice existing, PurchaseInvoice incoming)
    {
        if (existing.InvoiceStatus != InvoiceStatus.Confirmed)
            return;

        // O gravado, e não o da entidade: o PATCH pode entregar a própria entidade rastreada já alterada.
        var stored = db.Context.Entry(existing).OriginalValues;
        var otherRole = incoming.FutureDeliveryRole != PurchaseFutureDeliveryRole.None
                        && incoming.FutureDeliveryRole != StoredRole(existing);
        var otherMother = incoming.PurchaseInvoiceOriginKey is { } mother
                          && mother != (Guid?)stored[nameof(PurchaseInvoice.PurchaseInvoiceOriginKey)]
                          && (PurchaseInvoiceType)stored[nameof(PurchaseInvoice.InvoiceType)]! == PurchaseInvoiceType.Normal;

        if ((otherRole || otherMother) && await IsEnabledAsync())
            throw new DefaultException(ConfirmedMessage);
    }

    /// <summary>
    /// Alteração do papel no documento Pendente. Desligada a entrega futura, o papel gravado fica (nem grava nem apaga). A
    /// mãe que voltou a Pendente (cancelada no SAP) não deixa de ser mãe com remessa viva ou com as remessas encerradas.
    /// </summary>
    public async Task ApplyRoleAsync(PurchaseInvoice existing, PurchaseFutureDeliveryRole incoming)
    {
        var stored = StoredRole(existing);
        existing.FutureDeliveryRole = stored;
        if (incoming == stored || !await IsEnabledAsync())
            return;

        if (stored == PurchaseFutureDeliveryRole.Mother)
        {
            if (db.Context.Entry(existing).OriginalValues[nameof(PurchaseInvoice.FutureDeliveryClosedAt)] is not null)
                throw new DefaultException(ClosedMotherMessage);
            await EnsureNoLiveRemittancesCoreAsync(existing.Key);
        }

        existing.FutureDeliveryRole = incoming;
    }

    /// <summary>
    /// Toda gravação de documento ou de linha: papel permitido, devolução recusada e ponteiros. <paramref name="lines"/> são
    /// as linhas gravadas agora. A NF mãe é opcional ao salvar; informada, tem de valer. No documento Normal que não é
    /// remessa os ponteiros saem; nos outros tipos eles são da devolução e não são tocados.
    /// </summary>
    /// <param name="siblings">Quem grava uma linha só (a grade): as outras linhas do documento, que contam na escolha da linha da mãe
    /// e não são alteradas.</param>
    public async Task ApplyOnSaveAsync(PurchaseInvoice invoice, IReadOnlyCollection<PurchaseInvoiceItem> lines,
        IReadOnlyCollection<PurchaseInvoiceItem>? siblings = null)
    {
        if (!await IsEnabledAsync())
            return;

        await EnsureRoleAllowedCoreAsync(invoice);
        await EnsureReturnOriginAsync(invoice);
        await EnsureNoLiveCoverageWhenChangingAsync(invoice);

        // A mãe cancelada não passa pela conferência abaixo: se a gravação vingar, o documento já não a aponta.
        if (invoice.SapPendingReason == CancelledMotherWarning)
            PurchaseInvoiceSapTracking.ClearPending(invoice);

        if (invoice.InvoiceType != PurchaseInvoiceType.Normal)
            return;

        if (invoice.FutureDeliveryRole != PurchaseFutureDeliveryRole.Remittance)
            invoice.PurchaseInvoiceOriginKey = null;

        if (invoice.PurchaseInvoiceOriginKey is { } motherKey)
        {
            await EnsureMotherCoreAsync(invoice, motherKey, lines, siblings);
            return;
        }

        foreach (var line in lines)
            line.PurchaseInvoiceItemOriginKey = null;
    }

    // ---------- confirmação ----------

    /// <summary>
    /// Confirmação pedida pelo usuário: as regras da gravação valem de novo (a mãe ou o cadastro podem ter mudado) e a
    /// remessa precisa da NF mãe. A adoção de nota já lançada no SAP não passa por aqui.
    /// </summary>
    public async Task EnsureConfirmableAsync(PurchaseInvoice invoice, IReadOnlyCollection<PurchaseInvoiceItem> lines)
    {
        if (!await IsEnabledAsync())
            return;

        await EnsureRoleAllowedCoreAsync(invoice);
        await EnsureReturnOriginAsync(invoice);

        if (invoice.FutureDeliveryRole != PurchaseFutureDeliveryRole.Remittance)
            return;

        await EnsureMotherCoreAsync(invoice,
            invoice.PurchaseInvoiceOriginKey ?? throw new DefaultException(MotherRequiredMessage), lines);
    }

    // ---------- regras ----------

    /// <summary>Com papel, o documento tem de ser NF-e Normal, fora de custódia, e não ser do produtor com contranota.</summary>
    public async Task EnsureRoleAllowedAsync(PurchaseInvoice invoice)
    {
        if (await IsEnabledAsync())
            await EnsureRoleAllowedCoreAsync(invoice);
    }

    /// <summary>
    /// A NF mãe da remessa: papel de mãe, Confirmada e do mesmo emitente (a filial pode ser outra). Preenche a linha de
    /// origem de cada linha em <see cref="PurchaseInvoice.Items"/>, que tem de estar carregada.
    /// </summary>
    public async Task EnsureMotherAsync(PurchaseInvoice remittance)
    {
        if (await IsEnabledAsync())
            await EnsureMotherCoreAsync(remittance,
                remittance.PurchaseInvoiceOriginKey ?? throw new DefaultException(InvalidMotherMessage),
                remittance.Items.ToList());
    }

    /// <summary>
    /// Mãe com remessa não cancelada (Pendente conta) não é cancelada nem estornada pelo usuário. Quem acompanha um
    /// cancelamento que já aconteceu no SAP ou na SEFAZ não chama.
    /// </summary>
    public async Task EnsureNoLiveRemittancesAsync(Guid motherKey)
    {
        if (await IsEnabledAsync())
            await EnsureNoLiveRemittancesCoreAsync(motherKey);
    }

    private async Task<bool> IsEnabledAsync() =>
        await PurchaseCoverageSettings.TryReadAsync(db.Context, configuration) is not null;

    private PurchaseFutureDeliveryRole StoredRole(PurchaseInvoice existing) =>
        (PurchaseFutureDeliveryRole)db.Context.Entry(existing).OriginalValues[nameof(PurchaseInvoice.FutureDeliveryRole)]!;

    private async Task EnsureRoleAllowedCoreAsync(PurchaseInvoice invoice)
    {
        if (await RoleRefusalAsync(invoice) is { } message)
            throw new DefaultException(message);
    }

    /// <summary>Por que o documento não pode ter o papel que traz; nulo quando pode (ou quando não traz papel).</summary>
    private async Task<string?> RoleRefusalAsync(PurchaseInvoice invoice)
    {
        if (invoice.FutureDeliveryRole == PurchaseFutureDeliveryRole.None)
            return null;

        if (invoice.InvoiceType != PurchaseInvoiceType.Normal || invoice.TaxDocumentKind != TaxDocumentKind.Nfe
            || invoice.CustodyRole != StorageCustodyRole.None || invoice.CustodyStorageTransactionKey is not null)
            return NotAllowedMessage;

        if (ruralProducers is null)
            throw new InvalidOperationException(
                "Entrega futura na compra sem a regra do produtor rural (SapRuralProducerNoteRule): erro de montagem.");

        // A contranota é a outra metade da NF do produtor: também fica de fora.
        return invoice.ProducerInvoiceKey is not null || await ruralProducers.StaysInSiagroAsync(invoice)
            ? ProducerNotAvailableMessage
            : null;
    }

    /// <summary>As filiais do CNPJ/CPF, sem máscara e com as letras. A comparação não traduz para SQL: é feita em memória.</summary>
    private async Task<List<string>> BranchCodesByTaxIdAsync(string? taxId)
    {
        var wanted = NfeText.AlphaNumeric(taxId);
        if (wanted.Length == 0)
            return [];

        var branches = await db.Context.Branchs.AsNoTracking().Select(b => new { b.Code, b.TaxId }).ToListAsync();
        return branches.Where(b => NfeText.AlphaNumeric(b.TaxId) == wanted).Select(b => b.Code!).ToList();
    }

    /// <summary>
    /// O vínculo de cobertura nasce pela regra do papel e da NF mãe do momento: com vínculo vigente eles não mudam. A
    /// conciliação antiga ainda não convertida prende igual: o firme dela somaria com o da NF mãe. Compara com o gravado, e o
    /// ponteiro só conta na remessa. Sem mudança, ou no documento novo, não consulta nada.
    /// </summary>
    internal async Task EnsureNoLiveCoverageWhenChangingAsync(PurchaseInvoice invoice)
    {
        var entry = db.Context.Entry(invoice);
        if (entry.State is EntityState.Detached or EntityState.Added)
            return;

        if (DiffersFromStored(invoice, invoice)
            && (await LiveCoverageLinks(db.Context, invoice.Key).AnyAsync()
                || await UnconvertedReconciliations(db.Context, invoice.Key).AnyAsync()))
            throw new DefaultException(LiveCoverageLinksMessage);
    }

    /// <summary>
    /// O corpo troca o papel ou a NF mãe gravados? Com um lançamento pendente no SAP eles não mudam: a adoção da nota já
    /// lançada não confere a marca nem a referência. Desligada a entrega futura, nunca.
    /// </summary>
    public async Task<bool> ChangesRoleOrMotherAsync(PurchaseInvoice existing, PurchaseInvoice incoming) =>
        DiffersFromStored(existing, incoming) && await IsEnabledAsync();

    /// <summary>Compara com o gravado; o ponteiro só conta na remessa (nos outros documentos ele não é a NF mãe).</summary>
    private bool DiffersFromStored(PurchaseInvoice existing, PurchaseInvoice incoming)
    {
        var stored = Effective(StoredRole(existing),
            (Guid?)db.Context.Entry(existing).OriginalValues[nameof(PurchaseInvoice.PurchaseInvoiceOriginKey)]);
        return stored != Effective(incoming.FutureDeliveryRole, incoming.PurchaseInvoiceOriginKey);

        static (PurchaseFutureDeliveryRole Role, Guid? Mother) Effective(PurchaseFutureDeliveryRole role, Guid? origin) =>
            (role, role == PurchaseFutureDeliveryRole.Remittance ? origin : null);
    }

    private async Task EnsureReturnOriginAsync(PurchaseInvoice invoice)
    {
        if (invoice.InvoiceType != PurchaseInvoiceType.Return || invoice.PurchaseInvoiceOriginKey is not { } originKey)
            return;

        if (await OriginsWithRole(db.Context, originKey).AnyAsync())
            throw new DefaultException(ReturnNotAvailableMessage);
    }

    /// <summary>
    /// Confere a mãe e preenche a linha de origem das linhas. O ponteiro que já é de uma linha desta mãe, do mesmo produto, fica
    /// como está; o que falta ou não serve recebe a linha de maior saldo em kg (<see cref="PickOriginsAsync"/>).
    /// </summary>
    private async Task EnsureMotherCoreAsync(PurchaseInvoice remittance, Guid motherKey,
        IReadOnlyCollection<PurchaseInvoiceItem> lines, IReadOnlyCollection<PurchaseInvoiceItem>? siblings = null)
    {
        var mother = await ConfirmedMothers(db.Context, motherKey).FirstOrDefaultAsync();
        if (mother is null || !await IsSameIssuerAsync(mother.CardCode, remittance.CardCode))
            throw new DefaultException(InvalidMotherMessage);

        // Na ordem em que as linhas vão ao SAP (PCH1.LineNum): a linha do Siagro não tem número próprio, e o empate de saldo fica
        // com a primeira.
        var motherLines = SapPurchaseInvoiceDraftBuilder.Ordered(await MotherLines(db.Context, motherKey).ToListAsync());

        // Todas as linhas antes de escrever: a recusa não deixa parte delas alterada.
        if (lines.FirstOrDefault(line => !motherLines.Any(m => IsSameItem(m, line))) is { } missing)
            throw new DefaultException(string.Format(ProductNotInMotherMessage, missing.ItemCode,
                NumberOf(mother.TaxDocumentNumber, mother.InvoiceNumber)));

        foreach (var (line, origin) in await PickOriginsAsync(remittance.Key, motherKey, motherLines, lines, siblings ?? []))
            line.PurchaseInvoiceItemOriginKey = origin;
    }

    /// <summary>
    /// A linha da mãe de cada linha da remessa. O saldo de cada linha da mãe desconta as outras remessas confirmadas e o que as
    /// outras linhas desta já tomaram: primeiro as de ponteiro válido, depois as escolhidas aqui, na ordem das linhas. O saldo só é
    /// lido quando há o que escolher. Uma linha da remessa não se divide entre duas da mãe.
    /// </summary>
    private async Task<Dictionary<PurchaseInvoiceItem, Guid>> PickOriginsAsync(Guid remittanceKey, Guid motherKey,
        IReadOnlyList<PurchaseInvoiceItem> motherLines, IReadOnlyCollection<PurchaseInvoiceItem> lines,
        IReadOnlyCollection<PurchaseInvoiceItem> siblings)
    {
        Guid? Valid(PurchaseInvoiceItem line, Guid? origin) =>
            motherLines.FirstOrDefault(m => m.Key == origin && IsSameItem(m, line))?.Key;

        var picked = new Dictionary<PurchaseInvoiceItem, Guid>();
        foreach (var line in lines)
            if ((Valid(line, line.PurchaseInvoiceItemOriginKey) ?? Valid(line, StoredOrigin(line))) is { } origin)
                picked[line] = origin;

        var open = SapPurchaseInvoiceDraftBuilder.Ordered(lines.Where(l => !picked.ContainsKey(l)));
        var remaining = new Dictionary<Guid, decimal>();
        var kg = new Dictionary<PurchaseInvoiceItem, decimal>();
        if (open.Any(line => motherLines.Count(m => IsSameItem(m, line)) > 1))
        {
            remaining = (await PurchaseFutureDeliveryBalanceService.LinesAsync(db.Context, [motherKey], remittanceKey))
                .ToDictionary(b => b.Key, b => b.Value.BalanceKg);

            var all = lines.Concat(siblings).ToList();
            var factors = await FiscalCoverageSummaryService.KgFactorsAsync(db.Context, all.Select(Unit));
            // Sem fator de kg não se sabe quanto a linha toma: não desconta.
            foreach (var line in all)
                kg[line] = PurchaseCoverageRules.LineKg(line.Quantity, factors[Unit(line)]) ?? 0m;

            foreach (var (line, origin) in picked)
                Take(origin, line);
            foreach (var line in siblings)
                if (Valid(line, line.PurchaseInvoiceItemOriginKey) is { } origin)
                    Take(origin, line);
        }

        foreach (var line in open)
        {
            var origin = motherLines.Where(m => IsSameItem(m, line)).Select(m => m.Key!.Value)
                .OrderByDescending(key => remaining.GetValueOrDefault(key)).First();
            picked[line] = origin;
            Take(origin, line);
        }

        return picked;

        void Take(Guid origin, PurchaseInvoiceItem line) =>
            remaining[origin] = remaining.GetValueOrDefault(origin) - kg.GetValueOrDefault(line);

        static (string, string) Unit(PurchaseInvoiceItem line) => (line.ItemCode ?? string.Empty, line.UnitOfMeasureCode ?? string.Empty);
    }

    /// <summary>
    /// O ponteiro gravado da linha. O corpo que não manda o campo (preenchido pelo sistema) o apaga na cópia: sem olhar o gravado, a
    /// linha mudaria de lugar em silêncio.
    /// </summary>
    private Guid? StoredOrigin(PurchaseInvoiceItem line)
    {
        var entry = db.Context.Entry(line);
        return entry.State is EntityState.Detached or EntityState.Added
            ? null
            : (Guid?)entry.OriginalValues[nameof(PurchaseInvoiceItem.PurchaseInvoiceItemOriginKey)];
    }

    /// <summary>A mesma comparação de produto dos vínculos de cobertura (<c>PurchaseCoverageLinkRules</c>).</summary>
    private static bool IsSameItem(PurchaseInvoiceItem motherLine, PurchaseInvoiceItem line) =>
        !string.IsNullOrWhiteSpace(line.ItemCode)
        && string.Equals(motherLine.ItemCode, line.ItemCode, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// O mesmo código de parceiro ou o mesmo CNPJ/CPF no cadastro, sem máscara e COM as letras (CNPJ alfanumérico). Dois
    /// cadastros sem CNPJ/CPF não são o mesmo emitente.
    /// </summary>
    private async Task<bool> IsSameIssuerAsync(string motherCardCode, string cardCode)
    {
        if (string.Equals(motherCardCode.Trim(), cardCode.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        var motherTaxId = NfeText.AlphaNumeric((await partners.GetByIdAsync(motherCardCode))?.TaxId);
        return motherTaxId.Length > 0
               && motherTaxId == NfeText.AlphaNumeric((await partners.GetByIdAsync(cardCode))?.TaxId);
    }

    private async Task EnsureNoLiveRemittancesCoreAsync(Guid motherKey)
    {
        var numbers = await LiveRemittanceNumbers(db.Context, motherKey).ToListAsync();
        if (numbers.Count == 0)
            return;

        var listed = string.Join(", ", numbers.Take(MaxListedRemittances));
        throw new DefaultException(string.Format(LiveRemittancesMessage,
            numbers.Count > MaxListedRemittances ? $"{listed}, …" : listed));
    }

    // ---------- consultas (estáticas para o teste de tradução) ----------

    internal sealed record StoredState(PurchaseFutureDeliveryRole FutureDeliveryRole, Guid? PurchaseInvoiceOriginKey,
        PurchaseInvoiceType InvoiceType);

    internal sealed record MotherHeader(string CardCode, string? TaxDocumentNumber, string? InvoiceNumber);

    /// <summary>Papel, NF mãe e tipo gravados do documento.</summary>
    internal static IQueryable<StoredState> StoredStates(AppDbContext context, Guid key) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.Key == key)
            .Select(i => new StoredState(i.FutureDeliveryRole, i.PurchaseInvoiceOriginKey, i.InvoiceType));

    /// <summary>Vínculos de cobertura vigentes, de qualquer natureza, nas linhas do documento.</summary>
    internal static IQueryable<FiscalCoverageLink> LiveCoverageLinks(AppDbContext context, Guid key) =>
        PurchaseCoverageRules.Live(context).AsNoTracking().Where(l => l.PurchaseInvoiceItem!.PurchaseInvoiceKey == key);

    /// <summary>
    /// Linhas da conciliação antiga do documento que a conversão ainda não levou: valem como vínculo (têm romaneio e podem ter
    /// firme) até serem convertidas ou removidas.
    /// </summary>
    internal static IQueryable<PurchaseFiscalReconciliation> UnconvertedReconciliations(AppDbContext context, Guid key) =>
        PurchaseCoverageConversionService.UnconvertedRows(context).Where(r => r.PurchaseInvoiceItem!.PurchaseInvoiceKey == key);

    /// <summary>A origem da devolução, quando é NF mãe ou remessa.</summary>
    internal static IQueryable<PurchaseInvoice> OriginsWithRole(AppDbContext context, Guid originKey) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.Key == originKey && i.FutureDeliveryRole != PurchaseFutureDeliveryRole.None);

    /// <summary>Devoluções não canceladas do documento: a NF mãe não as aceita (<see cref="ReturnNotAvailableMessage"/>).</summary>
    internal static IQueryable<PurchaseInvoice> LiveReturns(AppDbContext context, Guid originKey) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.PurchaseInvoiceOriginKey == originKey && i.InvoiceType == PurchaseInvoiceType.Return
                        && i.InvoiceStatus != InvoiceStatus.Cancelled);

    /// <summary>Remessas não canceladas da mãe (rastreadas: quem chama altera).</summary>
    internal static IQueryable<PurchaseInvoice> LiveRemittances(AppDbContext context, Guid motherKey) =>
        context.PurchaseInvoices
            .Where(i => i.PurchaseInvoiceOriginKey == motherKey
                        && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Remittance
                        && i.InvoiceStatus != InvoiceStatus.Cancelled);

    /// <summary>A NF mãe apontada, quando deixou de estar confirmada.</summary>
    internal static IQueryable<PurchaseInvoice> UndoneMothers(AppDbContext context, Guid motherKey) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.Key == motherKey
                        && (i.InvoiceStatus == InvoiceStatus.Pending || i.InvoiceStatus == InvoiceStatus.Cancelled));

    /// <summary>O documento informado como NF mãe, quando tem o papel e está Confirmado.</summary>
    internal static IQueryable<MotherHeader> ConfirmedMothers(AppDbContext context, Guid motherKey) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.Key == motherKey && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother
                        && i.InvoiceStatus == InvoiceStatus.Confirmed)
            .Select(i => new MotherHeader(i.CardCode, i.TaxDocumentNumber, i.InvoiceNumber));

    internal sealed record MotherByKey(Guid Key, string? ChaveNFe, string? TaxDocumentNumber, string? InvoiceNumber);

    /// <summary>
    /// Documentos de NF mãe confirmados das filiais, com uma das chaves. Só confirmados: com outra mãe a remessa não é gravada
    /// (<see cref="ConfirmedMothers"/>) nem aceita na adoção.
    /// </summary>
    internal static IQueryable<MotherByKey> MothersByAccessKeys(AppDbContext context, List<string> branchCodes,
        List<string> accessKeys) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => branchCodes.Contains(i.BranchCode!) && accessKeys.Contains(i.ChaveNFe!)
                        && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother
                        && i.InvoiceStatus == InvoiceStatus.Confirmed)
            .Select(i => new MotherByKey(i.Key, i.ChaveNFe, i.TaxDocumentNumber, i.InvoiceNumber));

    internal sealed record MotherBySapNote(Guid Key, int SapDocEntry);

    /// <summary>Documentos de NF mãe não cancelados das notas do SAP dadas. O índice único filtrado de <c>SapDocEntry</c> a atende.</summary>
    internal static IQueryable<MotherBySapNote> MothersBySapDocEntries(AppDbContext context, List<int> docEntries) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.SapDocEntry != null && docEntries.Contains(i.SapDocEntry.Value)
                        && i.InvoiceStatus != InvoiceStatus.Cancelled && !i.IsNfeReturn
                        && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Mother)
            .Select(i => new MotherBySapNote(i.Key, i.SapDocEntry!.Value));

    internal static IQueryable<PurchaseInvoiceItem> MotherLines(AppDbContext context, Guid motherKey) =>
        context.PurchaseInvoicesItems.AsNoTracking().Where(l => l.PurchaseInvoiceKey == motherKey);

    /// <summary>
    /// Números das remessas não canceladas da mãe (o da NF; sem ele, o do documento): uma a mais que o limite da mensagem,
    /// para saber se há outras.
    /// </summary>
    internal static IQueryable<string?> LiveRemittanceNumbers(AppDbContext context, Guid motherKey) =>
        context.PurchaseInvoices.AsNoTracking()
            .Where(i => i.PurchaseInvoiceOriginKey == motherKey
                        && i.FutureDeliveryRole == PurchaseFutureDeliveryRole.Remittance
                        && i.InvoiceStatus != InvoiceStatus.Cancelled)
            .OrderBy(i => i.InvoiceNumber)
            .Take(MaxListedRemittances + 1)
            .Select(i => i.TaxDocumentNumber == null || i.TaxDocumentNumber == "" ? i.InvoiceNumber : i.TaxDocumentNumber);

    /// <summary>O número da NF; sem ele, o do documento.</summary>
    internal static string? NumberOf(string? taxDocumentNumber, string? invoiceNumber) =>
        string.IsNullOrWhiteSpace(taxDocumentNumber) ? invoiceNumber : taxDocumentNumber.Trim();
}
