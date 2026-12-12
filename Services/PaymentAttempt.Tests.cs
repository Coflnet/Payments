using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using NUnit.Framework;
using Payments.Controllers;
using Status = Coflnet.Payments.Models.PaymentRequest.Status;

namespace Coflnet.Payments.Services;

/// <summary>
/// Why a payment failed is recorded on its <see cref="PaymentRequest"/>: a decline only fills the failure columns, so the State the
/// anti-fraud limits, the checkout reuse and the revenue export read stays as it was.
/// </summary>
public class PaymentAttemptTests
{
    private SqliteConnection connection;
    private PaymentContext db;
    private PaymentAttemptService attempts;
    private BeforeNextCommand race;
    private TopUpProduct coins;
    private TopUpProduct plan;

    [SetUp]
    public async Task SetUp()
    {
        connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        race = new BeforeNextCommand(connection);
        db = new PaymentContext(new DbContextOptionsBuilder<PaymentContext>().UseSqlite(connection).AddInterceptors(race).Options);
        await db.Database.EnsureCreatedAsync();
        attempts = new PaymentAttemptService(db, NullLogger<PaymentAttemptService>.Instance);
        coins = new TopUpProduct { Slug = "coins", Title = "coins", Price = 9.69m, Cost = 1800, CurrencyCode = "eur", ProviderSlug = "stripe", Type = Product.ProductType.TOP_UP };
        plan = new TopUpProduct { Slug = "l_premium", Title = "premium", Price = 9.69m, Cost = 1800, CurrencyCode = "eur", ProviderSlug = "lemonsqueezy", Type = Product.ProductType.SERVICE, OwnershipSeconds = 2430000 };
        db.TopUpProducts.AddRange(coins, plan);
        db.Users.AddRange(new User { ExternalId = "buyer" }, new User { ExternalId = "someone" });
        await db.SaveChangesAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await db.DisposeAsync();
        await connection.DisposeAsync();
    }

    private static AttemptKey Key(string reference = "cs_1", string provider = "stripe") => new(provider, reference);

    private static PaymentFailure Declined(string code = "card_declined", string decline = "generic_decline") =>
        new(PaymentFailureReason.Declined, code, decline);

    private async Task<PaymentRequest> Seed(string sessionId = "cs_1", Status state = Status.CREATED, TimeSpan? age = null, string user = "buyer",
        TopUpProduct product = null, string provider = "stripe", TimeSpan? updatedAge = null)
    {
        var created = DateTime.UtcNow - (age ?? TimeSpan.FromMinutes(1));
        var request = new PaymentRequest
        {
            User = await db.Users.SingleAsync(u => u.ExternalId == user), ProductId = product ?? coins, Provider = provider, SessionId = sessionId,
            Amount = 9.69m, State = state, CreatedAt = created, UpdatedAt = updatedAge == null ? created : DateTime.UtcNow - updatedAge.Value
        };
        db.PaymentRequests.Add(request);
        await db.SaveChangesAsync();
        return request;
    }

    private Task<PaymentRequest> Row(int id) => db.PaymentRequests.AsNoTracking().SingleAsync(r => r.Id == id);

    private Task<PaymentAttemptStatus> View(string reference = "cs_1", string user = "buyer") => attempts.Get(user, reference);

    // ---- recording on checkouts ----

    /// <summary>Regression guard: moving a declined checkout to FAILED would drop it from the card-testing limits (they count CREATED..PAID)</summary>
    [Test]
    public async Task ADeclineFillsTheFailureColumnsAndKeepsTheState()
    {
        var request = await Seed();

        await attempts.Fail(Key(), Declined());

        var row = await Row(request.Id);
        Assert.That((row.State, row.FailureReason, row.ProviderCode, row.ProviderDeclineCode, row.FailedTries), Is.EqualTo(
            (Status.CREATED, (PaymentFailureReason?)PaymentFailureReason.Declined, "card_declined", "generic_decline", 1)));
        var status = await View();
        Assert.That((status.State, status.Reason, status.Kind, status.ProductSlug, status.Currency),
            Is.EqualTo((PaymentAttemptState.Failed, (PaymentFailureReason?)PaymentFailureReason.Declined, PaymentAttemptKind.TopUp, "coins", "EUR")));
    }

