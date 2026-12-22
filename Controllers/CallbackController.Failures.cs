using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.CoinGate;
using Coflnet.Payments.Models.LemonSqueezy;
using Coflnet.Payments.Services;
using Coflnet.Payments.Services.Subscriptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Stripe;
using SubscriptionService = Coflnet.Payments.Services.SubscriptionService;
using StripeMetadata = Coflnet.Payments.Services.SubscriptionService.StripeMetadata;

namespace Payments.Controllers;

/// <summary>The checkout of a subscription as a webhook names it: its payment request (Stripe invoice metadata) or its Stripe session</summary>
internal sealed record CheckoutOf(int? RequestId, string SessionId);

/// <summary>
/// Records why payments failed on their <see cref="PaymentRequest"/> (<see cref="PaymentAttemptService"/>) from the webhooks of the
/// providers. Recording is best effort everywhere (<see cref="TryRecord"/>): it never fails a webhook, so it never keeps a payment from
/// being fulfilled nor the subscription sync of the same event from running. A decline never changes the request's State.
/// </summary>
public partial class CallbackController
{
    private const string StripeProvider = "stripe";
    private const string PayPalProvider = "paypal";

    /// <summary>Best effort recording for the paths that fulfil a payment</summary>
    private async Task TryRecord(Func<Task> record, string what)
    {
        try
        {
            await record();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not record payment attempt: {What}", what);
        }
    }

    /// <summary>
    /// A request found by its payment intent was paid (or is waiting for a refund): a charge.failed of that intent is an earlier,
    /// declined try that Stripe delivered late, and must not turn the credited payment into FAILED
    /// </summary>
    private static bool IsSettledByAnotherCharge(PaymentRequest.Status state) =>
        state is PaymentRequest.Status.PAID or PaymentRequest.Status.REFUND_PENDING or PaymentRequest.Status.REFUNDED;

    private static AttemptKey StripeKey(string id) => new(StripeProvider, id);
    private static AttemptKey PayPalKey(string id) => new(PayPalProvider, id);

    // ---- Stripe one-time and subscription checkouts ----

    /// <summary>checkout.session.expired and checkout.session.async_payment_failed; false for other events</summary>
    private async Task<bool> HandleStripeFailureEvent(Event stripeEvent)
    {
        if (stripeEvent.Data.Object is not Stripe.Checkout.Session session)
            return false;
        switch (stripeEvent.Type)
        {
            case EventTypes.CheckoutSessionExpired:
                await TryRecord(() => attempts.Expire(StripeKey(session.Id)), "stripe checkout expired");
                return true;
            case EventTypes.CheckoutSessionAsyncPaymentFailed:
                await TryRecord(() => FailStripeAsyncPayment(session), "stripe async payment failure");
                return true;
            default:
                return false;
        }
    }

    private async Task FailStripeAsyncPayment(Stripe.Checkout.Session session)
    {
        var intentId = session.PaymentIntentId;
        var error = string.IsNullOrEmpty(intentId) ? null : await stripeFailures.LastPaymentError(intentId);
        await attempts.Fail(StripeKey(session.Id), StripeFailure(error?.Code, error?.DeclineCode));
    }

    private static PaymentFailure StripeFailure(string code, string declineCode, string outcomeType = null) =>
        new(PaymentFailureClassifier.FromStripe(code, declineCode, outcomeType), code, declineCode);

    /// <summary>
    /// charge.failed. A request found by the payment intent is paid (a late decline of an earlier try, left alone) or failed by this
    /// handler before; any other decline is of an open checkout or a subscription invoice, which need a Stripe lookup to be found.
    /// </summary>
    private async Task<IActionResult> HandleStripeChargeFailed(Stripe.Charge charge)
    {
        var intentId = charge.PaymentIntentId;
        _logger.LogInformation("stripe charge failed {IntentId} {Failure}", intentId, StripeChargeFailure.Describe(charge));
        if (string.IsNullOrEmpty(intentId))
            return Ok(); // nothing of ours: a lookup by a missing intent would match any request without a session
        var request = await db.PaymentRequests.Where(t => t.SessionId == intentId).FirstOrDefaultAsync();
        if (request == null)
        {
            await TryRecord(() => RecordStripeChargeFailure(charge), "stripe charge failure");
            return Ok();
        }
        if (IsSettledByAnotherCharge(request.State))
        {
            _logger.LogInformation("Ignoring late charge failure of settled payment {IntentId} ({State})", intentId, request.State);
            return Ok();
        }
        await FailChargedRequest(request, intentId);
        await TryRecord(() => attempts.Fail(StripeKey(intentId), ChargeFailure(charge)), "stripe charge failure");
        return Ok();
    }

