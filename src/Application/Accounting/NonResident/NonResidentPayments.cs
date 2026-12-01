using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Ledger;
using Application.Accounting.Tax;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Accounting.NonResident;

/// <summary>
/// Comisioanele plătite nerezidenților și deciziile lor (spec declarații F21–F25). Sursa e doar factura de
/// comision confirmată, ca la D301 și D390: luna D100 e luna datei impozitării, suma e comisionul din
/// factură. Banca și payout-ul nu contează. O regulă confirmată de Admin nu se schimbă, dar impozitul
/// urmează suma facturii.
/// <para>
/// Rândurile vechi, din decontări (cu <c>LedgerEntryId</c>), rămân cum au fost declarate: perioada
/// platformei pe care o acoperă nu mai primește încă un rând din factură.
/// </para>
/// </summary>
internal static class NonResidentSync
{
    public static async Task SyncAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken)
    {
        await PaymentsAsync(db, pfaId, cancellationToken);
        await DecisionsAsync(db, pfaId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Plățile care contează: cele din decontările vechi și cele ale facturilor încă confirmate. O factură
    /// ștearsă sau scoasă din confirmare iese din D100, dar rândul ei rămâne (nimic contabil nu se șterge).
    /// </summary>
    public static IQueryable<NonResidentPayment> Active(IApplicationDbContext db) =>
        db.NonResidentPayments.Where(p => p.LedgerEntryId != null || p.CommissionInvoiceId == null ||
            db.PlatformDocuments.Any(d => d.Id == p.CommissionInvoiceId && d.DeletedAtUtc == null &&
                (d.Status == PlatformDocumentStatus.Confirmed || d.Status == PlatformDocumentStatus.Locked)));

    private static async Task PaymentsAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken)
    {
        List<NonResidentPayment> existing = await db.NonResidentPayments.Where(p => p.PfaRegistrationId == pfaId).ToListAsync(cancellationToken);
        List<Guid> settledInvoices = [.. existing.Where(p => p.LedgerEntryId != null).Select(p => p.CommissionInvoiceId).OfType<Guid>().Distinct()];
        var settled = (await db.PlatformDocuments.AsNoTracking().IgnoreQueryFilters()
                .Where(d => settledInvoices.Contains(d.Id))
                .Select(d => new { d.Platform, d.Period })
                .ToListAsync(cancellationToken))
            .Select(d => (d.Platform, d.Period))
            .ToHashSet();

        var invoices = await db.DocumentExtractions.AsNoTracking()
            .Where(e => e.IsCurrent &&
                        e.PlatformDocument.PfaRegistrationId == pfaId &&
                        e.PlatformDocument.DocumentType == PlatformDocumentType.CommissionInvoice &&
                        e.PlatformDocument.DeletedAtUtc == null &&
                        (e.PlatformDocument.Status == PlatformDocumentStatus.Confirmed || e.PlatformDocument.Status == PlatformDocumentStatus.Locked) &&
                        e.SupplierVatId != null && e.TaxPointDate != null && e.CommissionAmount != null && e.CommissionAmount != 0)
            .Select(e => new
            {
                e.PlatformDocumentId,
                e.PlatformDocument.Platform,
                e.PlatformDocument.Period,
                e.SupplierName,
                e.SupplierCountry,
                e.SupplierVatId,
                e.TaxPointDate,
                e.Currency,
                e.CommissionAmount,
            })
            .ToListAsync(cancellationToken);
        List<string> currencies = [.. invoices.Select(i => i.Currency ?? "RON").Where(c => !c.Equals("RON", StringComparison.OrdinalIgnoreCase)).Select(c => c.ToUpperInvariant()).Distinct()];
        List<ExchangeRate> rates = currencies.Count == 0
            ? []
            : await db.ExchangeRates.AsNoTracking().Where(r => currencies.Contains(r.Currency)).ToListAsync(cancellationToken);
        TaxRuleSet? rules = currencies.Count == 0 ? null : await TaxRuleSet.LoadAsync(db, cancellationToken);

        foreach (var invoice in invoices.Where(i => !settled.Contains((i.Platform, i.Period))))
        {
            DateOnly date = invoice.TaxPointDate!.Value;
            decimal? gross = invoice.CommissionAmount;
            if (rules is not null && invoice.Currency is { } currency && !currency.Equals("RON", StringComparison.OrdinalIgnoreCase))
            {
                // Același curs ca D301: regula perioadei, la data impozitării. Fără curs, D301 oprește oricum luna.
                ExchangeRate? rate = MonthlyTaxEngine.PickRate(rates, currency, date, TaxEngineSettings.ForPeriod(rules, LedgerSupport.PeriodOf(date)).ExchangeRateDate);
                gross = rate is null ? null : LedgerInvariants.Round(invoice.CommissionAmount!.Value * rate.Rate);
            }

            if (gross is not { } lei)
            {
                continue;
            }

            string taxId = invoice.SupplierVatId!.ToUpperInvariant();
            NonResidentPayment? payment = existing.Find(p => p.LedgerEntryId == null && p.CommissionInvoiceId == invoice.PlatformDocumentId);
            if (payment is null)
            {
                payment = new NonResidentPayment
                {
                    Id = Guid.NewGuid(),
                    PfaRegistrationId = pfaId,
                    CommissionInvoiceId = invoice.PlatformDocumentId,
                    IncomeType = "COMMISSION",
                    CreatedAtUtc = DateTime.UtcNow,
                };
                db.NonResidentPayments.Add(payment);
            }

            // O factură corectată înainte de confirmare își mută și rândul D100.
            payment.SupplierLegalName = invoice.SupplierName ?? taxId;
            payment.SupplierCountry = (invoice.SupplierCountry ?? taxId[..Math.Min(2, taxId.Length)]).ToUpperInvariant();
            payment.SupplierTaxId = taxId;
            payment.PaymentDate = date;
            payment.GrossIncomeRon = lei;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task DecisionsAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken)
    {
        List<NonResidentPayment> payments = await db.NonResidentPayments.Where(p => p.PfaRegistrationId == pfaId).ToListAsync(cancellationToken);
        if (payments.Count == 0)
        {
            return;
        }

        List<Guid> ids = [.. payments.Select(p => p.Id)];
        Dictionary<Guid, NonResidentTaxDecision> decisions = await db.NonResidentTaxDecisions
            .Where(d => ids.Contains(d.PaymentId))
            .ToDictionaryAsync(d => d.PaymentId, cancellationToken);
        List<SupplierTaxProfile> suppliers = await db.SupplierTaxProfiles.AsNoTracking().ToListAsync(cancellationToken);
        TaxRuleSet rules = await TaxRuleSet.LoadAsync(db, cancellationToken);

        foreach (NonResidentPayment payment in payments)
        {
            if (decisions.TryGetValue(payment.Id, out NonResidentTaxDecision? existing) && existing.Status == NonResidentDecisionStatus.Confirmed)
            {
                // Regula confirmată rămâne; impozitul urmează suma facturii, dacă s-a corectat.
                decimal due = LedgerInvariants.Round(payment.GrossIncomeRon * existing.TaxRate / 100);
                if (payment.LedgerEntryId is null && existing.TaxDue != due)
                {
                    existing.TaxDue = due;
                    existing.UpdatedAtUtc = DateTime.UtcNow;
                }

                continue;
            }

            NonResidentDecisionResult result;
            try
            {
                result = NonResidentTaxEngine.Decide(payment, suppliers, rules);
            }
            catch (TaxRuleConfigurationException)
            {
                // Configurare incompletă: plata rămâne fără decizie, iar D100 așteaptă (nu se inventează).
                continue;
            }

            NonResidentTaxDecision decision = existing ?? new NonResidentTaxDecision { Id = Guid.NewGuid(), PaymentId = payment.Id };
            decision.ResidenceCertificateProfileId = result.CertificateProfileId;
            decision.TreatyRuleId = result.TreatyRuleId;
            decision.AppliedRuleId = result.AppliedRuleId;
            decision.TaxRate = result.Rate;
            decision.TaxDue = result.TaxDue;
            decision.ObligationCode = result.ObligationCode;
            decision.Status = result.Status;
            decision.Explanation = result.Explanation.Length > 1000 ? result.Explanation[..1000] : result.Explanation;
            decision.UpdatedAtUtc = DateTime.UtcNow;
            if (existing is null)
            {
                db.NonResidentTaxDecisions.Add(decision);
            }
        }
    }

    /// <summary>Comisioanele lunii cu decizia lor, intrarea D100 a motorului lunar.</summary>
    public static async Task<ILookup<Guid, NonResidentLine>> LinesAsync(
        IApplicationDbContext db, IReadOnlyCollection<Guid> pfaIds, DateOnly start, DateOnly end, CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. pfaIds];
        var rows = await Active(db).AsNoTracking()
            .Where(p => ids.Contains(p.PfaRegistrationId) && p.PaymentDate >= start && p.PaymentDate <= end)
            .Join(db.NonResidentTaxDecisions, p => p.Id, d => d.PaymentId, (p, d) => new { Payment = p, Decision = d })
            .Select(row => new
            {
                row.Payment,
                row.Decision,
                Platform = db.PlatformDocuments.Where(doc => doc.Id == row.Payment.CommissionInvoiceId).Select(doc => doc.Platform).FirstOrDefault(),
                Certificate = db.SupplierTaxProfiles.Where(s => s.Id == row.Decision.ResidenceCertificateProfileId)
                    .Select(s => new { s.Treaty, s.ResidenceCertValidFrom, s.ResidenceCertValidTo })
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        return rows
            .OrderBy(row => row.Payment.PaymentDate)
            .ToLookup(row => row.Payment.PfaRegistrationId, row => new NonResidentLine(
                row.Payment.Id,
                row.Payment.CommissionInvoiceId,
                row.Payment.LedgerEntryId is null
                    ? $"Comision {row.Payment.SupplierLegalName}, factura cu data impozitării {AccountingJson.Date(row.Payment.PaymentDate)}"
                    : $"Comision {row.Payment.SupplierLegalName}, plata din {AccountingJson.Date(row.Payment.PaymentDate)}",
                row.Payment.PaymentDate,
                row.Payment.SupplierLegalName,
                row.Payment.SupplierCountry,
                row.Payment.SupplierTaxId,
                row.Payment.GrossIncomeRon,
                row.Decision.TaxRate,
                row.Decision.TaxDue,
                row.Decision.ObligationCode,
                row.Decision.Status,
                row.Decision.Explanation,
                row.Platform,
                row.Certificate?.Treaty,
                row.Certificate?.ResidenceCertValidFrom,
                row.Certificate?.ResidenceCertValidTo));
    }
}

/// <summary>O decizie de impozit nerezident, în coada Adminului.</summary>
public sealed record NonResidentDecisionDto(
    Guid Id,
    Guid PaymentId,
    Guid PfaId,
    string SupplierLegalName,
    string SupplierCountry,
    string SupplierTaxId,
    DateOnly PaymentDate,
    decimal GrossIncomeRon,
    decimal TaxRate,
    decimal TaxDue,
    string ObligationCode,
    NonResidentDecisionStatus Status,
    string Explanation,
    DateTime? ConfirmedAt,
    string? ConfirmationReason);

/// <summary><c>GET /accounting/pfas/{pfaId}/non-resident-decisions?status=</c> — coada <c>NeedsLegalConfirmation</c>.</summary>
public sealed record ListNonResidentDecisionsQuery(Guid PfaId, NonResidentDecisionStatus? Status) : IQuery<IReadOnlyList<NonResidentDecisionDto>>;

internal sealed class ListNonResidentDecisionsQueryHandler(IApplicationDbContext db)
    : IQueryHandler<ListNonResidentDecisionsQuery, IReadOnlyList<NonResidentDecisionDto>>
{
    public async Task<Result<IReadOnlyList<NonResidentDecisionDto>>> Handle(ListNonResidentDecisionsQuery query, CancellationToken cancellationToken)
    {
        await NonResidentSync.SyncAsync(db, query.PfaId, cancellationToken);
        return await NonResidentSync.Active(db).AsNoTracking()
            .Where(p => p.PfaRegistrationId == query.PfaId)
            .Join(db.NonResidentTaxDecisions, p => p.Id, d => d.PaymentId, (p, d) => new { p, d })
            .Where(row => query.Status == null || row.d.Status == query.Status)
            .OrderBy(row => row.p.PaymentDate)
            .Select(row => new NonResidentDecisionDto(
                row.d.Id, row.p.Id, row.p.PfaRegistrationId, row.p.SupplierLegalName, row.p.SupplierCountry, row.p.SupplierTaxId, row.p.PaymentDate,
                row.p.GrossIncomeRon, row.d.TaxRate, row.d.TaxDue, row.d.ObligationCode, row.d.Status, row.d.Explanation, row.d.ConfirmedAtUtc, row.d.ConfirmationReason))
            .ToListAsync(cancellationToken);
    }
}

/// <summary>
/// <c>POST /accounting/non-resident-decisions/{id}/confirm</c> — <c>{ reason }</c> (F23): Adminul
/// confirmă regula aplicată; D100 lunii poate fi generată.
/// </summary>
public sealed record ConfirmNonResidentDecisionCommand(Guid DecisionId, string? Reason) : ICommand<NonResidentDecisionDto>;

internal sealed class ConfirmNonResidentDecisionCommandHandler(IApplicationDbContext db, IUserContext userContext)
    : ICommandHandler<ConfirmNonResidentDecisionCommand, NonResidentDecisionDto>
{
    public static readonly Error NotFound = Error.NotFound("Accounting.NonResidentDecisionNotFound", "Decizia nu există.");

    public async Task<Result<NonResidentDecisionDto>> Handle(ConfirmNonResidentDecisionCommand command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.Reason))
        {
            return Result.Failure<NonResidentDecisionDto>(AccountingErrors.ReasonRequired);
        }

        NonResidentTaxDecision? decision = await db.NonResidentTaxDecisions.SingleOrDefaultAsync(d => d.Id == command.DecisionId, cancellationToken);
        if (decision is null)
        {
            return Result.Failure<NonResidentDecisionDto>(NotFound);
        }

        NonResidentPayment payment = await db.NonResidentPayments.SingleAsync(p => p.Id == decision.PaymentId, cancellationToken);
        NonResidentDecisionStatus before = decision.Status;
        decision.Status = NonResidentDecisionStatus.Confirmed;
        decision.ConfirmedByUserId = userContext.UserId;
        decision.ConfirmedAtUtc = DateTime.UtcNow;
        decision.ConfirmationReason = command.Reason.Trim();
        decision.UpdatedAtUtc = DateTime.UtcNow;
        AccountingAudit.Record(db, payment.PfaRegistrationId, nameof(NonResidentTaxDecision), decision.Id, "CONFIRM",
            new { status = before }, new { status = decision.Status, decision.TaxRate, decision.TaxDue }, decision.ConfirmationReason, userContext.UserId);
        await db.SaveChangesAsync(cancellationToken);
        return new NonResidentDecisionDto(
            decision.Id, payment.Id, payment.PfaRegistrationId, payment.SupplierLegalName, payment.SupplierCountry, payment.SupplierTaxId, payment.PaymentDate,
            payment.GrossIncomeRon, decision.TaxRate, decision.TaxDue, decision.ObligationCode, decision.Status, decision.Explanation, decision.ConfirmedAtUtc,
            decision.ConfirmationReason);
    }
}
