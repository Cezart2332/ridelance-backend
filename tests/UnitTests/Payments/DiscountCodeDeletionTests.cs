using System.Net;
using System.Text;
using Domain.Payments;
using Infrastructure.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Stripe;
using Xunit;

namespace UnitTests.Payments;

/// <summary>
/// Ștergerea codurilor de reducere: de mână și, la cele folosite complet, singură. Se verifică cererile
/// care pleacă efectiv la Stripe.
/// </summary>
[Collection("Stripe")]
public sealed class DiscountCodeDeletionTests : IDisposable
{
    private readonly FakeStripe _stripe = new();
    private readonly HttpClient _http;

    public DiscountCodeDeletionTests() => _http = new HttpClient(_stripe);

    public void Dispose()
    {
        StripeConfiguration.StripeClient = null;
        _http.Dispose();
        _stripe.Dispose();
    }

    [Fact]
    public async Task ADeletedCodeIsTurnedOffFirstAndLosesItsCoupon()
    {
        _stripe.Add("promo_1", "RIDE20", "c1", used: 3, max: 10);

        await Service().DeleteDiscountCodeAsync("promo_1");

        _stripe.Writes.ShouldBe(["POST /v1/promotion_codes/promo_1 active=false&metadata[ridelance_deleted]=true", "DELETE /v1/coupons/c1"]);
        (await Service().ListDiscountCodesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ACouponSharedWithAnotherCodeStays()
    {
        _stripe.Add("promo_1", "A", "shared", used: 0, max: null);
        _stripe.Add("promo_2", "B", "shared", used: 0, max: null);

        await Service().DeleteDiscountCodeAsync("promo_1");
        _stripe.Writes.ShouldNotContain(r => r.StartsWith("DELETE", StringComparison.Ordinal));

        // Odată cu ultimul cod pleacă și cuponul.
        await Service().DeleteDiscountCodeAsync("promo_2");
        _stripe.Writes[^1].ShouldBe("DELETE /v1/coupons/shared");
    }

    [Fact]
    public async Task OurFixedCouponsAreNeverDeleted()
    {
        _stripe.Add("promo_1", "X", "ridelance_avans_pfafull_299ron_1m", used: 0, max: null);

        await Service().DeleteDiscountCodeAsync("promo_1");

        _stripe.Writes.ShouldNotContain(r => r.StartsWith("DELETE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OnlyTheUsedUpCodesAreDeletedByThemselves()
    {
        _stripe.Add("promo_full", "BIROU", "c1", used: 2, max: 2);
        _stripe.Add("promo_part", "FLOTAGRATIS", "c2", used: 4, max: 10);
        _stripe.Add("promo_unlimited", "PFAOLX", "c3", used: 500, max: null);

        // Din listă dispar imediat, chiar dacă jobul n-a rulat încă.
        IReadOnlyList<DiscountCode> list = await Service().ListDiscountCodesAsync();
        list.Select(c => c.Code).ShouldBe(["FLOTAGRATIS", "PFAOLX"]);

        (await Service().DeleteUsedUpDiscountCodesAsync()).ShouldBe(1);
        _stripe.Writes.Count(r => r.StartsWith("DELETE", StringComparison.Ordinal)).ShouldBe(1);
        _stripe.Writes[^1].ShouldBe("DELETE /v1/coupons/c1");

        // A doua rulare nu mai are ce șterge.
        (await Service().DeleteUsedUpDiscountCodesAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task OneFailureDoesNotKeepTheOthers()
    {
        _stripe.Add("promo_bad", "A", "c1", used: 1, max: 1);
        _stripe.Add("promo_ok", "B", "c2", used: 1, max: 1);
        _stripe.RefuseId = "promo_bad";

        (await Service().DeleteUsedUpDiscountCodesAsync()).ShouldBe(1);

        _stripe.Writes[^1].ShouldBe("DELETE /v1/coupons/c2");
    }

    [Fact]
    public async Task ACouponAlreadyGoneIsNotAnError()
    {
        _stripe.Add("promo_1", "A", "c1", used: 0, max: 1);
        _stripe.CouponMissing = true;

        await Should.NotThrowAsync(() => Service().DeleteDiscountCodeAsync("promo_1"));
    }

    private StripeService Service()
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = "sk_test_unit",
            ["Stripe:WebhookSecret"] = "whsec_unit",
        }).Build();
        var service = new StripeService(configuration, new TestEnvironment(), NullLogger<StripeService>.Instance);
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
        private sealed record Code(string Id, string Text, string Coupon, long Used, long? Max)
        {
            public bool Deleted { get; set; }

            public string Json => $$$"""
                {"id":"{{{Id}}}","object":"promotion_code","code":"{{{Text}}}","active":{{{(Deleted ? "false" : "true")}}},"created":1797600000,
                 "times_redeemed":{{{Used}}},"max_redemptions":{{{Max?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}}},
                 "metadata":{{{(Deleted ? "{\"ridelance_deleted\":\"true\"}" : "{}")}}},"promotion":{"type":"coupon","coupon":"{{{Coupon}}}"}}
                """;
        }

        private readonly List<Code> _codes = [];

        public List<string> Writes { get; } = [];
        public string? RefuseId { get; set; }
        public bool CouponMissing { get; set; }

        public void Add(string id, string text, string coupon, long used, long? max) => _codes.Add(new Code(id, text, coupon, used, max));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                string query = WebUtility.UrlDecode(request.RequestUri.Query);
                IEnumerable<Code> found = _codes.Where(c => !query.Contains("coupon=", StringComparison.Ordinal) || query.Contains($"coupon={c.Coupon}", StringComparison.Ordinal));
                return Reply($$"""{"object":"list","has_more":false,"url":"/v1/promotion_codes","data":[{{string.Join(',', found.Select(c => c.Json))}}]}""");
            }

            string body = request.Content is null ? string.Empty : WebUtility.UrlDecode(await request.Content.ReadAsStringAsync(cancellationToken));
            string id = path.Split('/')[^1];
            if (id == RefuseId)
            {
                return Reply("""{"error":{"type":"api_error","message":"x"}}""", HttpStatusCode.BadRequest);
            }

            Writes.Add($"{request.Method} {path} {body}".Trim());
            if (request.Method == HttpMethod.Delete)
            {
                return CouponMissing
                    ? Reply("""{"error":{"type":"invalid_request_error","message":"No such coupon"}}""", HttpStatusCode.NotFound)
                    : Reply($$"""{"id":"{{id}}","object":"coupon","deleted":true}""");
            }

            Code code = _codes.Single(c => c.Id == id);
            code.Deleted = true;
            return Reply(code.Json);
        }

        private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
