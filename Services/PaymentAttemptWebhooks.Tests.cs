using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.CoinGate;
using Coflnet.Payments.Models.PayPal;
using Coflnet.Payments.Services.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Payments.Controllers;
using Keys = Coflnet.Payments.Services.SubscriptionService.StripeMetadata;
using Status = Coflnet.Payments.Models.PaymentRequest.Status;

namespace Coflnet.Payments.Services;

/// <summary>
/// Stripe, CoinGate, Lemon Squeezy and subscription webhooks record on the <see cref="PaymentRequest"/> why a payment failed.
/// Stripe declines used to be dropped because the unpaid request still holds the checkout session id, not the payment intent's.
/// </summary>
public class PaymentAttemptWebhookTests : DirectSubscriptionTestBase
{
    private const string SigningSecret = "whsec_test";
    private Mock<IStripeSubscriptionGateway> stripe;
    private Mock<IStripeFailureLookup> lookup;
    private PaymentAttemptService attempts;
    private StripeSubscriptionSnapshot remote;

    [SetUp]
    public void SetUpStripe()
    {
        attempts = new PaymentAttemptService(db, NullLogger<PaymentAttemptService>.Instance);
        lookup = new Mock<IStripeFailureLookup>();
        lookup.Setup(l => l.SessionIdOfPaymentIntent("pi_1")).ReturnsAsync("cs_1");
        remote = new("sub_1", "active", false, null, DateTime.UtcNow.AddDays(28), null, "cus_1", new Dictionary<string, string>
        {
            [Keys.UserId] = "buyer", [Keys.ProductSlug] = "l_premium", [Keys.PriceCents] = "969", [Keys.Mode] = "direct", [Keys.Country] = "US"
        }, "si_1", "price_1", "prod_checkout", 969, "eur", null, false, DateTime.UtcNow, false);
        stripe = new Mock<IStripeSubscriptionGateway>();
        stripe.Setup(s => s.GetSubscription("sub_1")).ReturnsAsync(() => remote);
        lookup.Setup(s => s.GetInvoicePaymentError(It.IsAny<string>())).ReturnsAsync(new StripePaymentError("card_declined", "insufficient_funds"));
    }

    private Task<PaymentRequest> Row(string sessionId = "cs_1") =>
        db.PaymentRequests.AsNoTracking().SingleAsync(r => r.SessionId == sessionId || r.CheckoutSessionId == sessionId);

    private Task<PaymentAttemptStatus> View(string reference = "cs_1") => attempts.Get("buyer", reference);

