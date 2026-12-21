using Application.Abstractions.Data;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>
/// Facturile primite prin RO e-Factura și plățile lor din bancă (spec flux contabil R03–R04b).
/// </summary>
/// <remarks>
/// <para>
/// Factura singură nu creează nimic în ledger (R03): apare în RJIP doar plata ei. Plata bancară se leagă
/// de factură când e sigur, după furnizor (IBAN, CUI, nume sau numărul facturii în detalii) și suma
/// rămasă de plată; plățile mai mici sunt tranșe (R04b). Regulile: <see cref="InvoiceMatching"/>.
/// </para>
/// <para>
/// Un match ambiguu nu se aplică: plata rămâne nelegată și intră în „De rezolvat” cu facturile posibile.
/// </para>
/// </remarks>
internal sealed class EFacturaLedgerSource(IApplicationDbContext db) : ILedgerSource
{
    public int Order => 3;

    public async Task<LedgerImportResult> ImportAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        List<EFacturaMessage> invoices = await InvoiceMatching.OpenInvoicesAsync(db, context.PfaId, cancellationToken);
        if (invoices.Count == 0)
        {
            return new LedgerImportResult(LedgerSource.EFactura, 0, 0, []);
        }

        int uploadedLinked = 0;
        var uploadNotes = new List<string>();
        List<ExpenseDocument> uploaded = await db.ExpenseDocuments.Where(d => d.PfaRegistrationId == context.PfaId && d.LedgerEntryId != null && d.Number != null).ToListAsync(cancellationToken);
        List<LedgerEntry> documentedPayments = await db.LedgerEntries.Where(e => e.PfaRegistrationId == context.PfaId && e.SourceDocumentId != null &&
            e.EFacturaMessageId == null && e.Amount < 0 && e.TransactionType == LedgerTransactionType.Expense && e.Status != LedgerEntryStatus.Locked && !e.ClosedPeriodFlag).ToListAsync(cancellationToken);
        var uploadedMatches = new List<(EFacturaMessage Invoice, LedgerEntry Payment)>();
        foreach (EFacturaMessage invoice in invoices.Where(i => i.PaidAmount == 0))
        {
            string cui = new((invoice.SupplierCif ?? string.Empty).Where(char.IsDigit).ToArray());
            if (cui.Length == 0 || string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
            {
                continue;
            }
            foreach (ExpenseDocument document in uploaded.Where(d => d.Number == invoice.InvoiceNumber && d.Date == invoice.IssueDate && d.Total == invoice.TotalAmount &&
                new string((d.MerchantCui ?? string.Empty).Where(char.IsDigit).ToArray()) == cui))
            {
                LedgerEntry? payment = documentedPayments.SingleOrDefault(e => e.Id == document.LedgerEntryId && e.SourceDocumentId == document.DocumentId &&
                    e.Date >= invoice.IssueDate && -e.Amount == invoice.TotalAmount && !context.ClosedPeriods.Contains(e.AccountingPeriod));
                if (payment != null)
                {
                    uploadedMatches.Add((invoice, payment));
                }
            }
        }
        foreach ((EFacturaMessage invoice, LedgerEntry payment) in uploadedMatches)
        {
            if (uploadedMatches.Count(m => m.Invoice.Id == invoice.Id) != 1 || uploadedMatches.Count(m => m.Payment.Id == payment.Id) != 1)
            {
                uploadNotes.Add($"Factura {invoice.InvoiceNumber} are mai multe potriviri cu documente încărcate; verifică asocierea manual.");
                continue;
            }
            // Attach the ANAF original to the existing cash/bank payment, preserving its tax treatment.
            payment.EFacturaMessageId = invoice.Id;
            invoice.PaidAmount = Math.Abs(payment.Amount);
            invoice.PaymentStatus = InvoicePaymentStatus.Paid;
            uploadedLinked++;
        }

        invoices = invoices.Where(i => i.PaymentStatus != InvoicePaymentStatus.Paid).ToList();
        if (invoices.Count == 0)
        {
            return new LedgerImportResult(LedgerSource.EFactura, 0, uploadedLinked, uploadNotes);
        }
        DateOnly earliest = invoices.Min(i => i.IssueDate!.Value);
        List<LedgerEntry> payments = await InvoiceMatching.OpenPayments(db.LedgerEntries, context.PfaId)
            .Where(e => e.Date >= earliest)
            .ToListAsync(cancellationToken);
        payments.RemoveAll(p => context.ClosedPeriods.Contains(p.AccountingPeriod));
        Dictionary<Guid, string> ibans = await InvoiceMatching.PayeeIbansAsync(db, payments, cancellationToken);

        // Candidații în ambele sensuri: o legătură se aplică doar când e limpede cu ce factură merge plata.
        InvoiceMatches matches = InvoiceMatching.Resolve(InvoiceMatching.Candidates(invoices, payments, ibans));
        int updated = uploadedLinked;
        foreach (InvoiceCandidate link in matches.Links)
        {
            InvoiceMatching.Link(link.Invoice, link.Payment, link.Partial);
            InvoiceCategories.Fill(link.Payment, link.Invoice, context.Rules);
            DeductibilityService.Resolve(link.Payment, context.Rules);
            updated++;
        }

        var notes = new List<string>(uploadNotes);
        notes.AddRange(matches.Ambiguous.Select(pair => InvoiceMatching.Question(payments.Single(p => p.Id == pair.Key), pair.Value)));
        return new LedgerImportResult(LedgerSource.EFactura, 0, updated, [.. notes.Distinct()]);
    }
}
