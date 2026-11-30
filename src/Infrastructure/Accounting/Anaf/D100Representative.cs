using System.Xml.Serialization;

namespace Anaf.D100.V2;

/// <summary>
/// Secțiunea C a D100, „Date de identificare împuternicit” (structura D100, poz. 11b–11h). Lipsește din
/// XSD-ul publicat (24.02.2022), dar validatorul ANAF o cere așa din 2024; vezi
/// <see cref="Infrastructure.Accounting.Anaf.AnafSchemaCorrections"/>.
/// </summary>
public partial class Declaratie100Type
{
    [XmlAttribute("cifR")]
    public string? CifR { get; set; }

    [XmlAttribute("denR")]
    public string? DenR { get; set; }

    [XmlAttribute("adrR")]
    public string? AdrR { get; set; }

    [XmlAttribute("telR")]
    public string? TelR { get; set; }

    [XmlAttribute("emailR")]
    public string? EmailR { get; set; }
}
