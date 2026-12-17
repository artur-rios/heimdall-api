# Heimdall's billing on Moneta

Status: approved by the owner on 2026-12-17. Scope: `heimdall-api` (code and its
`docs/requirements`, which `heimdall-docs` publishes) and `heimdall-ui`, through to charging in production.

## 1. Intent

The owner wants Heimdall to charge its customers. Paddle, the merchant of record Heimdall was integrated with, never
approved the integration. The [Stripe-first billing design](https://git.techcraftsmen.net/artur-rios/moneta-docs/src/branch/develop/docs/superpowers/specs/2026-12-12-stripe-first-billing-design.md)
(moneta-docs, 2026-12-12, §5.5) decided the replacement:

- Heimdall bills through **Moneta**, the owner's billing engine, which charges cards on the owner's own Stripe
  account;
- Heimdall uses the shared packages: `ArturRios.Billing` (0.3.0), the provider contract, and `ArturRios.Billing.Moneta`
  (0.1.0, released 2026-12-17 after a 24/24 homologation run);
- **Moneta decides everything about payment**: renewals, retries, suspension, cancellation for non-payment, refunds
  and disputes. Heimdall keeps its own domain: what each plan allows, what happens to scopes when a subscription
  ends, grants, and how billing shows to its users.

Heimdall, Mosaic and Fortuna bill through **one Moneta seller**, the owner's, with **one integration per app**
(owner, 2026-12-16). Mosaic's same move is mosaic-docs#162.

## 2. Goals, non-goals, anti-goals

**Goals**

- Heimdall's billing runs on `ArturRios.Billing`'s `IBillingProvider`, with `ArturRios.Billing.Moneta` as the only
  provider (`HEIMDALL_BILLING_PROVIDER=moneta`).
- **Every trace of Paddle leaves Heimdall**: code, tests, settings, build arguments, the security policy, the
  requirements and the published documents, including the legal texts. CHANGELOG history stays.
- Heimdall charges real customers in production by the end of this stage (the owner chose "through to charging").

**Non-goals**

- Migrating anything from Paddle: it never went live, so it holds no customers or subscriptions. The Paddle code is
  already preserved as the source of `ArturRios.Billing.Paddle` (pinned to heimdall-api `fe19831e`).
- Trials, seats, coupons, one-off purchases: Heimdall's plans are flat, one per account, with no trial.
- Pix: Moneta's first release takes cards only.
- Tax or accounting decisions: being the seller has consequences that are the owner's to settle.

**Anti-goals** (failure even if it works)

- Heimdall running payment policy of its own beside Moneta's: a second grace clock, second payment emails, or
  cancelling at the provider for non-payment.
- Keeping Heimdall's own copy of the billing interface, or an adapter between two interfaces.
- Legal texts published without the owner's approval.

## 3. Approaches

1. **Replace in place (chosen).** Heimdall's interface is deleted and `ArturRios.Billing`'s used directly; Paddle is
   deleted; Moneta is registered. Specs first, one heimdall-api PR, one heimdall-ui PR, a paired release.
2. Two steps: move onto `ArturRios.Billing` keeping Paddle working, then swap to Moneta. Rejected: it builds an
   adapter for a provider that never went live, only to delete it a release later.
3. Wrap: keep Heimdall's interface and put the Moneta package behind it. Rejected: it keeps the duplicate interface
   the billing design removes, and every change to the shared contract would be translated twice.

## 4. Account status follows Moneta

Moneta's lifecycle (moneta-docs FR-SB-10 to FR-SB-19, FR-ST-04, FR-EM-07, FR-EM-08): a failed renewal makes the
subscription PastDue; Moneta retries on days 1, 3 and 7 and emails the customer; at 14 days unpaid it suspends it and
emails; at the end of the seller's suspension period (30 days by default, 1 to 90) it cancels it and emails. Paying the
overdue bill makes a PastDue or Suspended subscription Active again. `ArturRios.Billing.Moneta` reports Moneta's
Suspended as the neutral `Unpaid`.

| Moneta (neutral state) | Heimdall account |
| --- | --- |
| Active or Trialing | `Active` on the event's plan and cycle, lapse cleared: a running grace, a suspension and its deletion date. As FR-BI-17's *active* today. |
| PastDue | `PastDue`, cause `paymentFailed`. **No grace period and no grace notices**: Moneta retries and emails. FR-BI-05 and FR-BI-06 refuse growth as today; access stays. |
| Unpaid (Moneta's Suspended) | `Suspended`, `SuspendedAt` now, **no `DeletionDueAt`**, the subscription kept: FR-BI-22's refusals apply. Paying the bill in Moneta brings an *active* event that restores it. |
| Canceled, while the account is `Suspended` | Stays `Suspended`; forgets the subscription; **`DeletionDueAt` = now + `HEIMDALL_BILLING_DELETION_DAYS`** (90 by default); Heimdall's suspension notice, naming the deletion date, is sent. A new checkout restores the account. |
| Canceled, while the account is `Active` or `PastDue` (the customer canceled) | As FR-BI-17's *ended* today: an `Active` account becomes `PastDue` with cause `subscriptionEnded` and Heimdall's grace period (`HEIMDALL_BILLING_GRACE_DAYS`, 14 by default) and its notices; a `PastDue` account's running grace is left alone; for a `PastDue` account whose cause is `paymentFailed` (no grace running) the grace starts now with cause `subscriptionEnded`. |

**A lost dispute** (chargeback) makes Moneta suspend the subscription (moneta-docs FR-RF-12), which the package reports
as `Unpaid`: Heimdall treats it as any other suspension, locked at once (owner, 2026-12-17). There may be no bill to
pay, and a new checkout is refused while Moneta holds the subscription, so the way back is the owner canceling it in
Moneta (or Moneta canceling it at the end of the suspension period), after which the customer may check out again.

A `Suspended` account billed for no scope, live or logically deleted, stays `Suspended` holding the subscription
(changed 2026-12-17: returning it to `NoPlan` let a second checkout charge the customer twice while Moneta still held
the first subscription); once Moneta cancels it, the account returns to `NoPlan` with no deletion countdown.

Other neutral states (Incomplete, IncompleteExpired, TrialEnded, Paused, Unknown) do not come from Moneta; the
builder maps them as today's *ended* or records them unapplied, and says which in the requirements.

Timeline after an unpaid renewal at Moneta's defaults: day 0 PastDue, day 14 Suspended, day 44 canceled, day 134
scopes deleted. The owner accepted that deletion counts **from Moneta's cancellation**, not from suspension.

**The billing pass (FR-BI-20 to FR-BI-24)** keeps: ending free grants (FR-BI-24), the grace period of
`subscriptionEnded` and `grantEnded` with their notices, suspending those at the end of grace (with `DeletionDueAt`
set as today), the suspension-stage notices, and the deletion (FR-BI-23). It **never calls the provider**:
FR-BI-21's cancel-then-write and its state read go, since a subscription reaching suspension through Heimdall's own
grace has already ended at Moneta. `paymentFailed` never gets a Heimdall grace or suspension: Moneta's events drive it.

Event ordering, deduplication per `(Provider, ProviderEventId)`, `LastBillingEventAt`, locking and the "identifiers
another provider gave are none" rule (FR-BI-17) stay. Events Moneta sends that carry no subscription (`checkout.*`,
`bill.paid`, `payment.failed`, `refund.*`, `dispute.*`, `invoice.*`, `customer.deleted`) are recorded and not applied.

**Other apps' events.** Moneta delivers every event to each of the seller's integrations (moneta-docs FR-EV-06), so
Heimdall also receives Mosaic's and Fortuna's. An event whose reference proof does not verify, whose subscription no
account holds and whose price is not in `HEIMDALL_MONETA_PRICE_IDS` is another app's: it is recorded with no account
and logged at Debug, not Warning (Claude's call: otherwise every renewal of another app warns). One whose price is
Heimdall's but whose account is unknown keeps today's Warning. The Moneta customer, and so the customer area, is one
per email across the seller's apps (FR-CU-01): a Heimdall customer who also pays for Mosaic sees both there. The
requirements and the legal texts say so.

## 5. Checkout, plan change, customer area, prices

**Prices, `GET /api/plans` (FR-BI-13).** Each plan answers `monthlyPrices` and `yearlyPrices`: lists of
`{ amount, currencyCode }`, one per currency Moneta sells the price in (BRL, USD or both), empty when there is no
price to show. They replace `monthlyPrice` and `yearlyPrice` (a breaking change: heimdall-api 9.0.0). Prices still
come only from the provider (`GetPricesAsync`), cached an hour, a failure a minute, one fetch at a time; billing off
answers the limits with empty lists. The plan-and-cycle to price map is the package's `HEIMDALL_MONETA_PRICE_IDS`
(`starter:<monthly>:<yearly>,growth:…,scale:…`), and registration requires every seeded plan code in it
(`MonetaRegistrationOptions.PlanCodes`).

**Checkout, UC-76 (FR-BI-14).** Same route and answer `{ checkoutUrl }`, now Moneta's hosted page.
`CheckoutRequest.ForSubscription(plan, cycle, reference: account PublicId, Hosted, customerId: the account's Moneta
customer when known, else customerEmail: the holder's email)`. The package's signed reference proof (keyed by the
integration's webhook secret) replaces Heimdall's `customerAccountProof`: an event's reference is trusted only through
it. Moneta sends the customer back to `HEIMDALL_MONETA_SUCCESS_URL` (heimdall-ui `/billing?checkout=completed`) or
`HEIMDALL_MONETA_CANCEL_URL` (`/billing`). AF-76j (no paying twice) keeps reading the previous checkout's state,
which Moneta answers since moneta-api 0.2.3; a checkout Moneta reports as processing counts as paid there (Claude's
call). Quantity is always 1.

**Plan change, UC-77 (FR-BI-15).** Same route, `202 Accepted`. Moneta applies a more expensive price at once,
charging the prorated difference, and a cheaper one at the renewal; the account takes the plan from the event either
way. The answer's message covers both: the change shows on the account once Moneta confirms it, now or at the
renewal.

**Customer area, UC-78 (FR-BI-16).** Same route; the answer's `url` is a Moneta customer-area session link for the
account's Moneta customer (the package sends no subscription, FR-PP-02), returning to `HEIMDALL_MONETA_RETURN_URL`
(heimdall-ui `/billing`). There the customer changes the card, pays overdue bills, reads bills and cancels.

**Events, UC-79 (FR-BI-17).** `POST /api/billing/moneta/webhook`; the package authenticates (Standard Webhooks,
5-minute tolerance): invalid → `401`, unreadable → `400`, as today.

**Idempotency keys.** `ArturRios.Billing` requires one on every call that creates or changes. Heimdall sends a new
key per user action (checkout, plan change); the pass calls no provider and needs none. So a retried HTTP call within the package is safe and
two different actions never collide. The builder picks the form (a GUID, or one derived from the action's own
identifier).

**Settings** (`HEIMDALL_` prefix, read by the package): `MONETA_BASE_URL`, `MONETA_API_KEY`,
`MONETA_WEBHOOK_SECRET`, `MONETA_PRICE_IDS`, `MONETA_SUCCESS_URL`, `MONETA_CANCEL_URL`, `MONETA_RETURN_URL`. Every
`HEIMDALL_PADDLE_*` setting goes. `HEIMDALL_BILLING_PROVIDER` accepts empty, `moneta`, or `fake` in test
environments.

## 6. heimdall-ui

- **Removed:** `lib/features/checkout/` (the Paddle folder, the `HostedCheckout` port, the checkout screen) and the
  `/checkout` route; `HEIMDALL_PADDLE_CLIENT_TOKEN`, `HEIMDALL_PADDLE_ENVIRONMENT` and `HEIMDALL_BILLING_PROVIDER`
  (Dockerfile build arguments and `AppConfig`: the UI learns whether billing is on from the API's answers, so turning
  billing on needs no UI rebuild; Claude's call); Paddle's origins in `docker/nginx.conf`'s content security policy; the tests guarding them
  (`billing_provider_isolation_test` and the checkout tests).
- **Choosing a plan** sends the browser to the API's `checkoutUrl` **in the same tab**, so the return lands in the
  same session.
- **Returning:** `/billing?checkout=completed` keeps its "payment received, your plan shows once confirmed" state.
- **Manage billing** opens Moneta's customer area from the API's `url`.
- **Plan picker and public plans page** show both currencies, e.g. `R$ 49,00 / US$ 9.90 per month`, with a note
  that the currency follows the billing country at checkout; a plan with no prices shows none.
- **The fixed prices go** (owner, 2026-12-17): `plans.dart`'s listed USD prices and the pre-rendered home and
  `/pricing` pages' fallbacks (`tool/src/static_pages.dart`). Prices show only from the API, so before go-live the
  public pages show the plans and their limits without prices, and nothing can drift from what Moneta charges.
- The generated API client follows the new `/api/plans`.

## 7. Documents

- **Requirements** (heimdall-api `docs/requirements`, published by heimdall-docs): FR-BI-02, FR-BI-13 to FR-BI-17,
  FR-BI-19 to FR-BI-21, FR-BI-24 and any other naming Paddle; UC-76 to UC-79; the Operations & Infrastructure
  Document's settings; the Testing Specification; and every other document that names Paddle (heimdall-docs' own
  pages under `content/en/docs/api` and `content/en/docs/application`, including `flows/billing.md`).
- **Legal texts:** heimdall-api's Privacy Notice, Data Processing Agreement, Data Protection Impact Assessment and
  Threat Model, and heimdall-ui's `assets/legal/terms_of_service.md` and `refund_policy.md` (and the privacy text it
  ships) say Paddle is the merchant of record and an independent controller of payment data. They change to: the
  owner is the seller; Stripe processes card payments as the owner's processor; Moneta is the owner's own billing
  system; refunds are made by the owner through Moneta. Claude drafts; **the owner approves the wording** in the
  pull requests before they merge.

## 8. Delivery and go-live

1. **Specs PR** in heimdall-api (`docs/requirements`, this design, the legal documents), plus heimdall-docs pages
   that are its own.
2. **heimdall-api PR**: the contract swap, Moneta registration, the event mapping, the narrowed pass, `/api/plans`,
   Paddle deleted, README/CONTRIBUTING/CHANGELOG.
3. **heimdall-ui PR**: section 6, README/CHANGELOG.
4. **yggdrasil PR**: `stacks/heimdall-ui.yml` stops passing the three removed build arguments. It changes a stack
   file, so the owner merges it, after heimdall-ui 5.0.0 is out.
5. **Releases**: heimdall-api **9.0.0**, heimdall-ui **5.0.0** (Paddle build settings removed; needs API 9). In each
   environment the API deploys first and the UI right after; production billing stays off (`HEIMDALL_BILLING_PROVIDER`
   empty) until step 7, and the UI handles plans with no prices. **Before 9.0.0 reaches an environment**, its
   `HEIMDALL_BILLING_PROVIDER` must be empty (or `moneta`, fully set): 9.0.0 refuses to start on `paddle`. The owner
   checks homologation's and production's values first.
6. **Homologation, end to end.** The owner adds a **Heimdall** integration to the homologation Moneta seller (key;
   endpoint `https://heimdall-api-hml.techcraftsmen.net/api/billing/moneta/webhook`) and the three plans with monthly
   and yearly prices; Claude gives the `ygg vars` commands for Heimdall's settings. Checks: subscribe, change plan,
   open the customer area, cancel; a failed renewal through PastDue, Suspended and reactivation; each landing on the
   Heimdall status of section 4.
7. **Production.** The owner's real seller in production Moneta (not the test seller), with the owner's **live**
   Stripe account connected, the plans at real prices and the Heimdall integration; the owner approves the legal
   texts; Claude checks the existing customer accounts first, since turning billing on starts the pass's clock (an
   account whose free grant ended starts its grace) and lists any such account, and the owner decides for each
whether to extend its grant before billing goes on; then Heimdall's production settings, and a first real
   subscription with the owner's own card, which the owner may refund in Moneta.

## 9. Left to the builder

- Where `ArturRios.Billing` types replace Heimdall's in handlers, views and tests; the test fake implementing the
  package's interface (and whether the conformance kit helps).
- The idempotency key form.
- The exact requirement wording, within sections 4 and 5.
- Mapping of neutral states Moneta never sends (section 4).
- The migration, if any column or enum changes (for example a `LapseCause` or notice kind no longer used).