    /// <summary>Marks the request FAILED; failing again, its checkout session is expired at Stripe</summary>
    private async Task FailChargedRequest(PaymentRequest request, string intentId)
    {
        if (request.State != PaymentRequest.Status.FAILED)
        {
            request.State = PaymentRequest.Status.FAILED;
            await db.SaveChangesAsync();
            return;
        }
        var sessionId = await stripeFailures.SessionIdOfPaymentIntent(intentId);
        if (sessionId == null)
            return;
        _logger.LogInformation("stripe charge failed again, canceling session {IntentId} {SessionId}", intentId, sessionId);
        await stripeFailures.ExpireSession(sessionId);
    }

    private static PaymentFailure ChargeFailure(Stripe.Charge charge) =>
        StripeFailure(charge.FailureCode, charge.Outcome?.Reason, charge.Outcome?.Type);

    /// <summary>
    /// A decline of a payment intent no request knows yet: the open checkout session it belongs to, or else the subscription invoice it
    /// tried to pay. Invoices are always paid by a customer, so a charge without one needs no invoice lookup.
    /// </summary>
    private async Task RecordStripeChargeFailure(Stripe.Charge charge)
    {
        var intentId = charge.PaymentIntentId;
        var sessionId = await stripeFailures.SessionIdOfPaymentIntent(intentId);
        if (sessionId != null)
        {
            await attempts.Fail(StripeKey(sessionId), ChargeFailure(charge));
            return;
        }
        if (string.IsNullOrEmpty(charge.CustomerId) || subscriptionService == null)
            return;
        var invoice = await subscriptionService.StripeSubscriptionInvoiceForPayment(intentId, stripeFailures.FindInvoiceByPaymentIntent);
        if (invoice != null)
            await FailStripeInvoice(invoice, ChargeFailure(charge));
    }

    private Task RecordStripeProcessing(Stripe.Checkout.Session session) =>
        TryRecord(() => attempts.Processing(StripeKey(session.Id)), "stripe processing");

    /// <summary>The checkout code set the request FAILED; this adds the reason and the refused country</summary>
    private Task RecordStripeCountryRefusal(Stripe.Checkout.Session session, string country) => TryRecord(() => attempts.Fail(
        StripeKey(session.Id), new PaymentFailure(PaymentFailureReason.CountryNotSupported, "country_refused", null, country)),
        "stripe country refusal");

    /// <summary>The coins exist although the request could not be marked paid (a redelivery found the top-up already credited)</summary>
    private Task RecordStripeCredited(Stripe.Checkout.Session session) =>
        TryRecord(() => attempts.Grant(StripeKey(session.Id)), "stripe credited");

    /// <summary>
    /// Stripe replaces a one-time checkout's SessionId with the payment intent; the buyer still asks for it by its checkout session
    /// </summary>
    private static void KeepCheckoutSession(PaymentRequest request, string sessionId)
    {
        if (request.SessionId == sessionId)
            request.CheckoutSessionId = sessionId;
    }

    // ---- Stripe subscriptions ----

    /// <summary>Records failures of Stripe checkout and renewal invoices.</summary>
    private Task RecordStripeInvoicePaymentFailed(Invoice invoice) =>
        TryRecord(() => FailStripeInvoice(StripeInvoiceInfo.From(invoice)), "stripe invoice failure");

