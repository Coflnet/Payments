using System;

namespace Coflnet.Payments.Services;

/// <summary>
/// Adds Stripe's <c>{CHECKOUT_SESSION_ID}</c> placeholder to the success url of a checkout, so the page the buyer returns to can ask
/// for the <see cref="Models.PaymentAttemptStatus"/> of exactly that checkout.
/// </summary>
public static class StripeSuccessUrl
{
    /// <summary>Value Stripe replaces with the checkout session ID on redirect.</summary>
    public const string Placeholder = "{CHECKOUT_SESSION_ID}";

    /// <summary>The url with <c>session_id={CHECKOUT_SESSION_ID}</c> in its query (before a fragment); unchanged when it has one or is empty</summary>
    public static string WithSessionId(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || HasSessionId(url))
            return url;
        var fragmentAt = url.IndexOf('#');
        var path = fragmentAt < 0 ? url : url[..fragmentAt];
        var fragment = fragmentAt < 0 ? "" : url[fragmentAt..];
        var separator = !path.Contains('?') ? "?" : path.EndsWith('?') || path.EndsWith('&') ? "" : "&";
        return $"{path}{separator}session_id={Placeholder}{fragment}";
    }

    private static bool HasSessionId(string url) =>
        url.Contains(Placeholder, StringComparison.Ordinal)
        || url.Contains("?session_id=", StringComparison.OrdinalIgnoreCase)
        || url.Contains("&session_id=", StringComparison.OrdinalIgnoreCase);
}
