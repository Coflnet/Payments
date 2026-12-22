using System;
using Coflnet.Payments.Models;
using NUnit.Framework;
using Status = Coflnet.Payments.Models.PaymentRequest.Status;

namespace Coflnet.Payments.Services;

/// <summary>The buyer's view of a payment request, derived from its State and failure columns</summary>
public class PaymentAttemptViewTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TopUpProduct Coins = new() { Slug = "coins", CurrencyCode = "eur", Type = Product.ProductType.TOP_UP };
    private static readonly TopUpProduct Plan = new() { Slug = "l_premium", CurrencyCode = "eur", Type = Product.ProductType.SERVICE };

    private static PaymentRequest Request(Status state, PaymentFailureReason? reason = null, bool subscription = false, bool granted = false,
        TimeSpan? age = null, string renewalOf = null) => new()
    {
        State = state, FailureReason = reason, ProductId = subscription ? Plan : Coins, GrantedAt = granted ? Now : null,
        CreatedAt = Now - (age ?? TimeSpan.FromMinutes(5)), UpdatedAt = Now, Provider = "stripe", SessionId = "cs_1",
        RenewalSubscriptionId = renewalOf
    };

    private static (PaymentAttemptState, PaymentFailureReason?) View(PaymentRequest request)
    {
        var status = PaymentAttemptView.ToStatus(request, Now);
        return (status.State, status.Reason);
    }

    [TestCase(Status.CREATED, null, PaymentAttemptState.Started, null)]
    [TestCase(Status.CONFIRMED, null, PaymentAttemptState.Started, null)]
    [TestCase(Status.PROCESSING, null, PaymentAttemptState.Processing, null)]
    [TestCase(Status.WAITING, null, PaymentAttemptState.ActionRequired, null)]
    [TestCase(Status.CREATED, PaymentFailureReason.InsufficientFunds, PaymentAttemptState.Failed, PaymentFailureReason.InsufficientFunds)]
    [TestCase(Status.PROCESSING, PaymentFailureReason.Declined, PaymentAttemptState.Failed, PaymentFailureReason.Declined)]
    [TestCase(Status.CREATED, PaymentFailureReason.CheckoutExpired, PaymentAttemptState.Expired, PaymentFailureReason.CheckoutExpired)]
    [TestCase(Status.PAID, null, PaymentAttemptState.Succeeded, null)]
    [TestCase(Status.PAID, PaymentFailureReason.Declined, PaymentAttemptState.Succeeded, null)]
    [TestCase(Status.REFUNDED, null, PaymentAttemptState.Refunded, null)]
    [TestCase(Status.FAILED, PaymentFailureReason.CountryNotSupported, PaymentAttemptState.Failed, PaymentFailureReason.CountryNotSupported)]
    [TestCase(Status.FAILED, null, PaymentAttemptState.Failed, null)]
    [TestCase(Status.EXPIRED, null, PaymentAttemptState.Expired, PaymentFailureReason.CheckoutExpired)]
    [TestCase(Status.CANCELED, null, PaymentAttemptState.Canceled, null)]
    [TestCase(Status.REJECTED, null, PaymentAttemptState.Canceled, null)]
    [TestCase(Status.REFUND_PENDING, PaymentFailureReason.CountryNotSupported, PaymentAttemptState.RefundPending, PaymentFailureReason.CountryNotSupported)]
    public void ATopUpReadsAsItsStateAndFailure(Status state, PaymentFailureReason? reason, PaymentAttemptState expected, PaymentFailureReason? expectedReason) =>
        Assert.That(View(Request(state, reason)), Is.EqualTo((expected, expectedReason)));

    [Test]
    public void AFullRefundTakesPrecedenceOverAnEarlierGrant() =>
        Assert.That(View(Request(Status.REFUNDED, PaymentFailureReason.Declined, granted: true)),
            Is.EqualTo((PaymentAttemptState.Refunded, (PaymentFailureReason?)null)));

    /// <summary>A subscription checkout is PAID when the checkout completes, its access comes with the first granted payment</summary>
    [TestCase(Status.PAID, null, false, PaymentAttemptState.Processing)]
    [TestCase(Status.PAID, PaymentFailureReason.Declined, false, PaymentAttemptState.Failed)]
    [TestCase(Status.PAID, null, true, PaymentAttemptState.Succeeded)]
    [TestCase(Status.PAID, PaymentFailureReason.Declined, true, PaymentAttemptState.Succeeded)]
    [TestCase(Status.CREATED, null, true, PaymentAttemptState.Succeeded)]
    [TestCase(Status.REFUND_PENDING, null, true, PaymentAttemptState.RefundPending)]
    public void ASubscriptionCheckoutOnlySucceedsOnceGranted(Status state, PaymentFailureReason? reason, bool granted, PaymentAttemptState expected) =>
        Assert.That(View(Request(state, reason, subscription: true, granted: granted)).Item1, Is.EqualTo(expected));

    [Test]
    public void AStartedCheckoutOlderThanADayReadsAsExpired()
    {
        Assert.That(View(Request(Status.CREATED, age: TimeSpan.FromHours(25))), Is.EqualTo((PaymentAttemptState.Expired, (PaymentFailureReason?)PaymentFailureReason.CheckoutExpired)));
        Assert.That(View(Request(Status.PROCESSING, age: TimeSpan.FromHours(25))).Item1, Is.EqualTo(PaymentAttemptState.Processing));
    }

    [Test]
    public void TheKindComesFromTheRenewalMarkerOrTheProduct()
    {
        Assert.That(PaymentAttemptView.KindOf(Request(Status.CREATED)), Is.EqualTo(PaymentAttemptKind.TopUp));
        Assert.That(PaymentAttemptView.KindOf(Request(Status.CREATED, subscription: true)), Is.EqualTo(PaymentAttemptKind.SubscriptionCheckout));
        Assert.That(PaymentAttemptView.KindOf(Request(Status.FAILED, subscription: true, renewalOf: "sub_1")), Is.EqualTo(PaymentAttemptKind.SubscriptionRenewal));
        Assert.That(PaymentAttemptView.KindOf(new PaymentRequest { State = Status.FAILED }), Is.EqualTo(PaymentAttemptKind.TopUp), "a CoinGate order of a removed product");
    }

    [Test]
    public void TheReferenceIsTheCheckoutSessionAndOnlyARefusedCountryIsShown()
    {
        var paid = Request(Status.PAID);
        paid.SessionId = "pi_1";
        paid.CheckoutSessionId = "cs_1";
        paid.Country = "DE";
        var status = PaymentAttemptView.ToStatus(paid, Now);
        Assert.That((status.Reference, status.Country, status.Currency), Is.EqualTo(("cs_1", (string)null, "EUR")));

        var refused = Request(Status.FAILED, PaymentFailureReason.CountryNotSupported);
        refused.Country = "CH";
        Assert.That(PaymentAttemptView.ToStatus(refused, Now).Country, Is.EqualTo("CH"));
    }

    [Test]
    public void ARecordedRequestShowsTheCurrencyItWasChargedIn()
    {
        var renewal = Request(Status.FAILED, renewalOf: "sub_1");
        renewal.Currency = "usd";
        Assert.That(PaymentAttemptView.ToStatus(renewal, Now).Currency, Is.EqualTo("USD"));
        Assert.That(PaymentAttemptView.ToStatus(Request(Status.FAILED, renewalOf: "sub_1"), Now).Currency, Is.EqualTo("EUR"), "else the product's");
    }

    [Test]
    public void ThePayPalSubscriptionOfACheckoutAndTheSubscriptionOfARenewalAreShown()
    {
        var paypal = Request(Status.CREATED, subscription: true);
        paypal.Provider = "paypal";
        paypal.SessionId = "I-1";
        Assert.That(PaymentAttemptView.ToStatus(paypal, Now).SubscriptionId, Is.EqualTo("I-1"));
        Assert.That(PaymentAttemptView.ToStatus(Request(Status.FAILED, renewalOf: "sub_1"), Now).SubscriptionId, Is.EqualTo("sub_1"));
        Assert.That(PaymentAttemptView.ToStatus(Request(Status.CREATED, subscription: true), Now).SubscriptionId, Is.Null);
    }
}
