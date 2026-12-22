using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Abstractions.Services;
using Application.Accounting.Contracts;
using Application.Accounting.Documents;
using Application.Accounting.Ledger;
using Domain.Accounting;
using Domain.Banking;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Accounting.Registers;

/// <summary>O clasificare posibilă, cu explicația ei din RJIP.</summary>
public sealed record ClassificationOptionDto(BankClassification Classification, string Label);

/// <summary>O factură e-Factura care poate fi cea plătită.</summary>
/// <param name="Due">Cât mai era de plată din ea.</param>
public sealed record InvoiceOptionDto(Guid EFacturaMessageId, string? Number, DateOnly? IssueDate, string? Supplier, decimal Total, decimal Due);

/// <summary>Un bon încărcat care poate fi justificativul plății.</summary>
/// <param name="LedgerEntryId">Înregistrarea bonului (plata „numerar” sau „card neconectat”).</param>
/// <param name="Why">De ce se potrivește, în cuvinte.</param>
public sealed record DocumentOptionDto(Guid LedgerEntryId, DateOnly Date, string? Merchant, string Label, decimal Amount, string Why);

/// <summary>O plată din bancă de aceeași sumă care poate fi cea a documentului.</summary>
public sealed record PaymentOptionDto(Guid LedgerEntryId, DateOnly Date, string? Counterparty, decimal Amount);

/// <summary>Un rând de rezolvat: tranzacția, textul băncii și propunerea, dacă există.</summary>
/// <param name="CanApplyToSimilar">Are contrapartidă recunoscută (nume sau IBAN): se poate salva regula.</param>
/// <param name="Reason">Motivul concret pentru care rândul n-a putut fi rezolvat automat.</param>
/// <param name="Invoices">La <see cref="RegisterExceptionKind.InvoiceToChoose"/>: facturile dintre care se alege.</param>
/// <param name="DocumentId">La <see cref="RegisterExceptionKind.DocumentToReview"/>: documentul de aprobat.</param>
public sealed record RegisterExceptionItemDto(
    Guid LedgerEntryId,
    DateOnly Date,
    decimal Amount,
    string BankDetails,
    ClassificationOptionDto? Proposal,
    IReadOnlyList<ClassificationOptionDto> Options,
    bool CanApplyToSimilar,
    string Reason = "",
    IReadOnlyList<InvoiceOptionDto>? Invoices = null,
    IReadOnlyList<DocumentOptionDto>? Documents = null,
    Guid? ExpenseDocumentId = null,
    IReadOnlyList<PaymentOptionDto>? Payments = null,
    Guid? DocumentId = null);

public sealed record RegisterExceptionGroupDto(RegisterExceptionKind Kind, string Label, IReadOnlyList<RegisterExceptionItemDto> Items);

/// <summary>Excepțiile RJIP ale anului, grupate pe tip; <see cref="Total"/> = numărul din panoul registrelor.</summary>
public sealed record RegisterExceptionsDto(Guid PfaId, int Year, int Total, IReadOnlyList<RegisterExceptionGroupDto> Groups);

/// <summary><c>GET /accounting/pfas/{pfaId}/registers/exceptions?year=</c></summary>
public sealed record GetRegisterExceptionsQuery(Guid PfaId, int Year) : IQuery<RegisterExceptionsDto>;

