using Application.Abstractions.Data;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>
/// Categoriile învățate pe furnizor (plan registre §3.5, D4): când omul alege categoria unei cheltuieli,
/// furnizorul o păstrează; cheltuielile lui fără categorie, din lunile deschise, o primesc, iar importurile
/// următoare o aplică singure. Ultima alegere a omului câștigă. Plata personală nu se învață: același
/// supermarket poate fi o dată cheltuială, altă dată prelevare.
/// </summary>
public static class SupplierCategories
{
    public const string Personal = "PERSONAL";

    /// <summary>Cheia furnizorului; null când numele e prea scurt ca să fie sigur.</summary>
    public static string? KeyOf(string? counterparty)
    {
        if (string.IsNullOrWhiteSpace(counterparty))
        {
            return null;
        }

        string key = CounterpartyRules.NameKey(counterparty, null);
        return key.Length >= 3 ? key : null;
    }

    /// <summary>Salvează alegerea omului pentru furnizorul cheltuielii și o aplică celorlalte cheltuieli fără categorie.</summary>
    public static async Task<int> LearnAsync(IApplicationDbContext db, LedgerEntry entry, LedgerRules rules, Guid? userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.TransactionType != LedgerTransactionType.Expense || entry.Category is not { Length: > 0 } category || category == Personal ||
            KeyOf(entry.Counterparty) is not { } key)
        {
            return 0;
        }

        SupplierCategoryRule? rule = await db.SupplierCategoryRules
            .SingleOrDefaultAsync(r => r.PfaRegistrationId == entry.PfaRegistrationId && r.NameKey == key, cancellationToken);
        if (rule is null)
        {
            rule = new SupplierCategoryRule
            {
                Id = Guid.NewGuid(),
                PfaRegistrationId = entry.PfaRegistrationId,
                NameKey = key,
                Category = category,
                CreatedByUserId = userId,
                CreatedAtUtc = DateTime.UtcNow,
            };
            db.SupplierCategoryRules.Add(rule);
            AccountingAudit.Record(db, entry.PfaRegistrationId, nameof(SupplierCategoryRule), rule.Id, "CREATE", null,
                new { rule.NameKey, rule.Category }, $"Învățată din alegerea pentru {entry.Counterparty}.", userId);
        }
        else if (rule.Category != category)
        {
            string before = rule.Category;
            rule.Category = category;
            AccountingAudit.Record(db, entry.PfaRegistrationId, nameof(SupplierCategoryRule), rule.Id, "UPDATE", new { Category = before },
                new { rule.Category }, $"Schimbată din alegerea pentru {entry.Counterparty}.", userId);
        }

        List<SupplierCategoryRule> learned = [rule];
        return await ApplyAsync(db, entry.PfaRegistrationId, learned, rules, entry.Id, cancellationToken);
    }

    /// <summary>Cheltuielile fără categorie din lunile deschise primesc categoria învățată a furnizorului.</summary>
    public static async Task<int> ApplyAsync(IApplicationDbContext db, Guid pfaId, LedgerRules rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        List<SupplierCategoryRule> learned = await db.SupplierCategoryRules.AsNoTracking()
            .Where(r => r.PfaRegistrationId == pfaId)
            .ToListAsync(cancellationToken);
        return learned.Count == 0 ? 0 : await ApplyAsync(db, pfaId, learned, rules, null, cancellationToken);
    }

    private static async Task<int> ApplyAsync(
        IApplicationDbContext db, Guid pfaId, List<SupplierCategoryRule> learned, LedgerRules rules, Guid? except, CancellationToken cancellationToken)
    {
        List<string> closed = [.. await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken)];
        List<LedgerEntry> open = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == pfaId && e.TransactionType == LedgerTransactionType.Expense && e.Category == null &&
                        e.Counterparty != null && e.Amount != 0 && e.Status != LedgerEntryStatus.Locked && !e.ClosedPeriodFlag &&
                        e.StornoOfEntryId == null && e.CorrectsEntryId == null && !closed.Contains(e.AccountingPeriod) && e.Id != except)
            .ToListAsync(cancellationToken);
        var byKey = learned.ToDictionary(r => r.NameKey, r => r.Category, StringComparer.Ordinal);
        int applied = 0;
        foreach (LedgerEntry entry in open)
        {
            if (KeyOf(entry.Counterparty) is { } key && byKey.TryGetValue(key, out string? category) &&
                rules.Categories.Any(c => c.Category == category))
            {
                entry.Category = category;
                DeductibilityService.Resolve(entry, rules);
                BankClassifications.Sync(entry, rules);
                applied++;
            }
        }

        return applied;
    }
}