    [Test]
    public async Task PaidAndRefundPendingRequestsAreFinalAndLateFailuresNeverTouchThem()
    {
        var paid = await Seed("cs_ok", Status.PAID);
        var refund = await Seed("cs_refund", Status.REFUND_PENDING, updatedAge: TimeSpan.FromHours(3));
        var refundMarkedAt = (await Row(refund.Id)).UpdatedAt;

        foreach (var reference in new[] { "cs_ok", "cs_refund" })
        {
            await attempts.Fail(Key(reference), Declined());
            await attempts.Expire(Key(reference));
            await attempts.Processing(Key(reference));
            await attempts.ActionRequired(Key(reference), "PAYER_ACTION_REQUIRED");
            await attempts.Grant(Key(reference));
        }

        var ok = await Row(paid.Id);
        Assert.That((ok.State, ok.FailureReason, ok.FailedTries), Is.EqualTo((Status.PAID, (PaymentFailureReason?)null, 0)));
        Assert.That((await View("cs_ok")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
        var refunding = await Row(refund.Id);
        Assert.That((refunding.State, refunding.FailureReason, refunding.UpdatedAt), Is.EqualTo((Status.REFUND_PENDING, (PaymentFailureReason?)null, refundMarkedAt)),
            "the revenue export filters refund-pending requests by UpdatedAt");
        Assert.That((await View("cs_refund")).State, Is.EqualTo(PaymentAttemptState.RefundPending));
    }

    [Test]
    public async Task AFailedCheckoutStillSucceedsWhenTheBuyerRetriesInTheSameCheckout()
    {
        var request = await Seed();
        await attempts.Fail(Key(), new PaymentFailure(PaymentFailureReason.InsufficientFunds, "card_declined", "insufficient_funds"));

        await db.PaymentRequests.Where(r => r.Id == request.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.State, Status.PAID));

        var status = await View();
        Assert.That((status.State, status.Reason, status.FailedTries), Is.EqualTo((PaymentAttemptState.Succeeded, (PaymentFailureReason?)null, 1)),
            "the tries stay as history, the reason is not shown any more");
    }

    [Test]
    public async Task FailedTriesCountEveryFailureButNotARedeliveryOfTheSameOne()
    {
        var request = await Seed();
        await attempts.Fail(Key(), Declined());
        await attempts.Fail(Key(), Declined());
        Assert.That((await Row(request.Id)).FailedTries, Is.EqualTo(1), "the same event delivered twice is one failure");

        await attempts.Fail(Key(), new PaymentFailure(PaymentFailureReason.InsufficientFunds, "card_declined", "insufficient_funds"));
        await attempts.Fail(Key(), new PaymentFailure(PaymentFailureReason.CardExpired, "expired_card"));

        var row = await Row(request.Id);
        Assert.That((row.FailedTries, row.FailureReason), Is.EqualTo((3, (PaymentFailureReason?)PaymentFailureReason.CardExpired)));
    }

    /// <summary>Regression: one decline as charge.failed and as invoice.payment_failed carries different raw codes and counted twice</summary>
    [Test]
    public async Task TheSameDeclineWithDifferentRawCodesIsOneFailedTry()
    {
        var request = await Seed();
        await attempts.Fail(Key(), Declined(decline: "highest_risk_level"));
        await attempts.Fail(Key(), Declined(decline: "fraudulent"));

        Assert.That((await Row(request.Id)).FailedTries, Is.EqualTo(1));
    }

    [Test]
    public async Task ExpiryNeverHidesAFailureTheBuyerCanActOnAndKeepsTheState()
    {
        var failed = await Seed("cs_failed");
        await attempts.Fail(Key("cs_failed"), Declined());
        await attempts.Expire(Key("cs_failed"));
        var idle = await Seed("cs_idle");
        await attempts.Expire(Key("cs_idle"));

        Assert.That((await View("cs_failed")).State, Is.EqualTo(PaymentAttemptState.Failed));
        var expired = await View("cs_idle");
        Assert.That((expired.State, expired.Reason), Is.EqualTo((PaymentAttemptState.Expired, (PaymentFailureReason?)PaymentFailureReason.CheckoutExpired)));
        Assert.That(((await Row(failed.Id)).State, (await Row(idle.Id)).State), Is.EqualTo((Status.CREATED, Status.CREATED)),
            "an expired checkout keeps counting toward the limits too: a twice declined card gets its session expired");
    }

    [Test]
    public async Task ARetryAfterAFailureIsProcessingAgain()
    {
        var request = await Seed();
        await attempts.Fail(Key(), Declined());

        await attempts.Processing(Key());

        var row = await Row(request.Id);
        Assert.That((row.State, row.FailureReason), Is.EqualTo((Status.PROCESSING, (PaymentFailureReason?)null)));
        Assert.That((await View()).State, Is.EqualTo(PaymentAttemptState.Processing));
    }

    [Test]
    public async Task OpenStatesNeverReopenARejectedOrExpiredCheckout()
    {
        var rejected = await Seed("I-REJECTED", Status.REJECTED, provider: "paypal");
        var expired = await Seed("cs_expired");
        await attempts.Expire(Key("cs_expired"));

        await attempts.Processing(Key("I-REJECTED", "paypal"));
        await attempts.ActionRequired(Key("cs_expired"), "requires_action");

        Assert.That((await Row(rejected.Id)).State, Is.EqualTo(Status.REJECTED));
        var stillExpired = await Row(expired.Id);
        Assert.That((stillExpired.State, stillExpired.FailureReason), Is.EqualTo((Status.CREATED, (PaymentFailureReason?)PaymentFailureReason.CheckoutExpired)));
    }

    [Test]
    public async Task ARefusedCountryIsAddedToTheRequestTheCheckoutFailedWithoutReplacingAStoredCountry()
    {
        var topUp = await Seed("cs_topup", Status.FAILED);
        var subscription = await Seed("cs_sub", product: plan);
        await db.PaymentRequests.Where(r => r.Id == subscription.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Country, "DE"));

        var refused = new PaymentFailure(PaymentFailureReason.CountryNotSupported, "country_refused", null, "ch");
        await attempts.Fail(Key("cs_topup"), refused);
        await attempts.Fail(Key("cs_sub"), refused);

        var status = await View("cs_topup");
        Assert.That((status.State, status.Reason, status.Country), Is.EqualTo((PaymentAttemptState.Failed, (PaymentFailureReason?)PaymentFailureReason.CountryNotSupported, "CH")));
        Assert.That((await Row(topUp.Id)).State, Is.EqualTo(Status.FAILED));
        Assert.That((await Row(subscription.Id)).Country, Is.EqualTo("DE"), "the VAT country of a subscription checkout is never replaced");
    }

