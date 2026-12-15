using Application.Payments.HandleWebhook;
using Domain.Payments;
using Shouldly;
using Xunit;

namespace UnitTests.Payments;

/// <summary>
/// Notificarea „Plată confirmată” arăta cheia internă din Stripe: „abonament Plan
/// plan:pfa-full|cycle:Monthly|bcr:1 (0.00 lei)”.
/// </summary>
public sealed class PaymentNotificationTextsTests
{
    [Theory]
    [InlineData(SubscriptionPlan.PfaFull, SubscriptionBillingCycle.Monthly, "PFA Full, lunar")]
    [InlineData(SubscriptionPlan.PfaFull, SubscriptionBillingCycle.Annual, "PFA Full, anual")]
    [InlineData(SubscriptionPlan.PfaAlone, SubscriptionBillingCycle.Monthly, "PFAlone, lunar")]
    [InlineData(SubscriptionPlan.Fleet, SubscriptionBillingCycle.Annual, "Fleet, anual")]
    public void ThePlanHasItsPublicName(SubscriptionPlan plan, SubscriptionBillingCycle cycle, string expected) =>
        PaymentNotificationTexts.Subscription(plan, cycle).ShouldBe(expected);

    [Fact]
    public void TheAmountIsWrittenTheRomanianWay() =>
        PaymentNotificationTexts.Text("PFA Full, anual", 1234.5m, oneTime: false)
            .ShouldBe("Plată confirmată: abonament PFA Full, anual (1.234,50 lei).");

    [Fact]
    public void AFreeMonthIsNotAPaymentOfZeroLei() =>
        PaymentNotificationTexts.Text("PFA Full, lunar", 0m, oneTime: false).ShouldBe("Abonament activ: PFA Full, lunar.");

    [Fact]
    public void AOneTimePaymentKeepsItsDescription() =>
        PaymentNotificationTexts.Text("Înființare PFA", 450m, oneTime: true).ShouldBe("Plată confirmată: Înființare PFA (450,00 lei).");

    [Fact]
    public void NoInternalKeyReachesTheText()
    {
        string text = PaymentNotificationTexts.Text(PaymentNotificationTexts.Subscription(SubscriptionPlan.PfaFull, SubscriptionBillingCycle.Monthly), 0m, oneTime: false);

        text.ShouldNotContain("plan:");
        text.ShouldNotContain("|");
        text.ShouldNotContain("PfaFull");
    }
}
