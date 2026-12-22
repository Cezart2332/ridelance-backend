using Domain.Accounting;
using Domain.AppSettings;
using Domain.Banking;
using Domain.Bolt;
using Domain.Cars;
using Domain.Companies;
using Domain.Chat;
using Domain.Documents;
using Domain.Invoicing;
using Domain.Maintenance;
using Domain.Expenses;
using Domain.FiscalEstimates;
using Domain.FiscalProfiles;
using Domain.Taxes;
using Domain.Notifications;
using Domain.Office;
using Domain.Payments;
using Domain.PfaRegistrations;
using Domain.Rentals;
using Domain.PfaRegistrations.CompanyFormation;
using Domain.Uber;
using Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Application.Abstractions.Data;

public interface IApplicationDbContext
{
    DbSet<User> Users { get; }
    DbSet<StaffInvitation> StaffInvitations { get; }
    DbSet<TwoFactorRecoveryCode> TwoFactorRecoveryCodes { get; }
    DbSet<CompanyProfile> CompanyProfiles { get; }
    DbSet<MaintenanceEntry> MaintenanceEntries { get; }
    DbSet<Rental> Rentals { get; }
    DbSet<RentalPayment> RentalPayments { get; }
    DbSet<CheckRecord> CheckRecords { get; }
    DbSet<CheckPhoto> CheckPhotos { get; }
    DbSet<VehicleEvent> VehicleEvents { get; }
    DbSet<SignatureRequest> SignatureRequests { get; }
    DbSet<GeneratedDocument> GeneratedDocuments { get; }
    DbSet<Tenant> Tenants { get; }
    DbSet<FleetRentalDefaults> FleetRentalDefaults { get; }
    DbSet<OblioIntegration> OblioIntegrations { get; }
    DbSet<PfaRegistration> PfaRegistrations { get; }
    DbSet<PfaFiscalProfile> PfaFiscalProfiles { get; }
    DbSet<PfaPlatformAccount> PfaPlatformAccounts { get; }
    DbSet<PfaFleetConsent> PfaFleetConsents { get; }
    DbSet<PfaMonthlyIncome> PfaMonthlyIncomes { get; }
    DbSet<PfaTaxProfile> PfaTaxProfiles { get; }
    DbSet<PfaTaxProfileRevision> PfaTaxProfileRevisions { get; }
    DbSet<PfaDataCorrectionRequest> PfaDataCorrectionRequests { get; }
    DbSet<FiscalProfileReminder> FiscalProfileReminders { get; }
    DbSet<AdminCallTask> AdminCallTasks { get; }
    DbSet<FiscalEstimateRun> FiscalEstimateRuns { get; }
    DbSet<FiscalCalculation> FiscalCalculations { get; }
    DbSet<PfaPriorPeriodMonth> PfaPriorPeriodMonths { get; }
    DbSet<PfaInternalNote> PfaInternalNotes { get; }
    DbSet<PfaActivityLog> PfaActivityLogs { get; }
    DbSet<OnboardingSectionApproval> OnboardingSectionApprovals { get; }
    DbSet<OnboardingEligibilityProfile> OnboardingEligibilityProfiles { get; }
    DbSet<PfaPartnerLead> PfaPartnerLeads { get; }
    DbSet<CompanyFormationRequest> CompanyFormationRequests { get; }
    DbSet<CompanyFormationOwner> CompanyFormationOwners { get; }
    DbSet<CompanyFormationConsent> CompanyFormationConsents { get; }
    DbSet<CompanyFormationSignature> CompanyFormationSignatures { get; }
    DbSet<ConsultoOffice> ConsultoOffices { get; }
    DbSet<LegalConsentFlow> LegalConsentFlows { get; }
    DbSet<LegalConsentStep> LegalConsentSteps { get; }
    DbSet<OnboardingSignaturePacket> OnboardingSignaturePackets { get; }

