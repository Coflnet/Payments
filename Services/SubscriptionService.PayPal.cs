using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.PayPal;
using Coflnet.Payments.Services.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Coflnet.Payments.Services;

/// <summary>
/// PayPal Subscriptions. Only subscriptions created by the checkout endpoint (recorded as a PaymentRequest)
/// are accepted, and only once PayPal reports them ACTIVE. Paid periods are granted per sale
/// (reference paypal-sale-{id}) for exactly the price this service set.
/// </summary>
public partial class SubscriptionService
{
    private const string PayPalCancelReason = "Cancelled by the customer";
    private const string ExpiredCodeCancelReason = "Approved after the discount code of the checkout expired";

    /// <summary>
    /// How long after its discount code expired a checkout started before the expiry may still be approved at the
    /// discounted price; the same as the 24 hours a Stripe checkout session stays open.
    /// </summary>
    internal static readonly TimeSpan ExpiredCodeGrace = TimeSpan.FromHours(24);

    private IPayPalSubscriptionApi PayPalApi =>
        paypal ?? throw new ApiException("PayPal subscriptions are not available.");

    private PayPalPlanCatalog PayPalPlans =>
        paypalPlans ?? throw new ApiException("PayPal subscriptions are not available.");

    /// <summary>
    /// The custom_id of a PayPal subscription created for this user and plan
    /// </summary>
    public static string PayPalCustomId(int productId, string userId) => $"{productId};{userId}";

    /// <summary>
    /// BILLING.SUBSCRIPTION.* events: synchronizes the state. On activation the first payment is granted as well
    /// if PayPal already lists it (PAYMENT.SALE.COMPLETED grants the same sale id, so this never grants twice).
    /// </summary>
    public Task<IReadOnlyList<SubscriptionPaymentOutcome>> PayPalSubscriptionChanged(string subscriptionId) =>
        WithSubscriptionLock<IReadOnlyList<SubscriptionPaymentOutcome>>(subscriptionId, async () =>
        {
            var remote = await PayPalApi.Get(subscriptionId);
            var subscription = await EnsurePayPalSubscription(remote);
            if (subscription == null)
                return [];
            await ApplyPayPalState(subscription, remote);
            await context.SaveChangesAsync();
            if (!await LinkPayPalContinuation(subscription, remote))
                return [];
            var trial = await StartPayPalTrial(subscription, remote);
            List<SubscriptionPaymentOutcome> outcomes = trial == null ? [] : [trial];
            if (!IsPastApproval(remote.Status) || remote.BillingInfo?.LastPayment == null)
                return outcomes;
            outcomes.AddRange(await GrantListedPayPalSales(subscription, remote));
            return outcomes;
        });

    /// <summary>
    /// A subscription on a trial plan variant (<see cref="PayPalPlanCatalog.TrialDays"/>) that PayPal activated before any sale started its
    /// free trial: access until PayPal's first billing time. Returns the trial's confirmation while it was not published.
    /// </summary>
    private async Task<SubscriptionPaymentOutcome> StartPayPalTrial(UserSubscription subscription, PayPalSubscription remote)
    {
        if (await PayPalPlans.TrialDays(remote.PlanId, (TopUpProduct)subscription.Product) is not int days)
            return null;
        var start = ParseTime(remote.StartTime) ?? DateTime.UtcNow;
        await RecordPayPalTrial(subscription, remote, days, start);
        return await TrialConfirmation(subscription, days, await PayPalCheckoutRequestId(subscription), new TrialStart(start));
    }

    private async Task RecordPayPalTrial(UserSubscription subscription, PayPalSubscription remote, int days, DateTime start)
    {
        if (subscription.TrialEndsAt != null || (remote.Status != "ACTIVE" && remote.BillingInfo?.LastPayment == null)
            || await HasGrantedPeriod(subscription))
            return;
        // If a sale arrived first, NextBillingTime already points to a paid renewal.
        var next = remote.BillingInfo?.LastPayment == null ? ParseTime(remote.BillingInfo?.NextBillingTime) : null;
        await GrantTrialAccess(subscription, next ?? start.AddDays(days), days, start);
        await ApplyPayPalState(subscription, remote);
        await context.SaveChangesAsync();
    }