    private async Task FailStripeInvoice(StripeInvoiceInfo invoice, PaymentFailure failure = null)
    {
        // An update can bill either a plan change or a new period. It does not identify a renewal on its own.
        if (string.IsNullOrEmpty(invoice.SubscriptionId) || invoice.BillingReason is not ("subscription_create" or "subscription_cycle"))
            return;
        if (failure == null)
        {
            var error = await stripeFailures.GetInvoicePaymentError(invoice.Id);
            failure = StripeFailure(error?.Code, error?.DeclineCode);
        }
        var metadata = invoice.SubscriptionMetadata;
        var requestId = int.TryParse(metadata?.GetValueOrDefault(StripeMetadata.PaymentRequestId), out var id) ? id : (int?)null;
        var checkout = await attempts.FindCheckout(StripeProvider, requestId, null);
        if (invoice.BillingReason == "subscription_create")
        {
            if (checkout is { Granted: false })
                await attempts.FailSubscriptionCheckout(checkout.Id, failure);
            return;
        }
        var userId = metadata?.GetValueOrDefault(StripeMetadata.UserId) ?? checkout?.UserId;
        if (userId == null)
        {
            _logger.LogWarning("Failed Stripe invoice {InvoiceId} of {SubscriptionId} has no user, not recorded", invoice.Id, invoice.SubscriptionId);
            return;
        }
        var reference = SubscriptionProviders.GrantReference(StripeProvider, invoice.Id);
        if (await subscriptionService.IsGranted(userId, reference))
            return;
        var renewal = new RecordedRequest(userId, metadata?.GetValueOrDefault(StripeMetadata.ProductSlug) ?? checkout?.ProductSlug,
            Amount: StripeAmounts.FromMinorUnits(invoice.Total, invoice.Currency), RenewalSubscriptionId: invoice.SubscriptionId,
            Currency: invoice.Currency);
        await attempts.FailRenewal(StripeKey(invoice.Id), renewal, failure);
        // A concurrent invoice.paid may have finished before the failure row existed.
        if (await subscriptionService.IsGranted(userId, reference))
            await attempts.GrantRenewal(StripeKey(invoice.Id));
    }

    /// <summary>
    /// Marks a granted checkout or recovered renewal. Prorations and term switches have no payment attempt.
    /// </summary>
    internal Task RecordSubscriptionAttemptSuccess(SubscriptionPaymentOutcome outcome, string provider, CheckoutOf checkout)
    {
        if (outcome == null || outcome.IsProration || outcome.TermSwitch != null)
            return Task.CompletedTask;
        return TryRecord(() => outcome.IsRenewal
            ? GrantRenewal(outcome, provider)
            : GrantCheckout(outcome, provider, checkout), "subscription success");
    }

    private Task GrantRenewal(SubscriptionPaymentOutcome outcome, string provider)
    {
        if (provider == StripeProvider)
            return attempts.GrantRenewal(StripeKey(outcome.PaymentId));
        if (outcome.Subscription.User is not { } user)
            return Task.CompletedTask;
        return attempts.GrantOpenRenewals(provider, outcome.Subscription.ExternalId, user.Id, outcome.PaymentId, outcome.PaidAt);
    }

    private async Task GrantCheckout(SubscriptionPaymentOutcome outcome, string provider, CheckoutOf checkout)
    {
        // PayPal checkouts are keyed by the subscription id; Stripe's are named by the webhook (invoice metadata, trial session)
        var reference = provider == PayPalProvider ? outcome.Subscription.ExternalId : checkout?.SessionId;
        var request = await attempts.FindCheckout(provider, checkout?.RequestId, reference);
        if (request != null)
            await attempts.Grant(request.Id);
    }

    private static int? CheckoutRequestIdOf(Invoice invoice) =>
        int.TryParse(invoice.Parent?.SubscriptionDetails?.Metadata?.GetValueOrDefault(StripeMetadata.PaymentRequestId), out var id) ? id : null;

    // ---- PayPal one-time orders ----

    /// <summary>The approval was refused before capturing; orders without a request of ours have no buyer to tell</summary>
    private Task FailPayPalOrder(PaymentRequest request, string orderId, PaymentFailureReason reason, string country = null)
    {
        if (request?.User == null)
            return Task.CompletedTask;
        var refused = reason == PaymentFailureReason.CountryNotSupported ? country : null;
        return TryRecord(() => attempts.Fail(PayPalKey(orderId), new PaymentFailure(reason, OwnCode(reason), null, refused)),
            "paypal order refusal");
    }

