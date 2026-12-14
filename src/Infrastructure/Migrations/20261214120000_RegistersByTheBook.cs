using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
#pragma warning disable CA1814

namespace Infrastructure.Migrations;

/// <summary>
/// Registre ca la carte: taxele și tarifele plătite instituțiilor (A.R.R., R.A.R., primărie, ONRC) sunt
/// cheltuieli ale activității, nu impozite; mâncarea de la fast-food plătită din contul PFA e personală.
/// </summary>
public partial class RegistersByTheBook : Migration
{
    private static readonly Guid TaxesAndFees = new("b1c2d3e4-f5a6-4b7c-8d9e-0000000ca716");
    private static readonly Guid Personal = new("b1c2d3e4-f5a6-4b7c-8d9e-0000000ca708");

    private const string PersonalPattern = @"MCDONALD|\bKFC\b|BURGER|KEBAB|SHAORMA|STARBUCKS|\bPIZZA|GLOVO|\bTAZZ\b|FOODPANDA|WOLT";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.InsertData(
            schema: "public", table: "expense_category_rules",
            columnTypes: ["uuid", "character varying(64)", "character varying(128)", "boolean", "character varying(48)", "character varying(256)", "date", "date"],
            columns: ["id", "category", "label", "vehicle_related", "default_deductibility", "counterparty_pattern", "valid_from", "valid_to"],
            values: new object[,]
            {
                {
                    TaxesAndFees, "TAXES_FEES", "Taxe și tarife (A.R.R., R.A.R., primărie, ONRC)", false, "Percent100",
                    @"A\.?\s?R\.?\s?R\b|AGENTIA TERITORIALA|AUTORITATEA RUTIERA|REGISTRUL AUTO|\bR\.?A\.?R\b|PRIMARIA|DRPCIV|\bONRC\b|REGISTRUL COMERTULUI",
                    new DateOnly(2025, 1, 1), null
                },
            });

        migrationBuilder.Sql($"UPDATE public.expense_category_rules SET counterparty_pattern = '{PersonalPattern}' WHERE id = '{Personal}';");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DeleteData(schema: "public", table: "expense_category_rules", keyColumn: "id", keyColumnType: "uuid", keyValue: TaxesAndFees);
        migrationBuilder.Sql($"UPDATE public.expense_category_rules SET counterparty_pattern = NULL WHERE id = '{Personal}';");
    }
}
