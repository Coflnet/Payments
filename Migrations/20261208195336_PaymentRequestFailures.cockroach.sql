-- Apply after 20261121134048_GooglePlaySubscriptions and before deploying the payment failure statuses (TopUp/attempts).
-- Run with the existing migration authority and stop on the first error.
-- In cockroach sql, enable \set errexit before reading/pasting this file.
-- Rerunnable after interruption; do not wrap the whole script in a transaction.
-- Only nullable or defaulted columns and indexes of an existing table: no new grants.
-- Required before the deploy: every PaymentRequests query of the new release reads these columns.
--
-- Data changes only in the GrantedAt backfill UPDATE near the end: paid subscription checkouts of earlier releases whose access was
-- granted (their subscription has a recorded payment or a trial) are marked granted, so they read as succeeded. Checkouts whose
-- first payment was refused or never made stay as they are. A Stripe checkout is matched to the buyer's same-plan Stripe subscription created
-- during it (within ten minutes); "StripeWindowsToCheckByHand" counts the checkouts whose window holds more than one subscription of
-- the buyer, where the match may be wrong. Read-only preview to run before this script (the same condition without the new columns,
-- which do not exist yet and would all be empty):
--
-- SELECT count(*) AS "CheckoutsToMarkGranted",
--   count(*) FILTER (WHERE r."Provider" = 'stripe' AND (SELECT count(*) FROM "Subscriptions" w
--     WHERE w."ProviderSlug" = 'stripe' AND w."UserId" = r."UserId"
--       AND w."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
--         AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes') > 1) AS "StripeWindowsToCheckByHand"
-- FROM "PaymentRequests" AS r
-- WHERE r."State" = 5 AND r."ExtendsSubscriptionId" IS NULL
--   AND r."ProductIdId" IN (SELECT "Id" FROM "Product" WHERE ("Type" & 1) = 1)
--   AND EXISTS (
--     SELECT 1 FROM "Subscriptions" s
--     WHERE s."ProviderSlug" = r."Provider" AND s."UserId" = r."UserId"
--       AND (s."ExternalId" = r."SessionId"
--         OR (r."Provider" = 'stripe' AND s."ProductId" = r."ProductIdId" AND s."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
--           AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes'))
--       AND (EXISTS (SELECT 1 FROM "PaymentRecords" p WHERE p."Provider" = s."ProviderSlug" AND p."IsSubscriptionPayment"
--           AND p."ExternalTransactionId" = s."ExternalId")
--         OR EXISTS (SELECT 1 FROM "TrialUsages" t WHERE t."ExternalSubscriptionId" = s."ExternalId")));
--
-- The checkouts to check by hand (before this script; afterwards their GrantedAt can be reset to NULL where it is wrong):
--
-- SELECT r."Id", r."UserId", r."SessionId", r."CreatedAt", r."UpdatedAt" FROM "PaymentRequests" AS r
-- WHERE r."State" = 5 AND r."ExtendsSubscriptionId" IS NULL
--   AND r."ProductIdId" IN (SELECT "Id" FROM "Product" WHERE ("Type" & 1) = 1)
--   AND EXISTS (
--     SELECT 1 FROM "Subscriptions" s
--     WHERE s."ProviderSlug" = r."Provider" AND s."UserId" = r."UserId"
--       AND (s."ExternalId" = r."SessionId"
--         OR (r."Provider" = 'stripe' AND s."ProductId" = r."ProductIdId" AND s."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
--           AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes'))
--       AND (EXISTS (SELECT 1 FROM "PaymentRecords" p WHERE p."Provider" = s."ProviderSlug" AND p."IsSubscriptionPayment"
--           AND p."ExternalTransactionId" = s."ExternalId")
--         OR EXISTS (SELECT 1 FROM "TrialUsages" t WHERE t."ExternalSubscriptionId" = s."ExternalId")))
--   AND r."Provider" = 'stripe' AND (SELECT count(*) FROM "Subscriptions" w
--   WHERE w."ProviderSlug" = 'stripe' AND w."UserId" = r."UserId"
--     AND w."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
--       AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes') > 1;
--
-- The same counts with the full condition are printed right before the UPDATE below.
--
-- After the rollout finished, run the backfill UPDATE at the end of this script once more: pods of the previous release keep marking
-- subscription checkouts paid without a grant time until they are replaced. It only fills unset values, so running it again is safe.
-- (Stripe one-time checkouts paid by old pods in that window keep no checkout session id: their buyers can not look them up by it.)

-- Why the last try failed, as shown to the buyer (PaymentFailureReason), and the provider's raw codes (support only, never returned);
-- the distinct failed tries; the Stripe checkout session once paying replaced SessionId with the payment intent (the buyer's stable
-- reference); the subscription of a failed renewal's request (keyed by its invoice/sale id: never a checkout, never reused or rate
-- limited); when the coins or the access were granted (a subscription checkout is PAID at checkout, granted with its first payment);
-- the currency a recorded renewal or CoinGate order was charged in, where it is not the product's.
ALTER TABLE "PaymentRequests"
    ADD COLUMN IF NOT EXISTS "FailureReason" integer,
    ADD COLUMN IF NOT EXISTS "ProviderCode" character varying(64),
    ADD COLUMN IF NOT EXISTS "ProviderDeclineCode" character varying(64),
    ADD COLUMN IF NOT EXISTS "FailedTries" integer NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS "CheckoutSessionId" character varying(75),
    ADD COLUMN IF NOT EXISTS "RenewalSubscriptionId" character varying(64),
    ADD COLUMN IF NOT EXISTS "GrantedAt" timestamp with time zone,
    ADD COLUMN IF NOT EXISTS "Currency" character varying(3);

-- Lookups of a checkout by its provider id (webhooks, the buyer's status)
CREATE INDEX IF NOT EXISTS "IX_PaymentRequests_SessionId_Provider" ON "PaymentRequests" ("SessionId", "Provider");

-- Precheck for the unique index below: earlier releases never stored a CoinGate request and the renewal column is new, so no existing
-- row can conflict. A "division by zero" error here means CoinGate requests exist after all: the script stops before the index and
-- the backfill; look at those rows (SELECT * FROM "PaymentRequests" WHERE "Provider" = 'coingate') before going on.
SELECT 1/0 WHERE EXISTS (SELECT 1 FROM "PaymentRequests" WHERE "Provider" = 'coingate');

-- One request per failed renewal and per CoinGate order, also when two webhooks record it at once.
CREATE UNIQUE INDEX IF NOT EXISTS "IX_PaymentRequests_SessionId_Provider_Recorded" ON "PaymentRequests" ("SessionId", "Provider")
    WHERE "RenewalSubscriptionId" IS NOT NULL OR "Provider" = 'coingate';

-- Backfill (identical to the EF migration's): granted subscription checkouts of earlier releases read as succeeded, not processing.
SELECT count(*) AS "CheckoutsToMarkGranted",
  count(*) FILTER (WHERE r."Provider" = 'stripe' AND (SELECT count(*) FROM "Subscriptions" w
    WHERE w."ProviderSlug" = 'stripe' AND w."UserId" = r."UserId"
      AND w."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
        AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes') > 1) AS "StripeWindowsToCheckByHand"
FROM "PaymentRequests" AS r
WHERE r."State" = 5 AND r."GrantedAt" IS NULL AND r."RenewalSubscriptionId" IS NULL AND r."ExtendsSubscriptionId" IS NULL
  AND r."ProductIdId" IN (SELECT "Id" FROM "Product" WHERE ("Type" & 1) = 1)
  AND EXISTS (
    SELECT 1 FROM "Subscriptions" s
    WHERE s."ProviderSlug" = r."Provider" AND s."UserId" = r."UserId"
      AND (s."ExternalId" = r."SessionId"
        OR (r."Provider" = 'stripe' AND s."ProductId" = r."ProductIdId" AND s."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
          AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes'))
      AND (EXISTS (SELECT 1 FROM "PaymentRecords" p WHERE p."Provider" = s."ProviderSlug" AND p."IsSubscriptionPayment"
          AND p."ExternalTransactionId" = s."ExternalId")
        OR EXISTS (SELECT 1 FROM "TrialUsages" t WHERE t."ExternalSubscriptionId" = s."ExternalId")));
UPDATE "PaymentRequests" AS r SET "GrantedAt" = GREATEST(r."UpdatedAt", r."CreatedAt")
WHERE r."State" = 5 AND r."GrantedAt" IS NULL AND r."RenewalSubscriptionId" IS NULL AND r."ExtendsSubscriptionId" IS NULL
  AND r."ProductIdId" IN (SELECT "Id" FROM "Product" WHERE ("Type" & 1) = 1)
  AND EXISTS (
    SELECT 1 FROM "Subscriptions" s
    WHERE s."ProviderSlug" = r."Provider" AND s."UserId" = r."UserId"
      AND (s."ExternalId" = r."SessionId"
        OR (r."Provider" = 'stripe' AND s."ProductId" = r."ProductIdId" AND s."CreatedAt" BETWEEN r."CreatedAt" - INTERVAL '10 minutes'
          AND GREATEST(r."UpdatedAt", r."CreatedAt") + INTERVAL '10 minutes'))
      AND (EXISTS (SELECT 1 FROM "PaymentRecords" p WHERE p."Provider" = s."ProviderSlug" AND p."IsSubscriptionPayment"
          AND p."ExternalTransactionId" = s."ExternalId")
        OR EXISTS (SELECT 1 FROM "TrialUsages" t WHERE t."ExternalSubscriptionId" = s."ExternalId")));

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261208195336_PaymentRequestFailures', '10.0.7')
ON CONFLICT ("MigrationId") DO NOTHING;

SHOW COLUMNS FROM "PaymentRequests";
SHOW INDEXES FROM "PaymentRequests";
