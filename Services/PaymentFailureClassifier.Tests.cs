using Coflnet.Payments.Models;
using NUnit.Framework;

namespace Coflnet.Payments.Services;

public class PaymentFailureClassifierTests
{
    [TestCase("card_declined", "generic_decline", PaymentFailureReason.Declined)]
    [TestCase(null, "do_not_honor", PaymentFailureReason.Declined)]
    [TestCase("card_declined", "insufficient_funds", PaymentFailureReason.InsufficientFunds)]
    [TestCase("card_declined", "card_velocity_exceeded", PaymentFailureReason.InsufficientFunds)]
    [TestCase("card_declined", "withdrawal_count_limit_exceeded", PaymentFailureReason.InsufficientFunds)]
    [TestCase("expired_card", null, PaymentFailureReason.CardExpired)]
    [TestCase("incorrect_cvc", null, PaymentFailureReason.IncorrectDetails)]
    [TestCase("invalid_cvc", null, PaymentFailureReason.IncorrectDetails)]
    [TestCase("incorrect_number", null, PaymentFailureReason.IncorrectDetails)]
    [TestCase("invalid_number", null, PaymentFailureReason.IncorrectDetails)]
    [TestCase("invalid_expiry_month", null, PaymentFailureReason.IncorrectDetails)]
    [TestCase("invalid_expiry_year", null, PaymentFailureReason.IncorrectDetails)]
    [TestCase("incorrect_zip", null, PaymentFailureReason.IncorrectDetails)]
    [TestCase("authentication_required", null, PaymentFailureReason.AuthenticationFailed)]
    [TestCase("payment_intent_authentication_failure", null, PaymentFailureReason.AuthenticationFailed)]
    [TestCase("card_declined", "card_not_supported", PaymentFailureReason.PaymentMethodNotSupported)]
    [TestCase("card_declined", "currency_not_supported", PaymentFailureReason.PaymentMethodNotSupported)]
    [TestCase("card_declined", "transaction_not_allowed", PaymentFailureReason.PaymentMethodNotSupported)]
    [TestCase("card_declined", "not_permitted", PaymentFailureReason.PaymentMethodNotSupported)]
    [TestCase("processing_error", null, PaymentFailureReason.TryAgainLater)]
    [TestCase("card_declined", "try_again_later", PaymentFailureReason.TryAgainLater)]
    [TestCase("card_declined", "issuer_not_available", PaymentFailureReason.TryAgainLater)]
    [TestCase("card_declined", "reenter_transaction", PaymentFailureReason.TryAgainLater)]
    [TestCase("something_new", "also_new", PaymentFailureReason.Unknown)]
    [TestCase(null, null, PaymentFailureReason.Unknown)]
    public void StripeCodesMapToTheirReason(string code, string declineCode, PaymentFailureReason expected) =>
        Assert.That(PaymentFailureClassifier.FromStripe(code, declineCode), Is.EqualTo(expected));

    /// <summary>A card tester must never learn that a card is stolen, lost or blocked: whatever else is reported, it is just declined</summary>
    [TestCase("fraudulent")]
    [TestCase("stolen_card")]
    [TestCase("lost_card")]
    [TestCase("pickup_card")]
    [TestCase("merchant_blacklist")]
    [TestCase("restricted_card")]
    [TestCase("security_violation")]
    [TestCase("highest_risk_level")]
    [TestCase("elevated_risk_level")]
    public void EveryFraudCodeIsOnlyEverDeclined(string fraud)
    {
        Assert.That(PaymentFailureClassifier.FromStripe("card_declined", fraud), Is.EqualTo(PaymentFailureReason.Declined));
        Assert.That(PaymentFailureClassifier.FromStripe(fraud, null), Is.EqualTo(PaymentFailureReason.Declined));
        Assert.That(PaymentFailureClassifier.FromStripe("expired_card", fraud), Is.EqualTo(PaymentFailureReason.Declined),
            "a more specific code next to a fraud code must not leak");
        Assert.That(PaymentFailureClassifier.FromStripe(null, "insufficient_funds", fraud), Is.EqualTo(PaymentFailureReason.Declined));
    }

