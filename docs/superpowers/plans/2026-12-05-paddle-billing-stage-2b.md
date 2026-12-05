# Paying Through Paddle, Stage 2b Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship stage 2b of the paid-service design. Customers pay for a plan through Paddle:
- they subscribe at checkout (UC-76, UI-49);
- they change plan (UC-77);
- they manage payment in Paddle's portal (UC-78);
- Paddle's webhooks move their account between `NoPlan`, `Active` and `PastDue` (UC-79);
- the public page and Billing show Paddle's prices (`GET /api/plans`).

**Architecture:**
- **heimdall-api:**
  - `PaddleOptions` read from configuration; billing is off when they are absent.
  - An `IPaddleClient` over Paddle's REST API, and a cached `IPlanPrices`.
  - Three customer commands (checkout, plan change, portal).
  - An anonymous webhook. It verifies Paddle's signature, records each event once in `BillingEvent`, and applies subscription events to the account through a pure domain method, `CustomerAccount.ApplySubscription`, under a row lock.
- **heimdall-ui:**
  - two build arguments for Paddle.js;
  - a public `/checkout` page that opens Paddle's overlay;
  - Billing's actions;
  - the public page reading `GET /api/plans`.
- **yggdrasil:** passes the two UI build arguments.

**Tech Stack:** .NET 10, EF Core + PostgreSQL, FluentValidation, ArturRios.* libraries, xUnit + Testcontainers, `Microsoft.Extensions.Time.Testing`; Flutter 3.50.1, Riverpod, go_router, mocktail, `url_launcher`, `package:web` + `dart:js_interop`, the generated `heimdall_api_client`. Paddle Billing API v1 and Paddle.js v2.

**Spec:** `docs/superpowers/specs/2026-12-03-paid-service-design.md`: §6.1, §6.3, §6.7 and §6.8, limited to what §10 assigns to stage 2b. Stage 2a's plan (`docs/superpowers/plans/2026-12-04-customer-accounts-stage-1.md`) holds the rulings this one builds on.

## Global Constraints

- **Branches.**
  - Use `feature/paddle-billing` in heimdall-api (it holds this plan), heimdall-ui and heimdall-docs, and `feature/heimdall-ui-paddle-build-args` in yggdrasil.
  - Pull requests go into `develop`; heimdall-docs goes into `main`.
  - Merge only with the owner's approval.
- **Commits.**
  - Lowercase Conventional Commits.
  - Subject at most 50 characters; body wrapped at 72, saying why.
  - No attribution lines.
- **Tests.**
  - Write the test first. Names follow `GivenX_WhenY_ThenZ`.
  - API unit tests are `[UnitFact]`. Functional tests are `[FunctionalFact]`, in `[Collection(nameof(FunctionalCollection))]` classes that take `PostgresFixture db`.
  - Run functional tests one class at a time: `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~<Class>"`.
  - Before the pull request, run CI's three shards under Release, one at a time (2a's lesson: a whole-table assertion broke when the class order shifted).
- **No test reaches Paddle.**
  - The default fixture has no Paddle settings, so billing is off.
  - A billing test builds its host with `new WebApiHostOptions { Configuration = PaddleTestSettings.Values, ConfigureServices = s => s.AddSingleton<IPaddleClient>(fake) }` and uses `FakePaddleClient`.
  - `PaddleClient` itself is unit-tested over a stub `HttpMessageHandler`, as `HermesEmailServiceTests` does.
- **API conventions** (as in 2a):
  - Only `PublicId` goes on the wire.
  - Every write is registered with `AddAuditedCommandHandler`.
  - Each action passes `ToActionResult(statusMap: <X>MessageMap.StatusCodes)` and fails only with constants in that map.
  - Commands that need the caller implement `IActorScoped`, and the controller calls `HttpContext.ApplyActor`.
  - Times are UTC and come from the injected `TimeProvider`, never `DateTime.UtcNow`, so tests can move the clock.
- **Paddle calls** (base `https://sandbox-api.paddle.com` for `sandbox`, `https://api.paddle.com` for `production`; `Authorization: Bearer <key>`; JSON; 15 s timeout):

  | Purpose | Request | What is read back |
  | --- | --- | --- |
  | Checkout | `POST /transactions` `{"items":[{"price_id":P,"quantity":1}],"custom_data":{"customerAccountId":"<account PublicId>"},"checkout":{"url":"<HEIMDALL_PADDLE_CHECKOUT_URL>"}}`, plus `"customer_id":C` when the account has one | `data.checkout.url` |
  | Plan change | `PATCH /subscriptions/{S}` `{"items":[{"price_id":P,"quantity":1}],"proration_billing_mode":"prorated_immediately"}` | status only |
  | Portal | `POST /customers/{C}/portal-sessions` `{"subscription_ids":[S]}` (empty array without one) | `data.urls.general.overview` |
  | Prices | `GET /prices?id=<comma-separated>&per_page=50` | `data[].id`, `data[].unit_price.amount` (a string of minor units), `data[].unit_price.currency_code` |

  How a call's outcome is classified:
  - A 2xx is `Ok`.
  - A 4xx is `Rejected`, carrying `error.code`.
  - A 5xx, a timeout or a network failure is `Unavailable`.
  - The API key and response bodies are never logged. Only the status, the error code and the request path are.
- **Webhook payload fields read:**
  - `event_id`, `event_type` and `occurred_at` (RFC 3339);
  - `data.id` (the subscription), `data.status`, `data.customer_id`;
  - `data.items[0].price.id` and `data.current_billing_period.ends_at` (nullable);
  - `data.custom_data.customerAccountId` (nullable).
- **Enumerations.**
  - `BillingCycles { Monthly = 0, Yearly = 1 }`, on the wire as `monthly` / `yearly`.
  - `SubscriptionStates { Active, PastDue, Ended }`. `active` and `trialing` map to `Active`, `past_due` to `PastDue`, and `canceled` and `paused` to `Ended`.
- **Exact copy** (message constant: text, status):

  | Constant | Text | Status |
  | --- | --- | --- |
  | `PaymentOverdue` | "Your account's payment is overdue." | 403 |
  | `BillingUnavailable` | "Billing isn't available right now. Try again later." | 503 |
  | `SubscriptionExists` | "Your account already has a subscription: change its plan, or update its payment method." | 409 |
  | `NothingToPay` | "Your free plan has no end date, so there's nothing to pay for." | 409 |
  | `NoSubscription` | "Your account has no subscription. Choose a plan to subscribe." | 409 |
  | `PlanUnchanged` | "Your subscription is already on this plan and cycle." | 409 |
  | `PlanChangeRequested` | "Your plan change was sent; it shows on your account once the payment is confirmed." | 202 |
  | `PlanChangeRefused` | "The payment provider refused the change. Check your payment method and try again." | 409 |
  | `NoBillingCustomer` | "Your account has no payments yet." | 409 |
  | `CycleUnknown` | "Choose a billing cycle: monthly or yearly." | 400 |
  | `SubscriptionBlocksDeletion` | "The customer account's subscription must be canceled first." | 409 |
  | `InvalidSignature` (`BillingMessages`) | "The event's signature is invalid." | 401 |
  | `EventUnreadable` (`BillingMessages`) | "The event couldn't be read." | 400 |
  | `EventReceived` (`BillingMessages`) | "Event received." | 200 |

  `BillingUnavailable` and the webhook messages live in the new `BillingMessages` / `BillingMessageMap`. The rest go in `CustomerAccountMessages` and its map, which also takes `BillingUnavailable`.
- **Compatibility.**
  - UC-75's output gains fields, and heimdall-ui 4.0.0's generated models reject unknown keys. So the API and UI release together, API first.
  - Say so under `### Upgrading` in both CHANGELOGs.
