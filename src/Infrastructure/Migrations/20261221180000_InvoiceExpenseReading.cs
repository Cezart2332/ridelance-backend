using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>Ce a citit AI-ul de pe factura primită: ce s-a cumpărat, de la cine și în ce categorie intră.</summary>
public partial class InvoiceExpenseReading : Migration
{
    private const string Schema = "public";
    private const string Table = "efactura_messages";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "expense_summary", schema: Schema, table: Table, type: "character varying(300)", maxLength: 300, nullable: true);
        migrationBuilder.AddColumn<string>(name: "supplier_activity", schema: Schema, table: Table, type: "character varying(120)", maxLength: 120, nullable: true);
        migrationBuilder.AddColumn<string>(name: "expense_category", schema: Schema, table: Table, type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<double>(name: "expense_confidence", schema: Schema, table: Table, type: "double precision", nullable: true);
        migrationBuilder.AddColumn<DateTime>(name: "expense_read_at_utc", schema: Schema, table: Table, type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<int>(name: "expense_read_attempts", schema: Schema, table: Table, type: "integer", nullable: false, defaultValue: 0);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (string column in new[] { "expense_summary", "supplier_activity", "expense_category", "expense_confidence", "expense_read_at_utc", "expense_read_attempts" })
        {
            migrationBuilder.DropColumn(name: column, schema: Schema, table: Table);
        }
    }
}
