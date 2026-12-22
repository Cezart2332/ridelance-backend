using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
#pragma warning disable CA1861

namespace Infrastructure.Migrations;

/// <summary>
/// Developer Rewards: câte luni de abonament plătește fiecare încasare și evidența trimestrelor plătite.
/// Indexurile unice opresc a doua plată a aceluiași trimestru sau a aceluiași bonus.
/// </summary>
public partial class DeveloperRewards : Migration
{
    private const string Schema = "public";
    private const string Payouts = "developer_reward_payouts";
    private const string Items = "developer_reward_payout_items";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "subscription_months", schema: Schema, table: "payment_records", type: "integer", nullable: true);

        // Descrierile scrise de webhook de la trecerea pe lunar/anual încoace. Plățile săptămânale vechi și
        // anunțurile de mașini rămân fără luni.
        migrationBuilder.Sql(
            """
            UPDATE public.payment_records
            SET subscription_months = CASE WHEN description LIKE '%abonament anual' THEN 12 ELSE 1 END
            WHERE payment_type = 'Subscription' AND status = 'Succeeded'
              AND (description LIKE 'RIDElance %abonament lunar' OR description LIKE 'RIDElance %abonament anual');
            """);

        migrationBuilder.CreateTable(
            name: Payouts,
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                year = table.Column<int>(type: "integer", nullable: false),
                quarter = table.Column<int>(type: "integer", nullable: false),
                paid_on = table.Column<DateOnly>(type: "date", nullable: false),
                amount_bani = table.Column<long>(type: "bigint", nullable: false),
                created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                created_by_user_id = table.Column<Guid>(type: "uuid", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_developer_reward_payouts", x => x.id));

        migrationBuilder.CreateTable(
            name: Items,
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                payout_id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                client_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                client_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                reached_on = table.Column<DateOnly>(type: "date", nullable: false),
                collected_bani = table.Column<long>(type: "bigint", nullable: false),
                rate = table.Column<decimal>(type: "numeric(5,4)", precision: 5, scale: 4, nullable: false),
                amount_bani = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_developer_reward_payout_items", x => x.id);
                table.ForeignKey(
                    name: "fk_developer_reward_payout_items_developer_reward_payouts_payo",
                    column: x => x.payout_id,
                    principalSchema: Schema,
                    principalTable: Payouts,
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_developer_reward_payouts_year_quarter", schema: Schema, table: Payouts, columns: new[] { "year", "quarter" }, unique: true);
        migrationBuilder.CreateIndex(
            name: "ix_developer_reward_payout_items_payout_id", schema: Schema, table: Items, column: "payout_id");
        migrationBuilder.CreateIndex(
            name: "ix_developer_reward_payout_items_user_id_kind", schema: Schema, table: Items, columns: new[] { "user_id", "kind" }, unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: Items, schema: Schema);
        migrationBuilder.DropTable(name: Payouts, schema: Schema);
        migrationBuilder.DropColumn(name: "subscription_months", schema: Schema, table: "payment_records");
    }
}