internal sealed class GetRegisterExceptionsQueryHandler(IApplicationDbContext db, Microsoft.Extensions.Options.IOptions<AccountingOptions>? options = null)
    : IQueryHandler<GetRegisterExceptionsQuery, RegisterExceptionsDto>
{
    private static readonly (RegisterExceptionKind Kind, string Label)[] Order =
    [
        (RegisterExceptionKind.InvoiceToChoose, "Factură de ales"),
        (RegisterExceptionKind.DocumentToChoose, "Bon de ales"),
        (RegisterExceptionKind.PaymentUnknown, "Cum a fost plătit?"),
        (RegisterExceptionKind.DocumentToReview, "Document de aprobat"),
        (RegisterExceptionKind.UnidentifiedIncome, "Încasări neidentificate"),
        (RegisterExceptionKind.UnclassifiedPayment, "Plăți neclasificate"),
        (RegisterExceptionKind.TransferToConfirm, "Transferuri de confirmat"),
        (RegisterExceptionKind.MissingDocument, "Document lipsă"),
        (RegisterExceptionKind.UnreconciledPayout, "Payout-uri de reconciliat"),
    ];

    public async Task<Result<RegisterExceptionsDto>> Handle(GetRegisterExceptionsQuery query, CancellationToken cancellationToken)
    {
        if (query.Year is < 2000 or > 2100)
        {
            return Result.Failure<RegisterExceptionsDto>(RegisterErrors.InvalidYear);
        }

        var start = new DateOnly(query.Year, 1, 1);
        var end = new DateOnly(query.Year, 12, 31);
        List<LedgerEntry> entries = await RegisterExceptionData.CandidatesAsync(db, query.PfaId, start, end, cancellationToken);
        Dictionary<Guid, BankTransaction> transactions = await RegisterExceptionData.TransactionsAsync(db, entries, cancellationToken);
        IReadOnlyDictionary<Guid, IReadOnlyList<EFacturaMessage>> choices = await RegisterExceptionData.InvoiceChoicesAsync(db, query.PfaId, entries, cancellationToken);
        AccountingOptions settings = options?.Value ?? new AccountingOptions();
        IReadOnlyDictionary<Guid, IReadOnlyList<DocumentPaymentCandidate>> receipts = await DocumentPayments.ChoicesAsync(
            db, query.PfaId, settings.ExpenseMatchDays, cancellationToken);
        IReadOnlyList<UnpaidDocument> unpaid = await DocumentPayments.UnpaidAsync(
            db, query.PfaId, start, end, DateOnly.FromDateTime(DateTime.UtcNow), settings.UnpaidDocumentDays, settings.ExpenseMatchDays, cancellationToken);

        List<(RegisterExceptionKind Kind, RegisterExceptionItemDto Item)> items = [.. entries
            .Select(entry => (Entry: entry, Kind: KindOf(entry, choices, receipts)))
            .Where(pair => pair.Kind is not null)
            .OrderBy(pair => pair.Entry.Date)
            .Select(pair => (pair.Kind!.Value, Item(pair.Entry, pair.Kind!.Value, transactions.GetValueOrDefault(pair.Entry.BankTransactionId ?? Guid.Empty),
                choices.GetValueOrDefault(pair.Entry.Id), receipts.GetValueOrDefault(pair.Entry.Id))))];
        IReadOnlyDictionary<Guid, string> reviews = await DocumentReviews.ReasonsAsync(db, entries, cancellationToken);
        items = [.. items.Select(i => i.Kind == RegisterExceptionKind.DocumentToReview && reviews.TryGetValue(i.Item.LedgerEntryId, out string? why)
            ? (i.Kind, i.Item with { Reason = why, Options = [], CanApplyToSimilar = false, DocumentId = entries.First(e => e.Id == i.Item.LedgerEntryId).SourceDocumentId })
            : i)];
        items.AddRange(unpaid.Select(u => (RegisterExceptionKind.PaymentUnknown, Unpaid(u))));

        List<RegisterExceptionGroupDto> groups = [.. Order
            .Select(group => new RegisterExceptionGroupDto(group.Kind, group.Label, [.. items.Where(i => i.Kind == group.Kind).Select(i => i.Item)]))
            .Where(group => group.Items.Count > 0)];
        return new RegisterExceptionsDto(query.PfaId, query.Year, items.Count, groups);
    }

    /// <summary>„Cum a fost plătit?”: documentul, cu plățile din bancă de aceeași sumă dintre care se poate alege.</summary>
    private static RegisterExceptionItemDto Unpaid(UnpaidDocument unpaid)
    {
        ExpenseDocument document = unpaid.Document;
        string merchant = document.Merchant ?? "comerciant necitit";
        string number = document.Number is { Length: > 0 } n ? $" nr. {n}" : string.Empty;
        string uploaded = DateOnly.FromDateTime(document.UploadedAtUtc).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);
        string reason = (unpaid.Unreadable, unpaid.Payments.Count) switch
        {
            (true, _) => $"Documentul încărcat pe {uploaded} nu s-a putut citi complet: completează data și totalul, apoi alege cum a fost plătit.",
            (false, 0) => $"Bonul{number} de la {merchant} n-are plată în extras. Cum a fost plătit?",
            _ => $"Bonul{number} de la {merchant} n-are plata la același comerciant. E una dintre plățile de mai jos?",
        };

        return new RegisterExceptionItemDto(
            document.Id,
            unpaid.Date,
            -(document.Total ?? 0),
            merchant,
            null,
            [],
            false,
            reason,
            ExpenseDocumentId: document.Id,
            Payments: [.. unpaid.Payments.Select(p => new PaymentOptionDto(p.Id, p.Date, p.Counterparty, p.Amount))]);
    }

    private static RegisterExceptionKind? KindOf(
        LedgerEntry entry, IReadOnlyDictionary<Guid, IReadOnlyList<EFacturaMessage>> invoices, IReadOnlyDictionary<Guid, IReadOnlyList<DocumentPaymentCandidate>> receipts)
    {
        if (invoices.ContainsKey(entry.Id))
        {
            return RegisterExceptionKind.InvoiceToChoose;
        }

        RegisterExceptionKind? kind = RjipExplanations.ExceptionOf(entry);
        return kind is RegisterExceptionKind.MissingDocument or RegisterExceptionKind.UnclassifiedPayment && receipts.ContainsKey(entry.Id)
            ? RegisterExceptionKind.DocumentToChoose
            : kind;
    }

    private static RegisterExceptionItemDto Item(
        LedgerEntry entry, RegisterExceptionKind kind, BankTransaction? transaction, IReadOnlyList<EFacturaMessage>? invoices, IReadOnlyList<DocumentPaymentCandidate>? receipts)
    {
        bool bank = entry.Source == LedgerSource.Bank && transaction is not null;
        string details = transaction is null
            ? entry.Description
            : string.Join(" · ", new[] { transaction.CounterpartyName, transaction.RemittanceInfo }.Where(text => !string.IsNullOrWhiteSpace(text)));
        return new RegisterExceptionItemDto(
            entry.Id,
            entry.Date,
            entry.Amount,
            details.Length > 0 ? details : entry.Description,
            entry.ProposedClassification is { } proposal ? Option(proposal) : null,
            bank ? [.. BankClassifications.OptionsFor(entry.Amount).Select(Option)] : [],
            bank && (CounterpartyRules.NameKey(transaction!.CounterpartyName, transaction.RemittanceInfo).Length >= 3 || transaction.CounterpartyIban is not null),
            Reason(entry, kind, transaction, invoices, receipts),
            invoices?.Select(i => new InvoiceOptionDto(i.Id, i.InvoiceNumber, i.IssueDate, i.SupplierName, i.TotalAmount ?? 0, (i.TotalAmount ?? 0) - i.PaidAmount)).ToList(),
            kind == RegisterExceptionKind.DocumentToChoose
                ? receipts?.Select(c => new DocumentOptionDto(
                    c.Document.Id, DocumentPayments.DocumentDateOf(c.Document), c.Document.Counterparty, c.Document.DocumentLabel, c.Document.Amount, c.Why)).ToList()
                : null);
    }

    /// <summary>De ce n-a putut fi rezolvat automat, în cuvintele adminului.</summary>
    private static string Reason(
        LedgerEntry entry, RegisterExceptionKind kind, BankTransaction? transaction, IReadOnlyList<EFacturaMessage>? invoices, IReadOnlyList<DocumentPaymentCandidate>? receipts)
    {
        string? who = new[] { transaction?.CounterpartyName, entry.Counterparty }.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))?.Trim();
        string text = (transaction?.RemittanceInfo ?? entry.Description).Trim();
        string quoted = text.Length == 0 ? string.Empty : $" „{text}”";
        return kind switch
        {
            RegisterExceptionKind.InvoiceToChoose when invoices is { Count: > 0 } => InvoiceMatching.Question(entry, invoices),
            RegisterExceptionKind.DocumentToChoose when receipts is { Count: > 1 } =>
                $"Plata de {AccountingJson.Amount(Math.Abs(entry.Amount))} lei{(who is null ? string.Empty : $" către {who}")} se potrivește la fel de bine cu {receipts.Count} bonuri. Care e?",
            RegisterExceptionKind.DocumentToChoose =>
                $"Bonul se potrivește la fel de bine și cu altă plată de {AccountingJson.Amount(Math.Abs(entry.Amount))} lei. E plata aceasta?",
            RegisterExceptionKind.UnidentifiedIncome => who is null
                ? $"Încasare{quoted} fără plătitor în extras. Ce fel de încasare e?"
                : $"Încasare de la {who}: nu e platformă, titular sau client cunoscut. Ce fel de încasare e?",
            RegisterExceptionKind.UnclassifiedPayment => who is null
                ? $"Plată{quoted} fără beneficiar în extras: alege categoria."
                : $"Furnizor necunoscut ({who}): alege categoria plății.",
            RegisterExceptionKind.TransferToConfirm => $"Transfer propus{quoted}: confirmă că e transfer, nu cheltuială.",
            RegisterExceptionKind.MissingDocument => who is null
                ? $"Plată{quoted} fără document: nicio factură e-Factura sau bon nu se potrivește."
                : $"Plată fără document către {who}: nicio factură e-Factura sau bon nu se potrivește.",
            RegisterExceptionKind.UnreconciledPayout => "Payout vechi rămas de reconciliat într-un rând blocat.",
            _ => string.Empty,
        };
    }

    private static ClassificationOptionDto Option(BankClassification classification) => new(classification, BankClassifications.Label(classification));
}

