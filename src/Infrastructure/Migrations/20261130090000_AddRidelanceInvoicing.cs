using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations
{
    /// <summary>
    /// Facturile RIDElance emise de noi: numărul în serie, adresa clientului, stornoul, drumul prin SPV
    /// și emailul. Cele de până acum rămân ale Oblio.
    ///
    /// Scrisă de mână, ca toate migrațiile din proiect.
    /// </summary>
    public partial class AddRidelanceInvoicing : Migration
    {
        private const string Schema = "public";
        private const string Table = "issued_invoices";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "provider", schema: Schema, table: Table, type: "character varying(16)", nullable: false, defaultValue: "Oblio");
            migrationBuilder.AddColumn<string>(name: "kind", schema: Schema, table: Table, type: "character varying(16)", nullable: false, defaultValue: "Invoice");
            migrationBuilder.AddColumn<Guid>(name: "storno_of_invoice_id", schema: Schema, table: Table, type: "uuid", nullable: true);
            migrationBuilder.AddColumn<string>(name: "client_reg_com", schema: Schema, table: Table, type: "character varying(64)", nullable: true);
            migrationBuilder.AddColumn<string>(name: "client_address", schema: Schema, table: Table, type: "character varying(256)", nullable: true);
            migrationBuilder.AddColumn<string>(name: "client_city", schema: Schema, table: Table, type: "character varying(128)", nullable: true);
            migrationBuilder.AddColumn<string>(name: "client_county", schema: Schema, table: Table, type: "character varying(64)", nullable: true);
            migrationBuilder.AddColumn<int>(name: "sequence_number", schema: Schema, table: Table, type: "integer", nullable: true);
            migrationBuilder.AddColumn<DateOnly>(name: "issue_date", schema: Schema, table: Table, type: "date", nullable: true);
            migrationBuilder.AddColumn<string>(name: "spv_status", schema: Schema, table: Table, type: "character varying(16)", nullable: false, defaultValue: "None");
            migrationBuilder.AddColumn<string>(name: "spv_upload_id", schema: Schema, table: Table, type: "character varying(64)", nullable: true);
            migrationBuilder.AddColumn<string>(name: "spv_download_id", schema: Schema, table: Table, type: "character varying(64)", nullable: true);
            migrationBuilder.AddColumn<string>(name: "spv_error", schema: Schema, table: Table, type: "character varying(2000)", nullable: true);
            migrationBuilder.AddColumn<int>(name: "spv_attempts", schema: Schema, table: Table, type: "integer", nullable: false, defaultValue: 0);
            migrationBuilder.AddColumn<DateTime>(name: "spv_next_attempt_at_utc", schema: Schema, table: Table, type: "timestamp with time zone", nullable: true);
            migrationBuilder.AddColumn<DateTime>(name: "spv_sent_at_utc", schema: Schema, table: Table, type: "timestamp with time zone", nullable: true);
            migrationBuilder.AddColumn<string>(name: "spv_xml", schema: Schema, table: Table, type: "text", nullable: true);
            migrationBuilder.AddColumn<byte[]>(name: "spv_archive", schema: Schema, table: Table, type: "bytea", nullable: true);
            migrationBuilder.AddColumn<DateTime>(name: "emailed_at_utc", schema: Schema, table: Table, type: "timestamp with time zone", nullable: true);
            migrationBuilder.AddColumn<int>(name: "email_attempts", schema: Schema, table: Table, type: "integer", nullable: false, defaultValue: 0);

            migrationBuilder.CreateIndex(name: "ix_issued_invoices_series_name_sequence_number", schema: Schema, table: Table, columns: ["series_name", "sequence_number"], unique: true, filter: "provider = 'Ridelance'");
            migrationBuilder.CreateIndex(name: "ix_issued_invoices_own_payment", schema: Schema, table: Table, column: "payment_record_id", unique: true, filter: "provider = 'Ridelance' AND payment_record_id IS NOT NULL");
            migrationBuilder.CreateIndex(name: "ix_issued_invoices_own_order", schema: Schema, table: Table, column: "service_order_id", unique: true, filter: "provider = 'Ridelance' AND service_order_id IS NOT NULL");
            migrationBuilder.CreateIndex(name: "ix_issued_invoices_storno_of_invoice_id", schema: Schema, table: Table, column: "storno_of_invoice_id", unique: true, filter: "storno_of_invoice_id IS NOT NULL");
            migrationBuilder.CreateIndex(name: "ix_issued_invoices_spv_status", schema: Schema, table: Table, column: "spv_status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(name: "ix_issued_invoices_series_name_sequence_number", schema: Schema, table: Table);
            migrationBuilder.DropIndex(name: "ix_issued_invoices_own_payment", schema: Schema, table: Table);
            migrationBuilder.DropIndex(name: "ix_issued_invoices_own_order", schema: Schema, table: Table);
            migrationBuilder.DropIndex(name: "ix_issued_invoices_storno_of_invoice_id", schema: Schema, table: Table);
            migrationBuilder.DropIndex(name: "ix_issued_invoices_spv_status", schema: Schema, table: Table);

            migrationBuilder.DropColumn(name: "provider", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "kind", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "storno_of_invoice_id", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "client_reg_com", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "client_address", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "client_city", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "client_county", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "sequence_number", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "issue_date", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_status", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_upload_id", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_download_id", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_error", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_attempts", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_next_attempt_at_utc", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_sent_at_utc", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_xml", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "spv_archive", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "emailed_at_utc", schema: Schema, table: Table);
            migrationBuilder.DropColumn(name: "email_attempts", schema: Schema, table: Table);
        }
    }
}
