using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.LemonSqueezy;
using Coflnet.Payments.Services.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Payments.Controllers;

namespace Coflnet.Payments.Services;

/// <summary>
/// Production: Lemon Squeezy subscription 1390958 (Premium+ at a custom price) was bought in 2025 on variant 502893, the
/// shared legacy variant that LEMONSQUEEZY:SUBSCRIPTION_VARIANTS also maps to the dedicated l_premium plan. Every renewal
/// read the unchanged variant as a provider-side switch to l_premium, ran the plan switch (moving the paid period onto the
/// subscription) and failed the price check, so no renewal was credited (had it passed, the subscriber was downgraded).
/// </summary>
public partial class SubscriptionServiceTests
{
    private const long SharedVariant = 502893;
    private const long PremPlusVariant = 1277645;
    private const string LegacyOwner = "9422";
    private const string LegacySubscriptionId = "1390958";
    /// <summary>The live mapping: the legacy fallback variant 502893 is also l_premium's dedicated variant</summary>
    private const string LiveVariants =
        "{\"l_premium\":502893,\"l_prem_plus\":1277645,\"l_premium-slots-4\":2118396,\"l_prem_plus-slots-4\":1278931}";
    private TopUpProduct legacyPremium, legacyPremPlus;
    private UserSubscription legacySubscription;
    private Mock<LemonSqueezyService> legacyProvider;
    private Data legacyRemote;
    private string legacyReference;
    private DateTime legacyPeriodEnd;

