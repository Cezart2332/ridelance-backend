using System.Globalization;
using Application.Abstractions.Data;
using Application.Abstractions.Services;
using Domain.Companies;
using Domain.Documents;
using Domain.Payments;
using Domain.PfaRegistrations;
using Domain.PfaRegistrations.CompanyFormation;
using Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Payments.Invoicing;

/// <summary>
/// Emite facturile RIDElance: datele clientului la data plății, numărul următor din serie și starea
/// de plecare spre SPV. Nu trimite nimic; trimiterea o face <c>RidelanceInvoiceDispatcher</c>.
/// </summary>
/// <remarks>
/// Numărul e cel mai mare din serie plus unu, salvat în același rând cu factura: fără goluri.
/// Unicitatea o ține indexul din bază; la ciocnire apelantul reia, cu un context nou.
/// </remarks>
public sealed class RidelanceInvoiceIssuer(
    IApplicationDbContext db,
    ICompanyLookupService companies,
    IOptions<RidelanceInvoiceOptions> options)
{
    private static readonly TimeZoneInfo Bucharest = TimeZoneInfo.FindSystemTimeZoneById("Europe/Bucharest");

    /// <summary>Documentele din care se citește domiciliul, ca la precompletarea dosarului.</summary>
    private static readonly DocumentCategory[] IdentityCategories =
    [
        DocumentCategory.CarteIdentitate,
        DocumentCategory.Buletin,
        DocumentCategory.CeiReaderPdf,
    ];

    private RidelanceInvoiceOptions Settings => options.Value;

    public async Task<IssuedInvoice?> IssueForPaymentAsync(Guid paymentRecordId, CancellationToken cancellationToken)
    {
        PaymentRecord? record = await db.PaymentRecords.AsNoTracking().SingleOrDefaultAsync(p => p.Id == paymentRecordId, cancellationToken);
        if (record is null || record.Status != PaymentStatus.Succeeded || record.AmountBani <= 0)
        {
            return null;
        }

        if (await db.IssuedInvoices.AnyAsync(i => i.PaymentRecordId == paymentRecordId && i.Status == IssuedInvoiceStatus.Issued, cancellationToken))
        {
            return null;
        }

        InvoiceClient client = await ClientAsync(record.UserId, cancellationToken);
        IssuedInvoice invoice = await NewAsync(record.Description, record.AmountBani, cancellationToken);
        invoice.PaymentRecordId = record.Id;
        invoice.UserId = record.UserId;
        Apply(invoice, client);
        return await SaveAsync(invoice, cancellationToken);
    }

    public async Task<IssuedInvoice?> IssueForOrderAsync(Guid serviceOrderId, CancellationToken cancellationToken)
    {
        ServiceOrder? order = await db.ServiceOrders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == serviceOrderId, cancellationToken);
        if (order is null || order.Status != ServiceOrderStatus.Paid || order.AmountBani is not long amount || amount <= 0)
        {
            return null;
        }

        if (await db.IssuedInvoices.AnyAsync(i => i.ServiceOrderId == serviceOrderId && i.Status == IssuedInvoiceStatus.Issued, cancellationToken))
        {
            return null;
        }

        IssuedInvoice invoice = await NewAsync(order.ServiceTitle, amount, cancellationToken);
        invoice.ServiceOrderId = order.Id;
        invoice.UserId = order.UserId;
        Apply(invoice, new InvoiceClient(order.CustomerName, null, null, order.CustomerEmail, null, null, null));
        return await SaveAsync(invoice, cancellationToken);
    }

    /// <summary>
    /// Stornarea: o factură nouă, cu minus, care o numește pe cea veche. Fără sumă se stornează tot ce a
    /// rămas; cu sumă, doar atât, iar restul se poate storna mai târziu.
    /// </summary>
    public async Task<Result<IssuedInvoice>> StornoAsync(Guid invoiceId, long? amountBani, CancellationToken cancellationToken)
    {
        if (!Settings.Enabled)
        {
            return Result.Failure<IssuedInvoice>(RidelanceInvoiceErrors.NotConfigured);
        }

        IssuedInvoice? original = await db.IssuedInvoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == invoiceId, cancellationToken);
        if (original is null)
        {
            return Result.Failure<IssuedInvoice>(RidelanceInvoiceErrors.NotFound);
        }

        if (original.Provider != InvoiceProvider.Ridelance)
        {
            return Result.Failure<IssuedInvoice>(RidelanceInvoiceErrors.NotOurs);
        }

        if (original.Kind == InvoiceKind.Storno)
        {
            return Result.Failure<IssuedInvoice>(RidelanceInvoiceErrors.CannotStorno);
        }

        // Numărul se ia înaintea sumei deja stornate: două stornări deodată ori se ciocnesc pe număr și se
        // reiau, ori a doua o vede pe prima. Altfel ar putea trece împreună peste valoarea facturii.
        IssuedInvoice storno = await NewAsync(original.Description, 0, cancellationToken);
        long reversed = -(await db.IssuedInvoices.Where(i => i.StornoOfInvoiceId == invoiceId).SumAsync(i => (long?)i.AmountBani, cancellationToken) ?? 0);
        long remaining = original.AmountBani - reversed;
        if (remaining <= 0)
        {
            return Result.Failure<IssuedInvoice>(RidelanceInvoiceErrors.AlreadyStorno);
        }

        long amount = amountBani ?? remaining;
        if (amount <= 0 || amount > remaining)
        {
            return Result.Failure<IssuedInvoice>(RidelanceInvoiceErrors.StornoAmount(remaining));
        }

        storno.AmountBani = -amount;
        storno.Description = Cut($"{(amount < original.AmountBani ? "Storno parțial" : "Storno")} {original.SeriesName} {original.Number}: {original.Description}", 512)!;
        storno.Kind = InvoiceKind.Storno;
        storno.StornoOfInvoiceId = original.Id;
        storno.UserId = original.UserId;
        Apply(storno, new InvoiceClient(
            original.ClientName, original.ClientCif, original.ClientRegCom, original.ClientEmail,
            original.ClientAddress, original.ClientCity, original.ClientCounty));
        return await SaveAsync(storno, cancellationToken);
    }

    /// <summary>Completează adresa, dacă între timp o avem (dosarul s-a completat după plată).</summary>
    public async Task<bool> FillAddressAsync(IssuedInvoice invoice, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        if (invoice.UserId is not { } userId)
        {
            return false;
        }

        InvoiceClient client = await ClientAsync(userId, cancellationToken);
        if (InvoiceAddress.Create(client.Address, client.City, client.County) is null)
        {
            return false;
        }

        // Doar adresa: numele și CUI-ul sunt cele de pe factura deja emisă.
        invoice.ClientAddress = Cut(client.Address, 256);
        invoice.ClientCity = Cut(client.City, 128);
        invoice.ClientCounty = Cut(client.County, 64);
        return true;
    }

    /// <summary>O factură de exemplu, nesalvată: pentru previzualizare și verificarea XML-ului.</summary>
    public IssuedInvoice Sample() => new()
    {
        Id = Guid.NewGuid(),
        Provider = InvoiceProvider.Ridelance,
        SeriesName = Settings.Enabled ? Settings.Series : "TEST",
        Number = Format(0),
        IssueDate = Today(),
        ClientName = "CLIENT EXEMPLU PFA",
        ClientCif = "12345674",
        ClientRegCom = "F40/1234/2025",
        ClientEmail = "client@example.ro",
        ClientAddress = "Str. Exemplu nr. 1",
        ClientCity = "Sector 1",
        ClientCounty = "București",
        Description = "Abonament RIDElance PFAlone",
        AmountBani = 13_900,
        IsTest = true,
    };

    private async Task<IssuedInvoice> NewAsync(string description, long amountBani, CancellationToken cancellationToken)
    {
        string series = Settings.Series;
        int last = await db.IssuedInvoices
            .Where(i => i.Provider == InvoiceProvider.Ridelance && i.SeriesName == series)
            .MaxAsync(i => i.SequenceNumber, cancellationToken) ?? 0;
        int next = Math.Max(last + 1, Settings.FirstNumber);
        return new IssuedInvoice
        {
            Id = Guid.NewGuid(),
            Provider = InvoiceProvider.Ridelance,
            SeriesName = series,
            SequenceNumber = next,
            Number = Format(next),
            IssueDate = Today(),
            Description = Cut(description, 512) ?? "Servicii RIDElance",
            AmountBani = amountBani,
            Status = IssuedInvoiceStatus.Issued,
            CreatedAtUtc = DateTime.UtcNow,
        };
    }

    private async Task<IssuedInvoice> SaveAsync(IssuedInvoice invoice, CancellationToken cancellationToken)
    {
        db.IssuedInvoices.Add(invoice);
        await db.SaveChangesAsync(cancellationToken);
        return invoice;
    }

    /// <summary>Firma, dacă are CUI (PFA sau flotă); altfel persoana.</summary>
    private async Task<InvoiceClient> ClientAsync(Guid userId, CancellationToken cancellationToken)
    {
        User? user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user?.FleetOnboarding.Company is FleetCompany company)
        {
            return await WithRegistryAddressAsync(
                new InvoiceClient(company.Name, Digits(company.Cui), company.RegistrationNumber, user.Email, company.Address, company.City, company.County),
                cancellationToken);
        }

        PfaRegistration? pfa = await db.PfaRegistrations.AsNoTracking()
            .Where(p => p.UserId == userId)
            .OrderByDescending(p => p.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        string? cui = Digits(pfa?.Cui);
        string? legalName = cui is null ? null : pfa?.LegalName;
        string name = FirstOf(legalName, pfa?.FullName, user is null ? null : UserDisplayName.Of(user)) ?? "Client RIDElance";
        string? street = string.IsNullOrWhiteSpace(pfa?.Street) ? null : $"Str. {pfa.Street} nr. {pfa.Number}".Trim();
        InvoiceClient client = await WithRegistryAddressAsync(
            new InvoiceClient(name, cui, cui is null ? null : pfa?.RegistryNumber, user?.Email, street, pfa?.City, pfa?.County),
            cancellationToken);
        return await WithHomeAddressAsync(client, userId, pfa, cancellationToken);
    }

    /// <summary>
    /// Domiciliul din buletin, când nici dosarul PFA, nici registrul ANAF n-au dat o adresă: întâi cel
    /// din dosarul de înființare (poate fi corectat de om), apoi direct ce s-a citit din act.
    /// </summary>
    private async Task<InvoiceClient> WithHomeAddressAsync(InvoiceClient client, Guid userId, PfaRegistration? pfa, CancellationToken cancellationToken)
    {
        if (InvoiceAddress.Create(client.Address, client.City, client.County) is not null)
        {
            return client;
        }

        foreach (Adresa home in await HomeAddressesAsync(userId, pfa, cancellationToken))
        {
            (string? street, string? city, string? county) = HomeAddress.ForInvoice(home);
            if (InvoiceAddress.Create(street, city, county) is not null)
            {
                return client with { Address = street, City = city, County = county };
            }
        }

        return client;
    }

    private async Task<List<Adresa>> HomeAddressesAsync(Guid userId, PfaRegistration? pfa, CancellationToken cancellationToken)
    {
        var found = new List<Adresa>();
        if (pfa is not null)
        {
            CompanyFormationRequest? request = await db.CompanyFormationRequests.AsNoTracking()
                .FirstOrDefaultAsync(r => r.PfaRegistrationId == pfa.Id, cancellationToken);
            if (request?.Solicitant.Domiciliu is { HasStreetAddress: true } dossier)
            {
                found.Add(dossier);
            }
        }

        Guid? identityId = await db.Documents.AsNoTracking()
            .Where(d => d.UserId == userId
                && d.Status != DocumentStatus.Rejected
                && !d.AiIdentityMismatch
                && IdentityCategories.Contains(d.Category))
            .OrderByDescending(d => d.UploadedAtUtc)
            .Select(d => (Guid?)d.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (identityId is { } documentId)
        {
            List<ExtractedField> fields = await db.ExtractedFields.AsNoTracking()
                .Where(f => f.DocumentId == documentId && f.FieldKey.StartsWith("DOMICILIU_"))
                .ToListAsync(cancellationToken);
            found.Add(HomeAddress.FromFields(fields.Select(f => (f.FieldKey, f.ConfirmedValue ?? f.AiNormalizedValue))));
        }

        return found;
    }

    /// <summary>Adresa din registrul ANAF, când a noastră nu ajunge (de ex. fără sector în București).</summary>
    private async Task<InvoiceClient> WithRegistryAddressAsync(InvoiceClient client, CancellationToken cancellationToken)
    {
        if (client.Cif is null || InvoiceAddress.Create(client.Address, client.City, client.County) is not null)
        {
            return client;
        }

        CompanyLookupResult? found = await companies.FindByCuiAsync(client.Cif, cancellationToken);
        return found is null || InvoiceAddress.Create(found.Address, found.City, found.County) is null
            ? client
            : client with { Address = found.Address, City = found.City, County = found.County, RegCom = client.RegCom ?? found.RegistrationNumber };
    }

    private static void Apply(IssuedInvoice invoice, InvoiceClient client)
    {
        invoice.ClientName = Cut(client.Name, 256) ?? "Client RIDElance";
        invoice.ClientCif = client.Cif;
        invoice.ClientRegCom = Cut(client.RegCom, 64);
        invoice.ClientEmail = Cut(client.Email, 256);
        invoice.ClientAddress = Cut(client.Address, 256);
        invoice.ClientCity = Cut(client.City, 128);
        invoice.ClientCounty = Cut(client.County, 64);
        // Pleacă și fără adresă: ce lipsește se completează cu liniuță în XML.
        invoice.SpvStatus = InvoiceSpvStatus.Pending;
    }

    private static string? FirstOf(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string? Digits(string? value)
    {
        string digits = new((value ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        return digits.Length == 0 ? null : digits;
    }

    private static string? Cut(string? value, int length)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= length ? trimmed : trimmed[..length];
    }

    private static string Format(int number) => number.ToString("000000", CultureInfo.InvariantCulture);

    private static DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Bucharest));

    private sealed record InvoiceClient(string Name, string? Cif, string? RegCom, string? Email, string? Address, string? City, string? County);
}
