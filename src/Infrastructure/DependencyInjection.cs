using System.Security.Cryptography.X509Certificates;
using System.Text;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Notifications;
using Application.Abstractions.Services;
using Application.Abstractions.Ai;
using Infrastructure.Ai;
using Infrastructure.Authentication;
using Infrastructure.Authorization;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Infrastructure.Notifications;
using Infrastructure.Services;
using Infrastructure.Banking;
using Infrastructure.Email;
using Infrastructure.CompanyLookup;
using Infrastructure.Invoicing;
using Infrastructure.Payments;
using Application.Abstractions;
using Application.Abstractions.Dossiers;
using Application.Abstractions.Security;
using Application.Abstractions.Settings;
using Infrastructure.AppSettings;
using Infrastructure.Dossiers;
using Resend;
using Infrastructure.Time;
using Infrastructure.BackgroundJobs;
using Infrastructure.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SharedKernel;

namespace Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration) =>
        services
            .AddServices(configuration)
            .AddDatabase(configuration)
            .AddHealthChecks(configuration)
            .AddAuthenticationInternal(configuration)
            .AddAuthorizationInternal();

    private static IServiceCollection AddServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IDateTimeProvider, DateTimeProvider>();

        services.AddTransient<IDomainEventsDispatcher, DomainEventsDispatcher>();

        // File services
        services.Configure<EncryptionSettings>(configuration.GetSection("Encryption"));
        services.Configure<FileStorageSettings>(configuration.GetSection("FileStorage"));
        services.AddScoped<IFileEncryptionService, FileEncryptionService>();
        services.AddScoped<ISecretProtector, SecretProtector>();
        services.AddScoped<IFileStorageService, LocalFileStorageService>();

        // Parametri comerciali/operaționali configurabili (cache 60s peste app_settings)
        services.AddScoped<IAppSettings, AppSettingsService>();

        // Cotele fiscale afișate pe dashboard vin din configurare, nu din codul frontend.
        services.Configure<Application.PfaDashboard.FiscalPolicyOptions>(
            configuration.GetSection(Application.PfaDashboard.FiscalPolicyOptions.SectionName));

        // Ponderile sortării „Recomandate" se reglează din configurare, fără deploy (spec §5.2).
        services.Configure<Application.Cars.Scoring.RecommendationScoringOptions>(
            configuration.GetSection(Application.Cars.Scoring.RecommendationScoringOptions.SectionName));

        // Generarea dosarelor PDF (QuestPDF — licență Community, venit anual < 1M USD)
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        services.AddScoped<ICompanyFormationPdfGenerator, CompanyFormationPdfGenerator>();

        // Împuternicirea ANAF: mandatarul (CNP, CI) vine din configurare, numărul din secvență.
        services.Configure<Application.PfaRegistrations.Onboarding.AnafMandate.AnafMandatarOptions>(
            configuration.GetSection(Application.PfaRegistrations.Onboarding.AnafMandate.AnafMandatarOptions.SectionName));
        services.AddScoped<IAnafMandatePdfGenerator, AnafMandatePdfGenerator>();
        services.AddScoped<IAnafMandateNumberGenerator, AnafMandateNumberGenerator>();

        // Email Service
        services.AddHttpClient<IResend, ResendClient>();
        string? resendApiKey = configuration["Resend:ApiKey"] ?? Environment.GetEnvironmentVariable("Resend__ApiKey");
        if (!string.IsNullOrEmpty(resendApiKey))
        {
            services.Configure<ResendClientOptions>(o => o.ApiToken = resendApiKey);
        }
        services.AddTransient<IEmailService, ResendEmailService>();
        services.AddSingleton<IMjmlRenderer, MjmlRendererAdapter>();
        services.AddSingleton<ILicensePlateDetectionService, LicensePlateDetectionService>();

        // Stripe
        services.AddScoped<IStripeService, StripeService>();

        // Oblio (facturare)
        services.Configure<OblioOptions>(configuration.GetSection(OblioOptions.SectionName));
        // Doar facturile RIDElance pentru plățile Stripe. Facturarea prin Oblio a PFA-urilor și a
        // flotelor a fost scoasă: facturile curselor le emite Fonoa și vin din SPV.
        services.AddHttpClient<IOblioService, OblioService>();

        // Registrul public ANAF, pentru precompletarea facturii după CUI.
        services.AddScoped<IRentalCodeGenerator, Infrastructure.Rentals.RentalCodeGenerator>();
        // Contractul și procesele-verbale se tipăresc cu LaTeX, printr-un motor din imagine.
        services.Configure<Infrastructure.Dossiers.Latex.LatexOptions>(
            configuration.GetSection(Infrastructure.Dossiers.Latex.LatexOptions.SectionName));
        services.AddScoped<Infrastructure.Dossiers.Latex.LatexPdfCompiler>();
        services.AddScoped<Application.Abstractions.Dossiers.IRentalDocumentGenerator,
            Infrastructure.Dossiers.Latex.LatexRentalDocumentGenerator>();

        services.AddHttpClient<ICompanyLookupService, AnafCompanyLookupService>(client =>
            client.Timeout = TimeSpan.FromSeconds(10));
        services.AddScoped<IInvoiceGenerator, InvoiceGenerator>();
        // Facturarea proprie: seria goală = facturile pleacă în continuare prin Oblio.
        services.Configure<Application.Payments.Invoicing.RidelanceInvoiceOptions>(
            configuration.GetSection(Application.Payments.Invoicing.RidelanceInvoiceOptions.SectionName));
        services.AddSingleton<Application.Payments.Invoicing.IRidelanceInvoicePdf, RidelanceInvoicePdf>();
        services.AddSingleton<Application.Payments.Invoicing.RidelanceInvoiceWriter>();
        services.AddHttpClient<Application.Abstractions.Anaf.IAnafInvoiceClient, Infrastructure.Accounting.Anaf.AnafInvoiceClient>(client =>
            client.Timeout = TimeSpan.FromSeconds(90));

        // Codurile de confirmare a telefonului prin Twilio Verify: Twilio le trimite de pe numerele
        // lui (fără număr cumpărat de noi) și le verifică.
        services.Configure<Infrastructure.Sms.TwilioOptions>(configuration.GetSection(Infrastructure.Sms.TwilioOptions.SectionName));
        services.AddHttpClient<IPhoneCodeVerifier, Infrastructure.Sms.TwilioVerifyService>(client =>
            client.Timeout = TimeSpan.FromSeconds(15));

        // Eldrive: invitațiile în contul de partener RIDElance.
        services.Configure<Infrastructure.Eldrive.EldriveOptions>(configuration.GetSection(Infrastructure.Eldrive.EldriveOptions.SectionName));
        services.AddHttpClient<IEldriveService, Infrastructure.Eldrive.EldriveService>(client =>
            client.Timeout = TimeSpan.FromSeconds(20));

        // FiscalLink: casele de marcat ale PFA-urilor (cheia de gestiune).
        services.Configure<Infrastructure.FiscalLink.FiscalLinkOptions>(configuration.GetSection(Infrastructure.FiscalLink.FiscalLinkOptions.SectionName));
        services.AddHttpClient<IFiscalLinkService, Infrastructure.FiscalLink.FiscalLinkService>(client =>
            client.Timeout = TimeSpan.FromSeconds(20));
        services.AddHttpClient<IFiscalLinkAccountingService, Infrastructure.FiscalLink.FiscalLinkAccountingService>(client =>
            client.Timeout = TimeSpan.FromSeconds(30));

        // localitati.dev: codul poștal din județ și localitate, în formularele de adresă.
        services.Configure<Infrastructure.Localities.LocalitatiOptions>(
            configuration.GetSection(Infrastructure.Localities.LocalitatiOptions.SectionName));
        services.AddHttpClient<IPostalCodeLookup, Infrastructure.Localities.LocalitatiPostalCodeLookup>(client =>
            client.Timeout = TimeSpan.FromSeconds(5));

        // Bolt
        services.AddHttpClient();
        services.AddScoped<IBoltService, BoltService>();

        // AI (prevalidarea documentelor prin OpenRouter / Gemini 3.8 Flash; modelul se poate schimba din OpenRouter__Model)
        services.Configure<OpenRouterOptions>(configuration.GetSection(OpenRouterOptions.SectionName));
        string? openRouterApiKey = configuration["OpenRouter:ApiKey"] ??
                                   Environment.GetEnvironmentVariable("OpenRouter__ApiKey");
        if (!string.IsNullOrWhiteSpace(openRouterApiKey))
        {
            services.Configure<OpenRouterOptions>(o => o.ApiKey = openRouterApiKey);
        }
        services.AddHttpClient<IDocumentAiAnalyzer, OpenRouterDocumentAiAnalyzer>(client =>
            client.Timeout = TimeSpan.FromMinutes(3));
        // Ce spune PDF-ul despre el însuși (exportat din Word? semnat?), lângă citirea modelului.
        services.AddSingleton<IDocumentForensics, Infrastructure.Dossiers.PdfForensics>();
        // Scrisul e mult mai scurt decât citirea unui PDF de zece pagini, iar butonul din editor
        // stă în fața unui om care așteaptă: trei minute acolo ar fi însemnat o pagină înghețată.
        services.AddHttpClient<IAiTextGenerator, OpenRouterTextGenerator>(client =>
            client.Timeout = TimeSpan.FromSeconds(60));
        services.AddMemoryCache();
        services.AddSingleton<IAiUsageLimiter, MemoryAiUsageLimiter>();

        // Contabilitatea PFA (spec contabilitate B1): citirea documentelor Uber/Bolt și coada ei.
        services.Configure<Application.Accounting.AccountingOptions>(configuration.GetSection(Application.Accounting.AccountingOptions.SectionName));
        services.AddSingleton<Application.Abstractions.Services.IPdfTextExtractor, Infrastructure.Accounting.PdfPigTextExtractor>();
        services.AddHttpClient<IDocumentExtractor, Infrastructure.Accounting.OpenRouterDocumentExtractor>(client =>
            client.Timeout = TimeSpan.FromMinutes(3));
        // Cursurile de referință BNR (B2), importate zilnic.
        services.AddHttpClient<Infrastructure.Accounting.BnrExchangeRateImporter>(client => client.Timeout = TimeSpan.FromSeconds(60));
        // Ledger-ul (B6): citirea bonurilor și a rapoartelor Z.
        services.AddHttpClient<Application.Abstractions.Ai.IReceiptExtractor, Infrastructure.Accounting.OpenRouterReceiptExtractor>(client =>
            client.Timeout = TimeSpan.FromMinutes(3));
        // Registrele contabile (B7): export PDF și Excel.
        services.AddSingleton<Application.Abstractions.Services.IRegisterExporter, Infrastructure.Accounting.RegisterExporter>();
        // Declarațiile ANAF (B4): XML-ul din schema perioadei, XSD-ul oficial și validatorul ANAF intern.
        services.AddSingleton<Application.Abstractions.Anaf.IDeclarationXmlService, Infrastructure.Accounting.Anaf.AnafDeclarationXmlService>();
        services.AddSingleton<Application.Abstractions.Anaf.IVatRegistrationXml, Infrastructure.Accounting.Anaf.D700Xml>();
        // ANAF OAuth (logincert) și e-Factura: secretul aplicației vine doar din mediu.
        services.Configure<Infrastructure.Accounting.Anaf.AnafOAuthOptions>(configuration.GetSection(Infrastructure.Accounting.Anaf.AnafOAuthOptions.SectionName));
        services.AddHttpClient<Application.Abstractions.Anaf.IAnafEFacturaClient, Infrastructure.Accounting.Anaf.AnafEFacturaClient>(client =>
            client.Timeout = TimeSpan.FromSeconds(60));
        services.Configure<Infrastructure.Accounting.Anaf.AnafValidatorOptions>(configuration.GetSection(Infrastructure.Accounting.Anaf.AnafValidatorOptions.SectionName));
        services.AddHttpClient<Application.Abstractions.Anaf.IAnafValidatorClient, Infrastructure.Accounting.Anaf.AnafValidatorClient>(client =>
            client.Timeout = Timeout.InfiniteTimeSpan);

        // Un singur provider de open banking. Alegerea prin config a dispărut odată cu
        // Enable Banking și GoCardless — cine vrea altul îl înregistrează aici.
        services.Configure<SmartAccountsOptions>(configuration.GetSection(SmartAccountsOptions.SectionName));
        services.AddSingleton<SmartAccountsCertificate>();
        services.AddScoped<IBankConsentTokenStore, BankConsentTokenStore>();
        services
            .AddHttpClient<IBankDataProvider, SmartAccountsBankDataProvider>()
            // Certificatul de client se atașează pe handler, nu pe cerere: mTLS se negociază la
            // deschiderea conexiunii TLS, cu mult înainte ca cererea să existe.
            .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
            {
                var handler = new HttpClientHandler();
                X509Certificate2? clientCertificate = serviceProvider
                    .GetRequiredService<SmartAccountsCertificate>()
                    .Value;

                if (clientCertificate is not null)
                {
                    handler.ClientCertificates.Add(clientCertificate);
                }

                return handler;
            });

        // Emailul operațional per client. `Mailbox:Provider` alege furnizorul: Migadu sau Fake
        // (în memorie, fără niciun apel în afară; implicit, ca dezvoltarea și testele să nu atingă Migadu).
        services.Configure<Application.Mailboxes.MailboxOptions>(configuration.GetSection(Application.Mailboxes.MailboxOptions.SectionName));
        services.AddSingleton<Application.Mailboxes.IMailboxCredentialProtector, Infrastructure.Mailboxes.MailboxCredentialProtector>();
        if (string.Equals(
                configuration[$"{Application.Mailboxes.MailboxOptions.SectionName}:{nameof(Application.Mailboxes.MailboxOptions.Provider)}"],
                Application.Mailboxes.MailboxOptions.MigaduProvider,
                StringComparison.OrdinalIgnoreCase))
        {
            services.AddHttpClient<IMailboxProvider, Infrastructure.Mailboxes.MigaduMailboxProvider>();
        }
        else
        {
            services.AddSingleton<IMailboxProvider, Infrastructure.Mailboxes.FakeMailboxProvider>();
        }

        services.AddHostedService<Infrastructure.Mailboxes.ClientMailboxJob>();
        services.AddHostedService<CarPlateBlurJob>();

        // Background Jobs
        services.AddHostedService<IbanBackfillJob>();
        services.AddHostedService<YearEndInventoryJob>();
        services.AddHostedService<RecurringDocumentationNotificationJob>();
        services.AddHostedService<DocumentExpiryCheckJob>();
        services.AddHostedService<PfaIncomePeriodInitializationJob>();
        // Implicit, o excepție scăpată dintr-un job de fundal oprește toată aplicația: API-ul cădea,
        // Docker îl repornea, iar ciclul se relua (503 „no available server” la intervale). Jobul
        // căzut se oprește singur și rămâne în jurnal; API-ul merge mai departe.
        services.Configure<Microsoft.Extensions.Hosting.HostOptions>(options =>
            options.BackgroundServiceExceptionBehavior = Microsoft.Extensions.Hosting.BackgroundServiceExceptionBehavior.Ignore);
        services.AddHostedService<BoltSyncJob>();
        services.AddHostedService<SubscriptionPaymentRetryJob>();
        // Prospețimea scorului nu are eveniment care s-o declanșeze — doar trecerea timpului.
        services.AddHostedService<ListingFreshnessScoreJob>();
        services.AddHostedService<BankSyncJob>();
        services.AddHostedService<EFacturaSyncJob>();
        services.AddHostedService<DocumentAiVerificationJob>();
        services.AddHostedService<PlatformDocumentExtractionJob>();
        services.AddHostedService<Infrastructure.Accounting.BnrExchangeRateImportJob>();
        services.AddHostedService<AccountingJobRunner>();
        services.AddHostedService<LedgerImportJob>();
        services.AddHostedService<CompanyFormationDraftPurgeJob>();
        services.AddHostedService<FiscalProfileReminderJob>();
        services.AddHostedService<FiscalEstimateRecalculationJob>();
        services.AddHostedService<CarPhotoRepairJob>();
        services.AddHostedService<TaxParametersSyncJob>();
        services.AddHostedService<RidelanceInvoiceJob>();

        return services;
    }

    private static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        string? connectionString = configuration.GetConnectionString("Database");

        // Auditul automat al înregistrărilor contabile (spec contabilitate B5), per cerere: știe utilizatorul.
        services.AddScoped<Infrastructure.Accounting.AccountingAuditInterceptor>();
        services.AddDbContext<ApplicationDbContext>(
            (serviceProvider, options) => options
                .AddInterceptors(serviceProvider.GetRequiredService<Infrastructure.Accounting.AccountingAuditInterceptor>())
                .UseNpgsql(connectionString, npgsqlOptions =>
                    npgsqlOptions.MigrationsHistoryTable(HistoryRepository.DefaultTableName, Schemas.Default))
                .UseSnakeCaseNamingConvention()
                // Migrations are handwritten and the model snapshot is not maintained,
                // so EF's pending-model-changes validation would always abort Migrate().
                .ConfigureWarnings(warnings =>
                    warnings.Ignore(RelationalEventId.PendingModelChangesWarning)));

        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<ApplicationDbContext>());

        services.AddScoped<IWebPushService, WebPushService>();
        services.AddScoped<Infrastructure.Chat.ChatMessageNotifier>();

        return services;
    }

    private static IServiceCollection AddHealthChecks(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddHealthChecks()
            .AddNpgSql(configuration.GetConnectionString("Database")!);

        return services;
    }

    private static IServiceCollection AddAuthenticationInternal(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                o.RequireHttpsMetadata = false;
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["Jwt:Secret"]!)),
                    ValidIssuer = configuration["Jwt:Issuer"],
                    ValidAudience = configuration["Jwt:Audience"],
                    ClockSkew = TimeSpan.Zero
                };

                // Allow SignalR to receive JWT from query string
                o.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        string? accessToken = context.Request.Query["access_token"];

                        PathString path = context.HttpContext.Request.Path;
                        if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                        {
                            context.Token = accessToken;
                        }

                        return Task.CompletedTask;
                    }
                };
            });

        services.AddHttpContextAccessor();
        services.AddScoped<IUserContext, UserContext>();
        services.AddSingleton<IPasswordHasher, PasswordHasher>();
        services.AddSingleton<ITokenProvider, TokenProvider>();

        return services;
    }

    private static IServiceCollection AddAuthorizationInternal(this IServiceCollection services)
    {
        services.AddAuthorization();

        services.AddScoped<PermissionProvider>();

        services.AddTransient<IAuthorizationHandler, PermissionAuthorizationHandler>();

        services.AddTransient<IAuthorizationPolicyProvider, PermissionAuthorizationPolicyProvider>();

        return services;
    }
}
