using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using NUnit.Framework;

namespace Payments.Migrations;

/// <summary>Production applies the hand-written .cockroach.sql, other databases the EF migration: both backfill the same rows</summary>
public class PaymentRequestFailuresScriptTests
{
    private const string MigrationId = "20261208195336_PaymentRequestFailures";

    private static string Script()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Payments.csproj")))
            directory = directory.Parent;
        Assert.That(directory, Is.Not.Null, "the project directory");
        return Lf(File.ReadAllText(Path.Combine(directory.FullName, "Migrations", MigrationId + ".cockroach.sql")));
    }

    private static string Lf(string text) => text.Replace("\r\n", "\n");

    [Test]
    public void TheScriptRunsTheBackfillOfTheMigrationVerbatimAndPreviewsItFirst()
    {
        var script = Script();
        var update = PaymentRequestFailures.GrantedBackfill.Replace("\r\n", "\n");
        var preview = "SELECT count(*) AS \"CheckoutsToMarkGranted\",\n  count(*) FILTER (WHERE "
            + Lf(PaymentRequestFailures.AmbiguousStripeWindow).Replace("\n", "\n  ") + ") AS \"StripeWindowsToCheckByHand\"\n"
            + "FROM \"PaymentRequests\" AS r\nWHERE " + Lf(PaymentRequestFailures.GrantedBackfillCondition) + ";";

        Assert.That(script, Does.Contain(update));
        Assert.That(script.IndexOf(preview, StringComparison.Ordinal), Is.GreaterThan(-1).And.LessThan(script.IndexOf(update, StringComparison.Ordinal)));
        Assert.That(script, Does.Contain($"VALUES ('{MigrationId}', '10.0.7')"));
    }

    [Test]
    public void TheScriptStopsBeforeTheUniqueIndexWhenCoinGateRequestsExist()
    {
        var script = Script();
        var precheck = script.IndexOf(
            "SELECT 1/0 WHERE EXISTS (SELECT 1 FROM \"PaymentRequests\" WHERE \"Provider\" = 'coingate');", StringComparison.Ordinal);
        var uniqueIndex = script.IndexOf("CREATE UNIQUE INDEX", StringComparison.Ordinal);

        Assert.That(precheck, Is.GreaterThan(-1).And.LessThan(uniqueIndex), "errexit only stops on an error, a printed count does not");
        Assert.That(script, Does.Contain("\"division by zero\" error here means CoinGate requests exist"));
    }

    [Test]
    public void TheHeaderListsTheStripeCheckoutsToCheckByHand()
    {
        var listing = "WHERE r.\"State\" = 5 AND r.\"ExtendsSubscriptionId\" IS NULL";
        var ambiguous = "\n--   AND " + Lf(PaymentRequestFailures.AmbiguousStripeWindow).Replace("\n", "\n-- ") + ";";

        Assert.That(Script(), Does.Contain(listing).And.Contain(ambiguous));
    }

    [Test]
    public void TheBackfillOnlyMarksCheckoutsWithARecordedPaymentOrATrial()
    {
        var condition = PaymentRequestFailures.GrantedBackfillCondition;

        Assert.That(condition, Does.Contain("\"PaymentRecords\"").And.Contain("\"IsSubscriptionPayment\"").And.Contain("\"TrialUsages\""));
        Assert.That(condition, Does.Contain("r.\"GrantedAt\" IS NULL"), "rerunnable: only unset values");
    }

    /// <summary>Run the production script against old checkout rows in an isolated schema.</summary>
    [Test]
    public async Task ScriptAddsFailureTrackingAndBackfillsGrantedCheckouts_OnCockroachDb()
    {
        var connectionString = Environment.GetEnvironmentVariable("COCKROACH_TEST_CONNECTION");
        if (string.IsNullOrEmpty(connectionString))
            Assert.Ignore("Set COCKROACH_TEST_CONNECTION to run the CockroachDB integration test.");

        var schema = $"payment_failures_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE SCHEMA {schema}";
        await command.ExecuteNonQueryAsync();
        try
        {
            command.CommandText = $"SET search_path TO {schema}";
            await command.ExecuteNonQueryAsync();
            await ExecuteStatements(command, LegacyCheckouts);
            await ExecuteStatements(command, Script());
            await AssertMigrationApplied(command);
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA {schema} CASCADE";
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task ExecuteStatements(NpgsqlCommand command, string sql)
    {
        // This script uses line comments and has no semicolons inside SQL literals. Run each statement in its own transaction as in cockroach sql.
        var uncommented = string.Join('\n', sql.Split('\n').Where(line => !line.TrimStart().StartsWith("--", StringComparison.Ordinal)));
        foreach (var statement in uncommented.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task AssertMigrationApplied(NpgsqlCommand command)
    {
        command.CommandText = """
            SELECT count(*) FROM "PaymentRequests"
            WHERE "FailureReason" IS NULL AND "ProviderCode" IS NULL AND "ProviderDeclineCode" IS NULL
              AND "CheckoutSessionId" IS NULL AND "RenewalSubscriptionId" IS NULL
              AND "Currency" IS NULL AND "FailedTries" = 0
            """;
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(4), "existing checkouts get empty failure details and zero tries");

        command.CommandText = """
            SELECT array_agg("Id" ORDER BY "Id") FROM "PaymentRequests"
            WHERE "GrantedAt" IS NOT NULL
            """;
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(new[] { 1, 2 }),
            "a rejected Stripe checkout must not inherit the same buyer's nearby trial on another plan");
        command.CommandText = """SELECT count(*) FROM "PaymentRequests" WHERE "GrantedAt" = "UpdatedAt" """;
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(2), "grants use the last checkout activity time");

        command.CommandText = """
            SELECT count(DISTINCT index_name) FROM [SHOW INDEXES FROM "PaymentRequests"]
            WHERE (index_name = 'IX_PaymentRequests_SessionId_Provider' AND non_unique)
               OR (index_name = 'IX_PaymentRequests_SessionId_Provider_Recorded' AND NOT non_unique)
            """;
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(2));
        command.CommandText = $"""SELECT "ProductVersion" FROM "__EFMigrationsHistory" WHERE "MigrationId" = '{MigrationId}' """;
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo("10.0.7"));
    }

    private const string LegacyCheckouts = """
        CREATE TABLE "__EFMigrationsHistory" ("MigrationId" VARCHAR(150) PRIMARY KEY, "ProductVersion" VARCHAR(32) NOT NULL);
        CREATE TABLE "Product" ("Id" INT PRIMARY KEY, "Type" INT NOT NULL);
        CREATE TABLE "Subscriptions" ("ProviderSlug" TEXT, "UserId" TEXT, "ExternalId" TEXT, "CreatedAt" TIMESTAMPTZ, "ProductId" INT);
        CREATE TABLE "PaymentRecords" ("Provider" TEXT, "IsSubscriptionPayment" BOOL, "ExternalTransactionId" TEXT);
        CREATE TABLE "TrialUsages" ("ExternalSubscriptionId" TEXT);
        CREATE TABLE "PaymentRequests" (
            "Id" INT PRIMARY KEY, "UserId" TEXT, "SessionId" TEXT, "Provider" TEXT, "State" INT,
            "ProductIdId" INT, "ExtendsSubscriptionId" TEXT, "CreatedAt" TIMESTAMPTZ, "UpdatedAt" TIMESTAMPTZ
        );
        INSERT INTO "Product" VALUES (1, 1), (2, 1);
        INSERT INTO "PaymentRequests" VALUES
            (1, 'payer', 'paid', 'paypal', 5, 1, NULL, '2026-12-01', '2026-12-02'),
            (2, 'trial-user', 'trial-checkout', 'stripe', 5, 1, NULL, '2026-12-01', '2026-12-02'),
            (3, 'unpaid-user', 'unpaid', 'paypal', 5, 1, NULL, '2026-12-01', '2026-12-02'),
            (4, 'trial-user', 'rejected-checkout', 'stripe', 5, 2, NULL, '2026-12-01', '2026-12-02');
        INSERT INTO "Subscriptions" VALUES
            ('paypal', 'payer', 'paid', '2026-12-01', 1),
            ('stripe', 'trial-user', 'trial-subscription', '2026-12-01', 1),
            ('paypal', 'unpaid-user', 'unpaid', '2026-12-01', 1);
        INSERT INTO "PaymentRecords" VALUES ('paypal', true, 'paid');
        INSERT INTO "TrialUsages" VALUES ('trial-subscription');
        """;
}
