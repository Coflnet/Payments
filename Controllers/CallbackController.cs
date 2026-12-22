using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.GooglePay;
using Coflnet.Payments.Models.CoinGate;
using Coflnet.Payments.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PayPalCheckoutSdk.Orders;
using PayPalHttp;
using Stripe;
using PaymentRecord = Coflnet.Payments.Models.PaymentRecord;
using System.Linq;
using System.Runtime.Serialization;
using PayPalCheckoutSdk.Core;
using Stripe.Checkout;
using System.Security.Cryptography;
using System.Text;
using Coflnet.Payments.Models.LemonSqueezy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Net.Http;

namespace Payments.Controllers
{
    /// <summary>
    /// External server side callbacks
    /// </summary>
    [ApiController]
    [Route("[controller]")]
    public partial class CallbackController : ControllerBase
    {
        private readonly ILogger<CallbackController> _logger;
        private readonly PaymentContext db;
        private string signingSecret;
        private string lemonSqueezySecret;
        private readonly string lemonSqueezyCustomDataSecret;
        private TransactionService transactionService;
        private IPaymentEventProducer paymentEventProducer;
        private readonly PayPalHttpClient paypalClient;
        private readonly string paypalWebhookId;
        private readonly Coflnet.Payments.Services.SubscriptionService subscriptionService;
        private readonly IGooglePlayPublisher googlePlayService;
        private readonly Coflnet.Payments.Services.ProductService productService;
        private readonly GooglePayController _googlePayController;
        private readonly CreatorCodeService _creatorCodeService;
        private readonly CoinGateService _coinGateService;
        private readonly CoinGateOrderProcessor _coinGateOrderProcessor;
        private readonly ILemonSqueezyCustomerLookup _lemonSqueezyCustomerLookup;
        private readonly PaymentAttemptService attempts;
        private readonly IStripeFailureLookup stripeFailures;

        /// <summary>Handles provider webhooks and records payment attempts alongside fulfilment and subscription updates.</summary>
        public CallbackController(
            IConfiguration config,
            ILogger<CallbackController> logger,
            PaymentContext context,
            TransactionService transactionService,
            PayPalHttpClient paypalClient,
            IPaymentEventProducer paymentEventProducer,
            Coflnet.Payments.Services.SubscriptionService subscriptionService,
            ILogger<GooglePayController> googlePayLogger,
            IGooglePlayPublisher googlePlayService,
            Coflnet.Payments.Services.ProductService productService,
            CreatorCodeService creatorCodeService,
            CoinGateService coinGateService,
            ILemonSqueezyCustomerLookup lemonSqueezyCustomerLookup = null,
            CoinGateOrderProcessor coinGateOrderProcessor = null,
            PaymentAttemptService paymentAttempts = null,
            IStripeFailureLookup stripeFailures = null)
        {
            _logger = logger;
            attempts = paymentAttempts ?? new PaymentAttemptService(context,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PaymentAttemptService>.Instance);
            this.stripeFailures = stripeFailures ?? new StripeFailureLookup(logger);
            googlePlayWebhookConfig = config.GetSection("GOOGLEPAY");
            _coinGateOrderProcessor = coinGateOrderProcessor ?? new CoinGateOrderProcessor(
                context, transactionService, paymentEventProducer,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CoinGateOrderProcessor>.Instance, attempts);
            _lemonSqueezyCustomerLookup = lemonSqueezyCustomerLookup;
            db = context;
            signingSecret = config["STRIPE:SIGNING_SECRET"];
            lemonSqueezySecret = config["LEMONSQUEEZY:SECRET"];
            if (string.IsNullOrWhiteSpace(lemonSqueezySecret))
                throw new InvalidOperationException("Lemon Squeezy webhook secret not set");
            lemonSqueezyCustomDataSecret = LemonSqueezyCustomDataSigner.SecretFrom(config);
            this.transactionService = transactionService;
            this.paypalClient = paypalClient;
            paypalWebhookId = config["PAYPAL:WEBHOOK_ID"];
            this.paymentEventProducer = paymentEventProducer;
            this.subscriptionService = subscriptionService;
            this._creatorCodeService = creatorCodeService;
            this._coinGateService = coinGateService;
            this.googlePlayService = googlePlayService;
            this.productService = productService;
            // instantiate GooglePayController to reuse its verification logic and keep a single implementation
            _googlePayController = new GooglePayController(googlePayLogger, googlePlayService, transactionService, paymentEventProducer, productService, context);
        }

        /// <summary>
        /// Best-effort lookup of the LemonSqueezy customer's billing location. Never throws.
        /// </summary>
        private async Task<LemonSqueezyCustomerLocation> LookupLemonSqueezyLocation(int customerId)
        {
            if (_lemonSqueezyCustomerLookup == null || customerId <= 0)
                return null;
            try
            {
                return await _lemonSqueezyCustomerLookup
                    .GetCustomerLocationAsync(customerId.ToString())
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not resolve Lemon Squeezy customer {CustomerId} country", customerId);
                return null;
            }
        }

