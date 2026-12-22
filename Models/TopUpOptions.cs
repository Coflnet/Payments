using System.ComponentModel.DataAnnotations;

namespace Coflnet.Payments.Models;
public class TopUpOptions
{
    /// <summary>
    /// Overwrite the default redirect url after successful payment
    /// </summary>
    /// <value></value>
    public string SuccessUrl { get; set; }
    /// <summary>
    /// Overwrite the default redirect url for anything else but payment
    /// </summary>
    /// <value></value>
    public string CancelUrl { get; set; }
    /// <summary>
    /// If provided, this value will be used when the Customer object is created. If not provided, customers will be asked to enter their email address
    /// </summary>
    /// <value></value>
    public string UserEmail { get; set; }
    /// <summary>
    /// Percise amount of coflcoins to topup
    /// </summary>
    /// <value></value>
    public long TopUpAmount { get; set; }
    /// <summary>
    /// The user IP supplied by the trusted ingress, not by the browser
    /// </summary>
    [MaxLength(45)]
    public string UserIp { get; set; }
    /// <summary>
    /// Locale of the user
    /// </summary>
    [MaxLength(5)]
    public string Locale { get; set; }
    /// <summary>
    /// Country explicitly selected by the user, as an ISO 3166-1 alpha-2 code
    /// </summary>
    [MaxLength(2)]
    public string Country { get; set; }
    /// <summary>
    /// Optional state or province of the buyer as ISO 3166-2 subdivision code without the country prefix ("CA", "NY"),
    /// taken from the trusted edge (Cloudflare cf-region-code). For GB only, a BT billing postcode can supply NIR.
    /// Subscriptions: the US direct subscription cap applies per US state; a US buyer without it is treated as capped.
    /// Longer than a subdivision code on purpose: an unexpected edge value ("US-CA", padded) counts as missing
    /// (<see cref="Services.Subscriptions.UsDirectSubscriptionCap.NormalizeRegion"/>) instead of failing every checkout's model validation.
    /// </summary>
    [MaxLength(32)]
    public string Region { get; set; }
    /// <summary>
    /// Browser fingerprint of the user
    /// </summary>
    [MaxLength(32)]
    public string Fingerprint { get; set; }
    /// <summary>
    /// Optional creator code to apply discount and attribute purchase
    /// </summary>
    [MaxLength(50)]
    public string CreatorCode { get; set; }
    /// <summary>
    /// Optional LemonSqueezy discount code to apply at checkout
    /// </summary>
    [MaxLength(50)]
    public string DiscountCode { get; set; }
    /// <summary>
    /// Whether to enable free trial for subscription. Defaults to false.
    /// Lemon Squeezy: at most 3 days, once per user/product. Direct Stripe/PayPal: only while SUBSCRIPTIONS:DIRECT_TRIAL_ENABLED is set,
    /// for plans of SUBSCRIPTIONS:TRIAL_LINES, once per user and product line; otherwise ignored (the response's TrialDays is null).
    /// </summary>
    public bool EnableTrial { get; set; } = false;
    /// <summary>
    /// Trial length in days. Only used if EnableTrial is true. Defaults to 3. Lemon Squeezy caps it at 3 days, the direct providers at
    /// SUBSCRIPTIONS:TRIAL_MAX_DAYS (default 7).
    /// </summary>
    public int TrialLengthDays { get; set; } = 3;
    /// <summary>
    /// Subscription checkouts: the declaration that the service is performed before the withdrawal period ends and that the
    /// withdrawal right is lost accordingly. Stored with the checkout as evidence. Required when
    /// LEGAL:ENFORCE_SERVICE_PERFORMANCE_DECLARATION is set, as for purchases with coins.
    /// </summary>
    public SubscriptionDeclaration ServicePerformanceDeclaration { get; set; }
}
