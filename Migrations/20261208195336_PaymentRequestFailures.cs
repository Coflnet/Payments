using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Payments.Migrations
{
    /// <inheritdoc />
    public partial class PaymentRequestFailures : Migration
    {
        /// <summary>
        /// Paid subscription checkouts of earlier releases whose access was granted: their subscription (PayPal: the checkout's
        /// subscription id; Stripe: the buyer's same-plan subscription created during the checkout) has a recorded payment or a trial.
        /// Checkouts whose first payment was refused or never made stay without a grant. Also in the .cockroach.sql script, which
        /// previews the count first; rerunnable (only fills unset values), so it is run again once the rollout finished.
        /// </summary>
        internal const string GrantedBackfillCondition = """
            r."State" = 5 AND r."GrantedAt" IS NULL AND r."RenewalSubscriptionId" IS NULL AND r."ExtendsSubscriptionId" IS NULL
              AND r."ProductIdId" IN (SELECT "Id" FROM "Product" WHERE ("Type" & 1) = 1)
              AND EXISTS (
                SELECT 1 FROM "Subscriptions" s
                WHERE s."ProviderSlug" = r."Provider" AND s."UserId" = r."UserId"
                  AND (s."ExternalId" = r."SessionId"
                    OR (r."Provider" = 'stripe' AND s."ProductId" = r."ProductIdId" AND s."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
                      AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes'))
                  AND (EXISTS (SELECT 1 FROM "PaymentRecords" p WHERE p."Provider" = s."ProviderSlug" AND p."IsSubscriptionPayment"
                      AND p."ExternalTransactionId" = s."ExternalId")
                    OR EXISTS (SELECT 1 FROM "TrialUsages" t WHERE t."ExternalSubscriptionId" = s."ExternalId")))
            """;

        /// <summary>
        /// A Stripe checkout whose time window holds more than one subscription of the buyer: the backfill may have taken the wrong one,
        /// so the script's preview counts (and its header lists) these for a check by hand. Not part of the backfill condition.
        /// </summary>
        internal const string AmbiguousStripeWindow = """
            r."Provider" = 'stripe' AND (SELECT count(*) FROM "Subscriptions" w
              WHERE w."ProviderSlug" = 'stripe' AND w."UserId" = r."UserId"
                AND w."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
                  AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes') > 1
            """;

        internal const string GrantedBackfill =
            "UPDATE \"PaymentRequests\" AS r SET \"GrantedAt\" = GREATEST(r.\"UpdatedAt\", r.\"CreatedAt\")\nWHERE "
            + GrantedBackfillCondition + ";";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CheckoutSessionId",
                table: "PaymentRequests",
                type: "character varying(75)",
                maxLength: 75,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Currency",
                table: "PaymentRequests",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FailedTries",
                table: "PaymentRequests",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "FailureReason",
                table: "PaymentRequests",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "GrantedAt",
                table: "PaymentRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderCode",
                table: "PaymentRequests",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderDeclineCode",
                table: "PaymentRequests",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RenewalSubscriptionId",
                table: "PaymentRequests",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            if (migrationBuilder.ActiveProvider == "Npgsql.EntityFrameworkCore.PostgreSQL")
                migrationBuilder.Sql(GrantedBackfill);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRequests_SessionId_Provider",
                table: "PaymentRequests",
                columns: new[] { "SessionId", "Provider" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentRequests_SessionId_Provider_Recorded",
                table: "PaymentRequests",
                columns: new[] { "SessionId", "Provider" },
                unique: true,
                filter: "\"RenewalSubscriptionId\" IS NOT NULL OR \"Provider\" = 'coingate'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaymentRequests_SessionId_Provider",
                table: "PaymentRequests");

            migrationBuilder.DropIndex(
                name: "IX_PaymentRequests_SessionId_Provider_Recorded",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "CheckoutSessionId",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "Currency",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "FailedTries",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "FailureReason",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "GrantedAt",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "ProviderCode",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "ProviderDeclineCode",
                table: "PaymentRequests");

            migrationBuilder.DropColumn(
                name: "RenewalSubscriptionId",
                table: "PaymentRequests");
        }
    }
}
