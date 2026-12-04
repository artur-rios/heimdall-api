# Heimdall as a paid service — design

Date: 2026-12-03. Spans heimdall-api, heimdall-ui and heimdall-docs. Two projects, shipped in order:

1. **The public page and the waiting list** (§5): needs no prices from Paddle, ships first.
2. **Customer accounts and billing with Paddle** (§6).

## 1. Intent

Heimdall stops being only the owner's own identity service and becomes a paid one. A paying customer
registers on Heimdall, owns scopes, and points their own apps at heimdall-api. The owner is the seller; Paddle
takes the payments as merchant of record.

For now registration stays invite-only: a public page explains Heimdall and its pricing, says that sign-up is
by invitation, and lets visitors leave their email on a waiting list that the owner invites from. The owner
can also give anyone a free account.

## 2. Goals, non-goals, anti-goals

**Goals**

- A public page in heimdall-ui: what Heimdall is, the plans and prices, the invite-only notice, and a
  waiting-list form.
- A waiting list the owner (System Admin) reads in heimdall-ui and invites from.
- A **customer** signs up by invitation, becomes a Scope Admin with a customer account, subscribes to a plan
  through Paddle, and creates and owns scopes within the plan's limits.
- Plans limit the number of live scopes and of users (live people and Google users), pooled across the
  customer's scopes.
- A lapsed customer is warned, gets a grace period, is then suspended, and 90 days after suspension their
  scopes are deleted. Paying at any point before the deletion restores everything.
- The owner grants free (complimentary) accounts, with or without an end date.

**Non-goals**

- A self-serve free plan. Free accounts exist only when the owner grants one.
- Charging by monthly active users or by usage. Limits count stored identities.
- Billing the owner's own scopes. A scope a System Admin creates (Fortuna, today's scopes) has no paying
  account and no limits.
- Open sign-up for customers. Heimdall's registration mode stays `Closed` or `InviteOnly`.
- Storing card or payment details in Heimdall. Paddle holds them.
- A separate billing service. heimdall-api receives Paddle's webhooks itself (§4).

**Anti-goals** (it fails even if it "works" when any of these hold)

- A customer passing their limit, or their payment failing, breaks sign-in for the people already using
  their apps before the grace period ends.
- A forged or replayed webhook changes an account's state.
- A customer becomes a System Admin, or reaches a scope they don't own.
- A lapsed customer's data is deleted without the warnings, or kept past the 90 days.
- A reminder email is sent twice because two instances ran the same pass.
- The waiting-list form tells a caller whether an address is already on the list.
- The owner's own scopes, or Fortuna's users, are ever limited or suspended.

## 3. Constraints

- Everything the registration-invitations design (§3 of `2026-12-02-registration-invitations-design.md`)
  holds: layered DDD + CQRS, audited writes (NFR-09), `PublicId` only on the wire, conditional atomic writes
  for single-use and state transitions (NFR-27), email through Hermes with the logging fallback, retention
  (NFR-19) and the data-protection documents covering every new piece of personal data.
- Every instance runs every scheduled pass (`ScheduledPassService`, NFR-06), so each pass must be safe to run
  concurrently: every email it sends is recorded by a conditional insert first.
- Client systems may validate Heimdall's JWTs offline against `GET /signing-keys`. A suspension therefore
  takes full effect once already-issued tokens expire (`HEIMDALL_AUTH_TOKEN_EXPIRATION_IN_SECONDS`,
  `HEIMDALL_APPLICATION_TOKEN_EXPIRATION_IN_SECONDS`); token check (UC-57) refuses at once.
- Today a Scope Admin must own at least one live scope (Vision §, AF-11e). A customer with no scope yet must
  be able to sign in; the rule changes for Scope Admins who hold a customer account (§6.2).
- Functional tests never reach Paddle: Paddle's API sits behind an interface with a fake in tests, and
  webhook tests sign their payloads with a test secret. Without Paddle configuration, billing endpoints answer
  `503` and nothing else changes (as Hermes does).
- heimdall-ui ships to web, Windows, Linux and Android. Paddle's checkout runs in a browser, so the desktop and
  Android builds open the web checkout page in the system browser.