    private CallbackController Webhooks(SubscriptionService service = null, IDictionary<string, string> settings = null,
        CoinGateService coinGate = null, IStripeFailureLookup failures = null)
    {
        var values = new Dictionary<string, string> { ["LEMONSQUEEZY:SECRET"] = "test", ["STRIPE:SIGNING_SECRET"] = SigningSecret };
        foreach (var setting in settings ?? new Dictionary<string, string>())
            values[setting.Key] = setting.Value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var producer = new Mock<IPaymentEventProducer>();
        producer.Setup(p => p.ProduceEvent(It.IsAny<PaymentEvent>())).Returns(Task.CompletedTask);
        var controller = new CallbackController(config, NullLogger<CallbackController>.Instance, db, transactions, null, producer.Object,
            service ?? Service(stripe.Object), NullLogger<GooglePayController>.Instance, null, products,
            new CreatorCodeService(NullLogger<CreatorCodeService>.Instance, db), coinGate, null, null, attempts, failures ?? lookup.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    private async Task<IActionResult> PostStripe(string type, string dataObject, SubscriptionService service = null,
        IStripeFailureLookup failures = null)
    {
        var json = $$$"""
            {"id":"evt_{{{Guid.NewGuid():N}}}","object":"event","api_version":"2026-03-25.dahlia","created":1763380800,
             "type":"{{{type}}}","livemode":false,"pending_webhooks":1,"data":{"object":{{{dataObject}}}}}
            """;
        var controller = Webhooks(service, failures: failures);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningSecret),
            Encoding.UTF8.GetBytes($"{timestamp}.{json}"))).ToLowerInvariant();
        controller.Request.Headers["Stripe-Signature"] = $"t={timestamp},v1={signature}";
        controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await controller.CreateStripe();
    }

    private static string Charge(string failureCode = "card_declined", string reason = "generic_decline", string type = "issuer_declined",
        string intent = "\"pi_1\"", string customer = "null") => $$$"""
        {"id":"ch_1","object":"charge","payment_intent":{{{intent}}},"customer":{{{customer}}},"amount":969,"currency":"eur",
         "failure_code":"{{{failureCode}}}","outcome":{"type":"{{{type}}}","reason":"{{{reason}}}"}}
        """;

    /// <summary>A one-time Stripe checkout of coins</summary>
    private async Task<PaymentRequest> SeedCreatedCheckout()
    {
        var coins = new TopUpProduct { Slug = "s_cc", Title = "coins", Cost = 1800, Price = 9.69m, CurrencyCode = "EUR", ProviderSlug = "stripe", Type = Product.ProductType.TOP_UP };
        db.TopUpProducts.Add(coins);
        await db.SaveChangesAsync();
        return await SeedCheckout("stripe", "cs_1", coins, 9.69m);
    }

    private async Task MarkPaid(int requestId)
    {
        await db.PaymentRequests.Where(r => r.Id == requestId).ExecuteUpdateAsync(s => s.SetProperty(r => r.State, Status.PAID));
        db.ChangeTracker.Clear(); // a webhook reads the request in a context of its own
    }

    // ---- Stripe one-time checkouts ----

    /// <summary>Regression: an unpaid request holds the cs_ session id, so the lookup by the intent's pi_ id found nothing and a decline was only logged</summary>
    [Test]
    public async Task ChargeFailedOnAnOpenCheckoutSessionRecordsTheDeclineAndKeepsTheState()
    {
        await SeedCreatedCheckout();

        Assert.That(await PostStripe("charge.failed", Charge(reason: "insufficient_funds")), Is.TypeOf<OkResult>());

        var stored = await Row();
        Assert.That((stored.State, stored.SessionId, stored.FailureReason, stored.FailedTries, stored.ProviderCode, stored.ProviderDeclineCode), Is.EqualTo(
            (Status.CREATED, "cs_1", (PaymentFailureReason?)PaymentFailureReason.InsufficientFunds, 1, "card_declined", "insufficient_funds")),
            "the request keeps counting for the anti-fraud limits exactly as before");
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Failed));
    }

    [TestCase("stolen_card")]
    [TestCase("lost_card")]
    [TestCase("fraudulent")]
    [TestCase("highest_risk_level")]
    public async Task FraudDeclinesAreOnlyReportedAsDeclined(string reason)
    {
        await SeedCreatedCheckout();

        await PostStripe("charge.failed", Charge(reason: reason));

        Assert.That((await View()).Reason, Is.EqualTo(PaymentFailureReason.Declined));
    }

    [Test]
    public async Task ARepeatedDeclineInTheSameCheckoutCountsAsAnotherTry()
    {
        await SeedCreatedCheckout();
        await PostStripe("charge.failed", Charge(reason: "insufficient_funds"));
        await PostStripe("charge.failed", Charge(failureCode: "expired_card", reason: "expired_card"));

        var status = await View();
        Assert.That((status.FailedTries, status.Reason), Is.EqualTo((2, (PaymentFailureReason?)PaymentFailureReason.CardExpired)));
    }

    /// <summary>
    /// Regression: paying overwrites the request's session id with the payment intent, so a declined earlier try of the same checkout that
    /// Stripe delivers late was found by the intent and turned the credited payment into FAILED. The buyer still finds it by its session.
    /// </summary>
    [TestCase(Status.PAID, PaymentAttemptState.Succeeded)]
    [TestCase(Status.REFUND_PENDING, PaymentAttemptState.RefundPending)]
    public async Task ALateChargeFailedNeverTouchesASettledRequestFoundByItsCheckoutSession(Status settled, PaymentAttemptState shown)
    {
        var request = await SeedCreatedCheckout();
        await db.PaymentRequests.Where(r => r.Id == request.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, settled).SetProperty(r => r.SessionId, "pi_1").SetProperty(r => r.CheckoutSessionId, "cs_1"));
        db.ChangeTracker.Clear(); // a webhook reads the request in a context of its own

        await PostStripe("charge.failed", Charge());

        var stored = await Row();
        Assert.That((stored.State, stored.FailureReason, stored.FailedTries), Is.EqualTo((settled, (PaymentFailureReason?)null, 0)));
        Assert.That((await View()).State, Is.EqualTo(shown));
    }

    /// <summary>A request found by the payment intent needs no Stripe lookup: the decline is recorded on it directly</summary>
    [Test]
    public async Task AChargeFailureOfARequestKnownByItsIntentIsRecordedWithoutAStripeLookup()
    {
        var request = await SeedCreatedCheckout();
        await db.PaymentRequests.Where(r => r.Id == request.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.SessionId, "pi_1"));
        db.ChangeTracker.Clear();

        await PostStripe("charge.failed", Charge(reason: "insufficient_funds"));

        var stored = await Row("pi_1");
        Assert.That((stored.State, stored.FailureReason), Is.EqualTo((Status.FAILED, (PaymentFailureReason?)PaymentFailureReason.InsufficientFunds)));
        lookup.Verify(l => l.SessionIdOfPaymentIntent(It.IsAny<string>()), Times.Never);
    }

    private async Task SeedFailedIntent()
    {
        var request = await SeedCreatedCheckout();
        request.SessionId = "pi_1";
        request.State = Status.FAILED;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    /// <summary>An already failed request still expires its Stripe session.</summary>
    [Test]
    public async Task RepeatedFailureOfAKnownIntentExpiresItsCheckoutThroughTheLookup()
    {
        await SeedFailedIntent();

        Assert.That(await PostStripe("charge.failed", Charge()), Is.TypeOf<OkResult>());

        lookup.Verify(l => l.ExpireSession("cs_1"), Times.Once);
        Assert.That((await Row("pi_1")).FailureReason, Is.EqualTo(PaymentFailureReason.Declined));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RepeatedFailureOfAKnownIntentIsAcknowledgedWhenStripeIsUnavailable(bool timesOut)
    {
        await SeedFailedIntent();
        var handler = new SlowStripe();
        using var http = new HttpClient(handler);
        var client = StripeFailureLookup.CreateClient("test", http);
        if (timesOut)
            http.Timeout = TimeSpan.FromMilliseconds(100);
        else
            handler.Release.SetResult();

        var result = await PostStripe("charge.failed", Charge(), failures: new StripeFailureLookup(NullLogger.Instance, client));

        Assert.That(result, Is.TypeOf<OkResult>());
        Assert.That(handler.Calls, Is.EqualTo(1));
        Assert.That((await Row("pi_1")).State, Is.EqualTo(Status.FAILED));
    }

    /// <summary>Only an invoice of a customer can be paid by the intent: a charge without one is not looked up as an invoice</summary>
    [TestCase("null", 0)]
    [TestCase("\"cus_1\"", 1)]
    public async Task AnUnknownIntentIsOnlyLookedUpAsAnInvoiceWhenTheChargeHasACustomer(string customer, int invoiceLookups)
    {
        await PostStripe("charge.failed", Charge(intent: "\"pi_2\"", customer: customer));

        lookup.Verify(l => l.SessionIdOfPaymentIntent("pi_2"), Times.Once);
        lookup.Verify(s => s.FindInvoiceByPaymentIntent("pi_2"), Times.Exactly(invoiceLookups));
    }

    /// <summary>Regression: a charge without a payment intent was matched against every request without a session and failed one of them</summary>
    [Test]
    public async Task AChargeFailureWithoutAPaymentIntentTouchesNoRequest()
    {
        var request = await SeedCreatedCheckout();
        await db.PaymentRequests.Where(r => r.Id == request.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.SessionId, (string)null));
        db.ChangeTracker.Clear();

        Assert.That(await PostStripe("charge.failed", Charge(intent: "null")), Is.TypeOf<OkResult>());

        Assert.That((await db.PaymentRequests.AsNoTracking().SingleAsync()).State, Is.EqualTo(Status.CREATED));
    }

    [Test]
    public async Task ExpiredCheckoutSessionIsExpiredAndKeepsItsState()
    {
        await SeedCreatedCheckout();

        Assert.That(await PostStripe("checkout.session.expired",
            """{"id":"cs_1","object":"checkout.session","mode":"payment","client_reference_id":"buyer","status":"expired"}"""), Is.TypeOf<OkResult>());

        var status = await View();
        Assert.That((status.State, status.Reason), Is.EqualTo((PaymentAttemptState.Expired, (PaymentFailureReason?)PaymentFailureReason.CheckoutExpired)));
        Assert.That((await Row()).State, Is.EqualTo(Status.CREATED));
    }

    [Test]
    public async Task AnExpiredSessionAfterTheCheckoutSucceededChangesNothing()
    {
        var request = await SeedCreatedCheckout();
        await MarkPaid(request.Id);

        await PostStripe("checkout.session.expired", """{"id":"cs_1","object":"checkout.session","mode":"payment","client_reference_id":"buyer"}""");

        var stored = await Row();
        Assert.That((stored.State, stored.FailureReason), Is.EqualTo((Status.PAID, (PaymentFailureReason?)null)));
    }

    [Test]
    public async Task AsyncPaymentFailureRecordsThePaymentIntentsLastError()
    {
        await SeedCreatedCheckout();
        lookup.Setup(l => l.LastPaymentError("pi_1")).ReturnsAsync(new StripePaymentError("card_declined", "insufficient_funds"));

        await PostStripe("checkout.session.async_payment_failed",
            """{"id":"cs_1","object":"checkout.session","mode":"payment","client_reference_id":"buyer","payment_intent":"pi_1"}""");

        var status = await View();
        Assert.That((status.State, status.Reason), Is.EqualTo((PaymentAttemptState.Failed, (PaymentFailureReason?)PaymentFailureReason.InsufficientFunds)));
    }

    private sealed class SlowStripe : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"error":{"type":"api_error","message":"Unavailable"}}""")
            };
        }
    }

    /// <summary>A burst must leave room for checkout traffic while known failures remain visible.</summary>
    [Test]
    public async Task BusyStripeLookupsSkipReadsAcrossControllersButStillRecordKnownFailures()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        var handler = new SlowStripe();
        using var http = new HttpClient(handler);
        var client = StripeFailureLookup.CreateClient("test", http);
        Assert.That(http.Timeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
        var first = new StripeFailureLookup(NullLogger.Instance, client);
        var logger = new Mock<ILogger>();
        var other = new StripeFailureLookup(logger.Object, client);
        var busy = Enumerable.Range(0, StripeFailureLookup.MaxConcurrent).Select(i => first.LastPaymentError($"pi_{i}")).ToArray();
        try
        {
            Assert.That(handler.Calls, Is.EqualTo(busy.Length));
            Assert.That(await other.SessionIdOfPaymentIntent("pi_busy"), Is.Null);
            Assert.That(await other.FindInvoiceByPaymentIntent("pi_busy"), Is.Null);
            await other.ExpireSession("cs_busy");
            Assert.That(logger.Invocations.Any(i => i.Arguments[0].Equals(LogLevel.Information)
                && i.Arguments[2].ToString().Contains(nameof(IStripeFailureLookup.ExpireSession))), Is.True);
            await PostStripe("checkout.session.async_payment_failed",
                """{"id":"cs_1","object":"checkout.session","mode":"subscription","payment_intent":"pi_1"}""", failures: other);
            await PostStripe("invoice.payment_failed", InvoiceJson("in_2", "subscription_cycle", "open", request.Id), failures: other);

            Assert.That((await View()).Reason, Is.EqualTo(PaymentFailureReason.Unknown));
            Assert.That((await View("in_2")).Reason, Is.EqualTo(PaymentFailureReason.Unknown));
            Assert.That(handler.Calls, Is.EqualTo(busy.Length), "no extra Stripe calls while busy");
        }
        finally
        {
            handler.Release.SetResult();
            await Task.WhenAll(busy);
        }
        Assert.That(await other.LastPaymentError("pi_after"), Is.Null);
        Assert.That(handler.Calls, Is.EqualTo(busy.Length + 1), "failed reads release their slots and never retry a 503");
    }

    // ---- Stripe subscriptions ----

    private static string InvoiceJson(string id, string reason, string status, int requestId, string total = "969") => """
        {"id":"@ID@","object":"invoice","billing_reason":"@REASON@","status":"@STATUS@","total":@TOTAL@,"amount_paid":@PAID@,
         "currency":"eur","created":1763380800,"customer_address":{"country":"DE","postal_code":"10115"},
         "parent":{"type":"subscription_details","subscription_details":{"subscription":"sub_1","metadata":{"userId":"buyer","productSlug":"l_premium","paymentRequestId":"@REQUEST@"}}}}
        """.Replace("@ID@", id).Replace("@REASON@", reason).Replace("@STATUS@", status).Replace("@TOTAL@", total)
        .Replace("@PAID@", status == "paid" ? total : "0").Replace("@REQUEST@", requestId.ToString());

    private const string SubscriptionSession = """
        {"id":"cs_1","object":"checkout.session","mode":"subscription","subscription":"sub_1","client_reference_id":"buyer","payment_status":"paid",
         "metadata":{"userId":"buyer","productSlug":"l_premium"}}
        """;

    /// <summary>The checkout is marked paid when it completes, but access only comes with invoice.paid: the checkout succeeds then</summary>
    [Test]
    public async Task AStripeSubscriptionCheckoutIsNotSucceededBeforeInvoicePaid()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);

        Assert.That(await PostStripe("checkout.session.completed", SubscriptionSession), Is.TypeOf<OkResult>());
        var paid = await Row();
        Assert.That((paid.State, paid.GrantedAt), Is.EqualTo((Status.PAID, (DateTime?)null)));
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Processing));

        Assert.That(await PostStripe("invoice.paid", InvoiceJson("in_1", "subscription_create", "paid", request.Id)), Is.TypeOf<OkResult>());

        Assert.That((await Row()).GrantedAt, Is.Not.Null);
        var status = await View();
        Assert.That((status.State, status.Kind), Is.EqualTo((PaymentAttemptState.Succeeded, PaymentAttemptKind.SubscriptionCheckout)));
        Assert.That(await Grants("stripe-invoice-in_1"), Is.EqualTo(1));
    }

    [Test]
    public async Task AStripeCheckoutWithARejectedFirstInvoiceShowsRefundPendingAtItsSessionReference()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        Assert.That(await PostStripe("checkout.session.completed", SubscriptionSession), Is.TypeOf<OkResult>());

        var invoice = InvoiceJson("in_1", "subscription_create", "paid", request.Id, total: "1");
        Assert.That(await PostStripe("invoice.paid", invoice), Is.TypeOf<OkResult>());

        Assert.That((await Row("in_1")).State, Is.EqualTo(Status.REFUND_PENDING));
        Assert.That(await attempts.Recent("buyer", 10), Has.Count.EqualTo(1));
        Assert.That(await Grants("stripe-invoice-in_1"), Is.Zero);
        var status = await View("cs_1");
        Assert.That((status.Reference, status.State), Is.EqualTo(("cs_1", PaymentAttemptState.RefundPending)));
    }

    /// <summary>Regression: a decline the buyer retried in the same checkout stayed on the paid checkout, which then read as failed</summary>
    [Test]
    public async Task ADeclineBeforeTheSubscriptionCheckoutCompletedIsOverWhenItIsPaid()
    {
        await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        await attempts.Fail(new AttemptKey("stripe", "cs_1"), new PaymentFailure(PaymentFailureReason.InsufficientFunds));
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Failed));
        db.ChangeTracker.Clear(); // a webhook reads the request in a context of its own

        await PostStripe("checkout.session.completed", SubscriptionSession);

        var stored = await Row();
        Assert.That((stored.State, stored.FailureReason, stored.FailedTries), Is.EqualTo((Status.PAID, (PaymentFailureReason?)null, 1)));
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Processing));
    }

    /// <summary>Regression: a throwing failure recording answered 500, so Stripe redelivered an event whose subscription sync had run</summary>
    [Test]
    public async Task ABrokenFailureRecordingNeitherFailsTheInvoiceWebhookNorSkipsTheSubscriptionSync()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        lookup.Setup(s => s.GetInvoicePaymentError(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("Stripe is down"));

        var result = await PostStripe("invoice.payment_failed", InvoiceJson("in_1", "subscription_create", "open", request.Id));

        Assert.That(result, Is.TypeOf<OkResult>());
        stripe.Verify(s => s.GetSubscription("sub_1"), Times.AtLeastOnce(), "the subscription was synchronized");
    }

    [TestCase("subscription_create", "cs_1")]
    [TestCase("subscription_cycle", "in_1")]
    public async Task AStripeInvoiceWithoutErrorDetailsKeepsTheChargeFailureReason(string billingReason, string reference)
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        var json = InvoiceJson("in_1", billingReason, "open", request.Id);
        var invoice = StripeInvoiceInfo.From(Newtonsoft.Json.JsonConvert.DeserializeObject<Stripe.Invoice>(json));
        lookup.Setup(s => s.SessionIdOfPaymentIntent("pi_1")).ReturnsAsync((string)null);
        lookup.Setup(s => s.FindInvoiceByPaymentIntent("pi_1")).ReturnsAsync(invoice);
        lookup.Setup(s => s.GetInvoicePaymentError("in_1")).ReturnsAsync((StripePaymentError)null);

        Assert.That(await PostStripe("charge.failed", Charge(reason: "insufficient_funds", customer: "\"cus_1\"")), Is.TypeOf<OkResult>());
        Assert.That((await Row(reference)).FailureReason, Is.EqualTo(PaymentFailureReason.InsufficientFunds));
        Assert.That(await PostStripe("invoice.payment_failed", json), Is.TypeOf<OkResult>());

        var stored = await Row(reference);
        Assert.That((stored.FailureReason, stored.ProviderDeclineCode, stored.FailedTries),
            Is.EqualTo(((PaymentFailureReason?)PaymentFailureReason.InsufficientFunds, "insufficient_funds", 1)));
    }

    [Test]
    public async Task AFailedFirstInvoiceFailsTheCheckoutAndALaterRenewalFailureIsItsOwnRequest()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);

        Assert.That(await PostStripe("invoice.payment_failed", InvoiceJson("in_1", "subscription_create", "open", request.Id)), Is.TypeOf<OkResult>());

        var checkout = await View();
        Assert.That((checkout.State, checkout.Reason, checkout.Kind), Is.EqualTo((PaymentAttemptState.Failed,
            (PaymentFailureReason?)PaymentFailureReason.InsufficientFunds, PaymentAttemptKind.SubscriptionCheckout)));
        Assert.That(await db.PaymentRequests.CountAsync(), Is.EqualTo(1), "no renewal request for the first invoice");
        Assert.That((await Row()).State, Is.EqualTo(Status.CREATED), "the declined checkout keeps counting toward the limits");

        await PostStripe("invoice.paid", InvoiceJson("in_1", "subscription_create", "paid", request.Id));
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Succeeded), "the buyer retried in the same checkout");

        await PostStripe("invoice.payment_failed", InvoiceJson("in_2", "subscription_cycle", "open", request.Id));

        var renewal = await Row("in_2");
        Assert.That((renewal.State, renewal.RenewalSubscriptionId, renewal.Amount), Is.EqualTo((Status.FAILED, "sub_1", 9.69m)));
        var renewalStatus = await View("in_2");
        Assert.That((renewalStatus.Kind, renewalStatus.State, renewalStatus.SubscriptionId, renewalStatus.ProductSlug),
            Is.EqualTo((PaymentAttemptKind.SubscriptionRenewal, PaymentAttemptState.Failed, "sub_1", "l_premium")));
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Succeeded), "the granted checkout is not touched");

        await PostStripe("invoice.paid", InvoiceJson("in_2", "subscription_cycle", "paid", request.Id));
        Assert.That((await View("in_2")).State, Is.EqualTo(PaymentAttemptState.Succeeded), "the renewal was paid after all");
    }

    [Test]
    public async Task AStripeRenewalAlreadyGrantedDoesNotAppearFailedAfterAnOlderEventArrives()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        Assert.That(await PostStripe("invoice.paid", InvoiceJson("in_1", "subscription_create", "paid", request.Id)), Is.TypeOf<OkResult>());
        Assert.That(await PostStripe("invoice.paid", InvoiceJson("in_2", "subscription_cycle", "paid", request.Id)), Is.TypeOf<OkResult>());
        Assert.That(await Grants("stripe-invoice-in_2"), Is.EqualTo(1));

        Assert.That(await PostStripe("invoice.payment_failed", InvoiceJson("in_2", "subscription_cycle", "open", request.Id)), Is.TypeOf<OkResult>());

        Assert.That((await View("in_2"))?.State, Is.Not.EqualTo(PaymentAttemptState.Failed));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AStripePlanChangeDeclineDoesNotCreateARenewalAttempt(bool paidFirst)
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        Assert.That(await PostStripe("invoice.paid", InvoiceJson("in_1", "subscription_create", "paid", request.Id)), Is.TypeOf<OkResult>());
        var failed = InvoiceJson("in_update", "subscription_update", "open", request.Id, "100");
        var paid = InvoiceJson("in_update", "subscription_update", "paid", request.Id, "100");
        if (paidFirst)
        {
            Assert.That(await PostStripe("invoice.paid", paid), Is.TypeOf<OkResult>());
            lookup.Setup(s => s.SessionIdOfPaymentIntent("pi_1")).ReturnsAsync((string)null);
            lookup.Setup(s => s.FindInvoiceByPaymentIntent("pi_1"))
                .ReturnsAsync(StripeInvoiceInfo.From(Newtonsoft.Json.JsonConvert.DeserializeObject<Stripe.Invoice>(failed)));
            Assert.That(await PostStripe("charge.failed", Charge(customer: "\"cus_1\"")), Is.TypeOf<OkResult>());
        }
        else
        {
            Assert.That(await PostStripe("invoice.payment_failed", failed), Is.TypeOf<OkResult>());
            Assert.That(await View("in_update"), Is.Null);
            Assert.That(await PostStripe("invoice.paid", paid), Is.TypeOf<OkResult>());
        }

        Assert.That(await db.PaymentRecords.AnyAsync(p => p.ExternalOrderId == "in_update"), Is.True);
        Assert.That(await Grants("stripe-invoice-in_update"), Is.Zero);
        Assert.That(await View("in_update"), Is.Null);
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Succeeded));
        lookup.Verify(s => s.GetInvoicePaymentError("in_update"), Times.Never);
    }

    [Test]
    public async Task AStripeFirstInvoiceDeclineDoesNotCreateARenewalAfterCheckoutWasGranted()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        await attempts.Grant(request.Id);

        Assert.That(await PostStripe("invoice.payment_failed", InvoiceJson("in_1", "subscription_create", "open", request.Id)), Is.TypeOf<OkResult>());
        Assert.That(await View("in_1"), Is.Null);
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    /// <summary>Regression guard: subscriptions sold before the grant marker existed have a PAID checkout without it; their renewals are no checkout</summary>
    [Test]
    public async Task ARenewalFailureOfASubscriptionWhoseCheckoutPredatesTheGrantMarkerIsARenewal()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        await MarkPaid(request.Id);

        await PostStripe("invoice.payment_failed", InvoiceJson("in_9", "subscription_cycle", "open", request.Id));

        Assert.That((await Row()).FailureReason, Is.Null);
        Assert.That((await Row("in_9")).RenewalSubscriptionId, Is.EqualTo("sub_1"));
    }

    /// <summary>A renewal request keyed by an invoice id is never taken for the checkout by the lookups that mark the checkout paid</summary>
    [Test]
    public async Task ARenewalRequestIsNeverTakenForTheCheckoutOfItsSubscription()
    {
        var request = await SeedCheckout("stripe", "cs_1", premium, 9.69m);
        await attempts.FailRenewal(new AttemptKey("stripe", "in_0"), new RecordedRequest("buyer", "l_premium", RenewalSubscriptionId: "sub_1"),
            new PaymentFailure(PaymentFailureReason.Declined));

        await PostStripe("checkout.session.completed", SubscriptionSession);

        Assert.That((await Row()).State, Is.EqualTo(Status.PAID));
        Assert.That((await Row("in_0")).State, Is.EqualTo(Status.FAILED));
        Assert.That((await attempts.FindCheckout("stripe", null, "cs_1")).Id, Is.EqualTo(request.Id));
        Assert.That(await attempts.FindCheckout("stripe", null, "in_0"), Is.Null);
    }

    // ---- PayPal subscriptions ----

    private SubscriptionService PayPalService(PayPalSubscription remotePayPal, out Mock<IPayPalSubscriptionApi> api)
    {
        api = new Mock<IPayPalSubscriptionApi>();
        api.Setup(p => p.Get("I-1")).ReturnsAsync(remotePayPal);
        return Service(null, api.Object);
    }

    private static PayPalSubscription FailedPayPal(string reason = "PAYER_CANNOT_PAY", string time = "2026-12-08T10:00:00Z", bool paidBefore = false) => new()
    {
        Id = "I-1", Status = "ACTIVE", BillingInfo = new PayPalBillingInfo
        {
            LastPayment = paidBefore ? new PayPalLastPayment { Amount = new PayPalMoney { CurrencyCode = "EUR", Value = "9.69" }, Time = "2026-11-08T10:00:00Z" } : null,
            LastFailedPayment = new PayPalLastFailedPayment
            {
                ReasonCode = reason, Time = time, Amount = new PayPalMoney { CurrencyCode = "EUR", Value = "9.69" }
            }
        }
    };

    [Test]
    public async Task APayPalPaymentFailureBeforeTheFirstPaymentFailsTheActivatedCheckout()
    {
        var request = await SeedCheckout("paypal", "I-1", premium, 9.69m);
        await MarkPaid(request.Id); // PayPal activated the subscription
        var controller = Webhooks(PayPalService(FailedPayPal(), out _));

        await controller.RecordPayPalSubscriptionPaymentFailed("I-1", "2026-12-08T10:00:01Z");

        var stored = await Row("I-1");
        Assert.That((stored.State, stored.FailureReason, stored.ProviderCode), Is.EqualTo((Status.PAID,
            (PaymentFailureReason?)PaymentFailureReason.PaymentMethodNotSupported, "PAYER_CANNOT_PAY")));
        Assert.That((await View("I-1")).State, Is.EqualTo(PaymentAttemptState.Failed));
    }

    [Test]
    public async Task APayPalPaymentFailureOfAPaidSubscriptionIsOneRenewalPerFailureTime()
    {
        var request = await SeedCheckout("paypal", "I-1", premium, 9.69m);
        await MarkPaid(request.Id); // a subscription sold before the grant marker: paid before, so no checkout failure
        var controller = Webhooks(PayPalService(FailedPayPal(reason: "PAYMENT_DENIED", paidBefore: true), out _));

        await controller.RecordPayPalSubscriptionPaymentFailed("I-1", "t");
        await controller.RecordPayPalSubscriptionPaymentFailed("I-1", "t");

        var renewals = await db.PaymentRequests.AsNoTracking().Where(r => r.RenewalSubscriptionId != null).ToListAsync();
        Assert.That(renewals.Select(r => (r.SessionId, r.FailureReason, r.FailedTries, r.Amount, r.State)), Is.EqualTo(new[]
            { ("I-1@2026-12-08T10:00:00Z", (PaymentFailureReason?)PaymentFailureReason.Declined, 1, 9.69m, Status.FAILED) }));
        Assert.That((await Row("I-1")).FailureReason, Is.Null, "the checkout is not touched");
        Assert.That((await attempts.FindCheckout("paypal", null, "I-1")).Id, Is.EqualTo(request.Id), "the checkout lookup never takes the renewal");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ALatePayPalFailureDoesNotCreateAFailedAttemptAfterPayment(bool hasFailureDetails)
    {
        var request = await SeedCheckout("paypal", "I-1", premium, 9.69m);
        await attempts.Grant(request.Id);
        var remote = FailedPayPal(paidBefore: true);
        remote.BillingInfo.LastPayment.Time = "2026-12-08T11:00:00Z";
        if (!hasFailureDetails)
            remote.BillingInfo.LastFailedPayment = null;
        var controller = Webhooks(PayPalService(remote, out _));

        await controller.RecordPayPalSubscriptionPaymentFailed("I-1", "2026-12-08T10:00:01Z");

        Assert.That(await db.PaymentRequests.CountAsync(), Is.EqualTo(1));
        Assert.That((await View("I-1")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    [Test]
    public async Task ALatePayPalSaleDoesNotSucceedAFailureFromALaterBillingCycle()
    {
        var buyer = await FailPayPalRenewals("previous", "later");
        await Age("I-1@previous", TimeSpan.FromDays(31));
        await Age("I-1@later", TimeSpan.FromDays(1));
        var subscription = new UserSubscription { ExternalId = "I-1", ProviderSlug = "paypal", User = buyer, Product = premium };
        var sale = new SubscriptionPaymentOutcome(subscription, premium, "SALE-2", 9.69m, "EUR", "DE",
            null, null, null, DateTime.UtcNow.AddDays(-30), IsRenewal: true);

        await Webhooks().RecordSubscriptionAttemptSuccess(sale, "paypal", null);

        Assert.That((await View("I-1@previous")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
        Assert.That((await View("I-1@later")).State, Is.EqualTo(PaymentAttemptState.Failed));
    }

    [Test]
    public async Task APaidSaleAfterAFailedPayPalRenewalSucceedsTheRenewalAndOnlyGrantedPaymentsSucceedCheckouts()
    {
        var checkout = await SeedCheckout("paypal", "I-1", premium, 9.69m);
        var buyer = await users.GetOrCreate("buyer");
        await attempts.FailRenewal(new AttemptKey("paypal", "I-1@t"), new RecordedRequest("buyer", RenewalSubscriptionId: "I-1"),
            new PaymentFailure(PaymentFailureReason.Declined));
        var subscription = new UserSubscription { ExternalId = "I-1", ProviderSlug = "paypal", User = buyer, Product = premium };
        var controller = Webhooks();
        SubscriptionPaymentOutcome Outcome(bool renewal, bool proration = false) =>
            new(subscription, premium, "SALE-1", 9.69m, "EUR", "DE", null, null, null, DateTime.UtcNow, IsRenewal: renewal, IsProration: proration);

        await controller.RecordSubscriptionAttemptSuccess(Outcome(renewal: true, proration: true), "paypal", null);
        Assert.That((await View("I-1@t")).State, Is.EqualTo(PaymentAttemptState.Failed), "a proration pays no cycle");
        Assert.That((await View("I-1")).State, Is.EqualTo(PaymentAttemptState.Started));

        await controller.RecordSubscriptionAttemptSuccess(Outcome(renewal: true), "paypal", null);
        Assert.That((await View("I-1@t")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
        Assert.That((await View("I-1")).State, Is.EqualTo(PaymentAttemptState.Started));

        await controller.RecordSubscriptionAttemptSuccess(Outcome(renewal: false), "paypal", null);
        Assert.That((await Row("I-1")).GrantedAt, Is.Not.Null);
        Assert.That((await View("I-1")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
        Assert.That((await db.PaymentRequests.AsNoTracking().SingleAsync(r => r.Id == checkout.Id)).State, Is.EqualTo(Status.CREATED),
            "granting only marks the checkout, its State is set by the subscription code");
    }

    /// <summary>
    /// Regression: a paid PayPal sale only succeeded the newest failed renewal, so a cycle that failed at t1 and t2 and was paid at t3
    /// kept t1 failed. It pays every failure since the previous paid sale; a failure of an earlier cycle stays failed.
    /// </summary>
    [Test]
    public async Task APaidPayPalRenewalSucceedsEveryFailureOfItsCycleButNoneOfAnEarlierCycle()
    {
        var buyer = await FailPayPalRenewals("t0", "t1", "t2");
        await Age("I-1@t0", TimeSpan.FromDays(40));
        db.PaymentRecords.AddRange(PayPalSale(buyer, "SALE-1", TimeSpan.FromDays(30)), PayPalSale(buyer, "SALE-2", TimeSpan.Zero));
        await db.SaveChangesAsync(); // SALE-2 is the sale paid now: already recorded when PayPal redelivers its webhook

        await PayPalRenewalPaid(buyer, "SALE-2");

        Assert.That((await View("I-1@t0")).State, Is.EqualTo(PaymentAttemptState.Failed), "an earlier cycle was not paid by this sale");
        Assert.That((await View("I-1@t1")).State, Is.EqualTo(PaymentAttemptState.Succeeded), "the first failure of the cycle paid now");
        Assert.That((await View("I-1@t2")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    /// <summary>A sale whose payment record is missing still ends its cycle: failures older than its granted renewal stay failed</summary>
    [Test]
    public async Task APaidPayPalRenewalLeavesFailuresOlderThanTheLastGrantedRenewalFailed()
    {
        var buyer = await FailPayPalRenewals("t0", "t1", "t2");
        await Age("I-1@t0", TimeSpan.FromDays(40));
        await db.PaymentRequests.Where(r => r.SessionId == "I-1@t1").ExecuteUpdateAsync(s => s
            .SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddDays(-35)).SetProperty(r => r.State, Status.PAID)
            .SetProperty(r => r.GrantedAt, DateTime.UtcNow.AddDays(-30)));
        db.ChangeTracker.Clear();

        await PayPalRenewalPaid(buyer, "SALE-2");

        Assert.That((await View("I-1@t0")).State, Is.EqualTo(PaymentAttemptState.Failed));
        Assert.That((await View("I-1@t2")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    private async Task<User> FailPayPalRenewals(params string[] times)
    {
        var buyer = await users.GetOrCreate("buyer");
        foreach (var time in times)
            await attempts.FailRenewal(new AttemptKey("paypal", $"I-1@{time}"), new RecordedRequest("buyer", RenewalSubscriptionId: "I-1"),
                new PaymentFailure(PaymentFailureReason.Declined));
        return buyer;
    }

    private async Task Age(string sessionId, TimeSpan age)
    {
        await db.PaymentRequests.Where(r => r.SessionId == sessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow - age));
        db.ChangeTracker.Clear();
    }

    private static PaymentRecord PayPalSale(User buyer, string saleId, TimeSpan age) => new()
    {
        UserId = buyer.Id, ExternalUserId = buyer.ExternalId, Provider = "paypal", ExternalOrderId = saleId, ExternalTransactionId = "I-1",
        IsSubscriptionPayment = true, Currency = "EUR", GrossAmount = 9.69m, PaidAt = DateTime.UtcNow - age, RecordedAt = DateTime.UtcNow
    };

    private Task PayPalRenewalPaid(User buyer, string saleId)
    {
        var subscription = new UserSubscription { ExternalId = "I-1", ProviderSlug = "paypal", User = buyer, Product = premium };
        return Webhooks().RecordSubscriptionAttemptSuccess(new SubscriptionPaymentOutcome(subscription, premium, saleId, 9.69m, "EUR", "DE",
            null, null, null, DateTime.UtcNow, IsRenewal: true), "paypal", null);
    }

    // ---- CoinGate ----

    private sealed class VerifiedCoinGate(IConfiguration config) : CoinGateService(config, NullLogger<CoinGateService>.Instance)
    {
        public override Task<bool> VerifyCallback(CoinGateCallback callback, string expectedUserId, int expectedProductId, decimal expectedCoinAmount) =>
            Task.FromResult(true);
    }

    private async Task<TopUpProduct> SeedCoinGateBuyer()
    {
        var coins = new TopUpProduct { Id = 153, Slug = "c_cc", Title = "coins", Cost = 100, Price = 9.69m, CurrencyCode = "EUR", ProviderSlug = "coingate", Type = Product.ProductType.TOP_UP };
        db.TopUpProducts.Add(coins);
        await users.GetOrCreate("buyer");
        await db.SaveChangesAsync();
        return coins;
    }

    private async Task<IActionResult> PostCoinGate(string status, int productId = 153)
    {
        var controller = Webhooks(coinGate: new VerifiedCoinGate(new ConfigurationBuilder().Build()));
        controller.Request.ContentType = "application/json";
        controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes($$$"""
            {"id":4242,"order_id":"CG-buyer-{{{productId}}}-1","status":"{{{status}}}","price_amount":"9.69","price_currency":"EUR","created_at":"2026-12-08T11:36:26+00:00"}
            """));
        return await controller.CoinGate("buyer", productId, 100);
    }

    [Test]
    public async Task AnInvalidCoinGateOrderIsUnderpaidAndNeverCountsTowardTheCheckoutLimits()
    {
        await SeedCoinGateBuyer();

        Assert.That(await PostCoinGate("invalid"), Is.TypeOf<OkResult>());

        var row = await Row("4242");
        Assert.That((row.Provider, row.State, row.FailureReason, row.Amount), Is.EqualTo(("coingate", Status.FAILED,
            (PaymentFailureReason?)PaymentFailureReason.CryptoUnderpaid, 9.69m)));
        var status = await View("4242");
        Assert.That((status.State, status.Reason, status.Kind, status.ProductSlug), Is.EqualTo((PaymentAttemptState.Failed,
            (PaymentFailureReason?)PaymentFailureReason.CryptoUnderpaid, PaymentAttemptKind.TopUp, "c_cc")));
    }

    [Test]
    public async Task ExpiredAndCanceledCoinGateOrdersEndTheirRequest()
    {
        await SeedCoinGateBuyer();
        await PostCoinGate("expired");
        var expired = await View("4242");
        Assert.That((expired.State, expired.Reason), Is.EqualTo((PaymentAttemptState.Expired, (PaymentFailureReason?)PaymentFailureReason.CheckoutExpired)));

        await attempts.EndCoinGate(new AttemptKey("coingate", "4243"), new RecordedRequest("buyer"), expired: false);
        var canceled = await View("4243");
        Assert.That((canceled.State, canceled.Reason), Is.EqualTo((PaymentAttemptState.Canceled, (PaymentFailureReason?)null)));
    }

    [Test]
    public async Task APaidCoinGateOrderIsPaidOnceTheCoinsAreCredited()
    {
        await SeedCoinGateBuyer();

        Assert.That(await PostCoinGate("paid"), Is.TypeOf<OkResult>());

        Assert.That((await Buyer()).Balance, Is.EqualTo(100));
        var row = await Row("4242");
        Assert.That((row.State, row.GrantedAt != null), Is.EqualTo((Status.PAID, true)));
        Assert.That((await View("4242")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    // ---- Lemon Squeezy ----

    private async Task<IActionResult> PostLemonSqueezy(string eventName, string customData, string data)
    {
        var json = $$$"""{"meta":{"event_name":"{{{eventName}}}","custom_data":{{{customData}}}},"data":{{{data}}}}""";
        var payload = Encoding.UTF8.GetBytes(json);
        var controller = Webhooks();
        controller.Request.Body = new MemoryStream(payload);
        return await controller.LemonSqueezy(Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("test"), payload)));
    }

    private static string SignedCustomData(bool subscription, string userId = "buyer", int productId = 1)
    {
        var isSubscription = subscription ? "true" : "false";
        var signature = LemonSqueezyCustomDataSigner.Sign("test", userId, productId, 100, isSubscription, null, 0, 0);
        return $$$"""{"user_id":"{{{userId}}}","product_id":{{{productId}}},"coin_amount":100,"is_subscription":"{{{isSubscription}}}","signature":"{{{signature}}}"}""";
    }

    private const string LemonSqueezyFailedInvoice =
        """{"type":"subscription-invoices","id":"inv-1","attributes":{"subscription_id":2368206,"status":"pending","total":1199,"currency":"USD"}}""";

    /// <summary>Regression: an order that is not paid (yet) fell into the unknown-event branch and answered 500, so Lemon Squeezy kept retrying it</summary>
    [TestCase("pending")]
    [TestCase("failed")]
    public async Task ALemonSqueezyOrderThatIsNotPaidIsAcknowledged(string status)
    {
        var result = await PostLemonSqueezy("order_created", SignedCustomData(false),
            $$$"""{"type":"orders","id":"7","attributes":{"identifier":"order-7","status":"{{{status}}}","total":969}}""");

        Assert.That(result, Is.TypeOf<OkResult>());
    }

    /// <summary>The stored Lemon Squeezy owner takes precedence over signed checkout data.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ALemonSqueezyPaymentFailureIsAFailedRenewalOfItsStoredOwner(bool conflictingOwner)
    {
        var customData = conflictingOwner ? SignedCustomData(true, "other") : "null";
        var buyer = await users.GetOrCreate("buyer");
        if (conflictingOwner)
            db.Subscriptions.Add(new UserSubscription { ExternalId = "2368206", ProviderSlug = "paypal", User = await users.GetOrCreate("other"), Product = premium });
        db.Subscriptions.Add(new UserSubscription { ExternalId = "2368206", ProviderSlug = "lemonsqueezy", User = buyer, Product = premium, Status = "active", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var result = await PostLemonSqueezy("subscription_payment_failed", customData, LemonSqueezyFailedInvoice);

        Assert.That(result, Is.TypeOf<OkResult>());
        var row = await Row("inv-1");
        Assert.That((row.Provider, row.State, row.FailureReason, row.RenewalSubscriptionId, row.Amount),
            Is.EqualTo(("lemonsqueezy", Status.FAILED, (PaymentFailureReason?)PaymentFailureReason.Declined, "2368206", 11.99m)));
        var status = await View("inv-1");
        Assert.That((status.Kind, status.ProductSlug, status.Amount, status.Currency),
            Is.EqualTo((PaymentAttemptKind.SubscriptionRenewal, "l_premium", (decimal?)11.99m, "USD")), "the amount in the currency it was charged in");
    }

    [Test]
    public async Task ALemonSqueezyPaymentFailureUsesSignedUserAndProductWithoutAStoredSubscription()
    {
        var buyer = await users.GetOrCreate("buyer");
        var customData = SignedCustomData(true, buyer.ExternalId, premiumPlus.Id);

        var result = await PostLemonSqueezy("subscription_payment_failed", customData, LemonSqueezyFailedInvoice);

        Assert.That(result, Is.TypeOf<OkResult>());
        var row = await db.PaymentRequests.AsNoTracking().Include(r => r.User).Include(r => r.ProductId).SingleAsync();
        Assert.That((row.SessionId, row.State, row.User?.Id, row.ProductId?.Id),
            Is.EqualTo(("inv-1", Status.FAILED, (int?)buyer.Id, (int?)premiumPlus.Id)));
    }

    [TestCase(false, PaymentRecordStatus.Confirmed, null)]
    [TestCase(false, PaymentRecordStatus.Refunded, null)]
    [TestCase(true, PaymentRecordStatus.Confirmed, PaymentAttemptState.Succeeded)]
    [TestCase(true, PaymentRecordStatus.PartiallyRefunded, PaymentAttemptState.Succeeded)]
    [TestCase(true, PaymentRecordStatus.Refunded, PaymentAttemptState.Refunded)]
    public async Task ALateLemonSqueezyFailureKeepsTheRecordedOutcome(bool previousFailure, PaymentRecordStatus recordedStatus,
        PaymentAttemptState? expected)
    {
        var buyer = await users.GetOrCreate("buyer");
        var signed = SignedCustomData(true, buyer.ExternalId, premium.Id);
        if (previousFailure)
            Assert.That(await PostLemonSqueezy("subscription_payment_failed", signed, LemonSqueezyFailedInvoice), Is.TypeOf<OkResult>());
        await RecordLemonInvoice(buyer, recordedStatus);

        Assert.That(await PostLemonSqueezy("subscription_payment_failed", signed, LemonSqueezyFailedInvoice), Is.TypeOf<OkResult>());

        Assert.That((await View("inv-1"))?.State, Is.EqualTo(expected));
    }

    [TestCase(true, true, PaymentAttemptState.Refunded)]
    [TestCase(true, false, PaymentAttemptState.Refunded)]
    [TestCase(false, true, PaymentAttemptState.Succeeded)]
    public async Task ALemonSqueezyRefundKeepsItsOutcomeAfterThePaidWebhookReplays(bool fullyRefunded, bool paymentRecorded,
        PaymentAttemptState expected)
    {
        var buyer = await users.GetOrCreate("buyer");
        var signed = SignedCustomData(true, buyer.ExternalId, premium.Id);
        var paid = LemonSqueezyFailedInvoice.Replace("pending", "paid");
        var refunded = fullyRefunded ? "refunded" : "partial_refund";
        var refundedAmount = fullyRefunded ? 1199 : 500;
        var refund = $$$"""{"type":"subscription-invoices","id":"inv-1","attributes":{"subscription_id":2368206,"billing_reason":"updated","status":"{{{refunded}}}","total":1199,"refunded_amount":{{{refundedAmount}}},"currency":"USD"}}""";
        Assert.That(await PostLemonSqueezy("subscription_payment_failed", signed, LemonSqueezyFailedInvoice), Is.TypeOf<OkResult>());
        if (paymentRecorded)
        {
            await RecordLemonInvoice(buyer, PaymentRecordStatus.Confirmed);
            Assert.That(await PostLemonSqueezy("subscription_payment_recovered", signed, paid), Is.TypeOf<OkResult>());
            Assert.That((await View("inv-1")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
        }

        Assert.That(await PostLemonSqueezy("subscription_payment_refunded", signed, refund), Is.TypeOf<OkResult>());
        Assert.That((await View("inv-1")).State, Is.EqualTo(expected));
        Assert.That(await PostLemonSqueezy("subscription_payment_recovered", signed, paid), Is.TypeOf<OkResult>());
        Assert.That((await View("inv-1")).State, Is.EqualTo(expected));
    }

    private Task RecordLemonInvoice(User buyer, PaymentRecordStatus status)
    {
        db.PaymentRecords.Add(new PaymentRecord
        {
            UserId = buyer.Id, ExternalUserId = buyer.ExternalId, Provider = "lemonsqueezy", IsSubscriptionPayment = true,
            ExternalOrderId = "ls-invoice-inv-1", ExternalTransactionId = "inv-1", Currency = "USD", GrossAmount = 11.99m,
            PaidAt = DateTime.UtcNow, RecordedAt = DateTime.UtcNow, Status = status
        });
        return db.SaveChangesAsync();
    }

    [Test]
    public async Task ALemonSqueezyPaymentFailureWithUnsignedCustomDataRecordsNothingWithoutAStoredSubscription()
    {
        await users.GetOrCreate("buyer");
        var customData = $$$"""{"user_id":"buyer","product_id":{{{premiumPlus.Id}}},"coin_amount":100,"is_subscription":"true"}""";

        var result = await PostLemonSqueezy("subscription_payment_failed", customData, LemonSqueezyFailedInvoice);

        Assert.That(result, Is.TypeOf<OkResult>());
        Assert.That(await db.PaymentRequests.AnyAsync(), Is.False);
    }
}
