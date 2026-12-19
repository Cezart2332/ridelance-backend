using Domain.Payments;

namespace Application.Abstractions.Services;

/// <summary>
/// Abstracts Stripe operations for testability.
/// </summary>
public interface IStripeService
{
    Task ExpireCheckoutAsync(string sessionId, CancellationToken cancellationToken = default);
    Task ApplySubscriptionCouponAsync(string subscriptionId, string couponId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Oprește imediat un abonament. Folosit la închiderea unui cont: un cont închis nu mai are
    /// voie să fie taxat, iar o anulare „la finalul perioadei” l-ar mai factura o dată.
    /// </summary>
    Task CancelSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default);
    /// <summary>
    /// Creates a Stripe Checkout Session for a one-time payment or subscription.
    /// Returns the session client secret for embedded checkout.
    /// </summary>
#pragma warning disable CA1054 // URIs should not be hardcoded
    Task<string> CreateCheckoutSessionAsync(
        string priceId,
        string mode,           // "payment" or "subscription"
        string successUrl,
        string cancelUrl,
        string? customerEmail,
        string? userId,
        string? metadata,
        IReadOnlyDictionary<string, string>? sessionMetadata = null,
        /// <summary>
        /// Cheie de idempotență trimisă la Stripe: două cereri cu aceeași cheie întorc aceeași
        /// sesiune, deci un dublu-click nu produce două plăți.
        /// </summary>
        string? idempotencyKey = null,
        /// <summary>
        /// Cupon aplicat pe sesiune. Azi doar creditul avansului plătit în onboarding, care se
        /// întoarce ca reducere pe primele facturi ale abonamentului.
        /// </summary>
        string? couponId = null,
        /// <summary>Prețuri adăugate pe aceeași sesiune: opțiunile plătite ale abonamentului.</summary>
        IReadOnlyList<string>? extraPriceIds = null,
        /// <summary>
        /// Codul de reducere scris de client în pagina noastră, deja găsit în Stripe
        /// (<see cref="FindPromotionCodeIdAsync"/>). Se aplică direct pe sesiune.
        /// </summary>
        string? promotionCodeId = null,
        CancellationToken cancellationToken = default);
#pragma warning restore CA1054

    /// <summary>
    /// ID-ul Stripe al unui cod de reducere activ, după textul scris de client. Null dacă nu
    /// există, a expirat sau e oprit.
    /// </summary>
    Task<string?> FindPromotionCodeIdAsync(string code, CancellationToken cancellationToken = default);

