using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Coflnet.Payments.Models
{
    /// <summary>
    /// <see cref="DbContext"/> fro Payments
    /// </summary>
    public class PaymentContext : DbContext
    {
        /// <summary>
        /// Users who can make transactions, buy and own things 
        /// </summary>
        /// <value></value>
        public DbSet<User> Users { get; set; }
        /// <summary>
        /// Transactions created by <see cref="Users"/>
        /// Can not be chaned once created
        /// </summary>
        /// <value></value>
        public DbSet<FiniteTransaction> FiniteTransactions { get; set; }
        /// <summary>
        /// Not yet finished Transactions created by a <see cref="Users"/>
        /// may be updated/delted
        /// </summary>
        /// <value></value>
        public DbSet<PlanedTransaction> PlanedTransactions { get; set; }
        /// <summary>
        /// Purchaseable Proucts
        /// </summary>
        /// <value></value>
        public DbSet<PurchaseableProduct> Products { get; set; }
        /// <summary>
        /// TopUp options
        /// </summary>
        /// <value></value>
        public DbSet<TopUpProduct> TopUpProducts { get; set; }
        /// <summary>
        /// Groups of <see cref="Product"/>
        /// </summary>
        /// <value></value>
        public DbSet<Group> Groups { get; set; }
        /// <summary>
        /// Rules to be applied before purchase
        /// </summary>
        public DbSet<Rule> Rules { get; set; }
        /// <summary>
        /// Things a <see cref="User"/> owns
        /// </summary>
        public DbSet<OwnerShip> OwnerShips { get; set; }
        /// <summary>
        /// Payment requests
        /// </summary>
        public DbSet<PaymentRequest> PaymentRequests { get; set; }
        /// <summary>
        /// Licenses owned by one user
        /// </summary>
        public DbSet<License> Licenses { get; set; }
        public DbSet<TierSlot> TierSlots { get; set; }
        public DbSet<TierSlotGrant> TierSlotGrants { get; set; }
        /// <summary>
        /// User subscriptions
        /// </summary>
        public DbSet<UserSubscription> Subscriptions { get; set; }
        public DbSet<SubscriptionPlanChange> SubscriptionPlanChanges { get; set; }
        public DbSet<RefundedSubscriptionInvoice> RefundedSubscriptionInvoices { get; set; }
        /// <summary>
        /// Switches of running subscriptions to a longer term (4 → 13/52 weeks, 13 → 52)
        /// </summary>
        public DbSet<SubscriptionTermSwitch> SubscriptionTermSwitches { get; set; }
        /// <summary>
        /// Trial usage records to prevent multiple trials per user/product
        /// </summary>
        public DbSet<TrialUsage> TrialUsages { get; set; }
        /// <summary>
        /// Creator codes for discounts and revenue attribution
        /// </summary>
        public DbSet<CreatorCode> CreatorCodes { get; set; }
        /// <summary>
        /// Revenue records from creator code usage
        /// </summary>
        public DbSet<CreatorCodeRevenue> CreatorCodeRevenues { get; set; }
        /// <summary>
        /// Discount codes validated locally for direct providers
        /// </summary>
        public DbSet<DiscountCode> DiscountCodes { get; set; }
        /// <summary>
        /// PayPal billing plans created per subscription product, period and currency
        /// </summary>
        public DbSet<PayPalPlan> PayPalPlans { get; set; }
        /// <summary>
        /// Authoritative payment records for tax compliance reporting.
        /// Tracks exact amounts paid, taxes, fees, discounts per transaction.
        /// </summary>
        public DbSet<PaymentRecord> PaymentRecords { get; set; }
        public DbSet<ServicePerformanceDeclaration> ServicePerformanceDeclarations { get; set; }
        public DbSet<PaymentConfirmationOutbox> PaymentConfirmationOutbox { get; set; }

        /// <summary>
        /// Creates a new instance of <see cref="PaymentContext"/>
        /// </summary>
        /// <param name="options"></param>
        public PaymentContext(DbContextOptions<PaymentContext> options)
        : base(options)
        {
        }

        /// <summary>The unique index over the payment requests the failure recording creates (failed renewals, CoinGate orders)</summary>
        public const string OwnRowsUniqueIndex = "IX_PaymentRequests_SessionId_Provider_Recorded";
        /// <summary>Which payment requests <see cref="OwnRowsUniqueIndex"/> covers (Npgsql, CockroachDB and Sqlite syntax)</summary>
        public const string OwnRowsFilter = "\"RenewalSubscriptionId\" IS NOT NULL OR \"Provider\" = 'coingate'";

        /// <summary>
        /// Configures additional relations and indexes
        /// </summary>
        /// <param name="modelBuilder"></param>
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<User>(entity =>
            {
                entity.HasIndex(e => e.ExternalId).IsUnique();
                entity.HasIndex(e => e.Ip);
            });

            modelBuilder.Entity<PaymentRequest>(entity =>
            {
                entity.HasIndex(e => e.DeviceFingerprint);
                entity.HasIndex(e => e.CreateOnIp);
                entity.HasIndex(e => new { e.CreatedAt, e.SessionId });
                entity.HasIndex(e => new { e.Provider, e.State, e.UpdatedAt });
                entity.HasIndex(e => new { e.State, e.UpdatedAt });
                // webhooks find the request of a checkout, a failed renewal or a CoinGate order by the provider's id
                entity.HasIndex(e => new { e.SessionId, e.Provider });
                // the rows the failure recording creates itself exist once per provider id, so concurrent webhooks of one failure can
                // not create two; checkout rows are left out (they are created by the checkout, and older ones may repeat an id)
                entity.HasIndex(e => new { e.SessionId, e.Provider }, OwnRowsUniqueIndex).IsUnique()
                    .HasFilter(OwnRowsFilter);
            });
            modelBuilder.Entity<FiniteTransaction>(entity =>
            {
                entity.HasIndex(e => e.Reference);
            });
            modelBuilder.Entity<PurchaseableProduct>(entity =>
            {
                entity.HasIndex(e => e.Slug).IsUnique();
            });
            modelBuilder.Entity<TopUpProduct>(entity =>
            {
                entity.HasIndex(e => new { e.Slug, e.ProviderSlug }).IsUnique();
            });
            modelBuilder.Entity<Group>(entity =>
            {
                entity.HasIndex(e => e.Slug).IsUnique();
            });
            modelBuilder.Entity<Rule>(entity =>
            {
                entity.HasIndex(e => e.Slug).IsUnique();
            });
            modelBuilder.Entity<OwnerShip>(entity =>
            {
                entity.ToTable("OwnerShip");
                entity.HasIndex(e => e.Expires);
                entity.HasIndex(e => new { e.UserId, e.SubscriptionId }).IsUnique();
            });
            modelBuilder.Entity<License>(entity =>
            {
                entity.ToTable("Licenses");
                entity.HasIndex(e => new { e.UserId, e.TargetId, e.Expires });
                entity.HasIndex(e => new { e.TargetId, e.Expires });
                entity.HasIndex(e => new { e.UserId, e.TargetId, e.ProductId }).IsUnique();
            });

            modelBuilder.Entity<TierSlot>(entity =>
            {
                entity.HasIndex(e => new { e.AssignedUserId, e.MinecraftUuid, e.Expires });
                entity.HasIndex(e => new { e.MinecraftUuid, e.Expires });
            });
            modelBuilder.Entity<TierSlotGrant>(entity =>
            {
                entity.HasKey(e => new { e.TransactionId, e.TierSlotId });
            });

            modelBuilder.Entity<UserSubscription>(entity =>
            {
                entity.HasIndex(e => e.ExternalId);
                // Several providers share this table; one provider subscription maps to one row.
                entity.HasIndex(e => new { e.ProviderSlug, e.ExternalId }).IsUnique();
                // Counting the active direct subscriptions of a checkout country (US cap)
                entity.HasIndex(e => new { e.CheckoutCountry, e.CheckoutRegion, e.Status });
                // A PayPal extension (new PayPal subscription) continues exactly one subscription
                entity.HasIndex(e => e.ExtensionSubscriptionId).IsUnique();
            });

            modelBuilder.Entity<DiscountCode>(entity =>
            {
                entity.HasIndex(e => e.Code).IsUnique();
                // JSON in a plain text column: works on PostgreSQL and CockroachDB alike.
                entity.Property(e => e.PeriodAmounts).HasColumnType("text").HasConversion(
                    new ValueConverter<Dictionary<int, decimal>, string>(
                        v => v == null || v.Count == 0 ? null : JsonSerializer.Serialize(v, (JsonSerializerOptions)null),
                        v => string.IsNullOrEmpty(v) ? null : JsonSerializer.Deserialize<Dictionary<int, decimal>>(v, (JsonSerializerOptions)null)),
                    new ValueComparer<Dictionary<int, decimal>>(
                        (a, b) => JsonSerializer.Serialize(a, (JsonSerializerOptions)null) == JsonSerializer.Serialize(b, (JsonSerializerOptions)null),
                        v => v == null ? 0 : JsonSerializer.Serialize(v, (JsonSerializerOptions)null).GetHashCode(),
                        v => v == null ? null : new Dictionary<int, decimal>(v)));
            });

            modelBuilder.Entity<PayPalPlan>(entity =>
            {
                entity.HasIndex(e => new { e.ProductSlug, e.BillingWeeks, e.RenewalWeeks, e.Currency }).IsUnique();
            });

            modelBuilder.Entity<SubscriptionPlanChange>(entity =>
            {
                entity.HasIndex(e => e.InvoiceId).IsUnique();
                entity.HasIndex(e => new { e.SubscriptionId, e.ChangedAt });
            });

            modelBuilder.Entity<SubscriptionTermSwitch>(entity =>
            {
                entity.HasIndex(e => new { e.SubscriptionId, e.Status });
                entity.HasIndex(e => e.InvoiceId).IsUnique();
                entity.HasIndex(e => e.NewSubscriptionId).IsUnique();
            });

            modelBuilder.Entity<TrialUsage>(entity =>
            {
                entity.HasIndex(e => new { e.UserId, e.ProductId }).IsUnique();
                entity.HasIndex(e => e.TrialStartedAt);
            });

            modelBuilder.Entity<CreatorCode>(entity =>
            {
                entity.HasIndex(e => e.Code).IsUnique();
                entity.HasIndex(e => e.CreatorUserId);
                entity.HasIndex(e => e.IsActive);
            });

            modelBuilder.Entity<CreatorCodeRevenue>(entity =>
            {
                entity.HasIndex(e => e.CreatorCodeId);
                entity.HasIndex(e => e.PurchasedAt);
                entity.HasIndex(e => e.IsPaidOut);
                entity.HasIndex(e => new { e.CreatorCodeId, e.PurchasedAt });
                // Concurrent refund webhooks must not both add the same reversal. Partial: sale rows written before this index
                // existed could hold duplicate references, reversal rows (reference contains "#refund:") are new.
                entity.HasIndex(e => e.TransactionReference).IsUnique()
                    .HasDatabaseName("UX_CreatorCodeRevenues_Reversal")
                    .HasFilter("\"TransactionReference\" LIKE '%#refund:%'");
            });

            modelBuilder.Entity<PaymentRecord>(entity =>
            {
                // Tax compliance: query by country + date range
                entity.HasIndex(e => new { e.Country, e.PaidAt });
                // Query by provider + date range
                entity.HasIndex(e => new { e.Provider, e.PaidAt });
                // Query by status + date for refund reports
                entity.HasIndex(e => new { e.Status, e.PaidAt });
                // Lookup by external order id (dedup & reconciliation)
                entity.HasIndex(e => e.ExternalOrderId);
                // Lookup by user
                entity.HasIndex(e => e.ExternalUserId);
                // Full tax query: country + provider + date
                entity.HasIndex(e => new { e.Country, e.Provider, e.PaidAt });
            });
            modelBuilder.Entity<ServicePerformanceDeclaration>(entity =>
            {
                entity.HasIndex(e => e.RequestId).IsUnique();
                entity.HasIndex(e => new { e.UserId, e.CreatedAtUtc });
            });
            modelBuilder.Entity<PaymentConfirmationOutbox>(entity =>
            {
                entity.HasIndex(e => new
                {
                    e.Provider,
                    e.ProviderTransactionId,
                    e.ConfirmationType
                }).IsUnique()
                    .HasDatabaseName("UX_PaymentConfirmationOutbox_Identity");
                entity.HasIndex(e => new { e.PublishedAt, e.NextAttemptAt })
                    .HasDatabaseName("IX_PaymentConfirmationOutbox_Pending");
            });
        }
    }

    public interface HasId
    {
        public int Id { get; set; }
    }
    public interface HasLongId
    {
        public long Id { get; set; }
    }

    public class OldPaymentContext : DbContext
    {
        /// <summary>
        /// Users who can make transactions, buy and own things 
        /// </summary>
        /// <value></value>
        public DbSet<User> Users { get; set; }
        /// <summary>
        /// Transactions created by <see cref="Users"/>
        /// Can not be chaned once created
        /// </summary>
        /// <value></value>
        public DbSet<FiniteTransaction> FiniteTransactions { get; set; }
        /// <summary>
        /// Not yet finished Transactions created by a <see cref="Users"/>
        /// may be updated/delted
        /// </summary>
        /// <value></value>
        public DbSet<PlanedTransaction> PlanedTransactions { get; set; }
        /// <summary>
        /// Purchaseable Proucts
        /// </summary>
        /// <value></value>
        public DbSet<PurchaseableProduct> Products { get; set; }
        /// <summary>
        /// TopUp options
        /// </summary>
        /// <value></value>
        public DbSet<TopUpProduct> TopUpProducts { get; set; }
        /// <summary>
        /// Groups of <see cref="Product"/>
        /// </summary>
        /// <value></value>
        public DbSet<Group> Groups { get; set; }
        /// <summary>
        /// Rules to be applied before purchase
        /// </summary>
        public DbSet<Rule> Rules { get; set; }
        /// <summary>
        /// Things a <see cref="User"/> owns
        /// </summary>
        public DbSet<OwnerShip> OwnerShips { get; set; }
        /// <summary>
        /// Payment requests
        /// </summary>
        public DbSet<PaymentRequest> PaymentRequests { get; set; }

        /// <summary>
        /// Creates a new instance of <see cref="PaymentContext"/>
        /// </summary>
        /// <param name="options"></param>
        public OldPaymentContext(DbContextOptions<OldPaymentContext> options)
        : base(options)
        {

        }

        /// <summary>
        /// Configures additional relations and indexes
        /// </summary>
        /// <param name="modelBuilder"></param>
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<User>(entity =>
            {
                entity.HasIndex(e => e.ExternalId).IsUnique();
                entity.HasIndex(e => e.Ip);
            });

            modelBuilder.Entity<PaymentRequest>(entity =>
            {
                entity.HasIndex(e => e.DeviceFingerprint);
                entity.HasIndex(e => e.CreateOnIp);
                entity.HasIndex(e => new { e.CreatedAt, e.SessionId });
            });

            modelBuilder.Entity<PurchaseableProduct>(entity =>
            {
                entity.HasIndex(e => e.Slug).IsUnique();
            });
            modelBuilder.Entity<TopUpProduct>(entity =>
            {
                entity.HasIndex(e => new { e.Slug, e.ProviderSlug }).IsUnique();
            });
            modelBuilder.Entity<Group>(entity =>
            {
                entity.HasIndex(e => e.Slug).IsUnique();
            });
            modelBuilder.Entity<Rule>(entity =>
            {
                entity.HasIndex(e => e.Slug).IsUnique();
            });
            modelBuilder.Entity<OwnerShip>(entity =>
            {
                entity.ToTable("OwnerShip");
            });

            // https://stackoverflow.com/a/61243301
            var dateTimeConverter = new ValueConverter<DateTime, DateTime>(
                    v => v.ToUniversalTime(),
                    v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

            var nullableDateTimeConverter = new ValueConverter<DateTime?, DateTime?>(
                v => v.HasValue ? v.Value.ToUniversalTime() : v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                if (entityType.IsKeyless)
                {
                    continue;
                }

                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(DateTime))
                    {
                        property.SetValueConverter(dateTimeConverter);
                    }
                    else if (property.ClrType == typeof(DateTime?))
                    {
                        property.SetValueConverter(nullableDateTimeConverter);
                    }
                }
            }
        }
    }
}
