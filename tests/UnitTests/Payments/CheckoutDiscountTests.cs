using System.Net;
using System.Text;
using Application.Abstractions.Services;
using Application.Admin.Discounts;
using Application.Payments.ApplyCheckoutDiscount;
using Domain.Payments;
using Infrastructure.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SharedKernel;
using Shouldly;
using Stripe;
using Xunit;

namespace UnitTests.Payments;

/// <summary>
/// Codul de reducere din ecranul de plată. Se verifică cererile care pleacă efectiv la Stripe: aceleași
/// produse și aceeași metadata pe plata redusă, iar cea veche închisă, ca să nu se încaseze de două ori.
/// </summary>
[Collection("Stripe")]
public sealed class CheckoutDiscountTests : IDisposable
{
    private const string Secret = "cs_test_old_secret_abc";
    private readonly FakeStripe _stripe = new();
    private readonly HttpClient _http;

    public CheckoutDiscountTests() => _http = new HttpClient(_stripe);

    public void Dispose()
    {
        StripeConfiguration.StripeClient = null;
        _http.Dispose();
        _stripe.Dispose();
    }

    [Fact]
    public async Task TheDiscountedPaymentKeepsEverythingAndClosesTheOldOne()
    {
        CheckoutDiscountResult result = await Service().ApplyCheckoutDiscountAsync(Secret, "ride20");

        result.ShouldBe(new CheckoutDiscountResult(CheckoutDiscountOutcome.Applied, "cs_test_new_secret_xyz", 23920));
        string created = _stripe.Body("POST", "/v1/checkout/sessions");
        created.ShouldContain("discounts[0][promotion_code]=promo_1");
        created.ShouldContain("line_items[0][price]=price_plan");
        created.ShouldContain("line_items[1][price]=price_addon");
        created.ShouldContain("mode=subscription");
        created.ShouldContain("metadata[customMetadata]=plan:pfa-full|cycle:Monthly");
        created.ShouldContain("metadata[userId]=u1");
        created.ShouldContain("return_url=https://ridelance.ro/app/dashboard?session_id={CHECKOUT_SESSION_ID}");
        created.ShouldContain("redirect_on_completion=if_required");
        created.ShouldContain("customer_email=ana@example.test");
        // Stripe refuză o sesiune cu reducere aplicată și câmp de cod în același timp.
        created.ShouldNotContain("allow_promotion_codes");
        _stripe.Requests[^1].ShouldBe("POST /v1/checkout/sessions/cs_test_old/expire");
    }

