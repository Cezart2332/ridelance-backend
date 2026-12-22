using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Regulile de categorie se potriveau și în interiorul altor cuvinte: „AUTO” în „Persoana Fizica Autorizata”
/// (plata la A.R.R. devenea „Service auto”), „MOL” în „Moldova”, „DIGI” în „digital”. Se schimbă doar
/// regulile rămase cum au fost livrate.
/// </summary>
public partial class WholeWordCategoryPatterns : Migration
{
    public static readonly (string Category, string Before, string After)[] Patterns =
    [
        ("CAR_SERVICE", "SERVICE|AUTO", @"SERVICE|AUTO(?!RI|MAT|NOM|STR|GAR)"),
        ("FUEL", "OMV|PETROM|ROMPETROL|MOL|LUKOIL|SOCAR", @"OMV|PETROM|ROMPETROL|\bMOL\b|LUKOIL|SOCAR"),
        ("PHONE", "ORANGE|VODAFONE|DIGI", @"ORANGE|VODAFONE|\bDIGI\b"),
    ];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach ((string category, string before, string after) in Patterns)
        {
            migrationBuilder.Sql(Update(category, before, after));
        }
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach ((string category, string before, string after) in Patterns)
        {
            migrationBuilder.Sql(Update(category, after, before));
        }
    }

    private static string Update(string category, string from, string to) =>
        $"UPDATE public.expense_category_rules SET counterparty_pattern = '{to}' WHERE category = '{category}' AND counterparty_pattern = '{from}';";
}
