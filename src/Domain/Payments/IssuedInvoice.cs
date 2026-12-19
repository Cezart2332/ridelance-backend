using SharedKernel;

namespace Domain.Payments;

/// <summary>
/// O factură RIDElance pentru o plată: abonament, serviciu sau comandă publică. Cele vechi au fost
/// emise în Oblio; cele noi le emitem noi, cu seria noastră, și le trimitem în SPV-ul firmei.
/// </summary>
public sealed class IssuedInvoice : Entity
{
    public Guid Id { get; set; }

    /// <summary>The internal payment this invoice was issued for (null for test invoices).</summary>
    public Guid? PaymentRecordId { get; set; }

    /// <summary>The public service order this invoice was issued for, if any.</summary>
    public Guid? ServiceOrderId { get; set; }

    public Guid? UserId { get; set; }

    public InvoiceProvider Provider { get; set; } = InvoiceProvider.Oblio;

    public InvoiceKind Kind { get; set; } = InvoiceKind.Invoice;

    /// <summary>Factura stornată, la un storno.</summary>
    public Guid? StornoOfInvoiceId { get; set; }

    public string ClientName { get; set; } = string.Empty;

    /// <summary>CUI-ul, fără „RO”. Gol: client persoană fizică.</summary>
    public string? ClientCif { get; set; }
    public string? ClientRegCom { get; set; }
    public string? ClientEmail { get; set; }
    public string? ClientAddress { get; set; }
    public string? ClientCity { get; set; }
    public string? ClientCounty { get; set; }

    public string Description { get; set; } = string.Empty;

    /// <summary>Amount in bani (RON minor units). Negativă la storno.</summary>
    public long AmountBani { get; set; }
    public string Currency { get; set; } = "RON";

    /// <summary>Seria, de ex. „RDL”.</summary>
    public string? SeriesName { get; set; }

    /// <summary>Numărul în serie, cum apare pe factură.</summary>
    public string? Number { get; set; }

    /// <summary>Numărul în serie, la facturile emise de noi: consecutiv, unic pe serie.</summary>
    public int? SequenceNumber { get; set; }

    /// <summary>Data facturii (ora României), la facturile emise de noi.</summary>
    public DateOnly? IssueDate { get; set; }

    /// <summary>Linkul public, la facturile Oblio.</summary>
    public string? Link { get; set; }

    public IssuedInvoiceStatus Status { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>True for invoices generated from the admin test section.</summary>
    public bool IsTest { get; set; }

    /// <summary>ANAF a acceptat factura.</summary>
    public bool SentToSpv { get; set; }

    public InvoiceSpvStatus SpvStatus { get; set; } = InvoiceSpvStatus.None;

    /// <summary>Indexul de încărcare de la ANAF.</summary>
    public string? SpvUploadId { get; set; }

    /// <summary>Id-ul de descărcare al răspunsului ANAF.</summary>
    public string? SpvDownloadId { get; set; }
    public string? SpvError { get; set; }
    public int SpvAttempts { get; set; }
    public DateTime? SpvNextAttemptAtUtc { get; set; }
    public DateTime? SpvSentAtUtc { get; set; }

    /// <summary>XML-ul trimis la ANAF, exact.</summary>
    public string? SpvXml { get; set; }

    /// <summary>Arhiva de la ANAF: factura și semnătura Ministerului Finanțelor.</summary>
    public byte[]? SpvArchive { get; set; }

    public DateTime? EmailedAtUtc { get; set; }
    public int EmailAttempts { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public enum IssuedInvoiceStatus
{
    Issued = 0,
    Failed = 1,
}

public enum InvoiceProvider
{
    Oblio = 0,
    Ridelance = 1,
}

public enum InvoiceKind
{
    Invoice = 0,
    Storno = 1,
}

/// <summary>Drumul unei facturi RIDElance prin SPV.</summary>
public enum InvoiceSpvStatus
{
    /// <summary>Nu trece prin noi (Oblio).</summary>
    None = 0,

    /// <summary>Oprită fără adresa clientului, pe vremea când o ceream. Jobul o trece la trimis.</summary>
    NeedsData = 1,

    /// <summary>Gata de trimis.</summary>
    Pending = 2,

    /// <summary>Cererea a plecat; răspunsul încă n-a venit.</summary>
    Sending = 3,

    /// <summary>ANAF a primit-o și o verifică.</summary>
    Processing = 4,

    Accepted = 5,

    Rejected = 6,

    /// <summary>
    /// Cererea a plecat, dar răspunsul s-a pierdut: poate e deja în SPV. Nu se retrimite singură,
    /// ca să nu ajungă de două ori; adminul verifică în SPV și decide.
    /// </summary>
    Uncertain = 7,
}
