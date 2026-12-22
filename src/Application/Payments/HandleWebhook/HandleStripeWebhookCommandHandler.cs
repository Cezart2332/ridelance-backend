using Application.Abstractions;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Abstractions.Notifications;
using Application.Abstractions.Services;
using Application.PfaRegistrations.Onboarding.CompanyFormation;
using Domain.Cars;
using Domain.Notifications;
using Domain.Payments;
using Domain.PfaRegistrations.CompanyFormation;
using Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SharedKernel;
using Stripe;
using Stripe.Checkout;

namespace Application.Payments.HandleWebhook;

/// <summary>
/// Handles Stripe webhook events and updates the database accordingly.
///
/// Events handled:
/// - checkout.session.completed   → record payment, create/update subscription
/// - invoice.payment_succeeded    → record recurring subscription payment
/// - invoice.payment_failed       → motivul refuzului + reîncercări (SubscriptionPaymentRetry)
/// - customer.subscription.deleted → cancel subscription
/// </summary>
internal sealed class HandleStripeWebhookCommandHandler(
    IApplicationDbContext context,
    IStripeService stripeService,
    IEmailService emailService,
    IMjmlRenderer mjmlRenderer,
    IWebPushService webPushService,
    IInvoiceGenerator invoiceGenerator,
    PfaRegistrations.Onboarding.Notifications.OnboardingOpsNotifier opsNotifier,
    ConsultoDossierSender consultoDossierSender,
    ServiceOrders.ServiceOrderDossierSender serviceOrderDossierSender,
    IConfiguration configuration,
    ILogger<HandleStripeWebhookCommandHandler> logger)
    : ICommandHandler<HandleStripeWebhookCommand>
{
    public async Task<Result> Handle(
        HandleStripeWebhookCommand command,
        CancellationToken cancellationToken)
    {
        Stripe.Event? stripeEvent = stripeService.ConstructWebhookEvent(
            command.Payload,
            command.StripeSignatureHeader);

        if (stripeEvent is null)
        {
            logger.LogWarning("Stripe webhook signature validation failed. Please check that Stripe__WebhookSecret in your .env matches the webhook secret from your stripe listen CLI command.");
            return Result.Failure(Error.Problem("Stripe.WebhookSignature", "Invalid Stripe webhook signature."));
        }

        await (stripeEvent.Type switch
        {
            "checkout.session.completed"    => HandleCheckoutSessionCompleted(stripeEvent, cancellationToken),
            "checkout.session.async_payment_succeeded" => HandleCheckoutSessionCompleted(stripeEvent, cancellationToken),
            "invoice.payment_succeeded"     => HandleInvoicePaymentSucceeded(stripeEvent, cancellationToken),
            "invoice.payment_failed"        => HandleInvoicePaymentFailed(stripeEvent, cancellationToken),
            "customer.subscription.deleted" => HandleSubscriptionDeleted(stripeEvent, cancellationToken),
            _                               => Task.CompletedTask,
        });

        return Result.Success();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // checkout.session.completed
    // ─────────────────────────────────────────────────────────────────────────
    private async Task HandleCheckoutSessionCompleted(Stripe.Event e, CancellationToken ct)
    {
        if (e.Data.Object is not Session session)
        {
            return;
        }

        // „Completed" spune că formularul a fost trimis, nu că banii au intrat: la o metodă de plată
        // cu decontare întârziată evenimentul sosește cu `unpaid`, iar plata se confirmă (sau pică)
        // mai târziu, pe `async_payment_succeeded`. Fără verificarea asta, o sesiune neplătită
        // deschidea abonamentul, marca avansul plătit și trimitea dosarul la Consulto.
        if (!IsPaid(session))
        {
            logger.LogWarning(
                "Sesiunea Stripe {SessionId} s-a închis fără plată confirmată (payment_status={PaymentStatus}); nu se înregistrează nimic.",
                session.Id,
                session.PaymentStatus);
            return;
        }

        string? serviceOrderIdStr = session.Metadata?.GetValueOrDefault("serviceOrderId");
        if (Guid.TryParse(serviceOrderIdStr, out Guid serviceOrderId))
        {
            await HandlePublicServiceOrderCompleted(session, serviceOrderId, ct);
            return;
        }

        string? userIdStr = session.Metadata?.GetValueOrDefault("userId");
        if (!Guid.TryParse(userIdStr, out Guid userId))
        {
            return;
        }

        string mode = session.Mode; // "payment" or "subscription"

        // Numărul ascuns poartă tot un carId, deci se tratează înaintea anunțului plătit.
        if (session.Metadata?.GetValueOrDefault("paymentKind") == Application.Cars.Commands.PaidExtras.CarPaidExtras.HiddenPlatePaymentKind)
        {
            await HandleHiddenPlateCheckoutCompleted(session, userId, ct);
            return;
        }

        if (session.Metadata?.GetValueOrDefault("paymentKind") == "car_listing" ||
            Guid.TryParse(session.Metadata?.GetValueOrDefault("carId"), out _))
        {
            await HandleCarListingCheckoutCompleted(session, userId, ct);
            return;
        }

        // Stripe retrimite un webhook care n-a primit 200, iar `async_payment_succeeded` vine pe
        // aceeași sesiune ca `completed`. O sesiune e o singură încasare, deci o singură înregistrare.
        if (await context.PaymentRecords.AnyAsync(p => p.StripeSessionId == session.Id, ct))
        {
            return;
        }

        Guid? paymentRecordIdForInvoice = null;
        // Dosarul de înființare tocmai achitat. Semnat + plătit = gata de trimis la Consulto.
        Guid? paidCompanyFormationId = null;
        string? replacedStripeSubscriptionId = null;

        if (mode == "payment")
        {
            // One-time payment completed (e.g. Înființare PFA)
            string? planStr = session.Metadata?.GetValueOrDefault("customMetadata") ?? string.Empty;
            string description = planStr switch
            {
                // Avans pe abonament, nu taxă de înființare: se cere pe ambele ramuri, înainte ca
                // omul să fi ales ceva. Descrierea vine din `Pricing`, fiindcă tot pe ea se
                // răspunde „a plătit?" cât timp rândul n-are încă dosar de care să se lege.
                var s when s.Contains("infiintare_pfa", StringComparison.OrdinalIgnoreCase)
                    => Pricing.OnboardingAdvance.OnboardingAdvanceDescription,
                var s when s.Contains("sediu_social", StringComparison.OrdinalIgnoreCase) => "Găzduire Sediu Social",
                var s when s.Contains("start_ride", StringComparison.OrdinalIgnoreCase) => "Start Ride",
                _ => BuildDescriptionFromSession(session)
            };


            // Legătura cu dosarul vine din metadata sesiunii (RL-03). Fără ea, „a plătit?” ar
            // rămâne o ghicitoare pe textul descrierii.
            Guid? pfaRegistrationId =
                Guid.TryParse(session.Metadata?.GetValueOrDefault("pfaRegistrationId"), out Guid parsedPfaId)
                    ? parsedPfaId
                    : null;

            var record = new Domain.Payments.PaymentRecord
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                PaymentType = PaymentType.OneTime,
                Status = PaymentStatus.Succeeded,
                AmountBani = session.AmountTotal ?? 0,
                Description = description,
                StripePaymentId = session.PaymentIntentId,
                StripeSessionId = session.Id,
                PfaRegistrationId = pfaRegistrationId,
                CreatedAtUtc = DateTime.UtcNow,
            };
            context.PaymentRecords.Add(record);
            paymentRecordIdForInvoice = record.Id;
            paidCompanyFormationId = pfaRegistrationId;
        }

        else if (mode == "subscription")
        {
            // Subscription checkout completed — record first payment + create subscription record
            string? planStr = session.Metadata?.GetValueOrDefault("customMetadata") ?? string.Empty;
            SubscriptionPlan plan = ParsePlan(planStr);
            if (plan == SubscriptionPlan.Fleet)
            {
                Domain.Users.User? fleetUser = await context.Users.SingleOrDefaultAsync(u => u.Id == userId, ct);
                if (fleetUser?.Role != Domain.Users.UserRole.CarPoster
                    || fleetUser.FleetOnboarding.CompletedStep != 7
                    || session.Metadata?.GetValueOrDefault("fleetOnboarding") != "true")
                {
                    return;
                }

                fleetUser.FleetOnboarding.CompletedAtUtc ??= DateTime.UtcNow;
                fleetUser.FleetOnboarding.CheckoutAttemptId = null;
                fleetUser.FleetOnboarding.CheckoutClientSecret = null;
            }
            SubscriptionBillingCycle cycle = ParseCycle(planStr);
            // Opțiunile plătite pe același abonament. Un checkout nou le rescrie: cine schimbă planul
            // fără ele nu le mai plătește, deci nici nu le mai are.
            (bool openBankingAddon, bool cashRegisterAddon) = ParseAddons(planStr);

            // Abonamentul se încasează la checkout, deci prima facturare e chiar acum. Nu mai
            // există ancora de luni 15:00: clientul plătește când cumpără, iar reînnoirea cade
            // la o lună sau un an de la momentul ăla.
            DateTime firstBilling = DateTime.UtcNow;
            DateTime nextBilling = NextBillingFrom(firstBilling, cycle);

            // Check if subscription already exists for this user (e.g. upgrade)
            UserSubscription? existing = await context.UserSubscriptions
                .FirstOrDefaultAsync(s => s.UserId == userId, ct);

            if (existing is not null)
            {
                // Checkoutul nou deschide alt abonament la Stripe. Cel vechi, lăsat în viață, ar
                // continua să încaseze pe planul vechi, fără ca aplicația să mai știe de el.
                if (!string.IsNullOrEmpty(existing.StripeSubscriptionId)
                    && existing.StripeSubscriptionId != session.SubscriptionId)
                {
                    replacedStripeSubscriptionId = existing.StripeSubscriptionId;
                }

                // Schimbarea de plan intră în vigoare acum, nu la următoarea facturare: clientul
                // tocmai a plătit planul nou. `PendingPlan` amâna trecerea până la ancora de luni
                // 15:00 — nu mai are ce amâna, deci se golește pe orice checkout reușit.
                existing.Plan = plan;
                existing.PendingPlan = null;
                existing.HasOpenBankingAddon = openBankingAddon;
                existing.HasCashRegisterAddon = cashRegisterAddon;
                existing.StartOpenBankingTrial(DateTime.UtcNow);
                existing.Status = SubscriptionStatus.Active;
                existing.BillingCycle = cycle;
                existing.StripeSubscriptionId = session.SubscriptionId;
                existing.StripeCustomerId = session.CustomerId;
                existing.FirstBillingDateUtc = firstBilling;
                existing.NextBillingDateUtc = nextBilling;
                existing.CancelledAtUtc = null;
                existing.DashboardAccessGranted = true;
                existing.DashboardAccessGrantedUtc ??= DateTime.UtcNow;
                if (plan == SubscriptionPlan.Fleet && session.Metadata?.GetValueOrDefault("fleetBcrApplied") == "true")
                {
                    existing.BcrDiscountConfirmedAtUtc ??= DateTime.UtcNow;
                }

                // `??=`, nu atribuire: cine a cerut reducerea o dată n-o pierde pentru că a
                // schimbat planul fără să rebifeze. Confirmarea, dacă a venit deja, rămâne pe loc.
                if (ParseBcrRequested(planStr))
                {
                    existing.BcrDiscountRequestedAtUtc ??= DateTime.UtcNow;
                }
            }
            else
            {
                var sub = new UserSubscription
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Plan = plan,
                    PendingPlan = null,
                    HasOpenBankingAddon = openBankingAddon,
                    HasCashRegisterAddon = cashRegisterAddon,
                    Status = SubscriptionStatus.Active,
                    BillingCycle = cycle,
                    StripeSubscriptionId = session.SubscriptionId,
                    StripeCustomerId = session.CustomerId,
                    FirstBillingDateUtc = firstBilling,
                    NextBillingDateUtc = nextBilling,
                    CreatedAtUtc = DateTime.UtcNow,
                    DashboardAccessGranted = true,
                    DashboardAccessGrantedUtc = DateTime.UtcNow,
                    BcrDiscountRequestedAtUtc = ParseBcrRequested(planStr) ? DateTime.UtcNow : null,
                    BcrDiscountConfirmedAtUtc = plan == SubscriptionPlan.Fleet && session.Metadata?.GetValueOrDefault("fleetBcrApplied") == "true" ? DateTime.UtcNow : null,
                };
                // PFAlone: Open Banking conectat în onboarding merge gratuit o lună, apoi îl întrebăm.
                sub.StartOpenBankingTrial(DateTime.UtcNow);
                context.UserSubscriptions.Add(sub);
            }

            // Record subscription payment
            var record = new Domain.Payments.PaymentRecord
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                PaymentType = PaymentType.Subscription,
                Status = PaymentStatus.Succeeded,
                AmountBani = session.AmountTotal ?? 0,
                Description = $"RIDElance {plan} — {CycleLabel(cycle)}",
                SubscriptionMonths = MonthsOf(cycle),
                StripePaymentId = session.PaymentIntentId,
                StripeSessionId = session.Id,
                CreatedAtUtc = DateTime.UtcNow,
            };
            context.PaymentRecords.Add(record);
            paymentRecordIdForInvoice = record.Id;
        }

        await context.SaveChangesAsync(ct);

        // După salvare: `customer.subscription.deleted` pentru cel vechi nu mai găsește rândul, care
        // poartă deja abonamentul nou, deci nu-l poate marca anulat.
        if (replacedStripeSubscriptionId is not null)
        {
            try
            {
                await stripeService.CancelSubscriptionAsync(replacedStripeSubscriptionId, ct);
            }
            catch (StripeException exception)
            {
                logger.LogWarning(
                    exception,
                    "Abonamentul Stripe vechi {SubscriptionId} al clientului {UserId} nu a putut fi anulat după schimbarea de plan.",
                    replacedStripeSubscriptionId,
                    userId);
            }
        }

        // Generate Oblio invoice (never throws; failures are stored for admin review)
        if (paymentRecordIdForInvoice.HasValue)
        {
            await invoiceGenerator.GenerateForPaymentRecordAsync(paymentRecordIdForInvoice.Value, ct);
        }

        // Send payment confirmation email
        User? user = await context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, ct);

        if (user != null)
        {
            decimal amountLei = (session.AmountTotal ?? 0) / 100m;
            // Metadata e „plan:solo|cycle:Annual", nu un nume de plan: scrisă direct, ajungea în
            // emailul clientului exact așa.
            string subscriptionMetadata = session.Metadata?.GetValueOrDefault("customMetadata") ?? string.Empty;
            string description = mode == "payment"
                ? BuildOneTimeDescription(session)
                : $"Abonament RIDElance {CycleLabel(ParseCycle(subscriptionMetadata))} — Plan {ParsePlan(subscriptionMetadata)}";

            string mjml = ServiceOrderConfirmationEmail.BuildMjml(
                $"{user.FirstName} {user.LastName}",
                description,
                amountLei);
            string html = mjmlRenderer.Render(mjml);

            try
            {
                await emailService.SendEmailAsync(
                    user.Email,
                    ServiceOrderConfirmationEmail.Subject,
                    html,
                    ct);
            }
            catch
            {
                // Ignore email failure
            }

            // Anunț intern: plata a intrat. Separat de confirmarea către client — aia îi spune
            // lui că a plătit, asta ne spune nouă că avem de lucru.
            await opsNotifier.PaymentReceivedAsync(
                description,
                session.AmountTotal ?? 0,
                user.Email,
                session.PaymentIntentId ?? session.Id,
                ct);

            // Plata e condiția de trimitere a dosarului la Consulto, iar confirmarea ei vine
            // exclusiv de aici — din webhook, server-side. Clientul nu declanșează niciun email:
            // un „am plătit" venit din browser nu e o dovadă de plată.
            if (paidCompanyFormationId is Guid formationId)
            {
                await ConfirmPaymentAndSendToConsultoAsync(
                    formationId, session.AmountTotal ?? 0, e.Id, ct);
            }

            // Send in-app and push notifications
            string descriptionForNotification = mode == "payment"
                ? BuildOneTimeDescription(session)
                : PaymentNotificationTexts.Subscription(ParsePlan(subscriptionMetadata), ParseCycle(subscriptionMetadata));

            await SendPaymentNotificationsAsync(userId, descriptionForNotification, amountLei, mode, ct);
        }
    }

    /// <summary>Numărul de înmatriculare ascuns, plătit: mașina îl ascunde de acum la orice publicare.</summary>
    private async Task HandleHiddenPlateCheckoutCompleted(Session session, Guid userId, CancellationToken ct)
    {
        if (!Guid.TryParse(session.Metadata?.GetValueOrDefault("carId"), out Guid carId))
        {
            return;
        }

        Car? car = await context.Cars.FirstOrDefaultAsync(c => c.Id == carId && c.PostedByUserId == userId, ct);
        if (car is null || await context.PaymentRecords.AnyAsync(p => p.StripeSessionId == session.Id, ct))
        {
            return;
        }

        car.PlateHidden = true;
        car.PlateHiddenPaidAtUtc = DateTime.UtcNow;
        car.UpdatedAtUtc = DateTime.UtcNow;

        var record = new Domain.Payments.PaymentRecord
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            PaymentType = PaymentType.OneTime,
            Status = PaymentStatus.Succeeded,
            AmountBani = session.AmountTotal ?? Pricing.PaidExtras.HiddenPlateBani,
            Description = $"{Application.Cars.Commands.PaidExtras.CarPaidExtras.HiddenPlateDescriptionPrefix} — {car.Brand} {car.Model}",
            StripePaymentId = session.PaymentIntentId,
            StripeSessionId = session.Id,
            CreatedAtUtc = DateTime.UtcNow,
        };
        context.PaymentRecords.Add(record);

        await context.SaveChangesAsync(ct);
        await invoiceGenerator.GenerateForPaymentRecordAsync(record.Id, ct);
    }

    private async Task HandleCarListingCheckoutCompleted(Session session, Guid userId, CancellationToken ct)
    {
        if (!Guid.TryParse(session.Metadata?.GetValueOrDefault("carId"), out Guid carId))
        {
            return;
        }

        Car? car = await context.Cars
            .FirstOrDefaultAsync(c => c.Id == carId && c.PostedByUserId == userId, ct);

        if (car is null)
        {
            return;
        }

        car.PaymentStatus = CarListingPaymentStatus.Paid;
        car.StripeCheckoutSessionId = session.Id;
        car.StripeSubscriptionId = session.SubscriptionId;
        car.PaidAtUtc = DateTime.UtcNow;
        car.UpdatedAtUtc = DateTime.UtcNow;

        // Firma a plătit ca să publice: anunțul aprobat intră în piață pe locul lui plătit.
        if (car.ApprovalStatus == CarApprovalStatus.Approved && car.ListingStatus != ListingStatus.Archived)
        {
            car.ListingStatus = ListingStatus.Published;
        }

        bool paymentRecordExists = await context.PaymentRecords
            .AnyAsync(p => p.StripeSessionId == session.Id, ct);

        Guid? carPaymentRecordId = null;
        if (!paymentRecordExists)
        {
            var carRecord = new Domain.Payments.PaymentRecord
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                PaymentType = PaymentType.Subscription,
                Status = PaymentStatus.Succeeded,
                AmountBani = session.AmountTotal ?? 0,
                Description = $"Publicare mașină RIDElance — {car.Brand} {car.Model}",
                StripePaymentId = session.PaymentIntentId,
                StripeSessionId = session.Id,
                CreatedAtUtc = DateTime.UtcNow,
            };
            context.PaymentRecords.Add(carRecord);
            carPaymentRecordId = carRecord.Id;
        }

        await context.SaveChangesAsync(ct);

        if (carPaymentRecordId.HasValue)
        {
            await invoiceGenerator.GenerateForPaymentRecordAsync(carPaymentRecordId.Value, ct);
        }

        User? user = await context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, ct);

        if (user is not null)
        {
            decimal amountLei = (session.AmountTotal ?? 0) / 100m;
            string description = $"Publicare mașină RIDElance — {car.Brand} {car.Model}";

            try
            {
                string mjml = ServiceOrderConfirmationEmail.BuildMjml(
                    $"{user.FirstName} {user.LastName}",
                    description,
                    amountLei);
                string html = mjmlRenderer.Render(mjml);

                await emailService.SendEmailAsync(
                    user.Email,
                    ServiceOrderConfirmationEmail.Subject,
                    html,
                    ct);
            }
            catch
            {
                // Ignore email failure
            }

            await SendPaymentNotificationsAsync(userId, description, amountLei, "payment", ct);
        }
    }

    private async Task HandlePublicServiceOrderCompleted(Session session, Guid serviceOrderId, CancellationToken ct)
    {
        ServiceOrder? order = await context.ServiceOrders
            .FirstOrDefaultAsync(o => o.Id == serviceOrderId, ct);

        if (order is null || order.Status == ServiceOrderStatus.Paid)
        {
            return;
        }

        order.Status = ServiceOrderStatus.Paid;
        order.StripeSessionId = session.Id;
        order.AmountBani = session.AmountTotal;
        order.PaidAtUtc = DateTime.UtcNow;

        await context.SaveChangesAsync(ct);

        await invoiceGenerator.GenerateForServiceOrderAsync(order.Id, ct);

        decimal amountLei = (session.AmountTotal ?? 0) / 100m;
        string mjml = ServiceOrderConfirmationEmail.BuildMjml(
            order.CustomerName,
            order.ServiceTitle,
            amountLei);
        string html = mjmlRenderer.Render(mjml);

        await emailService.SendEmailAsync(
            order.CustomerEmail,
            ServiceOrderConfirmationEmail.Subject,
            html,
            ct);

        // Dosarul pleacă doar după plată — la fel ca în onboarding, plata e poarta.
        await serviceOrderDossierSender.SendIfReadyAsync(order.Id, ct);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // invoice.payment_succeeded (recurring billing)
    // ─────────────────────────────────────────────────────────────────────────
    private async Task HandleInvoicePaymentSucceeded(Stripe.Event e, CancellationToken ct)
    {
        if (e.Data.Object is not Stripe.Invoice invoice)
        {
            return;
        }

        if (invoice.BillingReason == "subscription_create")
        {
            return; // Already handled by checkout.session.completed
        }

        string? stripeSubId = SubscriptionIdOf(invoice);
        if (string.IsNullOrEmpty(stripeSubId))
        {
            logger.LogWarning("Factura Stripe {InvoiceId} a fost plătită, dar nu poartă niciun abonament.", invoice.Id);
            return;
        }

        // Stripe reîncearcă un webhook care n-a primit 200 — și îl poate trimite de două ori
        // oricum. O factură e o singură încasare, deci o singură înregistrare.
        if (await context.PaymentRecords.AnyAsync(p => p.StripePaymentId == invoice.Id && p.Status == PaymentStatus.Succeeded, ct))
        {
            return;
        }

        Car? paidCar = await context.Cars
            .FirstOrDefaultAsync(c => c.StripeSubscriptionId == stripeSubId, ct);

        if (paidCar is not null)
        {
            paidCar.PaymentStatus = CarListingPaymentStatus.Paid;
            paidCar.UpdatedAtUtc = DateTime.UtcNow;

            var carPaymentRecord = new Domain.Payments.PaymentRecord
            {
                Id = Guid.NewGuid(),
                UserId = paidCar.PostedByUserId!.Value,
                PaymentType = PaymentType.Subscription,
                Status = PaymentStatus.Succeeded,
                AmountBani = invoice.AmountPaid,
                Description = $"Publicare mașină RIDElance — {paidCar.Brand} {paidCar.Model}",
                StripePaymentId = invoice.Id,
                CreatedAtUtc = DateTime.UtcNow,
            };
            context.PaymentRecords.Add(carPaymentRecord);

            await context.SaveChangesAsync(ct);

            await invoiceGenerator.GenerateForPaymentRecordAsync(carPaymentRecord.Id, ct);

            User? carPoster = await context.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == paidCar.PostedByUserId!.Value, ct);

            if (carPoster is not null)
            {
                decimal amountLei = invoice.AmountPaid / 100m;
                string description = $"Publicare mașină RIDElance — {paidCar.Brand} {paidCar.Model}";

                try
                {
                    string mjml = ServiceOrderConfirmationEmail.BuildMjml(
                        $"{carPoster.FirstName} {carPoster.LastName}",
                        description,
                        amountLei);
                    string html = mjmlRenderer.Render(mjml);

                    await emailService.SendEmailAsync(
                        carPoster.Email,
                        ServiceOrderConfirmationEmail.Subject,
                        html,
                        ct);
                }
                catch
                {
                    // Ignore email failure
                }

                await SendPaymentNotificationsAsync(paidCar.PostedByUserId.Value, description, amountLei, "payment", ct);
            }

            return;
        }

        UserSubscription? sub = await context.UserSubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == stripeSubId, ct);

        if (sub is null)
        {
            logger.LogWarning(
                "Factura Stripe {InvoiceId} a fost plătită pe abonamentul {SubscriptionId}, pe care nu-l are niciun client.",
                invoice.Id,
                stripeSubId);
            return;
        }

        // O factură plătită înseamnă un ciclu nou. Sfârșitul perioadei facturate e chiar data
        // următoarei încasări la Stripe; „o lună de acum" rămâne doar pentru o factură fără perioadă.
        DateTime? periodEnd = invoice.Lines?.Data?.FirstOrDefault()?.Period?.End;
        sub.Status = SubscriptionStatus.Active;
        // Încasată, din reîncercările noastre sau plătită de client din pagina facturii.
        SubscriptionPaymentRetry.Clear(sub);
        sub.NextBillingDateUtc = periodEnd > DateTime.UtcNow ? periodEnd : NextBillingFrom(DateTime.UtcNow, sub.BillingCycle);
        sub.DashboardAccessGranted = true;
        sub.DashboardAccessGrantedUtc ??= DateTime.UtcNow;

        if (sub.PendingPlan.HasValue)
        {
            sub.Plan = sub.PendingPlan.Value;
            sub.PendingPlan = null;
        }

        // Record the payment
        var record = new Domain.Payments.PaymentRecord
        {
            Id = Guid.NewGuid(),
            UserId = sub.UserId,
            PaymentType = PaymentType.Subscription,
            Status = PaymentStatus.Succeeded,
            AmountBani = invoice.AmountPaid,
            Description = $"RIDElance {sub.Plan} — {CycleLabel(sub.BillingCycle)}",
            SubscriptionMonths = MonthsOf(sub.BillingCycle),
            StripePaymentId = invoice.Id,
            CreatedAtUtc = DateTime.UtcNow,
        };
        context.PaymentRecords.Add(record);

        await context.SaveChangesAsync(ct);

        await invoiceGenerator.GenerateForPaymentRecordAsync(record.Id, ct);

        // Send payment confirmation email
        User? user = await context.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == sub.UserId, ct);

        if (user != null)
        {
            decimal amountLei = invoice.AmountPaid / 100m;
            string description = $"Abonament RIDElance {CycleLabel(sub.BillingCycle)} — Plan {sub.Plan}";

            string mjml = ServiceOrderConfirmationEmail.BuildMjml(
                $"{user.FirstName} {user.LastName}",
                description,
                amountLei);
            string html = mjmlRenderer.Render(mjml);

            try
            {
                await emailService.SendEmailAsync(
                    user.Email,
                    ServiceOrderConfirmationEmail.Subject,
                    html,
                    ct);
            }
            catch
            {
                // Ignore email failure
            }

            // Send in-app and push notifications
            await SendPaymentNotificationsAsync(sub.UserId, PaymentNotificationTexts.Subscription(sub.Plan, sub.BillingCycle), amountLei, "subscription", ct);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // invoice.payment_failed
    // ─────────────────────────────────────────────────────────────────────────
    private async Task HandleInvoicePaymentFailed(Stripe.Event e, CancellationToken ct)
    {
        if (e.Data.Object is not Stripe.Invoice invoice)
        {
            return;
        }

        string? stripeSubId = SubscriptionIdOf(invoice);
        if (string.IsNullOrEmpty(stripeSubId))
        {
            return;
        }

        Car? car = await context.Cars
            .FirstOrDefaultAsync(c => c.StripeSubscriptionId == stripeSubId, ct);

        if (car is not null)
        {
            car.PaymentStatus = CarListingPaymentStatus.PastDue;
            car.UpdatedAtUtc = DateTime.UtcNow;

            context.PaymentRecords.Add(new Domain.Payments.PaymentRecord
            {
                Id = Guid.NewGuid(),
                UserId = car.PostedByUserId!.Value,
                PaymentType = PaymentType.Subscription,
                Status = PaymentStatus.Failed,
                AmountBani = invoice.AmountDue,
                Description = $"Publicare mașină RIDElance — plată eșuată pentru {car.Brand} {car.Model}",
                StripePaymentId = invoice.Payments?.FirstOrDefault()?.Payment?.PaymentIntentId,
                CreatedAtUtc = DateTime.UtcNow,
            });

            await context.SaveChangesAsync(ct);
            return;
        }

        UserSubscription? sub = await context.UserSubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == stripeSubId, ct);

        if (sub is null)
        {
            return;
        }

        // Fiecare încercare eșuată (a noastră sau a Stripe) vine aici o dată, cu `attempt_count`
        // mărit. Stripe retrimite însă evenimentul dacă nu primește 200: același număr, un singur rând.
        int attempt = (int)invoice.AttemptCount;
        if (await context.PaymentRecords.AnyAsync(
                p => p.StripeInvoiceId == invoice.Id && p.AttemptNumber == attempt && p.Status == PaymentStatus.Failed, ct))
        {
            return;
        }

        InvoicePaymentFailure? failure = await TryGetPaymentFailureAsync(invoice.Id, ct);
        string reason = PaymentFailureReasons.Describe(failure?.Code, failure?.DeclineCode, failure?.Message);
        DateTime now = DateTime.UtcNow;

        // Prima încasare a facturii a picat: pornesc cele 15 zile de reîncercări, iar accesul rămâne.
        // Înainte abonamentul trecea pe loc în „PastDue”, ceea ce închidea aplicația din prima zi, iar
        // reîncercările depindeau doar de setările contului Stripe.
        bool firstFailure = sub.PaymentRetryInvoiceId != invoice.Id;
        if (firstFailure)
        {
            SubscriptionPaymentRetry.Start(sub, invoice.Id, failure?.HostedInvoicePage ?? invoice.HostedInvoiceUrl, now, reason);
            await TryStopStripeRetriesAsync(invoice.Id, ct);
        }
        else
        {
            sub.LastPaymentFailureReason = reason;
        }

        context.PaymentRecords.Add(new Domain.Payments.PaymentRecord
        {
            Id = Guid.NewGuid(),
            UserId = sub.UserId,
            PaymentType = PaymentType.Subscription,
            Status = PaymentStatus.Failed,
            AmountBani = invoice.AmountDue,
            Description = $"RIDElance {sub.Plan} — plată eșuată",
            StripePaymentId = invoice.Payments?.FirstOrDefault()?.Payment?.PaymentIntentId,
            StripeInvoiceId = invoice.Id,
            AttemptNumber = attempt,
            FailureCode = PaymentFailureReasons.CodeOf(failure?.Code, failure?.DeclineCode),
            FailureReason = reason,
            CreatedAtUtc = now,
        });

        // Clientul află din aplicație ce s-a întâmplat și până când are timp, nu din extrasul de cont.
        // Ultima reîncercare îl anunță separat jobul, odată cu suspendarea.
        if (sub.NextPaymentRetryAtUtc is DateTime next)
        {
            context.Notifications.Add(new Notification
            {
                Id = Guid.NewGuid(),
                UserId = sub.UserId,
                Text = $"Plata abonamentului nu a trecut: {reason}. Reîncercăm pe {RomanianTime(next)}.",
                Type = NotificationTypes.PaymentFailed,
                IsRead = false,
                DedupeKey = $"payment-failed:{invoice.Id}:{attempt}",
                CreatedAtUtc = now,
            });
        }

        await context.SaveChangesAsync(ct);
    }

    /// <summary>Motivul refuzului; null dacă Stripe nu răspunde — plata se înregistrează oricum.</summary>
    private async Task<InvoicePaymentFailure?> TryGetPaymentFailureAsync(string invoiceId, CancellationToken ct)
    {
        try
        {
            return await stripeService.GetInvoicePaymentFailureAsync(invoiceId, ct);
        }
        catch (StripeException exception)
        {
            logger.LogWarning(exception, "Nu am putut citi motivul refuzului pentru factura {InvoiceId}.", invoiceId);
            return null;
        }
    }

    private async Task TryStopStripeRetriesAsync(string invoiceId, CancellationToken ct)
    {
        try
        {
            await stripeService.StopInvoiceAutoRetryAsync(invoiceId, ct);
        }
        catch (StripeException exception)
        {
            logger.LogWarning(exception, "Reîncercările Stripe pe factura {InvoiceId} nu au putut fi oprite.", invoiceId);
        }
    }

    /// <summary>„29.11.2026, 14:30”, în ora României.</summary>
    private static string RomanianTime(DateTime utc)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "GTB Standard Time" : "Europe/Bucharest");
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone)
            .ToString("dd.MM.yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // customer.subscription.deleted
    // ─────────────────────────────────────────────────────────────────────────
    private async Task HandleSubscriptionDeleted(Stripe.Event e, CancellationToken ct)
    {
        if (e.Data.Object is not Subscription stripeSubscription)
        {
            return;
        }

        Car? car = await context.Cars
            .FirstOrDefaultAsync(c => c.StripeSubscriptionId == stripeSubscription.Id, ct);

        if (car is not null)
        {
            car.PaymentStatus = CarListingPaymentStatus.Cancelled;
            car.UpdatedAtUtc = DateTime.UtcNow;
            // Fără locul plătit, anunțul rămâne publicat doar dacă încape în cele incluse.
            if (car.PostedByUserId is Guid ownerId)
            {
                await Application.Cars.Commands.PaidExtras.ExtraListingSlot.WithdrawIfOverQuotaAsync(context, car, ownerId, ct);
            }

            await context.SaveChangesAsync(ct);
            return;
        }

        UserSubscription? sub = await context.UserSubscriptions
            .FirstOrDefaultAsync(s => s.StripeSubscriptionId == stripeSubscription.Id, ct);

        if (sub is null)
        {
            return;
        }

        // Abonamentul oprit de noi după ultima reîncercare rămâne „suspendat”: clientul trebuie să vadă
        // de ce nu mai are acces, nu un abonament pe care l-ar fi anulat el.
        if (sub.Status != SubscriptionStatus.Expired)
        {
            sub.Status = SubscriptionStatus.Cancelled;
            sub.CancelledAtUtc = DateTime.UtcNow;
        }

        SubscriptionPaymentRetry.Clear(sub);

        await context.SaveChangesAsync(ct);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Banii au intrat — sau nu era nimic de încasat (un cod de reducere de 100%). <c>unpaid</c>
    /// înseamnă că plata e încă în curs ori a eșuat: nu e o plată.
    /// </summary>
    private static bool IsPaid(Session session) =>
        session.PaymentStatus is "paid" or "no_payment_required";

    /// <summary>
    /// Când cade următoarea încasare, pornind de la cea de acum. O lună sau un an — nu mai există
    /// o zi fixă a săptămânii: abonamentul se reînnoiește la aniversarea plății.
    /// </summary>
    private static DateTime NextBillingFrom(DateTime fromUtc, SubscriptionBillingCycle cycle) =>
        cycle == SubscriptionBillingCycle.Annual ? fromUtc.AddYears(1) : fromUtc.AddMonths(1);

    /// <summary>
    /// Abonamentul Stripe căruia îi aparține factura. Din API-ul „basil" încoace id-ul stă în
    /// <c>parent</c> — pe factură și pe fiecare linie. <c>InvoiceLineItem.SubscriptionId</c> a rămas
    /// în SDK, dar nu mai e citit din JSON: era mereu null, așa că nicio reînnoire nu se înregistra.
    /// </summary>
    private static string? SubscriptionIdOf(Stripe.Invoice invoice) =>
        invoice.Parent?.SubscriptionDetails?.SubscriptionId
        ?? invoice.Lines?.Data?
            .Select(line => line.Parent?.SubscriptionItemDetails?.Subscription)
            .FirstOrDefault(id => !string.IsNullOrEmpty(id));

    /// <summary>Cum se numește ciclul pe factură și în emailul de confirmare.</summary>
    private static string CycleLabel(SubscriptionBillingCycle cycle) =>
        cycle == SubscriptionBillingCycle.Annual ? "abonament anual" : "abonament lunar";

    private static int MonthsOf(SubscriptionBillingCycle cycle) => cycle == SubscriptionBillingCycle.Annual ? 12 : 1;

    /// <summary>
    /// Ciclul din metadata sesiunii („plan:solo|cycle:Annual”). Lipsa lui înseamnă lunar: așa
    /// arată sesiunile create înainte ca ciclul să existe.
    /// </summary>
    private static SubscriptionBillingCycle ParseCycle(string metadata)
    {
        foreach (string part in metadata.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("cycle:", StringComparison.OrdinalIgnoreCase)
                && Enum.TryParse(part[6..], ignoreCase: true, out SubscriptionBillingCycle parsed))
            {
                return parsed;
            }
        }

        return SubscriptionBillingCycle.Monthly;
    }

    /// <summary>
    /// A bifat clientul contul BCR? Lipsa marcajului înseamnă „nu": o reducere presupusă din
    /// tăcere e o reducere pe care n-a cerut-o nimeni.
    /// </summary>
    private static bool ParseBcrRequested(string metadata) =>
        metadata.Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals("bcr:1", StringComparison.OrdinalIgnoreCase));

    private static SubscriptionPlan ParsePlan(string metadata)
    {
        if (metadata.Split('|')[0].Equals("plan:fleet", StringComparison.OrdinalIgnoreCase))
        {
            return SubscriptionPlan.Fleet;
        }
        // metadata format: "plan:pfalone|cycle:Monthly|addons:open-banking"
        string planPart = metadata;
        int pipeIdx = metadata.IndexOf('|');
        if (pipeIdx > 0)
        {
            planPart = metadata[..pipeIdx];
        }

        // Sesiunile deschise înainte de planurile noi: Solo era fără contabilitate, ca PFAlone;
        // Start și Pro o includeau, ca PFA Full.
        if (planPart.Contains("pfalone", StringComparison.OrdinalIgnoreCase)
            || planPart.Contains("solo", StringComparison.OrdinalIgnoreCase))
        {
            return SubscriptionPlan.PfaAlone;
        }

        return SubscriptionPlan.PfaFull;
    }

    /// <summary>Opțiunile plătite din metadata sesiunii („addons:open-banking,cash-register”).</summary>
    private static (bool OpenBanking, bool CashRegister) ParseAddons(string metadata)
    {
        string? part = metadata.Split('|', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(p => p.StartsWith("addons:", StringComparison.OrdinalIgnoreCase));

        if (part is null)
        {
            return (false, false);
        }

        string[] keys = part["addons:".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (
            keys.Contains("open-banking", StringComparer.OrdinalIgnoreCase),
            keys.Contains("cash-register", StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Confirmă plata avansului pe dosarul de înființare și, dacă e cazul, trimite arhiva la
    /// Consulto. Cele două sunt un singur drum, în ordinea asta:
    ///
    /// <c>plata_in_asteptare → plata_confirmata → trimis_consulto</c>
    ///
    /// Confirmarea plății se salvează separat, înaintea trimiterii: dacă arhiva nu se poate
    /// produce acum, dosarul rămâne în <c>PaymentConfirmed</c> și adminul poate relua trimiterea
    /// din endpointul dedicat. Trimiterea propriu-zisă e a lui <see cref="ConsultoDossierSender"/>
    /// — un singur loc, ca poarta de plată să nu poată fi ocolită pe vreo ramură.
    ///
    /// Nu aruncă niciodată: un webhook care pică din cauza unui email ar fi reîncercat de Stripe
    /// și ar dubla înregistrarea plății.
    /// </summary>
    private async Task ConfirmPaymentAndSendToConsultoAsync(
        Guid pfaRegistrationId,
        long amountBani,
        string stripeEventId,
        CancellationToken ct)
    {
        try
        {
            CompanyFormationRequest? request = await context.CompanyFormationRequests
                .FirstOrDefaultAsync(r => r.PfaRegistrationId == pfaRegistrationId, ct);

            if (request is null)
            {
                return;
            }

            // Deja trimis: nici același event repetat, nici altul nou nu au ce retrimite.
            if (request.SentToConsultoAtUtc is not null)
            {
                logger.LogInformation(
                    "Dosarul {PfaRegistrationId} a plecat deja la Consulto la {SentAt}; "
                        + "evenimentul {StripeEventId} se ignoră.",
                    pfaRegistrationId,
                    request.SentToConsultoAtUtc,
                    stripeEventId);
                return;
            }

            ConsultoDossierSender.MarkPaymentConfirmed(request);
            await context.SaveChangesAsync(ct);

            Result sent = await consultoDossierSender.SendAsync(
                pfaRegistrationId, amountBani, stripeEventId, ct);

            if (sent.IsFailure)
            {
                logger.LogWarning(
                    "Dosarul {PfaRegistrationId} e plătit, dar nu a putut pleca la Consulto: {Error}.",
                    pfaRegistrationId,
                    sent.Error.Description);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Trimiterea arhivei pentru dosarul {PfaRegistrationId} a eșuat.",
                pfaRegistrationId);
        }
    }

    private static string BuildDescriptionFromSession(Session session)
    {
        return session.LineItems?.Data?.FirstOrDefault()?.Description
            ?? "Serviciu individual RIDElance";
    }

    private static string BuildOneTimeDescription(Session session)
    {
        string? metadata = session.Metadata?.GetValueOrDefault("customMetadata");
        if (!string.IsNullOrWhiteSpace(metadata))
        {
            if (metadata.Contains("infiintare_pfa", StringComparison.OrdinalIgnoreCase))
            {
                return "Înființare PFA";
            }

            if (metadata.Contains("sediu_social", StringComparison.OrdinalIgnoreCase))
            {
                return "Găzduire Sediu Social";
            }

            if (metadata.Contains("start_ride", StringComparison.OrdinalIgnoreCase))
            {
                return "Start Ride";
            }
        }

        return BuildDescriptionFromSession(session);
    }

    private async Task SendPaymentNotificationsAsync(Guid userId, string description, decimal amountLei, string mode, CancellationToken ct)
    {
        // 1. Create In-App Notification
        string notificationText = PaymentNotificationTexts.Text(description, amountLei, mode == "payment");

        var notification = new Notification
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Text = notificationText,
            Type = NotificationTypes.PaymentConfirmed,
            IsRead = false,
            CreatedAtUtc = DateTime.UtcNow
        };
        context.Notifications.Add(notification);
        await context.SaveChangesAsync(ct);

        // 2. Load User with PushSubscriptions to send Push
        User? user = await context.Users
            .Include(u => u.PushSubscriptions)
            .FirstOrDefaultAsync(u => u.Id == userId, ct);

        if (user != null)
        {
            string pushTitle = "Plată confirmată";
            string pushBody = PaymentNotificationTexts.PushBody(description, amountLei, mode == "payment");

            // Keep push body very short (under 50 chars)
            if (pushBody.Length > 50)
            {
                pushBody = pushBody[..47] + "...";
            }

            Uri? appBaseUri = Uri.TryCreate(configuration["App:BaseUrl"], UriKind.Absolute, out Uri? parsedBase) ? parsedBase : null;
            string relativePath = $"/app/notificari/{notification.Id}";
            string deepLink = appBaseUri is null ? relativePath : new Uri(appBaseUri, relativePath).ToString();

            foreach (PushSubscription sub in user.PushSubscriptions)
            {
                try
                {
                    await webPushService.SendPushNotificationAsync(sub, pushTitle, pushBody, deepLink, ct);
                }
                catch
                {
                    // Ignore push failures
                }
            }
        }
    }
}