    [Test]
    public void ARadarBlockIsDeclined() =>
        Assert.That(PaymentFailureClassifier.FromStripe("card_declined", null, "blocked"), Is.EqualTo(PaymentFailureReason.Declined));

    [TestCase("GENERIC_DECLINE", PaymentFailureReason.Declined)]
    [TestCase(" Expired_Card ", PaymentFailureReason.CardExpired)]
    [TestCase("Insufficient_Funds", PaymentFailureReason.InsufficientFunds)]
    public void MatchingIgnoresCaseAndSurroundingSpace(string code, PaymentFailureReason expected) =>
        Assert.That(PaymentFailureClassifier.FromStripe(code, null), Is.EqualTo(expected));

    [TestCase("TRANSACTION_REFUSED", PaymentFailureReason.Declined)]
    [TestCase("COMPLIANCE_VIOLATION", PaymentFailureReason.Declined)]
    [TestCase("PAYEE_BLOCKED_TRANSACTION", PaymentFailureReason.Declined)]
    [TestCase("PAYMENT_DENIED", PaymentFailureReason.Declined)]
    [TestCase("SENDING_LIMIT_EXCEEDED", PaymentFailureReason.InsufficientFunds)]
    [TestCase("PAYER_ACTION_REQUIRED", PaymentFailureReason.AuthenticationFailed)]
    [TestCase("INSTRUMENT_DECLINED", PaymentFailureReason.PaymentMethodNotSupported)]
    [TestCase("PAYER_CANNOT_PAY", PaymentFailureReason.PaymentMethodNotSupported)]
    [TestCase("PAYER_ACCOUNT_RESTRICTED", PaymentFailureReason.PaymentMethodNotSupported)]
    [TestCase("INTERNAL_SERVER_ERROR", PaymentFailureReason.TryAgainLater)]
    [TestCase("MAX_NUMBER_OF_PAYMENT_ATTEMPTS_EXCEEDED", PaymentFailureReason.PurchaseLimitReached)]
    [TestCase("PAYEE_ACCOUNT_RESTRICTED", PaymentFailureReason.ProviderError)]
    [TestCase("PAYEE_ACCOUNT_LOCKED_OR_CLOSED", PaymentFailureReason.ProviderError)]
    [TestCase("CURRENCY_MISMATCH", PaymentFailureReason.ProviderError)]
    [TestCase("TRANSACTION_RECEIVING_LIMIT_EXCEEDED", PaymentFailureReason.ProviderError)]
    [TestCase("instrument_declined", PaymentFailureReason.PaymentMethodNotSupported)]
    [TestCase("SOMETHING_NEW", PaymentFailureReason.Unknown)]
    [TestCase(null, PaymentFailureReason.Unknown)]
    public void PayPalIssuesMapToTheirReason(string issue, PaymentFailureReason expected)
    {
        Assert.That(PaymentFailureClassifier.FromPayPalIssue(issue), Is.EqualTo(expected));
        Assert.That(PaymentFailureClassifier.FromPayPalSubscription(issue), Is.EqualTo(expected));
    }

    [TestCase("DENIED", PaymentFailureReason.Declined)]
    [TestCase("declined", PaymentFailureReason.Declined)]
    [TestCase("FAILED", PaymentFailureReason.Unknown)]
    public void PayPalCaptureStatusesMapToTheirReason(string status, PaymentFailureReason expected) =>
        Assert.That(PaymentFailureClassifier.FromPayPalCaptureStatus(status), Is.EqualTo(expected));

    [TestCase("invalid", PaymentFailureReason.CryptoUnderpaid)]
    [TestCase("Expired", PaymentFailureReason.CheckoutExpired)]
    [TestCase("canceled", null)]
    [TestCase("weird", PaymentFailureReason.Unknown)]
    public void CoinGateStatusesMapToTheirReason(string status, PaymentFailureReason? expected) =>
        Assert.That(PaymentFailureClassifier.FromCoinGate(status), Is.EqualTo(expected));
}
