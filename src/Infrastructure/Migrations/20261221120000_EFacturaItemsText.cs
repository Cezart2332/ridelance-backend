using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Articolele facturii primite, ca text: din ele se recunoaște categoria cheltuielii. Facturile de dinainte
/// se completează la recitirea arhivei păstrate (<c>parser_version</c>), fără ANAF.
/// </summary>
public partial class EFacturaItemsText : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(
            name: "items_text", schema: "public", table: "efactura_messages", type: "character varying(1000)", maxLength: 1000, nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "items_text", schema: "public", table: "efactura_messages");
}