    DbSet<OnboardingStepAudit> OnboardingStepAudits { get; }
    DbSet<OnboardingAnswer> OnboardingAnswers { get; }
    DbSet<OnboardingSignatureDocument> OnboardingSignatureDocuments { get; }
    DbSet<PfaBankAccountDeclaration> PfaBankAccountDeclarations { get; }
    DbSet<PfaOblioAccount> PfaOblioAccounts { get; }
    DbSet<Domain.PfaRegistrations.ArrFleet.ArrFleetApplication> ArrFleetApplications { get; }
    DbSet<Domain.PfaRegistrations.ArrFleet.ArrFleetStatusLog> ArrFleetStatusLogs { get; }
    DbSet<Domain.Mailboxes.ClientMailbox> ClientMailboxes { get; }
    DbSet<Domain.Mailboxes.ClientMailboxAuditLog> ClientMailboxAuditLogs { get; }
    DbSet<ArrAccount> ArrAccounts { get; }
    DbSet<PfaVehicle> PfaVehicles { get; }
    DbSet<Document> Documents { get; }
    DbSet<ExtractedField> ExtractedFields { get; }
    DbSet<AppSetting> AppSettings { get; }
    DbSet<DeductibleExpense> DeductibleExpenses { get; }

    DbSet<TaxObligation> TaxObligations { get; }

    // Contabilitate PFA (spec contabilitate B0).
    DbSet<PlatformDocument> PlatformDocuments { get; }
    DbSet<DocumentExtraction> DocumentExtractions { get; }
    DbSet<SupplierTaxProfile> SupplierTaxProfiles { get; }
    DbSet<VatRate> VatRates { get; }
    DbSet<D100Rule> D100Rules { get; }
    DbSet<ExchangeRate> ExchangeRates { get; }
    DbSet<AnafDeclarationSchema> AnafDeclarationSchemas { get; }
    DbSet<ExpenseCategoryRule> ExpenseCategoryRules { get; }
    DbSet<RetentionPolicy> RetentionPolicies { get; }
    DbSet<Declaration> Declarations { get; }
    DbSet<DeclarationVersion> DeclarationVersions { get; }
    DbSet<DeclarationLine> DeclarationLines { get; }
    DbSet<VatRegistrationRequest> VatRegistrationRequests { get; }
    DbSet<AnafConnection> AnafConnections { get; }
    DbSet<AnafAuthorizationRequest> AnafAuthorizationRequests { get; }
    DbSet<AnafPfaLink> AnafPfaLinks { get; }
    DbSet<EFacturaMessage> EFacturaMessages { get; }
    DbSet<SpvAgentKey> SpvAgentKeys { get; }
    DbSet<SpvSyncRun> SpvSyncRuns { get; }
    DbSet<SpvMessage> SpvMessages { get; }
    DbSet<SpvRequest> SpvRequests { get; }
    DbSet<PfaAccountingSetting> PfaAccountingSettings { get; }
    DbSet<CashRegisterState> CashRegisterStates { get; }
    DbSet<PfaAccountingEngagement> PfaAccountingEngagements { get; }
    DbSet<PfaAccountingPeriod> PfaAccountingPeriods { get; }
    DbSet<PeriodCorrection> PeriodCorrections { get; }
    DbSet<AuditLog> AuditLogs { get; }
    DbSet<BackgroundJob> BackgroundJobs { get; }
    DbSet<LedgerEntry> LedgerEntries { get; }
    DbSet<ExpenseDocument> ExpenseDocuments { get; }
    DbSet<ZReport> ZReports { get; }
    DbSet<CashRegisterMonth> CashRegisterMonths { get; }
    DbSet<CashRegisterMonthDocument> CashRegisterMonthDocuments { get; }
    DbSet<PfaAsset> PfaAssets { get; }
    DbSet<PfaMonthCheck> PfaMonthChecks { get; }

