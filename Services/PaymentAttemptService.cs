using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Status = Coflnet.Payments.Models.PaymentRequest.Status;

namespace Coflnet.Payments.Services;

/// <summary>
/// A payment request by the provider's id in <see cref="PaymentRequest.SessionId"/>: a checkout, a failed renewal or a CoinGate order
/// </summary>
public record AttemptKey(string Provider, string Reference);

/// <summary>Why a payment failed: the reason the buyer may be told, the provider's codes for support and the refused country</summary>
public record PaymentFailure(PaymentFailureReason Reason, string Code = null, string DeclineCode = null, string Country = null);

/// <summary>
/// What a request the failure recording creates itself (a failed renewal, a CoinGate order) holds besides its key;
/// <paramref name="Currency"/> is the currency the provider charged <paramref name="Amount"/> in
/// </summary>
public record RecordedRequest(string UserId, string ProductSlug = null, int? ProductId = null, decimal? Amount = null,
    string RenewalSubscriptionId = null, string Currency = null, DateTime? OccurredAt = null);

/// <summary>The checkout request of a subscription and whether its access was granted</summary>
public record SubscriptionCheckout(int Id, string UserId, string ProductSlug, bool Granted);

/// <summary>
/// Records on the <see cref="PaymentRequest"/> of a payment why it failed, and reads the requests back for the buyer
/// (<see cref="PaymentAttemptView"/>). A checkout's request is only ever changed by targeted updates of its failure columns (and of the
/// open states PROCESSING/WAITING), guarded so they never touch a paid, granted or refunded request; a concurrent change of
/// <see cref="PaymentRequest.State"/> is therefore never overwritten. A decline the buyer can retry leaves the State as it is, so the
/// anti-fraud limits keep counting the request. Failed renewals and CoinGate orders have no checkout request: they get their own,
/// created as FAILED/EXPIRED/CANCELED/PAID, which no checkout limit or reuse ever counts.
/// </summary>
public class PaymentAttemptService
{
    /// <summary>The same failure again this soon is a redelivered webhook or a second event of one failure, not another try</summary>
    private static readonly TimeSpan SameFailureWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ListedFor = TimeSpan.FromDays(30);
    /// <summary>Maximum number of recent attempts returned for one buyer.</summary>
    public const int MaxListed = 20;
    /// <summary>Provider slug for orders recorded by the CoinGate callback.</summary>
    public const string CoinGate = "coingate";

    private const int MaxTries = 3;
    private const int CodeLength = 64;
    private const int ReferenceLength = 75;
    private const int CurrencyLength = 3;

    private readonly PaymentContext shared;
    private readonly DbContextOptions<PaymentContext> options;
    private readonly ILogger<PaymentAttemptService> logger;

    /// <summary>Uses the caller's context (tests and fallbacks); a failed insert is detached so the caller's next save is not poisoned</summary>
    public PaymentAttemptService(PaymentContext db, ILogger<PaymentAttemptService> logger)
    {
        shared = db;
        this.logger = logger;
    }

    /// <summary>
    /// Every operation gets its own context, so a failing write can not leave tracked entities that the next save of the caller's context
    /// re-flushes, and it never saves the caller's pending changes or joins its transaction (the PayPal crediting runs in a serializable one).
    /// </summary>
    public PaymentAttemptService(DbContextOptions<PaymentContext> options, ILogger<PaymentAttemptService> logger)
    {
        this.options = options;
        this.logger = logger;
    }

    /// <summary>A context for one operation; only disposes what it created</summary>
    private sealed class Lease(PaymentContext db, bool owned) : IAsyncDisposable
    {
        public PaymentContext Db { get; } = db;
        public ValueTask DisposeAsync() => owned ? Db.DisposeAsync() : ValueTask.CompletedTask;
    }

    private Lease Borrow() => shared != null ? new Lease(shared, false) : new Lease(new PaymentContext(options), true);

    private async Task Update(Func<PaymentContext, Task<int>> update)
    {
        await using var lease = Borrow();
        await update(lease.Db);
    }

    // ---- checkouts: the request exists already ----

    /// <summary>A failure the buyer may retry in the same checkout: fills the failure columns, the State stays</summary>
    public Task Fail(AttemptKey checkout, PaymentFailure failure) =>
        Update(db => ApplyFailure(Checkout(db, checkout).Where(CanFail(false)), failure));

