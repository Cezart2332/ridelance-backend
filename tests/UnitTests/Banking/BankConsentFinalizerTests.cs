using Application.Abstractions.Security;
using Application.Abstractions.Services;
using Application.Banking;
using Domain.Banking;
using Domain.Users;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using SharedKernel;
using Xunit;

namespace UnitTests.Banking;

/// <summary>
/// Drumul de la „l-am trimis la bancă" la „avem conturile".
///
/// Cazul care contează cel mai mult e cel mai puțin evident: cât timp omul n-a semnat la bancă,
/// furnizorul răspunde 401 la orice întrebare despre consimțământ — nu „în așteptare", ci refuz.
/// Citit greșit, ar omorî conexiunea la două secunde după ce l-am trimis acolo.
/// </summary>
public sealed class BankConsentFinalizerTests
{
    [Fact]
    public async Task RefusalBeforeTheUserSigns_KeepsTheConnectionWaiting()
    {
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db);

        var provider = new StubProvider
        {
            OnGetConsent = () => throw new BankDataConsentExpiredException("UNAUTHORIZED"),
        };

        BankConnectionStatus status = await Finalizer(db, provider).TryFinalizeAsync(connection, default);

        status.ShouldBe(BankConnectionStatus.Created);
        connection.ErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task ProviderUnreachable_KeepsTheConnectionAndExplainsInsteadOfFailingThePage()
    {
        // Cazul din producție: certificatul mTLS refuzat de Smart Accounts („The SSL certificate
        // error”). Nu e un răspuns despre acord, deci conexiunea rămâne cum era, cu motivul vizibil.
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db);

        var failing = new StubProvider
        {
            OnGetConsent = () => throw new BankDataProviderException("Cererea către Smart Accounts a eșuat (400): The SSL certificate error"),
        };

        BankConnectionStatus status = await Finalizer(db, failing).TryFinalizeAsync(connection, default);

        status.ShouldBe(BankConnectionStatus.Created);
        connection.ErrorMessage.ShouldBe(BankConsentFinalizer.ProviderUnavailable);

        // Când furnizorul răspunde din nou (încă neautorizat), motivul vechi dispare.
        var back = new StubProvider { OnGetConsent = () => throw new BankDataConsentExpiredException("UNAUTHORIZED") };
        (await Finalizer(db, back).TryFinalizeAsync(connection, default)).ShouldBe(BankConnectionStatus.Created);
        connection.ErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task RefusalAfterTheAuthorisationWindowClosed_EndsTheAttempt()
    {
        // Singurul lucru care încheie o conectare neterminată e termenul adresei băncii. Altfel un
        // om care lasă tabul deschis un sfert de oră, cât își caută parola, ar găsi totul abandonat.
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db, linkExpiresAtUtc: DateTime.UtcNow.AddMinutes(-1));

        var provider = new StubProvider
        {
            OnGetConsent = () => throw new BankDataConsentExpiredException("UNAUTHORIZED"),
        };

        BankConnectionStatus status = await Finalizer(db, provider).TryFinalizeAsync(connection, default);

