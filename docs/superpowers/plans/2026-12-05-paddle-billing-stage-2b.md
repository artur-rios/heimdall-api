# Paying Through Paddle, Stage 2b Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship stage 2b of the paid-service design. Customers pay for a plan through Paddle:
- they subscribe at checkout (UC-76, UI-49);
- they change plan (UC-77);
- they manage payment in the provider's portal (UC-78);
- the provider's webhooks move their account between `NoPlan`, `Active` and `PastDue` (UC-79);
- the public page and Billing show the provider's prices (`GET /api/plans`).

The payment provider must be replaceable (owner, 2026-12-05).

**Architecture:**
- **heimdall-api:** billing is built against a provider-neutral port, `IBillingProvider`, in `ArturRios.Heimdall.Shared/Billing`. The port deals in plan codes, cycles, subscription ids and neutral webhook events.
  - **Paddle lives in its own project,** `src/Infrastructure/ArturRios.Heimdall.Billing.Paddle`. It holds Paddle's settings, its REST client, its price ids, signature checking and payload parsing, plus one registration method, `AddPaddleBilling`.
  - **The rest of heimdall-api never names Paddle:** domain, database, commands, queries, controllers and messages. `HEIMDALL_BILLING_PROVIDER` chooses the provider, and an empty value turns billing off.
  - **Commands do the neutral work:** a cached `IPlanPrices`, three customer commands, and an anonymous webhook per provider. The webhook asks the provider to authenticate and read the event, records it once in `BillingEvent`, and applies it through the pure domain method `CustomerAccount.ApplySubscription`, under a row lock.
- **heimdall-ui:** Billing only opens the checkout and portal URLs the API returns, so it stays neutral. The public `/checkout` page hosts the provider's script behind a `HostedCheckout` interface, with the Paddle implementation in its own folder. The public page reads `GET /api/plans`.
- **yggdrasil:** passes the UI's build arguments.

**Changing provider later** means:
1. a new `ArturRios.Heimdall.Billing.<Provider>` project implementing `IBillingProvider`, and a line in `BillingRegistrationExtensions`;
2. in heimdall-ui, a new `HostedCheckout` implementation, its build arguments and `/checkout`'s policy sources;
3. moving existing subscriptions, which is a business step, not code.

The Operations document gets a "Changing the payment provider" section that says this.

**Tech Stack:** .NET 10, EF Core + PostgreSQL, FluentValidation, ArturRios.* libraries, xUnit + Testcontainers, `Microsoft.Extensions.Time.Testing`; Flutter 3.50.1, Riverpod, go_router, mocktail, `url_launcher`, `package:web` + `dart:js_interop`, the generated `heimdall_api_client`. Paddle Billing API v1 and Paddle.js v2.

**Spec:** `docs/superpowers/specs/2026-12-03-paid-service-design.md`: §6.1, §6.3, §6.7 and §6.8, limited to what §10 assigns to stage 2b. Stage 2a's plan (`docs/superpowers/plans/2026-12-04-customer-accounts-stage-1.md`) holds the rulings this one builds on.

## Global Constraints

- **Branches.**
  - Use `feature/paddle-billing` in heimdall-api (it holds this plan), heimdall-ui and heimdall-docs, and `feature/heimdall-ui-billing-build-args` in yggdrasil.
  - Pull requests go into `develop`; heimdall-docs goes into `main`.
  - Merge only with the owner's approval.
- **Commits.**
  - Lowercase Conventional Commits.
  - Subject at most 50 characters; body wrapped at 72, saying why.
  - No attribution lines.
- **Tests.**
  - Write the test first. Names follow `GivenX_WhenY_ThenZ`.
  - API unit tests are `[UnitFact]`. Functional tests are `[FunctionalFact]`, in `[Collection(nameof(FunctionalCollection))]` classes that take `PostgresFixture db`.
  - Paddle's own tests also live in `ArturRios.Heimdall.WebApi.Tests`, in a `Billing/Paddle/` folder, so CI's shards and coverage include them with no pipeline change.
  - Run functional tests one class at a time: `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~<Class>"`.
  - Before the pull request, run CI's three shards under Release, one at a time (2a's lesson: a whole-table assertion broke when the class order shifted).
- **Provider isolation** (owner, 2026-12-05), enforced by `BillingProviderIsolationTests` (Task 2):
  - Every `.cs` file under `src/` outside `Infrastructure/ArturRios.Heimdall.Billing.Paddle/` has no occurrence of `Paddle`, case-insensitive. The one exception is the single `AddPaddleBilling` call, with its `using`, in `BillingRegistrationExtensions.cs`.
  - No project but `ArturRios.Heimdall.WebApi` references the Paddle project, and the Paddle project references only `ArturRios.Heimdall.Shared` and `ArturRios.Heimdall.Domain`.
  - Migrations, column names, messages, routes other than the webhook's `{provider}` segment, audit actions and response fields are neutral.
- **No test reaches a provider.**
  - The default fixture leaves `HEIMDALL_BILLING_PROVIDER` empty, so billing is off.
  - A neutral billing test builds its host with `new WebApiHostOptions { Configuration = BillingTestSettings.Enabled, ConfigureServices = s => s.AddSingleton<IBillingProvider>(fake) }` and uses `FakeBillingProvider`.
  - Paddle's client is unit-tested over a stub `HttpMessageHandler`, as `HermesEmailServiceTests` does.
- **API conventions** (as in 2a):
  - Only `PublicId` goes on the wire.
  - Every write is registered with `AddAuditedCommandHandler`.
  - Each action passes `ToActionResult(statusMap: <X>MessageMap.StatusCodes)` and fails only with constants in that map.
  - Commands that need the caller implement `IActorScoped`, and the controller calls `HttpContext.ApplyActor`.
  - Times are UTC and come from the injected `TimeProvider`.
- **Paddle's calls** (inside the Paddle project only; base `https://sandbox-api.paddle.com` for `sandbox`, `https://api.paddle.com` for `production`; `Authorization: Bearer <key>`; JSON with snake_case; 15 s timeout):

  | Purpose | Request | What is read back |
  | --- | --- | --- |
  | Checkout | `POST /transactions` `{"items":[{"price_id":P,"quantity":1}],"custom_data":{"customerAccountId":"<account PublicId>"},"checkout":{"url":"<HEIMDALL_PADDLE_CHECKOUT_URL>"}}`, plus `"customer_id":C` when known | `data.checkout.url` |
  | Plan change | `PATCH /subscriptions/{S}` `{"items":[{"price_id":P,"quantity":1}],"proration_billing_mode":"prorated_immediately"}` | status only |
  | Portal | `POST /customers/{C}/portal-sessions` `{"subscription_ids":[S]}` (empty without one) | `data.urls.general.overview` |
  | Prices | `GET /prices?id=<the six ids>&per_page=50` | `data[].id`, `data[].unit_price.amount` (a string of minor units), `data[].unit_price.currency_code` |

  How a call's outcome is classified:
  - A 2xx is `Ok`.
  - A 4xx is `Rejected`, carrying `error.code`.
  - A 5xx, a timeout or a network failure is `Unavailable`.
  - Keys, secrets and response bodies are never logged. Only the status, the error code and the request path are.
- **Paddle's webhook:**
  - **Header:** `Paddle-Signature: ts=<unix>;h1=<hex>[;h1=<hex>]`, with HMAC-SHA256 of `"{ts}:{rawBody}"` keyed by the destination's secret, and a tolerance of 5 minutes either way.
  - **Payload fields read:**
    - `event_id`, `event_type`, `occurred_at`;
    - `data.id`, `data.status`, `data.customer_id`;
    - `data.items[0].price.id`, `data.current_billing_period.ends_at`;
    - `data.custom_data.customerAccountId`.
  - **Status mapping:** `active` and `trialing` map to `Active`, `past_due` to `PastDue`, and `canceled` and `paused` to `Ended`.
