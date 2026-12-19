using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Application.Abstractions.Services;
using Domain.Payments;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Checkout;

namespace Infrastructure.Payments;

/// <summary>
/// Stripe service implementation using Stripe.net SDK.
/// </summary>
internal sealed class StripeService : IStripeService
{
    public async Task ExpireCheckoutAsync(string sessionId, CancellationToken cancellationToken = default) =>
        await new SessionService().ExpireAsync(sessionId, cancellationToken: cancellationToken);

    public async Task ApplySubscriptionCouponAsync(string subscriptionId, string couponId, CancellationToken cancellationToken = default) =>
        await new SubscriptionService().UpdateAsync(subscriptionId,
            new SubscriptionUpdateOptions { Discounts = [new SubscriptionDiscountOptions { Coupon = couponId }] },
            new RequestOptions { IdempotencyKey = $"fleet-bcr:{subscriptionId}:{couponId}" }, cancellationToken);

    public async Task CancelSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default) =>
        await new SubscriptionService().CancelAsync(subscriptionId, cancellationToken: cancellationToken);
    /// <summary>
    /// Resolved price IDs, shared across requests because the service itself is scoped.
    /// Keyed by API-key fingerprint so a key swap at runtime cannot serve IDs from the old account.
    /// </summary>
    private static readonly ConcurrentDictionary<string, string> PriceIdCache = new(StringComparer.Ordinal);

    private readonly ILogger<StripeService> _logger;
    private readonly string _webhookSecret;
    private readonly string _apiKeyFingerprint;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly string? _baseUrl;

    public StripeService(
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<StripeService> logger,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
        _baseUrl = configuration["App:BaseUrl"];

        string apiKey = configuration["Stripe:SecretKey"]
            ?? Environment.GetEnvironmentVariable("Stripe__SecretKey")
            ?? throw new InvalidOperationException("Stripe SecretKey is not configured.");

        _webhookSecret = configuration["Stripe:WebhookSecret"]
            ?? Environment.GetEnvironmentVariable("Stripe__WebhookSecret")
            ?? string.Empty;

        // The webhook endpoint is anonymous, so without signature verification anyone could POST a
        // forged checkout.session.completed and grant themselves a subscription. Only dev may skip it.
        if (string.IsNullOrEmpty(_webhookSecret) && !environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "Stripe WebhookSecret is not configured. It is required outside Development, " +
                "otherwise webhook signatures cannot be verified.");
        }

        _apiKeyFingerprint = Fingerprint(apiKey);

        StripeConfiguration.ApiKey = apiKey;
    }

    public async Task<string> CreateCheckoutSessionAsync(
        string priceId,
        string mode,
        string successUrl,
        string cancelUrl,
        string? customerEmail,
        string? userId,
        string? metadata,
        IReadOnlyDictionary<string, string>? sessionMetadata = null,
        string? idempotencyKey = null,
        string? couponId = null,
        IReadOnlyList<string>? extraPriceIds = null,
        string? promotionCodeId = null,
        CancellationToken cancellationToken = default)
    {
        var meta = new Dictionary<string, string>
        {
            ["userId"] = userId ?? string.Empty,
            ["customMetadata"] = metadata ?? string.Empty,
        };

        if (sessionMetadata is not null)
        {
            foreach (KeyValuePair<string, string> entry in sessionMetadata)
            {
                meta[entry.Key] = entry.Value;
            }
        }

        string returnUrl = CheckoutReturn.Url(successUrl.Replace("{{CHECKOUT_SESSION_ID}}", "{CHECKOUT_SESSION_ID}"), _baseUrl);
        // Onboardingul flotei și opțiunile plătite ale unui anunț rămân în pagină: plata se încheie
        // într-un dialog, care reîncarcă singur starea, fără o redirecționare care ar pierde contextul.
        // La fel în aplicația mobilă: aplicația merge singură mai departe (vezi CheckoutReturn).
        string? redirect = CheckoutReturn.StaysOnPage(sessionMetadata, CheckoutReturn.IsNativeApp(_httpContextAccessor?.HttpContext)) ? "if_required" : null;

        SessionCreateOptions options = CheckoutOptions(
            // Planul, apoi opțiunile plătite: același abonament Stripe, deci aceeași facturare și
            // aceeași anulare.
            [
                new SessionLineItemOptions { Price = priceId, Quantity = 1 },
                .. (extraPriceIds ?? []).Select(extra => new SessionLineItemOptions { Price = extra, Quantity = 1 }),
            ],
            mode, returnUrl, redirect, customerEmail, meta, couponId, promotionCodeId);

        var service = new SessionService();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return (await service.CreateAsync(options, cancellationToken: cancellationToken)).ClientSecret;
        }

        // Stripe refuză aceeași cheie cu alți parametri. Aceeași plată pornită pe site și în aplicație
        // are altă adresă de întoarcere, deci e altă sesiune, nu o eroare.
        string key = $"{idempotencyKey}:{Fingerprint($"{returnUrl}|{redirect}|{couponId}|{promotionCodeId}")}";
        Session session = await service.CreateAsync(options, new RequestOptions { IdempotencyKey = key }, cancellationToken);

        // Cheia întoarce răspunsul de atunci și după ce sesiunea s-a închis (de pildă, înlocuită de
        // una cu reducere): o sesiune expirată nu se mai poate plăti, deci se deschide alta.
        Session current = await service.GetAsync(session.Id, cancellationToken: cancellationToken);
        if (current.Status == "expired")
        {
            session = await service.CreateAsync(options, cancellationToken: cancellationToken);
        }

        return session.ClientSecret;
    }

    /// <summary>Parametrii comuni ai oricărei plăți: la pornire și la înlocuirea ei cu una redusă.</summary>
    private static SessionCreateOptions CheckoutOptions(
        List<SessionLineItemOptions> lineItems,
        string mode,
        string returnUrl,
        string? redirectOnCompletion,
        string? customerEmail,
        Dictionary<string, string> metadata,
        string? couponId,
        string? promotionCodeId)
    {
        var options = new SessionCreateOptions
        {
            PaymentMethodTypes = ["card"],
            // „card" singur nu scoate Link: Checkout îl afișează oricum, ca portofel peste card,
            // și plătește dintr-un click cu un card salvat la alt comerciant. Se oprește explicit.
            WalletOptions = new SessionWalletOptionsOptions
            {
                Link = new SessionWalletOptionsLinkOptions { Display = "never" },
            },
            LineItems = lineItems,
            Mode = mode, // "payment" or "subscription"
            UiMode = "embedded_page",
            // Stripe refuză o sesiune care are și o reducere aplicată, și câmp de cod promoțional.
            // Cuponul nostru sau codul scris deja în pagină e reducerea — nu mai cerem altul.
            AllowPromotionCodes = couponId is null && promotionCodeId is null ? true : null,
            Discounts = SessionDiscounts(couponId, promotionCodeId),
            ReturnUrl = returnUrl,
            RedirectOnCompletion = redirectOnCompletion,
            CustomerEmail = customerEmail,
            Metadata = metadata,
        };

        // For subscriptions: add billing_cycle_anchor to Monday 15:00 Romania time
        if (mode == "subscription" && metadata.GetValueOrDefault("customMetadata") is { Length: > 0 } customMetadata)
        {
            long? anchor = TryParseBillingAnchor(customMetadata);
            if (anchor.HasValue)
            {
                options.SubscriptionData = new SessionSubscriptionDataOptions
                {
                    BillingCycleAnchor = DateTimeOffset.FromUnixTimeSeconds(anchor.Value).UtcDateTime,
                    ProrationBehavior = "none",
                };
            }
        }

        return options;
    }

    public async Task<CheckoutDiscountResult> ApplyCheckoutDiscountAsync(
        string clientSecret,
        string code,
        CancellationToken cancellationToken = default)
    {
        string sessionId = clientSecret.Split("_secret_", StringSplitOptions.None)[0];
        if (!sessionId.StartsWith("cs_", StringComparison.Ordinal))
        {
            return new CheckoutDiscountResult(CheckoutDiscountOutcome.CheckoutClosed);
        }

        var service = new SessionService();
        Session session;
        try
        {
            session = await service.GetAsync(sessionId, new SessionGetOptions { Expand = ["line_items"] }, cancellationToken: cancellationToken);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new CheckoutDiscountResult(CheckoutDiscountOutcome.CheckoutClosed);
        }

        if (session.Status != "open" || session.ClientSecret is not null && session.ClientSecret != clientSecret)
        {
            return new CheckoutDiscountResult(CheckoutDiscountOutcome.CheckoutClosed);
        }

        // Un cod pus mai devreme se poate înlocui; cuponul nostru (avansul deja plătit), nu.
        if (session.Discounts?.Any(d => d.PromotionCodeId is null && d.CouponId is not null) == true)
        {
            return new CheckoutDiscountResult(CheckoutDiscountOutcome.AlreadyDiscounted);
        }

        string? promotionCodeId = await FindPromotionCodeIdAsync(code, cancellationToken);
        if (promotionCodeId is null)
        {
            return new CheckoutDiscountResult(CheckoutDiscountOutcome.CodeNotFound);
        }

        SessionCreateOptions options = CheckoutOptions(
            [.. session.LineItems.Data.Select(item => new SessionLineItemOptions { Price = item.Price.Id, Quantity = item.Quantity })],
            session.Mode,
            session.ReturnUrl,
            session.RedirectOnCompletion,
            session.CustomerEmail,
            new Dictionary<string, string>(session.Metadata ?? []),
            couponId: null,
            promotionCodeId);

        Session discounted;
        try
        {
            discounted = await service.CreateAsync(options, cancellationToken: cancellationToken);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.BadRequest)
        {
            _logger.LogWarning(ex, "Stripe a refuzat codul de reducere pe sesiunea {SessionId}.", sessionId);
            return new CheckoutDiscountResult(
                ex.StripeError?.Code == "amount_too_small" ? CheckoutDiscountOutcome.AmountTooSmall : CheckoutDiscountOutcome.NotEligible);
        }

        // La abonamente Stripe poate deschide sesiunea și refuza abia plata: o oprim de aici.
        if (discounted.AmountTotal is { } total && Pricing.IsBelowStripeMinimum(total))
        {
            await ExpireCheckoutAsync(discounted.Id, cancellationToken);
            return new CheckoutDiscountResult(CheckoutDiscountOutcome.AmountTooSmall);
        }

        try
        {
            await ExpireCheckoutAsync(sessionId, cancellationToken);
        }
        catch (StripeException ex)
        {
            // Plata veche tocmai a fost trimisă: două plăți deschise ar însemna două încasări.
            _logger.LogWarning(ex, "Sesiunea {SessionId} nu s-a putut închide la aplicarea codului; se închide cea redusă.", sessionId);
            await ExpireCheckoutAsync(discounted.Id, cancellationToken);
            return new CheckoutDiscountResult(CheckoutDiscountOutcome.CheckoutClosed);
        }

        return new CheckoutDiscountResult(CheckoutDiscountOutcome.Applied, discounted.ClientSecret, discounted.AmountTotal);
    }

    public async Task<(string Status, string? CustomerEmail)> GetSessionStatusAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var service = new SessionService();
        Session session = await service.GetAsync(sessionId, cancellationToken: cancellationToken);
        return (session.Status, session.CustomerDetails?.Email);
    }

    public async Task<CheckoutSessionPayment> GetSessionPaymentAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        Session session = await new SessionService().GetAsync(sessionId, cancellationToken: cancellationToken);
        return new CheckoutSessionPayment(
            session.Status,
            session.PaymentStatus,
            session.CustomerDetails?.Email,
            session.Metadata?.GetValueOrDefault("userId"));
    }

    public async Task<InvoicePaymentFailure> GetInvoicePaymentFailureAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        Invoice invoice = await new InvoiceService().GetAsync(invoiceId, cancellationToken: cancellationToken);

        // Din API-ul „basil” încoace factura nu mai poartă PaymentIntent-ul: plățile ei stau separat.
        StripeList<InvoicePayment> payments = await new InvoicePaymentService().ListAsync(
            new InvoicePaymentListOptions { Invoice = invoiceId, Limit = 10 },
            cancellationToken: cancellationToken);
        string? paymentIntentId = payments.Data
            .OrderByDescending(p => p.Created)
            .Select(p => p.Payment?.PaymentIntentId)
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));

        if (paymentIntentId is null)
        {
            return new InvoicePaymentFailure(null, null, null, invoice.HostedInvoiceUrl);
        }

        PaymentIntent intent = await new PaymentIntentService().GetAsync(paymentIntentId, cancellationToken: cancellationToken);
        StripeError? error = intent.LastPaymentError;
        return new InvoicePaymentFailure(error?.Code, error?.DeclineCode, error?.Message, invoice.HostedInvoiceUrl);
    }

    public async Task StopInvoiceAutoRetryAsync(string invoiceId, CancellationToken cancellationToken = default) =>
        await new InvoiceService().UpdateAsync(invoiceId, new InvoiceUpdateOptions { AutoAdvance = false }, cancellationToken: cancellationToken);

    public async Task<InvoiceRetryResult> RetryInvoicePaymentAsync(string invoiceId, CancellationToken cancellationToken = default)
    {
        var invoices = new InvoiceService();
        Invoice invoice = await invoices.GetAsync(invoiceId, cancellationToken: cancellationToken);
        switch (invoice.Status)
        {
            case "paid":
                return new InvoiceRetryResult(InvoiceRetryOutcome.Paid);
            case "void":
            case "uncollectible":
                return new InvoiceRetryResult(InvoiceRetryOutcome.NotPayable);
        }

        try
        {
            Invoice paid = await invoices.PayAsync(
                invoiceId,
                new InvoicePayOptions { OffSession = true },
                // O cheie per factură și încercare: un timeout urmat de o reluare nu taxează de două ori.
                new RequestOptions { IdempotencyKey = $"invoice-retry:{invoiceId}:{invoice.AttemptCount}" },
                cancellationToken);
            return paid.Status == "paid"
                ? new InvoiceRetryResult(InvoiceRetryOutcome.Paid)
                : new InvoiceRetryResult(InvoiceRetryOutcome.Declined, Message: $"Factura a rămas „{paid.Status}”.");
        }
        catch (StripeException ex) when (ex.StripeError?.Type == "card_error")
        {
            return new InvoiceRetryResult(InvoiceRetryOutcome.Declined, ex.StripeError.Code, ex.StripeError.DeclineCode, ex.StripeError.Message);
        }
    }

    public async Task<string> GetOrCreateCustomerAsync(
        string userId,
        string email,
        CancellationToken cancellationToken = default)
    {
        var service = new CustomerService();

        // Search for existing customer with this userId in metadata
        var searchOptions = new CustomerSearchOptions
        {
            Query = $"metadata['userId']:'{userId}'",
        };
        StripeSearchResult<Customer> existing = await service.SearchAsync(searchOptions, cancellationToken: cancellationToken);

        if (existing.Data.Count > 0)
        {
            return existing.Data[0].Id;
        }

        var createOptions = new CustomerCreateOptions
        {
            Email = email,
            Metadata = new Dictionary<string, string> { ["userId"] = userId },
        };

        Customer customer = await service.CreateAsync(createOptions, cancellationToken: cancellationToken);
        return customer.Id;
    }

    public async Task<string> ResolvePriceIdAsync(
        StripeCatalogItem item,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        string cacheKey = $"{_apiKeyFingerprint}:{item.LookupKey}";
        if (PriceIdCache.TryGetValue(cacheKey, out string? cachedPriceId))
        {
            return cachedPriceId;
        }

        var priceService = new PriceService();
        StripeList<Price> existingPrices = await priceService.ListAsync(
            new PriceListOptions
            {
                Active = true,
                Limit = 1,
                LookupKeys = [item.LookupKey],
            },
            cancellationToken: cancellationToken);

        Price? price = existingPrices.Data.FirstOrDefault();

        if (price is null)
        {
            price = await CreatePriceAsync(priceService, item, cancellationToken);
        }
        else
        {
            WarnIfOutOfSync(item, price);
        }

        PriceIdCache[cacheKey] = price.Id;
        return price.Id;
    }

    private static Task<Price> CreatePriceAsync(
        PriceService priceService,
        StripeCatalogItem item,
        CancellationToken cancellationToken)
    {
        var priceMetadata = new Dictionary<string, string>(item.Metadata)
        {
            ["lookupKey"] = item.LookupKey,
        };

        var options = new PriceCreateOptions
        {
            Currency = item.Currency,
            UnitAmount = item.UnitAmountBani,
            LookupKey = item.LookupKey,
            ProductData = new PriceProductDataOptions
            {
                Name = item.ProductName,
                Metadata = priceMetadata,
            },
            Metadata = priceMetadata,
        };

        if (item.Interval is not null)
        {
            options.Recurring = new PriceRecurringOptions { Interval = item.Interval };
        }

        return priceService.CreateAsync(options, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// The Stripe account decides what is actually charged; a price cannot be edited after creation.
    /// If it no longer matches the catalog, the amount in code is silently not in effect —
    /// the fix is a new lookup key, so this is worth shouting about.
    /// </summary>
    private void WarnIfOutOfSync(StripeCatalogItem item, Price price)
    {
        string? existingInterval = price.Recurring?.Interval;

        bool matches = price.UnitAmount == item.UnitAmountBani
            && string.Equals(price.Currency, item.Currency, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existingInterval, item.Interval, StringComparison.OrdinalIgnoreCase);

        if (matches)
        {
            return;
        }

        _logger.LogWarning(
            "Stripe price {PriceId} for lookup key {LookupKey} does not match the catalog: " +
            "account charges {ExistingAmount} {ExistingCurrency} ({ExistingInterval}), " +
            "catalog says {CatalogAmount} {CatalogCurrency} ({CatalogInterval}). " +
            "Prices are immutable — change the lookup key to apply a new amount.",
            price.Id,
            item.LookupKey,
            price.UnitAmount?.ToString(CultureInfo.InvariantCulture) ?? "n/a",
            price.Currency,
            existingInterval ?? "one-time",
            item.UnitAmountBani,
            item.Currency,
            item.Interval ?? "one-time");
    }

    /// <summary>
    /// Short SHA-256 prefix of the secret key, used only to scope the price cache to one account.
    /// Never logged, never returned — it must not become a way to leak the key.
    /// </summary>
    private static string Fingerprint(string apiKey)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
        return Convert.ToHexString(hash, 0, 8);
    }

    public async Task ApplyBcrDiscountAsync(
        string stripeSubscriptionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stripeSubscriptionId);

        string couponId = await EnsureBcrCouponAsync(cancellationToken);

        await new SubscriptionService().UpdateAsync(
            stripeSubscriptionId,
            new SubscriptionUpdateOptions
            {
                Discounts = [new SubscriptionDiscountOptions { Coupon = couponId }],
            },
            cancellationToken: cancellationToken);
    }

    /// <summary>Cuponul BCR: 50 lei pe lună, șase luni. Aceeași creare cu id fix ca restul.</summary>
    private static Task<string> EnsureBcrCouponAsync(CancellationToken cancellationToken) =>
        EnsureCouponAsync(
            Pricing.BcrDiscount.StripeCouponId,
            "RIDElance — cont BCR",
            Pricing.BcrDiscount.MonthlyBani,
            Pricing.BcrDiscount.Months,
            cancellationToken);

    public Task<string> EnsureAdvanceCreditCouponAsync(
        Pricing.OnboardingAdvanceCredit.Spec spec,
        CancellationToken cancellationToken = default) =>
        EnsureCouponAsync(
            spec.CouponId,
            spec.Name,
            spec.AmountOffBani,
            // „once" și „repeating cu o lună" nu sunt același lucru la Stripe pe abonamente: prima
            // se consumă pe orice factură, a doua e legată de ciclul de facturare. Pentru o singură
            // lună vrem prima; pentru două, a doua.
            spec.Months <= 1 ? null : spec.Months,
            cancellationToken);

    /// <summary>
    /// Cuponul cu id fix, creat o singură dată. A doua folosire îl regăsește în loc să facă un
    /// duplicat. <paramref name="durationInMonths"/> null înseamnă „o singură factură".
    /// </summary>
    private static async Task<string> EnsureCouponAsync(
        string couponId,
        string name,
        long amountOffBani,
        int? durationInMonths,
        CancellationToken cancellationToken)
    {
        var coupons = new CouponService();

        try
        {
            Coupon existing = await coupons.GetAsync(couponId, cancellationToken: cancellationToken);
            return existing.Id;
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Prima folosire din contul ăsta Stripe. Orice altă eroare urcă mai departe: dacă
            // Stripe e căzut sau cheia e greșită, checkoutul trebuie să eșueze zgomotos, nu să
            // trimită clientul la plata întreagă a unei luni pe care a plătit-o deja.
        }

        Coupon created = await coupons.CreateAsync(
            new CouponCreateOptions
            {
                Id = couponId,
                Name = name,
                AmountOff = amountOffBani,
                Currency = "ron",
                Duration = durationInMonths is null ? "once" : "repeating",
                DurationInMonths = durationInMonths,
            },
            cancellationToken: cancellationToken);

        return created.Id;
    }

    public async Task<DiscountCode> CreateDiscountCodeAsync(
        NewDiscountCode code,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(code);

        var couponOptions = new CouponCreateOptions
        {
            Name = code.Code,
            // "once" only discounts the first invoice of a subscription; "forever" discounts every one.
            // One-time payments are unaffected by this choice.
            Duration = code.AppliesToAllPayments ? "forever" : "once",
        };

        if (code.PercentOff.HasValue)
        {
            couponOptions.PercentOff = code.PercentOff.Value;
        }
        else
        {
            couponOptions.AmountOff = code.AmountOffBani;
            couponOptions.Currency = "ron";
        }

        Coupon coupon = await new CouponService().CreateAsync(couponOptions, cancellationToken: cancellationToken);

        var promotionOptions = new PromotionCodeCreateOptions
        {
            Promotion = new PromotionCodePromotionOptions
            {
                Type = "coupon",
                Coupon = coupon.Id,
            },
            Code = code.Code,
            MaxRedemptions = code.MaxRedemptions,
            ExpiresAt = code.ExpiresAtUtc,
        };

        PromotionCode promotionCode = await new PromotionCodeService()
            .CreateAsync(promotionOptions, cancellationToken: cancellationToken);

        return ToDiscountCode(promotionCode, coupon);
    }

    private static List<SessionDiscountOptions>? SessionDiscounts(string? couponId, string? promotionCodeId)
    {
        if (couponId is not null)
        {
            return [new SessionDiscountOptions { Coupon = couponId }];
        }

        return promotionCodeId is null ? null : [new SessionDiscountOptions { PromotionCode = promotionCodeId }];
    }

    public async Task<string?> FindPromotionCodeIdAsync(string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        StripeList<PromotionCode> codes = await new PromotionCodeService().ListAsync(
            new PromotionCodeListOptions { Code = code.Trim(), Active = true, Limit = 1 },
            cancellationToken: cancellationToken);

        PromotionCode? found = codes.Data.FirstOrDefault();
        return found is null || found.ExpiresAt is DateTime expires && expires <= DateTime.UtcNow ? null : found.Id;
    }

    public async Task<IReadOnlyList<DiscountCode>> ListDiscountCodesAsync(
        CancellationToken cancellationToken = default)
    {
        // Toate paginile: codurile șterse rămân la Stripe ca istoric și ar împinge afară unele folosite.
        var visible = new List<DiscountCode>();
        var options = new PromotionCodeListOptions { Limit = 100, Expand = ["data.promotion.coupon"] };
        await foreach (PromotionCode code in new PromotionCodeService().ListAutoPagingAsync(options, cancellationToken: cancellationToken))
        {
            if (!IsDeleted(code) && !IsUsedUp(code))
            {
                visible.Add(ToDiscountCode(code, code.Promotion?.Coupon));
            }
        }

        return visible;
    }

    /// <summary>
    /// Stripe nu șterge codul, doar cuponul din spatele lui; codul rămâne arhivat. Semnul ăsta îl scoate
    /// din lista noastră.
    /// </summary>
    private const string DeletedMark = "ridelance_deleted";

    /// <summary>Cupoanele noastre fixe (avansul, BCR): nu țin de un cod și nu se șterg.</summary>
    private const string OwnCouponPrefix = "ridelance";

    private static bool IsDeleted(PromotionCode code) => code.Metadata?.ContainsKey(DeletedMark) == true;

    private static bool IsUsedUp(PromotionCode code) => code.MaxRedemptions is { } max && code.TimesRedeemed >= max;

    public async Task DeleteDiscountCodeAsync(string promotionCodeId, CancellationToken cancellationToken = default)
    {
        // Întâi oprit și ascuns: dacă pasul următor cade, codul tot nu se mai poate folosi.
        var codes = new PromotionCodeService();
        PromotionCode code = await codes.UpdateAsync(
            promotionCodeId,
            new PromotionCodeUpdateOptions { Active = false, Metadata = new Dictionary<string, string> { [DeletedMark] = "true" } },
            cancellationToken: cancellationToken);

        string? couponId = code.Promotion?.CouponId;
        if (couponId is null || couponId.StartsWith(OwnCouponPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Un cupon făcut în Stripe poate avea mai multe coduri: ștergerea lui le-ar opri pe toate.
        StripeList<PromotionCode> siblings = await codes.ListAsync(
            new PromotionCodeListOptions { Coupon = couponId, Limit = 100 },
            cancellationToken: cancellationToken);
        if (siblings.Data.Any(other => other.Id != promotionCodeId && !IsDeleted(other)))
        {
            return;
        }

        try
        {
            await new CouponService().DeleteAsync(couponId, cancellationToken: cancellationToken);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Deja șters.
        }
    }

    public async Task<int> DeleteUsedUpDiscountCodesAsync(CancellationToken cancellationToken = default)
    {
        var usedUp = new List<PromotionCode>();
        await foreach (PromotionCode code in new PromotionCodeService().ListAutoPagingAsync(new PromotionCodeListOptions { Limit = 100 }, cancellationToken: cancellationToken))
        {
            if (!IsDeleted(code) && IsUsedUp(code))
            {
                usedUp.Add(code);
            }
        }

        int deleted = 0;
        foreach (PromotionCode code in usedUp)
        {
            try
            {
                await DeleteDiscountCodeAsync(code.Id, cancellationToken);
                deleted++;
            }
            catch (StripeException ex)
            {
                // Unul căzut nu le ține pe loc pe celelalte; se reia la rularea următoare.
                _logger.LogWarning(ex, "Codul de reducere {Code}, folosit complet, nu s-a putut șterge.", code.Code);
            }
        }

        return deleted;
    }

    public async Task<DiscountCode> SetDiscountCodeActiveAsync(
        string promotionCodeId,
        bool active,
        CancellationToken cancellationToken = default)
    {
        PromotionCode promotionCode = await new PromotionCodeService().UpdateAsync(
            promotionCodeId,
            new PromotionCodeUpdateOptions
            {
                Active = active,
                Expand = ["promotion.coupon"],
            },
            cancellationToken: cancellationToken);

        return ToDiscountCode(promotionCode, promotionCode.Promotion?.Coupon);
    }

    private static DiscountCode ToDiscountCode(PromotionCode promotionCode, Coupon? coupon) =>
        new(
            promotionCode.Id,
            promotionCode.Code,
            coupon?.AmountOff,
            coupon?.PercentOff,
            coupon?.Currency,
            promotionCode.MaxRedemptions,
            promotionCode.TimesRedeemed,
            promotionCode.Active,
            string.Equals(coupon?.Duration, "forever", StringComparison.OrdinalIgnoreCase),
            promotionCode.ExpiresAt,
            promotionCode.Created);

    public Stripe.Event? ConstructWebhookEvent(string payload, string stripeSignatureHeader)
    {
        if (string.IsNullOrEmpty(_webhookSecret))
        {
            // Development only — the constructor refuses to start without a secret anywhere else.
            _logger.LogWarning("Stripe webhook signature verification is skipped: no webhook secret configured.");
            return EventUtility.ParseEvent(payload, throwOnApiVersionMismatch: false);
        }

        try
        {
            return EventUtility.ConstructEvent(payload, stripeSignatureHeader, _webhookSecret, throwOnApiVersionMismatch: false);
        }
        catch (StripeException ex)
        {
            _logger.LogWarning(ex, "Stripe webhook signature verification failed.");
            return null;
        }
    }

    /// <summary>
    /// Parses a Unix timestamp from the metadata string "billingAnchor:{timestamp}".
    /// </summary>
    private static long? TryParseBillingAnchor(string metadata)
    {
        // Metadata format: "plan:solo|billingAnchor:12345678" or "plan:solo"
        if (string.IsNullOrEmpty(metadata))
        {
            return null;
        }

        string[] parts = metadata.Split('|');
        foreach (string part in parts)
        {
            const string prefix = "billingAnchor:";
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(part[prefix.Length..], out long ts))
            {
                return ts;
            }
        }

        return null;
    }
}