        status.ShouldBe(BankConnectionStatus.Error);
        connection.ErrorMessage.ShouldNotBeNull();
    }

    [Fact]
    public async Task ConsentNotYetAuthorised_KeepsWaitingAndRemembersTheStatus()
    {
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db);

        // Furnizorul întoarce stările cu majuscule („RECEIVED"), nu cum le scrie standardul.
        var provider = new StubProvider { Consent = new BankConsentState("RECEIVED", null) };

        BankConnectionStatus status = await Finalizer(db, provider).TryFinalizeAsync(connection, default);

        status.ShouldBe(BankConnectionStatus.Created);
        connection.ConsentStatus.ShouldBe("RECEIVED");
    }

    [Fact]
    public async Task AuthorisedConsent_LinksTheConnectionAndItsAccounts()
    {
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db);

        DateTime validUntil = DateTime.UtcNow.AddDays(180);
        var provider = new StubProvider
        {
            // Majuscule și aici: potrivirea trebuie să fie insensibilă la registru.
            Consent = new BankConsentState("VALID", validUntil),
            Accounts =
            [
                new BankAccountDetailsInfo("acc-1", "RO49AAAA1B31007593840000", "RON", "Ion Pop"),
            ],
        };

        BankConnectionStatus status = await Finalizer(db, provider).TryFinalizeAsync(connection, default);

        status.ShouldBe(BankConnectionStatus.Linked);
        connection.ConsentExpiresAtUtc.ShouldBe(validUntil);

        BankAccount account = await db.BankAccounts.SingleAsync(a => a.BankConnectionId == connection.Id);
        account.ProviderAccountId.ShouldBe("acc-1");
        // IBAN-ul complet nu se stochează niciodată.
        account.Iban.ShouldBe("RO49AAAA1B31007593840000");
        account.OwnerName.ShouldBe("Ion Pop");
        provider.LastDateTo.ShouldBe(DateOnly.FromDateTime(DateTime.UtcNow));
    }

    [Fact]
    public async Task EmptyAccount_RetriesItsHistoryAfterAnEarlierEmptySync()
    {
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db);
        var account = new BankAccount
        {
            Id = Guid.NewGuid(),
            BankConnectionId = connection.Id,
            UserId = connection.UserId,
            ProviderAccountId = "acc-1",
            LastTransactionsSyncedAtUtc = DateTime.UtcNow.AddDays(-1),
        };
        db.BankAccounts.Add(account);
        await db.SaveChangesAsync();
        var provider = new StubProvider();

        await new BankAccountSyncService(db, provider).SyncAccountAsync(account, connection, default);

        provider.LastDateFrom.ShouldBe(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-120));
        provider.LastDateTo.ShouldBe(DateOnly.FromDateTime(DateTime.UtcNow));
    }

    /// <summary>Plan registre, faza 3: tranzacțiile noi cer reimportul PFA-ului; un sync fără nimic nou nu cere nimic.</summary>
    [Fact]
    public async Task NewTransactions_RequestTheLedgerRefreshOfThePfa()
    {
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db);
        var account = new BankAccount
        {
            Id = Guid.NewGuid(), BankConnectionId = connection.Id, UserId = connection.UserId,
            ProviderAccountId = "acc-1", LastTransactionsSyncedAtUtc = DateTime.UtcNow.AddDays(-1),
        };
        var pfa = new Domain.PfaRegistrations.PfaRegistration { Id = Guid.NewGuid(), UserId = connection.UserId };
        db.BankAccounts.Add(account);
        db.PfaRegistrations.Add(pfa);
        await db.SaveChangesAsync();
        var provider = new StubProvider
        {
            Transactions = new BankTransactionsPage(
                [new BankTransactionInfo("tx-1", DateOnly.FromDateTime(DateTime.UtcNow), null, -300, "RON", null, null, "{}")], []),
        };
        var refresh = new RecordingRefresh();

        await new BankAccountSyncService(db, provider, refresh).SyncAccountAsync(account, connection, default);
        await new BankAccountSyncService(db, provider, refresh).SyncAccountAsync(account, connection, default);

        refresh.Requested.ShouldBe([pfa.Id]);
    }

    private sealed class RecordingRefresh : Application.Abstractions.Services.ILedgerRefresh
    {
        public List<Guid> Requested { get; } = [];

        public void Request(Guid pfaId) => Requested.Add(pfaId);
    }

    [Fact]
    public async Task ReconnectedAccount_StoresTheSameTransactionIdUnderTheNewConsent()
    {
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db);
        connection.ProviderConsentId = "consent-new";
        var account = new BankAccount
        {
            Id = Guid.NewGuid(), BankConnectionId = connection.Id, UserId = connection.UserId,
            ProviderAccountId = "acc-1", LastTransactionsSyncedAtUtc = DateTime.UtcNow.AddDays(-1),
        };
        db.BankAccounts.Add(account);
        db.BankTransactions.Add(new BankTransaction
        {
            Id = Guid.NewGuid(), BankAccountId = account.Id, UserId = connection.UserId,
            ProviderConsentId = "consent-old", ProviderTransactionId = "same-id",
            Amount = 100, Currency = "RON", ImportedAtUtc = DateTime.UtcNow.AddDays(-1),
        });
        await db.SaveChangesAsync();
        var provider = new StubProvider
        {
            Transactions = new BankTransactionsPage(
                [new BankTransactionInfo("same-id", DateOnly.FromDateTime(DateTime.UtcNow), null, 25, "RON", null, null, "{}")], []),
        };

        await new BankAccountSyncService(db, provider).SyncAccountAsync(account, connection, default);

        provider.LastDateFrom.ShouldBe(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-120));
        (await db.BankTransactions.CountAsync()).ShouldBe(2);
        (await db.BankTransactions.SingleAsync(t => t.ProviderConsentId == "consent-new")).Amount.ShouldBe(25);
    }

    [Fact]
    public async Task ConnectionFromAPreviousProvider_IsRetiredInsteadOfProbed()
    {
        await using ApplicationDbContext db = Database();
        BankConnection connection = await AddConnection(db);
        connection.Provider = "Fintable";
        await db.SaveChangesAsync();

        var provider = new StubProvider { OnGetConsent = () => throw new InvalidOperationException("nu se atinge") };

        BankConnectionStatus status = await Finalizer(db, provider).TryFinalizeAsync(connection, default);

        status.ShouldBe(BankConnectionStatus.Revoked);
    }

    private static BankConsentFinalizer Finalizer(ApplicationDbContext db, IBankDataProvider provider) =>
        new(db, provider, new PassThroughProtector(), new BankAccountSyncService(db, provider));

    private static ApplicationDbContext Database() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        new Events());

    private static async Task<BankConnection> AddConnection(
        ApplicationDbContext db,
        DateTime? linkExpiresAtUtc = null)
    {
        var user = new User { Id = Guid.NewGuid(), Email = "sofer@example.test" };
        db.Users.Add(user);

        var connection = new BankConnection
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Provider = "SmartAccounts",
            InstitutionId = "BT",
            InstitutionName = "Banca Transilvania",
            ProviderConsentId = "243990",
            Reference = Guid.NewGuid().ToString("N"),
            Status = BankConnectionStatus.Created,
            LinkExpiresAtUtc = linkExpiresAtUtc ?? DateTime.UtcNow.AddMinutes(30),
            CreatedAtUtc = DateTime.UtcNow,
            MaxHistoricalDays = 120,
        };

        db.BankConnections.Add(connection);
        await db.SaveChangesAsync();
        return connection;
    }

    private sealed class StubProvider : IBankDataProvider
    {
        public Func<BankConsentState>? OnGetConsent { get; init; }

        public BankConsentState Consent { get; init; } = new(null, null);

        public IReadOnlyList<BankAccountDetailsInfo> Accounts { get; init; } = [];

        public BankTransactionsPage Transactions { get; init; } = new([], []);

        public DateOnly? LastDateFrom { get; private set; }

        public DateOnly? LastDateTo { get; private set; }

        public string ProviderName => "SmartAccounts";

        public bool IsConfigured => true;

        public Task<BankConsentState> GetConsentAsync(string bankCode, string consentId, CancellationToken cancellationToken = default) =>
            Task.FromResult(OnGetConsent is null ? Consent : OnGetConsent());

        public Task<IReadOnlyList<BankAccountDetailsInfo>> ListAccountsAsync(
            string bankCode, string consentId, CancellationToken cancellationToken = default) => Task.FromResult(Accounts);

        public Task<BankTransactionsPage> GetTransactionsAsync(
            string bankCode, string consentId, string resourceId, DateOnly? dateFrom, DateOnly? dateTo, CancellationToken cancellationToken = default)
        {
            LastDateFrom = dateFrom;
            LastDateTo = dateTo;
            return Task.FromResult(Transactions);
        }

        public Task<IReadOnlyList<BankInstitutionInfo>> ListInstitutionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BankInstitutionInfo>>([]);

        public Task<BankConsentCreated> CreateConsentAsync(BankConsentRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task DeleteConsentAsync(string bankCode, string consentId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    /// <summary>Testele nu verifică cifrarea; verifică ce se scrie și când.</summary>
    private sealed class PassThroughProtector : ISecretProtector
    {
        public string Protect(string plainText) => plainText;

        public string Unprotect(string protectedText) => protectedText;
    }

    private sealed class Events : IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