    private async Task SetupLegacyVariantSubscription(long? storedVariant, bool premiumPlus = true, ILogger<SubscriptionService> logger = null,
        string variants = LiveVariants, string fallbackVariant = "502893")
    {
        await SetupLegacyPlans();
        var owner = await userService.GetOrCreate(LegacyOwner);
        var product = premiumPlus ? legacyPremPlus : legacyPremium;
        legacySubscription = new UserSubscription { User = owner, Product = product, ExternalId = LegacySubscriptionId,
            ProviderSlug = SubscriptionProviders.LemonSqueezy, ProviderVariantId = storedVariant, Status = "active",
            CreatedAt = new DateTime(2025, 8, 5, 0, 0, 0, DateTimeKind.Utc), RenewsAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        context.Subscriptions.Add(legacySubscription);
        await context.SaveChangesAsync();
        // Credited before subscription-bound access existed: date reference, no subscription id.
        legacyReference = LegacySubscriptionId + DateTime.UtcNow.AddDays(-28).ToString("yyyy-MM-dd");
        await transactionService.AddTopUp(product.Id, LegacyOwner, legacyReference + "-topup");
        await transactionService.PurchaseService(product.Slug, LegacyOwner, 1, legacyReference, product);
        // The paid period ends as the renewal is charged.
        legacyPeriodEnd = DateTime.UtcNow.AddHours(1);
        foreach (var access in await context.OwnerShips.Where(o => o.SubscriptionId == null).ToListAsync())
            access.Expires = legacyPeriodEnd;
        await context.SaveChangesAsync();

        legacyRemote = LegacyRemoteState(SharedVariant);
        legacyProvider = new Mock<LemonSqueezyService>(LegacyVariantConfig(variants, fallbackVariant), NullLogger<LemonSqueezyService>.Instance,
            context, new VariantCacheService(NullLogger<VariantCacheService>.Instance)) { CallBase = true };
        legacyProvider.Setup(p => p.GetSubscription(LegacySubscriptionId)).ReturnsAsync(() => legacyRemote);
        legacyProvider.Setup(p => p.GetSubscriptionInvoicesAsync(LegacySubscriptionId)).ReturnsAsync(new List<SubscriptionInvoice>());
        // The custom price (3569 cents) never matches a dedicated plan's list price.
        legacyProvider.Setup(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), It.IsAny<TopUpProduct>()))
            .ThrowsAsync(new ApiException("The provider has not applied this plan's recurring price. Please contact support."));
        subscriptionService = new SubscriptionService(logger ?? NullLogger<SubscriptionService>.Instance,
            transactionService, userService, productService, context, legacyProvider.Object);
    }

    private async Task SetupLegacyPlans()
    {
        legacyPremium = LegacyPlan("l_premium", 9.69m, 1800);
        legacyPremPlus = LegacyPlan("l_prem_plus", 29.69m, 5400);
        foreach (var tier in new[] { "premium", "premium_plus" })
        {
            var access = new PurchaseableProduct { Slug = tier, Title = tier, Type = Product.ProductType.SERVICE };
            context.Products.Add(access);
            await groupService.AddProductToGroup(access, tier);
        }
        await groupService.AddProductToGroup(legacyPremium, "premium");
        await groupService.AddProductToGroup(legacyPremPlus, "premium_plus");
        await groupService.AddProductToGroup(legacyPremPlus, "premium");
    }

    private TopUpProduct LegacyPlan(string slug, decimal price, int cost)
    {
        var plan = new TopUpProduct { Slug = slug, Title = slug, Price = price, Cost = cost, CurrencyCode = "eur",
            ProviderSlug = "lemonsqueezy", OwnershipSeconds = 2419200, Type = Product.ProductType.SERVICE };
        context.TopUpProducts.Add(plan);
        return plan;
    }

    private static IConfiguration LegacyVariantConfig(string variants, string fallbackVariant) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["LEMONSQUEEZY:SUBSCRIPTION_VARIANTS"] = variants,
            ["LEMONSQUEEZY:SUBSCRIPTION_VARIANT_ID"] = fallbackVariant
        }).Build();

    private static Data LegacyRemoteState(long variant) => JsonSerializer.Deserialize<Webhook>(JsonSerializer.Serialize(new
    {
        data = new { type = "subscriptions", id = LegacySubscriptionId, attributes = new
        {
            variant_id = variant, status = "active", payment_processor = "stripe", renews_at = DateTime.UtcNow.AddDays(28),
            updated_at = DateTime.UtcNow, first_subscription_item = new { price_id = 56, quantity = 1 }
        } }
    })).Data;

    /// <summary>A renewal invoice whose unsigned checkout custom_data the callback stripped</summary>
    private Webhook LegacyRenewalInvoice()
    {
        var invoice = CreatePaymentWebhook(LegacyOwner, legacyPremium.Id, LegacySubscriptionId, DateTime.UtcNow);
        invoice.Data.Attributes.BillingReason = "renewal";
        return new Webhook(new Meta(false, "subscription_payment_success", null), invoice.Data);
    }

    private async Task<DateTime> PremiumPlusAccess() =>
        (await userService.GetAccessUntil(LegacyOwner, new() { "premium_plus" }))["premium_plus"];

    /// <summary>The plan switch moves the legacy paid period onto the subscription (<c>PrepareOwnership</c>); a renewal must not</summary>
    private void AssertLegacyPeriodUntouched()
    {
        Assert.That(context.FiniteTransactions.Single(t => t.Reference == legacyReference).SubscriptionId, Is.Null);
        Assert.That(context.OwnerShips.Where(o => o.SubscriptionId == null).Select(o => o.Expires).ToList(),
            Has.All.EqualTo(legacyPeriodEnd));
    }

    [TestCase(SharedVariant)]
    [TestCase(null)]
    public async Task RenewalOnSharedLegacyVariantIsCreditedForTheStoredPlan(long? storedVariant)
    {
        await SetupLegacyVariantSubscription(storedVariant);
        var renewal = LegacyRenewalInvoice();

        var resolved = await subscriptionService.PaymentReceived(renewal);

        Assert.That(resolved.UserId, Is.EqualTo(LegacyOwner));
        Assert.That(resolved.ProductId, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(legacySubscription.ProviderVariantId, Is.EqualTo(SharedVariant), "unchanged, or baselined when unrecorded");
        var reference = "ls-invoice-" + renewal.Data.Id;
        Assert.That(await context.FiniteTransactions.CountAsync(t => t.Reference == reference || t.Reference == reference + "-topup"),
            Is.EqualTo(2));
        Assert.That(await PremiumPlusAccess(), Is.EqualTo(DateTime.UtcNow.AddSeconds(legacyPremPlus.OwnershipSeconds)).Within(TimeSpan.FromMinutes(1)));
        Assert.That(await context.SubscriptionPlanChanges.AnyAsync(), Is.False);
        AssertLegacyPeriodUntouched();
        legacyProvider.Verify(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), It.IsAny<TopUpProduct>()), Times.Never);
        legacyProvider.Verify(p => p.ChangeSubscription(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<bool>()), Times.Never);
    }

    [Test]
    public async Task RenewalAfterProviderSideVariantChangeSwitchesThePlan()
    {
        await SetupLegacyVariantSubscription(SharedVariant, premiumPlus: false);
        legacyProvider.Setup(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), It.IsAny<TopUpProduct>())).ReturnsAsync(true);
        legacyRemote = LegacyRemoteState(PremPlusVariant);
        var renewal = LegacyRenewalInvoice();

        var resolved = await subscriptionService.PaymentReceived(renewal);

        Assert.That(resolved.ProductId, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(legacySubscription.ProviderVariantId, Is.EqualTo(PremPlusVariant));
        var access = await context.OwnerShips.Include(o => o.Product).SingleAsync(o => o.SubscriptionId == LegacySubscriptionId);
        Assert.That(access.Product.Id, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(await context.FiniteTransactions.AnyAsync(t => t.Reference == "ls-invoice-" + renewal.Data.Id), Is.True);
        legacyProvider.Verify(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), legacyPremPlus), Times.Once);
    }

    [TestCase(SharedVariant)]
    [TestCase(null)]
    public async Task SubscriptionUpdateOnSharedLegacyVariantKeepsTheStoredPlan(long? storedVariant)
    {
        await SetupLegacyVariantSubscription(storedVariant);

        await subscriptionService.UpdateSubscription(new Webhook(new Meta(false, "subscription_updated", null), LegacyRemoteState(SharedVariant)));

        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(legacySubscription.ProviderVariantId, Is.EqualTo(SharedVariant));
        Assert.That(await context.OwnerShips.AnyAsync(o => o.SubscriptionId == LegacySubscriptionId), Is.False);
        AssertLegacyPeriodUntouched();
        legacyProvider.Verify(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), It.IsAny<TopUpProduct>()), Times.Never);
    }

    /// <summary>A refused plan change must not move the legacy paid period (PrepareOwnership runs only after the checks)</summary>
    [Test]
    public async Task UnrecordedLegacyVariantChangeToItsDedicatedPlanIsRefusedBeforeOwnershipIsPrepared()
    {
        await SetupLegacyVariantSubscription(null);
        legacyProvider.Setup(p => p.ValidateSubscriptionVariant(It.IsAny<TopUpProduct>(), It.IsAny<long>())).Returns(Task.CompletedTask);

        var error = Assert.ThrowsAsync<ApiException>(() => subscriptionService.ChangePlan(LegacyOwner, LegacySubscriptionId, legacyPremium.Slug));

        Assert.That(error.Message, Is.EqualTo("This subscription plan change is unavailable."));
        legacyProvider.Verify(p => p.ChangeSubscription(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<bool>()), Times.Never);
        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremPlus.Id));
        AssertLegacyPeriodUntouched();
    }

    /// <summary>Lemon Squeezy gives up after a few retries, so a failed callback must at least be in the logs</summary>
    [Test]
    public async Task FailedLemonSqueezyCallbackIsLoggedAsOneErrorWithSubscriptionOwnerAndStillFails()
    {
        var serviceLogger = new Mock<ILogger<SubscriptionService>>();
        await SetupLegacyVariantSubscription(SharedVariant, premiumPlus: false, serviceLogger.Object);
        legacyRemote = LegacyRemoteState(PremPlusVariant);
        const string secret = "webhook-test-secret";
        var payload = JsonSerializer.SerializeToUtf8Bytes(LegacyRenewalInvoice());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["LEMONSQUEEZY:SECRET"] = secret
        }).Build();
        var logger = new Mock<ILogger<CallbackController>>();
        var controller = new CallbackController(config, logger.Object,
            context, transactionService, null, null, subscriptionService,
            NullLogger<GooglePayController>.Instance, null, productService, null, null)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        controller.Request.Body = new System.IO.MemoryStream(payload);
        var signature = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret), payload));

        Assert.ThrowsAsync<ApiException>(() => controller.LemonSqueezy(signature));

        logger.Verify(l => l.Log(LogLevel.Error, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString().Contains("subscription_payment_success")
                && state.ToString().Contains("subscription=" + LegacySubscriptionId)
                && state.ToString().Contains($"subscription {LegacySubscriptionId} of user {LegacyOwner}")),
            It.IsAny<ApiException>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Once);
        logger.Verify(l => l.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception>(),
            It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Once);
        serviceLogger.Verify(l => l.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception>(),
            It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Never);
        serviceLogger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString().Contains("stored variant " + SharedVariant)),
            It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.Once);
        Assert.That(await context.FiniteTransactions.AnyAsync(t => t.Reference.StartsWith("ls-invoice-")), Is.False);
    }

    [Test]
    public async Task UnrecordedVariantOfTheStoredPlanIsBaselinedOnRenewal()
    {
        await SetupLegacyVariantSubscription(null);
        legacyRemote = LegacyRemoteState(PremPlusVariant);

        await subscriptionService.PaymentReceived(LegacyRenewalInvoice());

        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(legacySubscription.ProviderVariantId, Is.EqualTo(PremPlusVariant));
        AssertLegacyPeriodUntouched();
        legacyProvider.Verify(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), It.IsAny<TopUpProduct>()), Times.Never);
    }

    /// <summary>
    /// An unrecorded variant that is another plan's dedicated one is a provider-side change. A subscription_updated arriving
    /// first must not baseline it (the upgrade's proration invoice is missing), so the renewal still switches, price-checked.
    /// </summary>
    [Test]
    public async Task UnrecordedVariantOfAnotherPlanIsAPriceCheckedSwitch()
    {
        await SetupLegacyVariantSubscription(null, premiumPlus: false);
        legacyProvider.Setup(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), It.IsAny<TopUpProduct>())).ReturnsAsync(true);
        legacyRemote = LegacyRemoteState(PremPlusVariant);

        await subscriptionService.UpdateSubscription(new Webhook(new Meta(false, "subscription_updated", null), legacyRemote));
        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremium.Id));
        Assert.That(legacySubscription.ProviderVariantId, Is.Null);

        var resolved = await subscriptionService.PaymentReceived(LegacyRenewalInvoice());

        Assert.That(resolved.ProductId, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremPlus.Id));
        Assert.That(legacySubscription.ProviderVariantId, Is.EqualTo(PremPlusVariant));
        legacyProvider.Verify(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), legacyPremPlus), Times.Once);
    }

    /// <summary>Only the shared fallback variant is the subscription's own regardless of the plan it is also dedicated to</summary>
    [Test]
    public async Task UnrecordedVariantIsTheSubscriptionsOwnOnlyWhenItIsTheSharedFallback()
    {
        await SetupLegacyVariantSubscription(null, fallbackVariant: "341744");

        Assert.ThrowsAsync<ApiException>(() => subscriptionService.PaymentReceived(LegacyRenewalInvoice()));

        legacyProvider.Verify(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), legacyPremium), Times.Once);
        Assert.That(await context.FiniteTransactions.AnyAsync(t => t.Reference.StartsWith("ls-invoice-")), Is.False);
    }

    /// <summary>A legacy Premium+ on the shared variant would get a no-op patch to that same variant for "switch to Premium"</summary>
    [TestCase(SharedVariant, false)]
    [TestCase(PremPlusVariant, true)]
    public async Task PlanOnTheSubscriptionsOwnVariantIsNeitherOfferedNorChanged(long storedVariant, bool offered)
    {
        await SetupLegacyVariantSubscription(storedVariant);
        legacyRemote = LegacyRemoteState(storedVariant);

        var plans = await subscriptionService.GetAvailablePlans(LegacyOwner, LegacySubscriptionId);

        Assert.That(plans.Any(p => p.ProductSlug == legacyPremium.Slug), Is.EqualTo(offered));
        if (offered)
            return;
        var error = Assert.ThrowsAsync<ApiException>(() => subscriptionService.ChangePlan(LegacyOwner, LegacySubscriptionId, legacyPremium.Slug));
        Assert.That(error.Message, Is.EqualTo("This subscription plan change is unavailable."));
        legacyProvider.Verify(p => p.ChangeSubscription(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<bool>()), Times.Never);
        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremPlus.Id));
        AssertLegacyPeriodUntouched();
    }

    [Test]
    public async Task VariantMappedToSeveralPlansIsLoggedAndNotSwitched()
    {
        var logger = new Mock<ILogger<SubscriptionService>>();
        await SetupLegacyVariantSubscription(SharedVariant, premiumPlus: false, logger.Object,
            variants: "{\"l_premium\":502893,\"l_prem_plus\":1277645,\"l_prem_plus_old\":1277645}");
        legacyRemote = LegacyRemoteState(PremPlusVariant);

        var resolved = await subscriptionService.PaymentReceived(LegacyRenewalInvoice());

        Assert.That(resolved.ProductId, Is.EqualTo(legacyPremium.Id));
        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremium.Id));
        logger.Verify(l => l.Log(LogLevel.Error, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString().Contains(PremPlusVariant.ToString())
                && state.ToString().Contains("l_prem_plus, l_prem_plus_old")),
            null, It.IsAny<Func<It.IsAnyType, Exception, string>>()), Times.AtLeastOnce);
        legacyProvider.Verify(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), It.IsAny<TopUpProduct>()), Times.Never);
    }

    /// <summary>
    /// Subscription 1390958 as production left it: the failed renewals of September already ran PrepareOwnership, so the
    /// last legacy period is linked to the subscription and its access is a subscription-bound ownership that has expired.
    /// </summary>
    [Test]
    public async Task AlreadyPreparedLegacySubscriptionRenewsItsOwnAccessExactlyOnce()
    {
        await SetupLegacyVariantSubscription(SharedVariant);
        var oldRenewsAt = DateTime.UtcNow.AddDays(-77);
        legacySubscription.RenewsAt = oldRenewsAt;
        (await context.FiniteTransactions.SingleAsync(t => t.Reference == legacyReference)).SubscriptionId = LegacySubscriptionId;
        legacyPeriodEnd = oldRenewsAt.AddDays(-28);
        foreach (var legacy in await context.OwnerShips.Where(o => o.SubscriptionId == null).ToListAsync())
            legacy.Expires = legacyPeriodEnd;
        var access = new OwnerShip { User = legacySubscription.User, Product = legacyPremPlus, SubscriptionId = LegacySubscriptionId,
            Expires = oldRenewsAt.AddHours(3) };
        context.OwnerShips.Add(access);
        await context.SaveChangesAsync();
        var renewal = LegacyRenewalInvoice();

        await subscriptionService.PaymentReceived(renewal);

        var expected = DateTime.UtcNow.AddSeconds(legacyPremPlus.OwnershipSeconds);
        Assert.That(access.Expires, Is.EqualTo(expected).Within(TimeSpan.FromMinutes(1)));
        Assert.That(await context.OwnerShips.CountAsync(o => o.SubscriptionId == LegacySubscriptionId), Is.EqualTo(1));
        Assert.That(context.FiniteTransactions.Single(t => t.Reference == legacyReference).SubscriptionId, Is.EqualTo(LegacySubscriptionId));
        Assert.That(context.OwnerShips.Where(o => o.SubscriptionId == null).Select(o => o.Expires).ToList(), Has.All.EqualTo(legacyPeriodEnd));
        Assert.That(legacySubscription.Product.Id, Is.EqualTo(legacyPremPlus.Id));

        var transactions = await context.FiniteTransactions.CountAsync();
        var renewed = access.Expires;
        Assert.ThrowsAsync<TransactionService.DupplicateTransactionException>(() => subscriptionService.PaymentReceived(renewal));
        Assert.That(access.Expires, Is.EqualTo(renewed));
        Assert.That(await context.FiniteTransactions.CountAsync(), Is.EqualTo(transactions));
        legacyProvider.Verify(p => p.ValidateSubscriptionPrice(It.IsAny<Data>(), It.IsAny<TopUpProduct>()), Times.Never);
    }
}