internal static class RegisterExceptionData
{
    /// <summary>Plățile cu mai multe facturi e-Factura posibile (aceleași reguli ca importul), cu facturile.</summary>
    public static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<EFacturaMessage>>> InvoiceChoicesAsync(
        IApplicationDbContext db, Guid pfaId, IEnumerable<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        List<LedgerEntry> payments = [.. entries.Where(InvoiceMatching.IsOpenPayment)];
        if (payments.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<EFacturaMessage>>();
        }

        List<EFacturaMessage> invoices = await InvoiceMatching.OpenInvoicesAsync(db, pfaId, cancellationToken, tracking: false);
        if (invoices.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<EFacturaMessage>>();
        }

        Dictionary<Guid, string> ibans = await InvoiceMatching.PayeeIbansAsync(db, payments, cancellationToken);
        return InvoiceMatching.Resolve(InvoiceMatching.Candidates(invoices, payments, ibans)).Ambiguous;
    }

    /// <summary>Înregistrările care pot fi excepții (aceeași regulă ca numărătoarea din panou).</summary>
    public static Task<List<LedgerEntry>> CandidatesAsync(IApplicationDbContext db, Guid pfaId, DateOnly start, DateOnly end, CancellationToken cancellationToken) =>
        db.LedgerEntries.AsNoTracking()
            .Where(e => e.PfaRegistrationId == pfaId && e.Date >= start && e.Date <= end && e.StornoOfEntryId == null && !e.ClosedPeriodFlag &&
                        (e.ReconciliationStatus == ReconciliationStatus.Unmatched ||
                         e.ReconciliationStatus == ReconciliationStatus.NeedsReview ||
                         e.TransactionType == LedgerTransactionType.PlatformSettlement))
            .ToListAsync(cancellationToken);