    /// <summary>The subscription as PayPal reports it now (its last failed payment explains a BILLING.SUBSCRIPTION.PAYMENT.FAILED)</summary>
    public Task<PayPalSubscription> PayPalSubscriptionDetails(string subscriptionId) => PayPalApi.Get(subscriptionId);

    /// <summary>
    /// PAYMENT.SALE.COMPLETED of a subscription (resource.billing_agreement_id): grants the paid period once.
    /// </summary>
    public Task<SubscriptionPaymentOutcome> PayPalSaleCompleted(PayPalSale sale)
    {
        if (sale?.State != "completed" || string.IsNullOrEmpty(sale.BillingAgreementId))
            return Task.FromResult<SubscriptionPaymentOutcome>(null);
        return WithSubscriptionLock(sale.BillingAgreementId, async () =>
        {
            var remote = await PayPalApi.Get(sale.BillingAgreementId);
            if (!IsPastApproval(remote.Status))
                throw new ApiException($"PayPal subscription {remote.Id} is not active yet; retry the sale later");
            var subscription = await EnsurePayPalSubscription(remote);
            if (subscription == null)
            {
                await MarkForManualRefund(SubscriptionProviders.PayPal, sale.Id, null, ParseMoney(sale.Amount?.Total) ?? 0, sale.Amount?.Currency,
                    $"PayPal sale {sale.Id} of subscription {remote.Id}, which was not sold by this service");
                return null;
            }
            if (!await LinkPayPalContinuation(subscription, remote))
            {
                await MarkForManualRefund(SubscriptionProviders.PayPal, sale.Id, subscription, ParseMoney(sale.Amount?.Total) ?? 0, sale.Amount?.Currency,
                    $"PayPal sale {sale.Id} of {remote.Id}, a refused extension of a subscription that could no longer be extended");
                return null;
            }
            if (subscription.TrialEndsAt == null && await PayPalPlans.TrialDays(remote.PlanId, (TopUpProduct)subscription.Product) is int days
                && ParseTime(remote.StartTime) is DateTime start)
                await RecordPayPalTrial(subscription, remote, days, start);
            var outcome = await GrantPayPalSale(subscription, sale, PayerCountry(remote));
            // After the grant, so a cancelled subscription ends with the period this sale paid for.
            await ApplyPayPalState(subscription, remote);
            await context.SaveChangesAsync();
            return outcome;
        });
    }

    /// <summary>
    /// PAYMENT.SALE.REFUNDED/REVERSED: the sale state from PayPal's API decides whether the period is revoked.
    /// </summary>
    public async Task<PayPalSale> PayPalSaleRefunded(string saleId)
    {
        var sale = await PayPalApi.GetSale(saleId);
        if (sale?.Id != saleId || string.IsNullOrEmpty(sale.BillingAgreementId))
            return null;
        await WithSubscriptionLock(sale.BillingAgreementId, async () =>
        {
            var subscription = await FindProviderSubscription(SubscriptionProviders.PayPal, sale.BillingAgreementId);
            if (subscription == null)
            {
                logger.LogWarning("Refund for PayPal sale {SaleId} of unknown subscription {SubscriptionId}", saleId, sale.BillingAgreementId);
                return false;
            }
            var payment = new DisputedPayment(sale.Id, "payment", ParseTime(sale.CreateTime) ?? DateTime.UtcNow);
            // A reversed sale is a chargeback, not a refund: it cancels and a won dispute can restore it
            if (sale.State == "reversed")
                await ApplyDispute(subscription, payment);
            else
                await ApplyInvoiceRefund(subscription, sale.Id, payment.BillingReason, payment.CreatedAt, sale.State == "refunded");
            return true;
        });
        return sale;
    }

