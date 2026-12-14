using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Infrastructure.Migrations;

/// <summary>
/// Tabelul de clasificare cu temeiul legal (plan registre §3.5): pentru fiecare categorie, articolul din Codul
/// fiscal (Legea 227/2015, art. 68) și documentul justificativ cerut. Plata personală devine „prelevare”.
/// Plus categoriile învățate pe furnizor (D4).
/// </summary>
public partial class CategoryLegalBasis : Migration
{
    private static readonly (string Category, string LegalBasis, string RequiredDocument)[] Rows =
    [
            ("FUEL", "Cod fiscal art. 68 alin. (4) lit. a); alin. (7) lit. k) (50%, 100% la transport de persoane cu plată)", "Bon fiscal sau factură cu CUI-ul PFA"),
            ("EV_CHARGING", "Cod fiscal art. 68 alin. (4) lit. a); alin. (7) lit. k) (50%, 100% la transport de persoane cu plată)", "Factură sau bon cu CUI-ul PFA"),
            ("CAR_SERVICE", "Cod fiscal art. 68 alin. (4) lit. a); alin. (7) lit. k) (50%, 100% la transport de persoane cu plată)", "Factură pe PFA"),
            ("CAR_INSURANCE", "Cod fiscal art. 68 alin. (4) lit. a); alin. (7) lit. k) (50%, 100% la transport de persoane cu plată)", "Polița pe PFA și dovada plății"),
            ("CAR_WASH", "Cod fiscal art. 68 alin. (4) lit. a); alin. (7) lit. k) (50%, 100% la transport de persoane cu plată)", "Bon fiscal cu CUI-ul PFA"),
            ("CAR_RENTAL", "Cod fiscal art. 68 alin. (4) lit. a); alin. (7) lit. k) (50%, 100% la transport de persoane cu plată)", "Contract și factură pe PFA"),
            ("PHONE", "Cod fiscal art. 68 alin. (4) lit. a); alin. (5) lit. i) (doar partea pentru activitate)", "Factură pe PFA"),
            ("CASH_REGISTER", "Cod fiscal art. 68 alin. (4) lit. a)", "Factură pe PFA"),
            ("ACCOUNTING", "Cod fiscal art. 68 alin. (4) lit. a)", "Factură pe PFA"),
            ("SOFTWARE", "Cod fiscal art. 68 alin. (4) lit. a)", "Factură pe PFA"),
            ("PLATFORM_COMMISSION", "Cod fiscal art. 68 alin. (4) lit. a)", "Factura de comision a platformei"),
            ("NON_RECOVERABLE_VAT", "Cod fiscal art. 68 alin. (4) lit. a)", "Decontul D301 depus"),
            ("BANK_FEES", "Cod fiscal art. 68 alin. (4) lit. a) și b)", "Extrasul de cont"),
            ("TAXES_FEES", "Cod fiscal art. 68 alin. (4) lit. a) și b)", "Chitanța sau ordinul de plată, cu extrasul"),
            ("DEPRECIATION", "Cod fiscal art. 68 alin. (4) lit. d); alin. (7) lit. h)", "Registrul mijloacelor fixe"),
            ("OTHER_BUSINESS", "Cod fiscal art. 68 alin. (4); de verificat de contabil", "Document justificativ pe PFA"),
            ("PERSONAL", "Cod fiscal art. 68 alin. (7) lit. a): uz personal, nedeductibil", null),
    ];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "legal_basis", schema: "public", table: "expense_category_rules", type: "character varying(256)", maxLength: 256, nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "required_document", schema: "public", table: "expense_category_rules", type: "character varying(128)", maxLength: 128, nullable: true);

        foreach ((string category, string legalBasis, string requiredDocument) in Rows)
        {
            string document = requiredDocument is null ? "NULL" : $"'{requiredDocument.Replace("'", "''", System.StringComparison.Ordinal)}'";
            migrationBuilder.Sql(
                $"UPDATE public.expense_category_rules SET legal_basis = '{legalBasis.Replace("'", "''", System.StringComparison.Ordinal)}', " +
                $"required_document = {document} WHERE category = '{category}' AND legal_basis IS NULL;");
        }

        migrationBuilder.Sql(
            "UPDATE public.expense_category_rules SET label = 'Plată personală a titularului (prelevare)' WHERE category = 'PERSONAL';");

        migrationBuilder.CreateTable(
            name: "supplier_category_rules",
            schema: "public",
            columns: table => new
            {
                id = table.Column<System.Guid>(type: "uuid", nullable: false),
                pfa_registration_id = table.Column<System.Guid>(type: "uuid", nullable: false),
                name_key = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                category = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                created_by_user_id = table.Column<System.Guid>(type: "uuid", nullable: true),
                created_at_utc = table.Column<System.DateTime>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_supplier_category_rules", x => x.id);
                table.ForeignKey("fk_supplier_category_rules_pfa_registrations_pfa_registration_id", x => x.pfa_registration_id, "pfa_registrations", "id", "public", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("fk_supplier_category_rules_users_created_by_user_id", x => x.created_by_user_id, "users", "id", "public", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(
            name: "ix_supplier_category_rules_pfa_registration_id_name_key", schema: "public", table: "supplier_category_rules",
            columns: ["pfa_registration_id", "name_key"], unique: true);
        migrationBuilder.CreateIndex(
            name: "ix_supplier_category_rules_created_by_user_id", schema: "public", table: "supplier_category_rules", column: "created_by_user_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "supplier_category_rules", schema: "public");
        migrationBuilder.Sql("UPDATE public.expense_category_rules SET label = 'Cheltuieli personale' WHERE category = 'PERSONAL';");
        migrationBuilder.DropColumn(name: "required_document", schema: "public", table: "expense_category_rules");
        migrationBuilder.DropColumn(name: "legal_basis", schema: "public", table: "expense_category_rules");
    }
}