    private static string OwnCode(PaymentFailureReason reason) => reason switch
    {
        PaymentFailureReason.CountryNotSupported => "country_refused",
        PaymentFailureReason.PurchaseLimitReached => "too_many_topups",
        PaymentFailureReason.ProviderError => "order_mismatch",
        _ => null
    };

    /// <summary>
    /// What capturing an approved order led to: pending, a buyer action, or a refusal; a completed capture is paid when its coins are credited
    /// </summary>
    private async Task RecordPayPalCapture(PaymentRequest request, string orderId, PayPalCaptureResult capture)
    {
        if (request?.User == null || capture.Outcome == PayPalCaptureOutcome.Completed)
            return;
        switch (capture.Outcome)
        {
            case PayPalCaptureOutcome.Pending:
                await attempts.Processing(PayPalKey(orderId));
                return;
            case PayPalCaptureOutcome.ActionRequired:
                await attempts.ActionRequired(PayPalKey(orderId), capture.Code);
                return;
            default:
                await attempts.Fail(PayPalKey(orderId), new PaymentFailure(capture.Reason, capture.Code));
                return;
        }
    }

    /// <summary>PAYMENT.CAPTURE.DENIED/DECLINED/PENDING: the capture is read again from PayPal, the order it belongs to is ours or ignored</summary>
    private async Task HandlePayPalCaptureProblem(JObject webhook, string eventType, string captureId)
    {
        var capture = (await paypalClient.Execute(new PayPalCheckoutSdk.Payments.CapturesGetRequest(captureId)))
            .Result<PayPalCheckoutSdk.Payments.Capture>();
        if (capture.Id != captureId)
        {
            _logger.LogWarning("Ignoring {EventType} for capture {CaptureId} because PayPal returned capture {ReturnedCaptureId}",
                eventType, captureId, capture.Id);
            return;
        }
        var orderId = webhook.SelectToken("resource.supplementary_data.related_ids.order_id")?.Value<string>();
        var request = ValidPayPalId(orderId) ? await FindPayPalRequest(orderId) : null;
        if (request?.User == null)
        {
            _logger.LogWarning("Ignoring {EventType} of capture {CaptureId}: no order of ours", eventType, captureId);
            return;
        }
        await RecordPayPalCaptureStatus(orderId, capture.Status?.ToUpperInvariant());
    }

    private Task RecordPayPalCaptureStatus(string orderId, string status)
    {
        if (status == "PENDING")
            return attempts.Processing(PayPalKey(orderId));
        if (status is not ("DENIED" or "DECLINED" or "FAILED"))
            return Task.CompletedTask;
        return attempts.Fail(PayPalKey(orderId), new PaymentFailure(PaymentFailureClassifier.FromPayPalCaptureStatus(status), status));
    }

    // ---- PayPal subscriptions ----

    /// <summary>
    /// BILLING.SUBSCRIPTION.PAYMENT.FAILED: PayPal's last failed payment of the subscription says why. It fails the checkout while the
    /// subscription was neither granted nor ever paid, otherwise it is a failed renewal (one request per failure time).
    /// </summary>
    internal Task RecordPayPalSubscriptionPaymentFailed(string subscriptionId, string eventTime) =>
        TryRecord(() => FailPayPalSubscriptionPayment(subscriptionId, eventTime), "paypal subscription payment failure");

