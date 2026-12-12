using System.Collections.Generic;
using System.Runtime.Serialization;

namespace Coflnet.Payments.Models.PayPal;

/// <summary>
/// PayPal Subscriptions v1 subscription resource (GET /v1/billing/subscriptions/{id} and webhook resource)
/// </summary>
[DataContract]
public class PayPalSubscription
{
    [DataMember(Name = "id")] public string Id { get; set; }
    [DataMember(Name = "status")] public string Status { get; set; }
    [DataMember(Name = "plan_id")] public string PlanId { get; set; }
    [DataMember(Name = "custom_id")] public string CustomId { get; set; }
    [DataMember(Name = "create_time")] public string CreateTime { get; set; }
    /// <summary>When the first billing cycle starts (an extension starts when the term it extends ends)</summary>
    [DataMember(Name = "start_time")] public string StartTime { get; set; }
    [DataMember(Name = "status_update_time")] public string StatusUpdateTime { get; set; }
    [DataMember(Name = "billing_info")] public PayPalBillingInfo BillingInfo { get; set; }
    [DataMember(Name = "subscriber")] public PayPalSubscriber Subscriber { get; set; }
    [DataMember(Name = "links")] public List<PayPalLink> Links { get; set; }
}

[DataContract]
public class PayPalSubscriber
{
    [DataMember(Name = "shipping_address")] public PayPalShippingAddress ShippingAddress { get; set; }
    [DataMember(Name = "payment_source")] public PayPalPaymentSource PaymentSource { get; set; }
}

/// <summary>Only present when the subscription is funded by a card (not by a PayPal wallet)</summary>
[DataContract]
public class PayPalPaymentSource
{
    [DataMember(Name = "card")] public PayPalCard Card { get; set; }
}

[DataContract]
public class PayPalCard
{
    [DataMember(Name = "billing_address")] public PayPalAddress BillingAddress { get; set; }
}

[DataContract]
public class PayPalShippingAddress
{
    [DataMember(Name = "address")] public PayPalAddress Address { get; set; }
}

[DataContract]
public class PayPalAddress
{
    [DataMember(Name = "country_code")] public string CountryCode { get; set; }
}

[DataContract]
public class PayPalBillingInfo
{
    [DataMember(Name = "next_billing_time")] public string NextBillingTime { get; set; }
    [DataMember(Name = "last_payment")] public PayPalLastPayment LastPayment { get; set; }
    /// <summary>Most recent failed charge reported by PayPal.</summary>
    [DataMember(Name = "last_failed_payment")] public PayPalLastFailedPayment LastFailedPayment { get; set; }
    /// <summary>Number of failed payments reported by PayPal.</summary>
    [DataMember(Name = "failed_payments_count")] public int? FailedPaymentsCount { get; set; }
}

/// <summary>The latest failed charge of a subscription; <see cref="ReasonCode"/> is PayPal's (PAYMENT_DENIED, PAYER_CANNOT_PAY, ...)</summary>
[DataContract]
public class PayPalLastFailedPayment
{
    /// <summary>Amount and currency of the failed charge.</summary>
    [DataMember(Name = "amount")] public PayPalMoney Amount { get; set; }
    /// <summary>Time of the failed charge.</summary>
    [DataMember(Name = "time")] public string Time { get; set; }
    /// <summary>PayPal reason for the failure.</summary>
    [DataMember(Name = "reason_code")] public string ReasonCode { get; set; }
    /// <summary>When PayPal plans to retry the charge, if scheduled.</summary>
    [DataMember(Name = "next_payment_retry_time")] public string NextPaymentRetryTime { get; set; }
}

[DataContract]
public class PayPalLastPayment
{
    [DataMember(Name = "amount")] public PayPalMoney Amount { get; set; }
    [DataMember(Name = "time")] public string Time { get; set; }
}

[DataContract]
public class PayPalMoney
{
    [DataMember(Name = "currency_code")] public string CurrencyCode { get; set; }
    [DataMember(Name = "value")] public string Value { get; set; }
}