- **CHANGELOG.** Add an entry under `[Unreleased]` in each repository.

## Rulings Taken While Planning

Each ruling is a call the spec leaves open, or a deviation from it. The executor must not reverse any of these silently.

1. **The checkout page's address is configured** with the new `HEIMDALL_PADDLE_CHECKOUT_URL`, sent as the transaction's `checkout.url`.
   - Why: development and homologation share one Paddle sandbox, so its single default payment link can't serve both.
   - Cost if wrong: one more variable per environment.
2. **Paddle settings are all-or-nothing.**
   - With none of `HEIMDALL_PADDLE_ENVIRONMENT`, `_API_KEY`, `_WEBHOOK_SECRET`, `_PRICE_IDS` and `_CHECKOUT_URL` set, billing is off:
     - the customer commands answer 503 `BillingUnavailable`;
     - the webhook answers 503, so Paddle retries later;
     - `GET /api/plans` answers limits with null prices.
   - With some but not all set, startup fails, naming the missing ones.
   - Startup also fails when the API key's prefix contradicts the environment: `pdl_sdbx_` with `production`, or `pdl_live_` with `sandbox`.
   - This mirrors the waiting list, which closes when its URL is unset.
3. **`HEIMDALL_PADDLE_PRICE_IDS` format:** `code:monthlyPriceId:yearlyPriceId` entries, comma-separated. Every seeded plan code must appear exactly once, or startup fails. Prices stay out of the database (§6.1). Product ids aren't needed: a price identifies its plan.
4. **Paying ends a free grant.** An `Active` subscription event clears `IsComplimentary` and `ComplimentaryUntil`. If the subscription later ends, the account is no longer complimentary, so it goes `PastDue`.
5. **Subscription events are driven by `data.status`**, not by `event_type`. Every `subscription.*` event is handled through the `SubscriptionStates` mapping, `resumed` included. Any other event type is recorded and not applied.
6. **Ordering and foreign subscriptions.** `CustomerAccount.LastBillingEventAt` holds the newest applied event's `occurred_at`. An event with these properties is recorded but not applied, and logged at Warning:
   - it is older than `LastBillingEventAt`;
   - it names a subscription other than the account's current non-null one;
   - its price id isn't a configured price.

   So a second checkout opened by tampering with Paddle.js can't silently replace or double a plan.
7. **Account resolution.** The account is found by `data.custom_data.customerAccountId`, else by `PaddleSubscriptionId == data.id`.
   - Paddle copies a transaction's custom data to the subscription it creates. The first homologation checkout confirms this.
   - An unknown account is recorded with no account and logged at Warning (UC-79).