- **Enumerations** (neutral, in Domain):
  - `BillingCycles { Monthly = 0, Yearly = 1 }`, on the wire as `monthly` / `yearly`;
  - `SubscriptionStates { Active, PastDue, Ended }`.
- **Exact copy** (constant: text, status). All of these are neutral, in `CustomerAccountMessages` or the new `BillingMessages`:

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
  | `UnknownProvider` (`BillingMessages`) | "Unknown payment provider." | 404 |
  | `InvalidSignature` (`BillingMessages`) | "The event's signature is invalid." | 401 |
  | `EventUnreadable` (`BillingMessages`) | "The event couldn't be read." | 400 |
  | `EventReceived` (`BillingMessages`) | "Event received." | 200 |

  `CustomerAccountMessageMap` also maps `BillingUnavailable`.
- **Compatibility.**
  - UC-75's output gains fields, and heimdall-ui 4.0.0's generated models reject unknown keys. So the API and UI release together, API first.
  - Say so under `### Upgrading` in both CHANGELOGs.
- **CHANGELOG.** Add an entry under `[Unreleased]` in each repository.

## Rulings Taken While Planning

Each ruling is a call the spec leaves open, or a deviation from it. The executor must not reverse any of these silently.

1. **Provider-neutral names** (owner, 2026-12-05). These replace §6.1/§6.2/§6.3's Paddle-named fields:
   - `CustomerAccount.BillingCustomerId` and `BillingSubscriptionId`;
   - `BillingEvent.Provider` and `ProviderEventId`, unique together.

   Paddle's price ids live in Paddle's settings, not on `Plan` (§6.1 already kept them out of the migration).
2. **Choosing the provider.**
   - `HEIMDALL_BILLING_PROVIDER` is empty (billing off) or `paddle`. Any other value fails startup.
   - With billing off:
     - the customer commands answer 503 `BillingUnavailable`;
     - any webhook answers 503;
     - `GET /api/plans` answers limits with null prices.
   - With `paddle`, all five Paddle variables are required, and startup fails naming any that are missing:
     - `HEIMDALL_PADDLE_ENVIRONMENT`, `_API_KEY`, `_WEBHOOK_SECRET`, `_PRICE_IDS` and `_CHECKOUT_URL`.
     - It also fails when the key's prefix contradicts the environment: `pdl_sdbx_` with `production`, or `pdl_live_` with `sandbox`.
   - `HEIMDALL_BILLING_GRACE_DAYS` (default 14) is neutral.