        /// <summary>
        /// Webhook callback for stripe
        /// </summary>
        /// <returns></returns>
        [HttpPost]
        [Route("stripe")]
        public async Task<IActionResult> CreateStripe()
        {

            _logger.LogInformation("received callback from stripe --");
            var syncIOFeature = HttpContext.Features.Get<IHttpBodyControlFeature>();
            if (syncIOFeature != null)
            {
                syncIOFeature.AllowSynchronousIO = true;
            }
            string json = "";
            Event stripeEvent = null;
            try
            {
                json = new StreamReader(Request.Body).ReadToEnd();
                if (String.IsNullOrEmpty(json))
                    throw new ApiException("Json body is not set");

                stripeEvent = EventUtility.ConstructEvent(
                    json,
                    Request.Headers["Stripe-Signature"],
                    signingSecret
                );
                // The body carries the buyer's name, address and email: log identifiers only
                _logger.LogInformation("Verified {StripeEvent}", WebhookLogSummary.OfStripe(stripeEvent));
                if (await HandleStripeSubscriptionEvent(stripeEvent) || await HandleStripeDisputeEvent(stripeEvent)
                    || await HandleStripeFailureEvent(stripeEvent))
                    return Ok();

                if (stripeEvent.Type == EventTypes.CheckoutSessionCompleted
                    || stripeEvent.Type == EventTypes.CheckoutSessionAsyncPaymentSucceeded)
                {
                    _logger.LogInformation("stripe checkout completed");
                    var session = stripeEvent.Data.Object as Stripe.Checkout.Session;

                    // Fulfill the purchase...
                    var productId = int.Parse(session.Metadata["productId"]);
                    int.TryParse(session.Metadata.GetValueOrDefault("coinAmount", "0"), out int coinAmount);
                    var paymentIntentService = new PaymentIntentService();
                    var paymentIntent = await paymentIntentService.GetAsync(
                        session.PaymentIntentId,
                        new PaymentIntentGetOptions { Expand = new List<string> { "payment_method" } });
                    if (paymentIntent.Status == "processing")
                    {
                        await RecordStripeProcessing(session);
                        return Ok(); // asynchronous payment methods emit a succeeded event later
                    }

                    var providerCountry = GetStripePaymentCountry(paymentIntent.PaymentMethod);
                    var paymentCountry = providerCountry
                        ?? session.Metadata.GetValueOrDefault("fallbackCountry")?.ToUpperInvariant();
                    if (!AcceptsStripeCheckout(paymentCountry, session))
                    {
                        if (paymentIntent.Status == "requires_capture")
                        {
                            await paymentIntentService.CancelAsync(paymentIntent.Id);
                            _logger.LogWarning(
                                "Stripe payment rejected before capture: payment country {Country} is unavailable or not accepted",
                                paymentCountry ?? "UNKNOWN");
                            var request = await db.PaymentRequests.FirstOrDefaultAsync(t => t.SessionId == session.Id);
                            if (request != null)
                            {
                                request.State = PaymentRequest.Status.FAILED;
                                await db.SaveChangesAsync();
                            }
                            await RecordStripeCountryRefusal(session, paymentCountry);
                            return Ok();
                        }
                        if (paymentIntent.Status == "canceled")
                            return Ok();
                        if (paymentIntent.Status != "succeeded")
                            throw new ApiException($"Stripe payment is not capturable ({paymentIntent.Status})");
                        if (paymentCountry != null)
                        {
                            _logger.LogWarning(
                                "Stripe payment {PaymentIntentId} from {Country} requires a manual refund",
                                paymentIntent.Id,
                                paymentCountry);
                            var request = await db.PaymentRequests.FirstOrDefaultAsync(
                                t => t.SessionId == session.Id || t.SessionId == paymentIntent.Id);
                            if (request != null)
                            {
                                request.State = PaymentRequest.Status.REFUND_PENDING;
                                request.UpdatedAt = DateTime.UtcNow; // when marked; the revenue export filters by it
                                request.Country ??= paymentCountry;
                                request.FailureReason = PaymentFailureReason.CountryNotSupported;
                                KeepCheckoutSession(request, session.Id);
                                request.SessionId = paymentIntent.Id;
                                await db.SaveChangesAsync();
                            }
                            else
                                _logger.LogError(
                                    "No payment request found for Stripe payment {PaymentIntentId} requiring a manual refund",
                                    paymentIntent.Id);
                            return Ok();
                        }
                        _logger.LogWarning(
                            "Legacy Stripe payment has no country and was already captured; fulfilling it to avoid withholding a paid purchase");
                    }
                    else if (paymentIntent.Status == "requires_capture")
                        await paymentIntentService.CaptureAsync(paymentIntent.Id);
                    else if (paymentIntent.Status != "succeeded")
                        throw new ApiException($"Stripe payment is not capturable ({paymentIntent.Status})");

                    try
                    {
                        await transactionService.AddTopUp(productId, session.ClientReferenceId, session.PaymentIntentId, coinAmount);
                        var transaction = await db.PaymentRequests.Where(t => t.SessionId == session.Id).FirstOrDefaultAsync();
                        if (transaction != null)
                        {
                            transaction.State = PaymentRequest.Status.PAID;
                            KeepCheckoutSession(transaction, session.Id);
                            transaction.SessionId = session.PaymentIntentId;
                            await db.SaveChangesAsync();
                        }
                    }
                    catch (TransactionService.DupplicateTransactionException)
                    {
                        // this already happened so was successful
                        await RecordStripeCredited(session);
                    }
                    await paymentEventProducer.ProduceEvent(new PaymentEvent
                    {
                        PayedAmount = (session.AmountTotal ?? throw new Exception("wtf need amount")) / 100.0,
                        ProductId = productId.ToString(),
                        ProductTitle = await db.GetProductTitleAsync(productId),
                        UserId = session.ClientReferenceId,
                        Address = new Coflnet.Payments.Models.Address()
                        {
                            CountryCode = paymentCountry,
                            PostalCode = session.CustomerDetails.Address.PostalCode,
                            City = session.CustomerDetails.Address.City,
                            Line1 = session.CustomerDetails.Address.Line1,
                            Line2 = session.CustomerDetails.Address.Line2
                        },
                        FullName = session.CustomerDetails.Name,
                        Email = session.CustomerDetails.Email,
                        Currency = session.Currency,
                        PaymentMethod = paymentIntent.PaymentMethod?.Type ?? "unknown",
                        PaymentProvider = "stripe",
                        PaymentProviderTransactionId = session.PaymentIntentId,
                        Timestamp = session.Created
                    });

                    // Record for tax compliance
                    var stripeUser = await db.Users.Where(u => u.ExternalId == session.ClientReferenceId).FirstOrDefaultAsync();
                    if (stripeUser != null && stripeUser.Country != paymentCountry)
                    {
                        stripeUser.Country = paymentCountry;
                        await db.SaveChangesAsync();
                    }
                    await RecordPayment(new PaymentRecord
                    {
                        UserId = stripeUser?.Id ?? 0,
                        ExternalUserId = session.ClientReferenceId,
                        Country = paymentCountry,
                        ZipCode = session.CustomerDetails?.Address?.PostalCode,
                        City = session.CustomerDetails?.Address?.City,
                        State = session.CustomerDetails?.Address?.State,
                        GrossAmount = (session.AmountTotal ?? 0) / 100m,
                        Subtotal = (session.AmountSubtotal ?? session.AmountTotal ?? 0) / 100m,
                        DiscountAmount = 0, // Stripe handles coupons internally
                        TaxAmount = 0, // Stripe does not remit tax for us
                        TaxRemittedByProcessor = false,
                        NetAmount = (session.AmountTotal ?? 0) / 100m,
                        ProcessorFee = 0, // Not available in webhook; reconcile from Stripe dashboard
                        Currency = session.Currency?.ToUpper() ?? "USD",
                        Provider = "stripe",
                        PaymentMethod = paymentIntent.PaymentMethod?.Type ?? "unknown",
                        ExternalOrderId = session.Id,
                        ExternalTransactionId = session.PaymentIntentId,
                        ProductSlug = productId.ToString(),
                        ProductId = productId,
                        CoinAmount = coinAmount,
                        PaidAt = session.Created,
                        Status = PaymentRecordStatus.Confirmed,
                        BuyerEmail = session.CustomerDetails?.Email,
                        BuyerName = session.CustomerDetails?.Name,
                        IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString()
                    });
                }
                else if (stripeEvent.Type == EventTypes.ChargeFailed)
                {
                    return await HandleStripeChargeFailed(stripeEvent.Data.Object as Stripe.Charge);
                }
                else if (stripeEvent.Type == EventTypes.ChargeRefunded)
                {
                    var charge = stripeEvent.Data.Object as Stripe.Charge;
                    var intentId = charge.PaymentIntentId;
                    _logger.LogInformation("stripe charge refunded " + intentId);
                    var payment = await db.PaymentRequests.Where(t => t.SessionId == intentId).FirstOrDefaultAsync();
                    await transactionService.ApplyTopUpRefund(intentId, charge.Amount, charge.AmountRefunded, "stripe");
                    if (payment != null && charge.AmountRefunded >= charge.Amount)
                    {
                        payment.State = PaymentRequest.Status.REFUNDED;
                        await db.SaveChangesAsync();
                    }
                    await MarkPaymentRefunded(intentId, "stripe", charge.AmountRefunded / 100m, charge.AmountRefunded >= charge.Amount);
                }
                else
                {
                    _logger.LogWarning("stripe is not comlete type of " + stripeEvent.Type);
                }

                return Ok();
            }
            catch (StripeException ex)
            {
                if (StripeErrorClassifier.IsCredentialError(ex.HttpStatusCode))
                {
                    PaymentMetrics.StripeCredentialErrors.Inc();
                    _logger.LogCritical(
                        ex,
                        "Stripe callback processing was rejected by Stripe credentials (HTTP {StatusCode}, Stripe code {StripeCode}, request {RequestLogUrl}); returning 500 so Stripe retries",
                        ex.HttpStatusCode,
                        ex.StripeError?.Code,
                        ex.StripeError?.RequestLogUrl);
                    return StatusCode(500);
                }
                _logger.LogError(ex, "Stripe callback failed for {StripeEvent}", WebhookLogSummary.OfStripe(stripeEvent));
                return StatusCode(400);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Stripe callback failed for {StripeEvent}", WebhookLogSummary.OfStripe(stripeEvent));
                return StatusCode(400);
            }
        }

        [HttpPost]
        [Route("lemonsqueezy")]
        public async Task<IActionResult> LemonSqueezy([FromHeader(Name = "x-signature")] string signature)
        {
            if (string.IsNullOrWhiteSpace(signature))
            {
                _logger.LogWarning("Rejected Lemon Squeezy callback without a signature");
                return Unauthorized();
            }

            byte[] providedSignature;
            try
            {
                providedSignature = Convert.FromHexString(signature);
            }
            catch (FormatException)
            {
                _logger.LogWarning("Rejected Lemon Squeezy callback with a malformed signature");
                return Unauthorized();
            }

            using var body = new MemoryStream();
            await Request.Body.CopyToAsync(body);
            var payload = body.ToArray();
            var expectedSignature = HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(lemonSqueezySecret),
                payload);
            if (providedSignature.Length != expectedSignature.Length
                || !CryptographicOperations.FixedTimeEquals(expectedSignature, providedSignature))
            {
                _logger.LogWarning("Rejected Lemon Squeezy callback with an invalid signature");
                return Unauthorized();
            }

