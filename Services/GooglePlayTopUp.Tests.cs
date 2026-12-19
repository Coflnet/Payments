using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.GooglePay;
using Google.Apis.AndroidPublisher.v3.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Payments.Services;

public partial class GooglePlaySubscriptionTests
{
    [TestCase(false, null, null, true)]
    [TestCase(true, 1, "ps_cc_1800", true)]
    [TestCase(true, 2, "ps_cc_1800", false)]
    [TestCase(true, 1, "ps_cc_5400", false)]
    public async Task OneTimePurchaseCreditsOnlyTheVerifiedCatalogBundle(bool pushFirst, int? quantity, string reportedSku, bool valid)
    {
        const string package = "com.coflnet.sky";
        const string sku = "ps_cc_1800";
        const string buyer = "4242";
        var product = new TopUpProduct
        {
            Slug = sku, Title = "CoflCoins", ProviderSlug = "googlepay", Price = 9.69m,
            CurrencyCode = "EUR", Cost = 1800, Type = Product.ProductType.TOP_UP
        };
        db.TopUpProducts.Add(product);
        await users.GetOrCreate(buyer);
        await db.SaveChangesAsync();
        var purchase = new ProductPurchase
        {
            OrderId = Order, PurchaseState = 0, AcknowledgementState = 0,
            ObfuscatedExternalAccountId = buyer, ProductId = reportedSku, Quantity = quantity,
            DeveloperPayload = JsonConvert.SerializeObject(new { custom_amount = 1900 })
        };
        publisher.Setup(p => p.VerifyProductPurchaseAsync(package, sku, Token)).ReturnsAsync(purchase);
        publisher.Setup(p => p.AcknowledgeProductPurchaseAsync(package, sku, Token))
            .Callback(() => purchase.AcknowledgementState = 1).Returns(Task.CompletedTask);
        var callback = PlayCallback(PlayService());
        var request = new GooglePlayPurchaseRequest { PackageName = package, ProductId = sku, PurchaseToken = Token, UserId = buyer };
        var notification = new GooglePlayNotification
        {
            PackageName = package,
            OneTimeProductNotification = new() { Sku = sku, PurchaseToken = Token, NotificationType = 1 }
        };

        if (pushFirst)
            Assert.That(await PostGooglePlay(callback, notification, true), Is.TypeOf<OkResult>());
        Assert.That((await callback.VerifyGooglePlayPurchase(request)).Result,
            valid ? Is.TypeOf<OkObjectResult>() : Is.TypeOf<BadRequestObjectResult>());
        Assert.That(await PostGooglePlay(callback, notification, true), Is.TypeOf<OkResult>());

        Assert.That((await Buyer(buyer)).Balance, Is.EqualTo(valid ? 1800 : 0));
        Assert.That(await Grants(Order), Is.EqualTo(valid ? 1 : 0));
        Assert.That(publishedPayments.Count, Is.EqualTo(valid ? 1 : 0));
        publisher.Verify(p => p.AcknowledgeProductPurchaseAsync(package, sku, Token), valid ? Times.Once() : Times.Never());
        if (valid && pushFirst)
            Assert.That((await db.PaymentRecords.SingleAsync()).CoinAmount, Is.EqualTo(1800));
    }
}
