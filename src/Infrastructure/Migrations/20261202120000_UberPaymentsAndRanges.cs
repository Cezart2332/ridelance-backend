using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Uber pe zile, nu pe lună: intervalul fiecărui raport (din numele fișierului, <c>20261130-20261201-…</c>)
/// și plățile pe comandă, cu ora și cursa lor. Importurile vechi rămân pe lună.
/// </summary>
public partial class UberPaymentsAndRanges : Migration
{
    private static readonly string[] UniqueTransactionColumns = ["pfa_registration_id", "transaction_uuid"];
    private static readonly string[] DateColumns = ["pfa_registration_id", "processed_at_utc"];
    private static readonly string[] TripColumns = ["pfa_registration_id", "trip_uuid"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateOnly>(
            name: "range_start",
            schema: "public",
            table: "uber_csv_imports",
            type: "date",
            nullable: true);

        migrationBuilder.AddColumn<DateOnly>(
            name: "range_end",
            schema: "public",
            table: "uber_csv_imports",
            type: "date",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "uber_payments",
            schema: "public",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                pfa_registration_id = table.Column<Guid>(type: "uuid", nullable: false),
                uber_csv_import_id = table.Column<Guid>(type: "uuid", nullable: false),
                transaction_uuid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                trip_uuid = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                description = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                processed_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                earnings = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                cash_collected = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_uber_payments", x => x.id);
                table.ForeignKey(
                    name: "fk_uber_payments_pfa_registrations_pfa_registration_id",
                    column: x => x.pfa_registration_id,
                    principalSchema: "public",
                    principalTable: "pfa_registrations",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_uber_payments_uber_csv_imports_uber_csv_import_id",
                    column: x => x.uber_csv_import_id,
                    principalSchema: "public",
                    principalTable: "uber_csv_imports",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_uber_payments_users_user_id",
                    column: x => x.user_id,
                    principalSchema: "public",
                    principalTable: "users",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_uber_payments_pfa_registration_id_transaction_uuid",
            schema: "public",
            table: "uber_payments",
            columns: UniqueTransactionColumns,
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_uber_payments_pfa_registration_id_processed_at_utc",
            schema: "public",
            table: "uber_payments",
            columns: DateColumns);

        migrationBuilder.CreateIndex(
            name: "ix_uber_payments_pfa_registration_id_trip_uuid",
            schema: "public",
            table: "uber_payments",
            columns: TripColumns);

        migrationBuilder.CreateIndex(
            name: "ix_uber_payments_uber_csv_import_id",
            schema: "public",
            table: "uber_payments",
            column: "uber_csv_import_id");

        migrationBuilder.CreateIndex(
            name: "ix_uber_payments_user_id",
            schema: "public",
            table: "uber_payments",
            column: "user_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "uber_payments", schema: "public");
        migrationBuilder.DropColumn(name: "range_start", schema: "public", table: "uber_csv_imports");
        migrationBuilder.DropColumn(name: "range_end", schema: "public", table: "uber_csv_imports");
    }
}
