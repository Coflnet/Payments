using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.LemonSqueezy;
using Coflnet.Payments.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PayPalCheckoutSdk.Core;
using PayPalCheckoutSdk.Orders;
using PayPalHttp;
using RestSharp;
using Stripe.Checkout;
using Coflnet.Payments.Models.CoinGate;
using Coflnet.Payments.Services.Subscriptions;

namespace Payments.Controllers
{
    /// <summary>
    /// Handles creating top up requests and contacting external apis
    /// </summary>
    [ApiController]
    [Route("[controller]")]
    public partial class TopUpController : ControllerBase
    {
        private readonly ILogger<TopUpController> _logger;
        private readonly PaymentContext db;
        private readonly Coflnet.Payments.Services.ProductService productService;
        private readonly Coflnet.Payments.Services.TransactionService transactionService;
        private readonly IConfiguration config;
        private readonly UserService userService;
        private readonly PayPalHttpClient paypalClient;
        private readonly LemonSqueezyService lemonSqueezyService;
        private readonly CreatorCodeService creatorCodeService;
        private readonly CoinGateService coinGateService;
        private readonly IIpCountryLookup ipCountryLookup;
        private readonly DiscountCodeService discountCodes;
        private readonly SubscriptionRouting subscriptionRouting;
        private readonly IStripeSubscriptionGateway stripeSubscriptions;
        private readonly IPayPalSubscriptionApi paypalSubscriptions;
        private readonly PayPalPlanCatalog paypalPlans;
        private readonly PaymentAttemptService attempts;

        /// <summary>
        /// Creates a new instance of the <see cref="TopUpController"/> class
        /// </summary>
        public TopUpController(ILogger<TopUpController> logger,
            PaymentContext context,
            Coflnet.Payments.Services.ProductService productService,
            Coflnet.Payments.Services.TransactionService transactionService,
            IConfiguration config,
            UserService userService,
            PayPalHttpClient paypalClient,
            LemonSqueezyService lemonSqueezyService,
            CreatorCodeService creatorCodeService,
            CoinGateService coinGateService,
            IIpCountryLookup ipCountryLookup,
            DiscountCodeService discountCodes = null,
            SubscriptionRouting subscriptionRouting = null,
            IStripeSubscriptionGateway stripeSubscriptions = null,
            IPayPalSubscriptionApi paypalSubscriptions = null,
            PayPalPlanCatalog paypalPlans = null,
            PaymentAttemptService attempts = null)
        {
            _logger = logger;
            db = context;
            this.productService = productService;
            this.config = config;
            this.userService = userService;
            this.paypalClient = paypalClient;
            this.transactionService = transactionService;
            this.lemonSqueezyService = lemonSqueezyService;
            this.creatorCodeService = creatorCodeService;
            this.coinGateService = coinGateService;
            this.ipCountryLookup = ipCountryLookup;
            this.discountCodes = discountCodes ?? new DiscountCodeService(context,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DiscountCodeService>.Instance);
            this.subscriptionRouting = subscriptionRouting ?? new SubscriptionRouting(config);
            this.attempts = attempts ?? new PaymentAttemptService(context,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PaymentAttemptService>.Instance);
            this.stripeSubscriptions = stripeSubscriptions;
            this.paypalSubscriptions = paypalSubscriptions;
            this.paypalPlans = paypalPlans ?? (paypalSubscriptions == null ? null : new PayPalPlanCatalog(context, paypalSubscriptions, config));
        }

        private PayPalPlanCatalog PayPalPlans =>
            paypalPlans ?? throw new ApiException("PayPal subscriptions are not available.");

        /// <summary>
        /// All available topup options
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Route("options")]
        public async Task<List<TopUpProduct>> GetTopUps()
        {
            return await productService.GetTopupProducts();
        }

