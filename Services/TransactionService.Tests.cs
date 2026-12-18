using Coflnet.Payments.Models;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using System;
using NUnit.Framework;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Coflnet.Payments.Services;

public class TransactionServiceTests
{
    private SqliteConnection _connection;
    private DbContextOptions<PaymentContext> _contextOptions;
    private PaymentContext context;
    private TransactionService transactionService;
    private UserService userService;

    [SetUp]
    public async Task Setup()
    {
        _connection = new SqliteConnection("Filename=:memory:");
        _connection.Open();

        _contextOptions = new DbContextOptionsBuilder<PaymentContext>()
            .UseSqlite(_connection)
            .EnableSensitiveDataLogging()
            .Options;

        context = new PaymentContext(_contextOptions);
        context.Database.EnsureCreated();

        userService = new UserService(NullLogger<UserService>.Instance, context);
    var ruleEngine = new Coflnet.Payments.Services.RuleEngine(NullLogger<Coflnet.Payments.Services.RuleEngine>.Instance, context);
    transactionService = new TransactionService(NullLogger<TransactionService>.Instance, context, userService, new NullTransationProducer(), null, ruleEngine);

        // seed a topup product and a purchaseable product
        var topup = new TopUpProduct { Title = "TopUp", Slug = "topup-test", ProviderSlug = "test", Cost = 10, OwnershipSeconds = 0, Type = Product.ProductType.TOP_UP };
        context.TopUpProducts.Add(topup);

        var svc = new PurchaseableProduct { Title = "Service", Slug = "svc-test", Cost = 5, OwnershipSeconds = 60, Type = Product.ProductType.SERVICE };
        context.Products.Add(svc);

        var refund = new PurchaseableProduct { Title = "Refund", Slug = "revert", Cost = 1, Type = Product.ProductType.VARIABLE_PRICE };
        context.Products.Add(refund);

        await context.SaveChangesAsync();
    }

    [TearDown]
    public void TearDown()
    {
        _connection?.Close();
    }

    [Test]
    public async Task AmbientTransaction_IsReused_ByServiceMethods()
    {
        // create a user
        var user = await userService.GetOrCreate("u-test");
        user.Balance = 0;
        await context.SaveChangesAsync();

        // start an outer transaction and call AddTopUp and PurchaseService which should reuse the ambient transaction
        await using var tx = await transactionService.StartDbTransaction();
        try
        {
            await transactionService.AddTopUp(context.TopUpProducts.First().Id, user.ExternalId, "ref-ambient");
            // purchase a service using PurchaseService which uses AcquireTransactionIfNoneAsync internally
            await transactionService.PurchaseService("svc-test", user.ExternalId, 1, "ref-ambient-svc", context.Products.First());

            // commit outer transaction
            await tx.CommitAsync();
        }
        finally
        {
            await tx.DisposeAsync();
        }

        // verify transactions were created and user balance updated
        var ft = await context.FiniteTransactions.Where(t => t.Reference == "ref-ambient").FirstOrDefaultAsync();
    Assert.That(ft, Is.Not.Null, "TopUp transaction should be present after commit");
    var svcTrans = await context.FiniteTransactions.Where(t => t.Reference == "ref-ambient-svc").FirstOrDefaultAsync();
    Assert.That(svcTrans, Is.Not.Null, "Service purchase transaction should be present after commit");
    var refreshed = await userService.GetOrCreate(user.ExternalId);
    Assert.That(refreshed.Balance, Is.EqualTo(10 - 5));
    }

    [Test]
    public async Task ServicePurchaseReplayIsDetectedBeforeBalanceCheck()
    {
        var user = await userService.GetOrCreate("replay-user");
        user.Balance = 5;
        await context.SaveChangesAsync();
        var product = await context.Products.SingleAsync(item => item.Slug == "svc-test");

        await transactionService.PurchaseService(
            product.Slug,
            user.ExternalId,
            1,
            "stable-reference",
            product);

        Assert.That(
            Assert.ThrowsAsync<TransactionService.DupplicateTransactionException>(() =>
                transactionService.PurchaseService(
                    product.Slug,
                    user.ExternalId,
                    1,
                    "stable-reference",
                    product)),
            Is.Not.Null);
        Assert.That(user.Balance, Is.Zero);
    }

