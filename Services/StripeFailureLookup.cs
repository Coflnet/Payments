using System;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Services.Subscriptions;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Checkout;

namespace Coflnet.Payments.Services;

/// <summary>The error Stripe reports for a failed payment (the issuer's decline code is separate from the error code)</summary>
public record StripePaymentError(string Code, string DeclineCode);

/// <summary>Stripe operations for failed payments. Lookups return null when no details are available.</summary>
public interface IStripeFailureLookup
{
    /// <summary>The checkout session a payment intent belongs to, null for payment intents of invoices</summary>
    Task<string> SessionIdOfPaymentIntent(string paymentIntentId);
    /// <summary>Expire the checkout after another decline of an already failed request.</summary>
    Task ExpireSession(string sessionId);
    /// <summary>The last payment error of a payment intent, null when it has none</summary>
    Task<StripePaymentError> LastPaymentError(string paymentIntentId);
    /// <summary>The last error of an unpaid invoice payment.</summary>
    Task<StripePaymentError> GetInvoicePaymentError(string invoiceId);
    /// <summary>The invoice associated with a failed payment intent.</summary>
    Task<StripeInvoiceInfo> FindInvoiceByPaymentIntent(string paymentIntentId);
}

/// <summary>Limit failure lookups across webhook requests without delaying checkout or refund calls.</summary>
internal sealed class StripeFailureLookup(ILogger logger, IStripeClient client = null) : IStripeFailureLookup
{
    internal const int MaxConcurrent = 4;
    private static readonly SemaphoreSlim Slots = new(MaxConcurrent, MaxConcurrent);
    private static readonly Lazy<StripeClient> Shared = new(() => CreateClient(StripeConfiguration.ApiKey, new HttpClient()));

    internal static StripeClient CreateClient(string apiKey, HttpClient http)
    {
        http.Timeout = TimeSpan.FromSeconds(5);
        return new StripeClient(apiKey, httpClient: new SystemNetHttpClient(http, maxNetworkRetries: 0));
    }

    private async Task<T> TryLookup<T>(Func<IStripeClient, Task<T>> lookup, [CallerMemberName] string operation = null) where T : class
    {
        if (!Slots.Wait(0))
        {
            logger.LogInformation("Skipping Stripe {Operation} because all failure lookup slots are busy", operation);
            return null;
        }
        try
        {
            return await lookup(client ?? Shared.Value);
        }
        catch (Exception e) when (e is StripeException or HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(e, "Stripe failure details unavailable");
            return null;
        }
        finally
        {
            Slots.Release();
        }
    }

    public Task<string> SessionIdOfPaymentIntent(string paymentIntentId) => TryLookup(async stripe =>
    {
        var sessions = await new SessionService(stripe).ListAsync(new SessionListOptions { PaymentIntent = paymentIntentId, Limit = 1 });
        return sessions.Data.FirstOrDefault()?.Id;
    });

    public Task ExpireSession(string sessionId) => TryLookup(stripe => new SessionService(stripe).ExpireAsync(sessionId));

    public Task<StripeInvoiceInfo> FindInvoiceByPaymentIntent(string paymentIntentId) =>
        TryLookup(stripe => StripeSubscriptionGateway.FindInvoiceByPaymentIntent(paymentIntentId, stripe));

    public Task<StripePaymentError> GetInvoicePaymentError(string invoiceId) => TryLookup(async stripe =>
    {
        var payments = await new InvoicePaymentService(stripe).ListAsync(new InvoicePaymentListOptions { Invoice = invoiceId });
        var intent = payments.Data.FirstOrDefault(p => p.Status != "paid")?.Payment?.PaymentIntentId;
        return intent == null ? null : await LastError(stripe, intent);
    });

    public Task<StripePaymentError> LastPaymentError(string paymentIntentId) => TryLookup(stripe => LastError(stripe, paymentIntentId));

    private static async Task<StripePaymentError> LastError(IStripeClient stripe, string paymentIntentId)
    {
        var error = (await new PaymentIntentService(stripe).GetAsync(paymentIntentId)).LastPaymentError;
        return error == null ? null : new StripePaymentError(error.Code, error.DeclineCode);
    }
}