    private async Task<IReadOnlyList<SubscriptionPaymentOutcome>> GrantListedPayPalSales(UserSubscription subscription, PayPalSubscription remote)
    {
        var outcomes = new List<SubscriptionPaymentOutcome>();
        try
        {
            var start = (ParseTime(remote.CreateTime) ?? subscription.CreatedAt).AddDays(-1);
            var transactions = await PayPalApi.Transactions(subscription.ExternalId, start, DateTime.UtcNow.AddDays(1));
            foreach (var transaction in transactions.Where(t => t.Status == "COMPLETED"))
            {
                var outcome = await GrantListedPayPalSale(subscription, transaction, PayerCountry(remote));
                if (outcome != null)
                    outcomes.Add(outcome);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "PayPal subscription {SubscriptionId} is active but its first payment could not be checked; waiting for PAYMENT.SALE.COMPLETED",
                subscription.ExternalId);
        }
        return outcomes;
    }

    private async Task<SubscriptionPaymentOutcome> GrantListedPayPalSale(UserSubscription subscription, PayPalTransaction transaction,
        string payerCountry)
    {
        var reference = SubscriptionProviders.GrantReference(SubscriptionProviders.PayPal, transaction.Id);
        if (await IsGranted(subscription.User.ExternalId, reference))
            return null;
        // The transaction list is only used when its id is provably the sale id PAYMENT.SALE.COMPLETED carries.
        var sale = await PayPalApi.GetSale(transaction.Id);
        if (sale?.Id != transaction.Id || sale.BillingAgreementId != subscription.ExternalId)
        {
            logger.LogError("PayPal transaction {TransactionId} of subscription {SubscriptionId} is not a matching sale; not granting it from the activation",
                transaction.Id, subscription.ExternalId);
            return null;
        }
        return await GrantPayPalSale(subscription, sale, payerCountry);
    }

    private async Task<SubscriptionPaymentOutcome> GrantPayPalSale(UserSubscription subscription, PayPalSale sale,
        string payerCountry)
    {
        if (await context.RefundedSubscriptionInvoices.AnyAsync(i => i.InvoiceId == sale.Id))
            return null;
        var reference = SubscriptionProviders.GrantReference(SubscriptionProviders.PayPal, sale.Id);
        // A redelivery of a granted sale returns it again so its recording can be retried.
        if (await IsGranted(subscription.User.ExternalId, reference))
            return await PayPalOutcome(subscription, sale, payerCountry);
        var paid = ParseMoney(sale.Amount?.Total) ?? 0;
        await ConvertPayPalRenewal(subscription);
        if (!PayPalSaleMatchesPrice(subscription, sale))
        {
            await MarkForManualRefund(SubscriptionProviders.PayPal, sale.Id, subscription, paid, sale.Amount?.Currency,
                $"PayPal sale {sale.Id} of {subscription.ExternalId} paid {sale.Amount?.Total} {sale.Amount?.Currency}, agreed {subscription.PriceCents} cents {subscription.Currency}");
            return null;
        }
        await AdoptPreviousSlots(subscription);
        await AdoptSwitchedAccess(subscription);
        var first = await IsFirstGrantedPayment(subscription, reference);
        await SwitchToRecurringPrice(subscription);
        if (await GrantPaidPeriod(subscription.User.ExternalId, (TopUpProduct)subscription.Product, await AccessHolder(subscription), reference) && first)
            await RecordDoubleSubscription(subscription.User.ExternalId, (TopUpProduct)subscription.Product, SubscriptionProviders.PayPal, subscription.ExternalId);
        subscription.PaymentAmount = sale.Amount.Total + " " + sale.Amount.Currency;
        await context.SaveChangesAsync();
        return await PayPalOutcome(subscription, sale, payerCountry);
    }

