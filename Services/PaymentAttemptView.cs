using System;
using Coflnet.Payments.Models;
using Coflnet.Payments.Services.Subscriptions;
using Status = Coflnet.Payments.Models.PaymentRequest.Status;

namespace Coflnet.Payments.Services;

/// <summary>
/// What the buyer is shown of a <see cref="PaymentRequest"/>: its <see cref="PaymentAttemptStatus"/>, derived from the request's
/// state and failure columns. Never carries the raw provider codes.
/// </summary>
public static class PaymentAttemptView
{
    /// <summary>A started checkout older than this is reported as expired: abandoned PayPal orders get no webhook</summary>
    public static readonly TimeSpan AbandonedAfter = TimeSpan.FromHours(24);

    /// <summary>Builds the buyer-facing status at the given time.</summary>
    public static PaymentAttemptStatus ToStatus(PaymentRequest request, DateTime now)
    {
        var kind = KindOf(request);
        var (state, reason) = StateOf(request, kind, now);
        return new PaymentAttemptStatus
        {
            Provider = request.Provider,
            Reference = request.CheckoutSessionId ?? request.SessionId,
            Kind = kind,
            State = state,
            Reason = reason,
            Country = reason == PaymentFailureReason.CountryNotSupported ? request.Country : null,
            ProductSlug = request.ProductId?.Slug,
            Amount = request.Amount,
            Currency = (request.Currency ?? request.ProductId?.CurrencyCode)?.ToUpperInvariant(),
            SubscriptionId = SubscriptionIdOf(request, kind),
            FailedTries = request.FailedTries,
            CreatedAt = request.CreatedAt,
            // one-time checkouts of earlier releases kept no update time
            UpdatedAt = request.UpdatedAt > request.CreatedAt ? request.UpdatedAt : request.CreatedAt
        };
    }

    /// <summary>A failed renewal is marked as one, every other request of a subscription plan is its checkout</summary>
    public static PaymentAttemptKind KindOf(PaymentRequest request)
    {
        if (request.RenewalSubscriptionId != null)
            return PaymentAttemptKind.SubscriptionRenewal;
        return request.ProductId?.Type.HasFlag(Product.ProductType.SERVICE) == true
            ? PaymentAttemptKind.SubscriptionCheckout
            : PaymentAttemptKind.TopUp;
    }

    /// <summary>
    /// The state and the reason the buyer may be told. <see cref="PaymentAttemptState.Succeeded"/> only once the coins or the access
    /// exist: a paid top-up, a granted subscription checkout (<see cref="PaymentRequest.GrantedAt"/>) or a renewal paid after all.
    /// </summary>
    public static (PaymentAttemptState State, PaymentFailureReason? Reason) StateOf(PaymentRequest request, PaymentAttemptKind kind,
        DateTime now)
    {
        if (request.State == Status.REFUNDED)
            return (PaymentAttemptState.Refunded, null);
        if (request.State == Status.REFUND_PENDING)
            return (PaymentAttemptState.RefundPending, request.FailureReason);
        if (request.GrantedAt != null)
            return (PaymentAttemptState.Succeeded, null);
        return request.State switch
        {
            Status.PAID => PaidState(request, kind),
            Status.FAILED => (PaymentAttemptState.Failed, request.FailureReason),
            Status.EXPIRED => (PaymentAttemptState.Expired, request.FailureReason ?? PaymentFailureReason.CheckoutExpired),
            Status.CANCELED or Status.REJECTED => (PaymentAttemptState.Canceled, request.FailureReason),
            _ => OpenState(request, now)
        };
    }

    /// <summary>
    /// A subscription checkout is marked paid before its access is granted (that sets GrantedAt); for every other request paid means granted
    /// </summary>
    private static (PaymentAttemptState, PaymentFailureReason?) PaidState(PaymentRequest request, PaymentAttemptKind kind)
    {
        if (kind != PaymentAttemptKind.SubscriptionCheckout)
            return (PaymentAttemptState.Succeeded, null);
        return request.FailureReason == null
            ? (PaymentAttemptState.Processing, null)
            : (PaymentAttemptState.Failed, request.FailureReason);
    }

    /// <summary>A checkout that is still open: a recorded failure (the buyer may retry) or expiry, else how far the payment got</summary>
    private static (PaymentAttemptState, PaymentFailureReason?) OpenState(PaymentRequest request, DateTime now)
    {
        if (request.FailureReason == PaymentFailureReason.CheckoutExpired)
            return (PaymentAttemptState.Expired, PaymentFailureReason.CheckoutExpired);
        if (request.FailureReason != null)
            return (PaymentAttemptState.Failed, request.FailureReason);
        if (request.State == Status.PROCESSING)
            return (PaymentAttemptState.Processing, null);
        if (request.State == Status.WAITING)
            return (PaymentAttemptState.ActionRequired, null);
        return request.CreatedAt < now - AbandonedAfter
            ? (PaymentAttemptState.Expired, PaymentFailureReason.CheckoutExpired)
            : (PaymentAttemptState.Started, null);
    }

    /// <summary>The renewal's subscription, or the PayPal subscription a checkout opened (its id); Stripe checkouts do not store theirs</summary>
    private static string SubscriptionIdOf(PaymentRequest request, PaymentAttemptKind kind)
    {
        if (request.RenewalSubscriptionId != null)
            return request.RenewalSubscriptionId;
        return kind == PaymentAttemptKind.SubscriptionCheckout && request.Provider == SubscriptionProviders.PayPal ? request.SessionId : null;
    }
}