    private async Task FailPayPalSubscriptionPayment(string subscriptionId, string eventTime)
    {
        var remote = await subscriptionService.PayPalSubscriptionDetails(subscriptionId);
        var billingInfo = remote?.BillingInfo;
        var failed = billingInfo?.LastFailedPayment;
        var failureTime = failed?.Time ?? eventTime;
        var failedAt = SubscriptionService.ParseTime(failureTime);
        if (failedAt != null && SubscriptionService.ParseTime(billingInfo?.LastPayment?.Time) >= failedAt)
            return;
        var reasonCode = failed?.ReasonCode;
        var failure = new PaymentFailure(PaymentFailureClassifier.FromPayPalSubscription(reasonCode), reasonCode);
        var checkout = await attempts.FindCheckout(PayPalProvider, null, subscriptionId);
        if (checkout is { Granted: false } && billingInfo?.LastPayment == null)
        {
            await attempts.FailSubscriptionCheckout(checkout.Id, failure);
            return;
        }
        var owner = await PayPalSubscriptionOwner(subscriptionId, checkout);
        if (owner == null)
        {
            _logger.LogWarning("Failed PayPal payment of {SubscriptionId} has no known user, not recorded", subscriptionId);
            return;
        }
        var renewal = owner with
        {
            Amount = SubscriptionService.ParseMoney(failed?.Amount?.Value), Currency = failed?.Amount?.CurrencyCode,
            RenewalSubscriptionId = subscriptionId, OccurredAt = failedAt
        };
        await attempts.FailRenewal(PayPalKey($"{subscriptionId}@{failureTime}"), renewal, failure);
    }

    private async Task<RecordedRequest> PayPalSubscriptionOwner(string subscriptionId, SubscriptionCheckout checkout)
    {
        var subscription = await db.Subscriptions.AsNoTracking()
            .Where(s => s.ExternalId == subscriptionId && s.ProviderSlug == PayPalProvider)
            .Select(s => new { UserId = s.User.ExternalId, ProductId = (int?)s.Product.Id }).FirstOrDefaultAsync();
        if (subscription?.UserId != null)
            return new RecordedRequest(subscription.UserId, ProductId: subscription.ProductId);
        return checkout?.UserId == null ? null : new RecordedRequest(checkout.UserId, checkout.ProductSlug);
    }

    // ---- CoinGate ----

    /// <summary>An expired, canceled or invalid (underpaid) CoinGate order; the callback was verified against CoinGate before</summary>
    private Task RecordCoinGateEnd(CoinGateCallback callback, string userId, int productId) =>
        TryRecord(() => EndCoinGateOrder(callback, userId, productId), "coingate end");

    private async Task EndCoinGateOrder(CoinGateCallback callback, string userId, int productId)
    {
        var order = new AttemptKey(PaymentAttemptService.CoinGate, callback.Id.ToString(CultureInfo.InvariantCulture));
        var request = new RecordedRequest(userId, ProductId: productId, Amount: callback.PriceAmount, Currency: callback.PriceCurrency);
        var reason = PaymentFailureClassifier.FromCoinGate(callback.Status);
        if (reason is null or PaymentFailureReason.CheckoutExpired)
            await attempts.EndCoinGate(order, request, expired: reason != null);
        else
            await attempts.FailCoinGate(order, request, new PaymentFailure(reason.Value, callback.Status));
    }

    // ---- Lemon Squeezy ----

    /// <summary>subscription_payment_failed: a failed renewal of the invoice (Lemon Squeezy tells no reason, so a decline)</summary>
    private Task RecordLemonSqueezyRenewalFailure(Data data, CustomData customData) =>
        TryRecord(() => FailLemonSqueezyRenewal(data, customData), "lemonsqueezy renewal failure");

    private async Task FailLemonSqueezyRenewal(Data data, CustomData customData)
    {
        var subscriptionId = data?.Attributes?.SubscriptionId.ToString(CultureInfo.InvariantCulture);
        var stored = subscriptionId == null ? null : await db.Subscriptions.AsNoTracking()
            .Where(s => s.ExternalId == subscriptionId && (s.ProviderSlug == SubscriptionProviders.LemonSqueezy || string.IsNullOrEmpty(s.ProviderSlug)))
            .Select(s => new { UserId = s.User.ExternalId, ProductId = (int?)s.Product.Id }).FirstOrDefaultAsync();
        var userId = stored?.UserId ?? customData?.UserId;
        if (userId == null || subscriptionId == null)
        {
            _logger.LogWarning("Failed Lemon Squeezy payment {InvoiceId} has no known user or subscription, not recorded", data?.Id);
            return;
        }
        var hasInvoiceId = !string.IsNullOrWhiteSpace(data.Id);
        var reference = hasInvoiceId ? data.Id : $"{subscriptionId}@{data.Attributes.UpdatedAt:O}";
        var productId = stored == null ? customData?.ProductId : stored.ProductId;
        var renewal = new RecordedRequest(userId, ProductId: productId, Amount: data.Attributes.Total / 100m,
            RenewalSubscriptionId: subscriptionId, Currency: data.Attributes.Currency);
        var key = new AttemptKey(SubscriptionProviders.LemonSqueezy, reference);
        var status = hasInvoiceId ? await LemonSqueezyInvoiceStatus(data.Id) : null;
        if (status == null)
        {
            await attempts.FailRenewal(key, renewal, new PaymentFailure(PaymentFailureReason.Declined));
            // The invoice outcome can be recorded concurrently with the failure.
            if (hasInvoiceId)
                status = await LemonSqueezyInvoiceStatus(data.Id);
        }
        if (status is { } recorded)
            await ApplyLemonSqueezyRenewalOutcome(key, recorded);
    }