3. **The checkout page's address is a Paddle setting,** `HEIMDALL_PADDLE_CHECKOUT_URL`, sent as the transaction's `checkout.url`. Development and homologation share one sandbox, so a single default payment link can't serve both.
4. **`HEIMDALL_PADDLE_PRICE_IDS`** takes `code:monthlyPriceId:yearlyPriceId` entries, comma-separated, and every seeded plan code must appear exactly once.
5. **The webhook route is `POST /api/billing/{provider}/webhook`.** For Paddle that is `/api/billing/paddle/webhook`, §6.3's address. A `{provider}` other than the configured one's `Name` answers 404 `UnknownProvider`.
6. **The provider reads its own webhook.** The webhook takes the raw body and the request headers, and answers one of three neutral results: `Invalid`, `Unreadable` or `Event(BillingProviderEvent)`. Commands never see signatures or payload shapes.
7. **Paying ends a free grant.** An `Active` subscription event clears `IsComplimentary` and `ComplimentaryUntil`. If the subscription later ends, the account goes `PastDue`.
8. **Subscription events are driven by state, not event type.** Paddle's adapter maps every `subscription.*` event through `data.status`. Any other event is answered as a `BillingProviderEvent` with no subscription, and is recorded but not applied.
9. **Ordering and foreign subscriptions.** `CustomerAccount.LastBillingEventAt` holds the newest applied event's time. An event with any of these properties is recorded, not applied, and logged at Warning:
   - it is older than `LastBillingEventAt`;
   - it names a subscription other than the account's current non-null one;
   - its plan is unknown (a price not in the provider's settings).
10. **Account resolution.** The account is found by the event's `AccountId` (Paddle: the custom data its checkout carried), else by `BillingSubscriptionId`. An unknown account is recorded with no account and logged at Warning.
11. **Stage 2b stores only what it uses:** `BillingCustomerId`, `BillingSubscriptionId` (unique where not null), `BillingCycle`, `CurrentPeriodEndsAt`, `GraceEndsAt` and `LastBillingEventAt`. `SuspendedAt` and `DeletionDueAt` arrive with 2c.
12. **The grace period in 2b.** `PastDue` sets `GraceEndsAt` to now plus the grace period, unless it is already set. 2c's pass acts on it.
13. **The audit trail of a transition.** A status change is recorded as an audited side effect named `CustomerAccountStatusChanged:<old>-><new>`, camelCase, targeting the account. The webhook command's own entry targets the account, or nothing when unknown.
14. **Deletion refuses a live subscription.**
    - UC-09, UC-10, UC-42 and the anonymisation pass refuse with 409 `SubscriptionBlocksDeletion` while the person's account has a `BillingSubscriptionId`. The pass skips such a person.
    - The deletion-impact output gains `subscriptionBlocks: bool`.
15. **Billing events are kept 365 days,** purged by the token retention pass. `customer_account_id` is `ON DELETE SET NULL`.
16. **`GET /api/plans` caching.** A successful read is cached for an hour, a failure for a minute, with one fetch at a time. A failure serves the last good prices, else null prices. The route isn't rate-limited.
17. **heimdall-ui's checkout is a port too.**
    - **The interface:** `HostedCheckout` (`lib/features/checkout/domain/`), with Paddle's implementation in `lib/features/checkout/paddle/`.
    - **Build arguments:** `HEIMDALL_BILLING_PROVIDER` (empty or `paddle`), `HEIMDALL_PADDLE_CLIENT_TOKEN` and `HEIMDALL_PADDLE_ENVIRONMENT`, named like the repository's other `HEIMDALL_*` arguments rather than §6.8's `PADDLE_*`. The client token is public by Paddle's design.
    - **Neutral code:** Billing, the repositories and the public page never name Paddle. A test fails if any file under `lib/` outside `lib/features/checkout/paddle/`, or `lib/app/` provider selection, contains "paddle".
18. **The provider's sources are allowed only on `/checkout`.**
    - nginx gets a `location = /checkout` whose policy adds the sources listed in Task 14.
    - Billing reaches `/checkout` by full navigation (`launchUrl(..., webOnlyWindowName: '_self')`), so every other document keeps today's policy.
19. **After checkout.** The hosted checkout returns to `<origin>/billing?checkout=completed`.
    - Billing then says "Payment received. Your plan shows here once the payment provider confirms it." and reloads UC-75 every 3 s, up to 10 times, until `subscribed` is true.
    - A checkout closed without paying returns to `/billing`.
20. **The public page** takes limits and prices from `GET /api/plans`, and keeps names and taglines in `pricingPlans`, keyed by code.
    - A null price, or a failed call, shows the constants' limits with "Price shown at checkout".
    - The constants lose `monthlyUsd` and `yearlyUsd`.

## Review Focus

1. **Forged or replayed webhooks** answer 401 and record nothing. The cases are:
   - a wrong secret, or a tampered body;
   - a timestamp 6 minutes old, or 6 minutes ahead;
   - no header, or no `h1`.

   A rotated secret's second `h1` is accepted. Pinned in Tasks 4 and 9.
2. **One customer's checkout must not change another's account, nor stack subscriptions.** Pinned in Task 9 (`GivenAnAccountWithASubscription_WhenAnotherSubscriptionsEventArrives_ThenItIsNotApplied`).
3. **Out-of-order and duplicate events.**
   - An older `PastDue` after an applied `Active` leaves the account `Active`.
   - The same event twice is applied once and answered 200 both times.
   - Concurrent events for one account are serialised.

   Pinned in Task 9.
4. **Provider down or billing off.**
   - `GET /api/plans` answers limits.
   - The commands answer 503 and change nothing.
   - No test reaches the network.

   Pinned in Tasks 5, 6 and 4.
5. **A person paying for a subscription can't be deleted out from under it.** Pinned in Task 10.
6. **Money comes from configuration, never from the caller.** UC-76 and UC-77 take a plan code and a cycle. Any other body field is ignored, and an unknown code or cycle answers 400. Pinned in Task 6.
7. **Paddle stays in its module.** Pinned by `BillingProviderIsolationTests` (Task 2) and its UI counterpart (Task 14). Every later task must keep them green.

---

## heimdall-api

### Task 1: Requirements and data-protection documents

**Files:**
- Modify `docs/requirements/Use Case Specification Document.md`:
  - Write UC-76 Start a Checkout, UC-77 Change Plan, UC-78 Open the Billing Portal and UC-79 Receive a Payment Provider Event, in the existing format (table, diagram, main flow, alternative flows). Each refusal in Global Constraints' copy table is an alternative flow.
  - Write the use cases against "the payment provider", with Paddle named as the current one.
  - Amend UC-75, which gains `billingCycle`, `currentPeriodEndsAt`, `graceEndsAt` and `subscribed`.
  - Amend UC-06, UC-25, UC-47 and UC-68 for `PaymentOverdue` to an owner.
  - Amend UC-09, UC-10 and UC-42 and the anonymisation pass for ruling 14.
  - Update §1.1's range, the overview diagram and §3's traceability.
- Modify `docs/requirements/System Requirements Document.md`:
  - FR-BI-13, plans and prices;
  - FR-BI-14, checkout; FR-BI-15, plan change; FR-BI-16, portal;
  - FR-BI-17, provider events: authentication by the provider, `BillingEvent`, ordering, transitions and audit;
  - FR-BI-18, deletion with a live subscription;
  - FR-BI-19, the provider port: what a provider must implement (ruling 2 and the Architecture's "Changing provider later");
  - the data model, the endpoint table and the authorization matrix.
- Modify `docs/requirements/Operations & Infrastructure Document.md`:
  - the variables (rulings 2, 3 and 4);
  - Paddle as the current integration;
  - the owner's Paddle setup, as commands where commands exist;
  - a "Changing the payment provider" section.
- Modify `docs/requirements/Threat Model Document.md`:
  - webhook forgery and replay;
  - client-side checkout tampering (rulings 9 and 10);
  - leaking the API key or webhook secret;
  - price tampering.
- Modify the data-protection documents:
  - `Privacy Notice.md` goes to version 1.6: the payment provider (currently Paddle, the merchant of record) as an independent controller of payment data; Heimdall keeps the provider's customer and subscription ids and billing events.
  - `Data Retention Schedule Document.md`: billing events, 365 days.
  - `Data Protection Document.md`.
  - `Data Protection Impact Assessment.md`.
  - `Data Processing Agreement.md`: the provider is not a sub-processor of tenants' end-user data.

- [ ] **Step 1:** Write the documents, matching this plan word for word where the copy is fixed.
- [ ] **Step 2:** Run `git diff --check`. Expected: no output.
- [ ] **Step 3:** Commit: `docs: specify paying through a provider (stage 2b)`.

### Task 2: The billing port, settings and isolation

**Files:**
- Create in `src/Application/ArturRios.Heimdall.Shared/Billing/`:
  - `IBillingProvider.cs`;
  - `BillingResult.cs`;
  - `CheckoutRequest.cs`;
  - `PlanPrice.cs`;
  - `BillingProviderEvent.cs`;
  - `WebhookReading.cs`;
  - `BillingOptions.cs`;
  - `NullBillingProvider.cs`.
- Create `src/Domain/ArturRios.Heimdall.Domain/Enums/BillingCycles.cs` and `SubscriptionStates.cs`.
- Create the project `src/Infrastructure/ArturRios.Heimdall.Billing.Paddle/ArturRios.Heimdall.Billing.Paddle.csproj`, referencing Shared and Domain. Add it to `src/ArturRios.Heimdall.sln` under Infrastructure, and reference it from WebApi only. In it:
  - `PaddleOptions.cs`;
  - `PaddleBillingRegistration.cs`, with `static IServiceCollection AddPaddleBilling(this IServiceCollection services, Func<string, string?> read)`. In this task it registers `PaddleOptions` only; Task 4 adds the provider.
- Create `src/Presentation/ArturRios.Heimdall.WebApi/Registration/BillingRegistrationExtensions.cs`, with `AddBilling(IConfiguration configuration)`, called where `AddEmailSenders` is:
  1. read `BillingOptions.From(key => configuration[key])`;
  2. with `Provider == "paddle"`, call `AddPaddleBilling`;
  3. with billing off, register `NullBillingProvider`.

  Read from `IConfiguration`, so a test host's `WebApiHostOptions.Configuration` reaches it.
- Modify:
  - `docker-compose.yml`: the seven variables, as `VAR: ${VAR:-}`;
  - `Environments/.env`;
  - `docker/{local,development,homologation,production}.env.example`.
- Test, in `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/`:
  - `BillingOptionsTests.cs`;
  - `Billing/Paddle/PaddleOptionsTests.cs`;
  - `BillingProviderIsolationTests.cs`;
  - `DeploymentVariablesTests.cs`, which gains `BillingVariables`;
  - `Support/FakeBillingProvider.cs`, which records calls, has settable results per method, defaults to `Ok` with `https://checkout.test/checkout?_ptxn=txn_test` and `https://portal.test/session`, and gives `ReadWebhook` a settable result;
  - `Support/BillingTestSettings.cs`, whose `Enabled` sets only `HEIMDALL_BILLING_PROVIDER=fake`. `BillingOptions` accepts `fake` only when `ASPNETCORE_ENVIRONMENT` is `local` or `Testing`, and `AddBilling` then registers nothing, leaving the test's `ConfigureServices` to add the fake.

**Interfaces:**
- Produces, in `ArturRios.Heimdall.Shared.Billing`:
  - `enum BillingOutcomes { Ok, Rejected, Unavailable }`.
  - `sealed record BillingResult<T>(BillingOutcomes Outcome, T? Value, string? ErrorCode)`, with static `Ok(T)`, `Rejected(string?)` and `Unavailable()`.
  - `sealed record CheckoutRequest(string PlanCode, BillingCycles Cycle, Guid AccountId, string? CustomerId)`.
  - `sealed record PlanPrice(string PlanCode, BillingCycles Cycle, long Amount, string CurrencyCode)`, with the amount in minor units.
  - `sealed record ProviderSubscription(string Id, string? CustomerId, SubscriptionStates State, string? PlanCode, BillingCycles? Cycle, DateTime? PeriodEndsAt, Guid? AccountId)`. `PlanCode` is null when the provider doesn't recognise the price.
  - `sealed record BillingProviderEvent(string EventId, string EventType, DateTime OccurredAt, ProviderSubscription? Subscription)`.
  - `abstract record WebhookReading`, with `Invalid`, `Unreadable` and `Event(BillingProviderEvent Value)`.
  - `interface IBillingProvider`:
    - `string Name { get; }`;
    - `Task<BillingResult<Uri>> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct)`;
    - `Task<BillingResult<bool>> ChangePlanAsync(string subscriptionId, string planCode, BillingCycles cycle, CancellationToken ct)`;
    - `Task<BillingResult<Uri>> CreatePortalSessionAsync(string customerId, string? subscriptionId, CancellationToken ct)`;
    - `Task<BillingResult<IReadOnlyList<PlanPrice>>> GetPricesAsync(CancellationToken ct)`;
    - `WebhookReading ReadWebhook(IReadOnlyDictionary<string, string> headers, string body, DateTimeOffset now)`, where headers are keyed case-insensitively.
  - `BillingOptions`:
    - `string? Provider` (null = off), `bool Enabled`, `TimeSpan GracePeriod`;
    - `static BillingOptions From(Func<string, string?> read, string environmentName)`;
    - the constants `ProviderVariable = "HEIMDALL_BILLING_PROVIDER"` and `GraceDaysVariable = "HEIMDALL_BILLING_GRACE_DAYS"`.
  - `NullBillingProvider`: `Name = "none"`. Every call answers `Unavailable`, and `ReadWebhook` answers `Invalid`.
- Produces, in the Paddle project:
  - `PaddleOptions`:
    - `PaddleEnvironments Environment` (`Sandbox`, `Production`), `ApiKey`, `WebhookSecret`, `CheckoutUrl`;
    - `IReadOnlyDictionary<string, (string Monthly, string Yearly)> PriceIds`;
    - `string PriceIdFor(string planCode, BillingCycles cycle)`;
    - `(string PlanCode, BillingCycles Cycle)? PlanFor(string priceId)`;
    - `static PaddleOptions From(Func<string, string?> read)`, which throws, naming the variables, for rulings 2 to 4.

- [ ] **Step 1: Write the failing tests:**
  - in `BillingOptionsTests`:
    - `GivenNoProvider_WhenRead_ThenBillingIsOff`;
    - `GivenAnUnknownProvider_WhenRead_ThenItThrows`;
    - `GivenFakeOutsideTests_WhenRead_ThenItThrows`;
    - `GivenNoGraceDays_WhenRead_ThenFourteenDays`;
    - `GivenGraceDaysOfZeroOrText_WhenRead_ThenItThrows`.
  - in `PaddleOptionsTests`, using the owner's sandbox ids:
    - starter `pri_01m93kr2f9hezakmfxhg8d805s` / `pri_01m93kr2pqdtxcs64knwfqqjgb`;
    - growth `pri_01m93kr35fyn7ernhgrqr2fm5n` / `pri_01m93kr3c64ffsbq77j3h2vcyq`;
    - scale `pri_01m93kr3tq0z39y4nabk80b7dv` / `pri_01m93kr41az3cchezhrbberwwq`.

    The tests:
    - `GivenEverySetting_WhenRead_ThenTheyAreParsed`, asserting `PriceIdFor("growth", Yearly)` and `PlanFor("pri_01m93kr3tq0z39y4nabk80b7dv") == ("scale", Monthly)`;
    - `GivenSomeSettingsMissing_WhenRead_ThenItThrowsNamingThem`;
    - `GivenAPlanCodeMissingFromPriceIds_WhenRead_ThenItThrows`;
    - `GivenAnUnknownPlanCode_WhenRead_ThenItThrows`;
    - `GivenALiveKeyInSandbox_WhenRead_ThenItThrows`;
    - `GivenAnHttpCheckoutUrlNotOnLocalhost_WhenRead_ThenItThrows`.
  - in `BillingProviderIsolationTests`:
    - `GivenTheSources_WhenScanned_ThenOnlyThePaddleProjectNamesPaddle`. It scans `src/**/*.cs`, skipping `bin` and `obj`. It allows only the Paddle project, and the `AddPaddleBilling` call and its `using` in `BillingRegistrationExtensions.cs`.
    - `GivenTheProjects_WhenReferencesAreRead_ThenOnlyWebApiReferencesThePaddleProject`;
    - `GivenThePaddleProject_WhenReferencesAreRead_ThenItReferencesOnlySharedAndDomain`.
  - in `DeploymentVariablesTests`: the seven variables are passed through by compose and listed in the template.
- [ ] **Step 2: Run them.** Expected: they fail to compile.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the four classes and `dotnet build src/ArturRios.Heimdall.sln`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: add a billing provider port`.

### Task 3: Schema and the subscription state machine

**Files:**
- Create `src/Domain/ArturRios.Heimdall.Domain/Billing/SubscriptionSnapshot.cs` and `Entities/BillingEvent.cs`.
- Create `src/Infrastructure/ArturRios.Heimdall.Data/EntityMaps/BillingEventDbMap.cs`.
- Modify:
  - `CustomerAccount.cs` and its DbMap;
  - `AppDbContext.cs`;
  - `LegalBasisRecorder.CurrentPrivacyNoticeVersion` to `"1.6"`.
- Create the migration `AddBillingSubscriptions` via `scripts/migrations.py`.
- Test:
  - `tests/Domain/ArturRios.Heimdall.Domain.Tests/CustomerAccountSubscriptionTests.cs` (unit);
  - `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/BillingSchemaTests.cs` (functional).

**Interfaces:**
- Produces:
  - `CustomerAccount` gains:
    - `string? BillingCustomerId` and `string? BillingSubscriptionId` (max 64);
    - `BillingCycles? BillingCycle`;
    - `DateTime? CurrentPeriodEndsAt`, `DateTime? GraceEndsAt`, `DateTime? LastBillingEventAt`.
  - `sealed record SubscriptionSnapshot(string SubscriptionId, string? CustomerId, SubscriptionStates State, long? PlanId, BillingCycles? Cycle, DateTime? PeriodEndsAt)`.
  - `CustomerAccountStatuses CustomerAccount.ApplySubscription(SubscriptionSnapshot s, DateTime now, TimeSpan grace)` mutates the account and returns its previous `Status`. The rules:
    - **`Active`:**
      - `Status = Active`; `PlanId`, `BillingCycle` and `CurrentPeriodEndsAt` from `s`;
      - `BillingSubscriptionId = s.SubscriptionId`; `BillingCustomerId = s.CustomerId ?? BillingCustomerId`;
      - `GraceEndsAt = null`; `IsComplimentary = false`; `ComplimentaryUntil = null`.
    - **`PastDue`:**
      - from `Active` or `PastDue`: `Status = PastDue`, and `GraceEndsAt ??= now + grace`;
      - from `NoPlan`: nothing;
      - the ids are kept or adopted.
    - **`Ended`:**
      - `BillingSubscriptionId = null` and `BillingCycle = null`;
      - an `Active` account whose grant is in force (`IsComplimentary && IsActiveAt(now)`) stays `Active`;
      - any other `Active` account becomes `PastDue` with `GraceEndsAt ??= now + grace`;
      - other statuses are kept.
    - It never touches `LastBillingEventAt`.
  - `BillingEvent`:
    - `long Id`;
    - `string Provider` (max 32), `string ProviderEventId` (max 128), `string EventType` (max 64);
    - `DateTime OccurredAt`, `DateTime ReceivedAt`;
    - `long? CustomerAccountId` (FK `ON DELETE SET NULL`);
    - `bool Applied`.

    It is unique on `(provider, provider_event_id)`.
- Database: `ux_customer_account_billing_subscription_id` is unique where not null.

- [ ] **Step 1: Write the failing unit tests:**
  - `GivenNoPlan_WhenActive_ThenActiveOnThePlanWithTheSubscription`;
  - `GivenAComplimentaryAccount_WhenActive_ThenTheGrantIsCleared`;
  - `GivenActive_WhenPastDue_ThenPastDueWithGraceFromNow`;
  - `GivenPastDueWithGrace_WhenPastDueAgain_ThenTheGraceIsKept`;
  - `GivenPastDue_WhenActive_ThenActiveAndGraceCleared`;
  - `GivenActivePaid_WhenEnded_ThenPastDueAndTheSubscriptionIsForgotten`;
  - `GivenActiveComplimentaryInForce_WhenEnded_ThenStillActive`;
  - `GivenPastDue_WhenEnded_ThenTheRunningGraceIsLeft`;
  - `GivenSuspended_WhenEnded_ThenOnlyTheSubscriptionIsForgotten`;
  - `GivenNoPlan_WhenPastDue_ThenNothingChanges`;
  - `GivenAnyChange_WhenApplied_ThenThePreviousStatusIsReturned`.
- [ ] **Step 2: Write the failing functional tests:**
  - `GivenTwoAccounts_WhenBothTakeTheSameSubscriptionId_ThenTheSecondFails`;
  - `GivenABillingEvent_WhenTheSameProviderAndEventIdAreInsertedAgain_ThenItFails`;
  - `GivenTwoProviders_WhenTheyShareAnEventId_ThenBothAreStored`;
  - `GivenAnAccountWithEvents_WhenTheAccountIsDeleted_ThenItsEventsRemainWithoutIt`.
- [ ] **Step 3: Run them.** Expected: they fail to compile.
- [ ] **Step 4: Implement.**
- [ ] **Step 5: Run** both classes, then `CustomerAccountSchemaTests`, `CustomerAccountMigrationTests`, the tests pinning the notice version (`grep -rl CurrentPrivacyNoticeVersion tests`) and `BillingProviderIsolationTests`. Expected: all pass.
- [ ] **Step 6: Commit:** `feat: add billing subscription schema`.

### Task 4: Paddle's adapter

**Files:**
- Create in `src/Infrastructure/ArturRios.Heimdall.Billing.Paddle/`:
  - `PaddleClient.cs`, a typed `HttpClient` doing the four calls of Global Constraints' table;
  - `PaddleSignature.cs`;
  - `PaddleWebhookReader.cs`, which parses a body into a `BillingProviderEvent` using the status mapping and `PaddleOptions.PlanFor`;
  - `PaddleBillingProvider.cs : IBillingProvider` (`Name = "paddle"`), which maps plan codes and cycles to price ids and back.
  - `PaddleBillingRegistration.AddPaddleBilling` now also registers `AddHttpClient<PaddleClient>` (15 s timeout, base address by environment) and `IBillingProvider` → `PaddleBillingProvider`.
- Test, in `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/Billing/Paddle/`:
  - `PaddleClientTests.cs`;
  - `PaddleSignatureTests.cs`;
  - `PaddleWebhookReaderTests.cs`;
  - `PaddleBillingProviderTests.cs` (all unit);
  - `PaddleRegistrationTests.cs` (functional, starting a host with the Paddle variables set through `WebApiHostOptions.Configuration`, and making no call);
  - `Support/PaddleEvents.cs` in that folder, which builds and signs subscription event bodies.

**Interfaces:**
- Produces:
  - `static bool PaddleSignature.IsValid(string? header, string body, string secret, DateTimeOffset now)`;
  - `PaddleBillingProvider`, consumed only through `IBillingProvider`.

- [ ] **Step 1: Write the failing tests:**
  - `PaddleClientTests`:
    - for each of the four calls, `Given<Call>_WhenSent_ThenItCallsPaddleWithTheBodyAndKey`;
    - `GivenATransactionResponse_WhenCheckingOut_ThenTheCheckoutUrlIsReturned`;
    - `GivenAPricesResponse_WhenRead_ThenAmountsAreParsedFromStrings`;
    - `GivenA4xxWithACode_WhenCalled_ThenRejectedWithTheCode`;
    - `GivenA5xx_WhenCalled_ThenUnavailable`;
    - `GivenATimeout_WhenCalled_ThenUnavailable`;
    - `GivenAFailure_WhenLogged_ThenNeitherTheKeyNorTheBodyIsLogged`.
  - `PaddleSignatureTests`:
    - `GivenAValidSignature_WhenChecked_ThenValid`;
    - `GivenATamperedBody_WhenChecked_ThenInvalid`;
    - `GivenAWrongSecret_WhenChecked_ThenInvalid`;
    - `GivenATimestampSixMinutesOld_WhenChecked_ThenInvalid`;
    - `GivenATimestampSixMinutesAhead_WhenChecked_ThenInvalid`;
    - `GivenTwoH1sOneValid_WhenChecked_ThenValid`;
    - `GivenNoHeaderOrNoH1_WhenChecked_ThenInvalid`.
  - `PaddleWebhookReaderTests`:
    - `GivenASubscriptionUpdatedActive_WhenRead_ThenAnActiveSubscriptionWithPlanCycleAndPeriod`;
    - `GivenPastDue_WhenRead_ThenPastDue`;
    - `GivenCanceledOrPaused_WhenRead_ThenEnded`;
    - `GivenTrialing_WhenRead_ThenActive`;
    - `GivenAnUnknownPriceId_WhenRead_ThenPlanCodeIsNull`;
    - `GivenCustomData_WhenRead_ThenTheAccountIdIsRead`;
    - `GivenATransactionEvent_WhenRead_ThenAnEventWithoutSubscription`;
    - `GivenMalformedJson_WhenRead_ThenUnreadable`;
    - `GivenABadSignature_WhenRead_ThenInvalid`.
  - `PaddleBillingProviderTests`:
    - `GivenGrowthYearly_WhenCheckingOut_ThenGrowthsYearlyPriceIsSent`;
    - `GivenPrices_WhenRead_ThenTheyAreAnsweredByPlanCodeAndCycle`.
  - `PaddleRegistrationTests`:
    - `GivenPaddleSettings_WhenTheHostStarts_ThenThePaddleProviderIsRegistered`;
    - `GivenNoProvider_WhenTheHostStarts_ThenTheNullProviderIsRegistered`.
- [ ] **Step 2: Run them.** Expected: they fail to compile.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the five classes and `BillingProviderIsolationTests`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: implement billing through paddle`.

### Task 5: Plans and their prices (`GET /api/plans`, FR-BI-13)

**Files:**
- Create:
  - `src/Application/ArturRios.Heimdall.Shared/Billing/IPlanPrices.cs`;
  - `src/Presentation/ArturRios.Heimdall.WebApi/Billing/CachedPlanPrices.cs` (singleton; it calls `IBillingProvider.GetPricesAsync`);
  - `ListPlansQuery`, its handler and `PlanOutput`, `PriceOutput`;
  - `Controllers/PlanController.cs`.
- Test: `PlanControllerTests.cs` (functional, `FakeBillingProvider`) and `CachedPlanPricesTests.cs` (unit, `FakeTimeProvider`).

**Interfaces:**
- Produces:
  - `IPlanPrices.GetAsync(CancellationToken ct) : Task<IReadOnlyList<PlanPrice>>`, empty when off or never answered.
  - `PlanOutput { string Code; string Name; int MaxScopes; int MaxUsers; PriceOutput? MonthlyPrice; PriceOutput? YearlyPrice }` and `PriceOutput { long Amount; string CurrencyCode }`.
  - `GET /api/plans`: anonymous, public plans ordered by `MaxScopes`, answered as `DataOutput<IReadOnlyList<PlanOutput>>`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenBillingOff_WhenListed_ThenThreePlansWithLimitsAndNoPrices`;
  - `GivenProviderPrices_WhenListed_ThenEachPlanHasItsMonthlyAndYearlyPrice`, with 900/9000, 2900/29000 and 7900/79000 USD;
  - `GivenTheProviderUnavailable_WhenListed_ThenLimitsWithNullPrices`;
  - in `CachedPlanPricesTests`:
    - `GivenACachedRead_WhenAskedWithinAnHour_ThenTheProviderIsNotCalledAgain`;
    - `GivenAnHourPassed_WhenAsked_ThenTheProviderIsCalledAgain`;
    - `GivenAFailureAfterASuccess_WhenAsked_ThenTheLastGoodPricesAreServed`;
    - `GivenAFailure_WhenAskedWithinAMinute_ThenTheProviderIsNotCalledAgain`;
    - `GivenConcurrentReads_WhenTheCacheIsEmpty_ThenTheProviderIsCalledOnce`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** both classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: list plans with the provider's prices`.

### Task 6: Start a checkout (UC-76, FR-BI-14)

**Files:**
- Create:
  - `StartCheckoutCommand` (`IActorScoped`, `string Plan`, `string Cycle`), its validator and its handler;
  - `CheckoutCommandOutput { Guid Id; string CheckoutUrl }`, whose audit target is the account.
- Create `BillingMessages.cs` and `BillingMessageMap.cs`, and extend `CustomerAccountMessages` and its map.
- Modify `CustomerAccountController`: `POST api/customer-account/checkout`, `[RoleRequirement((int)Roles.ScopeAdmin)]`, answering 200.
- Test: `CustomerAccountCheckoutTests.cs`.

**Interfaces:**
- Consumes: `IBillingProvider.CreateCheckoutAsync`, `BillingOptions.Enabled`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenANoPlanAccount_WhenCheckingOutGrowthYearly_ThenTheProviderIsAskedForGrowthYearlyForThisAccount`;
  - `GivenAKnownBillingCustomer_WhenCheckingOut_ThenTheCustomerIdIsSent`;
  - `GivenAPastDueAccountWithoutSubscription_WhenCheckingOut_ThenAllowed`;
  - `GivenAComplimentaryAccountWithAnEndDate_WhenCheckingOut_ThenAllowed`;
  - `GivenAComplimentaryAccountWithNoEnd_WhenCheckingOut_Then409NothingToPay`;
  - `GivenALiveSubscription_WhenCheckingOut_Then409SubscriptionExists`;
  - `GivenAScopeAdminWithoutAnAccount_WhenCheckingOut_Then404NoCustomerAccount`;
  - `GivenAnUnknownPlanOrCycle_WhenCheckingOut_Then400` (theory: `PlanUnknown`, `CycleUnknown`);
  - `GivenExtraBodyFields_WhenCheckingOut_ThenTheyAreIgnored`;
  - `GivenBillingOff_WhenCheckingOut_Then503AndTheProviderIsNotCalled`;
  - `GivenTheProviderUnavailableOrRejecting_WhenCheckingOut_Then503AndTheAccountIsUnchanged`;
  - `GivenAUser_WhenCheckingOut_Then403`;
  - `GivenACheckout_WhenAudited_ThenTheEntryTargetsTheAccount`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.** A `Rejected` checkout is logged at Error: it means the configuration is wrong, not the customer's input.
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: start a checkout (uc-76)`.

### Task 7: Change plan (UC-77, FR-BI-15)

**Files:**
- Create: `ChangePlanCommand` (`IActorScoped`, `Plan`, `Cycle`), its validator and handler; the output reuses `CustomerAccountCommandOutput`.
- Modify `CustomerAccountController`: `PUT api/customer-account/plan` answers 202 `PlanChangeRequested`.
- Test: `CustomerAccountChangePlanTests.cs`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenASubscriptionOnStarterMonthly_WhenChangingToScaleMonthly_Then202AndTheProviderIsAskedForScaleMonthly`;
  - `GivenAChange_WhenAnswered_ThenTheAccountsPlanIsUnchangedUntilTheEvent`;
  - `GivenTheSamePlanAndCycle_WhenChanging_Then409PlanUnchanged`;
  - `GivenMonthly_WhenChangingToTheSamePlanYearly_Then202`;
  - `GivenNoSubscription_WhenChanging_Then409NoSubscription`;
  - `GivenTheProviderRejects_WhenChanging_Then409PlanChangeRefused`;
  - `GivenTheProviderUnavailable_WhenChanging_Then503`;
  - `GivenBillingOff_WhenChanging_Then503`;
  - `GivenASmallerPlanWhileOverItsLimits_WhenChanging_Then202`.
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
  - `GivenABillingCustomerWithASubscription_WhenOpeningThePortal_ThenTheUrlIsAnsweredAndTheSubscriptionSent`;
  - `GivenABillingCustomerWithoutSubscription_WhenOpeningThePortal_ThenNoSubscriptionIsSent`;
  - `GivenNoBillingCustomer_WhenOpeningThePortal_Then409NoBillingCustomer`;
  - `GivenTheProviderUnavailable_WhenOpeningThePortal_Then503`;
  - `GivenBillingOff_WhenOpeningThePortal_Then503`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: open the billing portal (uc-78)`.

### Task 9: Receive the provider's events (UC-79, FR-BI-17)

**Files:**
- Create `src/Application/ArturRios.Heimdall.Command/Billing/IBillingEventLedger.cs`.
- Create `src/Infrastructure/ArturRios.Heimdall.Data/Persistence/BillingEventLedger.cs`, following `ApplicationCredentialSlots`: execution strategy, transaction, `SELECT … FOR UPDATE` on the account row.
- Create:
  - `ReceiveBillingEventCommand { string Provider; IReadOnlyDictionary<string, string> Headers; string Body }`;
  - its handler;
  - `ReceiveBillingEventCommandOutput`, which implements `IAuditTarget` and `IAuditedSideEffects` (ruling 13);
  - `Command/Auditing/CustomerAccountAuditActions.cs`, with `static string StatusChanged(CustomerAccountStatuses from, CustomerAccountStatuses to)`.
- Create `Controllers/BillingWebhookController.cs`:
  - `POST api/billing/{provider}/webhook`, `[AllowAnonymous]`, `[RequestSizeLimit(65_536)]`, not rate-limited;
  - it reads `Request.Body` as text and copies the request headers.
- Test: `BillingWebhookTests.cs`, functional, using `FakeBillingProvider.ReadWebhook` to hand the handler neutral events.
  - Add one end-to-end class, `Billing/Paddle/PaddleWebhookEndToEndTests.cs`. It hosts the API with the Paddle provider (settings via `Configuration`; no outbound call happens on this path) and posts real signed Paddle bodies from `PaddleEvents`.

**Interfaces:**
- Produces:
  - `enum LedgerOutcomes { Duplicate, UnknownAccount, NotApplied, Applied }`.
  - `sealed record LedgerResult(LedgerOutcomes Outcome, Guid? AccountId, CustomerAccountStatuses? From, CustomerAccountStatuses? To)`.
  - `IBillingEventLedger.RecordAsync(string provider, BillingProviderEvent providerEvent, Func<CustomerAccount, bool> apply, CancellationToken ct) : Task<LedgerResult>`. In one transaction it:
    1. resolves the account (ruling 10) and locks it;
    2. inserts the event with `ON CONFLICT (provider, provider_event_id) DO NOTHING`, answering `Duplicate` if nothing was inserted;
    3. answers `UnknownAccount` when there is no account;
    4. answers `NotApplied` when `OccurredAt < LastBillingEventAt`, or when `apply` returns false;
    5. otherwise sets `Applied` and `LastBillingEventAt`, and saves.
- The handler:
  1. With billing off: 503.
  2. With a `provider` other than `IBillingProvider.Name`: 404 `UnknownProvider`.
  3. It calls `ReadWebhook(headers, body, timeProvider.GetUtcNow())`:
     - `Invalid` → 401 `InvalidSignature`, with nothing recorded;
     - `Unreadable` → 400 `EventUnreadable`.
  4. `apply` returns false, logging at Warning, for an event with no subscription, a null `PlanCode`, or a foreign subscription (ruling 9). Otherwise it calls `ApplySubscription` with `Plan.SeededIds[PlanCode]`.
  5. Then 200 `EventReceived`.

- [ ] **Step 1: Write the failing tests** in `BillingWebhookTests`:
  - `GivenANoPlanAccount_WhenAnActiveSubscriptionArrives_ThenActiveOnThePlanWithItsCycleAndPeriod`;
  - `GivenActive_WhenPastDueArrives_ThenPastDueWithGraceFourteenDaysFromNow`, with `FakeTimeProvider`;
  - `GivenActivePaid_WhenEndedArrives_ThenPastDueAndTheSubscriptionIsForgotten`;
  - `GivenTheSameEventTwice_WhenReceived_ThenAppliedOnceAndBothAnswered200`;
  - `GivenAnAppliedActiveEvent_WhenAnOlderPastDueArrives_ThenRecordedButNotApplied`;
  - `GivenAnAccountWithASubscription_WhenAnotherSubscriptionsEventArrives_ThenItIsNotApplied`;
  - `GivenAnUnknownPlan_WhenAnActiveSubscriptionArrives_ThenRecordedButNotApplied`;
  - `GivenNoAccountId_WhenAnEventForAKnownSubscriptionArrives_ThenTheAccountIsFoundBySubscription`;
  - `GivenAnUnknownAccount_WhenAnEventArrives_ThenRecordedWithoutAccountAnd200`;
  - `GivenAnInvalidReading_WhenReceived_Then401AndNothingIsRecorded`;
  - `GivenAnUnreadableReading_WhenReceived_Then400`;
  - `GivenAnotherProviderInTheRoute_WhenReceived_Then404`;
  - `GivenBillingOff_WhenReceived_Then503`;
  - `GivenATransition_WhenAudited_ThenAStatusChangedEntryNamesBothStatuses`;
  - `GivenTwoEventsForOneAccountAtOnce_WhenReceived_ThenBothAreRecordedAndTheNewerWins`, with `PauseBeforeCommit`.

  In `PaddleWebhookEndToEndTests`:
  - `GivenASignedPaddleActivation_WhenPosted_ThenTheAccountIsActive`;
  - `GivenATamperedPaddleBody_WhenPosted_Then401`.
- [ ] **Step 2: Run them.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** both classes and `BillingProviderIsolationTests`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: receive billing provider events (uc-79)`.

### Task 10: What `PastDue` and a subscription change elsewhere

**Files:**
- Modify the limits:
  - `CustomerLimits`: `LimitRefusal.PaymentOverdue` when `Status` is `PastDue`;
  - `OwnerMessage` maps it to `PaymentOverdue`;
  - the map gives it 403.
- Modify UC-75 and UC-81: `CustomerAccountOutput`, its view and its projections gain:
  - `string? BillingCycle`;
  - `DateTime? CurrentPeriodEndsAt`;
  - `DateTime? GraceEndsAt`;
  - `bool Subscribed`.
- Modify deletion:
  - `CustomerScopeCascade` (or `DeletionImpactReader`, whichever the handlers consult first) refuses with `SubscriptionBlocksDeletion` while the person's account has a `BillingSubscriptionId`;
  - add it to the maps of `DeletePersonCommandHandler`, `HardDeletePersonCommandHandler` and `RequestErasureCommandHandler`;
  - `AnonymiseExpiredDeletionsCommandHandler` skips such a person and logs at Warning;
  - the deletion-impact output gains `bool SubscriptionBlocks`.
- Test, extending the existing classes:
  - `CustomerLimitsTests`;
  - the UC-06 owner-limit tests (`grep -rl UserLimitReached tests`);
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
  - `DataRetentionOptions` (`BillingEventRetention = 365 days`);
  - `PurgeExpiredTokensCommandHandler` and its output;
  - `TokenRetentionService`'s description and summary.
- Test: the retention tests covering `PurgeExpiredTokensCommand` (`grep -rl PurgeExpiredTokens tests`).

- [ ] **Step 1: Write the failing tests:**
  - `GivenABillingEventOlderThanAYear_WhenPurged_ThenItIsDeleted`;
  - `GivenARecentBillingEvent_WhenPurged_ThenItStays`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: purge billing events after a year`.

### Task 12: Contract, changelog and pull request

- [ ] **Step 1:** Run `python3 scripts/openapi.py`, then `--check`. Expected: up to date.
- [ ] **Step 2:** Add CHANGELOG `[Unreleased]`:
  - Added: UC-76 to UC-79, `GET /api/plans`, the billing provider port, Paddle as its first provider, and the variables.
  - Changed: UC-75's fields, `PaymentOverdue`, deletion refused with a live subscription, privacy notice 1.6.
  - `### Upgrading`:
    - release with heimdall-ui, API first;
    - leave `HEIMDALL_BILLING_PROVIDER` empty to keep billing off;
    - the owner's Paddle steps.
- [ ] **Step 3:** Run, in order:
  1. `dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --exclude-diagnostics CS8618`;
  2. the unit tests;
  3. every functional class this plan touched, one at a time;
  4. CI's three shards under Release, one at a time.

  Expected: all pass, and coverage stays above 90%.
- [ ] **Step 4:** Run the final whole-branch review, then push and open the pull request into `develop`, with the owner's steps as commands. It ends with the Claude Code line.

## yggdrasil

### Task 13: Pass heimdall-ui's billing build arguments

**Files:** `stacks/heimdall-ui.yml` gains three entries under `ui.build.args`:
- `HEIMDALL_BILLING_PROVIDER: ${HEIMDALL_BILLING_PROVIDER:-}`;
- `HEIMDALL_PADDLE_CLIENT_TOKEN: ${HEIMDALL_PADDLE_CLIENT_TOKEN:-}`;
- `HEIMDALL_PADDLE_ENVIRONMENT: ${HEIMDALL_PADDLE_ENVIRONMENT:-}`.

Add a CHANGELOG entry, and docs/variables.md lines where heimdall-ui's arguments are listed.

- [ ] **Step 1:** Make the change and run the stack tests that read `stacks/*.yml` (`grep -l heimdall-ui scripts/test_*.py`), with the venv `PATH`. Expected: they pass.
- [ ] **Step 2:** Commit `feat: pass heimdall-ui's billing build args`, push `feature/heimdall-ui-billing-build-args`, and open its pull request into `develop`.
  - The owner merges and releases yggdrasil before heimdall-ui's 2b reaches homologation.
  - Until then the arguments are empty, and `/checkout` says checkout isn't set up.

## heimdall-ui

### Task 14: Client, repositories, configuration and isolation

**Files:**
- Modify the client: `api/heimdall.json`, from heimdall-api's branch, regenerated with `dart run tool/generate_api_client.dart`.
- Modify the account repository:
  - `customer_account.dart`: `billingCycle`, `currentPeriodEndsAt`, `graceEndsAt`, `subscribed`;
  - `customer_account_repository(.dart|_impl.dart)`: `checkout(String plan, String cycle) → Result<Uri>`, `changePlan(String plan, String cycle) → Result<void>`, `portal() → Result<Uri>`.
- Create the plans feature:
  - `lib/features/plans/domain/plan.dart`: `Plan`, with `code`, `name`, `maxScopes`, `maxUsers`, `monthly` and `yearly` as `Price?`, where `Price` has `amount` (minor units) and `currencyCode`;
  - `plan_repository.dart` + `_impl.dart`, plus the provider.
- Modify configuration:
  - `lib/core/config/app_config.dart`: `billingProvider` (null or `paddle`), plus `paddleClientToken` and `paddleEnvironment`. Only `lib/features/checkout/paddle/` reads the last two; ruling 17 exempts this file's two fields.
  - `Dockerfile`: the three `ARG`s and `--dart-define`s.
  - `docker/nginx.conf`: `location = /checkout` (ruling 18), adding Paddle's sources to the existing policy:
    - `script-src https://cdn.paddle.com`;
    - `style-src https://cdn.paddle.com`;
    - `frame-src https://buy.paddle.com https://sandbox-buy.paddle.com`;
    - `connect-src https://*.paddle.com`;
    - `img-src https://*.paddle.com`.

    Check the list against Paddle's Content-Security-Policy page, and fix it in homologation if the console reports a blocked source.
- Test:
  - the repositories' tests;
  - `app_config_test.dart`;
  - `test/architecture/billing_provider_isolation_test.dart`, which fails if a `.dart` file under `lib/` contains `paddle` (case-insensitive), outside `lib/features/checkout/paddle/`, the checkout provider selection in `lib/features/checkout/checkout_providers.dart`, and `app_config.dart`'s two Paddle fields.

- [ ] **Step 1: Write the failing tests:**
  - each repository method maps the client's answer, a 409 and a 503 to `Result`;
  - `Plan` parses null prices;
  - `AppConfig` reads empty values as null;
  - the isolation test.
- [ ] **Step 2: Run them.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `ci/api-client-drift.sh`, `flutter analyze` and the tests. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: add billing calls and provider settings`.

### Task 15: The checkout page (UI-49)

**Files:**
- Create `lib/features/checkout/domain/hosted_checkout.dart`, an interface: `Future<void> open({required Uri successUrl, required void Function() onClosed})` and `bool get configured`.
- Create `lib/features/checkout/paddle/`:
  - `paddle_hosted_checkout.dart`, a conditional import as in `platform_file_saver`;
  - `paddle_hosted_checkout_web.dart`. With `package:web` and `dart:js_interop` it:
    1. injects `https://cdn.paddle.com/paddle/v2/paddle.js` once and awaits its load;
    2. calls `Paddle.Environment.set('sandbox')` when the configured environment is `sandbox`;
    3. calls `Paddle.Initialize({token, checkout: {settings: {successUrl}}, eventCallback})`. Paddle.js opens the checkout for the URL's `_ptxn` itself;
    4. calls `onClosed` on `checkout.closed`.
  - `paddle_hosted_checkout_stub.dart`.
- Create `lib/features/checkout/checkout_providers.dart`: `hostedCheckoutProvider` answers the Paddle implementation when `billingProvider == 'paddle'`, otherwise an unconfigured one.
- Create `lib/features/checkout/presentation/checkout_screen.dart`.
- Modify `lib/app/router.dart`: the `checkoutRoute = '/checkout'` constant, in the public routes, and the route itself.
- Test: `test/features/checkout/checkout_screen_test.dart`, with a fake `HostedCheckout`.

**Behaviour:**
- **Opening:** "Opening the secure checkout…", then `open` with `successUrl = <origin>/billing?checkout=completed`. `onClosed` goes to `/billing`.
- **Not set up:** an unconfigured `HostedCheckout` says "Checkout isn't set up here." with a link to Billing.
- **Not the web:** "Checkout opens in your browser."

- [ ] **Step 1: Write the failing widget tests:**
  - `givenAConfiguredCheckout_whenShown_thenItIsOpenedWithTheSuccessUrl`;
  - `givenAnUnconfiguredCheckout_whenShown_thenItSaysCheckoutIsNotSetUp`;
  - `givenTheCheckoutCloses_whenClosed_thenBillingIsShown`;
  - `givenSignedOut_whenCheckoutIsOpened_thenTheRouteIsPublic`;
  - `givenPaddleSelected_whenTheProviderIsRead_thenThePaddleCheckoutIsAnswered`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the tests, `flutter analyze`, `ci/build-web.sh` and the isolation test. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: open the hosted checkout (ui-49)`.

### Task 16: Billing's actions (UI-48)

**Files:**
- Modify:
  - `billing_controller.dart`: loads the account and the plans; `subscribe(plan, cycle)`, `changePlan(plan, cycle)`, `managePayment()`, and the post-checkout polling (ruling 19);
  - `billing_screen.dart`;
  - `lib/app/router.dart`, to pass `?checkout=completed` through.
- Create `presentation/plan_picker.dart`: plan cards with a Monthly/Yearly switch; prices from minor units, and a null price shows "Price shown at checkout".
- Test: `billing_screen_test.dart` and `billing_controller_test.dart`.

**Behaviour:**
- **No subscription,** and not complimentary with no end: the picker with **Subscribe**.
  - On web it calls `launchUrl(url, webOnlyWindowName: '_self')`.
  - Elsewhere it calls `launchUrl(url, mode: LaunchMode.externalApplication)`.
- **Complimentary with no end:** "Your free plan has no end date." and no picker.
- **Subscribed:**
  - plan and cycle, and "Renews on <currentPeriodEndsAt>";
  - **Change plan**, with the current plan marked and the confirmation "You're charged or credited the difference now." On 202 it shows the API's message and reloads;
  - **Manage payment** opens the portal in a new tab on web, or externally elsewhere.
- **`PastDue`:** "Payment overdue", with "Update your payment by <graceEndsAt>". **Manage payment** comes first when subscribed; otherwise the picker is shown.
- **Errors:** a 409 or 503 shows the API's message.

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
- [ ] **Step 4: Run** the tests, `flutter analyze` and the isolation test. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: subscribe and manage billing (ui-48)`.

### Task 17: The public page reads `GET /api/plans` (UI-45)

**Files:**
- Modify:
  - `lib/features/welcome/domain/plans.dart`: drop `monthlyUsd` and `yearlyUsd`;
  - `welcome_pricing.dart`, merging by code (ruling 20);
  - every other user of the removed fields.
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
  - Use Case Specification: UI-48's actions, UI-49 written against "the payment provider", and UI-45's prices;
  - System Requirements: the build arguments, the `/checkout` policy and the `HostedCheckout` port;
  - Operations: the build arguments, and "Changing the payment provider".
- [ ] **Step 2:** Bundle privacy notice 1.6 the way 1.5 was bundled.
- [ ] **Step 3:** Add CHANGELOG `[Unreleased]`, with `### Upgrading`:
  - requires heimdall-api with stage 2b;
  - requires yggdrasil with the build arguments;
  - set the three arguments, or leave `HEIMDALL_BILLING_PROVIDER` empty.
- [ ] **Step 4:** Run `ci/api-client-drift.sh`, `flutter analyze`, `dart format --set-exit-if-changed lib test`, the full `flutter test` and `ci/build-web.sh`. Expected: all pass.
- [ ] **Step 5:** Run the final whole-branch review, then push and open the pull request into `develop`, ending with the Claude Code line.

## heimdall-docs

### Task 19: The billing flow

**Files:** create `content/en/docs/api/flows/billing.md`, following `customer-accounts.md`:
- the checkout sequence;
- plan change; the portal;
- the webhook: authentication, idempotency, ordering;
- the 2b status table;
- the variables;
- how the provider is pluggable.

Link it from `flows/_index.md` and from `customer-accounts.md`.

- [ ] **Step 1:** Write the page.
- [ ] **Step 2:** Run `hugo --minify`, then `python3 scripts/check_site.py --public public --build-log log`, then `rm -rf public`. Expected: no errors.
- [ ] **Step 3:** Commit `docs: add the billing flow`, push, and open the pull request into `main`, held until the API release.

## The owner's steps for homologation (in the pull request bodies, as commands)

1. **In the Paddle sandbox dashboard:**
   - set the **default payment link** to homologation's `/checkout`;
   - create a **client-side token**;
   - create an **API key** with write access to transactions, subscriptions and customers, and read access to prices;
   - add a **notification destination** for `https://<homologation api host>/api/billing/paddle/webhook`, subscribed to every `subscription.*` event, and copy its secret.
2. **On the Application Server, as `ygg`:**
   - for heimdall-api homologation, run `ygg vars set` with `HEIMDALL_BILLING_PROVIDER=paddle` and the five `HEIMDALL_PADDLE_*` variables, with secrets typed hidden (`KEY=-`);
   - for heimdall-ui homologation, run `ygg vars set` with `HEIMDALL_BILLING_PROVIDER=paddle`, `HEIMDALL_PADDLE_CLIENT_TOKEN` and `HEIMDALL_PADDLE_ENVIRONMENT=sandbox`.
3. **Development:** repeat both with development's hosts and its own notification destination.
