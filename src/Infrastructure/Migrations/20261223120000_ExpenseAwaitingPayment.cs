using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>Bonul plătit cu cardul așteaptă tranzacția: partea personală confirmată se păstrează până atunci.</summary>
public partial class ExpenseAwaitingPayment : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<decimal>(
            name: "personal_amount", schema: "public", table: "expense_documents", type: "numeric(18,2)", precision: 18, scale: 2, nullable: true);

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "personal_amount", schema: "public", table: "expense_documents");
}
