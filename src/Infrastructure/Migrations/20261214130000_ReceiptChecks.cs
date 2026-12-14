using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Documentele de cheltuieli păstrează ce scrie pe bon despre plată (CARD / NUMERAR), amprenta fișierului
/// (același fișier încărcat de două ori) și ce n-a trecut validările după citire.
/// </summary>
public partial class ReceiptChecks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "payment_on_receipt", schema: "public", table: "expense_documents", type: "character varying(16)", maxLength: 16, nullable: true);
        migrationBuilder.AddColumn<string>(name: "content_sha256", schema: "public", table: "expense_documents", type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<string>(name: "issues_json", schema: "public", table: "expense_documents", type: "jsonb", nullable: false, defaultValue: "[]");
        migrationBuilder.CreateIndex(
            name: "ix_expense_documents_pfa_registration_id_content_sha256",
            schema: "public",
            table: "expense_documents",
            columns: ["pfa_registration_id", "content_sha256"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "ix_expense_documents_pfa_registration_id_content_sha256", schema: "public", table: "expense_documents");
        migrationBuilder.DropColumn(name: "payment_on_receipt", schema: "public", table: "expense_documents");
        migrationBuilder.DropColumn(name: "content_sha256", schema: "public", table: "expense_documents");
        migrationBuilder.DropColumn(name: "issues_json", schema: "public", table: "expense_documents");
    }
}
