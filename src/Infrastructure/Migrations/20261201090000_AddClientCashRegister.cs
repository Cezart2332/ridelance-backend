using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// „Casă de marcat” în locul FiscalLink: rapoartele Z le declară PFA-ul, iar luna se închide cu
/// numerarul din raportul MF. Tabelul <c>fiscal_link_clients</c> rămâne în bază, nefolosit.
/// </summary>
public partial class AddClientCashRegister : Migration
{
    private const string Schema = "public";
    private const string ZIndex = "ix_z_reports_pfa_registration_id_register_serial_z_number_date";
    private static readonly string[] ZKey = ["pfa_registration_id", "register_serial", "z_number", "date"];
    private static readonly string[] MonthKey = ["pfa_registration_id", "period"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(name: "client_enabled_at_utc", schema: Schema, table: "cash_register_states", type: "timestamp with time zone", nullable: true);

        migrationBuilder.AddColumn<Guid>(name: "declared_by_user_id", schema: Schema, table: "z_reports", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<DateTime>(name: "voided_at_utc", schema: Schema, table: "z_reports", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<DateTime>(name: "updated_at_utc", schema: Schema, table: "z_reports", type: "timestamp with time zone", nullable: true);
        migrationBuilder.CreateIndex(name: "ix_z_reports_declared_by_user_id", schema: Schema, table: "z_reports", column: "declared_by_user_id");
        migrationBuilder.AddForeignKey(
            name: "fk_z_reports_users_declared_by_user_id",
            schema: Schema,
            table: "z_reports",
            column: "declared_by_user_id",
            principalSchema: Schema,
            principalTable: "users",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        // Un raport șters de PFA poate fi declarat din nou, cu același număr.
        migrationBuilder.DropIndex(name: ZIndex, schema: Schema, table: "z_reports");
        migrationBuilder.CreateIndex(name: ZIndex, schema: Schema, table: "z_reports", columns: ZKey, unique: true, filter: "voided_at_utc IS NULL")
            .Annotation("Npgsql:NullsDistinct", false);

        migrationBuilder.CreateTable(
            name: "cash_register_months",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                pfa_registration_id = table.Column<Guid>(type: "uuid", nullable: false),
                period = table.Column<string>(type: "character varying(7)", maxLength: 7, nullable: false),
                cash = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                confirmed = table.Column<bool>(type: "boolean", nullable: false),
                created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_cash_register_months", x => x.id);
                table.ForeignKey(
                    name: "fk_cash_register_months_pfa_registrations_pfa_registration_id",
                    column: x => x.pfa_registration_id,
                    principalSchema: Schema,
                    principalTable: "pfa_registrations",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(name: "ix_cash_register_months_pfa_registration_id_period", schema: Schema, table: "cash_register_months", columns: MonthKey, unique: true);

        migrationBuilder.CreateTable(
            name: "cash_register_month_documents",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                cash_register_month_id = table.Column<Guid>(type: "uuid", nullable: false),
                document_id = table.Column<Guid>(type: "uuid", nullable: false),
                created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_cash_register_month_documents", x => x.id);
                table.ForeignKey(
                    name: "fk_cash_register_month_documents_months",
                    column: x => x.cash_register_month_id,
                    principalSchema: Schema,
                    principalTable: "cash_register_months",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_cash_register_month_documents_documents_document_id",
                    column: x => x.document_id,
                    principalSchema: Schema,
                    principalTable: "documents",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(name: "ix_cash_register_month_documents_cash_register_month_id", schema: Schema, table: "cash_register_month_documents", column: "cash_register_month_id");
        migrationBuilder.CreateIndex(name: "ix_cash_register_month_documents_document_id", schema: Schema, table: "cash_register_month_documents", column: "document_id");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "cash_register_month_documents", schema: Schema);
        migrationBuilder.DropTable(name: "cash_register_months", schema: Schema);
        migrationBuilder.DropIndex(name: ZIndex, schema: Schema, table: "z_reports");
        migrationBuilder.CreateIndex(name: ZIndex, schema: Schema, table: "z_reports", columns: ZKey, unique: true)
            .Annotation("Npgsql:NullsDistinct", false);
        migrationBuilder.DropForeignKey(name: "fk_z_reports_users_declared_by_user_id", schema: Schema, table: "z_reports");
        migrationBuilder.DropIndex(name: "ix_z_reports_declared_by_user_id", schema: Schema, table: "z_reports");
        migrationBuilder.DropColumn(name: "declared_by_user_id", schema: Schema, table: "z_reports");
        migrationBuilder.DropColumn(name: "voided_at_utc", schema: Schema, table: "z_reports");
        migrationBuilder.DropColumn(name: "updated_at_utc", schema: Schema, table: "z_reports");
        migrationBuilder.DropColumn(name: "client_enabled_at_utc", schema: Schema, table: "cash_register_states");
    }
}