- Paddle reviews the website before it approves live payments. As far as known, it expects public pricing,
  terms of service, a refund policy and a privacy notice on the domain. The owner supplies the terms and the
  refund policy (§5.4).
- Each repository's CONTRIBUTING.md: branch from `develop`, pull request into `develop`, CHANGELOG entry,
  tests first, Given-When-Then names.

## 4. Approaches

**Public page** (decided: A)

- **A. In heimdall-ui (chosen).** The owner asked for it there; one product, one site. Search engines index a
  Flutter web page poorly, which matters little while sign-up is by invitation.
- **B. In heimdall-docs (Hugo).** Indexable and faster to load, but splits the product across two sites.

**Billing** (decided: A)

- **A. heimdall-api keeps the subscription state from Paddle's webhooks (chosen).** It records each account's
  state and enforces it where it already decides: registration, sign-in, token issuance and scope creation. A
  scheduled pass sends reminders, suspends and deletes.
- **B. A separate billing service** calling heimdall-api. Heimdall needs the same enforcement anyway, and it
  is one more service to run. Rejected.
- **C. heimdall-api polls Paddle.** Simpler to set up, but late and chatty. Rejected.

## 5. Project 1 — the public page and the waiting list

### 5.1 The page (heimdall-ui, UI-45)

- Route `/welcome`, public. A signed-out visitor who opens `/` on the **web** build is sent to `/welcome`
  instead of `/login`. The desktop and Android builds keep `/login` as their start (*my call*: an
  installed app is opened by people who already have an account).
- Sections, top to bottom:
  1. **What Heimdall is:** an identity service for your apps — sign-in, persons and applications, scopes
     for each app, two-factor, Google sign-in, and data-protection tools (export, erasure, retention).
  2. **The projects:** heimdall-api, heimdall-ui and the documentation site, each with a line and a link.
  3. **Pricing:** the plan table (§6.1), monthly and yearly, from `GET /api/plans`. Until project 2 ships,
     the table is static in the page.
  4. **Invite-only notice and the waiting-list form:** "Heimdall is invite-only for now. Leave your email
     and you'll hear from us when there's a place." An email field, a consent line linking the privacy
     notice, and a submit button.
  5. **Footer:** sign in, About, documentation, privacy notice, terms of service, refund policy.
- A signed-in user can still open `/welcome`.

### 5.2 The waiting list (heimdall-api, UC-70 to UC-73)

**`WaitingListEntry`**: `Id`, `PublicId`, `Email` (trimmed, unique on `lower(email)`), `CreatedAt`,
`ConfirmedAt`, `InvitedAt`, `ConfirmationTokenHash` (SHA-256; the token itself is never stored, as
`SingleUseTokenHash`), `PrivacyNoticeVersion`.

| UC | Name | Actor | Endpoint |
| --- | --- | --- | --- |
| UC-70 | Join the Waiting List | Anonymous | `POST /api/waiting-list` `{ email }` |
| UC-71 | Confirm a Waiting-List Address / Leave the List | Anonymous | `POST /api/waiting-list/confirm` `{ token }`, `POST /api/waiting-list/leave` `{ token }` |
| UC-72 | List the Waiting List | System Admin | `GET /api/waiting-list` (paginated, oldest first, filter: confirmed, invited) |
| UC-73 | Remove a Waiting-List Entry | System Admin | `DELETE /api/waiting-list/{entryId}` |

- **Double opt-in** (*my call*: someone could otherwise put a stranger's address on the list, and the owner
  would later email them an invitation they never asked for). UC-70 emails a confirmation link; only confirmed
  entries are listed by default. Unconfirmed entries are purged 7 days after `CreatedAt`.
- UC-70 always answers `202 Accepted` with one message, whether the address is new, unconfirmed, confirmed or
  invited. A repeat for an unconfirmed address resends the link at most once an hour (the per-address email
  budget the account emails already use). It is rate-limited per IP like the other anonymous endpoints.
- The confirmation email carries a second link to leave the list (UC-71 `leave`), which deletes the entry.
  The token stays valid for leaving until the entry is gone.
- **Inviting from the list** is UC-64 (Send Registration Invitations) to Heimdall, with the entries' addresses
  and the new invitation kind `Customer` (§6.2). The send marks the matching entries `InvitedAt`. Until
  project 2 ships, a customer invitation can't be sent, so the list just collects addresses and the owner can
  remove entries.