    /// <summary>
    /// Aplică un cod de reducere pe o plată deja deschisă. O sesiune Stripe nu-și poate schimba
    /// reducerea, deci se deschide alta, cu aceleași produse și aceeași metadata, iar cea veche se
    /// închide. La orice refuz plata de dinainte rămâne deschisă.
    /// </summary>
    Task<CheckoutDiscountResult> ApplyCheckoutDiscountAsync(
        string clientSecret,
        string code,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves the status and customer details of an existing Stripe Checkout Session.
    /// </summary>
    Task<(string Status, string? CustomerEmail)> GetSessionStatusAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sesiunea de checkout cu starea plății. <c>Status == "complete"</c> spune doar că formularul a
    /// fost trimis; dacă banii au intrat o spune <c>PaymentStatus</c>.
    /// </summary>
    Task<CheckoutSessionPayment> GetSessionPaymentAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// De ce n-a trecut ultima încasare a unei facturi: codul băncii și mesajul Stripe, plus pagina
    /// facturii, de unde clientul o poate plăti singur.
    /// </summary>
    Task<InvoicePaymentFailure> GetInvoicePaymentFailureAsync(string invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Oprește reîncercările automate ale Stripe pe factură (<c>auto_advance = false</c>): de aici
    /// o reîncercăm noi, după <c>SubscriptionPaymentRetry</c>.
    /// </summary>
    Task StopInvoiceAutoRetryAsync(string invoiceId, CancellationToken cancellationToken = default);

    /// <summary>Încearcă încasarea facturii acum, de pe cardul salvat al clientului.</summary>
    Task<InvoiceRetryResult> RetryInvoicePaymentAsync(string invoiceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or retrieves a Stripe Customer for the user.
    /// </summary>
    Task<string> GetOrCreateCustomerAsync(
        string userId,
        string email,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the price ID for a catalog item in whichever Stripe account is configured,
    /// looking it up by lookup key and creating it if the account does not have it yet.
    /// </summary>
    Task<string> ResolvePriceIdAsync(
        StripeCatalogItem item,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a discount code (a Stripe coupon plus the promotion code customers type).
    /// </summary>
    Task<DiscountCode> CreateDiscountCodeAsync(
        NewDiscountCode code,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Aplică reducerea BCR pe un abonament existent: 50 lei pe lună, șase luni.
    /// </summary>
    /// <remarks>
    /// Cuponul e unul singur pentru toți clienții, cu id fix, creat la prima folosire. Se atașează
    /// abonamentului, deci Stripe scade suma de pe facturile următoare și se oprește singur după
    /// cele șase luni — nu avem noi un ceas de urmărit.
    /// </remarks>
    Task ApplyBcrDiscountAsync(
        string stripeSubscriptionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Cuponul cu care avansul din onboarding se întoarce la primul abonament, creat la prima
    /// folosire și regăsit după aceea. Întoarce id-ul, de atașat la sesiunea de checkout.
    /// </summary>
    /// <remarks>
    /// Câte un cupon per plan, fiindcă forma reducerii diferă (vezi
    /// <c>Pricing.OnboardingAdvanceCredit</c>). Id-urile sunt fixe, deci al doilea client îl
    /// regăsește pe primul în loc să umple contul cu duplicate identice.
    /// </remarks>
    Task<string> EnsureAdvanceCreditCouponAsync(
        Pricing.OnboardingAdvanceCredit.Spec spec,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Codurile de reducere din cont, cele noi întâi. Fără cele șterse și fără cele folosite complet,
    /// pe care le șterge jobul.
    /// </summary>
    Task<IReadOnlyList<DiscountCode>> ListDiscountCodesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Enables or disables a discount code.
    /// </summary>
    Task<DiscountCode> SetDiscountCodeActiveAsync(
        string promotionCodeId,
        bool active,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Șterge definitiv un cod de reducere. Cine are deja reducerea pe abonament o păstrează; codul nu
    /// se mai poate folosi și nici recupera. Același text se poate da apoi unui cod nou.
    /// </summary>
    Task DeleteDiscountCodeAsync(string promotionCodeId, CancellationToken cancellationToken = default);

    /// <summary>Șterge codurile care și-au atins numărul maxim de utilizări. Întoarce câte a șters.</summary>
    Task<int> DeleteUsedUpDiscountCodesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Constructs a validated Stripe webhook event from the raw payload.
    /// Returns null if signature is invalid.
    /// </summary>
    Stripe.Event? ConstructWebhookEvent(string payload, string stripeSignatureHeader);
}

/// <summary>
/// O sesiune de checkout, cu ce contează la întoarcerea din plată.
/// </summary>
/// <param name="Status"><c>open</c>, <c>complete</c> sau <c>expired</c> — starea formularului.</param>
/// <param name="PaymentStatus"><c>paid</c>, <c>unpaid</c> sau <c>no_payment_required</c> — starea banilor.</param>
/// <param name="UserId">Contul pentru care a fost deschisă sesiunea, din metadata ei.</param>
public sealed record CheckoutSessionPayment(string Status, string PaymentStatus, string? CustomerEmail, string? UserId)
{
    /// <summary>Formular trimis și bani intrați (sau nimic de încasat).</summary>
    public bool IsPaid => Status == "complete" && PaymentStatus is "paid" or "no_payment_required";
}

public enum CheckoutDiscountOutcome
{
    Applied,

    /// <summary>Codul nu există, a expirat, e oprit sau și-a epuizat utilizările.</summary>
    CodeNotFound,

    /// <summary>Plata are deja o reducere a noastră (avansul din onboarding); Stripe acceptă una singură.</summary>
    AlreadyDiscounted,

    /// <summary>Codul există, dar Stripe nu-l acceptă pe plata asta (sumă minimă, doar clienți noi).</summary>
    NotEligible,

    /// <summary>După reducere rămâne de plată sub minimul Stripe, dar nu zero.</summary>
    AmountTooSmall,

    /// <summary>Plata a fost trimisă sau a expirat între timp.</summary>
    CheckoutClosed,
}

/// <summary>Plata cu reducerea aplicată.</summary>
/// <param name="ClientSecret">Secretul plății noi; null dacă nu s-a aplicat nimic.</param>
/// <param name="AmountTotalBani">Cât se plătește acum, cu reducerea scăzută.</param>
public sealed record CheckoutDiscountResult(CheckoutDiscountOutcome Outcome, string? ClientSecret = null, long? AmountTotalBani = null);

/// <summary>Refuzul ultimei încasări a unei facturi.</summary>
public sealed record InvoicePaymentFailure(string? Code, string? DeclineCode, string? Message, string? HostedInvoicePage);

public enum InvoiceRetryOutcome
{
    /// <summary>Încasată acum, sau era deja plătită (de pildă de client, din pagina facturii).</summary>
    Paid,

    /// <summary>Banca a refuzat. Motivul e în <see cref="InvoiceRetryResult"/>.</summary>
    Declined,

    /// <summary>Factura nu mai e de plătit: anulată sau trecută ca neîncasabilă.</summary>
    NotPayable,
}

public sealed record InvoiceRetryResult(InvoiceRetryOutcome Outcome, string? Code = null, string? DeclineCode = null, string? Message = null);
