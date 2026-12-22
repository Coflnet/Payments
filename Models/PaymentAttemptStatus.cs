using System;

namespace Coflnet.Payments.Models;

/// <summary>Where a payment attempt is. Succeeded, RefundPending and Refunded end checkout polling.</summary>
public enum PaymentAttemptState
{
    /// <summary>The checkout was opened, nothing is known about the payment yet</summary>
    Started,
    /// <summary>The provider is still processing the payment (asynchronous payment methods, pending captures)</summary>
    Processing,
    /// <summary>The buyer has to do something (e.g. confirm the payment with their bank or PayPal)</summary>
    ActionRequired,
    /// <summary>Paid and granted: the coins or the access exist</summary>
    Succeeded,
    /// <summary>The payment failed (see the reason); the buyer may be able to retry</summary>
    Failed,
    /// <summary>Not paid in time (checkout session expired, abandoned order)</summary>
    Expired,
    /// <summary>The buyer or the provider canceled it</summary>
    Canceled,
    /// <summary>Money was taken but can not be fulfilled (e.g. unsupported country); it is refunded manually</summary>
    RefundPending,
    /// <summary>The payment was refunded in full.</summary>
    Refunded
}

/// <summary>What the buyer tried to pay for.</summary>
public enum PaymentAttemptKind
{
    /// <summary>A one-time purchase of coins</summary>
    TopUp,
    /// <summary>The checkout of a new subscription</summary>
    SubscriptionCheckout,
    /// <summary>A failed charge of a running subscription</summary>
    SubscriptionRenewal
}

/// <summary>What a buyer can be told about a failed payment. Raw provider codes are never exposed instead.</summary>
public enum PaymentFailureReason
{
    /// <summary>The bank or provider refused the payment (also used for every suspected fraud code)</summary>
    Declined,
    /// <summary>The payment method had insufficient funds.</summary>
    InsufficientFunds,
    /// <summary>The card has expired.</summary>
    CardExpired,
    /// <summary>The payment details were incorrect.</summary>
    IncorrectDetails,
    /// <summary>The buyer could not complete authentication.</summary>
    AuthenticationFailed,
    /// <summary>This payment method cannot be used for the purchase.</summary>
    PaymentMethodNotSupported,
    /// <summary>The provider reported a temporary problem.</summary>
    TryAgainLater,
    /// <summary>The purchase is unavailable in the buyer’s country.</summary>
    CountryNotSupported,
    /// <summary>The buyer reached the purchase limit.</summary>
    PurchaseLimitReached,
    /// <summary>The crypto payment fell short of the order total.</summary>
    CryptoUnderpaid,
    /// <summary>The checkout ended before the buyer paid.</summary>
    CheckoutExpired,
    /// <summary>The provider could not process the payment.</summary>
    ProviderError,
    /// <summary>No specific reason is available.</summary>
    Unknown
}

/// <summary>A payment attempt as shown to the buyer; carries no provider codes</summary>
public class PaymentAttemptStatus
{
    /// <summary>Payment provider slug.</summary>
    public string Provider { get; set; }
    /// <summary>Provider reference used to look up this attempt.</summary>
    public string Reference { get; set; }
    /// <summary>Type of purchase.</summary>
    public PaymentAttemptKind Kind { get; set; }
    /// <summary>Current status of the payment and its fulfilment.</summary>
    public PaymentAttemptState State { get; set; }
    /// <summary>Buyer-facing explanation of the failure, when available.</summary>
    public PaymentFailureReason? Reason { get; set; }
    /// <summary>The refused country, only set when the reason is CountryNotSupported</summary>
    public string Country { get; set; }
    /// <summary>Product identifier, when known.</summary>
    public string ProductSlug { get; set; }
    /// <summary>Payment amount in the reported currency.</summary>
    public decimal? Amount { get; set; }
    /// <summary>Currency code of the payment amount.</summary>
    public string Currency { get; set; }
    /// <summary>Provider subscription identifier, when available.</summary>
    public string SubscriptionId { get; set; }
    /// <summary>Number of distinct failed tries recorded for this attempt.</summary>
    public int FailedTries { get; set; }
    /// <summary>When the attempt was first recorded, in UTC.</summary>
    public DateTime CreatedAt { get; set; }
    /// <summary>When the attempt was last updated, in UTC.</summary>
    public DateTime UpdatedAt { get; set; }
}
