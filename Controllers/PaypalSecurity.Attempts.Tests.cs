using System;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Status = Coflnet.Payments.Models.PaymentRequest.Status;

namespace Payments.Controllers;

/// <summary>
/// PayPal top-ups used to drop every refusal without a trace: the buyer was never told why the order stayed unpaid.
/// Each refusal is now recorded on the order's <see cref="PaymentRequest"/> with a user-safe reason, its State stays as it was.
/// </summary>
public partial class PaypalSecurityTests
{
    private const string Approval = """
        {"id":"EVENT","event_type":"CHECKOUT.ORDER.APPROVED","resource":{"id":"ORDER","purchase_units":[{"custom_id":"1;100;sender"}]}}
        """;
    private const string Capture = "/v2/checkout/orders/ORDER/capture";
    private const string InstrumentDeclined = """{"name":"UNPROCESSABLE_ENTITY","details":[{"issue":"INSTRUMENT_DECLINED"}]}""";

    private Task<PaymentRequest> Order() => db.PaymentRequests.AsNoTracking().SingleAsync(r => r.SessionId == "ORDER");

    private Task<PaymentAttemptStatus> Attempt() =>
        new PaymentAttemptService(db, NullLogger<PaymentAttemptService>.Instance).Get("sender", "ORDER");

    private void SetApprovedOrder(string country = "DE", string amount = "10.00")
    {
        SetOrder("APPROVED", amount: amount);
        paypal.Replies["/v2/checkout/orders/ORDER"]["payer"]["address"]["country_code"] = country;
        paypal.Replies[Capture] = JObject.Parse("""{"id":"ORDER","status":"COMPLETED"}""");
    }

    /// <summary>Makes every write of a failure reason fail, as a broken recording would</summary>
    private Task BreakFailureRecording() => db.Database.ExecuteSqlRawAsync(
        "CREATE TRIGGER refuse BEFORE UPDATE OF FailureReason ON PaymentRequests WHEN NEW.FailureReason IS NOT NULL BEGIN SELECT RAISE(ABORT, 'permission denied'); END");

    [Test]
    public async Task ApprovalFromARefusedCountryRecordsTheCountryAndStillReturnsOkWithoutCapturing()
    {
        await SeedRequest();
        SetApprovedOrder("CH");

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());

