using System.Globalization;
using Application.Payments.Invoicing;
using Domain.Payments;
using Microsoft.Extensions.Options;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Infrastructure.Invoicing;

/// <summary>Factura RIDElance ca PDF: furnizor, client, rândul și totalul, pe o pagină.</summary>
internal sealed class RidelanceInvoicePdf(IOptions<RidelanceInvoiceOptions> options) : IRidelanceInvoicePdf
{
    private const string Ink = "#1A1A2E";
    private const string Muted = "#64748B";
    private const string Line = "#E2E8F0";
    private const string Accent = "#45B8E2";
    private const string Soft = "#F4FAFD";

    private static readonly CultureInfo Ro = CultureInfo.GetCultureInfo("ro-RO");
    private static readonly Lazy<string> Logo = new(ReadLogo);

    public byte[] Render(IssuedInvoice invoice, IssuedInvoice? original = null)
    {
        RidelanceInvoiceOptions seller = options.Value;
        string date = Date(invoice.IssueDate);
        bool storno = invoice.Kind == InvoiceKind.Storno;
        string partial = original?.AmountBani > -invoice.AmountBani ? "parțial " : string.Empty;
        string total = Lei(invoice.AmountBani);

        return Document.Create(document => document.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(42);
            page.DefaultTextStyle(t => t.FontSize(9.5f).FontColor(Ink));

            page.Header().Column(header =>
            {
                header.Item().Row(row =>
                {
                    row.RelativeItem().Height(34).AlignLeft().Svg(Logo.Value).FitHeight();
                    row.RelativeItem().AlignRight().Column(c =>
                    {
                        c.Item().AlignRight().Text(storno ? "FACTURĂ STORNO" : "FACTURĂ").FontSize(20).Bold();
                        c.Item().AlignRight().Text(t =>
                        {
                            t.Span("Seria ").FontColor(Muted);
                            t.Span(invoice.SeriesName ?? string.Empty).SemiBold();
                            t.Span("  nr. ").FontColor(Muted);
                            t.Span(invoice.Number ?? string.Empty).SemiBold();
                        });
                    });
                });

                header.Item().PaddingTop(16).Row(row =>
                {
                    Meta(row.RelativeItem(), "Data emiterii", date);
                    Meta(row.RelativeItem(), "Data livrării", date);
                    Meta(row.RelativeItem(), "Moneda", invoice.Currency);
                    Meta(row.RelativeItem(), "Plată", storno ? "Card" : "Card · achitată");
                });
                header.Item().PaddingTop(14).LineHorizontal(1).LineColor(Line);
            });

            page.Content().PaddingTop(18).Column(content =>
            {
                content.Item().Row(row =>
                {
                    Party(row.RelativeItem(), "FURNIZOR", seller.CompanyName,
                    [
                        $"CUI {seller.Cui} · Reg. Com. {seller.RegCom}",
                        seller.Street,
                        $"{seller.City}, jud. {seller.County}, {seller.PostalCode}, România",
                        $"{seller.Email} · {seller.Website}",
                    ]);
                    row.ConstantItem(28);
                    Party(row.RelativeItem(), "CLIENT", invoice.ClientName, ClientLines(invoice));
                });

                content.Item().PaddingTop(26).Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.ConstantColumn(26);
                        c.RelativeColumn(5);
                        c.ConstantColumn(44);
                        c.ConstantColumn(40);
                        c.ConstantColumn(78);
                        c.ConstantColumn(84);
                    });

                    table.Header(h =>
                    {
                        Head(h.Cell(), "#", false);
                        Head(h.Cell(), "Produs / serviciu", false);
                        Head(h.Cell(), "U.M.", false);
                        Head(h.Cell(), "Cant.", true);
                        Head(h.Cell(), "Preț unitar", true);
                        Head(h.Cell(), "Valoare", true);
                    });

                    Cell(table).Text("1").FontColor(Muted);
                    Cell(table).Text(invoice.Description).SemiBold();
                    Cell(table).Text("buc");
                    Cell(table).AlignRight().Text(invoice.AmountBani < 0 ? "-1" : "1");
                    Cell(table).AlignRight().Text(Lei(Math.Abs(invoice.AmountBani)));
                    Cell(table).AlignRight().Text(total).SemiBold();
                });

