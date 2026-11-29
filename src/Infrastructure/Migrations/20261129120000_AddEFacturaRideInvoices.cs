using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations
{
    /// <summary>
    /// Facturile curselor (Fonoa → SPV) apar separat, în „Facturi curse”. Totalul se citea din „de
    /// plată”, care la cursele plătite în aplicație e 0; arhivele deja descărcate se recitesc la
    /// următoarea sincronizare (parser_version 0).
    ///
    /// Scrisă de mână, ca toate migrațiile din proiect.
    /// </summary>
    public partial class AddEFacturaRideInvoices : Migration
    {
        private const string Schema = "public";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "prepaid_amount", schema: Schema, table: "efactura_messages", type: "numeric(18,2)", nullable: true);
            migrationBuilder.AddColumn<bool>(
                name: "is_ride_invoice", schema: Schema, table: "efactura_messages", type: "boolean", nullable: false, defaultValue: false);
            migrationBuilder.AddColumn<int>(
                name: "parser_version", schema: Schema, table: "efactura_messages", type: "integer", nullable: false, defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "prepaid_amount", schema: Schema, table: "efactura_messages");
            migrationBuilder.DropColumn(name: "is_ride_invoice", schema: Schema, table: "efactura_messages");
            migrationBuilder.DropColumn(name: "parser_version", schema: Schema, table: "efactura_messages");
        }
    }
}
