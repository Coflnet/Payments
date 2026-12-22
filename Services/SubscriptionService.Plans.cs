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
    internal static string SubscriptionInterval(long seconds) => seconds switch
    {
        >= 2332800 and <= 2678400 => "week_4",
        >= 7516800 and <= 8035200 => "month_3",
        31536000 => "year_1",
        _ => null
    };

    internal static int TierRank(Product product) => product.SlotTier switch
    {
        "premium_plus" => 3, "premium" => 2, "starter_premium" => 1,
        _ => product.Groups?.Any(g => g.Slug == "premium_plus") == true ? 3
            : product.Groups?.Any(g => g.Slug == "premium") == true ? 2
            : product.Groups?.Any(g => g.Slug == "starter_premium") == true ? 1 : 0
    };

    /// <summary>
    /// Subscription plans are the recurring service products (tiers, periods, slot bundles).
    /// Every provider sells the same rows; the provider is recorded on the subscription, not the plan.
    /// </summary>
    internal static bool IsSubscriptionPlan(TopUpProduct product) =>
        product != null && product.Type.HasFlag(Product.ProductType.SERVICE)
        && !product.Type.HasFlag(Product.ProductType.DISABLED) && product.Price > 0
        && SubscriptionInterval(product.OwnershipSeconds) != null;

    /// <summary>
    /// Billing period in weeks for the direct providers (Stripe, PayPal): 4, 13 or 52 weeks.
    /// </summary>
    internal static int? IntervalWeeks(long ownershipSeconds) => SubscriptionInterval(ownershipSeconds) switch
    {
        "week_4" => 4, "month_3" => 13, "year_1" => 52, _ => null
    };

    private bool CanChangePlan(Product current, TopUpProduct target) => IsPlanSwitch(current, target, planLines);

    /// <summary>
    /// A plan switch changes the tier within the product line (<see cref="PlanLines"/>), keeping the slot count and billing interval
    /// </summary>
    internal static bool IsPlanSwitch(Product current, TopUpProduct target, PlanLines lines) =>
        IsSubscriptionPlan(target) && TierRank(current) > 0 && lines.SameLine(current, target)
        && TierRank(target) != TierRank(current) && current.SlotCount == target.SlotCount
        && SubscriptionInterval(current.OwnershipSeconds) is string interval
        && interval == SubscriptionInterval(target.OwnershipSeconds);

    private Task<UserSubscription> OwnedSubscription(string userId, string externalId) => context.Subscriptions
        .Include(s => s.User).Include(s => s.Product).ThenInclude(p => p.Groups).Include(s => s.RenewalProduct).ThenInclude(p => p.Groups)
        .Where(s => s.User.ExternalId == userId && s.ExternalId == externalId)
        .OrderByDescending(s => s.UpdatedAt).FirstOrDefaultAsync();

    public async Task<List<SubscriptionPlan>> GetAvailablePlans(string userId, string externalId)
    {
        var subscription = await OwnedSubscription(userId, externalId)
            ?? throw new ApiException("Subscription not found");
        var provider = ProviderFor(subscription);
        if (subscription.Status != "active" || subscription.EndsAt != null || !provider.CanChangePlan(subscription)
            || ExtensionBlocksPlanChange(subscription, DateTime.UtcNow))
            return [];
        var candidates = await context.TopUpProducts.Include(p => p.Groups)
            .Where(p => p.Type.HasFlag(Product.ProductType.SERVICE)).ToListAsync();
        var access = await AccessProduct(subscription);
        return candidates.Where(p => CanChangePlan(subscription.Product, p) && provider.OffersPlan(p) && !OnSameVariant(subscription, p))
            .OrderBy(p => p.Price).Select(p => new SubscriptionPlan(p.Slug, p.Title, p.Price,
                p.CurrencyCode, p.OwnershipSeconds, p.SlotCount, TierRank(p) > TierRank(access))).ToList();
    }

    public Task<SubscriptionChangeResult> ChangePlan(string userId, string externalId, string targetProductSlug) =>
        WithSubscriptionLock(externalId, () => ChangePlanLocked(userId, externalId, targetProductSlug));

    private async Task<SubscriptionChangeResult> ChangePlanLocked(string userId, string externalId, string targetProductSlug)
    {
        var subscription = await OwnedSubscription(userId, externalId)
            ?? throw new ApiException("Subscription not found");
        if (subscription.ProviderSlug == SubscriptionProviders.GooglePlay)
            throw new ApiException(GooglePlayManaged);
        if (InTrial(subscription, DateTime.UtcNow))
            throw new ApiException(TrialActive);
        if (subscription.Status != "active" || subscription.EndsAt != null)
            throw new ApiException("Only an active, uncancelled subscription can change plans.");
        if (ExtensionBlocksPlanChange(subscription, DateTime.UtcNow))
            throw new ApiException("The plan can not be changed while another term is booked or has just started.");
        if (subscription.Product.Slug == targetProductSlug)
            return new("completed");
        var target = await context.TopUpProducts.Include(p => p.Groups).SingleOrDefaultAsync(p => p.Slug == targetProductSlug);
        var provider = ProviderFor(subscription);
        if (target == null || !CanChangePlan(subscription.Product, target)
            || !provider.CanChangePlan(subscription) || !provider.OffersPlan(target) || OnSameVariant(subscription, target))
            throw new ApiException(PlanChangeUnavailable);
        return await provider.ChangePlan(subscription, target);
    }

    private const string PlanChangeUnavailable = "This subscription plan change is unavailable.";

    /// <summary>
    /// The subscription is already billed on <paramref name="target"/>'s dedicated Lemon Squeezy variant while it holds another plan
    /// (a legacy or custom-price checkout on the shared variant): switching would patch the same variant and change nothing
    /// </summary>
    private bool OnSameVariant(UserSubscription subscription, TopUpProduct target) =>
        SubscriptionProviders.Normalize(subscription.ProviderSlug) == SubscriptionProviders.LemonSqueezy
        && subscription.ProviderVariantId is long current && target.Slug != subscription.Product.Slug
        && lemonSqueezyService.SubscriptionVariants.TryGetValue(target.Slug, out var dedicated) && dedicated == current;

    private async Task<SubscriptionChangeResult> ChangeLemonSqueezyPlan(UserSubscription subscription, TopUpProduct target)
    {
        var externalId = subscription.ExternalId;
        var variantId = lemonSqueezyService.SubscriptionVariants[target.Slug];
        await lemonSqueezyService.ValidateSubscriptionVariant(target, variantId);
        var remote = await lemonSqueezyService.GetSubscription(externalId);
        if (remote.Id != externalId || remote.Attributes.Status != "active" || remote.Attributes.EndsAt != null
            || remote.Attributes.FirstSubscriptionItem?.Quantity > 1)
            throw new ApiException("The subscription is not available for a plan change. Reload its status first.");
        if (remote.Attributes.VariantId == variantId)
            return await RecoverAcceptedChange(subscription, remote);
        await PrepareOwnership(subscription);
        subscription.ProviderVariantId = remote.Attributes.VariantId;
        await context.SaveChangesAsync();
        var before = await lemonSqueezyService.GetSubscriptionInvoicesAsync(externalId);
        var upgrade = TierRank(target) > TierRank(await AccessProduct(subscription));
        var updated = await lemonSqueezyService.ChangeSubscription(externalId, variantId, invoiceImmediately: upgrade);
        if (updated.Attributes.PaymentProcessor == "paypal")
        {
            var redirect = updated.Attributes.Urls?.CustomerPortalUpdateSubscription;
            if (!Uri.TryCreate(redirect, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                throw new ApiException("Lemon Squeezy did not return a subscription update link.");
            return new("redirect", redirect);
        }
        if (updated.Attributes.VariantId != variantId || updated.Attributes.Status != "active")
            return new("pending");
        var invoices = await lemonSqueezyService.GetSubscriptionInvoicesAsync(externalId);
        var invoice = invoices.Where(i => i.BillingReason == "updated" && !before.Any(b => b.Id == i.Id))
            .OrderByDescending(i => i.CreatedAt).FirstOrDefault();
        if (upgrade && invoice?.Status is not ("paid" or "partial_refund"))
            return new("pending");
        return new(await ApplyPlan(subscription, target, updated, invoice) ? "completed" : "pending");
    }

    /// <summary>
    /// The provider already bills the target variant: a change it accepted before a lost response or interrupted DB write is
    /// recovered; when that variant is the subscription's own (shared legacy variant), a patch would change nothing
    /// </summary>
    private async Task<SubscriptionChangeResult> RecoverAcceptedChange(UserSubscription subscription, Data remote)
    {
        if (!ProviderVariantChanged(subscription, remote))
            throw new ApiException(PlanChangeUnavailable);
        return new(await SynchronizePlan(subscription, remote) ? "completed" : "pending");
    }

    // Dedicated variant mappings are authoritative after a plan change; checkout custom_data
    // continues to describe the original purchase and must not restore its old product.
    private async Task<bool> SynchronizePlan(UserSubscription subscription, Data remote)
    {
        if (remote.Id != subscription.ExternalId)
            throw new ApiException("Invalid subscription response.");
        if (!ProviderVariantChanged(subscription, remote))
            return BaselineVariant(subscription, remote);
        var slug = PlanSlugForVariant(remote.Attributes.VariantId);
        if (slug == null || remote.Attributes.Status is not ("active" or "cancelled"))
            return false;
        if (slug == subscription.Product.Slug)
        {
            subscription.ProviderVariantId = remote.Attributes.VariantId;
            return true;
        }
        var target = await context.TopUpProducts.Include(p => p.Groups).SingleOrDefaultAsync(p => p.Slug == slug);
        if (target == null || !CanChangePlan(subscription.Product, target))
            throw new ApiException("The provider subscription changed to an unsupported plan.");
        var used = await context.SubscriptionPlanChanges.Where(c => c.SubscriptionId == subscription.ExternalId)
            .Select(c => c.InvoiceId).ToListAsync();
        var invoices = await lemonSqueezyService.GetSubscriptionInvoicesAsync(subscription.ExternalId);
        var invoice = invoices.Where(i => i.BillingReason == "updated" && !used.Contains(i.Id)
            && i.CreatedAt >= subscription.RenewsAt.AddSeconds(-subscription.Product.OwnershipSeconds)).OrderByDescending(i => i.CreatedAt).FirstOrDefault();
        if (TierRank(target) > TierRank(await AccessProduct(subscription)) && invoice?.Status is not ("paid" or "partial_refund"))
            return false;
        await PrepareOwnership(subscription);
        return await ApplyPlan(subscription, target, remote, invoice);
    }

    /// <summary>
    /// Whether the provider moved the subscription to another plan's variant. The variant alone does not name the plan:
    /// legacy and custom-price checkouts share a fallback variant that may also be a plan's dedicated one
    /// (LEMONSQUEEZY:SUBSCRIPTION_VARIANT_ID may equal a SUBSCRIPTION_VARIANTS entry), so a recorded variant only changes
    /// when it differs. An unrecorded one (rows from before variants were stored) is a change only when it is another
    /// plan's dedicated variant; otherwise it is the subscription's own and gets baselined.
    /// </summary>
    private bool ProviderVariantChanged(UserSubscription subscription, Data remote)
    {
        var variantId = remote.Attributes.VariantId;
        if (subscription.ProviderVariantId is long stored)
            return stored != variantId;
        if (lemonSqueezyService.IsSharedFallbackVariant(variantId))
            return false;
        var slug = PlanSlugForVariant(variantId);
        return slug != null && slug != subscription.Product.Slug;
    }

    /// <summary>Records an unchanged variant for rows that have none yet; true when one was already recorded</summary>
    private static bool BaselineVariant(UserSubscription subscription, Data remote)
    {
        if (subscription.ProviderVariantId != null)
            return true;
        subscription.ProviderVariantId = remote.Attributes.VariantId;
        return false;
    }

    /// <summary>The plan a dedicated variant is mapped to; null when the variant is unmapped or mapped to several plans</summary>
    private string PlanSlugForVariant(long variantId)
    {
        var slugs = lemonSqueezyService.SubscriptionVariants.Where(p => p.Value == variantId).Select(p => p.Key).ToList();
        if (slugs.Count <= 1)
            return slugs.SingleOrDefault();
        logger.LogError("Lemon Squeezy variant {VariantId} is mapped to several plans ({PlanSlugs}) in LEMONSQUEEZY:SUBSCRIPTION_VARIANTS; "
            + "it is not treated as any plan until the mapping is fixed", variantId, string.Join(", ", slugs));
        return null;
    }

    private async Task<TopUpProduct> PlanForVariant(long variantId)
    {
        var slug = PlanSlugForVariant(variantId);
        return slug == null ? null : await context.TopUpProducts.Include(p => p.Groups).SingleOrDefaultAsync(p => p.Slug == slug);
    }

    private async Task<bool> ApplyPlan(UserSubscription subscription, TopUpProduct target, Data remote, SubscriptionInvoice invoice)
    {
        if (remote.Id != subscription.ExternalId || remote.Attributes.RenewsAt == null)
            throw new ApiException("Invalid subscription update response.");
        if (!await lemonSqueezyService.ValidateSubscriptionPrice(remote, target))
            return false;
        await ApplyPlanLocally(subscription, target, invoice?.Id, remote.Attributes.UpdatedAt, s =>
        {
            s.ProviderVariantId = remote.Attributes.VariantId;
            // Billing dates/status may change without extending the paid entitlement.
            s.RenewsAt = remote.Attributes.RenewsAt.Value;
            s.Status = remote.Attributes.Status;
            s.UpdatedAt = remote.Attributes.UpdatedAt;
        });
        return true;
    }

    /// <summary>
    /// Provider independent part of a plan switch. An upgrade paid by <paramref name="invoiceId"/> raises the
    /// access tier now (and is recorded so refunding that invoice restores the previous tier);
    /// a downgrade changes the next bill and the current paid tier lasts until renewal.
    /// </summary>
    private Task ApplyPlanLocally(UserSubscription subscription, TopUpProduct target, string invoiceId,
        DateTime changedAt, Action<UserSubscription> updateBilling) =>
        transactionService.WithTransactionAsync(async (_, _) =>
        {
            var access = await AccessProduct(subscription);
            if (TierRank(target) > TierRank(access))
            {
                if (invoiceId != null)
                    context.SubscriptionPlanChanges.Add(new SubscriptionPlanChange
                    {
                        SubscriptionId = subscription.ExternalId, PreviousProduct = access, Product = target,
                        ChangedAt = changedAt, PeriodEnd = await AccessExpiry(subscription) ?? subscription.RenewsAt, InvoiceId = invoiceId
                    });
                await SetAccessProduct(subscription, target);
            }
            await UpdateRenewalTerms(subscription, target);
            subscription.Product = target;
            updateBilling(subscription);
            await context.SaveChangesAsync();
        });

    private async Task<Product> AccessProduct(UserSubscription subscription)
    {
        if (subscription.Product.SlotCount == 0)
            return (await context.OwnerShips.Include(o => o.Product).ThenInclude(p => p.Groups)
                .SingleOrDefaultAsync(o => o.UserId == subscription.User.Id && o.SubscriptionId == subscription.ExternalId))?.Product ?? subscription.Product;
        var tier = await context.TierSlots.Where(s => s.UserId == subscription.User.Id && s.SubscriptionId == subscription.ExternalId)
            .Select(s => s.Tier).FirstOrDefaultAsync();
        if (tier == null || tier == subscription.Product.SlotTier)
            return subscription.Product;
        var candidates = await context.TopUpProducts.Include(p => p.Groups).OrderBy(p => p.Id)
            .Where(p => p.SlotTier == tier && p.SlotCount == subscription.Product.SlotCount
                && p.OwnershipSeconds == subscription.Product.OwnershipSeconds).ToListAsync();
        return candidates.First(IsSubscriptionPlan);
    }

    private Task<DateTime?> AccessExpiry(UserSubscription subscription) => subscription.Product.SlotCount > 0
        ? context.TierSlots.Where(s => s.UserId == subscription.User.Id && s.SubscriptionId == subscription.ExternalId)
            .Select(s => (DateTime?)s.Expires).MaxAsync()
        : context.OwnerShips.Where(o => o.UserId == subscription.User.Id && o.SubscriptionId == subscription.ExternalId)
            .Select(o => (DateTime?)o.Expires).SingleOrDefaultAsync();

    private async Task SetAccessProduct(UserSubscription subscription, Product product)
    {
        if (product.SlotCount > 0)
        {
            var slots = await context.TierSlots.Where(s => s.UserId == subscription.User.Id
                && s.SubscriptionId == subscription.ExternalId).ToListAsync();
            if (slots.Count != product.SlotCount)
                throw new ApiException("Subscription slots could not be loaded. Please contact support.");
            foreach (var slot in slots)
            {
                slot.Tier = product.SlotTier;
                slot.Version++;
            }
        }
        else
        {
            var access = await context.OwnerShips.SingleAsync(o => o.UserId == subscription.User.Id && o.SubscriptionId == subscription.ExternalId);
            access.Product = product;
        }
    }

    private async Task PrepareOwnership(UserSubscription subscription)
    {
        if (subscription.Product.SlotCount > 0)
        {
            if (await context.TierSlots.CountAsync(s => s.UserId == subscription.User.Id
                && s.SubscriptionId == subscription.ExternalId) != subscription.Product.SlotCount)
                throw new ApiException("Subscription slots could not be loaded. Please contact support.");
            return;
        }
        if (await context.OwnerShips.AnyAsync(o => o.UserId == subscription.User.Id && o.SubscriptionId == subscription.ExternalId))
            return;
        // Separate the most recent legacy paid period, retaining time bought independently.
        var prefix = subscription.ExternalId;
        var purchase = await context.FiniteTransactions.Where(t => t.User.Id == subscription.User.Id
            && t.ProductId == subscription.Product.Id && t.Amount < 0 && t.SubscriptionId == null
            && t.Reference.StartsWith(prefix) && !t.Reference.EndsWith("-topup"))
            .OrderByDescending(t => t.Timestamp).FirstOrDefaultAsync();
        if (purchase == null || purchase.Reference.Length != prefix.Length + 10
            || !DateTime.TryParseExact(purchase.Reference[prefix.Length..], "yyyy-MM-dd", null,
                System.Globalization.DateTimeStyles.None, out _)
            || await context.FiniteTransactions.AnyAsync(t => t.Reference == "revert transaction " + purchase.Id))
            throw new ApiException("The legacy subscription's paid period needs reconciliation. Please contact support before changing plans.");
        await transactionService.WithTransactionAsync(async (_, _) =>
        {
            var groups = subscription.Product.Groups.Select(g => g.Slug).ToArray();
            var access = await context.OwnerShips.Include(o => o.Product).Where(o => o.UserId == subscription.User.Id
                && o.SubscriptionId == null && groups.Contains(o.Product.Slug)).ToListAsync();
            foreach (var ownership in access)
                ownership.Expires = ownership.Expires.AddSeconds(-subscription.Product.OwnershipSeconds);
            purchase.SubscriptionId = subscription.ExternalId;
            var grace = SubscriptionInterval(subscription.Product.OwnershipSeconds) == "week_4"
                ? Math.Max(0, subscription.Product.OwnershipSeconds - 2419200) : 0;
            context.OwnerShips.Add(new OwnerShip { User = subscription.User, Product = subscription.Product,
                SubscriptionId = subscription.ExternalId, Expires = (subscription.EndsAt ?? subscription.RenewsAt).AddSeconds(grace) });
            await context.SaveChangesAsync();
        });
    }

    // A database lease serializes provider mutations with webhook reconciliation across replicas.
    // Failed callbacks return an error so Lemon Squeezy retries after the in-flight operation.
    private async Task<T> WithSubscriptionLock<T>(string externalId, Func<Task<T>> action)
    {
        var now = DateTime.UtcNow;
        var until = now.AddMinutes(5);
        var subscriptions = context.Subscriptions.Where(s => s.ExternalId == externalId);
        var exists = await subscriptions.AnyAsync();
        if (exists && await subscriptions.Where(s => s.ChangeLockUntil == null || s.ChangeLockUntil < now)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ChangeLockUntil, until)) == 0)
            throw new SubscriptionBusyException();
        try { return await action(); }
        finally
        {
            if (exists)
                await subscriptions.Where(s => s.ChangeLockUntil == until)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.ChangeLockUntil, (DateTime?)null));
        }
    }
}