    public static async Task<Dictionary<Guid, BankTransaction>> TransactionsAsync(IApplicationDbContext db, IEnumerable<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. entries.Select(e => e.BankTransactionId).OfType<Guid>().Distinct()];
        return ids.Count == 0
            ? []
            : await db.BankTransactions.AsNoTracking().Where(t => ids.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);
    }
}

internal static class ClassificationErrors
{
    public static readonly Error NotFound = Error.NotFound("Accounting.LedgerEntryNotFound", "Înregistrarea nu există.");

    public static readonly Error NotBank = Error.Problem("Accounting.ClassifyNotBank", "Se clasifică doar tranzacțiile importate din bancă.");

    public static readonly Error Locked = Error.Conflict("Accounting.ClassifyLocked", "Înregistrarea e într-o lună închisă; corecția se face prin stornare.");

    public static readonly Error WrongDirection = Error.Problem("Accounting.ClassifyDirection", "Clasificarea nu se potrivește cu sensul tranzacției (încasare sau plată).");

    public static readonly Error NoCounterparty = Error.Problem("Accounting.ClassifyNoCounterparty", "Tranzacția nu are contrapartidă recunoscută: regula nu se poate salva.");
}

/// <param name="Classified">Câte înregistrări s-au clasificat, inclusiv cea aleasă.</param>
public sealed record ClassificationResultDto(int Classified, Guid? RuleId);

