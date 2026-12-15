using Microsoft.AspNetCore.Http;

namespace Infrastructure.Payments;

/// <summary>
/// Cum se încheie plata Stripe (Embedded Checkout).
///
/// Pe site, Stripe trimite pagina la adresa de succes. În aplicația mobilă adresa aplicației e
/// <c>https://localhost</c> (Android) sau <c>capacitor://localhost</c> (iOS), iar pe a doua Stripe o
/// refuză. Pentru aplicație plata se încheie deci în pagină (<c>redirect_on_completion: if_required</c>;
/// cu cardul nu e nevoie de redirecționare nici la 3-D Secure), iar aplicația merge singură la adresa de
/// succes. Stripe cere totuși o adresă de întoarcere validă: una care nu e http(s) se mută pe site.
/// </summary>
internal static class CheckoutReturn
{
    private const string ClientHeader = "X-Ridelance-Client";

    public static bool IsNativeApp(HttpContext? context) =>
        context is not null && string.Equals(context.Request.Headers[ClientHeader], "native", StringComparison.Ordinal);

    public static bool StaysOnPage(IReadOnlyDictionary<string, string>? sessionMetadata, bool nativeApp) =>
        nativeApp ||
        sessionMetadata?.GetValueOrDefault("fleetOnboarding") == "true" ||
        sessionMetadata?.GetValueOrDefault("stayOnPage") == "true";

    /// <summary>Adresa de întoarcere, mereu http(s): <c>capacitor://localhost/x?y</c> devine <c>{site}/x?y</c>.</summary>
    public static string Url(string successUrl, string? baseUrl)
    {
        if (Uri.TryCreate(successUrl, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return successUrl;
        }

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return successUrl;
        }

        // Calea și query-ul exact cum au venit: `{CHECKOUT_SESSION_ID}` trebuie să rămână nescăpat.
        int scheme = successUrl.IndexOf("://", StringComparison.Ordinal);
        int slash = scheme < 0 ? successUrl.IndexOf('/', StringComparison.Ordinal) : successUrl.IndexOf('/', scheme + 3);
        string path = slash < 0 ? string.Empty : successUrl[slash..];
        return $"{baseUrl.TrimEnd('/')}{(path.Length == 0 ? "/" : path)}";
    }
}
