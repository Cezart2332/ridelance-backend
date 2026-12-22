using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Protocolul (masa sau cadoul oferit unui partener de afaceri): categoria cu plafonul ei de 2% pe an și legătura
/// dintre nota justificativă și bonul pe care îl explică.
/// </summary>
public partial class ProtocolExpenses : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<System.Guid>(
            name: "annex_of_document_id", schema: "public", table: "deductible_expenses", type: "uuid", nullable: true);
        migrationBuilder.CreateIndex(
            name: "ix_deductible_expenses_annex_of_document_id", schema: "public", table: "deductible_expenses", column: "annex_of_document_id");
        migrationBuilder.AddForeignKey(
            name: "fk_deductible_expenses_documents_annex_of_document_id", schema: "public", table: "deductible_expenses", column: "annex_of_document_id",
            principalSchema: "public", principalTable: "documents", principalColumn: "id", onDelete: ReferentialAction.SetNull);
        migrationBuilder.Sql(
            """
            INSERT INTO public.expense_category_rules
                (id, category, label, vehicle_related, default_deductibility, counterparty_pattern, valid_from, valid_to, legal_basis, required_document)
            SELECT 'b1c2d3e4-f5a6-4b7c-8d9e-0000000ca717'::uuid, 'PROTOCOL', 'Protocol', false, 'AnnualLimit', NULL, DATE '2025-01-01', NULL,
                   'Cod fiscal art. 68 alin. (5) lit. b): cel mult 2% pe an din venitul brut minus celelalte cheltuieli deductibile',
                   'Bon sau factură pe PFA și notă justificativă'
            WHERE NOT EXISTS (SELECT 1 FROM public.expense_category_rules WHERE category = 'PROTOCOL');
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DELETE FROM public.expense_category_rules WHERE id = 'b1c2d3e4-f5a6-4b7c-8d9e-0000000ca717';");
        migrationBuilder.DropForeignKey(name: "fk_deductible_expenses_documents_annex_of_document_id", schema: "public", table: "deductible_expenses");
        migrationBuilder.DropIndex(name: "ix_deductible_expenses_annex_of_document_id", schema: "public", table: "deductible_expenses");
        migrationBuilder.DropColumn(name: "annex_of_document_id", schema: "public", table: "deductible_expenses");
    }
}
