using System.Xml;
using System.Xml.Linq;
using Application.Abstractions;
using Application.Abstractions.Anaf;
using Application.Abstractions.Data;
using Application.Accounting.Anaf;
using Application.Notifications;
using Domain.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Payments.Invoicing;

/// <summary>
/// Duce facturile RIDElance mai departe: emailul către client și SPV-ul firmei, prin conexiunea ANAF
/// a aplicației.
/// </summary>
/// <remarks>
/// O factură ajunsă în SPV nu se mai retrage. De aceea starea „se trimite” se salvează înainte de
/// cerere, iar un răspuns pierdut nu se reia singur (<see cref="InvoiceSpvStatus.Uncertain"/>).
/// </remarks>
internal sealed class RidelanceInvoiceDispatcher(
    IApplicationDbContext db,
    AnafEFacturaService anaf,
    IAnafInvoiceClient invoices,
    IAnafEFacturaClient downloads,
    IRidelanceInvoicePdf pdf,
    RidelanceInvoiceIssuer issuer,
    IEmailService email,
    IMjmlRenderer mjml,
    IConfiguration configuration,
    IOptions<RidelanceInvoiceOptions> options,
    ILogger<RidelanceInvoiceDispatcher> logger)
{
    private const int BatchSize = 25;
    private const int MaxEmailAttempts = 5;

    /// <summary>După atât, o cerere fără răspuns e pierdută (de ex. serverul s-a oprit la mijloc).</summary>
    private static readonly TimeSpan SendingTimeout = TimeSpan.FromMinutes(10);

    private RidelanceInvoiceOptions Settings => options.Value;

    public async Task SendEmailsAsync(CancellationToken cancellationToken)
    {
        List<IssuedInvoice> pending = await db.IssuedInvoices
            .Where(i => i.Provider == InvoiceProvider.Ridelance && i.EmailedAtUtc == null && i.EmailAttempts < MaxEmailAttempts &&
                        i.ClientEmail != null && i.ClientEmail != "")
            .OrderBy(i => i.CreatedAtUtc)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (IssuedInvoice invoice in pending)
        {
            // Încercarea se numără înainte: o eroare la mijloc nu trimite la nesfârșit.
            invoice.EmailAttempts++;
            await db.SaveChangesAsync(cancellationToken);
            try
            {
                Result sent = await SendEmailAsync(invoice, cancellationToken);
                if (sent.IsFailure)
                {
                    logger.LogWarning("Factura {Series} {Number}: emailul a eșuat: {Error}", invoice.SeriesName, invoice.Number, sent.Error.Description);
                    continue;
                }

                invoice.EmailedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Factura {Series} {Number}: emailul a eșuat", invoice.SeriesName, invoice.Number);
            }
        }
    }

    /// <summary>Un pas spre SPV: adresele lipsă, ce e în curs la ANAF și, dacă e pornit, ce e de trimis.</summary>
    public async Task RunSpvAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        await MarkLostAsync(nowUtc, cancellationToken);
        await FillAddressesAsync(nowUtc, cancellationToken);

        bool automatic = Settings.SendToSpv;
        bool anythingToAsk = await db.IssuedInvoices.AnyAsync(
            i => i.Provider == InvoiceProvider.Ridelance &&
                 (i.SpvStatus == InvoiceSpvStatus.Processing ||
                  i.SpvStatus == InvoiceSpvStatus.Accepted && i.SpvArchive == null && i.SpvDownloadId != null ||
                  automatic && i.SpvStatus == InvoiceSpvStatus.Pending),
            cancellationToken);
        if (!anythingToAsk)
        {
            return;
        }

        Result<string> token = await anaf.AccessTokenAsync(cancellationToken);
        if (token.IsFailure)
        {
            logger.LogWarning("Facturi SPV: {Error}", token.Error.Description);
            return;
        }

        await CheckAsync(token.Value, nowUtc, cancellationToken);
        await ArchiveAsync(token.Value, nowUtc, cancellationToken);
        if (!automatic)
        {
            return;
        }

        List<IssuedInvoice> due = await db.IssuedInvoices
            .Where(i => i.Provider == InvoiceProvider.Ridelance && i.SpvStatus == InvoiceSpvStatus.Pending &&
                        (i.SpvNextAttemptAtUtc == null || i.SpvNextAttemptAtUtc <= nowUtc))
            .OrderBy(i => i.IssueDate).ThenBy(i => i.SequenceNumber)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (IssuedInvoice invoice in due)
        {
            await SendAsync(invoice, token.Value, nowUtc, cancellationToken);
        }
    }

    /// <summary>Trimiterea cerută de admin, și când trimiterea automată e oprită.</summary>
    public async Task<Result> SendNowAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        IssuedInvoice? invoice = await db.IssuedInvoices.SingleOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
        if (invoice is null)
        {
            return Result.Failure(RidelanceInvoiceErrors.NotFound);
        }

        if (invoice.Provider != InvoiceProvider.Ridelance)
        {
            return Result.Failure(RidelanceInvoiceErrors.NotOurs);
        }

        if (invoice.SpvStatus == InvoiceSpvStatus.NeedsData)
        {
            return Result.Failure(RidelanceInvoiceErrors.AddressIncomplete);
        }

        if (invoice.SpvStatus is not (InvoiceSpvStatus.Pending or InvoiceSpvStatus.Rejected or InvoiceSpvStatus.Uncertain))
        {
            return Result.Failure(RidelanceInvoiceErrors.Locked);
        }

        Result<string> token = await anaf.AccessTokenAsync(cancellationToken);
        return token.IsFailure
            ? Result.Failure(token.Error)
            : await SendAsync(invoice, token.Value, DateTime.UtcNow, cancellationToken);
    }

    /// <summary>Adminul a văzut factura în SPV: nu se mai trimite.</summary>
    public async Task<Result> ConfirmInSpvAsync(Guid invoiceId, CancellationToken cancellationToken)
    {
        IssuedInvoice? invoice = await db.IssuedInvoices.SingleOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
        if (invoice is null)
        {
            return Result.Failure(RidelanceInvoiceErrors.NotFound);
        }

        if (invoice.SpvStatus != InvoiceSpvStatus.Uncertain)
        {
            return Result.Failure(RidelanceInvoiceErrors.Locked);
        }

        invoice.SpvStatus = InvoiceSpvStatus.Accepted;
        invoice.SentToSpv = true;
        invoice.SpvError = null;
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    public async Task<Result> SetAddressAsync(Guid invoiceId, string? address, string? city, string? county, CancellationToken cancellationToken)
    {
        IssuedInvoice? invoice = await db.IssuedInvoices.SingleOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
        if (invoice is null)
        {
            return Result.Failure(RidelanceInvoiceErrors.NotFound);
        }

        if (invoice.Provider != InvoiceProvider.Ridelance)
        {
            return Result.Failure(RidelanceInvoiceErrors.NotOurs);
        }

        if (invoice.SpvStatus is not (InvoiceSpvStatus.NeedsData or InvoiceSpvStatus.Pending or InvoiceSpvStatus.Rejected))
        {
            return Result.Failure(RidelanceInvoiceErrors.Locked);
        }

        bool tooLong = address?.Length > 256 || city?.Length > 128 || county?.Length > 64;
        if (tooLong || InvoiceAddress.Create(address, city, county) is null)
        {
            return Result.Failure(RidelanceInvoiceErrors.AddressIncomplete);
        }

        invoice.ClientAddress = address?.Trim();
        invoice.ClientCity = city?.Trim();
        invoice.ClientCounty = county?.Trim();
        invoice.SpvStatus = InvoiceSpvStatus.Pending;
        invoice.SpvError = null;
        invoice.SpvNextAttemptAtUtc = null;
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    private async Task<Result> SendAsync(IssuedInvoice invoice, string token, DateTime nowUtc, CancellationToken cancellationToken)
    {
        IssuedInvoice? original = await OriginalAsync(invoice, cancellationToken);
        if (original is not null && original.SpvStatus != InvoiceSpvStatus.Accepted)
        {
            return Result.Failure(RidelanceInvoiceErrors.OriginalNotAccepted);
        }

        if (InvoiceAddress.Create(invoice.ClientAddress, invoice.ClientCity, invoice.ClientCounty) is null)
        {
            invoice.SpvStatus = InvoiceSpvStatus.NeedsData;
            await db.SaveChangesAsync(cancellationToken);
            return Result.Failure(RidelanceInvoiceErrors.AddressIncomplete);
        }

        string xml = InvoiceUbl.Build(Settings, invoice, original);
        invoice.SpvXml = xml;
        invoice.SpvStatus = InvoiceSpvStatus.Sending;
        invoice.SpvSentAtUtc = nowUtc;
        invoice.SpvAttempts++;
        invoice.SpvError = null;
        invoice.SpvUploadId = null;
        invoice.SpvDownloadId = null;
        invoice.SpvArchive = null;
        await db.SaveChangesAsync(cancellationToken);

        AnafUpload upload = await invoices.UploadAsync(token, Settings.Cui, xml, invoice.ClientCif is null, false, cancellationToken);
        invoice.SpvError = Cut(upload.Error);
        switch (upload.Outcome)
        {
            case AnafUploadOutcome.Received:
                invoice.SpvStatus = InvoiceSpvStatus.Processing;
                invoice.SpvUploadId = upload.UploadId;
                invoice.SpvNextAttemptAtUtc = nowUtc.AddMinutes(1);
                break;
            case AnafUploadOutcome.Refused:
                invoice.SpvStatus = InvoiceSpvStatus.Rejected;
                break;
            case AnafUploadOutcome.NotSent:
                invoice.SpvStatus = InvoiceSpvStatus.Pending;
                invoice.SpvNextAttemptAtUtc = nowUtc.AddMinutes(Math.Min(360, 5 * Math.Pow(2, Math.Min(invoice.SpvAttempts, 8))));
                break;
            default:
                invoice.SpvStatus = InvoiceSpvStatus.Uncertain;
                break;
        }

        // Cererea a plecat deja: rezultatul se salvează și dacă apelantul a renunțat între timp.
        await db.SaveChangesAsync(CancellationToken.None);
        return upload.Outcome == AnafUploadOutcome.Received
            ? Result.Success()
            : Result.Failure(Error.Problem("Invoice.SpvFailed", upload.Error ?? "ANAF nu a primit factura."));
    }

    private async Task MarkLostAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        DateTime limit = nowUtc - SendingTimeout;
        List<IssuedInvoice> lost = await db.IssuedInvoices
            .Where(i => i.SpvStatus == InvoiceSpvStatus.Sending && i.SpvSentAtUtc < limit)
            .ToListAsync(cancellationToken);
        foreach (IssuedInvoice invoice in lost)
        {
            invoice.SpvStatus = InvoiceSpvStatus.Uncertain;
            invoice.SpvError = "Trimiterea s-a întrerupt fără răspuns de la ANAF.";
        }

        if (lost.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task FillAddressesAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        List<IssuedInvoice> missing = await db.IssuedInvoices
            .Where(i => i.Provider == InvoiceProvider.Ridelance && i.SpvStatus == InvoiceSpvStatus.NeedsData && i.UserId != null &&
                        (i.SpvNextAttemptAtUtc == null || i.SpvNextAttemptAtUtc <= nowUtc))
            .OrderBy(i => i.CreatedAtUtc)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (IssuedInvoice invoice in missing)
        {
            // Negăsită, se mai caută peste o oră: registrul ANAF nu se întreabă la fiecare minut.
            bool filled = await issuer.FillAddressAsync(invoice, cancellationToken);
            invoice.SpvNextAttemptAtUtc = filled ? null : nowUtc.AddHours(1);
        }

        if (missing.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task CheckAsync(string token, DateTime nowUtc, CancellationToken cancellationToken)
    {
        List<IssuedInvoice> processing = await db.IssuedInvoices
            .Where(i => i.Provider == InvoiceProvider.Ridelance && i.SpvStatus == InvoiceSpvStatus.Processing && i.SpvUploadId != null &&
                        (i.SpvNextAttemptAtUtc == null || i.SpvNextAttemptAtUtc <= nowUtc))
            .OrderBy(i => i.SpvSentAtUtc)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (IssuedInvoice invoice in processing)
        {
            Result<AnafUploadStatus> status = await invoices.StatusAsync(token, invoice.SpvUploadId!, false, cancellationToken);
            if (status.IsFailure)
            {
                invoice.SpvError = Cut(status.Error.Description);
                invoice.SpvNextAttemptAtUtc = nowUtc.AddMinutes(10);
            }
            else
            {
                await ApplyStatusAsync(invoice, status.Value, token, nowUtc, cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ApplyStatusAsync(IssuedInvoice invoice, AnafUploadStatus status, string token, DateTime nowUtc, CancellationToken cancellationToken)
    {
        invoice.SpvDownloadId = status.DownloadId;
        invoice.SpvError = Cut(status.Error);
        switch (status.State)
        {
            case AnafUploadState.Accepted:
                invoice.SpvStatus = InvoiceSpvStatus.Accepted;
                invoice.SentToSpv = true;
                invoice.SpvNextAttemptAtUtc = null;
                break;
            case AnafUploadState.Rejected:
                invoice.SpvStatus = InvoiceSpvStatus.Rejected;
                invoice.SpvNextAttemptAtUtc = null;
                if (status.DownloadId is { } id && await DownloadAsync(token, id, cancellationToken) is { } archive)
                {
                    invoice.SpvError = Cut(ArchiveErrors(archive)) ?? invoice.SpvError;
                }

                invoice.SpvError ??= "ANAF a respins factura.";
                break;
            default:
                invoice.SpvNextAttemptAtUtc = nowUtc.AddMinutes(5);
                break;
        }
    }

    private async Task ArchiveAsync(string token, DateTime nowUtc, CancellationToken cancellationToken)
    {
        List<IssuedInvoice> accepted = await db.IssuedInvoices
            .Where(i => i.Provider == InvoiceProvider.Ridelance && i.SpvStatus == InvoiceSpvStatus.Accepted &&
                        i.SpvArchive == null && i.SpvDownloadId != null &&
                        (i.SpvNextAttemptAtUtc == null || i.SpvNextAttemptAtUtc <= nowUtc))
            .OrderBy(i => i.CreatedAtUtc)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        foreach (IssuedInvoice invoice in accepted)
        {
            invoice.SpvArchive = await DownloadAsync(token, invoice.SpvDownloadId!, cancellationToken);
            invoice.SpvNextAttemptAtUtc = invoice.SpvArchive is null ? nowUtc.AddHours(1) : null;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<byte[]?> DownloadAsync(string token, string id, CancellationToken cancellationToken)
    {
        try
        {
            Result<byte[]> archive = await downloads.DownloadAsync(token, id, cancellationToken);
            return archive.IsSuccess ? archive.Value : null;
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Arhiva e-Factura {Id} nu s-a putut descărca", id);
            return null;
        }
    }

    private async Task<IssuedInvoice?> OriginalAsync(IssuedInvoice invoice, CancellationToken cancellationToken) =>
        invoice.StornoOfInvoiceId is { } id
            ? await db.IssuedInvoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, cancellationToken)
            : null;

    private async Task<Result> SendEmailAsync(IssuedInvoice invoice, CancellationToken cancellationToken)
    {
        IssuedInvoice? original = await OriginalAsync(invoice, cancellationToken);
        string number = $"{invoice.SeriesName} {invoice.Number}";
        bool storno = invoice.Kind == InvoiceKind.Storno;
        string title = storno ? "Factură storno RIDElance" : "Factura ta RIDElance";
        string text = storno
            ? $"Ai atașată factura {number}, care stornează factura {original?.SeriesName} {original?.Number}."
            : $"Ai atașată factura {number} pentru {invoice.Description}.";
        Uri site = Uri.TryCreate(configuration["App:BaseUrl"], UriKind.Absolute, out Uri? parsed) ? parsed : new Uri("/", UriKind.Relative);
        string html = mjml.Render(EmailTemplates.Notice(title, invoice.ClientName, [text], null, "Deschide RIDElance", site));
        return await email.SendEmailWithAttachmentsAsync(
            invoice.ClientEmail!,
            $"{title} · {number}",
            html,
            [new EmailAttachmentContent($"Factura_{invoice.SeriesName}_{invoice.Number}.pdf", "application/pdf", pdf.Render(invoice, original))],
            false,
            cancellationToken);
    }

    /// <summary>Motivele din arhiva unei facturi respinse (<c>Error errorMessage=…</c>).</summary>
    internal static string? ArchiveErrors(byte[] zip)
    {
        if (EFacturaXml.MainXml(zip) is not { } xml)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(xml);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            List<string> errors = [.. XDocument.Load(reader).Descendants()
                .Where(e => e.Name.LocalName == "Error")
                .Select(e => (string?)e.Attribute("errorMessage"))
                .OfType<string>()];
            return errors.Count == 0 ? null : string.Join(" ", errors);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static string? Cut(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Length <= 2000 ? value : value[..2000];
    }
}