    [TestCase("vps")]
    [TestCase("vps+")]
    public async Task RetiredHostingCannotBePurchased(string slug)
    {
        var product = new PurchaseableProduct { Slug = slug, Type = Product.ProductType.SERVICE, Cost = 5, OwnershipSeconds = 60 };
        var user = new User { ExternalId = "buyer", Balance = 20 };
        context.AddRange(product, user);
        await context.SaveChangesAsync();
        var licenses = new LicenseService(context, NullLogger<LicenseService>.Instance, userService, transactionService, new NullTransationProducer());

        Assert.ThrowsAsync<ApiException>(() => transactionService.PurchaseProduct(slug, user.ExternalId));
        Assert.ThrowsAsync<ApiException>(() => transactionService.PurchaseServie(slug, user.ExternalId, 1, "service"));
        Assert.ThrowsAsync<ApiException>(() => transactionService.PurchaseServiceDeclared(slug, user.ExternalId, new ServicePurchaseRequest()));
        Assert.ThrowsAsync<ApiException>(() => transactionService.PurchaseService(slug, user.ExternalId, 1, "renewal", product, "sub"));
        Assert.ThrowsAsync<ApiException>(() => licenses.PurchaseLicense(user.ExternalId, slug, "target", "license"));
        Assert.That(user.Balance, Is.EqualTo(20));
        Assert.That(await context.FiniteTransactions.AnyAsync(), Is.False);
        Assert.That(await context.OwnerShips.AnyAsync(), Is.False);
        Assert.That(await context.Licenses.AnyAsync(), Is.False);
    }

    [Test]
    public async Task ServicePurchase_NegativeCountCannotCreditBalance()
    {
        var product = new PurchaseableProduct
        {
            Title = "Premium Plus 100",
            Slug = "premium_plus-100",
            Cost = 100,
            OwnershipSeconds = 3600,
            Type = Product.ProductType.SERVICE
        };
        context.Products.Add(product);
        var user = await userService.GetOrCreate("negative-count-user");
        await context.SaveChangesAsync();

        var error = Assert.ThrowsAsync<ApiException>(() =>
            transactionService.PurchaseServie(
                product.Slug,
                user.ExternalId,
                -216,
                "vjUvnaxguCAZ9ANY8RLvlSsDYPDZ3DxUpvZQAOLCA8B9D3fw"));

        Assert.That(error?.Message, Is.EqualTo("invalid service purchase count"));
        Assert.That(user.Balance, Is.Zero);
        Assert.That(await context.FiniteTransactions.AnyAsync(t =>
            t.User == user && t.Product == product), Is.False);
        Assert.That(await context.OwnerShips.AnyAsync(o =>
            o.User == user && o.Product == product), Is.False);
    }

    [Test]
    public async Task OwnedTransaction_IsRolledBack_OnException_AndNoAmbientRemains()
    {
        // call AddTopUp with an invalid user id so CreateTransactionInTransaction will throw and the owned transaction should be rolled back and disposed
    var ex = NUnit.Framework.Assert.ThrowsAsync<ApiException>(async () => await transactionService.AddTopUp(context.TopUpProducts.First().Id, "nonexistent-user", "ref-bad"));

    // after exception there must be no current transaction left open
        Assert.That(context.Database.CurrentTransaction, Is.Null, "No ambient transaction should remain after rollback/dispose");
    }

    [Test]
    public async Task ApplyTopUpRefund_DeductsProportionalBalance_AndIsIdempotent()
    {
        var user = await userService.GetOrCreate("partial-refund-user");
        var topup = await context.TopUpProducts.FirstAsync();
        await transactionService.AddTopUp(topup.Id, user.ExternalId, "partial-refund-order", 21600);

        var applied = await transactionService.ApplyTopUpRefund("partial-refund-order", 8656, 3055, "test");
        var balance = await context.Users
            .Where(u => u.ExternalId == user.ExternalId)
            .Select(u => u.Balance)
            .SingleAsync();

        Assert.That(applied, Is.EqualTo(7623m));
        Assert.That(balance, Is.EqualTo(13977m));

        var duplicateApplied = await transactionService.ApplyTopUpRefund("partial-refund-order", 8656, 3055, "test");
        var duplicateBalance = await context.Users
            .Where(u => u.ExternalId == user.ExternalId)
            .Select(u => u.Balance)
            .SingleAsync();
        var refundTransactions = await context.FiniteTransactions
            .CountAsync(t => t.Reference.StartsWith("refund transaction "));

        Assert.That(duplicateApplied, Is.Zero);
        Assert.That(duplicateBalance, Is.EqualTo(13977m));
        Assert.That(refundTransactions, Is.EqualTo(1));
    }

