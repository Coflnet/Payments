using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Models.GooglePay;
using Coflnet.Payments.Services;
using ProductPurchase = Google.Apis.AndroidPublisher.v3.Data.ProductPurchase;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Payments.Controllers;

public class GooglePayControllerTests
{
    [TestCase("buyer", null, 1, "buyer", true)]
    [TestCase("other-buyer", null, 1, "buyer", false)]
    [TestCase("buyer", "buyer", 0, null, true)]
    [TestCase("buyer", "other-buyer", 0, null, false)]
    [TestCase("buyer", null, 0, null, false)]
    [TestCase("buyer", "buyer", 0, "buyer", true)]
    [TestCase("buyer", "buyer", 0, "other-buyer", false)]
    public async Task PurchaseCreditsOnlyItsLinkedAccountOnce(string requestUser, string playOwner, int acknowledged, string priorBuyer, bool valid)
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        await using var db = new PaymentContext(new DbContextOptionsBuilder<PaymentContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var user = new User { ExternalId = requestUser, Balance = priorBuyer == requestUser ? 100 : 0 };
        var product = new TopUpProduct { Slug = "coins", ProviderSlug = "googlepay", Type = Product.ProductType.TOP_UP, Cost = 100 };
        db.AddRange(user, product);
        if (priorBuyer != null)
            db.Add(new FiniteTransaction { User = priorBuyer == requestUser ? user : new User { ExternalId = priorBuyer, Balance = 100 },
                Product = product, Reference = "ORDER", Amount = 100 });
        await db.SaveChangesAsync();
        var publisher = new Mock<IGooglePlayPublisher>(MockBehavior.Strict);
        publisher.Setup(p => p.VerifyProductPurchaseAsync("package", "coins", "token"))
            .ReturnsAsync(new ProductPurchase { PurchaseState = 0, AcknowledgementState = acknowledged, OrderId = "ORDER",
                ObfuscatedExternalAccountId = playOwner });
        publisher.Setup(p => p.AcknowledgeProductPurchaseAsync("package", "coins", "token")).Returns(Task.CompletedTask);
        var payments = new Mock<IPaymentEventProducer>(MockBehavior.Strict);
        var newCredit = valid && priorBuyer == null;
        if (newCredit)
            payments.Setup(p => p.ProduceEvent(It.Is<PaymentEvent>(e => e.UserId == requestUser && e.PaymentProviderTransactionId == "ORDER")))
                .Returns(Task.CompletedTask);
        var transactions = new TransactionService(NullLogger<TransactionService>.Instance, db,
            new UserService(NullLogger<UserService>.Instance, db), Mock.Of<ITransactionEventProducer>(), null,
            new RuleEngine(NullLogger<RuleEngine>.Instance, db));
        var controller = new GooglePayController(NullLogger<GooglePayController>.Instance, publisher.Object,
            transactions, payments.Object, new ProductService(NullLogger<ProductService>.Instance, db, null), db);

        var result = await controller.VerifyPurchase(new GooglePlayPurchaseRequest
        {
            ProductId = "coins", PackageName = "package", PurchaseToken = "token", UserId = requestUser
        });

        Assert.That(result.Result, valid ? Is.TypeOf<OkObjectResult>() : Is.TypeOf<BadRequestObjectResult>());
        Assert.That(((ObjectResult)result.Result).Value, Is.TypeOf<GooglePlayPurchaseResponse>().With.Property("IsValid").EqualTo(valid));
        Assert.That(await db.FiniteTransactions.CountAsync(), Is.EqualTo(valid || priorBuyer != null ? 1 : 0));
        Assert.That(user.Balance, Is.EqualTo(valid ? 100 : 0));
        publisher.Verify(p => p.AcknowledgeProductPurchaseAsync("package", "coins", "token"),
            valid && acknowledged == 0 ? Times.Once() : Times.Never());
        payments.Verify(p => p.ProduceEvent(It.IsAny<PaymentEvent>()), newCredit ? Times.Once() : Times.Never());
        payments.VerifyNoOtherCalls();
    }
}