- Retention: an invited entry is deleted 30 days after the invitation it got is used or ends; a confirmed
  entry never invited is deleted after 12 months, with no email (*my call*). Both go into the Data Retention
  Schedule, the Privacy Notice and the record of processing.

### 5.3 The owner's screen (heimdall-ui, UI-46)

Under **System settings**, a **Waiting list** tab: the entries (email, joined, confirmed, invited), multi-select
with **Invite** (opens UI-42's send form with the addresses filled in and the kind set to Customer) and
**Remove**. Invite is hidden until project 2 ships.

### 5.4 Legal pages (heimdall-ui)

`/terms` and `/refunds`, public, rendered from Markdown bundled with the app, like `/privacy`. I draft both
as a starting point; the owner reviews and owns their text before they go live. They state that Paddle is the
merchant of record and that Paddle's buyer terms apply to the payment.

## 6. Project 2 — customer accounts and billing

### 6.1 Plans

| Plan | Scopes | Users (pooled) | Monthly | Yearly |
| --- | --- | --- | --- | --- |
| Starter | 1 | 1,000 | $9 | $90 |
| Growth | 5 | 10,000 | $29 | $290 |
| Scale | 20 | 50,000 | $79 | $790 |

Larger needs: "contact us" (a mailto link on the page). Prices are in USD; Paddle localises currency and adds
tax at checkout.

- **Users** = live persons with the `User` role plus live Google users, across the customer's billed scopes.
  The customer's own administrator account, co-owners and applications don't count.
- **Scopes** = the customer's live billed scopes. A soft-deleted scope doesn't count.
- **`Plan`** table, seeded by migration: `Code` (`starter`, `growth`, `scale`), `Name`, `MaxScopes`,
  `MaxUsers`, `PaddleProductId`, `PaddleMonthlyPriceId`, `PaddleYearlyPriceId`, `IsPublic`. The Paddle ids
  differ between Paddle's sandbox and live, so they come from configuration keyed by plan code, not from the
  migration (*my call*). The amounts are not stored: `GET /api/plans` (anonymous) answers the limits and reads
  the prices from Paddle's price API, cached for an hour, so the money has one source.

### 6.2 Customer accounts

- **`CustomerAccount`**: `Id`, `PublicId`, `PersonId` (the account holder, a Scope Admin; unique), `PlanId`
  (nullable until they subscribe), `Status` (below), `PaddleCustomerId`, `PaddleSubscriptionId`, `BillingCycle`
  (monthly, yearly), `CurrentPeriodEndsAt`, `GraceEndsAt`, `SuspendedAt`, `DeletionDueAt`,
  `ComplimentaryUntil` (nullable), `CreatedAt`, `UpdatedAt`.
- **`Scope.CustomerAccountId`**: nullable FK. Set when a customer creates the scope; `null` for every scope a
  System Admin creates, which keeps them unbilled. Co-owners invited to a billed scope (UC-21) don't pay; the
  account that created it does. A billed scope's paying account can't be changed through the API (*my call*).
- **Scope names** are unique per paying account (and among unbilled scopes, as today), not system-wide:
  a system-wide `409` would let one customer probe the names other tenants use, which FR-SC-03 keeps out of
  sight (*my call, confirmed by the owner*). A partial unique index on `(CustomerAccountId, lower(Name))` and one on `lower(Name)`
  where `CustomerAccountId` is null replace today's.
- **Managing their own scopes.** The account holder may also update (UC-03) and soft-delete (UC-04) their
  billed scopes, so a customer at `MaxScopes`, or on a smaller plan, can free a slot themselves. Restoring a
  soft-deleted billed scope, where restore exists, needs a free slot. Hard delete (UC-05) stays with System
  Admins; a soft-deleted scope reaches it through the existing retention (*my call, confirmed by the owner*).
- **The payer stays.** UC-22 refuses to remove the account holder from a scope their account pays for
  (`409` "The account paying for this scope can't be removed"). The account holder's erasure (UC-42) and a
  System Admin's delete of them (UC-09, UC-10) are refused with `409` while their account has a live billed
  scope or a live Paddle subscription: they delete their scopes and cancel first, as NFR-12 already refuses to
  strip a scope of its last owner (*my call, confirmed by the owner*). `CustomerAccount.PersonId` is `ON DELETE RESTRICT`; the account
  row goes with the person once these guards pass.
- **Existing Scope Admins.** A System Admin may open a customer account for an existing Scope Admin (UC-80,
  §6.6), with or without a complimentary plan; a customer invitation to an address an administrator holds
  still answers `AlreadyRegistered` (*my call, confirmed by the owner*).

**Statuses**

| Status | Meaning | Existing users | New sign-ups, new scopes | Customer's management |
| --- | --- | --- | --- | --- |
| `NoPlan` | signed up, not subscribed yet | — (no scopes) | can't create scopes | billing only |
| `Active` | paid, or complimentary | work | within the limits | full |
| `PastDue` | payment failed or subscription ended; grace period running | work | refused | full, with a banner |
| `Suspended` | grace ended | refused | refused | billing, profile, data rights, and read, export and delete on their scopes (§6.5) |

`Complimentary` is not a status: an account with `ComplimentaryUntil` in the future (or a complimentary grant
with no end) is `Active` without a Paddle subscription.

**Sign-up.** A new invitation **kind** on Heimdall invitations: `SystemAdmin` (today's) or `Customer`.
`RegistrationInvitation` gains `Kind` (existing rows migrate to `SystemAdmin`) and, for a customer invitation,
an optional complimentary grant (`ComplimentaryPlanId`, `ComplimentaryUntil`).

| UC | Name | Actor | Endpoint |
| --- | --- | --- | --- |
| UC-74 | Register as a Customer by Invitation | Anonymous | `POST /api/auth/customer-registration` `{ name, email, password, invitationCode }` |

It works as UC-69, but the code must be a `Customer` invitation. It creates a Scope Admin person and a
`CustomerAccount` in `NoPlan`, or `Active` with the invitation's complimentary plan. UC-69 refuses a
`Customer` code with the same `400` as any invalid code, and UC-74 refuses a `SystemAdmin` code likewise. UC-64
gains `kind` (default `Customer`) and the optional complimentary grant.

**Signing in.** AF-11e changes: a Scope Admin with no live scope may sign in if they hold a customer account.
A Scope Admin without one keeps today's answer.

### 6.3 Subscribing and changing plan

| UC | Name | Actor | Endpoint |
| --- | --- | --- | --- |
| UC-75 | View My Customer Account | Customer | `GET /api/customer-account` (status, plan, usage: scopes and users against the limits, dates) |
| UC-76 | Start a Checkout | Customer | `POST /api/customer-account/checkout` `{ plan, cycle }` → `{ checkoutUrl }` |
| UC-77 | Change Plan | Customer | `PUT /api/customer-account/plan` `{ plan, cycle }` |
| UC-78 | Open the Billing Portal | Customer | `POST /api/customer-account/portal` → `{ url }` |
| UC-79 | Receive a Paddle Event | Paddle | `POST /api/billing/paddle/webhook` |

- **UC-76** creates a Paddle transaction for the plan's price with `custom_data.customerAccountId` set to the
  account's `PublicId`, and answers Paddle's checkout URL. That URL points to heimdall-ui's `/checkout` page on
  the approved domain, which loads Paddle.js and opens the checkout. Only `NoPlan`, `PastDue` and `Suspended`
  accounts, and complimentary accounts with an end date, may start one. An account with a live Paddle
  subscription changes plan through UC-77 instead (`409`).
- **UC-77** updates the Paddle subscription's price with proration billed at once. Moving to a smaller plan
  while over its limits is allowed; nothing is deleted, and the account is over its limit (§6.4). The new plan
  takes effect when Paddle's `subscription.updated` arrives, not when the request returns.
- **UC-78** creates a Paddle customer-portal session (update card, cancel, invoices) and answers its URL.
- **UC-79** checks the `Paddle-Signature` header (HMAC-SHA256 over `ts:body` with the webhook secret; a
  timestamp older than 5 minutes is refused), then records the event id in **`BillingEvent`**
  (`PaddleEventId` unique, `EventType`, `OccurredAt`, `ReceivedAt`, `CustomerAccountId`). A repeated event id is
  answered `200` and ignored. An event older than the newest one already applied to the subscription is
  recorded but not applied (Paddle doesn't promise order). It answers `200` once recorded; a signature failure
  answers `401`; an event for an unknown account is recorded and logged at Warning.
  - `subscription.created` / `subscription.activated` / `subscription.updated` with status `active` →
    `Active`, plan from the price id, `CurrentPeriodEndsAt` from the billing period; clears `GraceEndsAt`,
    `SuspendedAt`, `DeletionDueAt`.
  - `subscription.past_due` → `PastDue`, `GraceEndsAt` = now + 14 days (unless already set).
  - `subscription.canceled` on an `Active` account → `PastDue` with a grace period, unless the account is
    complimentary. On a `PastDue` account it leaves the running grace alone; on a `Suspended` one it changes
    nothing. The account forgets the subscription id either way, so paying again is a new checkout (UC-76).
  - `subscription.paused` → treated as `canceled`.
  - **The state machine:** `NoPlan → Active` (checkout or grant); `Active → PastDue` (past due, canceled,
    grant ends); `PastDue → Active` (payment recovered, new checkout, grant); `PastDue → Suspended` (grace
    ends); `Suspended → Active` (new checkout or grant); `Suspended → NoPlan` (deletion).
  - **Heimdall cancels in Paddle at suspension.** When the grace ends, the pass cancels the Paddle subscription
    immediately (`POST /subscriptions/{id}/cancel`, `effective_from: immediately`) before marking the account
    `Suspended`, so Paddle's own retries can never charge for an account that is suspended or deleted (*my
    call, confirmed by the owner*). A failed cancel call leaves the account `PastDue` and is retried on the next run.
  - Every transition is audited with the old and new status.

### 6.4 Limits

- **New users** — UC-06 (create person, as a User), UC-47 (self-registration, at the point the person is created), UC-68,
  and Google sign-up (UC-25) — in a billed scope are refused when the account isn't `Active` or its users are
  at or past `MaxUsers`. The answer is `403` "This app isn't accepting new accounts right now", with no detail
  about billing for an anonymous caller. An owner calling UC-06 gets "Your plan's user limit is reached" or
  "Your account's payment is overdue".
- **New scopes** — UC-01 is opened to a Scope Admin with a customer account (a System Admin's call is
  unchanged). It is refused with `403` unless the account is `Active` and below `MaxScopes`. The new scope gets
  `CustomerAccountId` and the customer as its owner.
- Concurrent sign-ups may pass the user limit by a few. That is accepted: the limit is a billing boundary,
  not a safety one, and holding a lock across every registration isn't worth it (*my call*).
- Passing the user limit sends the account holder one email ("Your plan is full") per billing period, and the
  heimdall-ui banner suggests a larger plan.

### 6.5 Lapse, suspension and deletion

A scheduled pass, **`CustomerBillingService`** (hourly), does every time-driven step. Each email is recorded
first in **`CustomerNotice`** (`CustomerAccountId`, `Kind`, `CycleKey`, `SentAt`, unique on the three) by a
conditional insert, and sent only if the insert took a row, so two instances never send it twice. `CycleKey`
is the `GraceEndsAt` or `SuspendedAt` it belongs to, so a second lapse gets its own emails.

| When | What happens | Email to the account holder |
| --- | --- | --- |
| becomes `PastDue` (day 0 of grace) | new sign-ups and scopes refused | "Your payment didn't go through. You have 14 days to update it." |
| grace day 7 | — | reminder, 7 days left |
| grace day 12 | — | reminder, 2 days left |
| grace ends (day 14) | `Suspended`, `DeletionDueAt` = now + 90 days | "Your account is suspended. Your data will be deleted on <date>; pay before then to restore everything." |
| suspension day 60 | — | reminder, 30 days left |
| suspension day 83 | — | reminder, 7 days left |
| suspension day 90 | every billed scope hard-deleted (UC-05's cascade), the account returns to `NoPlan` | "Your scopes have been deleted." |
| complimentary end date | as `subscription.canceled`: `PastDue` with a grace period | the day-0 email, worded for a free account ending |

- **While `Suspended`**, refused for every billed scope of the account: password sign-in (UC-11) and Google
  sign-in (UC-25) of its users, application tokens (UC-56) and token check (UC-57, answers the
  token as inactive), registration, and every endpoint on those scopes that creates or changes something,
  with `402 Payment Required` "This account is suspended".
- **The account holder keeps read, export and delete** on their suspended scopes *(decided with the owner)*:
  they sign in and may view, export and delete the people, Google users and applications in them, and
  soft-delete the scopes themselves. They may not create or change anything there. The customer is the
  controller of that data (LGPD, GDPR) and must stay able to answer its data subjects during the 90 days;
  the apps stay blocked. They also reach UC-75 to UC-78, their profile and their own data rights. The Data
  Processing Agreement and the Privacy Notice say so.
- **Co-owners** sign in as before; the suspended scopes are left out of their owned-scope claims, and those
  scopes answer them `402`. A co-owner who owns nothing else falls under AF-11e (*my call, confirmed by the owner*: refusing them outright would cut them off from scopes that aren't
  suspended, the owner's own included).
- **Paying before deletion** (an `active` webhook) restores `Active` at once.
- **After deletion** the account holder's own person and `CustomerAccount` remain, in `NoPlan`, so they can
  subscribe again. Their own person follows the existing retention and erasure rules (*my call*: the owner
  said to delete "their data", read as the scopes and everything in them).
- A co-owner left with no live scope by the deletion can't sign in (AF-11e) unless they hold a customer
  account themselves.

### 6.6 Free accounts (UC-80)

| UC | Name | Actor | Endpoint |
| --- | --- | --- | --- |
| UC-80 | Grant a Complimentary Plan | System Admin | `PUT /api/customer-accounts/{accountId}/complimentary` `{ plan, until? }`, `DELETE` to end it; `POST /api/customer-accounts` `{ personId, plan?, until? }` opens an account for an existing Scope Admin |
| UC-81 | List Customer Accounts | System Admin | `GET /api/customer-accounts` (status, plan, usage, filter by status) |

- A grant makes the account `Active` on that plan until `until` (or with no end). It is refused with `409`
  while the account has a live Paddle subscription; the customer cancels first.
- Ending a grant, or reaching `until`, starts a grace period as in §6.5.
- A customer invitation can carry the grant (§6.2), so a free account can be given at sign-up.

### 6.7 heimdall-ui

- **UI-47 Sign up as a customer:** `/customer-sign-up?code=…`, the UI-44 form calling UC-74.
- **UI-48 Billing:** a **Billing** destination for a customer: plan, status, usage bars (scopes, users), and
  the actions: choose a plan (monthly/yearly) → UC-76, change plan → UC-77, manage payment → UC-78. On web
  the checkout opens in place; on desktop and Android the checkout and portal URLs open in the system browser.
  A banner on every screen while `PastDue`, over a limit, or `Suspended`, with the date that matters.
- **UI-49 Checkout page:** `/checkout`, web only, public, loads Paddle.js with the client-side token from
  configuration and opens the checkout for the `_ptxn` in the URL; on success returns to Billing.
- **UI-50 Customer accounts:** for a System Admin, under System settings: the list (UC-81) and the
  complimentary grant (UC-80).
- **Scopes:** a customer sees **New scope**, disabled with the reason when the account can't create one.
- UI-42 (invitations) gains the kind and the optional free plan; UI-46 enables **Invite**.
- The public page's pricing reads `GET /api/plans`.

### 6.8 Configuration

heimdall-api: `HEIMDALL_PADDLE_ENVIRONMENT` (`sandbox` or `production`), `HEIMDALL_PADDLE_API_KEY`,
`HEIMDALL_PADDLE_WEBHOOK_SECRET`, `HEIMDALL_PADDLE_PRICE_IDS` (plan code → monthly and yearly price ids),
`HEIMDALL_BILLING_GRACE_DAYS` (default 14), `HEIMDALL_BILLING_DELETION_DAYS` (default 90). heimdall-ui:
`PADDLE_CLIENT_TOKEN` and `PADDLE_ENVIRONMENT`. Development and homologation use Paddle's sandbox; production
uses live.

## 7. Documents

- **heimdall-api requirements:** UC-70 to UC-81 in the Use Case Specification's format; UC-01, UC-03, UC-04,
  UC-06, UC-09, UC-10, UC-11, UC-22, UC-42,
  UC-25, UC-47, UC-56, UC-57, UC-64, UC-68 and UC-69 amended; the System Requirements (data model, endpoints,
  authorization matrix, a new FR-BI group); the Vision (customers as stakeholders, the Scope Admin rule);
  Operations (configuration, the new pass, Paddle as an integration); the Threat Model (webhook forgery and
  replay, limit bypass, suspension bypass through offline token validation).
- **Data protection:** the Data Retention Schedule (waiting list, billing events, notices, the 90-day
  deletion), the Privacy Notice (waiting list; Paddle as an independent controller for payment data), the Data
  Protection Document's record of processing, the DPIA, and the Data Processing Agreement (§9 deletion after
  suspension; Paddle is not a sub-processor of tenants' end-user data, which never reaches it).
- **heimdall-ui requirements:** UI-45 to UI-50.
- **heimdall-docs:** the copied requirements, the new flows (sign-up, checkout, lapse), and the API reference.
- CHANGELOG entries in each repository; `api-client` requests; the OpenAPI document regenerated.

## 8. What the owner does

- Create the Paddle account, the three products and six prices (sandbox and live), the webhook destination
  (`https://<api host>/api/billing/paddle/webhook`, the subscription events of §6.3), and set Paddle's
  payment-retry period to at least 14 days.
- Put the Paddle variables (§6.8) in each environment's env file.
- Review and own the terms of service and refund policy drafts.
- Submit the domain for Paddle's review once project 1's page and the legal pages are live.

## 9. Left to the builder

- Entity, table and message names beyond those above; where the new handlers and controllers sit.
- The page's visual design within heimdall-ui's theme; copy beyond the sentences quoted here.
- The Paddle HTTP client's shape, retries and the price cache.
- How the user count is computed (a query per check is fine at these sizes).

## 10. Delivering project 2 in stages

Approved by the owner on 2026-12-04. Project 2 is about three times project 1, so it ships as three stages,
each with its own plan, final review and release, in this order.

| Stage | Contains | Needs from the owner |
| --- | --- | --- |
| **2a. Customer accounts without Paddle** | The `Plan` table with limits only; `CustomerAccount`; `Scope.CustomerAccountId` and the per-account name uniqueness; customer invitations (UC-64's kind and grant) and sign-up (UC-74, UI-47); the AF-11e change; customers creating, updating and soft-deleting their scopes (UC-01, UC-03, UC-04); the user and scope limits (§6.4); the payer guards (UC-22, UC-09, UC-10, UC-42); complimentary grants and the accounts list (UC-80, UC-81, UI-50); inviting from the waiting list (`InvitedAt`, UI-46's **Invite**); a read-only account view (UC-75 without billing actions). | Nothing |
| **2b. Paying through Paddle** | Paddle ids in configuration; `GET /api/plans` with Paddle's prices; checkout (UC-76, UI-49), plan change (UC-77), portal (UC-78), webhooks (UC-79, `BillingEvent`) and the transitions they drive; UI-48 Billing; the public page reading `GET /api/plans`. | A Paddle sandbox account, products, prices and webhook destination (§8) |
| **2c. Missed payments** | `CustomerBillingService`, `CustomerNotice`, grace, reminders, suspension (with Heimdall cancelling in Paddle), the 90-day deletion, the end of a complimentary grant, the `402` refusals and the suspended account holder's read, export and delete; the banners. | Paddle's retry period set to 14 days or more |

**Why this order.** 2a needs nothing outside Heimdall and is useful alone: the owner can give real customers
free accounts as soon as it ships. 2b adds money on top of accounts that already work. 2c only matters once
someone can stop paying.

**What 2a does about status.** Without Paddle an account is `NoPlan` or `Active` (complimentary), so
`PastDue` and `Suspended` are defined in the enum but nothing sets them until 2b and 2c. The limits check
"`Active` and below the limit", which is already the final rule.

**Each stage's documents.** Each stage updates the requirements, the data-protection documents and
heimdall-docs for what it ships, not for later stages.
