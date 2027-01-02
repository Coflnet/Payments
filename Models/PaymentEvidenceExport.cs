using System;

namespace Coflnet.Payments.Models;

/// <summary>
/// What the bookkeeping needs to book one payment: amount, time and the country evidence.
/// Carries no user id, e-mail, name, IP address or postal code.
/// </summary>
public class PaymentEvidenceExport
{
    /// <summary>Payment id of the provider, as requested</summary>
    public string ExternalReference { get; set; }

    /// <summary>Country whose VAT applies (ISO 3166-1 alpha-2)</summary>
    public string UserCountry { get; set; }

    /// <summary>Stripe: country of the billing address entered at checkout</summary>
    public string BillingCountry { get; set; }

    /// <summary>Stripe: issuing country of the card</summary>
    public string PaymentMethodCountry { get; set; }

    /// <summary>PayPal: country of the payer's account</summary>
    public string PayerCountry { get; set; }

    /// <summary>Gross amount charged to the customer</summary>
    public decimal Amount { get; set; }

    /// <summary>Currency code (ISO 4217)</summary>
    public string Currency { get; set; }

    /// <summary>Date and time of payment (UTC)</summary>
    public DateTime Timestamp { get; set; }

    /// <summary>Whether this is a subscription payment</summary>
    public bool IsSubscriptionPayment { get; set; }
}