/// <summary>
/// <c>POST /accounting/ledger-entries/{id}/classify</c> — confirmă propunerea sau alege altă clasificare.
/// Cu <see cref="ApplyToSimilar"/>, salvează regula pe contrapartidă și reclasifică tranzacțiile similare
/// încă nerezolvate din lunile deschise; importurile viitoare o aplică direct.
/// </summary>
public sealed record ClassifyBankEntryCommand(Guid LedgerEntryId, BankClassification Classification, bool ApplyToSimilar) : ICommand<ClassificationResultDto>;

internal sealed class ClassifyBankEntryCommandHandler(IApplicationDbContext db, IUserContext userContext) : ICommandHandler<ClassifyBankEntryCommand, ClassificationResultDto>
{
    public async Task<Result<ClassificationResultDto>> Handle(ClassifyBankEntryCommand command, CancellationToken cancellationToken)
    {
        LedgerEntry? entry = await db.LedgerEntries.SingleOrDefaultAsync(e => e.Id == command.LedgerEntryId, cancellationToken);
        if (entry is null)
        {
            return Result.Failure<ClassificationResultDto>(ClassificationErrors.NotFound);
        }

        if (entry.Source != LedgerSource.Bank || entry.BankTransactionId is not { } transactionId || entry.StornoOfEntryId is not null)
        {
            return Result.Failure<ClassificationResultDto>(ClassificationErrors.NotBank);
        }

        if (entry.Status == LedgerEntryStatus.Locked || entry.ClosedPeriodFlag)
        {
            return Result.Failure<ClassificationResultDto>(ClassificationErrors.Locked);
        }

        Result writable = await PlatformDocumentSupport.EnsureWritableAsync(db, entry.PfaRegistrationId, entry.AccountingPeriod, cancellationToken);
        if (writable.IsFailure)
        {
            return Result.Failure<ClassificationResultDto>(writable.Error.Code == "Accounting.PeriodClosed" ? ClassificationErrors.Locked : writable.Error);
        }

        if (!BankClassifications.Fits(command.Classification, entry.Amount))
        {
            return Result.Failure<ClassificationResultDto>(ClassificationErrors.WrongDirection);
        }

        BankTransaction transaction = await db.BankTransactions.AsNoTracking().SingleAsync(t => t.Id == transactionId, cancellationToken);
        LedgerRules rules = await LedgerSupport.RulesAsync(db, entry.PfaRegistrationId, cancellationToken);
        Classify(entry, command.Classification, rules, null);

        int classified = 1;
        CounterpartyClassificationRule? rule = null;
        if (command.ApplyToSimilar)
        {
            string key = CounterpartyRules.NameKey(transaction.CounterpartyName, transaction.RemittanceInfo);
            string? iban = CounterpartyRules.NormalizeIban(transaction.CounterpartyIban);
            if (key.Length < 3 && iban is null)
            {
                return Result.Failure<ClassificationResultDto>(ClassificationErrors.NoCounterparty);
            }

            rule = new CounterpartyClassificationRule
            {
                Id = Guid.NewGuid(),
                PfaRegistrationId = entry.PfaRegistrationId,
                Incoming = entry.Amount > 0,
                NameKey = key,
                Iban = iban,
                Classification = command.Classification,
                CreatedByUserId = userContext.UserId,
                CreatedAtUtc = DateTime.UtcNow,
            };
            db.CounterpartyClassificationRules.Add(rule);
            AccountingAudit.Record(db, entry.PfaRegistrationId, nameof(CounterpartyClassificationRule), rule.Id, "CREATE", null,
                new { rule.Incoming, rule.NameKey, rule.Iban, rule.Classification }, null, userContext.UserId);
            classified += await ApplyToOpenAsync(entry, rule, rules, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        return new ClassificationResultDto(classified, rule?.Id);
    }

    /// <summary>Tranzacțiile similare încă nerezolvate din lunile deschise primesc aceeași clasificare.</summary>
    private async Task<int> ApplyToOpenAsync(LedgerEntry chosen, CounterpartyClassificationRule rule, LedgerRules rules, CancellationToken cancellationToken)
    {
        List<string> closed = await db.PfaAccountingPeriods
            .Where(p => p.PfaRegistrationId == chosen.PfaRegistrationId && p.Status == AccountingPeriodStatus.Closed)
            .Select(p => p.Period)
            .ToListAsync(cancellationToken);
        List<LedgerEntry> open = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == chosen.PfaRegistrationId && e.Id != chosen.Id &&
                        e.Source == LedgerSource.Bank && e.BankTransactionId != null && e.StornoOfEntryId == null &&
                        !e.ClosedPeriodFlag && e.Status != LedgerEntryStatus.Locked && !closed.Contains(e.AccountingPeriod) &&
                        e.SourceDocumentId == null && e.EFacturaMessageId == null &&
                        (e.ReconciliationStatus == ReconciliationStatus.NeedsReview || e.ReconciliationStatus == ReconciliationStatus.Unmatched))
            .ToListAsync(cancellationToken);
        Dictionary<Guid, BankTransaction> transactions = await RegisterExceptionData.TransactionsAsync(db, open, cancellationToken);

        int count = 0;
        foreach (LedgerEntry entry in open)
        {
            if (transactions.TryGetValue(entry.BankTransactionId!.Value, out BankTransaction? transaction) &&
                BankClassifications.Match([rule], entry.Amount, transaction.CounterpartyName, transaction.CounterpartyIban, transaction.RemittanceInfo) is not null)
            {
                Classify(entry, rule.Classification, rules, rule.Id);
                count++;
            }
        }

        return count;
    }

    private void Classify(LedgerEntry entry, BankClassification classification, LedgerRules rules, Guid? ruleId)
    {
        var before = new { entry.TransactionType, entry.Category, entry.ReconciliationStatus, entry.ProposedClassification };
        BankClassifications.Apply(entry, classification, rules, verified: true);
        AccountingAudit.Record(db, entry.PfaRegistrationId, nameof(LedgerEntry), entry.Id, "CLASSIFY", before,
            new { entry.TransactionType, entry.Category, entry.ReconciliationStatus, classification, ruleId }, null, userContext.UserId);
    }
}

/// <summary>
/// <c>POST /accounting/ledger-entries/{id}/invoice</c> — răspunsul la „Care factură a fost plătită?”: plata
/// se leagă de factura aleasă (tranșă dacă e mai mică decât restul), apoi potrivirile se reiau.
/// </summary>
public sealed record LinkPaymentToInvoiceCommand(Guid LedgerEntryId, Guid EFacturaMessageId) : ICommand<LedgerEntryDto>;

internal sealed class LinkPaymentToInvoiceCommandHandler(IApplicationDbContext db, IUserContext userContext, ILedgerRefresh? refresh = null)
    : ICommandHandler<LinkPaymentToInvoiceCommand, LedgerEntryDto>
{
    public async Task<Result<LedgerEntryDto>> Handle(LinkPaymentToInvoiceCommand command, CancellationToken cancellationToken)
    {
        LedgerEntry? entry = await db.LedgerEntries.SingleOrDefaultAsync(e => e.Id == command.LedgerEntryId, cancellationToken);
        if (entry is null)
        {
            return Result.Failure<LedgerEntryDto>(ClassificationErrors.NotFound);
        }

        if (entry.Status == LedgerEntryStatus.Locked || entry.ClosedPeriodFlag)
        {
            return Result.Failure<LedgerEntryDto>(ClassificationErrors.Locked);
        }

        Result writable = await PlatformDocumentSupport.EnsureWritableAsync(db, entry.PfaRegistrationId, entry.AccountingPeriod, cancellationToken);
        if (writable.IsFailure)
        {
            return Result.Failure<LedgerEntryDto>(writable.Error.Code == "Accounting.PeriodClosed" ? ClassificationErrors.Locked : writable.Error);
        }

        if (!InvoiceMatching.IsOpenPayment(entry))
        {
            return Result.Failure<LedgerEntryDto>(InvoiceLinkErrors.NotOpenPayment);
        }

        EFacturaMessage? invoice = (await InvoiceMatching.OpenInvoicesAsync(db, entry.PfaRegistrationId, cancellationToken))
            .SingleOrDefault(i => i.Id == command.EFacturaMessageId);
        if (invoice is null)
        {
            return Result.Failure<LedgerEntryDto>(InvoiceLinkErrors.InvoiceNotOpen);
        }

        decimal due = invoice.TotalAmount!.Value - invoice.PaidAmount;
        decimal paid = Math.Abs(entry.Amount);
        if (paid > due)
        {
            return Result.Failure<LedgerEntryDto>(InvoiceLinkErrors.MoreThanDue);
        }

        var before = new { entry.EFacturaMessageId, entry.ReconciliationStatus, entry.Description };
        InvoiceMatching.Link(invoice, entry, paid < due);
        LedgerRules rules = await LedgerSupport.RulesAsync(db, entry.PfaRegistrationId, cancellationToken);
        await InvoiceCategories.ApplyToAsync(db, [entry], rules, cancellationToken);
        DeductibilityService.Resolve(entry, rules);
        AccountingAudit.Record(db, entry.PfaRegistrationId, nameof(LedgerEntry), entry.Id, "LINK_INVOICE", before,
            new { entry.EFacturaMessageId, entry.ReconciliationStatus, entry.Description }, "Factura aleasă de admin.", userContext.UserId);
        await db.SaveChangesAsync(cancellationToken);
        refresh?.Request(entry.PfaRegistrationId);
        return await LedgerSupport.DtoAsync(db, entry.Id, cancellationToken);
    }
}

internal static class InvoiceLinkErrors
{
    public static readonly Error NotOpenPayment = Error.Problem("Accounting.InvoiceLinkNotPayment", "Se leagă de o factură doar o plată din bancă încă fără document.");

