using System.Globalization;
using Domain.Payments;

namespace Application.Payments.HandleWebhook;

/// <summary>
/// Textul notificării „Plată confirmată” din aplicație. Până acum abonamentul apărea cu cheia
/// internă din Stripe („Plan plan:pfa-full|cycle:Monthly|bcr:1”) sau cu numele din cod („Plan
/// PfaFull”), iar suma în format englezesc, „(0.00 lei)” chiar și pentru luna gratuită.
/// </summary>
internal static class PaymentNotificationTexts
{
    private static readonly CultureInfo Romanian = CultureInfo.GetCultureInfo("ro-RO");

    /// <summary>„PFA Full, lunar”: numele pe care clientul îl vede și la alegerea planului.</summary>
    public static string Subscription(SubscriptionPlan plan, SubscriptionBillingCycle cycle)
    {
        string name = plan switch
        {
            SubscriptionPlan.PfaAlone => "PFAlone",
            SubscriptionPlan.Fleet => "Fleet",
            _ => "PFA Full",
        };
        return $"{name}, {(cycle == SubscriptionBillingCycle.Annual ? "anual" : "lunar")}";
    }

    /// <summary>Fără sumă când nu s-a plătit nimic (perioadă gratuită, reducere de 100%).</summary>
    public static string Text(string description, decimal amountLei, bool oneTime)
    {
        if (amountLei <= 0)
        {
            return oneTime ? $"Comandă confirmată: {description}." : $"Abonament activ: {description}.";
        }

        string amount = amountLei.ToString("#,##0.00", Romanian);
        return oneTime
            ? $"Plată confirmată: {description} ({amount} lei)."
            : $"Plată confirmată: abonament {description} ({amount} lei).";
    }

    /// <summary>Textul scurt al notificării push.</summary>
    public static string PushBody(string description, decimal amountLei, bool oneTime) => (oneTime, amountLei > 0) switch
    {
        (true, _) => $"Plata pentru {description} a fost înregistrată.",
        (false, true) => "Plata pentru abonament a fost efectuată.",
        _ => "Abonamentul tău e activ.",
    };
}