    [TestCase("transfer", -1)]
    [TestCase("transfer", 1)]
    [TestCase("revert", -1)]
    [TestCase("revert", 1)]
    public async Task RevertPurchase_CannotReverseTransfersOrRefunds(string slug, int amount)
    {
        var user = await userService.GetOrCreate("revert-guard");
        user.Balance = 100;
        var product = await context.Products.SingleOrDefaultAsync(p => p.Slug == slug)
            ?? new PurchaseableProduct { Slug = slug, Type = Product.ProductType.TOP_UP };
        var original = new FiniteTransaction { User = user, Product = product, Amount = amount, Reference = "guard" };
        context.Add(original);
        await context.SaveChangesAsync();

        Assert.ThrowsAsync<ApiException>(() => transactionService.RevertPurchase(user.ExternalId, original.Id));
        Assert.That(user.Balance, Is.EqualTo(100));
        Assert.That(await context.FiniteTransactions.CountAsync(), Is.EqualTo(1));
    }

    [TestCase(0, 0, 1)]
    [TestCase(-1, 10, 1)]
    [TestCase(-10, 5, 2)]
    public void GetRevertPurchaseCount_NeverReturnsZero(decimal amount, decimal cost, int expected)
    {
        Assert.That(TransactionService.GetRevertPurchaseCount(amount, cost), Is.EqualTo(expected));
    }

    [Test]
    public async Task RevertPurchase_ZeroCostTransaction_DoesNotDivideByZero()
    {
        var user = await userService.GetOrCreate("zero-cost-revert-user");
        var zeroCostProduct = new PurchaseableProduct
        {
            Title = "Free service",
            Slug = "free-service",
            Cost = 0,
            OwnershipSeconds = 60,
            Type = Product.ProductType.SERVICE
        };
        context.Products.Add(zeroCostProduct);
        await context.SaveChangesAsync();

        var original = new FiniteTransaction
        {
            User = user,
            Product = zeroCostProduct,
            Amount = 0,
            Reference = "zero-cost-purchase"
        };
        context.FiniteTransactions.Add(original);
        await context.SaveChangesAsync();

        var reverted = await transactionService.RevertPurchase(user.ExternalId, original.Id);

        Assert.That(reverted.Amount, Is.Zero);
        Assert.That(
            await context.FiniteTransactions.AnyAsync(t => t.Reference == $"revert transaction {original.Id}"),
            Is.True);
    }

    [Test]
    public async Task RevertPurchase_DiscountedTransaction_ReversesExactAmount()
    {
        var user = await userService.GetOrCreate("discounted-revert-user");
        var product = await context.Products.SingleAsync(p => p.Slug == "svc-test");
        product.Cost = 10;

        var original = new FiniteTransaction
        {
            User = user,
            Product = product,
            Amount = -1,
            Reference = "discounted-purchase"
        };
        context.FiniteTransactions.Add(original);
        await context.SaveChangesAsync();

        var reverted = await transactionService.RevertPurchase(user.ExternalId, original.Id);

        Assert.That(reverted.Amount, Is.EqualTo(1));
        Assert.That((await userService.GetOrCreate(user.ExternalId)).Balance, Is.EqualTo(1));
    }

    [Test]
    public async Task ApplyTopUpRefund_ProgressiveRefundsApplyOnlyDelta_AndFullRefundRemovesRemainder()
    {
        var user = await userService.GetOrCreate("progressive-refund-user");
        var topup = await context.TopUpProducts.FirstAsync();
        await transactionService.AddTopUp(topup.Id, user.ExternalId, "progressive-refund-order", 21600);

        var firstDelta = await transactionService.ApplyTopUpRefund("progressive-refund-order", 10000, 2500, "test");
        var secondDelta = await transactionService.ApplyTopUpRefund("progressive-refund-order", 10000, 5000, "test");
        var finalDelta = await transactionService.ApplyTopUpRefund("progressive-refund-order", 10000, 10000, "test");
        var balance = await context.Users
            .Where(u => u.ExternalId == user.ExternalId)
            .Select(u => u.Balance)
            .SingleAsync();

        Assert.That(firstDelta, Is.EqualTo(5400m));
        Assert.That(secondDelta, Is.EqualTo(5400m));
        Assert.That(finalDelta, Is.EqualTo(10800m));
        Assert.That(balance, Is.Zero);
    }

    public class NullTransationProducer : ITransactionEventProducer
    {
        public Task ProduceEvent(TransactionEvent transactionEvent)
        {
            return Task.CompletedTask;
        }
    }
}
