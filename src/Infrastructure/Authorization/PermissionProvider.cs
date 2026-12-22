using Application.Abstractions.Data;
using Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Authorization;

internal sealed class PermissionProvider(IApplicationDbContext context)
{
    public async Task<HashSet<string>> GetForUserIdAsync(Guid userId)
    {
        User? user = await context.Users
            .AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == userId);

        if (user is null)
        {
            return [];
        }

        // Map roles to permissions
        HashSet<string> permissions = user.Role switch
        {
            UserRole.Admin =>
            [
                Permissions.ViewPfaRegistrations,
                Permissions.ManagePfaRegistrations,
                Permissions.ManageClientIncome,
                Permissions.ManageContabili,
                Permissions.ViewAllDocuments,
                Permissions.DownloadDocuments,
                Permissions.ViewAllChats,
                Permissions.SendMessages,
                Permissions.ManageCars,
                Permissions.ViewCars,
                Permissions.ViewServiceOrders,
                Permissions.ManageDiscounts,
                Permissions.ManageOfficeCalendar,
                Permissions.ManageCompanyPages,
                Permissions.ManageTaxParameters,
                Permissions.ManageAccounting,
                Permissions.DeleteAccountingDocuments,
                Permissions.ManageAnaf,
                Permissions.ManageDeveloperRewards
            ],
            UserRole.Contabil =>
            [
                Permissions.ViewPfaRegistrations,
                Permissions.ViewAssignedClients,
                Permissions.ManageClientIncome,
                Permissions.ViewAllDocuments,
                Permissions.DownloadDocuments,
                Permissions.SendMessages,
                Permissions.ViewCars,
                Permissions.ManageAccounting
            ],
            UserRole.Client =>
            [
                Permissions.ViewOwnDocuments,
                Permissions.UploadDocuments,
                Permissions.SendMessages,
                Permissions.ViewOwnProfile,
                Permissions.ViewCars
            ],
            UserRole.CarPoster =>
            [
                Permissions.ManageOwnCars,
                Permissions.ViewCars,
            ],
            _ => []
        };

        return permissions;
    }
}

public static class Permissions
{
    public const string ViewPfaRegistrations = "pfa:view";
    public const string ManagePfaRegistrations = "pfa:manage";
    public const string ManageContabili = "contabili:manage";
    public const string ViewAllDocuments = "documents:view_all";
    public const string ViewOwnDocuments = "documents:view_own";
    public const string UploadDocuments = "documents:upload";
    public const string DownloadDocuments = "documents:download";
    public const string ViewAssignedClients = "clients:view_assigned";
    public const string ManageClientIncome = "clients:manage_income";
    public const string ViewAllChats = "chats:view_all";
    public const string SendMessages = "chats:send";
    public const string ViewOwnProfile = "profile:view";
    
    public const string ManageCars = "cars:manage";
    public const string ManageOwnCars = "cars:manage_own";
    public const string ViewCars = "cars:view";
    public const string ViewServiceOrders = "payments:view_service_orders";
    public const string ManageDiscounts = "payments:manage_discounts";
    public const string ManageOfficeCalendar = "office:manage";

    /// <summary>Verificarea mini-site-urilor firmelor: aprobare, refuz, blocare de secțiuni, corecturi.</summary>
    public const string ManageCompanyPages = "company_pages:manage";

    /// <summary>Plafoanele și cotele fiscale din „Privire de ansamblu” (salariul minim, CAS, CASS).</summary>
    public const string ManageTaxParameters = "fiscal:manage_parameters";

    /// <summary>Modulul de contabilitate PFA (declarații, documente Uber/Bolt, registre): ADMIN și contabil.</summary>
    public const string ManageAccounting = "accounting:manage";

    /// <summary>Ștergerea (logică) a documentelor Uber/Bolt din contabilitate: doar ADMIN.</summary>
    public const string DeleteAccountingDocuments = "accounting:delete_documents";

    /// <summary>Conexiunea ANAF (OAuth cu certificatul împuternicitului) și conectarea clienților la e-Factura: doar ADMIN.</summary>
    public const string ManageAnaf = "anaf:manage";

    /// <summary>Recompensa developerului: calculul, data înțelegerii și evidența plăților. Doar ADMIN.</summary>
    public const string ManageDeveloperRewards = "developer_rewards:manage";
}
