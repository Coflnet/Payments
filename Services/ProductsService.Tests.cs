using Coflnet.Payments.Models;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using System;
using NUnit.Framework;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Payments.Controllers;

namespace Coflnet.Payments.Services;

public class ProductsServiceTests
{
    private SqliteConnection _connection;
    private DbContextOptions<PaymentContext> _contextOptions;
    private PaymentContext context;
    private ProductService service;
    private GroupService groupService;
    private PurchaseableProduct extendsLowTier;
    [SetUp]
    public async Task Setup()
    {
        // Create and open a connection. This creates the SQLite in-memory database, which will persist until the connection is closed
        // at the end of the test (see Dispose below).
        _connection = new SqliteConnection("Filename=:memory:");
        _connection.Open();

        // These options will be used by the context instances in this test suite, including the connection opened above.
        _contextOptions = new DbContextOptionsBuilder<PaymentContext>()
            .UseSqlite(_connection)
            .EnableSensitiveDataLogging()
            .Options;

        // Create the schema and seed some data
        context = new PaymentContext(_contextOptions);

        context.Database.EnsureCreated();
        groupService = new GroupService(NullLogger<GroupService>.Instance, context);
        service = new ProductService(NullLogger<ProductService>.Instance, context, groupService);

        extendsLowTier = CreateProduct("test", Product.ProductType.SERVICE);

        context.SaveChanges();
    }

    private static PurchaseableProduct CreateProduct(string slug, Product.ProductType type)
    {
        return new PurchaseableProduct
        {
            Title = "Test",
            Slug = slug,
            Description = "Test",
            Cost = 1,
            OwnershipSeconds = 10,
            Type = type
        };
    }

    [Test]
    public async Task RetiredHostingIsHiddenFromCatalogLists()
    {
        context.Products.AddRange(CreateProduct("vps", Product.ProductType.SERVICE), CreateProduct("vps+", Product.ProductType.SERVICE), extendsLowTier);
        await context.SaveChangesAsync();
        var controller = new ProductsController(NullLogger<ProductsController>.Instance, context, service,
            new RuleEngine(NullLogger<RuleEngine>.Instance, context));

        Assert.That((await controller.GetAll(amount: 1)).Select(product => product.Slug), Is.EqualTo(new[] { "test" }));
        Assert.That((await controller.GetServices(amount: 1)).Select(product => product.Slug), Is.EqualTo(new[] { "test" }));
        Assert.That(await controller.GetAdjusted("buyer", new[] { "vps", "vps+" }), Is.Empty);
        Assert.That(await controller.Get("vps"), Is.Not.Null);
    }

    [Test]
    public async Task AddProduct()
    {
        var product = extendsLowTier;
        await service.UpdateOrAddProduct(product);

        var loadedProduct = await service.GetProduct("test");
        Assert.That(product.Title, Is.EqualTo(loadedProduct.Title));
        Assert.That(product.Slug, Is.EqualTo(loadedProduct.Slug));
        Assert.That(product.Description, Is.EqualTo(loadedProduct.Description));
        Assert.That(product.Cost, Is.EqualTo(loadedProduct.Cost));
        Assert.That(product.OwnershipSeconds, Is.EqualTo(loadedProduct.OwnershipSeconds));
        Assert.That(product.Type, Is.EqualTo(loadedProduct.Type));
    }

    public async Task AddTopupProduct()
    {
        var product = new TopUpProduct
        {
            Title = "Test",
            Slug = "test",
            Description = "Test",
            Cost = 1,
            OwnershipSeconds = 1,
            Type = Product.ProductType.TOP_UP
        };
        await service.UpdateTopUpProduct(product);

        var loadedProduct = await service.GetTopupProduct("test");
        Assert.That(product.Title, Is.EqualTo(loadedProduct.Title));
        Assert.That(product.Slug, Is.EqualTo(loadedProduct.Slug));
        Assert.That(product.Description, Is.EqualTo(loadedProduct.Description));
        Assert.That(product.Cost, Is.EqualTo(loadedProduct.Cost));
        Assert.That(product.OwnershipSeconds, Is.EqualTo(loadedProduct.OwnershipSeconds));
        Assert.That(product.Type, Is.EqualTo(loadedProduct.Type));
    }