        var order = await Order();
        Assert.That((order.State, order.FailureReason, order.Country, order.FailedTries),
            Is.EqualTo((Status.CREATED, (PaymentFailureReason?)PaymentFailureReason.CountryNotSupported, "CH", 1)));
        var attempt = await Attempt();
        Assert.That((attempt.State, attempt.Country, attempt.Kind, attempt.ProductSlug, attempt.Amount),
            Is.EqualTo((PaymentAttemptState.Failed, "CH", PaymentAttemptKind.TopUp, "paypal-coins", (decimal?)10m)));
        Assert.That(paypal.Calls, Does.Not.Contain(Capture));
    }

    [Test]
    public async Task ApprovalOfAPriceMismatchRecordsAProviderError()
    {
        await SeedRequest(amount: 10);
        SetApprovedOrder(amount: "0.01");

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());

        var attempt = await Attempt();
        Assert.That((attempt.State, attempt.Reason), Is.EqualTo((PaymentAttemptState.Failed, (PaymentFailureReason?)PaymentFailureReason.ProviderError)));
        Assert.That(paypal.Calls, Does.Not.Contain(Capture));
    }

    [Test]
    public async Task ApprovalOfAnOrderWeNeverCreatedRecordsNothing()
    {
        SetApprovedOrder();

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());

        Assert.That(await db.PaymentRequests.CountAsync(), Is.Zero, "there is no buyer of ours to tell");
    }

    [Test]
    public async Task ApprovalWithTooManyRecentTopUpsRecordsThePurchaseLimit()
    {
        await SeedRequest();
        SetApprovedOrder();
        for (var i = 0; i < 2; i++)
            db.FiniteTransactions.Add(new FiniteTransaction { Product = topup, User = sender, Amount = 100, Reference = "earlier" + i, Timestamp = DateTime.UtcNow });
        await db.SaveChangesAsync();

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());

        Assert.That((await Attempt()).Reason, Is.EqualTo(PaymentFailureReason.PurchaseLimitReached));
        Assert.That(paypal.Calls, Does.Not.Contain(Capture));
    }

    [Test]
    public async Task ApprovalFromMarylandWithFewCoinsRecordsTheCountryRefusal()
    {
        await SeedRequest();
        SetApprovedOrder("US");
        paypal.Replies["/v2/checkout/orders/ORDER"]["payer"]["address"]["admin_area_1"] = "MD";

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());

        var attempt = await Attempt();
        Assert.That((attempt.Reason, attempt.Country), Is.EqualTo(((PaymentFailureReason?)PaymentFailureReason.CountryNotSupported, (string)null)),
            "a region-level refusal must not claim the whole country is unsupported");
    }

    /// <summary>Regression: the capture error (here a declined funding source) was logged and thrown away</summary>
    [Test]
    public async Task CaptureRefusedWithInstrumentDeclinedRecordsAnUnsupportedPaymentMethod()
    {
        await SeedRequest();
        SetApprovedOrder();
        paypal.Errors[Capture] = InstrumentDeclined;

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());

        var order = await Order();
        Assert.That((order.State, order.FailureReason, order.ProviderCode),
            Is.EqualTo((Status.CREATED, (PaymentFailureReason?)PaymentFailureReason.PaymentMethodNotSupported, "INSTRUMENT_DECLINED")));
        Assert.That((await Attempt()).State, Is.EqualTo(PaymentAttemptState.Failed));
    }

    [Test]
    public async Task CaptureNeedingPayerActionIsActionRequiredNotFailed()
    {
        await SeedRequest();
        SetApprovedOrder();
        paypal.Errors[Capture] = """{"name":"UNPROCESSABLE_ENTITY","details":[{"issue":"PAYER_ACTION_REQUIRED"}]}""";

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());

        var attempt = await Attempt();
        Assert.That((attempt.State, attempt.FailedTries), Is.EqualTo((PaymentAttemptState.ActionRequired, 0)));
        Assert.That((await Order()).State, Is.EqualTo(Status.WAITING));
    }

    [TestCase("DECLINED", PaymentAttemptState.Failed, PaymentFailureReason.Declined)]
    [TestCase("PENDING", PaymentAttemptState.Processing, null)]
    public async Task ReturnedCaptureStatusIsChecked(string status, PaymentAttemptState state, PaymentFailureReason? reason)
    {
        await SeedRequest();
        SetApprovedOrder();
        paypal.Replies[Capture] = JObject.Parse($$$"""
            {"id":"ORDER","status":"COMPLETED","purchase_units":[{"payments":{"captures":[{"id":"CAPTURE","status":"{{{status}}}"}]}}]}
            """);

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());

        var attempt = await Attempt();
        Assert.That((attempt.State, attempt.Reason), Is.EqualTo((state, reason)));
    }

    [TestCase("PAYMENT.CAPTURE.DENIED", PaymentAttemptState.Failed, PaymentFailureReason.Declined, "DENIED")]
    [TestCase("PAYMENT.CAPTURE.DECLINED", PaymentAttemptState.Failed, PaymentFailureReason.Declined, "DECLINED")]
    [TestCase("PAYMENT.CAPTURE.PENDING", PaymentAttemptState.Processing, null, "PENDING")]
    public async Task CaptureEventsAreReadAgainAndRecordedAgainstTheirOrder(string eventType, PaymentAttemptState state,
        PaymentFailureReason? reason, string captureStatus)
    {
        await SeedRequest();
        SetOrder();
        paypal.Replies["/v2/payments/captures/CAPTURE"]["status"] = captureStatus;

        Assert.That(await Controller(Completion.Replace("PAYMENT.CAPTURE.COMPLETED", eventType)).Paypal(), Is.TypeOf<OkResult>());

        var attempt = await Attempt();
        Assert.That((attempt.State, attempt.Reason), Is.EqualTo((state, reason)));
        Assert.That(sender.Balance, Is.EqualTo(99));
    }

    /// <summary>A PayPal outage must not cause redelivery of informational capture events.</summary>
    [TestCase("DENIED")]
    [TestCase("DECLINED")]
    [TestCase("PENDING")]
    public async Task CaptureStatusLookupFailureStillAcknowledgesTheEvent(string status)
    {
        await SeedRequest();
        SetOrder();
        paypal.Errors["/v2/payments/captures/CAPTURE"] = InstrumentDeclined;

        var result = await Controller(Completion.Replace("PAYMENT.CAPTURE.COMPLETED", $"PAYMENT.CAPTURE.{status}")).Paypal();

        Assert.That(result, Is.TypeOf<OkResult>());
        Assert.That(paypal.Calls, Does.Contain("/v2/payments/captures/CAPTURE"));
        Assert.That((await Attempt()).State, Is.EqualTo(PaymentAttemptState.Started));
    }

    [Test]
    public async Task CreditingTheCaptureSucceedsTheOrderAndALateDenialCannotOverwriteIt()
    {
        await SeedRequest();
        SetOrder();

        Assert.That(await Controller(Completion).Paypal(), Is.TypeOf<OkResult>());
        Assert.That(sender.Balance, Is.EqualTo(199));
        Assert.That((await Attempt()).State, Is.EqualTo(PaymentAttemptState.Succeeded));

        paypal.Replies["/v2/payments/captures/CAPTURE"]["status"] = "DENIED";
        Assert.That(await Controller(Completion.Replace("PAYMENT.CAPTURE.COMPLETED", "PAYMENT.CAPTURE.DENIED")).Paypal(), Is.TypeOf<OkResult>());

        var order = await Order();
        Assert.That((order.State, order.FailureReason, order.FailedTries), Is.EqualTo((Status.PAID, (PaymentFailureReason?)null, 0)));
        Assert.That((await Attempt()).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    [Test]
    public async Task AnOrderDeclinedOnceIsSucceededWhenItsLaterCaptureIsCredited()
    {
        await SeedRequest();
        SetApprovedOrder();
        paypal.Errors[Capture] = InstrumentDeclined;
        await Controller(Approval).Paypal();
        SetOrder();

        Assert.That(await Controller(Completion).Paypal(), Is.TypeOf<OkResult>());

        Assert.That(sender.Balance, Is.EqualTo(199));
        var attempt = await Attempt();
        Assert.That((attempt.State, attempt.Reason), Is.EqualTo((PaymentAttemptState.Succeeded, (PaymentFailureReason?)null)));
    }

    /// <summary>Regression: recording ran inside the serializable crediting transaction, so a broken recording aborted the crediting</summary>
    [Test]
    public async Task CreditingDoesNotDependOnFailureRecording()
    {
        await SeedRequest();
        SetOrder();
        await BreakFailureRecording();

        Assert.That(await Controller(Completion).Paypal(), Is.TypeOf<OkResult>());

        Assert.That(sender.Balance, Is.EqualTo(199));
        Assert.That((await Order()).State, Is.EqualTo(Status.PAID));
    }

    /// <summary>Regression: a throwing record after a declined capture made the handler fail, so PayPal redelivered and the capture was retried</summary>
    [Test]
    public async Task ARecordingFailureAfterADeclinedCaptureStillAcknowledgesTheWebhook()
    {
        await SeedRequest();
        SetApprovedOrder();
        paypal.Errors[Capture] = InstrumentDeclined;
        await BreakFailureRecording();

        Assert.That(await Controller(Approval).Paypal(), Is.TypeOf<OkResult>());
        Assert.That((await Order()).FailureReason, Is.Null);
    }

    [Test]
    public async Task CompletedCaptureFromARefusedCountryIsRefundPendingAndNeverSucceeds()
    {
        await SeedRequest();
        SetOrder();
        paypal.Replies["/v2/checkout/orders/ORDER"]["payer"]["address"]["country_code"] = "CH";

        Assert.That(await Controller(Completion).Paypal(), Is.TypeOf<OkResult>());

        var attempt = await Attempt();
        Assert.That((attempt.State, attempt.Reason, attempt.Country), Is.EqualTo((PaymentAttemptState.RefundPending,
            (PaymentFailureReason?)PaymentFailureReason.CountryNotSupported, "CH")));
        Assert.That(sender.Balance, Is.EqualTo(99));
    }
}
