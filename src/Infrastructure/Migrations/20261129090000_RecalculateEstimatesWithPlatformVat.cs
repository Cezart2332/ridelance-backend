using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations
{
    /// <summary>
    /// „Cât să pui deoparte” se calculează altfel: perioada fără date nu mai primește venit estimat,
    /// iar TVA-ul intracomunitar are acum o sumă. Rulările existente devin expirate, ca jobul să le
    /// refacă imediat după deploy, nu a doua zi.
    ///
    /// Scrisă de mână, ca toate migrațiile din proiect.
    /// </summary>
    public partial class RecalculateEstimatesWithPlatformVat : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "UPDATE public.fiscal_estimate_runs SET stale = true, stale_since_utc = now() - interval '1 minute' WHERE stale = false;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nimic de refăcut: rulările noi le înlocuiesc pe cele vechi.
        }
    }
}