    [Test]
    public async Task ProductIsInGroup()
    {
        var product = extendsLowTier;
        await service.UpdateOrAddProduct(product);

        await groupService.AddProductToGroup(product, "mygroup");
        var loadedGroup = await groupService.GetGroup("mygroup");
        Assert.That(loadedGroup.Products.Count, Is.EqualTo(1));
        Assert.That(loadedGroup.Products.First().Slug, Is.EqualTo(product.Slug));
    }
    [Test]
    public async Task UserOwnsProductInGroup()
    {
        var product = extendsLowTier;

        var userService = new UserService(NullLogger<UserService>.Instance, context);
        var transactionService = new TransactionService(NullLogger<TransactionService>.Instance, context, userService, new NullTransationProducer(), null, null);
        var userController = new UserController(NullLogger<UserController>.Instance, context, transactionService, userService, null);

        await service.UpdateOrAddProduct(product);

        var otherProduct = new PurchaseableProduct
        {
            Title = "Different",
            Slug = "different",
            Description = "Test",
            Cost = 1,
            OwnershipSeconds = 100,
            Type = Product.ProductType.COLLECTABLE
        };

        await service.UpdateOrAddProduct(otherProduct);
        await groupService.AddProductToGroup(otherProduct, "mygroup");

        await groupService.AddProductToGroup(product, "mygroup");
        var loadedGroup = await groupService.GetGroup("mygroup");
        Assert.That(loadedGroup.Products.Count, Is.EqualTo(2));

        var user = await userService.GetOrCreate("u1");
        user.Balance = 10000;
        await context.SaveChangesAsync();
        await userController.Purchase("u1", "different");
        var expires = await userController.GetLongest("u1", new() { "mygroup" });
        Assert.That(expires, Is.GreaterThan(DateTime.UtcNow.AddSeconds(10)));
    }

    [Test]
    public async Task GetUsersReturnsDistinctActiveDirectAndGroupOwners()
    {
        var groupedProduct = CreateProduct("grouped", Product.ProductType.SERVICE);
        await service.UpdateOrAddProduct(extendsLowTier);
        await service.UpdateOrAddProduct(groupedProduct);
        await groupService.AddProductToGroup(groupedProduct, extendsLowTier.Slug);

        var directOwner = new User { ExternalId = "direct", Owns = new() };
        var groupOwner = new User { ExternalId = "group", Owns = new() };
        var expiredOwner = new User { ExternalId = "expired", Owns = new() };
        context.OwnerShips.AddRange(
            new OwnerShip { User = directOwner, Product = extendsLowTier, Expires = DateTime.UtcNow.AddMinutes(1) },
            new OwnerShip { User = directOwner, Product = extendsLowTier, Expires = DateTime.UtcNow.AddMinutes(2) },
            new OwnerShip { User = groupOwner, Product = groupedProduct, Expires = DateTime.UtcNow.AddMinutes(1) },
            new OwnerShip { User = expiredOwner, Product = extendsLowTier, Expires = DateTime.UtcNow.AddMinutes(-1) });
        await context.SaveChangesAsync();

        var controller = new ProductsController(
            NullLogger<ProductsController>.Instance,
            context,
            service,
            new RuleEngine(NullLogger<RuleEngine>.Instance, context));

        var users = await controller.GetUsers(extendsLowTier.Slug);

        Assert.That(users, Is.EquivalentTo(new[] { "direct", "group" }));
    }

