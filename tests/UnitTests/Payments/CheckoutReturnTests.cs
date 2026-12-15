using Infrastructure.Payments;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Xunit;

namespace UnitTests.Payments;

/// <summary>
/// Plata din aplicația mobilă se încheie în pagină: pe iPhone adresa aplicației
/// (<c>capacitor://localhost</c>) nu e o adresă de întoarcere pe care Stripe s-o accepte.
/// </summary>
public sealed class CheckoutReturnTests
{
    private const string Site = "https://ridelance.ro";

    [Theory]
    [InlineData("https://ridelance.ro/app/dashboard?subscribed=1", "https://ridelance.ro/app/dashboard?subscribed=1")]
    [InlineData("https://localhost/inregistrare/succes?session_id={CHECKOUT_SESSION_ID}", "https://localhost/inregistrare/succes?session_id={CHECKOUT_SESSION_ID}")]
    [InlineData("capacitor://localhost/inregistrare/succes?session_id={CHECKOUT_SESSION_ID}", "https://ridelance.ro/inregistrare/succes?session_id={CHECKOUT_SESSION_ID}")]
    [InlineData("capacitor://localhost", "https://ridelance.ro/")]
    public void TheReturnAddressIsAlwaysAWebAddress(string given, string expected) =>
        CheckoutReturn.Url(given, Site).ShouldBe(expected);

    [Fact]
    public void WithoutASiteTheAddressStaysAsItIs() =>
        CheckoutReturn.Url("capacitor://localhost/x", null).ShouldBe("capacitor://localhost/x");

    [Fact]
    public void TheAppIsRecognisedByItsHeader()
    {
        var app = new DefaultHttpContext();
        app.Request.Headers["X-Ridelance-Client"] = "native";

        CheckoutReturn.IsNativeApp(app).ShouldBeTrue();
        CheckoutReturn.IsNativeApp(new DefaultHttpContext()).ShouldBeFalse();
        CheckoutReturn.IsNativeApp(null).ShouldBeFalse();
    }

    [Fact]
    public void InTheAppThePaymentEndsOnThePage()
    {
        CheckoutReturn.StaysOnPage(null, nativeApp: true).ShouldBeTrue();
        CheckoutReturn.StaysOnPage(null, nativeApp: false).ShouldBeFalse();
        CheckoutReturn.StaysOnPage(new Dictionary<string, string> { ["stayOnPage"] = "true" }, nativeApp: false).ShouldBeTrue();
        CheckoutReturn.StaysOnPage(new Dictionary<string, string> { ["fleetOnboarding"] = "true" }, nativeApp: false).ShouldBeTrue();
    }
}