/// <summary>
/// Any PayPal resource of which only the id is read (catalog product, billing plan)
/// </summary>
[DataContract]
public class PayPalResource
{
    [DataMember(Name = "id")] public string Id { get; set; }
}

[DataContract]
public class PayPalLink
{
    [DataMember(Name = "href")] public string Href { get; set; }
    [DataMember(Name = "rel")] public string Rel { get; set; }
    [DataMember(Name = "method")] public string Method { get; set; }
}

/// <summary>
/// GET /v1/billing/subscriptions/{id}/transactions
/// </summary>
[DataContract]
public class PayPalTransactionList
{
    [DataMember(Name = "transactions")] public List<PayPalTransaction> Transactions { get; set; }
}

[DataContract]
public class PayPalTransaction
{
    [DataMember(Name = "id")] public string Id { get; set; }
    [DataMember(Name = "status")] public string Status { get; set; }
    [DataMember(Name = "time")] public string Time { get; set; }
    [DataMember(Name = "amount_with_breakdown")] public PayPalAmountWithBreakdown AmountWithBreakdown { get; set; }
}

[DataContract]
public class PayPalAmountWithBreakdown
{
    [DataMember(Name = "gross_amount")] public PayPalMoney GrossAmount { get; set; }
}

/// <summary>
/// v1 sale (PAYMENT.SALE.* webhook resource, GET /v1/payments/sale/{id})
/// </summary>
[DataContract]
public class PayPalSale
{
    [DataMember(Name = "id")] public string Id { get; set; }
    [DataMember(Name = "state")] public string State { get; set; }
    [DataMember(Name = "amount")] public PayPalSaleAmount Amount { get; set; }
    [DataMember(Name = "billing_agreement_id")] public string BillingAgreementId { get; set; }
    [DataMember(Name = "create_time")] public string CreateTime { get; set; }
    /// <summary>Set on refund resources (PAYMENT.SALE.REFUNDED)</summary>
    [DataMember(Name = "sale_id")] public string SaleId { get; set; }
}

[DataContract]
public class PayPalSaleAmount
{
    [DataMember(Name = "total")] public string Total { get; set; }
    [DataMember(Name = "currency")] public string Currency { get; set; }
}

/// <summary>
/// A PayPal dispute (GET /v1/customer/disputes/{id}): its state is read from the API, not trusted from the webhook body
/// </summary>
[DataContract]
public class PayPalDispute
{
    [DataMember(Name = "dispute_id")] public string Id { get; set; }
    /// <summary>OPEN, WAITING_FOR_BUYER_RESPONSE, UNDER_REVIEW, RESOLVED, ...</summary>
    [DataMember(Name = "status")] public string Status { get; set; }
    /// <summary>INQUIRY, CHARGEBACK, PRE_ARBITRATION, ARBITRATION</summary>
    [DataMember(Name = "dispute_life_cycle_stage")] public string Stage { get; set; }
    /// <summary>INTERNAL, EXTERNAL (a chargeback filed with the card issuer), ALERT</summary>
    [DataMember(Name = "dispute_channel")] public string Channel { get; set; }
    [DataMember(Name = "dispute_outcome")] public PayPalDisputeOutcome Outcome { get; set; }
    [DataMember(Name = "disputed_transactions")] public List<PayPalDisputedTransaction> DisputedTransactions { get; set; }
    [DataMember(Name = "dispute_amount")] public PayPalDisputeAmount Amount { get; set; }
}

[DataContract]
public class PayPalDisputeOutcome
{
    [DataMember(Name = "outcome_code")] public string Code { get; set; }
}

[DataContract]
public class PayPalDisputedTransaction
{
    /// <summary>The sale (subscription payment) or capture (one-time payment) id</summary>
    [DataMember(Name = "seller_transaction_id")] public string SellerTransactionId { get; set; }
}

[DataContract]
public class PayPalDisputeAmount
{
    [DataMember(Name = "currency_code")] public string CurrencyCode { get; set; }
    [DataMember(Name = "value")] public string Value { get; set; }
}