    private Task<PaymentRecordStatus?> LemonSqueezyInvoiceStatus(string invoiceId) =>
        db.PaymentRecords.Where(p => p.Provider == SubscriptionProviders.LemonSqueezy && p.IsSubscriptionPayment
            && p.ExternalTransactionId == invoiceId).Select(p => (PaymentRecordStatus?)p.Status).FirstOrDefaultAsync();

    private Task RecordLemonSqueezyRenewalOutcome(string invoiceId, PaymentRecordStatus status) =>
        TryRecord(() => ApplyLemonSqueezyRenewalOutcome(new AttemptKey(SubscriptionProviders.LemonSqueezy, invoiceId), status),
            "lemonsqueezy renewal outcome");

    private Task ApplyLemonSqueezyRenewalOutcome(AttemptKey key, PaymentRecordStatus status) => status switch
    {
        PaymentRecordStatus.Refunded => attempts.RefundRenewal(key),
        PaymentRecordStatus.Confirmed or PaymentRecordStatus.PartiallyRefunded => attempts.GrantRenewal(key),
        _ => Task.CompletedTask
    };
}

internal enum PayPalCaptureOutcome { Completed, Pending, ActionRequired, Failed }

/// <summary>What capturing an approved PayPal order returned: PayPal's refusal reasons are not thrown away any more</summary>
internal sealed record PayPalCaptureResult(PayPalCaptureOutcome Outcome, PaymentFailureReason Reason = PaymentFailureReason.Unknown,
    string Code = null)
{
    public static readonly PayPalCaptureResult Completed = new(PayPalCaptureOutcome.Completed);

    public static PayPalCaptureResult Of(PayPalCheckoutSdk.Orders.Order order)
    {
        if (order?.Status == "PAYER_ACTION_REQUIRED")
            return new(PayPalCaptureOutcome.ActionRequired, PaymentFailureReason.AuthenticationFailed, order.Status);
        var capture = order?.PurchaseUnits?.FirstOrDefault()?.Payments?.Captures?.FirstOrDefault();
        var status = capture?.Status?.ToUpperInvariant();
        var code = capture?.CaptureStatusDetails?.Reason is { } detail ? $"{status}:{detail}" : status;
        return status switch
        {
            "PENDING" => new(PayPalCaptureOutcome.Pending, Code: code),
            "DECLINED" or "FAILED" => new(PayPalCaptureOutcome.Failed, PaymentFailureClassifier.FromPayPalCaptureStatus(status), code),
            _ => Completed
        };
    }

    /// <summary>PayPal's error body lists the issue (INSTRUMENT_DECLINED, PAYER_ACTION_REQUIRED, ...) in details[0].issue</summary>
    public static PayPalCaptureResult Of(PayPalHttp.HttpException error)
    {
        var issue = IssueOf(error.Message);
        if (issue == "PAYER_ACTION_REQUIRED")
            return new(PayPalCaptureOutcome.ActionRequired, PaymentFailureReason.AuthenticationFailed, issue);
        return new(PayPalCaptureOutcome.Failed, PaymentFailureClassifier.FromPayPalIssue(issue), issue ?? $"http_{(int)error.StatusCode}");
    }

    private static string IssueOf(string body)
    {
        try
        {
            return JObject.Parse(body).SelectToken("details[0].issue")?.Value<string>();
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return null;
        }
    }
}
