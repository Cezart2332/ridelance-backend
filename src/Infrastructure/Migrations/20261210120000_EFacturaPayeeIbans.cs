using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Conturile furnizorului din factura e-Factura (<c>PaymentMeans/PayeeFinancialAccount</c>): după ele se
/// leagă plata din bancă de factură. Facturile vechi se recitesc din arhivă (versiunea citirii crește).
/// </summary>
public partial class EFacturaPayeeIbans : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "payee_ibans",
            schema: "public",
            table: "efactura_messages",
            type: "character varying(160)",
            maxLength: 160,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "payee_ibans",
            schema: "public",
            table: "efactura_messages");
    }
}