    DbSet<NotificationPreference> NotificationPreferences { get; }
    DbSet<MonthlyDocumentsConfirmation> MonthlyDocumentsConfirmations { get; }
    DbSet<ChatRoom> ChatRooms { get; }
    DbSet<ChatMessage> ChatMessages { get; }
    DbSet<Notification> Notifications { get; }
    DbSet<PushSubscription> PushSubscriptions { get; }
    DbSet<Car> Cars { get; }
    DbSet<CarImage> CarImages { get; }
    DbSet<CarLead> CarLeads { get; }
    DbSet<CarView> CarViews { get; }
    DbSet<CarFavorite> CarFavorites { get; }
    DbSet<UserSubscription> UserSubscriptions { get; }
    DbSet<PaymentRecord> PaymentRecords { get; }
    DbSet<ServiceOrder> ServiceOrders { get; }
    DbSet<IssuedInvoice> IssuedInvoices { get; }
    DbSet<BoltIntegration> BoltIntegrations { get; }
    DbSet<BoltOrder> BoltOrders { get; }
    DbSet<BankConnection> BankConnections { get; }
    DbSet<BankAccount> BankAccounts { get; }
    DbSet<BankTransaction> BankTransactions { get; }

    DbSet<UberCsvImport> UberCsvImports { get; }
    DbSet<UberTrip> UberTrips { get; }
    DbSet<UberPayment> UberPayments { get; }
    DbSet<Domain.Eldrive.EldriveInvite> EldriveInvites { get; }
    DbSet<Domain.Referrals.ReferralInvitation> ReferralInvitations { get; }
    DbSet<Domain.DeveloperRewards.DeveloperRewardPayout> DeveloperRewardPayouts { get; }
    DbSet<Domain.DeveloperRewards.DeveloperRewardPayoutItem> DeveloperRewardPayoutItems { get; }
    DbSet<Domain.Accounting.LedgerMatchProposal> LedgerMatchProposals { get; }
    DbSet<Domain.Accounting.FiscalReceipt> FiscalReceipts { get; }
    DbSet<Domain.Accounting.AccountingPeriodSnapshot> AccountingPeriodSnapshots { get; }
    DbSet<Domain.Accounting.FixedAssetRule> FixedAssetRules { get; }
    DbSet<Domain.Accounting.TaxRule> TaxRules { get; }
    DbSet<Domain.Accounting.NonResidentPayment> NonResidentPayments { get; }
    DbSet<Domain.Accounting.DeclarationRectificationTask> DeclarationRectificationTasks { get; }
    DbSet<Domain.Accounting.NonResidentTaxDecision> NonResidentTaxDecisions { get; }
    DbSet<Domain.Accounting.CounterpartyClassificationRule> CounterpartyClassificationRules { get; }

    DbSet<Domain.Accounting.SupplierCategoryRule> SupplierCategoryRules { get; }
    DbSet<Domain.Accounting.PlatformInboxItem> PlatformInboxItems { get; }
    DbSet<Domain.Accounting.RentalContract> RentalContracts { get; }
    DbSet<Domain.Accounting.RentPayment> RentPayments { get; }
    DbSet<Domain.Accounting.AnnualTaxAnswers> AnnualTaxAnswers { get; }
    DbSet<Domain.Accounting.DepreciationLine> DepreciationLines { get; }
    DbSet<Domain.Accounting.InventoryCount> InventoryCounts { get; }
    DbSet<Domain.Accounting.InventoryItem> InventoryItems { get; }
    DbSet<Domain.Accounting.AccountingYear> AccountingYears { get; }
    DbSet<Domain.Accounting.ReconciliationExplanation> ReconciliationExplanations { get; }
    DbSet<OfficeAppointment> OfficeAppointments { get; }
    DbSet<OfficeScheduleDay> OfficeScheduleDays { get; }
    DbSet<OfficeBlockedSlot> OfficeBlockedSlots { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