    /// <summary>Regression: a failure that read the request as open overwrote a success that committed in between</summary>
    [Test]
    public async Task AFailureThatRacesASuccessCannotOverwriteIt()
    {
        var request = await Seed();
        race.RunBeforeNextUpdate($"UPDATE PaymentRequests SET State = {(int)Status.PAID}, SessionId = 'pi_1', CheckoutSessionId = 'cs_1' WHERE Id = {request.Id}");

        await attempts.Fail(Key(), Declined());

        Assert.That(race.Ran, Is.True);
        var row = await Row(request.Id);
        Assert.That((row.State, row.FailureReason, row.ProviderCode, row.FailedTries), Is.EqualTo((Status.PAID, (PaymentFailureReason?)null, (string)null, 0)));
        Assert.That((await View("cs_1")).State, Is.EqualTo(PaymentAttemptState.Succeeded), "still found by its checkout session");
    }

    [Test]
    public async Task AGrantMarksAPaidSubscriptionCheckoutSucceededAndLateFailuresNoLongerApply()
    {
        var request = await Seed("cs_sub", Status.PAID, product: plan);
        Assert.That((await View("cs_sub")).State, Is.EqualTo(PaymentAttemptState.Processing), "paid, but the access is not granted yet");

        await attempts.Grant(request.Id);
        await attempts.FailSubscriptionCheckout(request.Id, Declined());

        var row = await Row(request.Id);
        Assert.That((row.GrantedAt != null, row.FailureReason), Is.EqualTo((true, (PaymentFailureReason?)null)));
        Assert.That((await View("cs_sub")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    // ---- requests the recording creates ----

    private static RecordedRequest Renewal(string user = "buyer") =>
        new(user, "l_premium", Amount: 9.69m, RenewalSubscriptionId: "sub_1");

    [Test]
    public async Task AFailedRenewalIsItsOwnFailedRequestThatNoCheckoutQueryCounts()
    {
        await attempts.FailRenewal(Key("in_2"), Renewal(), Declined());
        await attempts.FailRenewal(Key("in_2"), Renewal(), Declined());

        var row = await db.PaymentRequests.AsNoTracking().Include(r => r.User).Include(r => r.ProductId).SingleAsync();
        Assert.That((row.State, row.RenewalSubscriptionId, row.SessionId, row.User.ExternalId, row.ProductId.Slug, row.Amount, row.FailedTries, row.CreateOnIp),
            Is.EqualTo((Status.FAILED, "sub_1", "in_2", "buyer", "l_premium", 9.69m, 1, (System.Net.IPAddress)null)));
        var status = await View("in_2");
        Assert.That((status.Kind, status.State, status.SubscriptionId), Is.EqualTo((PaymentAttemptKind.SubscriptionRenewal, PaymentAttemptState.Failed, "sub_1")));

        await attempts.GrantRenewal(Key("in_2"));
        var paid = await Row(row.Id);
        Assert.That((paid.State, paid.GrantedAt != null), Is.EqualTo((Status.PAID, true)));
        Assert.That((await View("in_2")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    [Test]
    public async Task ARenewalOfAnUnknownBuyerIsNotRecorded()
    {
        await attempts.FailRenewal(Key("in_2"), Renewal("nobody"), Declined());

        Assert.That(await db.PaymentRequests.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task ARenewalFailureNeverTouchesARequestOfTheSameIdThatIsRefundPending()
    {
        var refund = await Seed("in_2", Status.REFUND_PENDING, product: plan);

        await attempts.FailRenewal(Key("in_2"), Renewal(), Declined());

        Assert.That(await db.PaymentRequests.CountAsync(), Is.EqualTo(1));
        Assert.That((await Row(refund.Id)).FailureReason, Is.Null);
    }

    /// <summary>Regression guard: charge.failed and invoice.payment_failed of one renewal arrive together and must not create two requests</summary>
    [Test]
    public async Task AConcurrentInsertOfTheSameRenewalIsRetriedAsAnUpdate()
    {
        var buyer = await db.Users.SingleAsync(u => u.ExternalId == "buyer");
        var now = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss");
        race.RunBeforeNextInsert($"""
            INSERT INTO PaymentRequests (Amount, ManagedPayments, Provider, SessionId, State, CreatedAt, UpdatedAt, FailedTries, RenewalSubscriptionId, FailureReason, UserId)
            VALUES (9.69, 0, 'stripe', 'in_2', {(int)Status.FAILED}, '{now}', '{now}', 1, 'sub_1', {(int)PaymentFailureReason.Declined}, {buyer.Id})
            """);

        await attempts.FailRenewal(Key("in_2"), Renewal(), Declined());

        Assert.That(race.Ran, Is.True);
        var row = await db.PaymentRequests.AsNoTracking().SingleAsync();
        Assert.That((row.State, row.FailureReason, row.FailedTries), Is.EqualTo((Status.FAILED, (PaymentFailureReason?)PaymentFailureReason.Declined, 1)));
    }

    [Test]
    public async Task TheSameIdOfAnotherProviderIsAnotherRequest()
    {
        await attempts.FailCoinGate(Key("42", "coingate"), new RecordedRequest("buyer", ProductId: coins.Id, Amount: 9.69m),
            new PaymentFailure(PaymentFailureReason.CryptoUnderpaid, "invalid"));
        await attempts.FailRenewal(Key("42", "lemonsqueezy"), Renewal(), Declined());

        Assert.That(await db.PaymentRequests.CountAsync(), Is.EqualTo(2));
    }

    [Test]
    public async Task ACoinGateOrderEndsOnceAndAPaymentWinsOverAnEarlierFailure()
    {
        var order = Key("4242", "coingate");
        var request = new RecordedRequest("buyer", ProductId: coins.Id, Amount: 9.69m);
        await attempts.FailCoinGate(order, request, new PaymentFailure(PaymentFailureReason.CryptoUnderpaid, "invalid"));
        await attempts.EndCoinGate(order, request, expired: true);
        Assert.That((await View("4242")).State, Is.EqualTo(PaymentAttemptState.Failed), "an order that already ended stays as it is");

        await attempts.PaidCoinGate(order, request);
        await attempts.FailCoinGate(order, request, new PaymentFailure(PaymentFailureReason.CryptoUnderpaid, "invalid"));

        var row = await db.PaymentRequests.AsNoTracking().SingleAsync();
        Assert.That((row.State, row.GrantedAt != null), Is.EqualTo((Status.PAID, true)));
        Assert.That((await View("4242")).State, Is.EqualTo(PaymentAttemptState.Succeeded));
    }

    /// <summary>Regression: the currency was cut to three characters, so a CoinGate order priced in "USDT" was stored as "USD"</summary>
    [TestCase("USDT", null, "EUR")]
    [TestCase("usd", "USD", "USD")]
    [TestCase("", null, "EUR")]
    public async Task OnlyAThreeLetterCurrencyIsStoredOtherwiseTheProductsIsShown(string charged, string stored, string shown)
    {
        await attempts.FailCoinGate(Key("4242", "coingate"), new RecordedRequest("buyer", ProductId: coins.Id, Amount: 10m, Currency: charged),
            new PaymentFailure(PaymentFailureReason.CryptoUnderpaid));

        Assert.That((await db.PaymentRequests.AsNoTracking().SingleAsync()).Currency, Is.EqualTo(stored));
        Assert.That((await View("4242")).Currency, Is.EqualTo(shown));
    }

    /// <summary>Regression: a failed best-effort insert stayed tracked in the caller's context, so the caller's next save failed too</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AFailingRecordingDoesNotBreakTheCallersNextSave(bool ownContext)
    {
        var service = ownContext
            ? new PaymentAttemptService(new DbContextOptionsBuilder<PaymentContext>().UseSqlite(connection).Options, NullLogger<PaymentAttemptService>.Instance)
            : attempts;
        await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER refuse BEFORE INSERT ON PaymentRequests BEGIN SELECT RAISE(ABORT, 'permission denied'); END");

        Assert.CatchAsync<DbUpdateException>(() => service.FailRenewal(Key("in_2"), Renewal(), Declined()));

        db.Users.Add(new User { ExternalId = "caller" });
        Assert.DoesNotThrowAsync(() => db.SaveChangesAsync());
    }

    [Test]
    public void WebhookLookupsByTheProviderIdAreIndexedAndTheRecordedRequestsAreUnique()
    {
        var indexes = db.Model.FindEntityType(typeof(PaymentRequest)).GetIndexes().ToList();

        Assert.That(indexes.Where(i => !i.IsUnique).Select(Columns), Does.Contain("SessionId,Provider"));
        var own = indexes.Single(i => i.GetDatabaseName() == PaymentContext.OwnRowsUniqueIndex);
        Assert.That((Columns(own), own.IsUnique, own.GetFilter()), Is.EqualTo(("SessionId,Provider", true, PaymentContext.OwnRowsFilter)));
    }

    private static string Columns(Microsoft.EntityFrameworkCore.Metadata.IReadOnlyIndex index) => string.Join(",", index.Properties.Select(p => p.Name));

    // ---- reading ----

    [Test]
    public async Task TheListExcludesStartedCheckoutsClampsTheLimitAndShowsNewestFirst()
    {
        await Seed("cs_old", age: TimeSpan.FromDays(3));
        await attempts.Fail(Key("cs_old"), Declined());
        await db.PaymentRequests.Where(r => r.SessionId == "cs_old").ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAt, DateTime.UtcNow.AddDays(-3)));
        await Seed("cs_new", age: TimeSpan.FromHours(1));
        await attempts.Fail(Key("cs_new"), Declined());
        await Seed("cs_started", age: TimeSpan.FromMinutes(5));
        await Seed("pi_mid", Status.PAID, TimeSpan.FromDays(1));
        await Seed("cs_other_user", Status.FAILED, TimeSpan.FromHours(1), user: "someone");
        await Seed("cs_ancient", Status.FAILED, TimeSpan.FromDays(31));

        var listed = await attempts.Recent("buyer", 10);

        Assert.That(listed.Select(a => a.Reference), Is.EqualTo(new[] { "cs_new", "pi_mid", "cs_old" }));
        Assert.That((await attempts.Recent("buyer", 0)).Count, Is.EqualTo(1), "a limit below 1 is raised to 1");
        for (var i = 0; i < 25; i++)
            await Seed("cs_many" + i, Status.FAILED, TimeSpan.FromMinutes(i + 2));
        Assert.That((await attempts.Recent("buyer", 500)).Count, Is.EqualTo(PaymentAttemptService.MaxListed));
        Assert.That(await attempts.Recent("nobody", 10), Is.Empty);
    }

    [Test]
    public async Task RequestsThatAreNoAttemptOfTheBuyerAreNeitherListedNorFound()
    {
        await Seed(null, Status.FAILED); // the provider failed to open the checkout
        var extension = await Seed("I-EXT", Status.FAILED, provider: "paypal", product: plan);
        await db.PaymentRequests.Where(r => r.Id == extension.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.ExtendsSubscriptionId, "I-OLD"));

        Assert.That(await attempts.Recent("buyer", 10), Is.Empty);
        Assert.That(await View("I-EXT"), Is.Null, "a PayPal extension is no checkout");
    }

    /// <summary>One-time checkouts of earlier releases kept no update time: the creation orders and dates them</summary>
    [Test]
    public async Task ARequestWithoutUpdateTimeIsListedByItsCreation()
    {
        var request = await Seed("pi_legacy", Status.PAID, TimeSpan.FromHours(2));
        await db.PaymentRequests.Where(r => r.Id == request.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAt, DateTime.MinValue));

        var listed = await attempts.Recent("buyer", 10);

        Assert.That(listed.Select(a => a.Reference), Is.EqualTo(new[] { "pi_legacy" }));
        Assert.That(listed[0].UpdatedAt, Is.EqualTo(listed[0].CreatedAt));
    }

    [Test]
    public async Task AStartedCheckoutOlderThanADayIsListedAndReportedAsExpired()
    {
        await Seed("cs_abandoned", age: TimeSpan.FromHours(25));

        var listed = await attempts.Recent("buyer", 10);

        Assert.That(listed, Has.Count.EqualTo(1));
        Assert.That((listed[0].State, listed[0].Reason), Is.EqualTo((PaymentAttemptState.Expired, (PaymentFailureReason?)PaymentFailureReason.CheckoutExpired)));
        Assert.That((await View("cs_abandoned")).State, Is.EqualTo(PaymentAttemptState.Expired));
    }

    [Test]
    public async Task ASingleAttemptIsFoundWhileStartedButNeverForAnotherUser()
    {
        await Seed("cs_open", age: TimeSpan.FromMinutes(2));

        Assert.That((await View("cs_open")).State, Is.EqualTo(PaymentAttemptState.Started));
        Assert.That(await View("cs_open", "someone"), Is.Null);
        Assert.That(await View("cs_open", "nobody"), Is.Null);
        Assert.That(await View("cs_missing"), Is.Null);
    }

    [Test]
    public async Task TheStatusNeverCarriesRawProviderCodes()
    {
        await Seed("cs_declined");
        await attempts.Fail(Key("cs_declined"), Declined());

        var json = JsonConvert.SerializeObject(await attempts.Recent("buyer", 10));

        Assert.That(json, Does.Not.Contain("card_declined").And.Not.Contain("generic_decline"));
        var names = typeof(PaymentAttemptStatus).GetProperties().Select(p => p.Name);
        Assert.That(names, Has.None.Contain("ProviderCode").And.None.Contain("DeclineCode"));
    }

    // ---- endpoints ----

    private TopUpController Endpoints() => new(NullLogger<TopUpController>.Instance, db, null, null, new ConfigurationBuilder().Build(),
        null, null, null, null, null, null, attempts: attempts);

    [Test]
    public async Task EndpointReportsAnotherUsersReferenceAsNotFound()
    {
        await Seed("cs_1");
        await attempts.Fail(Key(), Declined());
        var controller = Endpoints();

        Assert.That((await controller.GetPaymentAttempt("someone", "cs_1")).Result, Is.TypeOf<NotFoundResult>());
        var own = (await controller.GetPaymentAttempt("buyer", "cs_1")).Result as OkObjectResult;
        Assert.That(((PaymentAttemptStatus)own.Value).Reason, Is.EqualTo(PaymentFailureReason.Declined));
    }

    [Test]
    public async Task EndpointListsTheUsersAttempts()
    {
        await Seed("cs_1");
        await attempts.Fail(Key(), Declined());
        await Seed("cs_2");

        var result = (await Endpoints().GetPaymentAttempts("buyer")).Result as OkObjectResult;

        Assert.That(((List<PaymentAttemptStatus>)result.Value).Select(a => a.Reference), Is.EqualTo(new[] { "cs_1" }));
    }

    [TestCase("https://shop.test/ok", "https://shop.test/ok?session_id={CHECKOUT_SESSION_ID}")]
    [TestCase("https://shop.test/ok?a=1", "https://shop.test/ok?a=1&session_id={CHECKOUT_SESSION_ID}")]
    [TestCase("https://shop.test/ok#done", "https://shop.test/ok?session_id={CHECKOUT_SESSION_ID}#done")]
    [TestCase("https://shop.test/ok?a=1#done", "https://shop.test/ok?a=1&session_id={CHECKOUT_SESSION_ID}#done")]
    [TestCase("https://shop.test/ok?", "https://shop.test/ok?session_id={CHECKOUT_SESSION_ID}")]
    [TestCase("https://shop.test/ok?session_id={CHECKOUT_SESSION_ID}", "https://shop.test/ok?session_id={CHECKOUT_SESSION_ID}")]
    [TestCase("https://shop.test/ok?x=1&session_id=fixed", "https://shop.test/ok?x=1&session_id=fixed")]
    [TestCase(null, null)]
    public void TheSuccessUrlGetsTheSessionIdOnce(string url, string expected) =>
        Assert.That(StripeSuccessUrl.WithSessionId(url), Is.EqualTo(expected));

    /// <summary>Runs a statement right before the next UPDATE or INSERT, as a concurrent webhook would</summary>
    private sealed class BeforeNextCommand(SqliteConnection connection) : DbCommandInterceptor
    {
        private string sql;
        private string trigger;
        public bool Ran { get; private set; }

        public void RunBeforeNextUpdate(string statement) => (sql, trigger) = (statement, "UPDATE");
        public void RunBeforeNextInsert(string statement) => (sql, trigger) = (statement, "INSERT");

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await RunIfDue(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await RunIfDue(command, cancellationToken);
            return result;
        }

        private async Task RunIfDue(DbCommand command, CancellationToken cancellationToken)
        {
            if (sql == null || !command.CommandText.TrimStart().StartsWith(trigger, StringComparison.OrdinalIgnoreCase))
                return;
            var statement = sql;
            sql = null;
            Ran = true;
            await using var concurrent = connection.CreateCommand();
            concurrent.CommandText = statement;
            await concurrent.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
