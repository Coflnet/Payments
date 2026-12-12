using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Stripe.Checkout;

namespace Payments.Controllers;

public partial class SubscriptionCheckoutControllerTests
{
    private PaymentAttemptService Attempts() => new(db, NullLogger<PaymentAttemptService>.Instance);

    [Test]
    public async Task AStripeSubscriptionCheckoutIsAStartedAttemptByItsSessionId()
    {
        await Controller("DE").StripeSubscribe("buyer", "l_premium", Options("DE"));

        var attempt = await Attempts().Get("buyer", "cs_1");
        Assert.That((attempt.Provider, attempt.Reference, attempt.Kind, attempt.State, attempt.ProductSlug),
            Is.EqualTo(("stripe", "cs_1", PaymentAttemptKind.SubscriptionCheckout, PaymentAttemptState.Started, "l_premium")));
    }

    [Test]
    public async Task APayPalSubscriptionCheckoutIsAStartedAttemptByItsSubscriptionId()
    {
        await Controller("DE").PayPalSubscribe("buyer", "l_premium", Options("DE"));

        var attempt = await Attempts().Get("buyer", "I-SUB");
        Assert.That((attempt.Provider, attempt.Reference, attempt.SubscriptionId, attempt.Kind, attempt.State),
            Is.EqualTo(("paypal", "I-SUB", "I-SUB", PaymentAttemptKind.SubscriptionCheckout, PaymentAttemptState.Started)));
    }

    [Test]
    public async Task StripeCheckoutsReturnToTheSuccessUrlWithTheSessionId()
    {
        await Controller("DE").StripeSubscribe("buyer", "l_premium", Options("DE"));

        Assert.That(created.SuccessUrl, Is.EqualTo("https://ok?session_id={CHECKOUT_SESSION_ID}"));
        Assert.That(created.CancelUrl, Is.EqualTo("https://cancel"));
    }

    /// <summary>
    /// A recorded decline only fills the failure columns: State and session id, which the reuse and rate limit queries read, stay as they
    /// were, so a declined buyer gets the same checkout back and can not open more checkouts than before.
    /// </summary>
    [Test]
    public async Task ARecordedDeclineDoesNotChangeTheAntiFraudCounts()
    {
        await SeedAttempts(MaxOpened - 1, TimeSpan.FromMinutes(2), "cs_old");
        var controller = Controller("DE");
        await controller.StripeSubscribe("buyer", "l_premium", Options("DE"));
        stripe.Setup(s => s.GetCheckoutSession("cs_1")).ReturnsAsync(new Session { Id = "cs_1", Url = "https://checkout.stripe.com/c/cs_1" });
        var before = await db.PaymentRequests.AsNoTracking().OrderBy(r => r.Id).Select(r => new { r.Id, r.State, r.SessionId, r.CreatedAt }).ToListAsync();

        await Attempts().Fail(new AttemptKey("stripe", "cs_1"), new PaymentFailure(PaymentFailureReason.InsufficientFunds, "card_declined", "insufficient_funds"));

        var after = await db.PaymentRequests.AsNoTracking().OrderBy(r => r.Id).Select(r => new { r.Id, r.State, r.SessionId, r.CreatedAt }).ToListAsync();
        Assert.That(after, Is.EqualTo(before));
        Assert.That((await Attempts().Get("buyer", "cs_1")).State, Is.EqualTo(PaymentAttemptState.Failed));
        Assert.That((await controller.StripeSubscribe("buyer", "l_premium", Options("DE"))).Id, Is.EqualTo("cs_1"), "the same checkout is reused");
        var refused = Assert.ThrowsAsync<ApiException>(() => controller.PayPalSubscribe("buyer", "l_premium", Options("DE")));
        Assert.That(refused.Message, Does.Contain("try again later"));
    }

    /// <summary>Failed renewals and CoinGate orders are requests too: they are never open, so they neither count toward the limits nor get reused</summary>
    [Test]
    public async Task RecordedRenewalsAndCoinGateOrdersAreNoOpenCheckouts()
    {
        var attempts = Attempts();
        await users.GetOrCreate("buyer");
        for (var i = 0; i < MaxOpened; i++)
        {
            await attempts.FailRenewal(new AttemptKey("stripe", $"in_{i}"), new RecordedRequest("buyer", "l_premium", Amount: 11.53m, RenewalSubscriptionId: "sub_1"),
                new PaymentFailure(PaymentFailureReason.Declined));
            await attempts.FailCoinGate(new AttemptKey(PaymentAttemptService.CoinGate, $"{i}"), new RecordedRequest("buyer", "l_premium", Amount: 11.53m),
                new PaymentFailure(PaymentFailureReason.CryptoUnderpaid));
        }
        Assert.That(await db.PaymentRequests.CountAsync(), Is.EqualTo(2 * MaxOpened));

        var response = await Controller("DE").StripeSubscribe("buyer", "l_premium", Options("DE"));

        Assert.That(response.Id, Is.EqualTo("cs_1"), "a new checkout, none of the recorded requests");
        stripe.Verify(s => s.GetCheckoutSession(It.IsAny<string>()), Times.Never);
    }
}
