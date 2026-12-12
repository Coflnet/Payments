using System;
using System.Collections.Generic;
using Coflnet.Payments.Models;

namespace Coflnet.Payments.Services;

/// <summary>
/// Maps the codes of a payment provider to the <see cref="PaymentFailureReason"/> a buyer can be told. Matching is case-insensitive
/// and anything unknown is <see cref="PaymentFailureReason.Unknown"/>. Suspected fraud (stolen or lost cards, Radar blocks) is never
/// reported as anything more specific than <see cref="PaymentFailureReason.Declined"/>: it must not tell a card tester what was wrong.
/// </summary>
public static class PaymentFailureClassifier
{
    private static readonly HashSet<string> StripeFraud = new(StringComparer.OrdinalIgnoreCase)
    {
        "fraudulent", "stolen_card", "lost_card", "pickup_card", "merchant_blacklist", "restricted_card", "security_violation",
        "highest_risk_level", "elevated_risk_level", "blocked"
    };

    private static readonly Dictionary<string, PaymentFailureReason> Stripe = Table(
        Row(PaymentFailureReason.Declined, "card_declined", "generic_decline", "do_not_honor"),
        Row(PaymentFailureReason.InsufficientFunds, "insufficient_funds", "card_velocity_exceeded", "withdrawal_count_limit_exceeded"),
        Row(PaymentFailureReason.CardExpired, "expired_card"),
        Row(PaymentFailureReason.IncorrectDetails, "incorrect_cvc", "invalid_cvc", "incorrect_number", "invalid_number",
            "invalid_expiry_month", "invalid_expiry_year", "incorrect_zip"),
        Row(PaymentFailureReason.AuthenticationFailed, "authentication_required", "payment_intent_authentication_failure"),
        Row(PaymentFailureReason.PaymentMethodNotSupported, "card_not_supported", "currency_not_supported", "transaction_not_allowed", "not_permitted"),
        Row(PaymentFailureReason.TryAgainLater, "processing_error", "try_again_later", "issuer_not_available", "reenter_transaction"));

    private static readonly Dictionary<string, PaymentFailureReason> PayPal = Table(
        Row(PaymentFailureReason.Declined, "TRANSACTION_REFUSED", "COMPLIANCE_VIOLATION", "PAYEE_BLOCKED_TRANSACTION", "DENIED", "DECLINED", "PAYMENT_DENIED"),
        Row(PaymentFailureReason.InsufficientFunds, "SENDING_LIMIT_EXCEEDED"),
        Row(PaymentFailureReason.AuthenticationFailed, "PAYER_ACTION_REQUIRED"),
        Row(PaymentFailureReason.PaymentMethodNotSupported, "INSTRUMENT_DECLINED", "PAYER_CANNOT_PAY", "PAYER_ACCOUNT_RESTRICTED"),
        Row(PaymentFailureReason.TryAgainLater, "INTERNAL_SERVER_ERROR"),
        Row(PaymentFailureReason.PurchaseLimitReached, "MAX_NUMBER_OF_PAYMENT_ATTEMPTS_EXCEEDED"),
        Row(PaymentFailureReason.ProviderError, "CURRENCY_MISMATCH", "TRANSACTION_RECEIVING_LIMIT_EXCEEDED"));

    /// <summary>
    /// A Stripe failure: <paramref name="code"/> is the error or charge failure code (card_declined), <paramref name="declineCode"/> the
    /// issuer's decline code or Radar's outcome reason (generic_decline, highest_risk_level), <paramref name="outcomeType"/> the charge
    /// outcome type ("blocked" by Radar).
    /// </summary>
    public static PaymentFailureReason FromStripe(string code, string declineCode, string outcomeType = null)
    {
        if (StripeFraud.Contains(code ?? "") || StripeFraud.Contains(declineCode ?? "") || StripeFraud.Contains(outcomeType ?? ""))
            return PaymentFailureReason.Declined;
        var specific = Lookup(Stripe, declineCode);
        return specific != PaymentFailureReason.Unknown ? specific : Lookup(Stripe, code);
    }

    /// <summary><c>details[].issue</c> of a PayPal error response (e.g. INSTRUMENT_DECLINED)</summary>
    public static PaymentFailureReason FromPayPalIssue(string issue)
    {
        if (issue?.StartsWith("PAYEE_", StringComparison.OrdinalIgnoreCase) == true
            && !issue.Equals("PAYEE_BLOCKED_TRANSACTION", StringComparison.OrdinalIgnoreCase))
            return PaymentFailureReason.ProviderError;
        return Lookup(PayPal, issue);
    }

    /// <summary>The status or status_details.reason of a PayPal capture that did not complete (DENIED, DECLINED)</summary>
    public static PaymentFailureReason FromPayPalCaptureStatus(string reason) => Lookup(PayPal, reason);

    /// <summary><c>last_failed_payment.reason_code</c> of a PayPal subscription (PAYMENT_DENIED, PAYER_CANNOT_PAY, ...)</summary>
    public static PaymentFailureReason FromPayPalSubscription(string reasonCode) => FromPayPalIssue(reasonCode);

    /// <summary>A CoinGate order status; a canceled order is no failure (null), the buyer chose to stop</summary>
    public static PaymentFailureReason? FromCoinGate(string status)
    {
        if (string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.Equals(status, "invalid", StringComparison.OrdinalIgnoreCase))
            return PaymentFailureReason.CryptoUnderpaid;
        if (string.Equals(status, "expired", StringComparison.OrdinalIgnoreCase))
            return PaymentFailureReason.CheckoutExpired;
        return PaymentFailureReason.Unknown;
    }

    private static PaymentFailureReason Lookup(Dictionary<string, PaymentFailureReason> table, string code) =>
        code != null && table.TryGetValue(code.Trim(), out var reason) ? reason : PaymentFailureReason.Unknown;

    private static (PaymentFailureReason Reason, string[] Codes) Row(PaymentFailureReason reason, params string[] codes) => (reason, codes);

    private static Dictionary<string, PaymentFailureReason> Table(params (PaymentFailureReason Reason, string[] Codes)[] rows)
    {
        var table = new Dictionary<string, PaymentFailureReason>(StringComparer.OrdinalIgnoreCase);
        foreach (var (reason, codes) in rows)
            foreach (var code in codes)
                table[code] = reason;
        return table;
    }
}