    /// <summary>
    /// The only payer country PayPal returns without extra permissions. Subscription details carry no payer address:
    /// `subscriber` has name, email, payer_id, shipping_address (never returned with shipping_preference NO_SHIPPING,
    /// which we use) and payment_source.card.billing_address (only for card funded subscriptions). The PAYMENT.SALE.*
    /// resource has no payer fields either. Wallet funded subscriptions therefore have no country evidence from PayPal
    /// (null); the Transaction Search API would need an extra permission and is deliberately not used.
    /// </summary>
    private static string PayerCountry(PayPalSubscription remote)
    {
        var code = remote.Subscriber?.ShippingAddress?.Address?.CountryCode
            ?? remote.Subscriber?.PaymentSource?.Card?.BillingAddress?.CountryCode;
        return code?.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// A "first payment only" code priced the first cycle lower: once that sale is granted, renewals are agreed at the
    /// recurring price the checkout recorded.
    /// </summary>
    private async Task SwitchToRecurringPrice(UserSubscription subscription)
    {
        var recurring = await context.PaymentRequests
            .Where(r => r.Provider == SubscriptionProviders.PayPal && r.SessionId == subscription.ExternalId)
            .Select(r => r.RecurringAmount).FirstOrDefaultAsync();
        if (recurring != null)
            subscription.PriceCents = SubscriptionPricing.ToCents(recurring.Value);
        if (subscription.RenewalProduct == null)
            subscription.RenewalPriceCents = null;
    }

    /// <summary>
    /// PayPal sales are direct sales: the paid gross contains the VAT of the checkout country, which is reported
    /// separately; the EUR amount (creator shares) is the net part.
    /// </summary>
    private async Task<SubscriptionPaymentOutcome> PayPalOutcome(UserSubscription subscription, PayPalSale sale, string payerCountry)
    {
        var paid = ParseMoney(sale.Amount?.Total) ?? 0;
        var country = await PayPalVatCountry(subscription);
        var (net, vat, rate) = VatSplit(paid, country);
        var first = await IsFirstPayPalSale(subscription, sale);
        var outcome = new SubscriptionPaymentOutcome(subscription, (TopUpProduct)subscription.Product, sale.Id, paid,
            sale.Amount?.Currency?.ToUpperInvariant(), country, null, null, null,
            ParseTime(sale.CreateTime) ?? DateTime.UtcNow, net, false, vat, rate,
            await PayPalEvidence(subscription, country, payerCountry, sale.Id), !first,
            TermSwitch: first ? await PayPalTermSwitchInfo(subscription, sale) : null,
            FollowsTrial: first && subscription.TrialEndsAt != null);
        return await WithPayPalDeclaration(outcome, first);
    }

    /// <summary>Whether the sale's grant is the subscription's first one (also when it is delivered again later)</summary>
    private Task<bool> IsFirstPayPalSale(UserSubscription subscription, PayPalSale sale) =>
        IsFirstGrantedPayment(subscription, SubscriptionProviders.GrantReference(SubscriptionProviders.PayPal, sale.Id));

    /// <summary>
    /// PayPal does not let us refuse a payer by country after the fact, so a payer country that differs from the
    /// checkout (VAT) country is recorded and logged, not rejected.
    /// </summary>
    private async Task<PaymentEvidence> PayPalEvidence(UserSubscription subscription, string checkoutCountry, string payerCountry, string saleId)
    {
        if (payerCountry != null && checkoutCountry != null && payerCountry != checkoutCountry)
            logger.LogWarning("PayPal sale {SaleId} of {SubscriptionId}: payer country {PayerCountry} differs from the checkout (VAT) country {CheckoutCountry}",
                saleId, subscription.ExternalId, payerCountry, checkoutCountry);
        var ip = await context.PaymentRequests
            .Where(r => r.Provider == SubscriptionProviders.PayPal && r.SessionId == subscription.ExternalId)
            .OrderByDescending(r => r.Id).Select(r => r.CreateOnIp).FirstOrDefaultAsync();
        return new PaymentEvidence(ip?.ToString(), checkoutCountry, payerCountry, null, subscription.CheckoutRegion);
    }

    /// <summary>
    /// The country whose VAT the price of a PayPal subscription contains: the verified country of its checkout, fixed
    /// for the subscription's lifetime (the user's remembered country changes with later purchases).
    /// </summary>
    private async Task<string> PayPalVatCountry(UserSubscription subscription)
    {
        var country = await context.PaymentRequests
            .Where(r => r.Provider == SubscriptionProviders.PayPal && r.SessionId == subscription.ExternalId)
            .OrderByDescending(r => r.Id).Select(r => r.Country).FirstOrDefaultAsync();
        if (country != null)
            return country;
        logger.LogWarning("PayPal subscription {SubscriptionId} has no checkout country; splitting its VAT with the user's current country",
            subscription.ExternalId);
        return subscription.User.Country;
    }

    private static bool PayPalSaleMatchesPrice(UserSubscription subscription, PayPalSale sale) =>
        subscription.PriceCents != null && ParseMoney(sale.Amount?.Total) is decimal paid
        && SubscriptionPricing.ToCents(paid) == subscription.PriceCents
        && string.Equals(sale.Amount.Currency, subscription.Currency, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Loads the local row or creates it from the PaymentRequest the checkout stored.
    /// Returns null for subscriptions this service did not create.
    /// </summary>
    private async Task<UserSubscription> EnsurePayPalSubscription(PayPalSubscription remote)
    {
        var existing = await FindProviderSubscription(SubscriptionProviders.PayPal, remote.Id);
        if (existing != null)
            return existing;
        var request = await context.PaymentRequests.Include(r => r.User).Include(r => r.ProductId)
            .Where(r => r.Provider == SubscriptionProviders.PayPal && r.SessionId == remote.Id)
            .OrderByDescending(r => r.Id).FirstOrDefaultAsync();
        var plan = await PlanBySlug(request?.ProductId?.Slug);
        var rejection = await PayPalCheckoutRejection(remote, request, plan);
        if (rejection != null)
        {
            logger.LogWarning("Ignoring PayPal subscription {SubscriptionId}: {Reason}", remote.Id, rejection);
            return null;
        }
        if (!IsPastApproval(remote.Status))
            return null; // fulfil only once the buyer approved and PayPal activated the subscription
        if (await ApprovedAfterCodeExpired(request, remote, plan))
        {
            await RejectExpiredCheckout(remote, request);
            return null;
        }
        var subscription = new UserSubscription
        {
            User = request.User,
            Product = plan,
            ProviderSlug = SubscriptionProviders.PayPal,
            ExternalId = remote.Id,
            CreatedAt = ParseTime(remote.CreateTime) ?? DateTime.UtcNow,
            PriceCents = SubscriptionPricing.ToCents(request.Amount),
            Currency = plan.CurrencyCode?.ToUpperInvariant(),
            ProviderPlanId = remote.PlanId,
            CheckoutCountry = request.Country,
            CheckoutRegion = request.CheckoutRegion,
            CreatorCode = request.CreatorCode,
            DiscountCode = request.DiscountCode
        };
        await ApplyPayPalRenewalTerms(subscription, request, remote.PlanId);
        request.State = PaymentRequest.Status.PAID;
        request.UpdatedAt = DateTime.UtcNow;
        return await GetOrCreateSubscriptionAsync(subscription);
    }

    /// <summary>
    /// A 13 or 52 week subscription on a plan whose REGULAR cycles last 4 weeks continues as the 4-week plan of its tier at the
    /// REGULAR price of the checkout. One on a plan made before the 4-week renewal renews for its full period (it can only be
    /// moved with the payer's approval) and gets no renewal terms.
    /// </summary>
    private async Task ApplyPayPalRenewalTerms(UserSubscription subscription, PaymentRequest request, string planId)
    {
        var plan = (TopUpProduct)subscription.Product;
        if (!SubscriptionRenewal.ContinuesAsFourWeeks(plan))
        {
            if (request.RecurringAmount is decimal recurring)
                subscription.RenewalPriceCents = SubscriptionPricing.ToCents(recurring);
            return;
        }
        if (await PayPalPlans.RenewalWeeks(planId, plan) != SubscriptionRenewal.RenewalWeeks)
        {
            logger.LogWarning("PayPal subscription {SubscriptionId} is on plan {PlanId}, which renews every {Weeks} weeks; it can not continue every 4 weeks without the payer's approval",
                subscription.ExternalId, planId, IntervalWeeks(plan.OwnershipSeconds));
            return;
        }
        subscription.RenewalProduct = await renewalPlans.Find(plan);
        subscription.RenewalPriceCents = subscription.RenewalProduct == null ? null
            : SubscriptionPricing.ToCents(request.RecurringAmount ?? request.Amount);
        if (subscription.RenewalProduct == null)
            logger.LogError("PayPal subscription {SubscriptionId} of {Plan} renews every 4 weeks but no 4-week plan of its tier was found",
                subscription.ExternalId, plan.Slug);
    }

    /// <summary>
    /// A checkout priced with a discount code must be approved before the code expired plus <see cref="ExpiredCodeGrace"/>.
    /// On a trial, the first payment can arrive after the offer expired even though the buyer approved it in time.
    /// </summary>
    private async Task<bool> ApprovedAfterCodeExpired(PaymentRequest request, PayPalSubscription remote, TopUpProduct plan)
    {
        if (request.ExpiresAt is not DateTime expiry)
            return false;
        var approved = await PayPalPlans.TrialDays(remote.PlanId, plan) != null
            ? ParseTime(remote.StartTime) ?? ParseTime(remote.StatusUpdateTime)
            : ParseTime(remote.BillingInfo?.LastPayment?.Time);
        return (approved ?? DateTime.UtcNow) > expiry + ExpiredCodeGrace;
    }

    /// <summary>
    /// Cancels the subscription at PayPal; its sales are not granted and are marked for a manual refund when they arrive.
    /// </summary>
    private async Task RejectExpiredCheckout(PayPalSubscription remote, PaymentRequest request)
    {
        logger.LogError("PayPal subscription {SubscriptionId} was approved after its discount code expired at {ExpiresAt}; cancelling it, its payments need a manual refund",
            remote.Id, request.ExpiresAt);
        if (remote.Status is "ACTIVE" or "SUSPENDED")
            await PayPalApi.Cancel(remote.Id, ExpiredCodeCancelReason);
        request.State = PaymentRequest.Status.REJECTED;
        request.UpdatedAt = DateTime.UtcNow;
        await context.SaveChangesAsync();
    }

    private async Task<string> PayPalCheckoutRejection(PayPalSubscription remote, PaymentRequest request, TopUpProduct plan)
    {
        if (request == null || plan == null)
            return "no checkout of a subscription plan was recorded for it";
        if (!await PayPalPlans.IsPlanOf(remote.PlanId, plan))
            return $"plan {remote.PlanId} is not the PayPal plan of {plan.Slug}";
        if (remote.CustomId != PayPalCustomId(plan.Id, request.User.ExternalId))
            return $"custom_id {remote.CustomId} does not match the checkout";
        return null;
    }

    private async Task ApplyPayPalState(UserSubscription subscription, PayPalSubscription remote)
    {
        subscription.Status = remote.Status switch
        {
            "ACTIVE" => "active",
            "SUSPENDED" => "paused",
            "CANCELLED" => "cancelled",
            "EXPIRED" => "expired",
            _ => "pending"
        };
        if (subscription.Status == "active" && InTrial(subscription, DateTime.UtcNow) && !await HasGrantedPeriod(subscription))
            subscription.Status = "on_trial";
        if (ParseTime(remote.BillingInfo?.NextBillingTime) is DateTime next)
            subscription.RenewsAt = next;
        subscription.EndsAt = subscription.Status switch
        {
            // PayPal cancels immediately; the already paid period still runs out.
            "cancelled" => subscription.EndsAt ?? await AccessExpiry(subscription) ?? subscription.RenewsAt,
            "expired" => subscription.EndsAt ?? DateTime.UtcNow,
            _ => null
        };
        subscription.ProviderPlanId = remote.PlanId ?? subscription.ProviderPlanId;
        subscription.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// ACTIVE, or a later state of a subscription that was active (a payment may complete just before a cancellation)
    /// </summary>
    private static bool IsPastApproval(string status) => status is "ACTIVE" or "SUSPENDED" or "CANCELLED" or "EXPIRED";

    internal static DateTime? ParseTime(string time) =>
        DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed : null;

    internal static decimal? ParseMoney(string value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private sealed class PayPalProvider(SubscriptionService service) : ISubscriptionProvider
    {
        public string Slug => SubscriptionProviders.PayPal;

        // PayPal cancellation is immediate and final.
        public bool CanResume(UserSubscription subscription) => false;

        public bool CanChangePlan(UserSubscription subscription) => false;

        public bool OffersPlan(TopUpProduct plan) => false;

        public async Task CancelAtPeriodEnd(UserSubscription subscription)
        {
            // A subscription continued by its extension was cancelled at PayPal already; cancelling it again cancels the extension
            if (subscription.Status is not ("cancelled" or "expired"))
                await service.PayPalApi.Cancel(subscription.ExternalId, PayPalCancelReason);
            subscription.Status = "cancelled";
            subscription.EndsAt = await service.AccessExpiry(subscription) ?? subscription.RenewsAt;
            subscription.UpdatedAt = DateTime.UtcNow;
        }

        public Task Resume(UserSubscription subscription) =>
            throw new ApiException("PayPal subscriptions can not be resumed.");

        public Task<SubscriptionChangeResult> ChangePlan(UserSubscription subscription, TopUpProduct target) =>
            throw new ApiException("PayPal subscriptions can not change plans.");

        public async Task<IReadOnlyList<SubscriptionInvoice>> GetInvoices(UserSubscription subscription)
        {
            var transactions = await service.PayPalApi.Transactions(subscription.ExternalId,
                subscription.CreatedAt.AddDays(-1), DateTime.UtcNow.AddDays(1));
            return transactions.OrderBy(t => t.Time).Select((t, index) => ToInvoice(t, index == 0)).Reverse().ToList();
        }

        private static SubscriptionInvoice ToInvoice(PayPalTransaction transaction, bool first)
        {
            var gross = transaction.AmountWithBreakdown?.GrossAmount;
            var total = (int)SubscriptionPricing.ToCents(ParseMoney(gross?.Value) ?? 0);
            var status = transaction.Status switch
            {
                "COMPLETED" => "paid", "REFUNDED" => "refunded", "PARTIALLY_REFUNDED" => "partial_refund",
                _ => transaction.Status?.ToLowerInvariant()
            };
            return new SubscriptionInvoice
            {
                Id = transaction.Id, BillingReason = first ? "initial" : "renewal", Status = status, StatusFormatted = status,
                Refunded = status == "refunded", Currency = gross?.CurrencyCode, Total = total, Subtotal = total,
                TotalFormatted = gross?.Value + " " + gross?.CurrencyCode,
                CreatedAt = ParseTime(transaction.Time) ?? DateTime.UtcNow, UpdatedAt = ParseTime(transaction.Time) ?? DateTime.UtcNow
            };
        }

        public async Task<RefundResponse> RefundInvoice(UserSubscription subscription, SubscriptionInvoice invoice, int? amountCents)
        {
            var refund = await service.PayPalApi.RefundSale(invoice.Id, amountCents / 100m, invoice.Currency);
            var refunded = (int)SubscriptionPricing.ToCents(ParseMoney(refund?.Amount?.Total) ?? 0);
            var full = refund?.State == "completed" && (amountCents == null || refunded >= invoice.Total);
            return new RefundResponse
            {
                Id = invoice.Id, Refunded = full, RefundedAmount = refunded,
                Status = refund?.State != "completed" ? refund?.State : full ? "refunded" : "partial_refund"
            };
        }
    }
}