    /// <summary>
    /// A failed payment of a subscription checkout whose access was not granted yet. Such a checkout may already be PAID (the checkout
    /// completed, PayPal activated the subscription) while its first payment fails.
    /// </summary>
    public Task FailSubscriptionCheckout(int requestId, PaymentFailure failure) =>
        Update(db => ApplyFailure(db.PaymentRequests.Where(r => r.Id == requestId && r.RenewalSubscriptionId == null).Where(CanFail(true)), failure));

    /// <summary>Not paid in time. A failure that is already recorded stays, it tells the buyer more; the State stays.</summary>
    public Task Expire(AttemptKey checkout) => Update(db => Checkout(db, checkout).Where(IsOpen)
        .Where(r => r.GrantedAt == null && r.FailureReason == null)
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.FailureReason, PaymentFailureReason.CheckoutExpired)
            .SetProperty(r => r.UpdatedAt, DateTime.UtcNow)));

    /// <summary>The provider is processing the payment (also a retry after a failure); PROCESSING counts like CREATED everywhere</summary>
    public Task Processing(AttemptKey checkout) => MoveOpen(checkout, Status.PROCESSING, null);

    /// <summary>The buyer has to confirm the payment (WAITING counts like CREATED everywhere)</summary>
    public Task ActionRequired(AttemptKey checkout, string providerCode) => MoveOpen(checkout, Status.WAITING, providerCode);

    /// <summary>The coins or the access of the checkout exist (e.g. a top-up that was credited before its request could be marked paid)</summary>
    public Task Grant(AttemptKey checkout) => Update(db => GrantCheckout(Checkout(db, checkout)));

    /// <summary>The access of a subscription checkout was granted (its first payment or its trial)</summary>
    public Task Grant(int requestId) =>
        Update(db => GrantCheckout(db.PaymentRequests.Where(r => r.Id == requestId && r.RenewalSubscriptionId == null)));

    /// <summary>
    /// The checkout request of a subscription, by its id (Stripe subscriptions carry it in their metadata) or else by the provider's
    /// id of the checkout (Stripe session, PayPal subscription). PayPal extensions are no checkout. Null when there is none.
    /// </summary>
    public async Task<SubscriptionCheckout> FindCheckout(string provider, int? requestId, string reference)
    {
        if (requestId == null && reference == null)
            return null;
        await using var lease = Borrow();
        var checkouts = lease.Db.PaymentRequests.AsNoTracking()
            .Where(r => r.Provider == provider && r.RenewalSubscriptionId == null && r.ExtendsSubscriptionId == null);
        checkouts = requestId != null ? checkouts.Where(r => r.Id == requestId) : checkouts.Where(r => r.SessionId == reference);
        return await checkouts.OrderByDescending(r => r.Id)
            .Select(r => new SubscriptionCheckout(r.Id, r.User.ExternalId, r.ProductId.Slug, r.GrantedAt != null))
            .FirstOrDefaultAsync();
    }

    // ---- requests the recording creates: failed renewals and CoinGate orders ----

    /// <summary>A renewal charge failed: one FAILED request per provider invoice (or PayPal failure time), each failure counted once</summary>
    public Task FailRenewal(AttemptKey renewal, RecordedRequest request, PaymentFailure failure) => UpsertOwn(renewal,
        rows => ApplyFailure(rows.Where(r => r.RenewalSubscriptionId != null && r.State == Status.FAILED && r.GrantedAt == null), failure),
        db => New(db, renewal, request, Status.FAILED, failure));

    /// <summary>A failed renewal invoice was paid after all (Stripe, Lemon Squeezy); never creates a request</summary>
    public Task GrantRenewal(AttemptKey renewal) =>
        Update(db => GrantFailedRenewals(ByKey(db, renewal).Where(r => r.RenewalSubscriptionId != null)));

    /// <summary>Marks an existing renewal attempt fully refunded without creating a request.</summary>
    internal Task RefundRenewal(AttemptKey renewal) => Update(db => ByKey(db, renewal)
        .Where(r => r.RenewalSubscriptionId != null && (r.State == Status.FAILED || r.State == Status.PAID))
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, Status.REFUNDED).SetProperty(r => r.UpdatedAt, DateTime.UtcNow)));

    /// <summary>
    /// A renewal of the subscription was paid (PayPal names no invoice, it records one failed renewal per failure time): every open
    /// failure between the previous and current paid sales belongs to the cycle paid now.
    /// </summary>
    public async Task GrantOpenRenewals(string provider, string subscriptionId, int userId, string paymentId, DateTime paidAt)
    {
        await using var lease = Borrow();
        var since = await CurrentCycleStart(lease.Db, provider, subscriptionId, userId, paymentId, paidAt);
        var open = OpenRenewals(lease.Db, provider, subscriptionId, userId).Where(r => r.CreatedAt <= paidAt);
        await GrantFailedRenewals(since == null ? open : open.Where(r => r.CreatedAt > since), paidAt);
    }

    /// <summary>When the unpaid cycle began: the last recorded sale or grant before this sale.</summary>
    private static async Task<DateTime?> CurrentCycleStart(PaymentContext db, string provider, string subscriptionId, int userId,
        string paymentId, DateTime paidAt)
    {
        var lastSale = await db.PaymentRecords
            .Where(p => p.Provider == provider && p.IsSubscriptionPayment && p.ExternalTransactionId == subscriptionId
                && p.ExternalOrderId != paymentId && p.PaidAt < paidAt)
            .MaxAsync(p => (DateTime?)p.PaidAt);
        var lastGrant = await db.PaymentRequests
            .Where(r => r.Provider == provider && r.RenewalSubscriptionId == subscriptionId
                && EF.Property<int?>(r, "UserId") == userId && r.GrantedAt < paidAt)
            .MaxAsync(r => r.GrantedAt);
        return lastGrant == null || lastSale > lastGrant ? lastSale : lastGrant;
    }

    private static IQueryable<PaymentRequest> OpenRenewals(PaymentContext db, string provider, string subscriptionId, int userId) =>
        db.PaymentRequests.Where(r => r.Provider == provider && r.RenewalSubscriptionId == subscriptionId
            && EF.Property<int?>(r, "UserId") == userId && r.State == Status.FAILED && r.GrantedAt == null);

    /// <summary>A CoinGate order was invalid (underpaid): fails the order's request unless it was paid</summary>
    public Task FailCoinGate(AttemptKey order, RecordedRequest request, PaymentFailure failure) => UpsertOwn(order,
        rows => ApplyFailure(rows.Where(r => r.State != Status.PAID && r.State != Status.REFUND_PENDING && r.GrantedAt == null),
            failure, Status.FAILED),
        db => New(db, order, request, Status.FAILED, failure));

    /// <summary>A CoinGate order expired or was canceled; an order that already ended stays as it is</summary>
    public Task EndCoinGate(AttemptKey order, RecordedRequest request, bool expired) => UpsertOwn(order, _ => Task.FromResult(0),
        db => New(db, order, request, expired ? Status.EXPIRED : Status.CANCELED,
            expired ? new PaymentFailure(PaymentFailureReason.CheckoutExpired) : null));

    /// <summary>The coins of a CoinGate order were credited</summary>
    public Task PaidCoinGate(AttemptKey order, RecordedRequest request) => UpsertOwn(order,
        rows => rows.Where(r => r.State != Status.PAID && r.State != Status.REFUND_PENDING)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, Status.PAID).SetProperty(r => r.GrantedAt, DateTime.UtcNow)
                .SetProperty(r => r.UpdatedAt, DateTime.UtcNow)),
        db => New(db, order, request, Status.PAID, null, granted: true));

    // ---- reading ----

    /// <summary>The buyer's attempts of the last 30 days, newest first; started ones are left out unless abandoned (then expired)</summary>
    public async Task<List<PaymentAttemptStatus>> Recent(string userId, int limit)
    {
        var now = DateTime.UtcNow;
        var since = now - ListedFor;
        var abandoned = now - PaymentAttemptView.AbandonedAfter;
        await using var lease = Borrow();
        var user = await UserKey(lease.Db, userId);
        if (user == null)
            return [];
        var rows = await Attempts(lease.Db, user.Value)
            .Where(r => r.UpdatedAt > since || r.CreatedAt > since)
            .Where(r => (r.State != Status.CREATED && r.State != Status.CONFIRMED)
                || r.FailureReason != null || r.GrantedAt != null || r.CreatedAt < abandoned)
            .OrderByDescending(r => r.UpdatedAt > r.CreatedAt ? r.UpdatedAt : r.CreatedAt).ThenByDescending(r => r.Id)
            .Take(Math.Clamp(limit, 1, MaxListed))
            .ToListAsync();
        return rows.Select(r => PaymentAttemptView.ToStatus(r, now)).ToList();
    }

    /// <summary>One attempt of this buyer (never another user's) by the provider's id of its checkout, also while it is still started</summary>
    public async Task<PaymentAttemptStatus> Get(string userId, string reference)
    {
        await using var lease = Borrow();
        var user = await UserKey(lease.Db, userId);
        if (user == null)
            return null;
        var request = await Attempts(lease.Db, user.Value)
            .Where(r => r.SessionId == reference || r.CheckoutSessionId == reference)
            .OrderByDescending(r => r.Id)
            .FirstOrDefaultAsync();
        return request == null ? null : PaymentAttemptView.ToStatus(request, DateTime.UtcNow);
    }

    private static Task<int?> UserKey(PaymentContext db, string userId) =>
        db.Users.Where(u => u.ExternalId == userId).Select(u => (int?)u.Id).FirstOrDefaultAsync();

    /// <summary>The user's requests that are payment attempts: an opened checkout (a session exists), a failed renewal or a CoinGate order</summary>
    private static IQueryable<PaymentRequest> Attempts(PaymentContext db, int userId) => db.PaymentRequests.AsNoTracking()
        .Include(r => r.ProductId)
        .Where(r => EF.Property<int?>(r, "UserId") == userId && r.SessionId != null && r.ExtendsSubscriptionId == null);

    // ---- updates ----

    /// <summary>Still open: neither paid nor ended (REJECTED sorts below PAID but is final)</summary>
    private static readonly Expression<Func<PaymentRequest, bool>> IsOpen = r => r.State < Status.PAID && r.State != Status.REJECTED;

    /// <summary>
    /// Where a failure may be recorded: not granted, and open or already failed (the State of a request the checkout code failed stays
    /// FAILED and gets its reason). <paramref name="paidUngranted"/>: also a subscription checkout that is PAID but not granted.
    /// </summary>
    private static Expression<Func<PaymentRequest, bool>> CanFail(bool paidUngranted) => r => r.GrantedAt == null
        && ((r.State < Status.PAID && r.State != Status.REJECTED) || r.State == Status.FAILED || (paidUngranted && r.State == Status.PAID));

    /// <summary>The checkout request with this provider id (never a failed renewal, a CoinGate order or a PayPal extension)</summary>
    private static IQueryable<PaymentRequest> Checkout(PaymentContext db, AttemptKey key) => ByKey(db, key)
        .Where(r => r.RenewalSubscriptionId == null && r.ExtendsSubscriptionId == null);

    private static IQueryable<PaymentRequest> ByKey(PaymentContext db, AttemptKey key)
    {
        var reference = Cut(key.Reference, ReferenceLength);
        return db.PaymentRequests.Where(r => r.Provider == key.Provider && r.SessionId == reference);
    }

    /// <summary>
    /// Records the failure on the matching requests in one statement. The same reason again within <see cref="SameFailureWindow"/> is
    /// not another try (one decline arrives as several events whose raw codes differ). A stored country is kept, never overwritten.
    /// </summary>
    private static Task<int> ApplyFailure(IQueryable<PaymentRequest> rows, PaymentFailure failure, Status? state = null)
    {
        var now = DateTime.UtcNow;
        var repeatedSince = now - SameFailureWindow;
        var reason = (PaymentFailureReason?)failure.Reason;
        var code = Cut(failure.Code, CodeLength);
        var declineCode = Cut(failure.DeclineCode, CodeLength);
        // A webhook without details can establish a failure but adds no evidence about an existing reason.
        if (reason == PaymentFailureReason.Unknown && code == null && declineCode == null)
            rows = rows.Where(r => r.FailureReason == null || r.FailureReason == PaymentFailureReason.Unknown);
        var country = failure.Country?.ToUpperInvariant();
        return rows.ExecuteUpdateAsync(s =>
        {
            s.SetProperty(r => r.FailedTries,
                    r => r.FailureReason == reason && r.UpdatedAt > repeatedSince ? r.FailedTries : r.FailedTries + 1)
                .SetProperty(r => r.FailureReason, reason)
                .SetProperty(r => r.ProviderCode, code)
                .SetProperty(r => r.ProviderDeclineCode, declineCode)
                .SetProperty(r => r.Country, r => r.Country ?? country)
                .SetProperty(r => r.UpdatedAt, now);
            if (state != null)
                s.SetProperty(r => r.State, state.Value);
        });
    }

    /// <summary>Moves an open request (not expired) to another open state and clears a failure the buyer retried after</summary>
    private Task MoveOpen(AttemptKey checkout, Status to, string providerCode) => Update(db => Checkout(db, checkout).Where(IsOpen)
        .Where(r => r.GrantedAt == null && r.FailureReason != PaymentFailureReason.CheckoutExpired)
        .ExecuteUpdateAsync(s =>
        {
            s.SetProperty(r => r.State, to).SetProperty(r => r.FailureReason, (PaymentFailureReason?)null)
                .SetProperty(r => r.UpdatedAt, DateTime.UtcNow);
            if (providerCode != null)
                s.SetProperty(r => r.ProviderCode, Cut(providerCode, CodeLength));
        }));

    /// <summary>Marks a checkout granted; a request marked for a manual refund keeps its UpdatedAt (the revenue export filters by it)</summary>
    private static Task<int> GrantCheckout(IQueryable<PaymentRequest> rows) => rows
        .Where(r => r.GrantedAt == null && r.State != Status.REFUND_PENDING)
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.GrantedAt, DateTime.UtcNow).SetProperty(r => r.UpdatedAt, DateTime.UtcNow));

    private static Task<int> GrantFailedRenewals(IQueryable<PaymentRequest> rows, DateTime? paidAt = null) => rows
        .Where(r => r.State == Status.FAILED && r.GrantedAt == null)
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, Status.PAID).SetProperty(r => r.GrantedAt, paidAt ?? DateTime.UtcNow)
            .SetProperty(r => r.UpdatedAt, DateTime.UtcNow));

    /// <summary>
    /// Applies the change to the request with this key, or creates it when there is none at all. A concurrent insert of the same request
    /// (the unique <see cref="PaymentContext.OwnRowsUniqueIndex"/>) is retried as an update of the row that won.
    /// </summary>
    private async Task UpsertOwn(AttemptKey key, Func<IQueryable<PaymentRequest>, Task<int>> update,
        Func<PaymentContext, Task<PaymentRequest>> create)
    {
        for (var tries = 0; tries < MaxTries; tries++)
        {
            await using var lease = Borrow();
            var db = lease.Db;
            var rows = ByKey(db, key);
            if (await update(rows) > 0 || await rows.AnyAsync())
                return;
            var request = await create(db);
            if (request == null)
                return;
            if (await TryInsert(db, request, retry: tries < MaxTries - 1))
                return;
        }
    }

    /// <summary>False when a concurrent webhook inserted the same request first; the failed insert is detached either way</summary>
    private async Task<bool> TryInsert(PaymentContext db, PaymentRequest request, bool retry)
    {
        db.PaymentRequests.Add(request);
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException e) when (retry && DbErrors.IsUniqueViolation(e))
        {
            logger?.LogInformation("Payment request {Provider} {Reference} was recorded concurrently, retrying", request.Provider, request.SessionId);
            db.Entry(request).State = EntityState.Detached;
            return false;
        }
        catch
        {
            db.Entry(request).State = EntityState.Detached;
            throw;
        }
    }

    /// <summary>A new request of the buyer; null when the buyer is unknown (nobody to tell)</summary>
    private static async Task<PaymentRequest> New(PaymentContext db, AttemptKey key, RecordedRequest request, Status state,
        PaymentFailure failure, bool granted = false)
    {
        var user = request.UserId == null ? null : await db.Users.FirstOrDefaultAsync(u => u.ExternalId == request.UserId);
        if (user == null)
            return null;
        var now = DateTime.UtcNow;
        return new PaymentRequest
        {
            User = user,
            ProductId = await ProductOf(db, request),
            Provider = key.Provider,
            SessionId = Cut(key.Reference, ReferenceLength),
            Amount = request.Amount ?? 0,
            Currency = IsoCurrency(request.Currency),
            State = state,
            CreatedAt = request.OccurredAt ?? now,
            UpdatedAt = now,
            RenewalSubscriptionId = Cut(request.RenewalSubscriptionId, CodeLength),
            FailureReason = failure?.Reason,
            ProviderCode = Cut(failure?.Code, CodeLength),
            ProviderDeclineCode = Cut(failure?.DeclineCode, CodeLength),
            Country = failure?.Country?.ToUpperInvariant(),
            FailedTries = failure == null || failure.Reason == PaymentFailureReason.CheckoutExpired ? 0 : 1,
            GrantedAt = granted ? now : null
        };
    }

    private static async Task<TopUpProduct> ProductOf(PaymentContext db, RecordedRequest request)
    {
        if (request.ProductId is int id)
            return await db.TopUpProducts.FirstOrDefaultAsync(p => p.Id == id);
        if (string.IsNullOrEmpty(request.ProductSlug))
            return null;
        return await db.TopUpProducts.OrderBy(p => p.Id).FirstOrDefaultAsync(p => p.Slug == request.ProductSlug);
    }

    /// <summary>An ISO 4217 code, or null: cutting "USDT" to "USD" would name another currency (the view falls back to the product's)</summary>
    internal static string IsoCurrency(string currency) => currency is { Length: CurrencyLength } ? currency.ToUpperInvariant() : null;

    private static string Cut(string value, int length) => value is { } v && v.Length > length ? v[..length] : value;
}