            _logger.LogInformation("Received verified callback from Lemon Squeezy");
            Coflnet.Payments.Models.LemonSqueezy.Webhook webhook = null;
            try
            {
                webhook = System.Text.Json.JsonSerializer.Deserialize<Coflnet.Payments.Models.LemonSqueezy.Webhook>(payload, new System.Text.Json.JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
                });
                return await ProcessLemonSqueezy(webhook);
            }
            catch (Exception e)
            {
                await LogLemonSqueezyFailure(e, webhook);
                throw;
            }
        }

        /// <summary>
        /// A failed Lemon Squeezy webhook is retried by the provider a few times and then dropped, so a failure that
        /// would keep a payment from being credited must show up in the logs: one error naming the webhook, the subscription
        /// and its owner as stored here (custom data is buyer-controlled). Retryable conflicts are only warnings.
        /// </summary>
        private async Task LogLemonSqueezyFailure(Exception e, Coflnet.Payments.Models.LemonSqueezy.Webhook webhook)
        {
            var level = e is SubscriptionBusyException or TransactionService.DupplicateTransactionException ? LogLevel.Warning : LogLevel.Error;
            var subscriptionId = LemonSqueezySubscriptionId(webhook);
            _logger.Log(level, e, "Lemon Squeezy callback failed for {LemonSqueezyEvent}: subscription {SubscriptionId} of user {UserId}",
                WebhookLogSummary.OfLemonSqueezy(webhook), subscriptionId, await StoredSubscriptionOwner(subscriptionId));
        }

        private static string LemonSqueezySubscriptionId(Coflnet.Payments.Models.LemonSqueezy.Webhook webhook) => webhook?.Data switch
        {
            { Type: "subscriptions" } data => data.Id,
            { Attributes.SubscriptionId: > 0 } data => data.Attributes.SubscriptionId.ToString(CultureInfo.InvariantCulture),
            _ => null
        };

        /// <summary>The owner of the stored subscription; a failing lookup must not hide the failure being logged</summary>
        private async Task<string> StoredSubscriptionOwner(string subscriptionId)
        {
            if (subscriptionId == null)
                return null;
            try
            {
                return await db.Subscriptions.AsNoTracking().Where(s => s.ExternalId == subscriptionId)
                    .OrderByDescending(s => s.UpdatedAt).Select(s => s.User.ExternalId).FirstOrDefaultAsync();
            }
            catch (Exception lookupError)
            {
                _logger.LogWarning(lookupError, "Could not look up the owner of Lemon Squeezy subscription {SubscriptionId}", subscriptionId);
                return null;
            }
        }

        private async Task<IActionResult> ProcessLemonSqueezy(Coflnet.Payments.Models.LemonSqueezy.Webhook webhook)
        {
            var data = webhook.Data;
            var meta = webhook.Meta;
            // Buyers can attach their own custom data to any checkout via URL parameters, so only
            // values signed by LemonSqueezyService.SetupPayment may identify user, product or coins.
            var customDataSigned = LemonSqueezyCustomDataSigner.Verify(lemonSqueezyCustomDataSecret, meta.CustomData);
            if (meta.EventName == "order_created" && !customDataSigned)
            {
                _logger.LogError("Rejected Lemon Squeezy order {OrderId}: custom data is missing or not signed by this service (user {UserId}, product {ProductId}, coins {CoinAmount})",
                    data?.Attributes?.Identifier, meta.CustomData?.UserId, meta.CustomData?.ProductId, meta.CustomData?.CoinAmount);
                return BadRequest();
            }
            var subscriptionVariant = data?.Type == "subscriptions" ? data.Attributes?.VariantId ?? 0 : 0;
            if (meta.CustomData != null && (!customDataSigned
                || subscriptionVariant > 0 && subscriptionVariant != meta.CustomData.VariantId))
            {
                _logger.LogWarning("Ignoring {Reason} Lemon Squeezy custom data on {EventName} for {Id}; resolving from the stored subscription instead",
                    customDataSigned ? "wrong-variant" : "unsigned", meta.EventName, data?.Id);
                webhook = new Coflnet.Payments.Models.LemonSqueezy.Webhook(new Meta(meta.TestMode, meta.EventName, null), data);
                meta = webhook.Meta;
            }
            if (meta.EventName == "order_created" && data.Attributes.Status == "paid")
            {
                var orderVariant = data.Attributes.FirstOrderItem?.VariantId ?? 0;
                var pricedAsSigned = data.Attributes.Subtotal == meta.CustomData.PriceCents
                    || data.Attributes.FirstOrderItem?.Price == meta.CustomData.PriceCents;
                if (!pricedAsSigned || orderVariant > 0 && orderVariant != meta.CustomData.VariantId)
                {
                    _logger.LogError("Rejected Lemon Squeezy order {OrderId}: paid {Subtotal} {Currency} on variant {Variant} but custom data was signed for {PriceCents} cents on variant {SignedVariant} (user {UserId}, coins {CoinAmount})",
                        data.Attributes.Identifier, data.Attributes.Subtotal, data.Attributes.Currency, orderVariant,
                        meta.CustomData.PriceCents, meta.CustomData.VariantId, meta.CustomData.UserId, meta.CustomData.CoinAmount);
                    return BadRequest();
                }
                if (webhook.Meta.CustomData.IsSubscription.Equals("true", StringComparison.OrdinalIgnoreCase)) // custom data can only be strings
                {
                    _logger.LogInformation("lemonsqueezy subscription payment, skipping");
                    return Ok();
                }
                
                // Process creator code if provided
                if (!string.IsNullOrWhiteSpace(meta.CustomData.CreatorCode))
                {
                    try
                    {
                        var creatorCode = await _creatorCodeService.ValidateCreatorCodeAsync(meta.CustomData.CreatorCode);
                        if (creatorCode != null)
                        {
                            // Calculate discount and revenue
                            var originalPrice = data.Attributes.Total / 100m; // Convert from cents
                            var currency = data.Attributes.Currency.ToUpper();
                            var discountAmount = originalPrice * (creatorCode.DiscountPercent / 100m);
                            var finalPrice = originalPrice - discountAmount;
                            var creatorRevenue = finalPrice * (creatorCode.RevenueSharePercent / 100m);
                            
                            // Record the revenue
                            await _creatorCodeService.RecordRevenueAsync(
                                creatorCode.Id,
                                meta.CustomData.UserId,
                                meta.CustomData.ProductId,
                                originalPrice,
                                discountAmount,
                                finalPrice,
                                creatorRevenue,
                                currency,
                                data.Attributes.Identifier
                            );
                            
                            _logger.LogInformation("Creator code {Code} applied: discount={Discount}%, revenue={Revenue} {Currency}",
                                creatorCode.Code, creatorCode.DiscountPercent, creatorRevenue, currency);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to process creator code {Code}", meta.CustomData.CreatorCode);
                        // Continue processing the transaction even if creator code fails
                    }
                }
                
                await transactionService.AddTopUp(meta.CustomData.ProductId, meta.CustomData.UserId, data.Attributes.Identifier, meta.CustomData.CoinAmount);
                await paymentEventProducer.ProduceEvent(new PaymentEvent
                {
                    PayedAmount = data.Attributes.Total / 100.0,
                    ProductId = meta.CustomData.ProductId.ToString(),
                    ProductTitle = await db.GetProductTitleAsync(meta.CustomData.ProductId),
                    UserId = meta.CustomData.UserId,
                    Email = data.Attributes.UserEmail,
                    Currency = data.Attributes.Currency,
                    PaymentMethod = data.Attributes.PaymentProcessor ?? "card",
                    PaymentProvider = "lemonsqueezy",
                    PaymentProviderTransactionId = data.Attributes.Identifier,
                    Timestamp = data.Attributes.CreatedAt
                });
                await db.SaveChangesAsync();
                _logger.LogInformation($"lemonsqueezy topup {meta.CustomData.ProductId} {meta.CustomData.UserId} {data.Attributes.Identifier} {meta.CustomData.CoinAmount}");

                // Record for tax compliance — LemonSqueezy is Merchant of Record and remits tax
                var lsUser = await db.Users.Where(u => u.ExternalId == meta.CustomData.UserId).FirstOrDefaultAsync();
                var lsCreatorCode = !string.IsNullOrWhiteSpace(meta.CustomData.CreatorCode) ? meta.CustomData.CreatorCode : null;
                var lsCreatorDiscount = 0m;
                if (lsCreatorCode != null)
                {
                    try
                    {
                        var cc = await _creatorCodeService.ValidateCreatorCodeAsync(lsCreatorCode);
                        if (cc != null)
                            lsCreatorDiscount = (data.Attributes.Total / 100m) * (cc.DiscountPercent / 100m);
                    }
                    catch { /* already logged */ }
                }
                // The order webhook carries no billing country. Resolve it from the LS customer.
                // LS wins for the payment record (it is the order's billing country); the user's
                // country is only filled when empty so a Stripe/PayPal-derived value is kept.
                var lsLocation = await LookupLemonSqueezyLocation(data.Attributes.CustomerId);
                if (lsLocation?.Country != null && lsUser != null && string.IsNullOrWhiteSpace(lsUser.Country))
                {
                    lsUser.Country = lsLocation.Country;
                    await db.SaveChangesAsync();
                }
                await RecordPayment(new PaymentRecord
                {
                    UserId = lsUser?.Id ?? 0,
                    ExternalUserId = meta.CustomData.UserId,
                    Country = lsLocation?.Country ?? lsUser?.Country,
                    State = lsLocation?.Region,
                    ZipCode = lsUser?.Zip,
                    GrossAmount = data.Attributes.Total / 100m,
                    Subtotal = data.Attributes.Subtotal / 100m,
                    DiscountAmount = data.Attributes.DiscountTotal / 100m,
                    TaxAmount = data.Attributes.Tax / 100m,
                    TaxName = data.Attributes.TaxName,
                    TaxRate = data.Attributes.TaxRate,
                    TaxRemittedByProcessor = true, // LS is Merchant of Record
                    NetAmount = (data.Attributes.Total - data.Attributes.Tax) / 100m,
                    ProcessorFee = 0, // LS bundles fees into their cut
                    CreatorCode = lsCreatorCode,
                    CreatorCodeDiscount = lsCreatorDiscount,
                    Currency = data.Attributes.Currency?.ToUpper() ?? "USD",
                    Provider = "lemonsqueezy",
                    PaymentMethod = data.Attributes.PaymentProcessor ?? "card",
                    ExternalOrderId = data.Attributes.Identifier,
                    ExternalTransactionId = data.Id,
                    ProductSlug = meta.CustomData.ProductId.ToString(),
                    ProductId = meta.CustomData.ProductId,
                    CoinAmount = meta.CustomData.CoinAmount,
                    PaidAt = data.Attributes.CreatedAt,
                    Status = PaymentRecordStatus.Confirmed,
                    BuyerEmail = data.Attributes.UserEmail,
                    BuyerName = data.Attributes.UserName,
                    Locale = lsUser?.Locale,
                    IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
                    IsSubscriptionPayment = false
                });
            }
            else if (meta.EventName == "order_refunded"
                && (data.Attributes.Status == "refunded"
                    || data.Attributes.Status == "partial_refund"
                    || data.Attributes.Refunded
                    || data.Attributes.RefundedAmount > 0))
            {
                var refundedAmount = data.Attributes.RefundedAmount;
                var isFullRefund = data.Attributes.Status == "refunded" || data.Attributes.Refunded;
                if (isFullRefund && refundedAmount <= 0)
                    refundedAmount = data.Attributes.Total;

                if (refundedAmount <= 0 || data.Attributes.Total <= 0)
                {
                    _logger.LogWarning(
                        "Ignoring Lemon Squeezy refund {OrderId} with invalid amounts: refunded={RefundedAmount}, total={Total}",
                        data.Attributes.Identifier,
                        refundedAmount,
                        data.Attributes.Total);
                    return Ok();
                }

                isFullRefund = isFullRefund || refundedAmount >= data.Attributes.Total;
                if (meta.CustomData?.IsSubscription?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
                {
                    if (isFullRefund)
                    {
                        await RevertSubscriptionPayment(webhook);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "Recorded partial refund for subscription order {OrderId}; subscription access is unchanged",
                            data.Attributes.Identifier);
                    }
                    await MarkPaymentRefunded(data.Attributes.Identifier, "lemonsqueezy", refundedAmount / 100m, isFullRefund);
                    return Ok();
                }

                var balanceDeduction = await transactionService.ApplyTopUpRefund(
                    data.Attributes.Identifier,
                    data.Attributes.Total,
                    refundedAmount, "lemonsqueezy");
                if (balanceDeduction.HasValue)
                {
                    _logger.LogInformation(
                        "Applied Lemon Squeezy refund for order {OrderId}: deducted {BalanceAmount} balance (refunded {RefundedAmount}/{TotalAmount} cents)",
                        data.Attributes.Identifier,
                        balanceDeduction.Value,
                        refundedAmount,
                        data.Attributes.Total);
                }
                else
                {
                    _logger.LogWarning(
                        "No top-up transaction found for Lemon Squeezy refund order {OrderId}; balance was not changed",
                        data.Attributes.Identifier);
                }
                await MarkPaymentRefunded(data.Attributes.Identifier, "lemonsqueezy", refundedAmount / 100m, isFullRefund);
            }
            else if ((meta.EventName is "subscription_payment_success" or "subscription_payment_recovered") && data.Attributes.Status == "paid")
            {
                if (await LemonSqueezyInvoiceStatus(data.Id) is { } recorded)
                {
                    await RecordLemonSqueezyRenewalOutcome(data.Id, recorded);
                    return Ok();
                }
                var effectiveCustomData = await subscriptionService.PaymentReceived(webhook);
                var fullyRefunded = await db.RefundedSubscriptionInvoices.AnyAsync(i => i.InvoiceId == data.Id);
                var paymentStatus = fullyRefunded ? PaymentRecordStatus.Refunded : PaymentRecordStatus.Confirmed;
                if (data.Attributes.Total > 0)
                {
                    await paymentEventProducer.ProduceEvent(new PaymentEvent
                    {
                        PayedAmount = data.Attributes.Total / 100.0,
                        ProductId = effectiveCustomData.ProductId.ToString(),
                        ProductTitle = await db.GetProductTitleAsync(effectiveCustomData.ProductId),
                        UserId = effectiveCustomData.UserId,
                        Email = data.Attributes.UserEmail,
                        Currency = data.Attributes.Currency,
                        PaymentMethod = data.Attributes.PaymentProcessor ?? "card",
                        PaymentProvider = "lemonsqueezy",
                        PaymentProviderTransactionId = data.Attributes.Identifier ?? "ls-invoice-" + data.Id,
                        Timestamp = data.Attributes.CreatedAt
                    });
                }
                // Record subscription renewal payment for tax compliance
                var subUser = await db.Users.Where(u => u.ExternalId == effectiveCustomData.UserId).FirstOrDefaultAsync();
                await RecordPayment(new PaymentRecord
                {
                    UserId = subUser?.Id ?? 0,
                    ExternalUserId = effectiveCustomData.UserId,
                    Country = subUser?.Country,
                    ZipCode = subUser?.Zip,
                    GrossAmount = data.Attributes.Total / 100m,
                    Subtotal = data.Attributes.Subtotal / 100m,
                    DiscountAmount = data.Attributes.DiscountTotal / 100m,
                    TaxAmount = data.Attributes.Tax / 100m,
                    TaxName = data.Attributes.TaxName,
                    TaxRate = data.Attributes.TaxRate,
                    TaxRemittedByProcessor = true,
                    NetAmount = (data.Attributes.Total - data.Attributes.Tax) / 100m,
                    Currency = data.Attributes.Currency?.ToUpper() ?? "USD",
                    Provider = "lemonsqueezy",
                    PaymentMethod = data.Attributes.PaymentProcessor ?? "card",
                    ExternalOrderId = data.Attributes.Identifier ?? "ls-invoice-" + data.Id,
                    ExternalTransactionId = data.Id,
                    ProductSlug = effectiveCustomData.ProductId.ToString(),
                    ProductId = effectiveCustomData.ProductId,
                    CoinAmount = effectiveCustomData.CoinAmount,
                    PaidAt = data.Attributes.CreatedAt,
                    Status = paymentStatus,
                    RefundedAmount = fullyRefunded ? data.Attributes.Total / 100m : 0,
                    BuyerEmail = data.Attributes.UserEmail,
                    BuyerName = data.Attributes.UserName,
                    Locale = subUser?.Locale,
                    IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
                    IsSubscriptionPayment = true
                });
                await RecordLemonSqueezyRenewalOutcome(data.Id, paymentStatus);
            }
            else if (meta.EventName is "subscription_updated" or "subscription_plan_changed" or "subscription_created" or "subscription_cancelled"
                or "subscription_resumed" or "subscription_expired" or "subscription_paused" or "subscription_unpaused")
                await subscriptionService.UpdateSubscription(webhook);
            else if (meta.EventName == "subscription_payment_refunded")
            {
                await subscriptionService.RefundPayment(webhook);
                var fullyRefunded = data.Attributes.Refunded || data.Attributes.Status == "refunded"
                    || (data.Attributes.Total > 0 && data.Attributes.RefundedAmount >= data.Attributes.Total);
                var status = await MarkPaymentRefunded(data.Attributes.Identifier ?? "ls-invoice-" + data.Id, "lemonsqueezy",
                    data.Attributes.RefundedAmount / 100m, fullyRefunded);
                if ((fullyRefunded ? PaymentRecordStatus.Refunded : status) is { } outcome)
                    await RecordLemonSqueezyRenewalOutcome(data.Id, outcome);
            }
            else if (meta.EventName == "subscription_payment_failed")
            {
                _logger.LogInformation("Subscription payment failed for {userId} {productId}", meta.CustomData?.UserId, meta.CustomData?.ProductId);
                await RecordLemonSqueezyRenewalFailure(data, meta.CustomData);
            }
            else if (meta.EventName == "order_created")
            {
                // not paid (yet): the paid event decides, nothing to do and no reason for Lemon Squeezy to retry
                _logger.LogInformation("Ignoring Lemon Squeezy order {OrderId} with status {Status}", data.Attributes?.Identifier, data.Attributes?.Status);
            }
            else
            {
                _logger.LogWarning($"lemonsqueezy unknown type {meta.EventName}");
                return StatusCode(500);
            }
            return Ok();
        }

        /// <summary>
        /// Webhook callback for CoinGate cryptocurrency payments
        /// </summary>
        /// <param name="userId">User ID from callback URL</param>
        /// <param name="productId">Product ID from callback URL</param>
        /// <param name="coinAmount">Coin amount from callback URL</param>
        /// <returns>Status result</returns>
        [HttpPost]
        [Route("coingate")]
        public async Task<IActionResult> CoinGate(
            [FromQuery] string userId, 
            [FromQuery] int productId, 
            [FromQuery] decimal coinAmount)
        {
            _logger.LogInformation("Received callback from CoinGate for user {UserId}, product {ProductId}", userId, productId);

            var syncIOFeature = HttpContext.Features.Get<IHttpBodyControlFeature>();
            if (syncIOFeature != null)
            {
                syncIOFeature.AllowSynchronousIO = true;
            }

            string json = "";
            try
            {
                json = await new StreamReader(Request.Body).ReadToEndAsync();

                if (string.IsNullOrEmpty(json))
                {
                    _logger.LogWarning("CoinGate callback received empty body");
                    return BadRequest("Empty request body");
                }

                // Parse the callback data
                CoinGateCallback callback;
                
                // CoinGate can send data as form-encoded or JSON depending on API App configuration
                if (Request.ContentType?.Contains("application/json") == true)
                {
                    callback = System.Text.Json.JsonSerializer.Deserialize<CoinGateCallback>(json, new System.Text.Json.JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                }
                else
                {
                    // Parse form-encoded data
                    var formData = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(json);
                    callback = new CoinGateCallback
                    {
                        Id = long.Parse(formData["id"].ToString()),
                        OrderId = formData["order_id"].ToString(),
                        Status = formData["status"].ToString(),
                        PriceAmount = decimal.Parse(formData["price_amount"].ToString()),
                        PriceCurrency = formData["price_currency"].ToString(),
                        ReceiveCurrency = formData.ContainsKey("receive_currency") ? formData["receive_currency"].ToString() : null,
                        ReceiveAmount = formData.ContainsKey("receive_amount") && decimal.TryParse(formData["receive_amount"].ToString(), out var ra) ? ra : null,
                        PayAmount = formData.ContainsKey("pay_amount") && decimal.TryParse(formData["pay_amount"].ToString(), out var pa) ? pa : null,
                        PayCurrency = formData.ContainsKey("pay_currency") ? formData["pay_currency"].ToString() : null,
                        Token = formData.ContainsKey("token") ? formData["token"].ToString() : null,
                        CreatedAt = DateTime.TryParse(formData["created_at"].ToString(), out var ca) ? ca : DateTime.UtcNow
                    };
                }

                _logger.LogInformation("CoinGate callback parsed: OrderId={OrderId}, Status={Status}, Amount={Amount} {Currency}", 
                    callback.OrderId, callback.Status, callback.PriceAmount, callback.PriceCurrency);

                // Verify the callback by fetching the order from CoinGate API
                var isValid = await _coinGateService.VerifyCallback(callback, userId, productId, coinAmount);
                if (!isValid)
                {
                    _logger.LogWarning("CoinGate callback verification failed for order {OrderId}", callback.OrderId);
                    return StatusCode(400, "Callback verification failed");
                }

                // Process based on status
                switch (callback.Status)
                {
                    case CoinGateOrderStatus.Paid:
                        _logger.LogInformation("CoinGate payment completed for order {OrderId}, user {UserId}", callback.OrderId, userId);
                        
                        await _coinGateOrderProcessor.ProcessPaidOrderAsync(
                            CoinGateOrder.FromCallback(callback),
                            userId,
                            productId.ToString(),
                            (int)coinAmount,
                            "callback",
                            HttpContext.Connection.RemoteIpAddress?.ToString());
                        break;

                    case CoinGateOrderStatus.Confirming:
                    case CoinGateOrderStatus.Pending:
                        _logger.LogInformation("CoinGate payment pending/confirming for order {OrderId}", callback.OrderId);
                        // Payment is in progress, nothing to do yet
                        break;

                    case CoinGateOrderStatus.Expired:
                    case CoinGateOrderStatus.Canceled:
                        _logger.LogInformation("CoinGate payment {Status} for order {OrderId}", callback.Status, callback.OrderId);
                        // Payment was not completed
                        await RecordCoinGateEnd(callback, userId, productId);
                        break;

                    case CoinGateOrderStatus.Invalid:
                        _logger.LogWarning("CoinGate payment invalid for order {OrderId}", callback.OrderId);
                        // Payment failed or was underpaid
                        await RecordCoinGateEnd(callback, userId, productId);
                        break;

                    case CoinGateOrderStatus.Refunded:
                        _logger.LogInformation("CoinGate payment refunded for order {OrderId}, reverting transaction", callback.OrderId);
                        try
                        {
                            var reference = $"coingate:{callback.Id}";
                            await transactionService.ApplyTopUpRefund(reference, 1, 1, "coingate");
                            await MarkPaymentRefunded(callback.OrderId, "coingate");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Failed to revert CoinGate transaction for order {OrderId}", callback.OrderId);
                        }
                        break;

                    default:
                        _logger.LogWarning("CoinGate unknown status {Status} for order {OrderId}", callback.Status, callback.OrderId);
                        break;
                }

                return Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CoinGate callback processing failed for user {UserId}, product {ProductId}", userId, productId);
                return StatusCode(500);
            }
        }

        private async Task RevertSubscriptionPayment(Webhook webhook)
        {
            var matchingSubscriptionPayment = await db.FiniteTransactions
                .Where(t => (t.Amount == webhook.Meta.CustomData.CoinAmount || t.Amount == -webhook.Meta.CustomData.CoinAmount)
                    && t.User.ExternalId == webhook.Meta.CustomData.UserId)
                .Include(t => t.Product)
                .OrderByDescending(t => t.Timestamp)
                .Take(10)
                .ToListAsync();
            var reverts = matchingSubscriptionPayment
            .Where(t => t.Product.Slug == "revert")
            .Select(t => long.Parse(t.Reference.Split(' ').Last())).ToList();

            var nonReverted = matchingSubscriptionPayment
                .Where(t => !reverts.Contains(t.Id) && t.Product.Slug != "revert")
                .OrderByDescending(t => t.Timestamp)
                .ToList();
            var createdDate = webhook.Data.Attributes.CreatedAt.ToString("yyyy-MM-dd");
            var purchase = nonReverted.Where(t => t.Amount == -webhook.Meta.CustomData.CoinAmount
                && t.Reference.Contains(createdDate)).FirstOrDefault();
            if (purchase == null)
            {
                _logger.LogWarning($"No matching purchase found for subscription payment {webhook.Meta.CustomData.UserId} {webhook.Meta.CustomData.ProductId} {createdDate}");
                return;
            }
            var topupSlug = purchase?.Reference + "-topup";
            // because the topup 
            await transactionService.WithTransactionAsync(async (tx, owns) =>
            {
                await RevertTopUpWithReference(topupSlug, webhook.Meta.CustomData.UserId);
                await RevertTopUpWithReference(purchase.Reference, webhook.Meta.CustomData.UserId, true);
            });
            _logger.LogInformation($"Reverted subscription payment for {webhook.Meta.CustomData.UserId} {webhook.Meta.CustomData.ProductId} {purchase?.Reference}");
        }

        /// <summary>
        /// accept callbacks from paypal
        /// </summary>
        /// <returns></returns>
        [HttpPost]
        [Route("paypal")]
        public async Task<IActionResult> Paypal()
        {
            _logger.LogInformation("received callback from paypal --");
            var syncIOFeature = HttpContext.Features.Get<IHttpBodyControlFeature>();
            if (syncIOFeature != null)
            {
                syncIOFeature.AllowSynchronousIO = true;
            }
            string json = "";
            string referenceId = "";
            try
            {
                _logger.LogInformation("reading json");
                json = await new StreamReader(Request.Body).ReadToEndAsync();
                var webhook = JObject.Parse(json, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (!await VerifyPayPalWebhook(json))
                    return Unauthorized();
                // The body carries the payer's name, address and email: log identifiers only
                _logger.LogInformation("Verified {PayPalEvent}", WebhookLogSummary.OfPayPal(webhook));
                var eventType = webhook.Value<string>("event_type");
                if (IsPayPalSubscriptionEvent(eventType))
                    return await HandlePayPalSubscriptionEvent(eventType, webhook);
                if (IsPayPalDisputeEvent(eventType))
                    return await HandlePayPalDisputeEvent(eventType, webhook);
                var webhookResult = webhook.ToObject<PayPalWebhookData>();
                if (string.IsNullOrWhiteSpace(webhookResult.Id) || !ValidPayPalId(webhookResult.Resource?.Id))
                    return BadRequest();
                if (webhookResult.EventType == "CHECKOUT.ORDER.APPROVED")
                {
                    var approved = (await paypalClient.Execute(new OrdersGetRequest(webhookResult.Resource.Id))).Result<Order>();
                    if (approved.Id != webhookResult.Resource.Id)
                        return BadRequest();
                    if (approved.Status == "COMPLETED")
                        return Ok();
                    if (approved.Status != "APPROVED")
                        return BadRequest();
                    var approvedUnit = approved.PurchaseUnits?.Count == 1 ? approved.PurchaseUnits[0] : null;
                    var approvedRequest = await FindPayPalRequest(approved.Id);
                    if (!PayPalOrderMatchesRequest(approvedRequest, approved.Id, approvedUnit,
                            approvedUnit?.AmountWithBreakdown?.Value, approvedUnit?.AmountWithBreakdown?.CurrencyCode, "approval"))
                    {
                        await FailPayPalOrder(approvedRequest, approved.Id, PaymentFailureReason.ProviderError);
                        return Ok(); // never capture money for an order we did not price ourselves
                    }
                    webhookResult.Resource = approved;
                    var payerAddress = approved.Payer?.AddressPortable;
                    var country = payerAddress?.CountryCode?.ToUpperInvariant();
                    var postalCode = payerAddress?.PostalCode;
                    var state = payerAddress?.AdminArea1;
                    var userId = webhookResult.Resource.PurchaseUnits[0].CustomId.Split(';')[2];
                    var user = db.Users.Where(u => u.ExternalId == userId).FirstOrDefault();
                    if (user != null && user.Country != country)
                    {
                        user.Country = country;
                        await db.SaveChangesAsync();
                    }
                    if (country == null || !DoWeSellto(country, postalCode))
                    {
                        _logger.LogWarning(
                            "PayPal payment rejected before capture: payer country {Country} is unavailable or not accepted",
                            country ?? "UNKNOWN");
                        await FailPayPalOrder(approvedRequest, approved.Id, PaymentFailureReason.CountryNotSupported, country);
                        return Ok();
                    }
                    _logger.LogInformation("Received PayPal order {OrderId} of user {UserId} from {Country} {State}",
                        approved.Id, userId, country, state);
                    var coinAmount = double.Parse(webhookResult.Resource.PurchaseUnits[0].CustomId.Split(';')[1]);
                    if ((state == "MD" || state == "KY") && country == "US" && coinAmount < 5000)
                    {
                        // a region-level refusal: telling the buyer "not available in US" would be wrong
                        await FailPayPalOrder(approvedRequest, approved.Id, PaymentFailureReason.CountryNotSupported);
                        return Ok(); // ignore order
                    }
                    // check that there are not too many orders
                    if (await HasToManyTopups(userId, (decimal)coinAmount))
                    {
                        _logger.LogInformation($"too many orders for user {userId} aborting");
                        await FailPayPalOrder(approvedRequest, approved.Id, PaymentFailureReason.PurchaseLimitReached);
                        return Ok();
                    }
                    // completing order
                    var capture = await CompleteOrder(paypalClient, webhookResult.Resource.Id);
                    await TryRecord(() => RecordPayPalCapture(approvedRequest, approved.Id, capture), "paypal capture");
                    _logger.LogInformation("completed order " + webhookResult.Resource.Id);
                    return Ok();
                }
                else if (webhookResult.EventType == "PAYMENT.CAPTURE.COMPLETED")
                {
                    referenceId = webhookResult.Resource.Id;
                }
                else if (webhookResult.EventType == "PAYMENT.CAPTURE.REFUNDED")
                {
                    // Only PayPal's authenticated API response may identify the original capture.
                    var refund = (await paypalClient.Execute(new PayPalCheckoutSdk.Payments.RefundsGetRequest(webhookResult.Resource.Id)))
                        .Result<PayPalCheckoutSdk.Payments.Refund>();
                    if (refund.Id != webhookResult.Resource.Id || refund.Status != "COMPLETED")
                        return BadRequest();
                    var captureId = PayPalCaptureId(refund.Links?.SingleOrDefault(l => l.Rel == "up")?.Href);
                    var capture = (await paypalClient.Execute(new PayPalCheckoutSdk.Payments.CapturesGetRequest(captureId)))
                        .Result<PayPalCheckoutSdk.Payments.Capture>();
                    if (capture.Id != captureId || capture.Status is not ("REFUNDED" or "PARTIALLY_REFUNDED"))
                        return BadRequest();
                    var total = decimal.Parse(capture.Amount.Value, CultureInfo.InvariantCulture);
                    var refunded = refund.SellerPayableBreakdown?.TotalRefundedAmount;
                    if (refund.Amount?.CurrencyCode != capture.Amount.CurrencyCode
                        || (capture.Status != "REFUNDED" && refunded?.CurrencyCode != capture.Amount.CurrencyCode))
                        return BadRequest();
                    var refundedAmount = capture.Status == "REFUNDED"
                        ? total : decimal.Parse(refunded.Value, CultureInfo.InvariantCulture);
                    if (refundedAmount <= 0 || refundedAmount > total)
                        return BadRequest();
                    var deduction = await transactionService.ApplyTopUpRefund(captureId, total, refundedAmount, "paypal");
                    if (!deduction.HasValue)
                        return BadRequest(); // Retry if the original credit has not arrived yet.
                    await MarkPaymentRefunded(captureId, "paypal", refundedAmount, refundedAmount == total);
                    return Ok();
                }
                else if (webhookResult.EventType is "PAYMENT.CAPTURE.DENIED" or "PAYMENT.CAPTURE.DECLINED" or "PAYMENT.CAPTURE.PENDING")
                {
                    await TryRecord(() => HandlePayPalCaptureProblem(webhook, webhookResult.EventType, webhookResult.Resource.Id),
                        "paypal capture status");
                    return Ok();
                }
                else
                {
                    return Ok();
                }

                var verifiedCapture = (await paypalClient.Execute(new PayPalCheckoutSdk.Payments.CapturesGetRequest(referenceId)))
                    .Result<PayPalCheckoutSdk.Payments.Capture>();
                if (verifiedCapture.Id != referenceId)
                    return BadRequest();
                // A delayed completion must never grant coins after the capture was refunded.
                if (verifiedCapture.Status is "REFUNDED" or "PARTIALLY_REFUNDED")
                    return Ok();
                if (verifiedCapture.Status != "COMPLETED")
                    return BadRequest();
                var orderId = webhook.SelectToken("resource.supplementary_data.related_ids.order_id")?.Value<string>();
                if (!ValidPayPalId(orderId))
                    return BadRequest();
                var order = (await paypalClient.Execute(new OrdersGetRequest(orderId))).Result<Order>();
                if (order.Id != orderId || order.PurchaseUnits?.Count != 1
                    || order.PurchaseUnits[0].Payments?.Captures?.SingleOrDefault()?.Id != referenceId
                    || order.PurchaseUnits[0].Payments.Captures[0].Status != "COMPLETED"
                    || order.PurchaseUnits[0].AmountWithBreakdown.CurrencyCode != verifiedCapture.Amount.CurrencyCode
                    || decimal.Parse(order.PurchaseUnits[0].AmountWithBreakdown.Value, CultureInfo.InvariantCulture)
                        != decimal.Parse(verifiedCapture.Amount.Value, CultureInfo.InvariantCulture))
                    return BadRequest();
                _logger.LogInformation("Retrieved Order Status");
                AmountWithBreakdown amount = order.PurchaseUnits[0].AmountWithBreakdown;
                _logger.LogInformation("Total Amount: {0} {1}", amount.CurrencyCode, amount.Value);

                if (order.Status != "COMPLETED")
                    throw new ApiException("The order is not yet completed");

                _logger.LogInformation("Status: {0}", order.Status);

                _logger.LogInformation("ReferenceId: {0}", referenceId ?? throw new Exception("no reference id"));
                //if (DateTime.Parse(order.PurchaseUnits[0].Payments.Captures[0].UpdateTime) < DateTime.UtcNow.Subtract(TimeSpan.FromHours(1)))
                //    throw new Exception("the provied order id is too old, please contact support for manual review");

                var transactionId = order.Id;
                var product = order.PurchaseUnits[0];
                var topupInfo = product.CustomId.Split(';');
                _logger.LogInformation($"user {product.ReferenceId} purchased '{product.CustomId}' via PayPal {transactionId}");
                var exactCoinAmount = 0;
                if (topupInfo.Length >= 2)
                    int.TryParse(topupInfo[1], out exactCoinAmount);
                var productId = int.Parse(topupInfo[0]);
                if (!await db.TopUpProducts.AnyAsync(p => p.Id == productId && p.ProviderSlug == "paypal")
                    || topupInfo.Length != 3 || topupInfo[2] != product.ReferenceId)
                    return BadRequest();
                var paymentRequest = await FindPayPalRequest(order.Id);
                if (!PayPalOrderMatchesRequest(paymentRequest, order.Id, product,
                        verifiedCapture.Amount.Value, verifiedCapture.Amount.CurrencyCode, "completion"))
                    return BadRequest();
                var completedPayer = order.Payer?.AddressPortable;
                if (!DoWeSellto(completedPayer?.CountryCode?.ToUpperInvariant(), completedPayer?.PostalCode))
                {
                    // captured outside CompleteOrder (client side or dashboard), so it can only be refunded now
                    _logger.LogWarning("PayPal capture {CaptureId} from {Country} requires a manual refund", referenceId, completedPayer.CountryCode);
                    paymentRequest.State = PaymentRequest.Status.REFUND_PENDING;
                    paymentRequest.UpdatedAt = DateTime.UtcNow; // when marked; the revenue export filters by it
                    paymentRequest.Country ??= completedPayer?.CountryCode?.ToUpperInvariant();
                    paymentRequest.FailureReason = PaymentFailureReason.CountryNotSupported;
                    await db.SaveChangesAsync();
                    return Ok();
                }
                var alreadyCredited = false;
                await transactionService.WithTransactionAsync(async (tx, owns) =>
                {
                    paymentRequest.State = PaymentRequest.Status.PAID;
                    paymentRequest.UpdatedAt = DateTime.UtcNow;
                    var existing = await db.FiniteTransactions.SingleOrDefaultAsync(t =>
                        (t.Reference == referenceId || t.Reference == order.Id)
                        && t.ProductId == productId && t.User.ExternalId == product.ReferenceId && t.Amount > 0);
                    if (existing != null)
                    {
                        existing.Reference = referenceId;
                        await db.SaveChangesAsync();
                        alreadyCredited = true;
                        return;
                    }
                    await transactionService.AddTopUp(productId, product.ReferenceId, referenceId, exactCoinAmount);
                    await db.SaveChangesAsync();
                });
                if (alreadyCredited)
                    return Ok();

                await paymentEventProducer.ProduceEvent(new PaymentEvent
                {
                    PayedAmount = double.Parse(amount.Value),
                    ProductId = topupInfo[0],
                    ProductTitle = await db.GetProductTitleAsync(productId),
                    UserId = product.ReferenceId,
                    FullName = product.ShippingDetail.Name.FullName,
                    FirstName = order.Payer.Name.GivenName,
                    LastName = order.Payer.Name.Surname,
                    Email = order.Payer.Email,
                    Address = new Coflnet.Payments.Models.Address()
                    {
                        CountryCode = order.Payer?.AddressPortable?.CountryCode,
                        PostalCode = product.ShippingDetail.AddressPortable.PostalCode,
                        City = product.ShippingDetail.AddressPortable.AdminArea2,
                        Line1 = product.ShippingDetail.AddressPortable.AddressLine1,
                        Line2 = product.ShippingDetail.AddressPortable.AddressLine2
                    },
                    Currency = amount.CurrencyCode,
                    PaymentMethod = "paypal",
                    PaymentProvider = "paypal",
                    PaymentProviderTransactionId = transactionId,
                    Timestamp = string.IsNullOrEmpty(order.CreateTime) ? DateTime.UtcNow : DateTime.Parse(order.CreateTime)
                });

                // Record for tax compliance — PayPal does NOT remit tax for us
                var ppUser = await db.Users.Where(u => u.ExternalId == product.ReferenceId).FirstOrDefaultAsync();
                var payerRecordAddress = order.Payer?.AddressPortable;
                await RecordPayment(new PaymentRecord
                {
                    UserId = ppUser?.Id ?? 0,
                    ExternalUserId = product.ReferenceId,
                    Country = payerRecordAddress?.CountryCode,
                    ZipCode = payerRecordAddress?.PostalCode,
                    City = payerRecordAddress?.AdminArea2,
                    State = payerRecordAddress?.AdminArea1,
                    GrossAmount = decimal.Parse(amount.Value),
                    Subtotal = decimal.Parse(amount.Value),
                    TaxAmount = 0,
                    TaxRemittedByProcessor = false,
                    ProcessorFee = 0, // PayPal fee not available in webhook
                    Currency = amount.CurrencyCode?.ToUpper() ?? "USD",
                    Provider = "paypal",
                    PaymentMethod = "paypal",
                    ExternalOrderId = referenceId,
                    ExternalTransactionId = transactionId,
                    ProductSlug = topupInfo[0],
                    ProductId = int.TryParse(topupInfo[0], out var ppProdId) ? ppProdId : null,
                    CoinAmount = exactCoinAmount,
                    PaidAt = string.IsNullOrEmpty(order.CreateTime) ? DateTime.UtcNow : DateTime.Parse(order.CreateTime),
                    Status = PaymentRecordStatus.Confirmed,
                    BuyerEmail = order.Payer?.Email,
                    BuyerName = product.ShippingDetail?.Name?.FullName,
                    IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString()
                });

            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "paypal checkout");
                return StatusCode(400);
            }

            return Ok();
        }

        private async Task<bool> VerifyPayPalWebhook(string json)
        {
            if (string.IsNullOrWhiteSpace(paypalWebhookId))
                throw new InvalidOperationException("PAYPAL:WEBHOOK_ID is required to accept PayPal webhooks");
            var body = new JObject { ["webhook_id"] = paypalWebhookId, ["webhook_event"] = new JRaw(json) };
            foreach (var field in new[] { "auth_algo", "cert_url", "transmission_id", "transmission_sig", "transmission_time" })
            {
                var header = Request.Headers["PAYPAL-" + field.Replace('_', '-')];
                if (header.Count != 1 || string.IsNullOrWhiteSpace(header[0]))
                    return false;
                body[field] = header[0];
            }
            // Post the entire event to PayPal; never fetch a caller-supplied certificate URL locally.
            using var request = new PayPalHttp.HttpRequest("/v1/notifications/verify-webhook-signature", HttpMethod.Post, typeof(PayPalVerification))
            {
                Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json")
            };
            var response = await paypalClient.Execute(request);
            return response.Result<PayPalVerification>()?.Status == "SUCCESS";
        }

        private Task<PaymentRequest> FindPayPalRequest(string orderId)
        {
            return db.PaymentRequests
                .Include(r => r.User)
                .Include(r => r.ProductId)
                .Where(r => r.SessionId == orderId && r.Provider == "paypal")
                .OrderByDescending(r => r.Id)
                .FirstOrDefaultAsync();
        }

        /// <summary>
        /// Only orders created by <see cref="TopUpController.CreatePayPal"/> are captured or fulfilled.
        /// The public client id lets anyone create an order against our merchant account with an
        /// arbitrary amount and custom_id, and a leaked secret lets them patch custom_id on an order
        /// this service created, so the order's own fields prove nothing by themselves: the user,
        /// product, coin amount, price and currency must all equal what this service recorded.
        /// </summary>
        private bool PayPalOrderMatchesRequest(PaymentRequest request, string orderId, PurchaseUnit unit,
            string amountValue, string currencyCode, string stage)
        {
            var custom = unit?.CustomId?.Split(';');
            string reason;
            if (request == null)
                reason = "no payment request was created for this order";
            else if (custom == null || custom.Length != 3 || !int.TryParse(custom[0], out var productId)
                || request.ProductId == null || request.ProductId.Id != productId)
                reason = "product does not match";
            else if (string.IsNullOrEmpty(request.User?.ExternalId)
                || request.User.ExternalId != custom[2] || request.User.ExternalId != unit.ReferenceId)
                reason = "user does not match";
            else if (request.CoinAmount == null
                || !decimal.TryParse(custom[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var coins)
                || coins != request.CoinAmount.Value)
                reason = "coin amount does not match";
            else if (!decimal.TryParse(amountValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount)
                || amount != request.Amount)
                reason = "amount does not match";
            else if (string.IsNullOrEmpty(request.ProductId.CurrencyCode)
                || !string.Equals(currencyCode, request.ProductId.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                reason = "currency does not match";
            else
                return true;
            _logger.LogError(
                "Rejected PayPal order {OrderId} at {Stage}: {Reason}. custom_id '{CustomId}' for {Amount} {Currency}, expected {ExpectedCoins} coins for {ExpectedAmount} {ExpectedCurrency} from user {UserId}",
                orderId, stage, reason, unit?.CustomId, amountValue, currencyCode,
                request?.CoinAmount, request?.Amount, request?.ProductId?.CurrencyCode, request?.User?.ExternalId);
            return false;
        }

        private static bool ValidPayPalId(string id) => !string.IsNullOrWhiteSpace(id)
            && id.Length <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

        private static string PayPalCaptureId(string apiLink)
        {
            const string prefix = "/v2/payments/captures/";
            if (!Uri.TryCreate(apiLink, UriKind.Absolute, out var uri)
                || !uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)
                || !ValidPayPalId(uri.AbsolutePath[prefix.Length..]))
                throw new ApiException("PayPal refund has no capture reference");
            // Only the ID is used in a fixed SDK request to the configured PayPal environment.
            return uri.AbsolutePath[prefix.Length..];
        }

        [DataContract]
        public class PayPalVerification
        {
            [DataMember(Name = "verification_status")]
            public string Status { get; set; }
        }

        private async Task<FiniteTransaction> RevertTopUpWithReference(string id, string userId, bool revertTime = false)
        {
            var transaction = await db.FiniteTransactions.Where(t => t.Reference == id && t.User.ExternalId == userId)
                .Include(t => t.User).Include(t => t.Product).SingleOrDefaultAsync();
            if (transaction == null || (!revertTime && (transaction.Amount <= 0 || !transaction.Product.Type.HasFlag(Coflnet.Payments.Models.Product.ProductType.TOP_UP))))
                throw new ApiException("No positive top-up found for refund");
            await transactionService.RevertPurchase(transaction.User.ExternalId, transaction.Id, revertTime);
            return transaction;
        }

        internal async Task<bool> HasToManyTopups(string userId, decimal coinAmount)
        {
            return await db.FiniteTransactions.Where(t => t.User == db.Users.Where(u => u.ExternalId == userId).First()
                                        && t.Product.Type.HasFlag(Coflnet.Payments.Models.Product.ProductType.TOP_UP)
                                        && t.Amount == coinAmount
                                            && t.Timestamp > DateTime.UtcNow.AddDays(-1)).CountAsync() >= 2;
        }

        /// <summary>
        /// Validates if we accept CoinGate cryptocurrency payments from a specific country.
        /// Rules:
        /// - EU countries are always accepted
        /// - US is accepted only for amounts >= 3000 CoflCoins
        /// - VAT-free countries are accepted
        /// </summary>
        /// <param name="country">ISO 3166-1 alpha-2 country code</param>
        /// <param name="coinAmount">Amount of CoflCoins being purchased</param>
        /// <returns>True if we accept CoinGate payment from this country</returns>
        public static bool DoWeAcceptCoinGateFrom(string country, decimal coinAmount)
        {
            if (SalesRestrictions.IsBlockedForDirectProviders(country))
                return false;
            // EU member states (27 countries as of 2024)
            var euCountries = new string[] 
            { 
                "AT", "BE", "BG", "HR", "CY", "CZ", "DK", "EE", "FI", "FR", "DE", "GR", 
                "HU", "IE", "IT", "LV", "LT", "LU", "MT", "NL", "PL", "PT", "RO", "SK", 
                "SI", "ES", "SE"
            };

            // Extra VAT-free countries
            var vatFreCountries = new string[]
            {
                "BM", // Bermuda
                "GI", // Gibraltar
                "GG", // Guernsey
                "GL", // Greenland
                "HK", // Hong Kong
                "KI", // Kiribati
                "MO", // Macau
                "MV", // Maldives
                "GS", // South Georgia and South Sandwich Islands
                "SJ", // Svalbard and Jan Mayen
                "JE", // Jersey
            };

            // Check if country is in EU
            if (euCountries.Contains(country))
                return true;

            // Check US - only if amount >= 3000 CoflCoins
            if (country == "US")
                return coinAmount >= 3000;

            // Check VAT-free countries
            if (vatFreCountries.Contains(country))
                return true;

            return false;
        }

        internal static bool AcceptsStripeCheckout(string paymentCountry, Stripe.Checkout.Session session)
        {
            // The card issuer and the billing address can be in different countries.
            var address = session.CustomerDetails?.Address;
            return paymentCountry != null && DoWeSellto(paymentCountry, null)
                && (session.ManagedPayments?.Enabled == true
                    || !SalesRestrictions.IsNorthernIreland(address?.Country ?? paymentCountry, address?.PostalCode));
        }

        private static string GetStripePaymentCountry(Stripe.PaymentMethod paymentMethod)
        {
            var country = paymentMethod?.Type switch
            {
                "card" => paymentMethod.Card?.Country,
                "paypal" => paymentMethod.Paypal?.Country,
                "sepa_debit" => paymentMethod.SepaDebit?.Country,
                "sofort" => paymentMethod.Sofort?.Country,
                "au_becs_debit" => "AU",
                "bacs_debit" => "GB",
                "bancontact" => "BE",
                "eps" => "AT",
                "fpx" => "MY",
                "ideal" => "NL",
                "us_bank_account" => "US",
                _ => null
            };
            return country?.ToUpperInvariant();
        }

        /// <summary>
        /// Validates if we accept traditional payments (PayPal, etc.) from a specific country
        /// </summary>
        /// <param name="country">ISO 3166-1 alpha-2 country code</param>
        /// <param name="postalCode">Postal code</param>
        /// <returns>True if we accept payment from this country</returns>
        public static bool DoWeSellto(string country, string postalCode)
        {
            return SalesRestrictions.DoWeSellTo(country, postalCode);
        }

        private async Task<PayPalCaptureResult> CompleteOrder(PayPalCheckoutSdk.Core.PayPalHttpClient client, string id)
        {
            var request = new OrdersCaptureRequest(id);
            request.RequestBody(new OrderActionRequest());
            try
            {

                HttpResponse responsea = await client.Execute(request);
                var statusCode = responsea.StatusCode;
                var result = responsea.Result<PayPalCheckoutSdk.Orders.Order>();
                _logger.LogInformation("Status: {0}", result.Status);
                _logger.LogInformation("Capture Id: {0}", result.Id);
                return PayPalCaptureResult.Of(result);
            }
            catch (PayPalHttp.HttpException e)
            {
                if (e.Message.Contains("ORDER_ALREADY_CAPTURED"))
                    return PayPalCaptureResult.Completed;
                _logger.LogError(e, "paypal order capture");
                return PayPalCaptureResult.Of(e);
            }
        }

        /// <summary>
        /// Verifies and processes a Google Play product purchase
        /// </summary>
        /// <param name="request">The Google Play purchase verification request</param>
        /// <returns>Purchase verification response</returns>
        [HttpPost]
        [Route("googlepay/verify")]
        public async Task<ActionResult<GooglePlayPurchaseResponse>> VerifyGooglePlayPurchase([FromBody] GooglePlayPurchaseRequest request)
        {
            // Delegate to the centralized GooglePayController implementation to avoid duplicate logic
            return await _googlePayController.VerifyPurchase(request);
        }

        /// <summary>
        /// Records a payment in the PaymentRecords table for tax compliance.
        /// Call this from every callback after a payment is confirmed/captured.
        /// </summary>
        private async Task RecordPayment(PaymentRecord record)
        {
            try
            {
                record.RecordedAt = DateTime.UtcNow;
                if (record.PaidAt == default)
                    record.PaidAt = DateTime.UtcNow;
                
                // Ensure all DateTimes are UTC (PostgreSQL timestamp with time zone requires UTC)
                if (record.PaidAt.Kind != DateTimeKind.Utc)
                    record.PaidAt = record.PaidAt.ToUniversalTime();
                if (record.RefundedAt.HasValue && record.RefundedAt.Value.Kind != DateTimeKind.Utc)
                    record.RefundedAt = record.RefundedAt.Value.ToUniversalTime();
                
                if (record.NetAmount == 0 && record.GrossAmount > 0)
                    record.NetAmount = record.GrossAmount - record.TaxAmount - record.ProcessorFee;

                db.PaymentRecords.Add(record);
                await db.SaveChangesAsync();
                _logger.LogInformation("PaymentRecord created: {Provider} {ExternalOrderId} {GrossAmount} {Currency} for user {UserId}",
                    record.Provider, record.ExternalOrderId, record.GrossAmount, record.Currency, record.ExternalUserId);
            }
            catch (Exception ex)
            {
                // Never let a recording failure break the actual payment flow
                _logger.LogError(ex, "Failed to record PaymentRecord for {Provider} order {ExternalOrderId}", record.Provider, record.ExternalOrderId);
            }
        }

        /// <summary>
        /// Marks a payment record as refunded by external order ID
        /// </summary>
        private async Task<PaymentRecordStatus?> MarkPaymentRefunded(string externalOrderId, string provider, decimal? refundedAmount = null, bool isFullRefund = true)
        {
            try
            {
                var record = await db.PaymentRecords
                    .Where(r => r.Provider == provider && (r.ExternalOrderId == externalOrderId || r.ExternalTransactionId == externalOrderId))
                    .FirstOrDefaultAsync();
                if (record != null)
                {
                    if (refundedAmount.HasValue)
                        record.RefundedAmount = Math.Max(record.RefundedAmount, refundedAmount.Value);
                    else if (isFullRefund)
                        record.RefundedAmount = record.GrossAmount;

                    var fullyRefunded = isFullRefund
                        || record.Status == PaymentRecordStatus.Refunded
                        || (record.GrossAmount > 0 && record.RefundedAmount >= record.GrossAmount);
                    record.Status = fullyRefunded
                        ? PaymentRecordStatus.Refunded
                        : PaymentRecordStatus.PartiallyRefunded;
                    record.RefundedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync();
                    _logger.LogInformation(
                        "PaymentRecord refund updated for {Provider} with status {Status} and amount {RefundedAmount}",
                        provider, record.Status, record.RefundedAmount);
                    return record.Status;
                }
            }
            catch (Exception ex) when (provider != "googlepay")
            {
                _logger.LogError(ex, "Failed to mark PaymentRecord refunded for {ExternalOrderId}", externalOrderId);
            }
            return null;
        }

        /// <summary>
        /// PayPal webhook data structure
        /// </summary>
        [DataContract]
        public class PayPalWebhookData
        {
            /// <summary>
            /// Webhook ID
            /// </summary>
            [DataMember(Name = "id")]
            public string Id { get; set; }

            /// <summary>
            /// Webhook creation time
            /// </summary>
            [DataMember(Name = "create_time")]
            public DateTime CreateTime;

            /// <summary>
            /// Event type
            /// </summary>
            [DataMember(Name = "event_type")]
            public string EventType;

            /// <summary>
            /// Resource data
            /// </summary>
            [DataMember(Name = "resource")]
            public PayPalCheckoutSdk.Orders.Order Resource;
        }
    }
}