8. **Stage 2b stores only what it uses:** `PaddleCustomerId`, `PaddleSubscriptionId` (unique where not null), `BillingCycle`, `CurrentPeriodEndsAt`, `GraceEndsAt` and `LastBillingEventAt`. `SuspendedAt` and `DeletionDueAt` arrive with 2c, which sets them.
9. **The grace period in 2b.** `PastDue` sets `GraceEndsAt` to now plus `HEIMDALL_BILLING_GRACE_DAYS` (default 14), unless it is already set. Nothing acts on it until 2c's pass. `HEIMDALL_BILLING_DELETION_DAYS` is 2c's.
10. **The audit trail of a transition.** The audit row has no details column. A status change is recorded as an audited side effect named `CustomerAccountStatusChanged:<old>-><new>`, camelCase, e.g. `CustomerAccountStatusChanged:active->pastDue`, targeting the account. The webhook command's own entry targets the account, or nothing when unknown.
11. **Deletion refuses a live subscription** (§6.2's guard, which 2a had nothing to check against).
    - UC-09, UC-10, UC-42 and the anonymisation pass refuse with 409 `SubscriptionBlocksDeletion` while the person's account has a `PaddleSubscriptionId`.
    - `GET /api/persons/{id|me}/deletion-impact` gains `subscriptionBlocks: bool`, so heimdall-ui says so before the confirmation.
12. **Billing events are kept 365 days**, then purged by the token retention pass (`PurgeExpiredTokensCommand`). `customer_account_id` is `ON DELETE SET NULL`.
13. **`GET /api/plans` caching.** A successful price read is cached for an hour, a failure for a minute, with one fetch at a time. A failure serves the last good prices if any, otherwise null prices. The route isn't rate-limited: the cache bounds what it costs Paddle.
14. **UI build arguments** are named `HEIMDALL_PADDLE_CLIENT_TOKEN` and `HEIMDALL_PADDLE_ENVIRONMENT`, matching the repository's other `HEIMDALL_*` arguments, not §6.8's `PADDLE_*`. The client token is public by Paddle's design.
15. **Paddle's sources are allowed only on `/checkout`.**
    - nginx gets a `location = /checkout` with the existing Content-Security-Policy plus Paddle's sources.
    - Billing reaches `/checkout` by full navigation (`launchUrl(..., webOnlyWindowName: '_self')`), so the stricter policy holds on every other document.
16. **After checkout.** Paddle.js is initialised with `checkout.settings.successUrl = <origin>/billing?checkout=completed`.
    - Billing, opened with that query, says "Payment received. Your plan shows here once the payment provider confirms it." and reloads UC-75 every 3 s, up to 10 times, until `subscribed` is true.
    - A checkout closed without paying returns to `/billing`.
17. **The public page** takes limits and prices from `GET /api/plans`, and keeps names and taglines in `pricingPlans`, keyed by code.
    - A null price, or a failed call, shows the constants' limits with "Price shown at checkout".
    - The constants lose `monthlyUsd` and `yearlyUsd`, so the money has one source.

## Review Focus

1. **Forged or replayed webhooks** answer 401 and record nothing. The cases are:
   - a wrong secret, or a tampered body;
   - a timestamp 6 minutes old, or 6 minutes ahead;
   - no header, or a header without `h1`.

   A rotated secret's second `h1` is accepted. Pinned in Task 9.
2. **One customer's checkout must not change another's account, nor stack subscriptions.** An event whose custom data names an account that already holds a different subscription is recorded and not applied. Pinned in Task 9 (`GivenAnAccountWithASubscription_WhenAnotherSubscriptionsEventArrives_ThenItIsNotApplied`).
3. **Out-of-order and duplicate events.**
   - A `past_due` that occurred before an already-applied `active` leaves the account `Active`.
   - The same `event_id` twice is applied once and answered 200 both times.
   - Two different events for one account arriving together are serialised by the row lock.

   Pinned in Task 9.
4. **Paddle down or unconfigured.**
   - `GET /api/plans` still answers the three plans' limits.
   - Checkout, plan change and portal answer 503 and change nothing.
   - No test reaches the network.

   Pinned in Tasks 5 and 6 and in `PaddleRegistrationTests` (Task 4).
5. **A person paying for a subscription can't be deleted out from under it.** UC-09, UC-10 and UC-42 refuse while a subscription is live, and the preview says so. Otherwise Paddle keeps charging a deleted person. Pinned in Task 10.
6. **Money comes from configuration, never from the caller.** UC-76 and UC-77 take a plan code and a cycle. A price id in the body is ignored, and an unknown code or cycle answers 400. Pinned in Task 6.

---

## heimdall-api

### Task 1: Requirements and data-protection documents

**Files:**
- Modify `docs/requirements/Use Case Specification Document.md`:
  - Write UC-76 Start a Checkout, UC-77 Change Plan, UC-78 Open the Billing Portal and UC-79 Receive a Paddle Event, in the existing format (table, diagram, main flow, alternative flows). Every refusal in Global Constraints' copy table is an alternative flow.
  - Amend UC-75, which gains `billingCycle`, `currentPeriodEndsAt`, `graceEndsAt` and `subscribed`.
  - Amend UC-06, UC-25, UC-47 and UC-68 for `PaymentOverdue` to an owner.
  - Amend UC-09, UC-10 and UC-42 and the anonymisation pass for ruling 11.
  - Update §1.1's range: drop "(UC-76 to UC-79 are kept…)". Update the overview diagram and §3's traceability.
- Modify `docs/requirements/System Requirements Document.md`:
  - FR-BI-13, plans and prices: `GET /api/plans`, ruling 13.
  - FR-BI-14, checkout; FR-BI-15, plan change; FR-BI-16, portal.
  - FR-BI-17, the webhook: signature, `BillingEvent`, ordering, transitions and audit (rulings 5, 6, 7 and 10).
  - FR-BI-18, deletion with a live subscription (ruling 11).
  - The data model: the new `CUSTOMER_ACCOUNT` columns and `BILLING_EVENT`.
  - The endpoint table and the authorization matrix (the webhook is anonymous and signed).
  - Remove "Billing through Paddle (stage 2b)" as a future note.
- Modify `docs/requirements/Operations & Infrastructure Document.md`:
  - the seven variables (rulings 1, 2, 3 and 9);
  - Paddle as an integration;
  - the owner's Paddle setup, as a numbered list (dashboard steps, then `ygg vars set` commands).
- Modify `docs/requirements/Threat Model Document.md`:
  - webhook forgery and replay;
  - client-side checkout tampering (rulings 6 and 7);
  - API key leakage (ruling 2's prefix check, never logged);
  - price tampering (Review Focus 6).
- Modify the data-protection documents:
  - `Privacy Notice.md` goes to version 1.6: Paddle as the merchant of record and an independent controller of payment data; Heimdall keeps Paddle's customer and subscription ids and billing events.
  - `Data Retention Schedule Document.md`: billing events, 365 days.
  - `Data Protection Document.md`: the record of processing and the field table.
  - `Data Protection Impact Assessment.md`.
  - `Data Processing Agreement.md`: Paddle is not a sub-processor of tenants' end-user data, which never reaches it.
- `LegalBasisRecorder.CurrentPrivacyNoticeVersion` becomes `"1.6"` in Task 3. heimdall-ui bundles the notice in Task 18.

- [ ] **Step 1:** Write the documents. Every endpoint, message and rule must match this plan, word for word where the copy is fixed.
- [ ] **Step 2:** Run `git diff --check`. Expected: no output.
- [ ] **Step 3:** Commit: `docs: specify paying through paddle (stage 2b)`.

### Task 2: Paddle settings

**Files:**
- Create `src/Application/ArturRios.Heimdall.Shared/Billing/PaddleOptions.cs`.
- Create `src/Presentation/ArturRios.Heimdall.WebApi/Registration/BillingRegistrationExtensions.cs`, called from where `AddEmailSenders` is.
- Modify:
  - `docker-compose.yml`: the seven variables, as `VAR: ${VAR:-}`;
  - `src/Presentation/ArturRios.Heimdall.WebApi/Environments/.env`;
  - `docker/{local,development,homologation,production}.env.example` (sandbox in all but production);
  - `Security/SensitiveDiagnosticsGuard.cs`: `CheckoutUrl` joins `PublicHostSettings`' URLs.
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/PaddleOptionsTests.cs` (unit); `DeploymentVariablesTests.cs` gains a `PaddleVariables` theory data.

**Interfaces:**
- Produces:
  - `enum PaddleEnvironments { Sandbox, Production }`.
  - `sealed record PlanPriceIds(string Monthly, string Yearly)`.
  - `PaddleOptions`:
    - `bool Configured`;
    - `PaddleEnvironments Environment`, `string ApiKey`, `string WebhookSecret`;
    - `IReadOnlyDictionary<string, PlanPriceIds> PriceIds`, keyed by plan code, case-insensitive;
    - `string CheckoutUrl`;
    - `TimeSpan GracePeriod`;
    - `string? PriceIdFor(string planCode, BillingCycles cycle)`;
    - `(string PlanCode, BillingCycles Cycle)? PlanFor(string priceId)`.
  - `static PaddleOptions From(Func<string, string?> read)` throws `InvalidOperationException` naming the variables for rulings 2 and 3.
  - Constants: `EnvironmentVariable = "HEIMDALL_PADDLE_ENVIRONMENT"`, `ApiKeyVariable`, `WebhookSecretVariable`, `PriceIdsVariable`, `CheckoutUrlVariable`, `GraceDaysVariable = "HEIMDALL_BILLING_GRACE_DAYS"`.
  - `BillingCycles` is created in Task 3. This task may create it first; Task 3 then just uses it.
- Registration: `services.AddSingleton(PaddleOptions.From(key => configuration[key]))`. Read from `IConfiguration`, not `Environment`, so a test host's `WebApiHostOptions.Configuration` reaches it. Environment variables are in configuration under the same names.

- [ ] **Step 1: Write the failing tests** in `PaddleOptionsTests`:
  - `GivenNothingSet_WhenRead_ThenBillingIsOff`;
  - `GivenEverySetting_WhenRead_ThenTheyAreParsed`. Use the owner's sandbox ids:
    - starter `pri_01m93kr2f9hezakmfxhg8d805s` / `pri_01m93kr2pqdtxcs64knwfqqjgb`;
    - growth `pri_01m93kr35fyn7ernhgrqr2fm5n` / `pri_01m93kr3c64ffsbq77j3h2vcyq`;
    - scale `pri_01m93kr3tq0z39y4nabk80b7dv` / `pri_01m93kr41az3cchezhrbberwwq`.

    Assert `PriceIdFor("growth", Yearly)` and `PlanFor("pri_01m93kr3tq0z39y4nabk80b7dv") == ("scale", Monthly)`.
  - `GivenSomeSettingsMissing_WhenRead_ThenItThrowsNamingThem`;
  - `GivenAPlanCodeMissingFromPriceIds_WhenRead_ThenItThrows`;
  - `GivenAnUnknownPlanCode_WhenRead_ThenItThrows`;
  - `GivenALiveKeyInSandbox_WhenRead_ThenItThrows`;
  - `GivenNoGraceDays_WhenRead_ThenGraceIsFourteenDays`;
  - `GivenGraceDaysOfZeroOrText_WhenRead_ThenItThrows`.

  Add to `DeploymentVariablesTests`: the seven variables are passed through by compose and listed in the template.
- [ ] **Step 2: Run them.** Expected: they fail to compile.
- [ ] **Step 3: Implement.** The checkout URL must be an absolute https URL, or http to `localhost`.
- [ ] **Step 4: Run** `PaddleOptionsTests` and `DeploymentVariablesTests`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: read paddle settings`.

### Task 3: Schema and the subscription state machine

**Files:**
- Create in `src/Domain/ArturRios.Heimdall.Domain/`:
  - `Enums/BillingCycles.cs`;
  - `Enums/SubscriptionStates.cs`;
  - `Billing/SubscriptionSnapshot.cs`;
  - `Entities/BillingEvent.cs`.
- Create `src/Infrastructure/ArturRios.Heimdall.Data/EntityMaps/BillingEventDbMap.cs`.
- Modify:
  - `CustomerAccount.cs` and its DbMap;
  - `AppDbContext.cs` (`DbSet<BillingEvent> BillingEvents`);
  - `LegalBasisRecorder.CurrentPrivacyNoticeVersion` to `"1.6"`.
- Create the migration `AddPaddleBilling` via `scripts/migrations.py`.
- Test:
  - `tests/Domain/ArturRios.Heimdall.Domain.Tests/CustomerAccountSubscriptionTests.cs` (unit);
  - `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/BillingSchemaTests.cs` (functional).

**Interfaces:**
- Produces:
  - `CustomerAccount` gains:
    - `string? PaddleCustomerId` and `string? PaddleSubscriptionId` (max 64);
    - `BillingCycles? BillingCycle`;
    - `DateTime? CurrentPeriodEndsAt`, `DateTime? GraceEndsAt`, `DateTime? LastBillingEventAt`.
  - `sealed record SubscriptionSnapshot(string SubscriptionId, string? CustomerId, SubscriptionStates State, long? PlanId, BillingCycles? Cycle, DateTime? PeriodEndsAt)`.
  - `CustomerAccountStatuses CustomerAccount.ApplySubscription(SubscriptionSnapshot s, DateTime now, TimeSpan grace)` mutates the account and returns its previous `Status`. The rules:
    - **`Active`:**
      - `Status = Active`; `PlanId`, `BillingCycle` and `CurrentPeriodEndsAt` from `s`;
      - `PaddleSubscriptionId = s.SubscriptionId`; `PaddleCustomerId = s.CustomerId ?? PaddleCustomerId`;
      - `GraceEndsAt = null`; `IsComplimentary = false`; `ComplimentaryUntil = null` (ruling 4).
    - **`PastDue`:**
      - from `Active` or `PastDue`: `Status = PastDue`, and `GraceEndsAt ??= now + grace`;
      - from `NoPlan`: nothing;
      - the subscription id and customer id are kept or adopted.
    - **`Ended`:**
      - `PaddleSubscriptionId = null` and `BillingCycle = null`;
      - an `Active` account whose complimentary grant is in force (`IsComplimentary && IsActiveAt(now)`) stays `Active`;
      - any other `Active` account becomes `PastDue` with `GraceEndsAt ??= now + grace`;
      - `PastDue`, `Suspended` and `NoPlan` keep their status.
    - It never reads or writes `LastBillingEventAt`: the ledger does (Task 9).
  - `BillingEvent`:
    - `long Id`, `string PaddleEventId` (unique, max 64), `string EventType` (max 64);
    - `DateTime OccurredAt`, `DateTime ReceivedAt`;
    - `long? CustomerAccountId` (FK `ON DELETE SET NULL`);
    - `bool Applied`.
- Database:
  - `ux_customer_account_paddle_subscription_id` is unique where not null.
  - `billing_event.paddle_event_id` is unique.

- [ ] **Step 1: Write the failing unit tests:**
  - `GivenNoPlan_WhenActive_ThenActiveOnThePlanWithTheSubscription`;
  - `GivenAComplimentaryAccount_WhenActive_ThenTheGrantIsCleared`;
  - `GivenActive_WhenPastDue_ThenPastDueWithGraceFromNow`;
  - `GivenPastDueWithGrace_WhenPastDueAgain_ThenTheGraceIsKept`;
  - `GivenPastDue_WhenActive_ThenActiveAndGraceCleared`;
  - `GivenActivePaid_WhenEnded_ThenPastDueAndTheSubscriptionIsForgotten`;
  - `GivenActiveComplimentaryInForce_WhenEnded_ThenStillActive`;
  - `GivenPastDue_WhenEnded_ThenTheRunningGraceIsLeft`;
  - `GivenSuspended_WhenEnded_ThenNothingChangesButTheSubscriptionIsForgotten`;
  - `GivenNoPlan_WhenPastDue_ThenNothingChanges`;
  - `GivenAnyChange_WhenApplied_ThenThePreviousStatusIsReturned`.
- [ ] **Step 2: Write the failing functional tests** in `BillingSchemaTests`:
  - `GivenTwoAccounts_WhenBothTakeTheSameSubscriptionId_ThenTheSecondFails`;
  - `GivenABillingEvent_WhenTheSameEventIdIsInsertedAgain_ThenItFails`;
  - `GivenAnAccountWithEvents_WhenTheAccountIsDeleted_ThenItsEventsRemainWithoutIt`.
- [ ] **Step 3: Run them.** Expected: they fail to compile.
- [ ] **Step 4: Implement** the entities, maps and migration.
- [ ] **Step 5: Run** both classes, then `CustomerAccountSchemaTests`, `CustomerAccountMigrationTests` and the legal-basis tests that pin the notice version (`grep -rl CurrentPrivacyNoticeVersion tests`). Expected: all pass.
- [ ] **Step 6: Commit:** `feat: add paddle billing schema and transitions`.

### Task 4: The Paddle client

**Files:**
- Create:
  - `src/Application/ArturRios.Heimdall.Shared/Billing/IPaddleClient.cs`;
  - `PaddleResult.cs`;
  - `PaddlePrice.cs`.
- Create `src/Presentation/ArturRios.Heimdall.WebApi/Billing/PaddleClient.cs`. Register it in `BillingRegistrationExtensions` with `AddHttpClient<IPaddleClient, PaddleClient>` (15 s timeout, base address from `PaddleOptions.Environment`), only when `Configured`. Otherwise register `UnconfiguredPaddleClient`, which answers `Unavailable` and never sends.
- Test:
  - `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/PaddleClientTests.cs` (unit, stub handler);
  - `PaddleRegistrationTests.cs` (functional).
- Create the test support:
  - `Support/FakePaddleClient.cs`, which records calls, has settable results per method, and defaults to `Ok` with `https://checkout.test/checkout?_ptxn=txn_test` and `https://portal.test/session`;
  - `Support/PaddleTestSettings.cs`: `Values`, a configuration dictionary for a configured sandbox with the Task 2 ids, the webhook secret `"pdl_ntfset_test_secret"` and the checkout URL `"https://ui.test/checkout"`.

**Interfaces:**
- Produces:
  - `enum PaddleOutcomes { Ok, Rejected, Unavailable }`.
  - `sealed record PaddleResult<T>(PaddleOutcomes Outcome, T? Value, string? ErrorCode)`, with static `Ok(T)`, `Rejected(string?)` and `Unavailable()`.
  - `sealed record PaddlePrice(string Id, long Amount, string CurrencyCode)`.
  - `IPaddleClient`:
    - `Task<PaddleResult<string>> CreateCheckoutAsync(string priceId, Guid customerAccountId, string? paddleCustomerId, CancellationToken ct)` returns the checkout URL;
    - `Task<PaddleResult<bool>> ChangeSubscriptionPriceAsync(string subscriptionId, string priceId, CancellationToken ct)`;
    - `Task<PaddleResult<string>> CreatePortalSessionAsync(string customerId, string? subscriptionId, CancellationToken ct)` returns the portal URL;
    - `Task<PaddleResult<IReadOnlyList<PaddlePrice>>> GetPricesAsync(IReadOnlyCollection<string> priceIds, CancellationToken ct)`.

- [ ] **Step 1: Write the failing tests:**
  - For each of the four calls, `Given<Call>_WhenSent_ThenItCallsPaddleWithTheBodyAndKey`, asserting the method, path, `Authorization` and JSON body from Global Constraints' table.
  - `GivenATransactionResponse_WhenCheckingOut_ThenTheCheckoutUrlIsReturned`.
  - `GivenAPricesResponse_WhenRead_ThenAmountsAreParsedFromStrings`.
  - `GivenA4xxWithACode_WhenCalled_ThenRejectedWithTheCode`.
  - `GivenA5xx_WhenCalled_ThenUnavailable`.
  - `GivenATimeout_WhenCalled_ThenUnavailable`.
  - `GivenAFailure_WhenLogged_ThenNeitherTheKeyNorTheBodyIsLogged`, using `RecordingLoggerProvider`.
  - In `PaddleRegistrationTests`:
    - `GivenNoPaddleSettings_WhenTheHostStarts_ThenTheUnconfiguredClientIsRegistered`;
    - `GivenPaddleSettings_WhenTheHostStarts_ThenPaddleClientIsRegistered`.
- [ ] **Step 2: Run them.** Expected: they fail to compile.
- [ ] **Step 3: Implement.** Use `System.Text.Json` with snake_case names for Paddle bodies.
- [ ] **Step 4: Run** both classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: call paddle's billing api`.

### Task 5: Plans and their prices (`GET /api/plans`, FR-BI-13)

**Files:**
- Create:
  - `src/Application/ArturRios.Heimdall.Shared/Billing/IPlanPrices.cs`;
  - `src/Presentation/ArturRios.Heimdall.WebApi/Billing/CachedPlanPrices.cs` (singleton);
  - `ListPlansQuery`, its handler and `PlanOutput`, `PriceOutput` in the Query project;
  - `Controllers/PlanController.cs`.
- Test:
  - `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/PlanControllerTests.cs` (functional);
  - `CachedPlanPricesTests.cs` (unit, `FakeTimeProvider`).

**Interfaces:**
- Produces:
  - `IPlanPrices.GetAsync(CancellationToken ct) : Task<IReadOnlyDictionary<string, PaddlePrice>>`, keyed by price id; empty when billing is off or Paddle has never answered.
  - `PlanOutput { string Code; string Name; int MaxScopes; int MaxUsers; PriceOutput? MonthlyPrice; PriceOutput? YearlyPrice }` and `PriceOutput { long Amount; string CurrencyCode }`, with amounts in minor units.
  - `GET /api/plans`: `[AllowAnonymous]`, public plans only, ordered by `MaxScopes`, answered as `DataOutput<IReadOnlyList<PlanOutput>>`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenBillingOff_WhenListed_ThenThreePlansWithLimitsAndNoPrices`;
  - `GivenPaddlePrices_WhenListed_ThenEachPlanHasItsMonthlyAndYearlyPrice`, with the fake returning 900/9000, 2900/29000 and 7900/79000 USD;
  - `GivenPaddleUnavailable_WhenListed_ThenLimitsAreAnsweredWithNullPrices`;
  - in `CachedPlanPricesTests`:
    - `GivenACachedRead_WhenAskedWithinAnHour_ThenPaddleIsNotCalledAgain`;
    - `GivenAnHourPassed_WhenAsked_ThenPaddleIsCalledAgain`;
    - `GivenAFailureAfterASuccess_WhenAsked_ThenTheLastGoodPricesAreServed`;
    - `GivenAFailure_WhenAskedWithinAMinute_ThenPaddleIsNotCalledAgain`;
    - `GivenConcurrentReads_WhenTheCacheIsEmpty_ThenPaddleIsCalledOnce`.
- [ ] **Step 2: Run them.** Expected: they fail to compile.
- [ ] **Step 3: Implement.** Use `SemaphoreSlim` for the single fetch, and `TimeProvider` for the clock.
- [ ] **Step 4: Run** both classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: list plans with paddle's prices`.

### Task 6: Start a checkout (UC-76, FR-BI-14)

**Files:**
- Create in the Command project:
  - `StartCheckoutCommand` (`IActorScoped`, `string Plan`, `string Cycle`), its validator and its handler;
  - `CheckoutCommandOutput { Guid Id; string CheckoutUrl }`, whose audit target is the account.
- Modify:
  - `CustomerAccountMessages` and its map (Global Constraints);
  - `BillingMessages.cs` and `BillingMessageMap.cs` (create both);
  - `CustomerAccountController`: `POST api/customer-account/checkout`, `[RoleRequirement((int)Roles.ScopeAdmin)]`, answering 200.
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/CustomerAccountCheckoutTests.cs`.

**Interfaces:**
- Consumes: `IPaddleClient.CreateCheckoutAsync`, `PaddleOptions.PriceIdFor`.
- Produces: the message constants and maps the later tasks reuse.

- [ ] **Step 1: Write the failing tests:**
  - `GivenANoPlanAccount_WhenCheckingOutGrowthYearly_ThenTheCheckoutUrlIsAnsweredForGrowthsYearlyPrice`, asserting the fake saw `pri_01m93kr3c64ffsbq77j3h2vcyq` and the account's `PublicId`;
  - `GivenAKnownPaddleCustomer_WhenCheckingOut_ThenTheCustomerIdIsSent`;
  - `GivenAPastDueAccountWithoutSubscription_WhenCheckingOut_ThenAllowed`;
  - `GivenAComplimentaryAccountWithAnEndDate_WhenCheckingOut_ThenAllowed`;
  - `GivenAComplimentaryAccountWithNoEnd_WhenCheckingOut_Then409NothingToPay`;
  - `GivenALiveSubscription_WhenCheckingOut_Then409SubscriptionExists`;
  - `GivenAScopeAdminWithoutAnAccount_WhenCheckingOut_Then404NoCustomerAccount`;
  - `GivenAnUnknownPlanOrCycle_WhenCheckingOut_Then400` (theory: `PlanUnknown`, `CycleUnknown`);
  - `GivenAPriceIdInTheBody_WhenCheckingOut_ThenItIsIgnored`;
  - `GivenBillingOff_WhenCheckingOut_Then503AndPaddleIsNotCalled`;
  - `GivenPaddleUnavailable_WhenCheckingOut_Then503AndTheAccountIsUnchanged`;
  - `GivenAUser_WhenCheckingOut_Then403`;
  - `GivenACheckout_WhenAudited_ThenTheEntryTargetsTheAccount`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.** Paddle answering `Rejected` is logged at Error and answered 503 `BillingUnavailable`: a refused transaction means the configuration is wrong, not the customer's input.
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: start a paddle checkout (uc-76)`.

### Task 7: Change plan (UC-77, FR-BI-15)

**Files:**
- Create: `ChangePlanCommand` (`IActorScoped`, `Plan`, `Cycle`), its validator and handler; the output reuses `CustomerAccountCommandOutput`.
- Modify `CustomerAccountController`: `PUT api/customer-account/plan` answers 202 `PlanChangeRequested`.
- Test: `CustomerAccountChangePlanTests.cs`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenASubscriptionOnStarterMonthly_WhenChangingToScaleMonthly_Then202AndPaddleIsAskedForScalesMonthlyPrice`;
  - `GivenAChange_WhenAnswered_ThenTheAccountsPlanIsUnchangedUntilTheWebhook`;
  - `GivenTheSamePlanAndCycle_WhenChanging_Then409PlanUnchanged`;
  - `GivenMonthly_WhenChangingToTheSamePlanYearly_Then202`;
  - `GivenNoSubscription_WhenChanging_Then409NoSubscription`;
  - `GivenPaddleRejects_WhenChanging_Then409PlanChangeRefused`;
  - `GivenPaddleUnavailable_WhenChanging_Then503`;
  - `GivenBillingOff_WhenChanging_Then503`;
  - `GivenASmallerPlanWhileOverItsLimits_WhenChanging_Then202`, since §6.3 allows it.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: change a subscription's plan (uc-77)`.

### Task 8: The billing portal (UC-78, FR-BI-16)

**Files:**
- Create: `OpenBillingPortalCommand` (`IActorScoped`) and its handler; `BillingPortalCommandOutput { Guid Id; string Url }`.
- Modify `CustomerAccountController`: `POST api/customer-account/portal` answers 200.
- Test: `CustomerAccountPortalTests.cs`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAPaddleCustomerWithASubscription_WhenOpeningThePortal_ThenTheUrlIsAnsweredAndTheSubscriptionSent`;
  - `GivenAPaddleCustomerWithoutSubscription_WhenOpeningThePortal_ThenAnEmptySubscriptionListIsSent`;
  - `GivenNoPaddleCustomer_WhenOpeningThePortal_Then409NoBillingCustomer`;
  - `GivenPaddleUnavailable_WhenOpeningThePortal_Then503`;
  - `GivenBillingOff_WhenOpeningThePortal_Then503`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: open paddle's billing portal (uc-78)`.

### Task 9: Receive Paddle's events (UC-79, FR-BI-17)

**Files:**
- Create in `src/Application/ArturRios.Heimdall.Command/Billing/`:
  - `PaddleSignature.cs`;
  - `PaddleEvent.cs`, with its parser;
  - `IBillingEventLedger.cs`.
- Create `src/Infrastructure/ArturRios.Heimdall.Data/Persistence/BillingEventLedger.cs`, following `ApplicationCredentialSlots`: execution strategy, transaction, `SELECT … FOR UPDATE` on the account row.
- Create `ReceivePaddleEventCommand { string Signature; string Body }`, its handler, and `ReceivePaddleEventCommandOutput`, which implements `IAuditTarget` and `IAuditedSideEffects` (ruling 10).
- Create `src/Command/Auditing/CustomerAccountAuditActions.cs` with `static string StatusChanged(CustomerAccountStatuses from, CustomerAccountStatuses to)`.
- Create `Controllers/BillingWebhookController.cs`: `POST api/billing/paddle/webhook`, `[AllowAnonymous]`, `[RequestSizeLimit(65_536)]`, not rate-limited. It reads `Request.Body` as text and the `Paddle-Signature` header.
- Test:
  - `PaddleSignatureTests.cs` (unit);
  - `PaddleEventTests.cs` (unit);
  - `BillingWebhookTests.cs` (functional);
  - `Support/TestPaddleEvents.cs`: builds a subscription event body and signs it.

**Interfaces:**
- Produces:
  - `static bool PaddleSignature.IsValid(string? header, string body, string secret, DateTimeOffset now)`. It computes HMAC-SHA256 of `"{ts}:{body}"` with the secret, compares it in constant time with each `h1`, and refuses when `|now - ts| > 5 min`.
  - `sealed record PaddleEvent(string EventId, string EventType, DateTime OccurredAt, PaddleSubscriptionData? Subscription)`.
  - `sealed record PaddleSubscriptionData(string Id, string Status, string? CustomerId, string? PriceId, DateTime? PeriodEndsAt, Guid? CustomerAccountId)`, present only for `subscription.*` events.
  - `static PaddleEvent? PaddleEvent.TryParse(string body)` returns null when the body is unreadable.
  - `enum LedgerOutcomes { Duplicate, UnknownAccount, NotApplied, Applied }`.
  - `sealed record LedgerResult(LedgerOutcomes Outcome, Guid? AccountId, CustomerAccountStatuses? From, CustomerAccountStatuses? To)`.
  - `IBillingEventLedger.RecordAsync(PaddleEvent paddleEvent, Func<CustomerAccount, bool> apply, CancellationToken ct) : Task<LedgerResult>`. In one transaction it:
    1. resolves the account (ruling 7) and locks it;
    2. inserts the event with `ON CONFLICT (paddle_event_id) DO NOTHING`, answering `Duplicate` if nothing was inserted;
    3. answers `UnknownAccount` when there is no account;
    4. answers `NotApplied` when `OccurredAt < LastBillingEventAt`, or when `apply` returns false;
    5. otherwise sets `Applied` and `LastBillingEventAt = OccurredAt`, and saves.
- The handler's `apply` returns false, and logs at Warning, for:
  - a non-subscription event;
  - an unconfigured price id;
  - a foreign subscription (ruling 6).

  Otherwise it builds a `SubscriptionSnapshot` from `PaddleOptions.PlanFor` and calls `ApplySubscription`.
- Answers:
  - billing off: 503;
  - a bad signature: 401 `InvalidSignature`, with nothing recorded;
  - an unreadable body: 400 `EventUnreadable`;
  - anything else: 200 `EventReceived`.

- [ ] **Step 1: Write the failing unit tests:**
  - in `PaddleSignatureTests`:
    - `GivenAValidSignature_WhenChecked_ThenValid`;
    - `GivenATamperedBody_WhenChecked_ThenInvalid`;
    - `GivenAWrongSecret_WhenChecked_ThenInvalid`;
    - `GivenATimestampSixMinutesOld_WhenChecked_ThenInvalid`;
    - `GivenATimestampSixMinutesAhead_WhenChecked_ThenInvalid`;
    - `GivenTwoH1sOneValid_WhenChecked_ThenValid`;
    - `GivenNoHeaderOrNoH1_WhenChecked_ThenInvalid`.
  - in `PaddleEventTests`:
    - `GivenASubscriptionUpdatedBody_WhenParsed_ThenItsFieldsAreRead`;
    - `GivenATransactionEvent_WhenParsed_ThenItHasNoSubscription`;
    - `GivenMalformedJson_WhenParsed_ThenNull`.
- [ ] **Step 2: Write the failing functional tests** in `BillingWebhookTests`:
  - `GivenANoPlanAccount_WhenSubscriptionActivatedArrives_ThenActiveOnThePlanWithItsCycleAndPeriod`;
  - `GivenActive_WhenPastDueArrives_ThenPastDueWithGraceFourteenDaysFromNow`, with `FakeTimeProvider`;
  - `GivenActivePaid_WhenCanceledArrives_ThenPastDueAndTheSubscriptionIsForgotten`;
  - `GivenTheSameEventTwice_WhenReceived_ThenAppliedOnceAndBothAnswered200`;
  - `GivenAnAppliedActiveEvent_WhenAnOlderPastDueArrives_ThenRecordedButNotApplied`;
  - `GivenAnAccountWithASubscription_WhenAnotherSubscriptionsEventArrives_ThenItIsNotApplied`;
  - `GivenAnUnknownPriceId_WhenActivatedArrives_ThenRecordedButNotApplied`;
  - `GivenNoCustomData_WhenAnEventForAKnownSubscriptionArrives_ThenTheAccountIsFoundBySubscription`;
  - `GivenAnUnknownAccount_WhenAnEventArrives_ThenRecordedWithoutAccountAnd200`;
  - `GivenABadSignature_WhenReceived_Then401AndNothingIsRecorded`;
  - `GivenBillingOff_WhenReceived_Then503`;
  - `GivenAnUnreadableSignedBody_WhenReceived_Then400`;
  - `GivenATransition_WhenAudited_ThenAStatusChangedEntryNamesBothStatuses`;
  - `GivenTwoEventsForOneAccountAtOnce_WhenReceived_ThenBothAreRecordedAndTheNewerWins`. Use `PauseBeforeCommit`, as the race tests do.
  - `GivenPastDue_WhenANewUserIsCreatedByTheOwner_Then403PaymentOverdue` belongs to Task 10.
- [ ] **Step 3: Run them.** Expected: they fail to compile.
- [ ] **Step 4: Implement.**
- [ ] **Step 5: Run** the three classes. Expected: they pass.
- [ ] **Step 6: Commit:** `feat: receive paddle's subscription events (uc-79)`.

### Task 10: What `PastDue` and a subscription change elsewhere

**Files:**
- Modify the limits:
  - `CustomerLimits`: `LimitRefusal.PaymentOverdue` when the account's `Status` is `PastDue`;
  - `OwnerMessage` maps it to `PaymentOverdue`;
  - `CustomerAccountMessageMap` gives it 403.
- Modify UC-75: `CustomerAccountOutput`, its view and its projections gain:
  - `string? BillingCycle` (camelCase);
  - `DateTime? CurrentPeriodEndsAt`;
  - `DateTime? GraceEndsAt`;
  - `bool Subscribed`.

  UC-81's list shows them too.
- Modify deletion:
  - `CustomerScopeCascade` (or `DeletionImpactReader`, whichever the handlers consult first) refuses with `SubscriptionBlocksDeletion` when the person's account has a `PaddleSubscriptionId`;
  - add `SubscriptionBlocksDeletion` to the maps of `DeletePersonCommandHandler`, `HardDeletePersonCommandHandler`, `RequestErasureCommandHandler` and `AnonymiseExpiredDeletionsCommandHandler` (the pass skips such a person and logs at Warning);
  - the deletion-impact output gains `bool SubscriptionBlocks`.
- Test, extending the existing classes:
  - `CustomerLimitsTests`;
  - `PersonControllerCreateTests` (or wherever UC-06's owner-limit tests live: `grep -rl UserLimitReached tests`);
  - `CustomerAccountControllerTests`;
  - `PersonControllerDeletionImpactTests`;
  - `CustomerScopeCascadeTests`;
  - `AuthControllerRequestErasureTests`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenPastDue_WhenChecked_ThenPaymentOverdue`;
  - `GivenPastDue_WhenTheOwnerCreatesAUser_Then403PaymentOverdue`;
  - `GivenPastDue_WhenAnonymousRegisters_Then403WithTheGenericCopy`;
  - `GivenASubscribedAccount_WhenRead_ThenCycleAndPeriodAndSubscribedAreAnswered`;
  - `GivenALiveSubscription_WhenASystemAdminDeletesTheHolder_Then409AndNothingIsDeleted`;
  - `GivenALiveSubscription_WhenTheHolderRequestsErasure_Then409`;
  - `GivenALiveSubscription_WhenHardDeleted_Then409`;
  - `GivenALiveSubscription_WhenTheImpactIsRead_ThenSubscriptionBlocksIsTrue`;
  - `GivenALiveSubscription_WhenTheAnonymisationPassRuns_ThenThePersonIsSkipped`.
- [ ] **Step 2: Run** each class. Expected: the new tests fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** each touched class. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: refuse new users and deletion while billed`.

### Task 11: Keep billing events a year

**Files:**
- Modify:
  - `DataRetentionOptions`: `BillingEventRetention = 365 days`, overridable like its neighbours;
  - `PurgeExpiredTokensCommandHandler` and its output: purge `billing_event` rows whose `ReceivedAt` is older than the retention;
  - `TokenRetentionService.StartupDescription` and its summary.
- Test: extend the retention tests that cover `PurgeExpiredTokensCommand` (`grep -rl PurgeExpiredTokens tests`).

- [ ] **Step 1: Write the failing tests:**
  - `GivenABillingEventOlderThanAYear_WhenPurged_ThenItIsDeleted`;
  - `GivenARecentBillingEvent_WhenPurged_ThenItStays`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: purge billing events after a year`.

### Task 12: Contract, changelog and pull request

- [ ] **Step 1:** Run `python3 scripts/openapi.py`, then `python3 scripts/openapi.py --check`. Expected: up to date. Every new action's statuses are in its map.
- [ ] **Step 2:** Add CHANGELOG `[Unreleased]`:
  - Added: UC-76 to UC-79, `GET /api/plans`, the seven variables.
  - Changed: UC-75's fields, `PaymentOverdue`, deletion refused with a live subscription, privacy notice 1.6.
  - `### Upgrading`:
    - release with heimdall-ui, API first;
    - set the Paddle variables, or billing stays off;
    - the owner's Paddle steps.
- [ ] **Step 3:** Run, in order:
  1. `dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --exclude-diagnostics CS8618`;
  2. the unit tests;
  3. every functional class this plan touched, one at a time;
  4. CI's three shards under Release, one at a time.

  Expected: all pass.
- [ ] **Step 4:** Run the final whole-branch review, then push and open the pull request into `develop`.
  - The body says what changes and why, how it was tested, and the owner's steps: the Paddle dashboard, then the `ygg vars set` commands for development and homologation.
  - It ends with the Claude Code line.

## yggdrasil

### Task 13: Pass heimdall-ui's Paddle build arguments

**Files:** `stacks/heimdall-ui.yml` gains `HEIMDALL_PADDLE_CLIENT_TOKEN: ${HEIMDALL_PADDLE_CLIENT_TOKEN:-}` and `HEIMDALL_PADDLE_ENVIRONMENT: ${HEIMDALL_PADDLE_ENVIRONMENT:-}` under `ui.build.args`. Add a CHANGELOG entry. Add docs/variables.md lines if they list heimdall-ui's arguments.

- [ ] **Step 1:** Make the change and run the stack tests that read `stacks/*.yml` (`grep -l heimdall-ui scripts/test_*.py`), with the venv `PATH`. Expected: they pass.
- [ ] **Step 2:** Commit `feat: pass heimdall-ui's paddle build args`, push `feature/heimdall-ui-paddle-build-args`, and open its pull request into `develop`.
  - The owner merges and releases yggdrasil before heimdall-ui's 2b reaches homologation.
  - Until then the arguments are empty, and `/checkout` says checkout isn't set up.

## heimdall-ui

### Task 14: Client, repositories and configuration

**Files:**
- Modify the client:
  - `api/heimdall.json`, from heimdall-api's branch;
  - regenerate it with `dart run tool/generate_api_client.dart`.
- Modify the account repository:
  - `customer_account.dart`: `billingCycle`, `currentPeriodEndsAt`, `graceEndsAt`, `subscribed`;
  - `customer_account_repository(.dart|_impl.dart)`: `checkout(String plan, String cycle) → Result<Uri>`, `changePlan(String plan, String cycle) → Result<void>`, `portal() → Result<Uri>`.
- Create the plans feature:
  - `lib/features/plans/domain/plan.dart`: `Plan`, with `code`, `name`, `maxScopes`, `maxUsers`, `monthly` and `yearly` as `Price?`, where `Price` has `amount` (minor units) and `currencyCode`;
  - `plan_repository.dart` + `_impl.dart`: `list() → Result<List<Plan>>`, plus its provider.
- Modify configuration:
  - `lib/core/config/app_config.dart`: `paddleClientToken` and `paddleEnvironment` (`sandbox` or `production`), from `String.fromEnvironment`;
  - `Dockerfile`: the two `ARG`s and `--dart-define`s;
  - `docker/nginx.conf`: `location = /checkout` (ruling 15), adding to the existing policy:
    - `script-src https://cdn.paddle.com`;
    - `style-src https://cdn.paddle.com`;
    - `frame-src https://buy.paddle.com https://sandbox-buy.paddle.com`;
    - `connect-src https://*.paddle.com`;
    - `img-src https://*.paddle.com`.

    Check the list against Paddle's Content-Security-Policy page while implementing, and fix it in homologation if the console reports a blocked source.
- Test: the repositories' tests (mocktail, as the existing ones); `app_config_test.dart`.

- [ ] **Step 1: Write the failing tests:**
  - each repository method maps the client's answer and a 409 or 503 to `Result` errors carrying the API's message;
  - `Plan` parses null prices;
  - `AppConfig` reads empty Paddle values as null.
- [ ] **Step 2: Run** `flutter test` on those files. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `ci/api-client-drift.sh`, `flutter analyze`, and the tests. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: add billing calls and paddle settings`.

### Task 15: The checkout page (UI-49)

**Files:**
- Create in `lib/features/checkout/`:
  - `domain/paddle_checkout.dart`, an interface: `Future<void> open({required String token, required bool sandbox, required Uri successUrl, required void Function() onClosed})`;
  - `data/paddle_checkout_web.dart`. It uses `package:web` and `dart:js_interop`:
    1. inject `https://cdn.paddle.com/paddle/v2/paddle.js` once and await its load;
    2. call `Paddle.Environment.set('sandbox')` when `sandbox`;
    3. call `Paddle.Initialize({token, checkout: {settings: {successUrl}}, eventCallback})`. Paddle.js opens the checkout for `_ptxn` itself;
    4. call `onClosed` on `checkout.closed`.
  - `data/paddle_checkout_stub.dart`, a conditional import as in `platform_file_saver`;
  - `presentation/checkout_screen.dart`.
- Modify `lib/app/router.dart`: the `checkoutRoute = '/checkout'` constant, in the public routes, and the route itself.
- Test: `test/features/checkout/checkout_screen_test.dart`, with a fake `PaddleCheckout`.

**Behaviour:**
- **Opening:** the screen shows "Opening the secure checkout…" and calls `open` with `successUrl = <origin>/billing?checkout=completed`. `onClosed` goes to `/billing`.
- **Not set up:** without `_ptxn`, or without a client token, it says "Checkout isn't set up here." with a link to Billing.
- **Not the web:** it says "Checkout opens in your browser." Non-web builds never route here, since Billing launches the URL externally.

- [ ] **Step 1: Write the failing widget tests:**
  - `givenATransactionAndToken_whenShown_thenPaddleIsOpenedWithTheSuccessUrl`;
  - `givenNoTransaction_whenShown_thenItSaysCheckoutIsNotSetUp`;
  - `givenNoToken_whenShown_thenItSaysCheckoutIsNotSetUp`;
  - `givenTheCheckoutCloses_whenClosed_thenBillingIsShown`;
  - `givenSignedOut_whenCheckoutIsOpened_thenTheRouteIsPublic` (router test).
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the tests, `flutter analyze` and `ci/build-web.sh`. The web build compiles the interop. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: open paddle's checkout (ui-49)`.

### Task 16: Billing's actions (UI-48)

**Files:**
- Modify:
  - `billing_controller.dart`: loads the account and the plans; `subscribe(plan, cycle)`, `changePlan(plan, cycle)`, `managePayment()`, and the post-checkout polling (ruling 16);
  - `billing_screen.dart`;
  - `lib/app/router.dart`, to pass `?checkout=completed` through.
- Create `presentation/plan_picker.dart`: plan cards from `PlanRepository` with a Monthly/Yearly switch. Prices are formatted from minor units, and a null price shows "Price shown at checkout".
- Test: `billing_screen_test.dart` and `billing_controller_test.dart`.

**Behaviour:**
- **No subscription** (`subscribed` false, and not complimentary with no end): the picker with **Subscribe**.
  - On web this calls `launchUrl(url, webOnlyWindowName: '_self')`.
  - Elsewhere it calls `launchUrl(url, mode: LaunchMode.externalApplication)`.
- **Complimentary with no end:** no picker, and the line "Your free plan has no end date."
- **Subscribed:**
  - the plan and cycle, and "Renews on <currentPeriodEndsAt>";
  - **Change plan** opens the picker with the current plan marked and a confirmation: "You're charged or credited the difference now." On 202 it shows the API's message and reloads.
  - **Manage payment** opens the portal URL in a new tab on web (`_blank`), or externally elsewhere.
- **`PastDue`:** the status reads "Payment overdue", with "Update your payment by <graceEndsAt>". **Manage payment** comes first when subscribed; otherwise the picker is shown. The banner on every screen is 2c's.
- **Errors:** a 409 or 503 shows the API's message in a snackbar.

- [ ] **Step 1: Write the failing tests:**
  - `givenNoPlan_whenShown_thenThePickerOffersSubscribe`;
  - `givenSubscribe_whenTapped_thenTheCheckoutUrlIsLaunchedInPlaceOnWeb`;
  - `givenSubscribed_whenShown_thenChangePlanAndManagePaymentAreOffered`;
  - `givenChangePlanConfirmed_whenAccepted_thenTheApiIsCalledAndTheMessageShown`;
  - `givenPastDue_whenShown_thenTheGraceDateIsShown`;
  - `givenComplimentaryWithNoEnd_whenShown_thenNoPicker`;
  - `givenCheckoutCompleted_whenTheAccountBecomesSubscribed_thenPollingStops`;
  - `givenCheckoutCompleted_whenNeverSubscribed_thenPollingStopsAfterTenTries`;
  - `givenNullPrices_whenShown_thenPriceShownAtCheckout`;
  - `givenA503_whenSubscribing_thenTheMessageIsShown`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the tests and `flutter analyze`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: subscribe and manage billing (ui-48)`.

### Task 17: The public page reads `GET /api/plans` (UI-45)

**Files:**
- Modify:
  - `lib/features/welcome/domain/plans.dart`: drop `monthlyUsd` and `yearlyUsd`;
  - `welcome_pricing.dart`, which merges `pricingPlans` with `PlanRepository.list()` by code (ruling 17);
  - every other user of the removed fields (`grep -rn "monthlyUsd\|yearlyUsd" lib test`).
- Test: `test/features/welcome/welcome_pricing_test.dart`.

- [ ] **Step 1: Write the failing tests:**
  - `givenApiPrices_whenShown_thenTheyAreTheApis`;
  - `givenApiLimits_whenShown_thenTheyAreTheApis`;
  - `givenTheCallFails_whenShown_thenConstantsLimitsAndPriceShownAtCheckout`;
  - `givenAYearlyToggle_whenShown_thenYearlyPrices`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the welcome tests and `flutter analyze`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: price the public page from the api`.

### Task 18: Documents, changelog and pull request

- [ ] **Step 1: Update the UI requirement documents:**
  - `docs/requirements/Use Case Specification Document.md`: UI-48's actions, UI-49, and UI-45's source of prices;
  - `System Requirements Document.md`: the two build arguments and the `/checkout` policy;
  - `Operations & Infrastructure Document.md`: the two build arguments.
- [ ] **Step 2:** Bundle privacy notice 1.6 the way 1.5 was bundled (`grep -rn "1\.5" lib assets test`).
- [ ] **Step 3:** Add CHANGELOG `[Unreleased]`, with `### Upgrading`:
  - requires heimdall-api with stage 2b;
  - requires yggdrasil with the build arguments;
  - set `HEIMDALL_PADDLE_CLIENT_TOKEN` and `HEIMDALL_PADDLE_ENVIRONMENT`.
- [ ] **Step 4:** Run `ci/api-client-drift.sh`, `flutter analyze`, `dart format --set-exit-if-changed lib test`, the full `flutter test` and `ci/build-web.sh`. Expected: all pass.
- [ ] **Step 5:** Run the final whole-branch review, then push and open the pull request into `develop`, ending with the Claude Code line.

## heimdall-docs

### Task 19: The billing flow

**Files:** create `content/en/docs/api/flows/billing.md`, following `customer-accounts.md`'s shape:
- the checkout sequence (UI → API → Paddle → `/checkout` → Paddle → webhook);
- plan change; the portal;
- the webhook: signature, idempotency, ordering;
- the status table for 2b;
- the variables.

Link it from `flows/_index.md` and from `customer-accounts.md`.

- [ ] **Step 1:** Write the page.
- [ ] **Step 2:** Run `hugo --minify`, then `python3 scripts/check_site.py --public public --build-log log`, then `rm -rf public`. Expected: no errors.
- [ ] **Step 3:** Commit `docs: add the billing flow`, push, and open the pull request into `main`, held until the API release.

## The owner's steps for homologation (in the pull request bodies, as commands)

1. **In the Paddle sandbox dashboard:**
   - set **Checkout → Checkout settings → Default payment link** to homologation's `/checkout`;
   - create a **client-side token**;
   - create an **API key** with write access to transactions, subscriptions and customers (portal sessions), and read access to prices;
   - add a **notification destination** for homologation's `https://<api host>/api/billing/paddle/webhook`, subscribed to every `subscription.*` event, and copy its secret.
2. **On the Application Server, as `ygg`:** run `ygg vars set heimdall-api@homologation …` for the seven variables, with the secrets typed hidden (`KEY=-`), and `ygg vars set heimdall-ui@homologation …` for the two UI arguments.
3. **Development:** repeat both with development's hosts and its own notification destination.