    [Test]
    public async Task InGroupExtendsBaseService()
    {
        const string highTier = "test";
        var userService = new UserService(NullLogger<UserService>.Instance, context);
        var groupService = new GroupService(NullLogger<GroupService>.Instance, context);
        var ruleEngine = new RuleEngine(NullLogger<RuleEngine>.Instance, context);
        var transactionService = new TransactionService(NullLogger<TransactionService>.Instance, context, userService, new NullTransationProducer(), null, ruleEngine);

        extendsLowTier.Type = Product.ProductType.SERVICE;
        var lowTierProduct = CreateProduct("lowTier", Product.ProductType.SERVICE);
        await service.UpdateOrAddProduct(lowTierProduct);
        await groupService.AddProductToGroup(extendsLowTier, extendsLowTier.Slug);
        await groupService.AddProductToGroup(extendsLowTier, lowTierProduct.Slug);

        var user = await userService.GetOrCreate("u1");
        user.Balance = 10000;
        await context.SaveChangesAsync();

        var groups = await groupService.GetGroup(lowTierProduct.Slug);
        var testgroups = await groupService.GetGroup(highTier);


        var allOwnerShipsPrev = await context.Users.SelectMany(u => u.Owns).ToListAsync();

        await transactionService.PurchaseServie(extendsLowTier.Slug, user.ExternalId, 1, highTier);

        var allOwnerShips = await context.Users.SelectMany(u => u.Owns).ToListAsync();
        //Assert.AreEqual(2, allOwnerShips.Count());
        var expiry = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        Console.WriteLine("expiry: " + expiry);
        // both services expire in 10 seconds
        Assert.That(await userService.GetLongest(user.ExternalId, new() { extendsLowTier.Slug }), Is.EqualTo(expiry).Within(TimeSpan.FromSeconds(1)));
        Assert.That(await userService.GetLongest(user.ExternalId, new() { lowTierProduct.Slug }), Is.EqualTo(expiry).Within(TimeSpan.FromSeconds(1)));
        Assert.That(allOwnerShips.First(o => o.Product == extendsLowTier).Expires, Is.EqualTo(expiry).Within(TimeSpan.FromSeconds(1)));


        await transactionService.PurchaseServie(lowTierProduct.Slug, user.ExternalId, 1, highTier);
        allOwnerShips = await context.Users.SelectMany(u => u.Owns).ToListAsync();
        Assert.That(allOwnerShips.Count(), Is.EqualTo(2), Newtonsoft.Json.JsonConvert.SerializeObject(allOwnerShips, Newtonsoft.Json.Formatting.Indented));
        // only one product has been extended
        Assert.That(await userService.GetLongest(user.ExternalId, new() { lowTierProduct.Slug }), Is.EqualTo(DateTime.UtcNow + TimeSpan.FromSeconds(20)).Within(TimeSpan.FromSeconds(1)));
        Assert.That(await userService.GetLongest(user.ExternalId, new() { extendsLowTier.Slug }), Is.EqualTo(expiry).Within(TimeSpan.FromSeconds(1)));

        // product has been extended again
        await transactionService.PurchaseServie(lowTierProduct.Slug, user.ExternalId, 1, "second buy");
        Assert.That(await userService.GetLongest(user.ExternalId, new() { lowTierProduct.Slug }), Is.EqualTo(DateTime.UtcNow + TimeSpan.FromSeconds(30)).Within(TimeSpan.FromSeconds(1)));
        // product has been extended again
        await transactionService.PurchaseServie(extendsLowTier.Slug, user.ExternalId, 1, "second buy");
        Assert.That(await userService.GetLongest(user.ExternalId, new() { lowTierProduct.Slug }), Is.EqualTo(DateTime.UtcNow + TimeSpan.FromSeconds(40)).Within(TimeSpan.FromSeconds(1)));

    }

    public class NullTransationProducer : ITransactionEventProducer
    {
        public Task ProduceEvent(TransactionEvent transactionEvent)
        {
            return Task.CompletedTask;
        }
    }
}
