using System.Globalization;
using Application.Abstractions.Data;
using Domain.Accounting;
using Domain.Banking;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>
/// Invariantul registrelor (tieout): fiecare fapt ajunge exact într-un loc. Fiecare tranzacție din extras
/// e în registru o singură dată (suma înregistrărilor ei, cu stornări și anulări, e suma din extras), iar
/// fiecare document confirmat justifică o singură plată, care există. Altfel luna nu se poate închide:
/// nu ies registre greșite.
/// </summary>
internal static class LedgerConsistency
{
    private static readonly CultureInfo Ro = CultureInfo.GetCultureInfo("ro-RO");

    /// <summary>Ce încalcă invariantul în intervalul dat, în cuvintele adminului; listă goală = totul e la locul lui.</summary>
    public static async Task<IReadOnlyList<string>> ViolationsAsync(
        IApplicationDbContext db, LedgerImportContext context, DateOnly start, DateOnly end, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        DateOnly from = context.From is { } engaged && engaged > start ? engaged : start;
        DateOnly to = context.To is { } finished && finished < end ? finished : end;
        if (from > to)
        {
            return [];
        }

        var violations = new List<string>();
        IQueryable<BankTransaction> query = await PfaBankTransactions.QueryAsync(db, context.PfaId, context.UserId, cancellationToken);
        var transactions = await query
            .Where(t => (t.BookingDate ?? t.ValueDate) >= from && (t.BookingDate ?? t.ValueDate) <= to)
            .Select(t => new { t.Id, t.Amount, Date = (t.BookingDate ?? t.ValueDate)!.Value })
            .ToListAsync(cancellationToken);
        List<Guid> ids = [.. transactions.Select(t => t.Id)];
        var booked = (await db.LedgerEntries.AsNoTracking()
                .Where(e => e.PfaRegistrationId == context.PfaId && e.BankTransactionId != null && ids.Contains(e.BankTransactionId.Value))
                .Select(e => new { Id = e.BankTransactionId!.Value, e.Amount })
                .ToListAsync(cancellationToken))
            .GroupBy(e => e.Id)
            .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount));
        HashSet<Guid> waiting = [.. await db.LedgerMatchProposals.AsNoTracking()
            .Where(p => p.PfaRegistrationId == context.PfaId && p.Accepted == null && ids.Contains(p.BankTransactionId))
            .Select(p => p.BankTransactionId)
            .ToListAsync(cancellationToken)];

        int missing = 0;
        foreach (var transaction in transactions.OrderBy(t => t.Date))
        {
            decimal sum = booked.GetValueOrDefault(transaction.Id);
            if (sum == transaction.Amount)
            {
                continue;
            }

            if (sum == 0 && !booked.ContainsKey(transaction.Id))
            {
                if (!waiting.Contains(transaction.Id))
                {
                    missing++;
                }

                continue;
            }

            violations.Add($"Tranzacția de {Lei(transaction.Amount)} din {Day(transaction.Date)} e în registru cu {Lei(sum)}.");
        }

        if (missing > 0)
        {
            violations.Insert(0, missing == 1
                ? "O tranzacție din extras nu e încă în registru."
                : $"{missing} tranzacții din extras nu sunt încă în registru.");
        }

        var documents = await db.ExpenseDocuments.AsNoTracking()
            .Where(d => d.PfaRegistrationId == context.PfaId && d.LedgerEntryId != null)
            .Join(db.LedgerEntries.AsNoTracking(), d => d.LedgerEntryId, e => e.Id, (d, e) => new { d.Merchant, d.Number, e.Amount, e.Date, e.StornoOfEntryId })
            .Where(x => x.Date >= from && x.Date <= to && x.StornoOfEntryId == null)
            .ToListAsync(cancellationToken);
        violations.AddRange(documents
            .Where(d => d.Amount == 0)
            .Select(d => $"Documentul {Name(d.Merchant, d.Number)} din {Day(d.Date)} nu justifică nicio plată."));

        var shared = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.PfaRegistrationId == context.PfaId && e.SourceDocumentId != null && e.Amount != 0 &&
                        e.StornoOfEntryId == null && e.SettlementGroupId == null && e.Date >= from && e.Date <= to &&
                        (e.Source == LedgerSource.Upload || e.Source == LedgerSource.Bank))
            .GroupBy(e => e.SourceDocumentId)
            .Where(g => g.Count() > 1)
            .Select(g => new { Count = g.Count(), Date = g.Min(e => e.Date), Amount = g.Min(e => e.Amount) })
            .ToListAsync(cancellationToken);
        violations.AddRange(shared.Select(s => $"Același document justifică {s.Count} plăți ({Lei(s.Amount)}, {Day(s.Date)})."));

        // Bonul plătit cu cardul își așteaptă tranzacția; întrebarea apare abia după zilele de așteptare.
        DateOnly waited = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-context.Options.UnpaidDocumentDays);
        List<string> closed = [.. context.ClosedPeriods];
        int unpaid = (await db.ExpenseDocuments.AsNoTracking()
                .Where(d => d.PfaRegistrationId == context.PfaId && d.LedgerEntryId == null && d.Date >= from && d.Date <= to && d.Total > 0 &&
                            (d.PaymentOnReceipt != ExpenseUploads.Card || d.Date <= waited))
                .InUse(db)
                .Select(d => d.Date!.Value)
                .ToListAsync(cancellationToken))
            .Count(date => !closed.Contains(LedgerSupport.PeriodOf(date)));
        if (unpaid > 0)
        {
            violations.Add(unpaid == 1
                ? "Un document încărcat n-are încă plată: răspunde la „Cum a fost plătit?”."
                : $"{unpaid} documente încărcate n-au încă plată: răspunde la „Cum a fost plătit?”.");
        }

        int bankWithoutTransaction = await db.LedgerEntries.AsNoTracking()
            .CountAsync(e => e.PfaRegistrationId == context.PfaId && e.PaymentMethod == PaymentMethod.Bank && e.BankTransactionId == null &&
                             e.Amount != 0 && e.StornoOfEntryId == null && e.CorrectsEntryId == null && e.Date >= from && e.Date <= to, cancellationToken);
        if (bankWithoutTransaction > 0)
        {
            violations.Add(bankWithoutTransaction == 1
                ? "O plată e trecută „bancă” fără tranzacție în extras."
                : $"{bankWithoutTransaction} plăți sunt trecute „bancă” fără tranzacție în extras.");
        }
        return violations;
    }

    private static string Name(string? merchant, string? number)
    {
        string? numbered = number is null ? null : $"nr. {number}";
        string name = string.Join(" ", new[] { merchant, numbered }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return name.Length > 0 ? name : "încărcat";
    }

    private static string Lei(decimal value) => value.ToString("#,##0.00", Ro) + " lei";

    private static string Day(DateOnly date) => date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
}