    [Fact]
    public async Task AnUnknownCodeLeavesTheOpenPaymentAlone()
    {
        _stripe.PromotionCodes = """{"object":"list","data":[]}""";

        (await Service().ApplyCheckoutDiscountAsync(Secret, "NUEXISTA")).Outcome.ShouldBe(CheckoutDiscountOutcome.CodeNotFound);

        _stripe.Requests.ShouldNotContain(r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheAdvanceCreditIsNotReplacedByACode()
    {
        _stripe.Discounts = """[{"coupon":"ridelance_avans_pfafull_299ron_1m","promotion_code":null}]""";

        (await Service().ApplyCheckoutDiscountAsync(Secret, "RIDE20")).Outcome.ShouldBe(CheckoutDiscountOutcome.AlreadyDiscounted);

        _stripe.Requests.ShouldNotContain(r => r.StartsWith("POST", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACodeAlreadyAppliedCanBeReplaced()
    {
        _stripe.Discounts = """[{"coupon":null,"promotion_code":"promo_old"}]""";

        (await Service().ApplyCheckoutDiscountAsync(Secret, "RIDE20")).Outcome.ShouldBe(CheckoutDiscountOutcome.Applied);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("expired")]
    public async Task AClosedPaymentCannotBeDiscounted(string status)
    {
        _stripe.Status = status;

        (await Service().ApplyCheckoutDiscountAsync(Secret, "RIDE20")).Outcome.ShouldBe(CheckoutDiscountOutcome.CheckoutClosed);
    }

    [Fact]
    public async Task TheSecretMustBeTheOneOfThePayment()
    {
        (await Service().ApplyCheckoutDiscountAsync("cs_test_old_secret_ghicit", "RIDE20")).Outcome.ShouldBe(CheckoutDiscountOutcome.CheckoutClosed);
        (await Service().ApplyCheckoutDiscountAsync("altceva", "RIDE20")).Outcome.ShouldBe(CheckoutDiscountOutcome.CheckoutClosed);
    }

    [Fact]
    public async Task ACodeRefusedByStripeLeavesTheOpenPaymentAlone()
    {
        _stripe.RefuseCreate = true;

        (await Service().ApplyCheckoutDiscountAsync(Secret, "RIDE20")).Outcome.ShouldBe(CheckoutDiscountOutcome.NotEligible);

        _stripe.Requests.ShouldNotContain(r => r.EndsWith("/expire", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACodeThatLeavesOneLeuIsExplained_AndTheOpenPaymentStays()
    {
        _stripe.NewAmount = 100;

        (await Service().ApplyCheckoutDiscountAsync(Secret, "TEST")).Outcome.ShouldBe(CheckoutDiscountOutcome.AmountTooSmall);

        _stripe.Requests.ShouldNotContain("POST /v1/checkout/sessions/cs_test_old/expire");
        _stripe.Requests[^1].ShouldBe("POST /v1/checkout/sessions/cs_test_new/expire");
    }

    [Fact]
    public async Task AFreePaymentIsAllowed()
    {
        _stripe.NewAmount = 0;

        (await Service().ApplyCheckoutDiscountAsync(Secret, "GRATIS")).ShouldBe(new(CheckoutDiscountOutcome.Applied, "cs_test_new_secret_xyz", 0));
    }

    [Theory]
    [InlineData(29_800, false)]
    [InlineData(29_701, false)]
    [InlineData(29_700, true)]
    [InlineData(29_600, true)]
    [InlineData(29_900, true)]
    [InlineData(13_800, false)]
    public async Task TheAdminCannotCreateACodeStripeWouldAlwaysRefuse(long offBani, bool created)
    {
        Result<DiscountCode> result = await new CreateDiscountCodeCommandHandler(Service())
            .Handle(new("RIDE98", offBani, null, 1, false, null), default);

        result.IsSuccess.ShouldBe(created);
        if (!created)
        {
            result.Error.Code.ShouldBe("Discount.BelowStripeMinimum");
            _stripe.Requests.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task IfTheOldPaymentWasJustSentTheDiscountedOneIsClosed()
    {
        _stripe.RefuseExpireOf = "cs_test_old";

        (await Service().ApplyCheckoutDiscountAsync(Secret, "RIDE20")).Outcome.ShouldBe(CheckoutDiscountOutcome.CheckoutClosed);

        _stripe.Requests[^1].ShouldBe("POST /v1/checkout/sessions/cs_test_new/expire");
    }

    [Fact]
    public async Task TheSamePaymentFromTheSiteAndFromTheAppDoesNotShareTheStripeKey()
    {
        StripeService service = Service();
        await Create(service, "https://ridelance.ro/ok");
        await Create(service, "https://ridelance.ro/ok");
        await Create(service, "https://localhost/ok");

        _stripe.Keys.Count.ShouldBe(3);
        _stripe.Keys[0].ShouldBe(_stripe.Keys[1]);
        _stripe.Keys[2].ShouldNotBe(_stripe.Keys[0]);
    }

    [Fact]
    public async Task AnExpiredPaymentReturnedByTheKeyIsOpenedAgain()
    {
        _stripe.Status = "expired";

        await Create(Service(), "https://ridelance.ro/ok");

        _stripe.Requests.Count(r => r == "POST /v1/checkout/sessions").ShouldBe(2);
    }

    [Theory]
    [InlineData("ride20", "cs_x_secret_y", "Checkout.DiscountCodeInvalid")]
    [InlineData(" ", "cs_x_secret_y", "Checkout.DiscountCodeMissing")]
    [InlineData("ride20", "", "Checkout.Closed")]
    public async Task TheClientIsToldWhyTheCodeDoesNotWork(string code, string secret, string expected)
    {
        _stripe.PromotionCodes = """{"object":"list","data":[]}""";
        _stripe.ClientSecret = "cs_x_secret_y";

        Result<DiscountedCheckout> result = await new ApplyCheckoutDiscountCommandHandler(Service()).Handle(new(secret, code), default);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(expected);
    }

    private static Task<string> Create(StripeService service, string success) =>
        service.CreateCheckoutSessionAsync("price_plan", "payment", success, success, "ana@example.test", "u1", "plan:infiintare_pfa", idempotencyKey: "infiintare:1");

    private StripeService Service()
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = "sk_test_unit",
            ["Stripe:WebhookSecret"] = "whsec_unit",
            ["App:BaseUrl"] = "https://ridelance.ro",
        }).Build();
        var service = new StripeService(configuration, new TestEnvironment(), NullLogger<StripeService>.Instance);
        // După constructor: acesta pune cheia, iar clientul de test trebuie să rămână cel folosit.
        StripeConfiguration.StripeClient = new StripeClient("sk_test_unit", httpClient: new SystemNetHttpClient(_http, maxNetworkRetries: 0));
        return service;
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "UnitTests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FakeStripe : HttpMessageHandler
    {
        private readonly List<(string Request, string Body)> _bodies = [];

        public List<string> Requests { get; } = [];
        public List<string> Keys { get; } = [];
        public string Status { get; set; } = "open";
        public string ClientSecret { get; set; } = Secret;
        public string Discounts { get; set; } = "[]";
        public string PromotionCodes { get; set; } = """{"object":"list","data":[{"id":"promo_1","object":"promotion_code","code":"RIDE20","active":true}]}""";
        public bool RefuseCreate { get; set; }
        public string? RefuseExpireOf { get; set; }
        public long NewAmount { get; set; } = 23920;

        public string Body(string method, string path) => _bodies.Single(b => b.Request == $"{method} {path}").Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            string name = $"{request.Method} {path}";
            Requests.Add(name);
            _bodies.Add((name, request.Content is null ? string.Empty : WebUtility.UrlDecode(await request.Content.ReadAsStringAsync(cancellationToken))));

            if (path.EndsWith("/promotion_codes", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Post)
                {
                    return Json("""{"id":"promo_2","object":"promotion_code","code":"RIDE98","active":true,"created":1797600000}""");
                }

                return Json(PromotionCodes);
            }

            if (path.EndsWith("/expire", StringComparison.Ordinal))
            {
                return RefuseExpireOf is { } id && path.Contains(id, StringComparison.Ordinal) ? Refused() : Json("""{"id":"x","object":"checkout.session","status":"expired"}""");
            }

            if (path == "/v1/coupons")
            {
                return Json("""{"id":"c1","object":"coupon","duration":"once"}""");
            }

            if (request.Method == HttpMethod.Post)
            {
                if (request.Headers.TryGetValues("Idempotency-Key", out IEnumerable<string>? keys) && keys.Single().StartsWith("infiintare:", StringComparison.Ordinal))
                {
                    Keys.Add(keys.Single());
                }

                return RefuseCreate ? Refused() : Json($$$"""{"id":"cs_test_new","object":"checkout.session","status":"open","client_secret":"cs_test_new_secret_xyz","amount_total":{{{NewAmount}}}}""");
            }

            return Json($$$"""
                {"id":"cs_test_old","object":"checkout.session","status":"{{{Status}}}","mode":"subscription","client_secret":"{{{ClientSecret}}}",
                 "return_url":"https://ridelance.ro/app/dashboard?session_id={CHECKOUT_SESSION_ID}","redirect_on_completion":"if_required",
                 "customer_email":"ana@example.test","metadata":{"userId":"u1","customMetadata":"plan:pfa-full|cycle:Monthly"},"discounts":{{{Discounts}}},
                 "line_items":{"object":"list","data":[
                   {"id":"li_1","object":"item","quantity":1,"price":{"id":"price_plan","object":"price"}},
                   {"id":"li_2","object":"item","quantity":1,"price":{"id":"price_addon","object":"price"}}]}}
                """);
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Refused() =>
            Json("""{"error":{"type":"invalid_request_error","message":"This promotion code cannot be redeemed."}}""", HttpStatusCode.BadRequest);
    }
}
