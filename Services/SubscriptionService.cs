using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.LemonSqueezy;
using Coflnet.Payments.Services.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Coflnet.Payments.Services;

public partial class SubscriptionService
{
    private TransactionService transactionService;
    private UserService userService;
    private ProductService productService;
    private ILogger<SubscriptionService> logger;
    private readonly SubscriptionTax tax;
    private PaymentContext context;
    private LemonSqueezyService lemonSqueezyService;
    private readonly IReadOnlyDictionary<string, ISubscriptionProvider> providers;
    private readonly IStripeSubscriptionGateway stripe;
    private readonly IPayPalSubscriptionApi paypal;
    private readonly PayPalPlanCatalog paypalPlans;
    private readonly SubscriptionRenewalPlans renewalPlans;
    private readonly PlanLines planLines;
    private readonly TimeSpan extensionBookingWindow;
    private readonly bool extensionsEnabled;
    private readonly bool termSwitchEnabled;

    /// <summary>
    /// Represents a service for managing subscriptions.
    /// </summary>
    /// <param name="logger">The logger instance for logging.</param>
    /// <param name="transactionService">The transaction service for managing transactions.</param>
    /// <param name="userService">The user service for managing users.</param>
    /// <param name="productService">The product service for managing products.</param>
    /// <param name="context"></param>
    /// <param name="lemonSqueezyService"></param>
    /// <param name="stripe">Stripe Billing API, null when Stripe subscriptions are not used</param>
    /// <param name="paypal">PayPal Subscriptions API, null when PayPal subscriptions are not used</param>
    /// <param name="paypalPlans">PayPal plans created per product; defaults to one without a config override</param>
    /// <param name="tax">VAT rates for direct sales; without it direct subscriptions can not be priced (plan switches fail)</param>
    /// <param name="renewalPlans">The 4-week plans 13 and 52 week subscriptions continue as; defaults to one without a config override</param>
    /// <param name="config">SUBSCRIPTIONS:EXTENSIONS_ENABLED: whether one more 13/52 week term can be booked (default false);
    /// SUBSCRIPTIONS:EXTENSION_BOOKING_WINDOW_DAYS: how long before the term ends it can be booked (default 60);
    /// SUBSCRIPTIONS:TERM_SWITCH_ENABLED: whether a running subscription can switch to a longer term (default true);
    /// SUBSCRIPTIONS:SEPARATE_PLAN_GROUPS: product lines plans never switch or renew across (<see cref="PlanLines"/>)</param>
    /// <param name="googlePlay">Google Play Android Publisher API</param>
    public SubscriptionService(
        ILogger<SubscriptionService> logger,
        TransactionService transactionService,
        UserService userService,
        ProductService productService,
        PaymentContext context,
        LemonSqueezyService lemonSqueezyService,
        IStripeSubscriptionGateway stripe = null,
        IPayPalSubscriptionApi paypal = null,
        PayPalPlanCatalog paypalPlans = null,
        SubscriptionTax tax = null,
        SubscriptionRenewalPlans renewalPlans = null,
        Microsoft.Extensions.Configuration.IConfiguration config = null,
        IGooglePlayPublisher googlePlay = null)
    {
        this.googlePlay = googlePlay;
        googlePlayConfig = config?.GetSection("GOOGLEPAY");
        googlePlaySaleOffers = new(ReadGooglePlaySaleOffers);
        extensionsEnabled = string.Equals(config?["SUBSCRIPTIONS:EXTENSIONS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase);
        termSwitchEnabled = !string.Equals(config?["SUBSCRIPTIONS:TERM_SWITCH_ENABLED"], "false", StringComparison.OrdinalIgnoreCase);
        extensionBookingWindow = TimeSpan.FromDays(int.TryParse(config?["SUBSCRIPTIONS:EXTENSION_BOOKING_WINDOW_DAYS"], out var days) && days > 0
            ? days : DefaultExtensionBookingWindowDays);
        this.tax = tax;
        planLines = PlanLines.From(config);
        this.renewalPlans = renewalPlans ?? new SubscriptionRenewalPlans(context, config);
        this.paypalPlans = paypalPlans ?? (paypal == null ? null : new PayPalPlanCatalog(context, paypal, null));
        this.logger = logger;
        this.transactionService = transactionService;
        this.userService = userService;
        this.productService = productService;
        this.context = context;
        this.lemonSqueezyService = lemonSqueezyService;
        this.stripe = stripe;
        this.paypal = paypal;
        providers = new ISubscriptionProvider[]
        {
            new LemonSqueezyProvider(this), new StripeProvider(this), new PayPalProvider(this), new GooglePlayProvider(this)
        }.ToDictionary(p => p.Slug);
    }

    internal async Task<IEnumerable<UserSubscription>> GetUserSubscriptions(string userId)
    {
        var all = await context.Subscriptions
            .Where(s => s.User.ExternalId == userId)
            .Include(s => s.Product).Include(s => s.RenewalProduct).ToListAsync();
        var dupplicate = all.GroupBy(s => (SubscriptionProviders.Normalize(s.ProviderSlug), s.ExternalId)).Where(s => s.Count() > 1).FirstOrDefault()?.OrderByDescending(f => f.UpdatedAt).Skip(1).FirstOrDefault();
        if( dupplicate != null)
        {
            logger.LogWarning("Found duplicate subscription {subscriptionId} for user {userId}, removing", dupplicate.ExternalId, userId);
            context.Subscriptions.Remove(dupplicate);
            await context.SaveChangesAsync();
        }
        foreach (var subscription in all)
        {
            DescribeCapabilities(subscription);
            await DescribeTerms(subscription);
        }
        return all.OrderByDescending(s => s.UpdatedAt);
    }

    public Task UpdateSubscription(Webhook webhook) => WithSubscriptionLock(webhook.Data.Id, async () =>
    {
        await UpdateSubscriptionLocked(webhook);
        return true;
    });

    private async Task UpdateSubscriptionLocked(Webhook webhook)
    {
        if (webhook?.Data?.Attributes == null)
        {
            logger.LogWarning("Ignoring malformed Lemon Squeezy subscription webhook without data attributes");
            return;
        }

        var customData = webhook.Meta?.CustomData;
        var userId = customData?.UserId;
        var subscription = await context.Subscriptions
            .Include(s => s.User).Include(s => s.Product).ThenInclude(p => p.Groups)
            .Where(s => s.ExternalId == webhook.Data.Id)
            .OrderByDescending(s => s.UpdatedAt).FirstOrDefaultAsync();
        TopUpProduct product = null;
        if (subscription != null)
        {
            if (userId != null && userId != subscription.User.ExternalId)
                throw new ApiException("Subscription owner does not match the webhook.");
            userId = subscription.User.ExternalId;
            if (webhook.Data.Attributes.VariantId > 0 && lemonSqueezyService.SubscriptionVariants.Count > 0)
            {
                var remote = await lemonSqueezyService.GetSubscription(subscription.ExternalId);
                await SynchronizePlan(subscription, remote);
                webhook = new Webhook(webhook.Meta, remote);
            }
            product = await context.TopUpProducts.FindAsync(subscription.Product.Id);
        }
        else if (!string.IsNullOrWhiteSpace(userId) && customData.ProductId != 0)
            product = await context.TopUpProducts.FindAsync(customData.ProductId);

        if (string.IsNullOrWhiteSpace(userId) || product == null)
        {
            logger.LogWarning(
                "Unable to resolve user/product for Lemon Squeezy subscription {SubscriptionId}; ignoring {EventName}",
                webhook.Data.Id,
                webhook.Meta?.EventName);
            return;
        }

        subscription ??= await CreateLemonSqueezySubscription(webhook, userId, product);
        ApplyLemonSqueezyState(subscription, webhook.Data);
        var attributes = webhook.Data.Attributes;

        // Handle trial subscription: grant access for trial period but don't credit coins
        if (attributes.Status == "on_trial" && attributes.TrialEndsAt.HasValue)
        {
            await HandleTrialSubscription(webhook, subscription, product, userId);
        }
        // Handle PayPal subscriptions: PayPal doesn't send subscription_payment_success webhooks when order is created
        // so we need to treat subscription_created with PayPal payment processor as a payment event
        else if (customData != null
            && webhook.Meta?.EventName == "subscription_created" 
            && attributes.Status == "active" 
            && attributes.PaymentProcessor?.Equals("paypal", StringComparison.OrdinalIgnoreCase) == true)
        {
            logger.LogInformation("PayPal subscription created for user {UserId} product {ProductId}, treating as payment", 
                userId, product.Id);
            await TryExtendSubscription(webhook, new CustomData(userId, product.Id, decimal.ToInt64(product.Cost), "True"));
        }
        
        await context.SaveChangesAsync();

    }

    /// <summary>
    /// Records a Lemon Squeezy subscription first seen in this webhook (saved at once, see <see cref="GetOrCreateSubscriptionAsync"/>)
    /// </summary>
    private async Task<UserSubscription> CreateLemonSqueezySubscription(Webhook webhook, string userId, TopUpProduct product)
    {
        var subscription = new UserSubscription
        {
            User = await userService.GetOrCreate(userId),
            Product = product,
            ProviderSlug = SubscriptionProviders.LemonSqueezy,
            // Existing rows without a variant are baselined by SynchronizePlan, which first checks it is not another plan's.
            ProviderVariantId = webhook.Data.Attributes.VariantId > 0 ? webhook.Data.Attributes.VariantId : null
        };
        ApplyLemonSqueezyState(subscription, webhook.Data);
        return await GetOrCreateSubscriptionAsync(subscription);
    }

    private static void ApplyLemonSqueezyState(UserSubscription subscription, Data data)
    {
        var attributes = data.Attributes;
        if (attributes.RenewsAt.HasValue)
            subscription.RenewsAt = attributes.RenewsAt.Value;
        subscription.UpdatedAt = attributes.UpdatedAt;
        subscription.Status = attributes.Status;
        subscription.CreatedAt = attributes.CreatedAt;
        subscription.EndsAt = attributes.EndsAt;
        subscription.ExternalCustomerId = attributes.CustomerId.ToString();
        subscription.ExternalId = data.Id;
        subscription.TrialEndsAt = attributes.TrialEndsAt;
    }

    /// <summary>
    /// Handle trial subscription - grant access for trial period without crediting coins
    /// </summary>
    private async Task HandleTrialSubscription(Webhook webhook, UserSubscription subscription, TopUpProduct product, string userId)
    {
        var attributes = webhook.Data.Attributes;
        var trialEndDate = attributes.TrialEndsAt.Value;
        
        // Record trial usage to prevent multiple trials
        await lemonSqueezyService.RecordTrialUsageAsync(userId, product.Id, webhook.Data.Id);
        subscription.TrialUsedAt = DateTime.UtcNow;
        
        // Check if we've already granted trial access for this subscription
        var trialReferenceId = $"trial-{webhook.Data.Id}";
        var existingOwnership = await context.OwnerShips
            .Where(o => o.User.ExternalId == userId && o.Product.Slug == product.Slug)
            .FirstOrDefaultAsync();

        if (existingOwnership != null)
        {
            // Check if already extended by this trial
            var trialTransaction = await context.FiniteTransactions
                .Where(t => t.Reference == trialReferenceId)
                .FirstOrDefaultAsync();
            
            if (trialTransaction != null)
            {
                logger.LogInformation("Trial access already granted for user {UserId} product {ProductId}", userId, product.Id);
                return;
            }
            
            // Extend existing ownership to trial end date if trial extends beyond current expiry
            if (existingOwnership.Expires < trialEndDate)
            {
                existingOwnership.Expires = trialEndDate;
                logger.LogInformation("Extended existing ownership for user {UserId} product {ProductId} to trial end {TrialEnd}", 
                    userId, product.Id, trialEndDate);
            }
        }
        else
        {
            // Create new ownership for trial period
            var user = await userService.GetOrCreate(userId);
            // Look for product by slug in both Products and TopUpProducts (with SERVICE type)
            Product serviceProduct = await context.Products.Where(p => p.Slug == product.Slug).FirstOrDefaultAsync();
            if (serviceProduct == null)
            {
                // TopUpProduct with SERVICE type can also be used for ownership
                serviceProduct = await context.TopUpProducts.Where(p => p.Slug == product.Slug && p.Type.HasFlag(Product.ProductType.SERVICE)).FirstOrDefaultAsync();
            }
            if (serviceProduct == null)
            {
                logger.LogWarning("Could not find service product for trial slug {ProductSlug}", product.Slug);
                return;
            }
            
            var ownership = new OwnerShip
            {
                User = user,
                Product = serviceProduct,
                Expires = trialEndDate
            };
            context.OwnerShips.Add(ownership);
            logger.LogInformation("Created trial ownership for user {UserId} product {ProductSlug} until {TrialEnd}", 
                userId, product.Slug, trialEndDate);
        }

        // Record a $0 transaction for audit trail (no coins credited)
        try
        {
            var revertProduct = await productService.GetProduct("revert");
            var user = await userService.GetOrCreate(userId);
            var transaction = new FiniteTransaction
            {
                User = user,
                Product = revertProduct,
                Amount = 0,
                Reference = trialReferenceId,
                Timestamp = DateTime.UtcNow
            };
            context.FiniteTransactions.Add(transaction);
            logger.LogInformation("Recorded trial transaction for user {UserId} product {ProductId}", userId, product.Id);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not record trial transaction, continuing");
        }
    }

    internal Task<CustomData> PaymentReceived(Webhook data) =>
        WithSubscriptionLock(data.Data.Attributes.SubscriptionId.ToString(), () => PaymentReceivedLocked(data));

    private async Task<CustomData> PaymentReceivedLocked(Webhook data)
    {
        var effectiveCustomData = await ResolvePaymentCustomData(data);
        if (await context.RefundedSubscriptionInvoices.AnyAsync(i => i.InvoiceId == data.Data.Id))
            return new CustomData(effectiveCustomData.UserId, effectiveCustomData.ProductId, 0,
                effectiveCustomData.IsSubscription, effectiveCustomData.CreatorCode);

        // For PayPal subscriptions with billing_reason "initial", check if we've already credited
        // via subscription_created (PayPal doesn't always send subscription_payment_success reliably,
        // but when it does, we shouldn't double-credit)
        var billingReason = data.Data.Attributes.BillingReason;
        if (billingReason?.Equals("initial", StringComparison.OrdinalIgnoreCase) == true)
        {
            var subscriptionId = data.Data.Attributes.SubscriptionId.ToString();
            var subscription = await context.Subscriptions.Where(s => s.ExternalId == subscriptionId).FirstOrDefaultAsync();
            
            // Check if this is a PayPal subscription that was already credited via subscription_created
            if (subscription != null)
            {
                // Look for existing transaction from subscription_created using the subscription's created_at date
                var createdDate = subscription.CreatedAt.Date.ToString("yyyy-MM-dd");
                var existingReference = subscriptionId + createdDate;
                var existingTransaction = await context.FiniteTransactions
                    .Where(t => t.Reference == existingReference || t.Reference == existingReference + "-topup")
                    .FirstOrDefaultAsync();
                
                if (existingTransaction != null)
                {
                    logger.LogInformation("Initial payment for subscription {SubscriptionId} was already credited via subscription_created, skipping duplicate from subscription_payment_success", 
                        subscriptionId);
                    return effectiveCustomData;
                }
            }
        }
        
        if (!string.Equals(billingReason, "updated", StringComparison.OrdinalIgnoreCase))
            await TryExtendSubscription(data, effectiveCustomData);
        else
        {
            // Prorations are separate invoices, not another full service purchase.
            // Keep a zero-coin receipt so duplicate paid/recovered events are idempotent.
            await transactionService.WithTransactionAsync(async (_, _) =>
            {
                var marker = await productService.GetProduct("revert");
                await transactionService.CreateTransaction(marker, await userService.GetOrCreate(effectiveCustomData.UserId),
                    0, "ls-invoice-" + data.Data.Id);
            });
            effectiveCustomData = new CustomData(effectiveCustomData.UserId, effectiveCustomData.ProductId,
                0, effectiveCustomData.IsSubscription, effectiveCustomData.CreatorCode);
        }
        try
        {
            var subscriptionId = data.Data.Attributes.SubscriptionId.ToString();
            var subscription = await context.Subscriptions.Where(s => s.ExternalId == subscriptionId).FirstOrDefaultAsync();
            if (subscription != null)
            {
                subscription.PaymentAmount = data.Data.Attributes.TotalFormatted;
                await context.SaveChangesAsync();
            }
        }
        catch (System.Exception e)
        {
            logger.LogError(e, "Error updating subscription with amount");
        }
        return effectiveCustomData;
    }

    private async Task<CustomData> ResolvePaymentCustomData(Webhook data)
    {
        var customData = data.Meta?.CustomData;
        var subscriptionId = data.Data.Attributes.SubscriptionId.ToString();
        var subscription = await context.Subscriptions
            .Include(s => s.User).Include(s => s.Product).ThenInclude(p => p.Groups)
            .Where(s => s.ExternalId == subscriptionId)
            .OrderByDescending(s => s.UpdatedAt).FirstOrDefaultAsync();
        if (subscription == null && !string.IsNullOrWhiteSpace(customData?.UserId) && customData.ProductId != 0)
            return customData;
        if (subscription != null && !string.IsNullOrWhiteSpace(customData?.UserId)
            && customData.UserId != subscription.User.ExternalId)
            throw new ApiException("Subscription owner does not match the invoice.");
        if (subscription != null && lemonSqueezyService.SubscriptionVariants.Count > 0)
            await ReconcileInvoicePlan(subscription, data);
        var product = subscription?.Product == null
            ? null
            : await context.TopUpProducts.FindAsync(subscription.Product.Id);
        if (string.IsNullOrWhiteSpace(subscription?.User?.ExternalId) || product == null)
        {
            throw new InvalidOperationException(
                $"Cannot process Lemon Squeezy invoice {data.Data.Id}: subscription {subscriptionId} was not found with a user and top-up product");
        }

        logger.LogInformation(
            "Resolved missing Lemon Squeezy custom_data for subscription {SubscriptionId} to user {UserId} and product {ProductId}",
            subscriptionId, subscription.User.ExternalId, product.Id);
        return new CustomData(subscription.User.ExternalId, product.Id, decimal.ToInt64(product.Cost), "True");
    }

    /// <summary>
    /// Brings the stored plan in line with the provider before an invoice is credited. A failure blocks crediting the
    /// invoice (the webhook fails and is retried).
    /// </summary>
    private async Task ReconcileInvoicePlan(UserSubscription subscription, Webhook invoice)
    {
        try
        {
            var remote = await lemonSqueezyService.GetSubscription(subscription.ExternalId);
            if (invoice.Data.Attributes.BillingReason == "renewal" && remote.Attributes.Status == "active")
                await ApplyRenewalPlanChange(subscription, remote);
            await SynchronizePlan(subscription, remote);
            await context.SaveChangesAsync();
        }
        catch (Exception e) when (e is not SubscriptionBusyException)
        {
            // The callback logs the failure as an error with the webhook; this adds the plan state.
            logger.LogWarning("Lemon Squeezy plan reconciliation failed for subscription {SubscriptionId} of user {UserId} (product {ProductSlug}, "
                + "stored variant {VariantId}); invoice {InvoiceId} ({BillingReason}) is not credited until it succeeds: {Reason}",
                subscription.ExternalId, subscription.User?.ExternalId, subscription.Product?.Slug, subscription.ProviderVariantId,
                invoice.Data.Id, invoice.Data.Attributes.BillingReason, e.Message);
            throw;
        }
    }

    /// <summary>
    /// A renewal invoice pays for the plan the provider switched the subscription to (e.g. a downgrade scheduled for the
    /// period end), so no separate proration invoice is required. Only a variant change (<see cref="ProviderVariantChanged"/>) is
    /// such a switch: legacy and custom-price checkouts share a variant with a dedicated plan, and their stored product stays authoritative.
    /// </summary>
    private async Task ApplyRenewalPlanChange(UserSubscription subscription, Data remote)
    {
        if (!ProviderVariantChanged(subscription, remote))
            return;
        var target = await PlanForVariant(remote.Attributes.VariantId);
        if (target == null || !CanChangePlan(subscription.Product, target))
            return;
        await PrepareOwnership(subscription);
        if (!await ApplyPlan(subscription, target, remote, null))
            throw new ApiException("The provider subscription price is still updating. Please retry.");
    }

    /// <summary>
    /// Usually a `subscription_payment_success` webhook is received, sometimes it isn't.
    /// To make sure the customer still receives his product this also gets called with subscription_updated and subscription_created
    /// </summary>
    /// <param name="data"></param>
    /// <returns></returns>
    private async Task TryExtendSubscription(Webhook data, CustomData effectiveCustomData)
    {
        var product = context.TopUpProducts.Find(effectiveCustomData.ProductId);
        var subscriptionId = data.Data.Type == "subscription-invoices"
            ? data.Data.Attributes.SubscriptionId.ToString() : data.Data.Id;
        var referenceId = data.Data.Id + data.Data.Attributes.CreatedAt.Date.ToString("yyyy-MM-dd");
        
        // Skip extension for trial subscriptions - they don't pay yet
        // Trial access is handled separately in HandleTrialSubscription
        if (data.Data.Attributes.Status == "on_trial")
        {
            logger.LogInformation("Subscription is on trial for user {UserId} product {ProductId}, skipping coin credit", 
                effectiveCustomData.UserId, effectiveCustomData.ProductId);
            return;
        }
        
        if (data.Data.Type != "subscription-invoices" && await context.RefundedSubscriptionInvoices
            .AnyAsync(i => i.SubscriptionId == subscriptionId && i.BillingReason == "initial"))
            return;
        if (data.Data.Type == "subscription-invoices")
        {
            // Skip coin credit/service extension for 0$ initial trial invoices, as trial access is already handled by HandleTrialSubscription
            if (data.Data.Attributes.Total == 0 && data.Data.Attributes.Subtotal == 0 && data.Data.Attributes.BillingReason == "initial")
            {
                logger.LogInformation("Subscription invoice is for 0 amount (initial trial), skipping coin credit for user {UserId} product {ProductId}", 
                    effectiveCustomData.UserId, effectiveCustomData.ProductId);
                return;
            }

            // Respect historical date-based references when an old invoice is redelivered after rollout.
            var legacy = subscriptionId + data.Data.Attributes.CreatedAt.Date.ToString("yyyy-MM-dd");
            if (await context.FiniteTransactions.AnyAsync(t => t.User.ExternalId == effectiveCustomData.UserId
                && (t.Reference == legacy || t.Reference == legacy + "-topup")))
                return;
            referenceId = "ls-invoice-" + data.Data.Id;
            if (await context.FiniteTransactions.AnyAsync(t => t.User.ExternalId == effectiveCustomData.UserId
                && (t.Reference == referenceId || t.Reference == referenceId + "-topup")))
                throw new TransactionService.DupplicateTransactionException();
            logger.LogInformation($"Payment received for user {effectiveCustomData.UserId} for product {effectiveCustomData.ProductId}, crediting");
        }
        else
        {
            if (await context.FiniteTransactions.AnyAsync(t => t.User.ExternalId == effectiveCustomData.UserId
                && (t.Reference == referenceId || t.Reference == referenceId + "-topup")))
                return;
            // is subscription update, check current expiry and abbort if its more than 1 day in the future already
            var expires = product.SlotCount > 0
                ? await context.TierSlots.Where(s => s.User.ExternalId == effectiveCustomData.UserId && s.SubscriptionId == subscriptionId)
                    .Select(s => (DateTime?)s.Expires).MinAsync()
                : await context.OwnerShips.Where(s => s.User.ExternalId == effectiveCustomData.UserId && s.Product.Id == effectiveCustomData.ProductId)
                    .Select(s => (DateTime?)s.Expires).FirstOrDefaultAsync();
            if (expires > data.Data.Attributes.RenewsAt?.AddDays(-2))
            {
                logger.LogInformation("Subscription already extended, skipping");
                return;
            }
            if (data.Data.Attributes.RenewsAt < DateTime.UtcNow)
            {// there sometime is an extra webhook if the initial payment attempt didn't go through, we ignore that
                logger.LogInformation("Subscription renew in the past, skipping ({renewTime})", data.Data.Attributes.RenewsAt);
                return;
            }
            logger.LogInformation($"Subscription extended for user {effectiveCustomData.UserId} for product {effectiveCustomData.ProductId}, crediting");
        }

        await GrantPaidPeriodCore(effectiveCustomData.UserId, product, subscriptionId, referenceId);
        if (data.Data.Attributes.BillingReason == "initial")
            await RecordDoubleSubscription(effectiveCustomData.UserId, product, SubscriptionProviders.LemonSqueezy, subscriptionId);
    }

    /// <summary>
    /// Generate a download link for a subscription invoice
    /// </summary>
    /// <param name="userId">The user ID</param>
    /// <param name="invoiceId">The invoice ID</param>
    /// <param name="request">Invoice generation request with address details</param>
    /// <returns>Download URL response</returns>
    public async Task<InvoiceDownloadResponse> GenerateInvoiceDownloadLink(string userId, string invoiceId, GenerateInvoiceRequest request)
    {
        // Validate required fields
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ApiException("Name is required");
        if (string.IsNullOrWhiteSpace(request.Address))
            throw new ApiException("Address is required");
        if (string.IsNullOrWhiteSpace(request.City))
            throw new ApiException("City is required");
        if (string.IsNullOrWhiteSpace(request.ZipCode))
            throw new ApiException("ZIP code is required");
        if (string.IsNullOrWhiteSpace(request.Country))
            throw new ApiException("Country is required");
        
        // For US and CA, state is required
        if ((request.Country == "US" || request.Country == "CA") && string.IsNullOrWhiteSpace(request.State))
            throw new ApiException("State is required for US and CA");
        
        var downloadUrl = await lemonSqueezyService.GenerateInvoiceDownloadLinkAsync(invoiceId, request);
        
        if (downloadUrl == null)
        {
            throw new ApiException("Failed to generate invoice download link");
        }
        
        return new InvoiceDownloadResponse { DownloadUrl = downloadUrl };
    }

    internal Task RefundPayment(Webhook webhook) => WithSubscriptionLock(webhook.Data.Attributes.SubscriptionId.ToString(), async () =>
    {
        var attrs = webhook.Data.Attributes;
        var subscription = await context.Subscriptions.Include(s => s.User).Include(s => s.Product).ThenInclude(p => p.Groups)
            .FirstOrDefaultAsync(s => s.ExternalId == attrs.SubscriptionId.ToString());
        if (subscription == null)
        {
            var custom = webhook.Meta?.CustomData;
            if (string.IsNullOrWhiteSpace(custom?.UserId))
                throw new ApiException("Subscription refund owner could not be resolved.");
            subscription = new UserSubscription { User = await userService.GetOrCreate(custom.UserId),
                Product = await context.TopUpProducts.FindAsync(custom.ProductId), ExternalId = attrs.SubscriptionId.ToString() };
        }
        await ApplyInvoiceRefund(subscription, webhook.Data.Id, attrs.BillingReason, attrs.CreatedAt,
            attrs.Refunded || attrs.Status == "refunded" || (attrs.Total > 0 && attrs.RefundedAmount >= attrs.Total));
        return true;
    });

    /// <param name="byDispute">A chargeback is the cause: the revert is noted in the ledger (<see cref="DisputeOpenedReference"/>,
    /// in the same transaction), so a later win knows that it, not a refund, reverted the invoice</param>
    private async Task ApplyInvoiceRefund(UserSubscription subscription, string invoiceId, string reason, DateTime createdAt, bool fullRefund,
        bool byDispute = false)
    {
        // Partial refunds are price adjustments; they do not revoke the paid service.
        if (!fullRefund)
            return;
        if (await context.RefundedSubscriptionInvoices.AnyAsync(i => i.InvoiceId == invoiceId))
        {
            if (!byDispute)
                await NoteRefundAfterDispute(subscription, invoiceId);
            return;
        }
        await transactionService.WithTransactionAsync(async (_, _) =>
        {
            context.RefundedSubscriptionInvoices.Add(new RefundedSubscriptionInvoice
                { InvoiceId = invoiceId, SubscriptionId = subscription.ExternalId, BillingReason = reason });
            if (byDispute)
                await transactionService.AddLedgerMarker(subscription.User, DisputeOpenedReference(invoiceId));
            if (reason == "updated")
                await RevertUpdatedInvoice(subscription, invoiceId);
            else
                await RevertPaidPeriod(subscription, invoiceId, createdAt);
            await context.SaveChangesAsync();
        });
    }

    /// <summary>
    /// An "updated" invoice is a proration (its plan change is undone) or, without one, a period it paid for (the first 4-week
    /// invoice after the renewal schedule, the first invoice of an extension term), whose grant is reverted
    /// </summary>
    private async Task RevertUpdatedInvoice(UserSubscription subscription, string invoiceId)
    {
        if (await RevertPlanChange(subscription, invoiceId))
            return;
        var reference = SubscriptionProviders.GrantReference(subscription.ProviderSlug, invoiceId);
        if (!await IsPeriodGrant(subscription, reference))
            return;
        await RevertPurchase(subscription.User.ExternalId, reference);
        await RevertPurchase(subscription.User.ExternalId, reference + "-topup", adjustTime: false);
        await RevertDisputeRegrant(subscription, invoiceId);
    }

    private Task<bool> IsPeriodGrant(UserSubscription subscription, string reference) => context.FiniteTransactions.AnyAsync(t =>
        t.User.Id == subscription.User.Id && t.Reference == reference && t.SubscriptionId == subscription.ExternalId && t.Amount < 0);

    /// <summary>Restores the tier before the upgrade the refunded proration paid for; false when the invoice paid no plan change</summary>
    private async Task<bool> RevertPlanChange(UserSubscription subscription, string invoiceId)
    {
        var change = await context.SubscriptionPlanChanges.Include(c => c.PreviousProduct).Include(c => c.Product)
            .SingleOrDefaultAsync(c => c.InvoiceId == invoiceId && c.SubscriptionId == subscription.ExternalId);
        if (change == null)
            return false;
        change.Refunded = true;
        var changes = await context.SubscriptionPlanChanges.Include(c => c.PreviousProduct).Include(c => c.Product)
            .Where(c => c.SubscriptionId == subscription.ExternalId && c.PeriodEnd == change.PeriodEnd)
            .OrderBy(c => c.ChangedAt).ThenBy(c => c.Id).ToListAsync();
        var expiry = await AccessExpiry(subscription);
        // A refund for an earlier period must not undo a later paid renewal.
        if (expiry <= change.PeriodEnd.AddSeconds(5))
            await SetAccessProduct(subscription, changes.LastOrDefault(c => !c.Refunded)?.Product ?? changes[0].PreviousProduct);
        return true;
    }

    private async Task RevertPaidPeriod(UserSubscription subscription, string invoiceId, DateTime createdAt)
    {
        var reference = SubscriptionProviders.GrantReference(subscription.ProviderSlug, invoiceId);
        if (!await context.FiniteTransactions.AnyAsync(t => t.User.Id == subscription.User.Id && t.Reference == reference))
            reference = subscription.ExternalId + createdAt.Date.ToString("yyyy-MM-dd");
        // Play expiry is authoritative. An older void must leave the latest paid period intact.
        await RevertPurchase(subscription.User.ExternalId, reference, adjustTime: subscription.ProviderSlug != SubscriptionProviders.GooglePlay);
        await RevertPurchase(subscription.User.ExternalId, reference + "-topup", adjustTime: false);
        await RevertDisputeRegrant(subscription, invoiceId);
    }

    private async Task RevertPurchase(string userId, string reference, bool adjustTime = true)
    {
        var transactionId = context.FiniteTransactions.Where(t => t.Reference == reference && t.User.ExternalId == userId).Select(t => t.Id).FirstOrDefault();
        if (transactionId == 0)
        {
            logger.LogWarning("No transaction found for subscription payment revert");
            return;
        }
        await transactionService.RevertPurchase(userId, transactionId, adjustTime);
    }
}