        /// <summary>
        /// Validates a discount code. Lemon Squeezy checkouts use codes defined in Lemon Squeezy,
        /// all other providers (Stripe, PayPal, CoinGate) use the local discount code table.
        /// </summary>
        /// <param name="code">The discount code to validate</param>
        /// <param name="isSubscription">Whether this is for a subscription purchase (optional)</param>
        /// <param name="provider">The checkout provider; without it local codes are checked first, then Lemon Squeezy</param>
        /// <returns>Discount info if valid, or IsValid=false if invalid</returns>
        [HttpGet]
        [Route("discount/validate")]
        public async Task<ActionResult<ValidatedDiscount>> ValidateDiscountCode([FromQuery] string code, [FromQuery] bool? isSubscription = null, [FromQuery] string provider = null)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return BadRequest(new ValidatedDiscount { Code = code, IsValid = false, Name = "Discount code is required" });
            }
            
            var discount = await ValidateDiscount(code, isSubscription, provider);
            if (discount == null)
            {
                return Ok(new ValidatedDiscount { Code = code, IsValid = false, Name = "Invalid or expired discount code" });
            }
            
            // Return the discount (might have IsValid=false if subscription-only and not a subscription)
            return Ok(discount);
        }

        /// <summary>
        /// The promotion to offer for new subscriptions (newest active code flagged AutoApply), or 204 when there is none.
        /// Send its code as <c>discountCode</c> with the Stripe/PayPal subscription checkout; it passes the normal validation.
        /// Lemon Squeezy checkouts do not honor local codes, so buyers routed there must not be shown promotion prices.
        /// </summary>
        /// <param name="country">Optional buyer country; 204 when only Lemon Squeezy would apply to it</param>
        /// <param name="region">Optional buyer state (ISO 3166-2 code without country prefix, e.g. "CA"); the US direct cap applies per state</param>
        [HttpGet]
        [Route("discount/auto")]
        [ProducesResponseType(typeof(AutoDiscount), 200)]
        [ProducesResponseType(204)]
        public async Task<ActionResult<AutoDiscount>> GetAutoDiscount([FromQuery] string country = null, [FromQuery] string region = null)
        {
            var code = await discountCodes.GetActiveAutoApply();
            await subscriptionRouting.RefreshAsync();
            var providers = subscriptionRouting.Capture(region).DirectProvidersFor(country);
            if (code == null || providers.Count == 0)
                return NoContent();
            return Ok(new AutoDiscount
            {
                Code = code.Code, Name = code.Name ?? code.Code, AmountType = code.AmountType, Amount = code.Amount,
                PeriodAmounts = code.PeriodAmounts is { Count: > 0 } ? new(code.PeriodAmounts) : null,
                Duration = code.Duration ?? DiscountCode.EveryRenewal, StartsAt = code.StartsAt, ExpiresAt = code.ExpiresAt,
                Providers = providers.ToList()
            });
        }

        /// <summary>
        /// Creates a payment session with stripe
        /// </summary>
        /// <param name="userId"></param>
        /// <param name="productId"></param>
        /// <param name="topupotions">Additional options</param>
        /// <returns></returns>
        [HttpPost]
        [Route("stripe")]
        public async Task<TopUpIdResponse> CreateStripeSession(string userId, string productId, [FromBody] TopUpOptions topupotions = null)
        {
            var user = await userService.GetOrCreate(userId);
            var product = await GetTopupProduct(productId, "stripe");
            if (product == null)
                throw new ApiException("Product not found");
            var fallbackCountry = await GetMatchingCountry(topupotions, false, "Stripe");
            EnsureCountryAllowed(fallbackCountry);

            var (eurPrice, coinAmount, validatedCode, validatedDiscount) = await GetPriceAndCoins(topupotions, product);
            
            // For Stripe, apply the LemonSqueezy discount code to the price directly
            if (validatedDiscount != null && validatedDiscount.IsValid)
            {
                eurPrice = validatedDiscount.CalculateDiscountedPrice(eurPrice);
                _logger.LogInformation("Applied discount code {Code} to Stripe checkout. New price: {Price}", 
                    validatedDiscount.Code, eurPrice);
            }

            var instance = await AttemptBlockFraud(topupotions, user, product, eurPrice);
            if(instance.SessionId != null)
            {
                _logger.LogInformation("Stripe session already exists for user {userId} with id {sessionId}", user.Id, instance.SessionId);
                var existingSession = await new SessionService().GetAsync(instance.SessionId);
                if (string.IsNullOrWhiteSpace(existingSession.Url))
                    throw new ApiException("The existing Stripe checkout session is no longer active. Please try again later.");
                return new TopUpIdResponse { Id = existingSession.Id, DirectLink = existingSession.Url };
            }

            if (user.Locale == null && topupotions?.UserIp != null)
                {
                    user.Locale = topupotions?.Locale;
                    user.Ip = System.Net.IPAddress.Parse(topupotions.UserIp).ToString();
                    await db.SaveChangesAsync();
                }

            var metadata = new Dictionary<string, string>() {
                { "productId", product.Id.ToString() },
                { "coinAmount", coinAmount.ToString() },
                { "fallbackCountry", fallbackCountry } };
            var options = new SessionCreateOptions
            {
                LineItems = new List<SessionLineItemOptions>
                {
                  new SessionLineItemOptions
                  {
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                      UnitAmount = (long)(eurPrice * 100),

                      Currency = product.CurrencyCode,
                      //Product=productId,
                      ProductData = new SessionLineItemPriceDataProductDataOptions()
                      {
                          Name = product.Title,
                          Description = product.Description,
                          Metadata = metadata
                      }
                    },
                    Quantity = 1,
                  },
                },
                Metadata = metadata,
                Mode = "payment",
                PaymentMethodOptions = new SessionPaymentMethodOptionsOptions
                {
                    Card = new SessionPaymentMethodOptionsCardOptions { CaptureMethod = "manual" },
                    Link = new SessionPaymentMethodOptionsLinkOptions { CaptureMethod = "manual" }
                },
                SuccessUrl = StripeSuccessUrl.WithSessionId(topupotions?.SuccessUrl ?? config["DEFAULT:SUCCESS_URL"]),
                CancelUrl = topupotions?.CancelUrl ?? config["DEFAULT:CANCEL_URL"],
                ClientReferenceId = user.ExternalId,
                CustomerEmail = topupotions?.UserEmail
            };
            var service = new SessionService();
            Session session;
            try
            {
                session = await FailRequestOnError(instance, () => service.CreateAsync(options), validatedDiscount);
            }
            catch (ApiException)
            {
                throw;
            }
            catch (Stripe.StripeException e) when (StripeErrorClassifier.IsCredentialError(e.HttpStatusCode))
            {
                PaymentMetrics.StripeCredentialErrors.Inc();
                _logger.LogCritical(
                    e,
                    "Stripe checkout session creation was rejected by Stripe credentials (HTTP {StatusCode}, Stripe code {StripeCode}, request {RequestLogUrl})",
                    e.HttpStatusCode,
                    e.StripeError?.Code,
                    e.StripeError?.RequestLogUrl);
                throw new ApiException(StripeErrorClassifier.UserMessage);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Stripe checkout session could not be created");
                throw new ApiException("Stripe payment is temporarily unavailable. Please try again later.");
            }
            instance.SessionId = session.Id;
            await db.SaveChangesAsync();

            return new TopUpIdResponse { Id = session.Id, DirctLink = session.Url };
        }

        /// <summary>
        /// Opened checkouts (with a provider session) a buyer may have within 10 minutes; the next one is refused.
        /// Allows comparing tiers, durations and card vs PayPal.
        /// </summary>
        public const int MaxOpenedCheckoutsPer10Minutes = 4;
        /// <summary>Opened checkouts within 10 hours after which more are refused (coarse card testing backstop)</summary>
        public const int MaxOpenedCheckoutsPer10Hours = 10;
        /// <summary>Opened checkouts within 10 hours after which more are refused when they come from fewer than <see cref="FewIps"/> IPs</summary>
        public const int MaxOpenedCheckoutsFewIpsPer10Hours = 8;
        private const int FewIps = 3;

        /// <summary>
        /// Runs the provider call that opens a checkout; when it throws the request is marked FAILED, so it
        /// neither counts toward the anti-fraud limits nor gets reused. A local <paramref name="discount"/> is redeemed
        /// for this new checkout and released again when it fails (see <see cref="WithRedemption{T}"/>).
        /// </summary>
        private async Task<T> FailRequestOnError<T>(PaymentRequest request, Func<Task<T>> openCheckout, ValidatedDiscount discount = null)
        {
            try
            {
                return await WithRedemption(discount, openCheckout);
            }
            catch
            {
                request.State = PaymentRequest.Status.FAILED;
                await db.SaveChangesAsync();
                throw;
            }
        }

        /// <summary>
        /// Counts one use of a local code for a newly opened checkout and gives it back when opening fails.
        /// Validation only checks availability; counting here (after a matching open checkout was reused and right
        /// before the provider call) keeps reloads and failed provider calls from using the code up.
        /// The conditional update in <see cref="DiscountCodeService.Redeem"/> keeps concurrent checkouts within the cap.
        /// </summary>
        private async Task<T> WithRedemption<T>(ValidatedDiscount discount, Func<Task<T>> openCheckout)
        {
            if (!IsLocalDiscount(discount))
                return await openCheckout();
            if (!await discountCodes.Redeem(discount.Code))
                throw new ApiException("This discount code has been used up");
            try
            {
                return await openCheckout();
            }
            catch
            {
                await ReleaseQuietly(discount.Code);
                throw;
            }
        }

        /// <summary>A failing release must not replace the provider error; the use then stays counted (an over-count).</summary>
        private async Task ReleaseQuietly(string code)
        {
            try
            {
                await discountCodes.Release(code);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Could not give back a use of discount code {Code} after a failed checkout", code);
            }
        }

        /// <param name="recurringAmount">Subscriptions: the renewal price when it differs from <paramref name="eurPrice"/></param>
        /// <param name="country">Subscriptions: the country the price was made for (its VAT for direct sales)</param>
        /// <param name="managedPayments">Subscriptions: sold through Stripe Managed Payments; only checkouts of the same mode are reused</param>
        /// <param name="region">Subscriptions: the normalized checkout state; only checkouts of the same state are reused</param>
        private async Task<PaymentRequest> AttemptBlockFraud(TopUpOptions topupotions, User user, TopUpProduct product, decimal eurPrice, string provider = null, decimal? recurringAmount = null, string country = null, bool managedPayments = false, string region = null)
        {
            PaymentRequest request = null;
            request = await transactionService.WithTransactionAsync<PaymentRequest>(async (transaction, owns) =>
            {
            if (!System.Net.IPAddress.TryParse(topupotions.UserIp, out var userIp))
                throw new ApiException("Invalid user IP");
            // check existing requests 
            var minTime = DateTime.UtcNow.AddHours(-10);
            var existingRequests = await db.PaymentRequests
                .Where(r => (r.User.Id == user.Id || r.CreateOnIp == userIp) && r.CreatedAt > minTime)
                .Where(r => r.State >= PaymentRequest.Status.CREATED && r.State < PaymentRequest.Status.PAID)
                // a PayPal extension of an existing subscription is no checkout: never reused for one, not counted
                .Where(r => r.ExtendsSubscriptionId == null)
                // only opened checkouts count: a request whose provider session was never created (the provider failed) is no attempt to pay
                .Where(r => r.SessionId != null)
                .Include(r => r.User).Include(r => r.ProductId)
                .ToListAsync();
            // Only a checkout of the same prices is reused: one opened with another (or without a) discount code charges other prices,
            // one opened for another country contains another VAT (or none, Managed Payments) even if the amount happens to match,
            // and a direct and a Managed Payments checkout of the same country (US: no VAT) are never mixed up.
            var match = existingRequests.FirstOrDefault(r => r.User.Id == user.Id && r.ProductId.Id == product.Id && r.State < PaymentRequest.Status.PAID && r.CreatedAt > DateTime.UtcNow.AddMinutes(-10) && r.SessionId != null
                && r.Provider == (provider ?? product.ProviderSlug) && r.Amount == eurPrice && r.RecurringAmount == recurringAmount && r.Country == country
                && r.ManagedPayments == managedPayments && r.CheckoutRegion == region);
            if (match != null)
                return match; // already existing request, return it, nothing new is created so no limit applies

            if (existingRequests.Count(r => r.CreatedAt >= DateTime.UtcNow.AddMinutes(-10)) >= MaxOpenedCheckoutsPer10Minutes)
                throw new ApiException("Too many payment requests from you, please try again later");
            if (existingRequests.Count > MaxOpenedCheckoutsPer10Hours || existingRequests.Count > MaxOpenedCheckoutsFewIpsPer10Hours && existingRequests.Select(e => e.CreateOnIp).Distinct().Count() < FewIps)
                throw new ApiException($"Too many payment requests from you, please ask for support on discord or email support@coflnet.com with {topupotions?.Fingerprint?.Substring(0, 5)}");

            request = new PaymentRequest()
            {
                User = user,
                ProductId = db.TopUpProducts.Find(product.Id),
                CreatedAt = DateTime.UtcNow,
                State = PaymentRequest.Status.CREATED,
                Amount = eurPrice,
                RecurringAmount = recurringAmount,
                Country = country,
                CheckoutRegion = region,
                ManagedPayments = managedPayments,
                CreateOnIp = userIp,
                DeviceFingerprint = topupotions.Fingerprint,
                Locale = topupotions?.Locale,
                Provider = provider ?? product.ProviderSlug
            };
                db.Add(request);
                await db.SaveChangesAsync();
                _logger.LogInformation("Created payment request {requestId} for user {userId}, existing {existingCount}", request.Id, user.Id, existingRequests.Count);
                return request;
            });
            return request;
        }


        /// <summary>
        /// Creates a payment session with paypal
        /// </summary>
        /// <param name="userId"></param>
        /// <param name="productId"></param>
        /// <param name="options">Additional options</param>
        /// <returns></returns>
        [HttpPost]
        [Route("paypal")]
        public async Task<TopUpIdResponse> CreatePayPal(string userId, string productId, [FromBody] TopUpOptions options = null)
        {
            var user = await userService.GetOrCreate(userId);
            if (user.Ip == null)
            {
                user.Ip = options.UserIp;
                await db.SaveChangesAsync();
            }
            var product = await GetTopupProduct(productId, "paypal");
            // the payer country is only known after approval (checked again in the callback), reject known signals early
            EnsureCountryAllowed(options?.Country);
            EnsureCountryAllowed(await ipCountryLookup.GetCountry(options?.UserIp));
            var (eurPrice, coinAmount, validatedCode, validatedDiscount) = await GetPriceAndCoins(options, product);
            
            // For PayPal, apply the LemonSqueezy discount code to the price directly
            if (validatedDiscount != null && validatedDiscount.IsValid)
            {
                eurPrice = validatedDiscount.CalculateDiscountedPrice(eurPrice);
                _logger.LogInformation("Applied discount code {Code} to PayPal checkout. New price: {Price}", 
                    validatedDiscount.Code, eurPrice);
            }
            
            var moneyValue = new Money() { CurrencyCode = product.CurrencyCode, Value = eurPrice.ToString("0.##", CultureInfo.InvariantCulture) };
            var order = new OrderRequest()
            {
                CheckoutPaymentIntent = "CAPTURE",
                PurchaseUnits = new List<PurchaseUnitRequest>()
                {
                    new PurchaseUnitRequest()
                    {
                        AmountWithBreakdown = new AmountWithBreakdown()
                        {
                            CurrencyCode = product.CurrencyCode,
                            Value = moneyValue.Value,
                            AmountBreakdown = new AmountBreakdown()
                            {
                                ItemTotal = moneyValue
                            }
                        },
                        CustomId = product.Id.ToString() + ";" + coinAmount.ToString("0.##", CultureInfo.InvariantCulture) + ";" + user.ExternalId,
                        ReferenceId = user.ExternalId,
                        Description = product.Title,
                        Items = new List<Item>(){
                            new Item(){
                                Description = product.Description,
                                Name =  product.Title,
                                Quantity = "1",
                                UnitAmount = moneyValue,

                            }
                        },
                    }
                },
                ApplicationContext = new ApplicationContext()
                {
                    ReturnUrl = options?.SuccessUrl ?? config["DEFAULT:SUCCESS_URL"],
                    CancelUrl = options?.CancelUrl ?? config["DEFAULT:CANCEL_URL"]
                },
                Payer = new Payer()
                {
                    Email = options?.UserEmail
                }
            };


            // Call API with your client and get a response for your call
            var request = new OrdersCreateRequest();
            request.Prefer("return=representation");
            request.RequestBody(order);
            var response = await WithRedemption(validatedDiscount, () => paypalClient.Execute(request));
            var statusCode = response.StatusCode;
            var result = response.Result<PayPalCheckoutSdk.Orders.Order>();
            Console.WriteLine("Status: {0}", result.Status);
            Console.WriteLine("Order Id: {0}", result.Id);
            Console.WriteLine("Intent: {0}", result.CheckoutPaymentIntent);
            Console.WriteLine("Links:");
            foreach (LinkDescription link in result.Links)
            {
                Console.WriteLine("\t{0}: {1}\tCall Type: {2}", link.Rel, link.Href, link.Method);
            }
            // The callback only captures and credits orders that match a request created here.
            // Anyone can create orders against our merchant account with the public client id,
            // so the order itself (amount, custom_id) must never be trusted on its own.
            db.PaymentRequests.Add(new PaymentRequest()
            {
                User = user,
                ProductId = db.TopUpProducts.Find(product.Id),
                Provider = "paypal",
                SessionId = result.Id,
                Amount = decimal.Parse(moneyValue.Value, CultureInfo.InvariantCulture),
                CoinAmount = coinAmount,
                State = PaymentRequest.Status.CREATED,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CreateOnIp = System.Net.IPAddress.TryParse(options?.UserIp, out var createdOnIp) ? createdOnIp : null,
                Locale = options?.Locale,
                DeviceFingerprint = options?.Fingerprint
            });
            await db.SaveChangesAsync();

            return new TopUpIdResponse()
            {
                DirctLink = result.Links.Where(l => l.Rel == "approve").FirstOrDefault().Href,
                Id = result.Id
            };
        }

        [HttpPost]
        [Route("lemonsqueezy")]
        public async Task<TopUpIdResponse> CreateLemonSqueezy(string userId, string productId, [FromBody] TopUpOptions options = null)
        {
            var user = await userService.GetOrCreate(userId);
            TopUpProduct product = await GetTopupProduct(productId, "lemonsqueezy");
            var (eurPrice, coinAmount, validatedCode, validatedDiscount) = await GetPriceAndCoins(options, product, isSubscription: false, checkoutProvider: SubscriptionProviders.LemonSqueezy);
            var variantId = config["LEMONSQUEEZY:VARIANT_ID"];
            // For LemonSqueezy, pass the discount code to their checkout (they apply it)
            return await lemonSqueezyService.SetupPayment(options, user, product, eurPrice, coinAmount, variantId, false, validatedDiscount);
        }
        [HttpPost]
        [Route("lemonsqueezy/subscribe")]
        public async Task<TopUpIdResponse> LemonSqueezySubscribe(string userId, string productId, [FromBody] TopUpOptions options = null)
        {
            var user = await userService.GetOrCreate(userId);
            var product = await productService.GetTopupProduct(productId);

            Console.WriteLine(JsonConvert.SerializeObject(product));
            if (!product.Type.HasFlag(Product.ProductType.SERVICE))
                throw new ApiException("Product is not a service, can't be subscribed to");
            await EnsureNoRenewingGooglePlay(userId, product);
            await subscriptionRouting.RefreshAsync();
            EnsureLemonSqueezySubscriptionAllowed(options?.Country, options?.Region);
            var (eurPrice, coinAmount, validatedCode, validatedDiscount) = await GetPriceAndCoins(options, product, isSubscription: true, checkoutProvider: SubscriptionProviders.LemonSqueezy);
            
            // Handle trial options - validate user hasn't already used trial for this product
            bool enableTrial = product.SlotCount == 0 && (options?.EnableTrial ?? false);
            int trialLengthDays = Math.Min(Math.Max(options?.TrialLengthDays ?? 3, 1), 3); // Cap at 3 days
            
            if (enableTrial)
            {
                // Check if user has already used trial for this product
                var hasUsedTrial = await lemonSqueezyService.HasUserUsedTrialAsync(userId, product.Id);
                if (hasUsedTrial)
                {
                    _logger.LogInformation("User {UserId} has already used trial for product {ProductId}, disabling trial", userId, product.Id);
                    enableTrial = false;
                }
            }
            
            // Use smart variant selection - prioritize trial preference, then best price match
            // This allows using variants without trial for PayPal (workaround for LemonSqueezy bug)
            var (variantId, effectiveEnableTrial) = await lemonSqueezyService.SelectCheckoutVariantAsync(product, eurPrice, enableTrial);
            enableTrial = effectiveEnableTrial;

            // For LemonSqueezy subscriptions, pass the discount code and trial options to their checkout
            return await lemonSqueezyService.SetupPayment(options, user, product, eurPrice, coinAmount, variantId, true, validatedDiscount, enableTrial:enableTrial, trialLengthDays);
        }

        /// <summary>
        /// Creates a cryptocurrency payment session with CoinGate
        /// </summary>
        /// <param name="userId">The user ID</param>
        /// <param name="productId">The product ID to purchase</param>
        /// <param name="options">Additional topup options</param>
        /// <returns>Payment session with redirect URL</returns>
        [HttpPost]
        [Route("coingate")]
        public async Task<TopUpIdResponse> CreateCoinGate(string userId, string productId, [FromBody] TopUpOptions options = null)
        {
            var user = await userService.GetOrCreate(userId);
            var product = await GetTopupProduct(productId, "coingate");
            
            var (eurPrice, coinAmount, validatedCode, validatedDiscount) = await GetPriceAndCoins(options, product);

            var country = await GetMatchingCountry(options, true, "Crypto");
            EnsureCountryAllowed(country);
            if (!CallbackController.DoWeAcceptCoinGateFrom(country, coinAmount))
                throw new ApiException($"We are sorry but we can not sell crypto to your country ({country}) at this time");
            if (user.Country != country)
            {
                user.Country = country;
                await db.SaveChangesAsync();
            }
            
            // Apply discount to the price if provided
            if (validatedDiscount != null && validatedDiscount.IsValid)
            {
                eurPrice = validatedDiscount.CalculateDiscountedPrice(eurPrice);
                _logger.LogInformation("Applied discount code {Code} to CoinGate checkout. New price: {Price}", 
                    validatedDiscount.Code, eurPrice);
            }

            if (user.Locale == null && options?.UserIp != null)
            {
                user.Locale = options?.Locale;
                user.Ip = System.Net.IPAddress.Parse(options.UserIp).ToString();
                await db.SaveChangesAsync();
            }

            _logger.LogInformation("Creating CoinGate payment for user {UserId} product {ProductId} amount {Amount}", 
                user.ExternalId, productId, eurPrice);

            return await WithRedemption(validatedDiscount, () => coinGateService.CreateOrder(user, product, eurPrice, coinAmount, options));
        }

        private static void EnsureCountryAllowed(string country)
        {
            if (SalesRestrictions.IsBlockedForDirectProviders(country))
                throw new ApiException(SalesRestrictions.DirectProviderBlockedMessage(country.Trim().ToUpperInvariant()));
        }

        private async Task<string> GetMatchingCountry(TopUpOptions options, bool requireExplicit, string paymentMethod)
        {
            var country = options?.Country?.Trim().ToUpperInvariant();
            if (!requireExplicit && string.IsNullOrWhiteSpace(country))
                country = options?.Locale?.Split(',').FirstOrDefault()?.Split('-').LastOrDefault()?.ToUpperInvariant();
            if (country?.Length != 2)
                throw new ApiException($"Please select your country before using {paymentMethod.ToLowerInvariant()} payments.");

            var ipCountry = await ipCountryLookup.GetCountry(options?.UserIp);
            if (ipCountry == null)
                throw new ApiException($"We could not verify your country from your IP address. {paymentMethod} payments are unavailable.");
            if (country != ipCountry)
                throw new ApiException($"Your selected country ({country}) does not match your IP country ({ipCountry}). {paymentMethod} payments require both countries to match.");
            return country;
        }

        private async Task<TopUpProduct> GetTopupProduct(string productId, string provider)
        {
            var product = await productService.GetTopupProduct(productId);
            if (product.ProviderSlug != provider)
                throw new ApiException("Product is not purchaseable via this provider");
            // readonly copy
            return new(product);
        }

        /// <summary>
        /// One rule for the validation endpoint and the checkouts: Lemon Squeezy checkouts use Lemon Squeezy codes;
        /// everything else uses local codes first. One-time checkouts (and callers that name no provider) fall back to
        /// Lemon Squeezy codes while they are still answered there; direct subscriptions only accept local codes,
        /// because Lemon Squeezy's durations can not be applied to a Stripe/PayPal subscription price.
        /// </summary>
        private async Task<ValidatedDiscount> ValidateDiscount(string code, bool? isSubscription, string provider)
        {
            if (provider == SubscriptionProviders.LemonSqueezy)
                return await lemonSqueezyService.ValidateDiscountCodeAsync(code, isSubscription);
            var local = await discountCodes.Validate(code, isSubscription ?? false);
            if (local != null || isSubscription == true && provider != null)
                return local;
            return await lemonSqueezyService.ValidateDiscountCodeAsync(code, isSubscription);
        }

        private static bool IsLocalDiscount(ValidatedDiscount discount) => discount?.Id?.StartsWith("local-") == true;

        private async Task<(decimal eurPrice, decimal coinAmount, CreatorCode validatedCode, ValidatedDiscount validatedDiscount)> GetPriceAndCoins(TopUpOptions options, TopUpProduct product, bool isSubscription = false, string checkoutProvider = null)
        {
            decimal eurPrice = product.Price;
            decimal coinAmount = product.Cost;
            CreatorCode validatedCode = null;
            ValidatedDiscount validatedDiscount = null;

            // Validate and apply creator code discount if provided
            if (!string.IsNullOrWhiteSpace(options?.CreatorCode))
            {
                validatedCode = await creatorCodeService.ValidateCreatorCodeAsync(options.CreatorCode);
                if (validatedCode == null)
                {
                    throw new ApiException("Invalid or expired creator code");
                }

                // Apply discount to the base price
                var discount = Math.Round(eurPrice * validatedCode.DiscountPercent / 100, 2);
                eurPrice -= discount;
                
                _logger.LogInformation("Applied creator code {CreatorCode} with {DiscountPercent}% discount to product {ProductSlug}. Original price: {OriginalPrice}, Discounted price: {DiscountedPrice}",
                    validatedCode.Code, validatedCode.DiscountPercent, product.Slug, product.Price, eurPrice);
            }

            // Lemon Squeezy validates and applies its own codes in its checkout; Stripe/PayPal/CoinGate use local codes we apply ourselves
            if (!string.IsNullOrWhiteSpace(options?.DiscountCode))
            {
                validatedDiscount = await ValidateDiscount(options.DiscountCode, isSubscription, checkoutProvider ?? product.ProviderSlug);
                if (validatedDiscount == null || !validatedDiscount.IsValid)
                {
                    var errorMessage = validatedDiscount?.Name ?? "Invalid or expired discount code";
                    if (validatedDiscount?.IsSubscriptionOnly == true && !isSubscription)
                    {
                        errorMessage = "This discount code is only valid for subscriptions";
                    }
                    throw new ApiException(errorMessage);
                }
                
                _logger.LogInformation("Validated discount code {Code} ({Type}: {Amount}, SubscriptionOnly: {SubOnly})", 
                    validatedDiscount.Code, validatedDiscount.AmountType, validatedDiscount.Amount, validatedDiscount.IsSubscriptionOnly);
            }

            // Apply custom coin amount if specified
            if ((options?.TopUpAmount ?? 0) > 0)
            {
                var targetCoins = options.TopUpAmount;
                if (targetCoins < product.Cost)
                    throw new ApiException($"The topUpAmount has to be bigger than the cost of product {product.Slug} ({product.Cost.ToString("0,##")})");
                
                // Scale the price based on the coin amount (after discount has been applied)
                eurPrice = Math.Round(eurPrice * targetCoins / product.Cost, 2);
                coinAmount = targetCoins;
                
                // format with dot as thousands seperator
                product.Title = product.Title.Replace(".", ",").Replace(product.Cost.ToString("0,##"), targetCoins.ToString("0,##"));
            }

            return (eurPrice, coinAmount, validatedCode, validatedDiscount);
        }

        /// <summary>
        /// Creates a custom topup that is instantly credited
        /// </summary>
        /// <param name="userId"></param>
        /// <param name="topUp"></param>
        /// <returns></returns>
        [HttpPost]
        [Route("custom")]
        public async Task<TopUpIdResponse> CreateCustom(string userId, CustomTopUp topUp)
        {
            var user = await userService.GetOrCreate(userId);
            var product = await productService.GetTopupProduct(topUp.ProductId);
            if (topUp.Amount > product.Cost)
                throw new ApiException($"The requested amount is larger than the maximum allowed of {product.Cost}");
            await transactionService.AddCustomTopUp(userId, topUp);
            return null;
        }


        /// <summary>
        /// Compensates users of a service for something
        /// </summary>
        /// <param name="details"></param>
        /// <returns></returns>
        [HttpPost]
        [Route("compensate")]
        public async Task<(int, int)> Compensate(Compensation details)
        {
            var product = await productService.GetTopupProduct("compensation");
            var eurPrice = product.Price;
            if (details.When == default)
                details.When = DateTime.UtcNow;
            var users = await userService.GetUsersOwning(details.ProductId, details.When);
            var failedCount = 0;
            foreach (var item in users)
            {
                try
                {
                    await transactionService.CreateTransactionInTransaction(product, item, details.Amount, details.Reference);
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "topup already existant for user");
                    failedCount++;
                }
            }
            return (users.Count(), failedCount);
        }
    }
}
