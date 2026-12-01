using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// D100 vine din facturile de comision: o factură, un singur rând. Documentele refuzate de AI cu 400 se
/// citesc din nou singure, după deploy.
/// </summary>
public partial class D100FromCommissionInvoices : Migration
{
    private const string Index = "ix_non_resident_payments_invoice_unique";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: Index,
            schema: "public",
            table: "non_resident_payments",
            column: "commission_invoice_id",
            unique: true,
            filter: "ledger_entry_id IS NULL AND commission_invoice_id IS NOT NULL");
        migrationBuilder.Sql(
            "UPDATE public.platform_documents SET status = 'Extracting', extraction_error = NULL " +
            "WHERE status = 'ExtractionFailed' AND deleted_at_utc IS NULL AND extraction_error LIKE 'OpenRouter a răspuns cu status 400%';");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropIndex(name: Index, schema: "public", table: "non_resident_payments");
}
