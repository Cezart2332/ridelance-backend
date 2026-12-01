using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Estimările clientului scad acum comisionul platformelor. Rulările existente devin expirate, ca jobul să
/// le refacă imediat după deploy.
/// </summary>
public partial class RecalculateEstimatesAfterCommission : Migration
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