    public static readonly Error InvoiceNotOpen = Error.Problem("Accounting.InvoiceLinkNotOpen", "Factura nu e o factură primită cu rest de plată.");

    public static readonly Error MoreThanDue = Error.Problem("Accounting.InvoiceLinkMoreThanDue", "Plata e mai mare decât restul de plată al facturii.");
}

/// <summary>
/// <c>POST /accounting/ledger-entries/{id}/document</c> — răspunsul la „Bon de ales”: bonul ales devine
/// justificativul plății din bancă, iar plata „numerar / card neconectat” a bonului se anulează.
/// </summary>
public sealed record LinkPaymentToDocumentCommand(Guid LedgerEntryId, Guid DocumentEntryId) : ICommand<LedgerEntryDto>;

internal sealed class LinkPaymentToDocumentCommandHandler(
    IApplicationDbContext db, IUserContext userContext, Microsoft.Extensions.Options.IOptions<AccountingOptions>? options = null, ILedgerRefresh? refresh = null)
    : ICommandHandler<LinkPaymentToDocumentCommand, LedgerEntryDto>
{
    private static readonly Error NotAMatch = Error.Problem(
        "Accounting.DocumentLinkNotAMatch", "Bonul nu se potrivește cu plata: altă sumă, altă perioadă, alt comerciant sau pe bon scrie NUMERAR.");

    public async Task<Result<LedgerEntryDto>> Handle(LinkPaymentToDocumentCommand command, CancellationToken cancellationToken)
    {
        LedgerEntry? entry = await db.LedgerEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == command.LedgerEntryId, cancellationToken);
        if (entry is null)
        {
            return Result.Failure<LedgerEntryDto>(ClassificationErrors.NotFound);
        }

        if (entry.Status == LedgerEntryStatus.Locked || entry.ClosedPeriodFlag)
        {
            return Result.Failure<LedgerEntryDto>(ClassificationErrors.Locked);
        }

        Result writable = await PlatformDocumentSupport.EnsureWritableAsync(db, entry.PfaRegistrationId, entry.AccountingPeriod, cancellationToken);
        if (writable.IsFailure)
        {
            return Result.Failure<LedgerEntryDto>(writable.Error.Code == "Accounting.PeriodClosed" ? ClassificationErrors.Locked : writable.Error);
        }

        bool linked = await DocumentPayments.LinkChosenAsync(
            db, entry.PfaRegistrationId, entry.Id, command.DocumentEntryId, await LedgerSupport.RulesAsync(db, entry.PfaRegistrationId, cancellationToken),
            (options?.Value ?? new AccountingOptions()).ExpenseMatchDays, userContext.UserId, cancellationToken);
        if (!linked)
        {
            return Result.Failure<LedgerEntryDto>(NotAMatch);
        }

        await db.SaveChangesAsync(cancellationToken);
        refresh?.Request(entry.PfaRegistrationId);
        return await LedgerSupport.DtoAsync(db, entry.Id, cancellationToken);
    }
}
