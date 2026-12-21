using Application.Abstractions.Behaviors;
using Application.Abstractions.Messaging;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel;

namespace Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.Scan(scan => scan.FromAssembliesOf(typeof(DependencyInjection))
            .AddClasses(classes => classes.AssignableTo(typeof(IQueryHandler<,>)), publicOnly: false)
                .AsImplementedInterfaces()
                .WithScopedLifetime()
            .AddClasses(classes => classes.AssignableTo(typeof(ICommandHandler<>)), publicOnly: false)
                .AsImplementedInterfaces()
                .WithScopedLifetime()
            .AddClasses(classes => classes.AssignableTo(typeof(ICommandHandler<,>)), publicOnly: false)
                .AsImplementedInterfaces()
                .WithScopedLifetime());

        services.Decorate(typeof(ICommandHandler<,>), typeof(ValidationDecorator.CommandHandler<,>));
        services.Decorate(typeof(ICommandHandler<>), typeof(ValidationDecorator.CommandBaseHandler<>));

        services.Decorate(typeof(IQueryHandler<,>), typeof(LoggingDecorator.QueryHandler<,>));
        services.Decorate(typeof(ICommandHandler<,>), typeof(LoggingDecorator.CommandHandler<,>));
        services.Decorate(typeof(ICommandHandler<>), typeof(LoggingDecorator.CommandBaseHandler<>));

        services.Scan(scan => scan.FromAssembliesOf(typeof(DependencyInjection))
            .AddClasses(classes => classes.AssignableTo(typeof(IDomainEventHandler<>)), publicOnly: false)
            .AsImplementedInterfaces()
            .WithScopedLifetime());

        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly, includeInternalTypes: true);

        services.AddScoped<Documents.ExtractedFields.IExtractedFieldApplier,
            Documents.ExtractedFields.ExtractedFieldApplier>();
        services.AddScoped<Documents.AiVerification.DocumentIdentityService>();
        // Confirmarea emailului și a telefonului, impusă pe server (vezi AccountVerificationMiddleware).
        services.AddSingleton<Users.AccountVerification.AccountVerificationGate>();

        services.AddScoped<Accounting.Tax.IExchangeRateProvider, Accounting.Tax.ExchangeRateProvider>();
        services.AddScoped<Accounting.Declarations.DeclarationFiles>();
        services.AddScoped<Payments.SubscriptionPaymentRetryRunner>();
        services.AddScoped<Payments.Invoicing.RidelanceInvoiceIssuer>();
        services.AddScoped<Payments.Invoicing.RidelanceInvoiceDispatcher>();
        services.AddScoped<Accounting.Declarations.DeclarationValidator>();
        services.AddScoped<Accounting.Declarations.DeclarationActions>();
        services.AddScoped<Accounting.Annual.AnnualDeclarationService>();
        services.AddScoped<Accounting.VatRegistration.VatRegistrationService>();
        services.AddScoped<Accounting.Anaf.AnafEFacturaService>();
        services.AddScoped<Accounting.Ledger.InvoiceReader>();
        services.AddScoped<Accounting.Spv.SpvService>();
        services.AddScoped<Expenses.ExpenseAccountingService>();
        // Sursele ledger-ului (B6), rulate în ordinea lor de importul zilnic.
        services.AddScoped<Accounting.Ledger.ILedgerSource, Accounting.Ledger.BankLedgerSource>();
        services.AddScoped<Accounting.Ledger.ILedgerSource, Accounting.Ledger.PlatformLedgerSource>();
        services.AddScoped<Accounting.Ledger.ILedgerSource, Accounting.Ledger.OblioLedgerSource>();
        services.AddScoped<Accounting.Ledger.ILedgerSource, Accounting.Ledger.EFacturaLedgerSource>();
        services.AddScoped<Accounting.Ledger.ILedgerSource, Accounting.Ledger.DocumentPaymentSource>();

        services.AddScoped<PfaRegistrations.Onboarding.OnboardingStateService>();
        services.AddScoped<Companies.Onboarding.FleetOnboardingService>();
        services.AddScoped<Companies.Onboarding.FleetBcrService>();

        // Reia în dosarul de înființare datele citite din buletin la pasul de eligibilitate.
        services.AddScoped<PfaRegistrations.Onboarding.CompanyFormation.CompanyFormationPrefillService>();

        // Împuternicirea ANAF, generată la trimiterea pasului fiscal.
        services.AddScoped<PfaRegistrations.Onboarding.AnafMandate.AnafMandateService>();

        // Pasul „ARR & Cont Flotă”: citirea și maparea comune clientului și adminului.
        services.AddScoped<PfaRegistrations.Onboarding.ArrFleet.ArrFleetService>();
        services.AddScoped<PfaRegistrations.Onboarding.ArrFleet.ArrAgencyResolver>();

        // Emailul operațional al clientului (Migadu): crearea idempotentă a mailbox-ului și a identității.
        services.AddScoped<Mailboxes.ClientMailboxProvisioner>();

        // Anunțurile interne: dosar generat, plată încasată.
        services.AddScoped<PfaRegistrations.Onboarding.Notifications.OnboardingOpsNotifier>();
        services.AddScoped<PfaRegistrations.Onboarding.CompanyFormation.ConsultoDossierSender>();
        services.AddScoped<PfaRegistrations.Onboarding.CompanyFormation.OwnerConsentSender>();
        services.AddScoped<Payments.ServiceOrders.ServiceOrderDossierBuilder>();
        services.AddScoped<Payments.ServiceOrders.ServiceOrderDossierSender>();

        // Poarta uneltelor de dezvoltare. Se înregistrează mereu: ea însăși e cea care răspunde
        // „nu" în producție, deci nu depinde de o decizie luată la pornire.
        services.AddScoped<PfaRegistrations.Onboarding.DevTools.OnboardingDevToolsGate>();

        // Scorul „Recomandate": pur și fără stare, deci un singleton ajunge.
        services.AddSingleton<Cars.Scoring.IRecommendationScoreCalculator,
            Cars.Scoring.RecommendationScoreCalculator>();

        services.AddScoped<Cars.Scoring.ListingScoreService>();

        services.AddScoped<FiscalProfiles.FiscalProfileService>();

        // Motorul de taxe estimate: pur și fără stare; parametrii se citesc o dată, la pornire.
        // Construit explicit din fișierele JSON: lăsat pe seama containerului, alegea constructorul
        // cu `IEnumerable<TaxYearParameters>` (pe care îl poate rezolva mereu, gol) și toți anii
        // ieșeau RULE_UNAVAILABLE în producție.
        services.AddSingleton(_ => new FiscalEstimates.TaxYearParametersProvider());
        services.AddSingleton<FiscalEstimates.ITaxEngine, FiscalEstimates.TaxEngine2026>();
        services.AddScoped<FiscalEstimates.IFinancialSnapshotProvider, FiscalEstimates.FinancialSnapshotProvider>();


        services.AddScoped<Banking.BankAccountSyncService>();
        services.AddScoped<Banking.BankConsentFinalizer>();

        return services;
    }
}
