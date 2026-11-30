using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations
{
    /// <summary>
    /// Programul care a generat factura (Oblio, Fonoa), platforma cursei și alegerea omului „e cursă”.
    /// Arhivele deja descărcate se recitesc la primul pas al jobului e-Factura, fără ANAF.
    ///
    /// Scrisă de mână, ca toate migrațiile din proiect.
    /// </summary>
    public partial class AddEFacturaOrigin : Migration
    {
        private const string Schema = "public";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "origin", schema: Schema, table: "efactura_messages", type: "character varying(48)", maxLength: 48, nullable: false, defaultValue: "Unknown");
            migrationBuilder.AddColumn<string>(
                name: "ride_platform", schema: Schema, table: "efactura_messages", type: "character varying(48)", maxLength: 48, nullable: true);
            migrationBuilder.AddColumn<bool>(
                name: "ride_override", schema: Schema, table: "efactura_messages", type: "boolean", nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "origin", schema: Schema, table: "efactura_messages");
            migrationBuilder.DropColumn(name: "ride_platform", schema: Schema, table: "efactura_messages");
            migrationBuilder.DropColumn(name: "ride_override", schema: Schema, table: "efactura_messages");
        }
    }
}