                content.Item().PaddingTop(16).Row(row =>
                {
                    row.RelativeItem().PaddingRight(24).Column(c =>
                    {
                        c.Item().Text("Furnizorul nu este înregistrat în scopuri de TVA.").FontSize(8.5f).FontColor(Muted);
                        string note = storno && original is not null
                            ? $"Stornează {partial}factura {original.SeriesName} {original.Number} din {Date(original.IssueDate)}."
                            : "Plătită integral cu cardul, prin Stripe.";
                        c.Item().PaddingTop(3).Text(note).FontSize(8.5f).FontColor(Muted);
                    });
                    row.ConstantItem(210).Column(c =>
                    {
                        Total(c.Item(), "Subtotal", total, false);
                        Total(c.Item(), "TVA", "—", false);
                        c.Item().PaddingTop(6).Background(Soft).Padding(10).Row(r =>
                        {
                            r.RelativeItem().AlignMiddle().Text("Total").Bold();
                            r.AutoItem().Text(total).FontSize(14).Bold();
                        });
                        if (!storno)
                        {
                            Total(c.Item().PaddingTop(4), "Achitat", total, false);
                            Total(c.Item(), "Rest de plată", Lei(0), true);
                        }
                    });
                });
            });

            page.Footer().AlignRight().Text(t =>
            {
                t.DefaultTextStyle(s => s.FontSize(8).FontColor(Muted));
                t.Span("Pagina ");
                t.CurrentPageNumber();
                t.Span(" din ");
                t.TotalPages();
            });
        })).GeneratePdf();
    }

    private static List<string> ClientLines(IssuedInvoice invoice)
    {
        List<string> lines = [];
        if (!string.IsNullOrWhiteSpace(invoice.ClientCif))
        {
            lines.Add(string.IsNullOrWhiteSpace(invoice.ClientRegCom)
                ? $"CUI {invoice.ClientCif}"
                : $"CUI {invoice.ClientCif} · Reg. Com. {invoice.ClientRegCom}");
        }

        if (!string.IsNullOrWhiteSpace(invoice.ClientAddress))
        {
            lines.Add(invoice.ClientAddress);
        }

        string place = string.Join(", ", new[] { invoice.ClientCity, invoice.ClientCounty }.Where(v => !string.IsNullOrWhiteSpace(v)));
        if (place.Length > 0)
        {
            lines.Add(place);
        }

        if (!string.IsNullOrWhiteSpace(invoice.ClientEmail))
        {
            lines.Add(invoice.ClientEmail);
        }

        return lines;
    }

    private static string Date(DateOnly? date) => date?.ToString("dd.MM.yyyy", Ro) ?? string.Empty;

    private static string Lei(long bani) => (bani / 100m).ToString("N2", Ro) + " lei";

    private static void Meta(IContainer container, string label, string value) =>
        container.Column(c =>
        {
            c.Item().Text(label).FontSize(8).FontColor(Muted);
            c.Item().PaddingTop(2).Text(value).SemiBold();
        });

    private static void Party(IContainer container, string role, string name, IReadOnlyList<string> details) =>
        container.BorderLeft(2).BorderColor(Accent).PaddingLeft(10).Column(c =>
        {
            c.Item().Text(role).FontSize(7.5f).SemiBold().FontColor(Muted);
            c.Item().PaddingTop(4).Text(name).FontSize(11).Bold();
            foreach (string detail in details)
            {
                c.Item().PaddingTop(2).Text(detail).FontColor(Muted);
            }
        });

    private static void Head(IContainer cell, string label, bool right)
    {
        IContainer inner = cell.Background(Soft).PaddingVertical(7).PaddingHorizontal(6);
        (right ? inner.AlignRight() : inner).Text(label).FontSize(8.5f).SemiBold().FontColor(Muted);
    }

    private static IContainer Cell(TableDescriptor table) =>
        table.Cell().BorderBottom(1).BorderColor(Line).PaddingVertical(9).PaddingHorizontal(6);

    private static void Total(IContainer container, string label, string value, bool strong) =>
        container.PaddingVertical(3).PaddingHorizontal(10).Row(r =>
        {
            TextBlockDescriptor left = r.RelativeItem().Text(label).FontColor(Muted);
            TextBlockDescriptor right = r.AutoItem().Text(value);
            if (strong)
            {
                left.SemiBold();
                right.SemiBold();
            }
        });

    private static string ReadLogo()
    {
        using Stream stream = typeof(RidelanceInvoicePdf).Assembly.GetManifestResourceStream("Invoicing/logo.svg")
            ?? throw new InvalidOperationException("Lipsește logo-ul facturii.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
