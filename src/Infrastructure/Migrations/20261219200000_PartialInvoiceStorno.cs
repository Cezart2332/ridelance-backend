using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Stornarea parțială: o factură poate avea mai multe stornări, deci indexul pe factura stornată nu mai e
/// unic. Suma stornată nu trece de valoarea facturii; o verifică emiterea.
/// </summary>
public partial class PartialInvoiceStorno : Migration
{
    private const string Schema = "public";
    private const string Table = "issued_invoices";
    private const string Index = "ix_issued_invoices_storno_of_invoice_id";
    private const string Column = "storno_of_invoice_id";
    private const string Filter = "storno_of_invoice_id IS NOT NULL";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: Index, schema: Schema, table: Table);
        migrationBuilder.CreateIndex(name: Index, schema: Schema, table: Table, column: Column, filter: Filter);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: Index, schema: Schema, table: Table);
        migrationBuilder.CreateIndex(name: Index, schema: Schema, table: Table, column: Column, unique: true, filter: Filter);
    }
}
