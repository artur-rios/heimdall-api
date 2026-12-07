# Checkout In-Flight Guard Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** Stop a customer from paying twice: refuse a new checkout while the previous one is paid but its
subscription event has not arrived, and cancel a previous checkout that is still open so it can no longer be paid.

**Architecture:** The account remembers the last checkout it started, with the provider that gave it. A new
checkout asks the provider where that one stands: paid → `409`, open → cancel it at the provider and go on, closed
→ go on. Applying any subscription event to the account forgets it. Two neutral operations join the billing port;
Paddle implements them with `GET` and `PATCH /transactions/{id}`.

**Tech Stack:** .NET 10, EF Core (PostgreSQL), xUnit functional tests with Testcontainers.

**Spec:** the owner's choice of option 1 in the conversation of 2026-12-07 (closing the gap stage 2b's final
review left: "the duplicate-payment guard is UI-only"), on top of UC-76 / FR-BI-14 in
`docs/requirements/`.

## Global Constraints

- Paddle stays only in `ArturRios.Heimdall.Billing.Paddle` (`BillingProviderIsolationTests`).
- New refusal: AF-76j, `409 Conflict` — "Your payment is being confirmed. Check Billing again in a few minutes."
- Provider unreachable, or rejecting the state read or the cancel: `503` "Billing isn't available right now. Try
  again later." (AF-76f/g), logged as today, never the provider's body.
- Ids are never logged; the request path is logged as a template (`transactions/{id}`).
- New columns: `pending_checkout_id` (64) and `pending_checkout_provider` (32), both nullable.
- Commits: lowercase Conventional Commits, subject ≤ 50, body at 72, no attribution lines.

## Review Focus

- A paid checkout whose event never applies (AF-79h, an unknown price): the customer is refused with 409 until the
  operator resolves it in Paddle; the resolving event clears the guard.
- A checkout id given by a provider that is no longer configured: ignored, never sent to the new provider.
- The provider's transaction status not one Heimdall knows: treated as unavailable (503), never as closed.
- The cancel losing a race with a payment (Paddle refuses to cancel a paid transaction): 503 now, 409 on retry.
- Billing off: nothing is read or written (AF-76f stays first).

---

### Task 1: The port, the domain and the handler

**Files:**
- Create: `src/Application/ArturRios.Heimdall.Shared/Billing/CheckoutSession.cs`, `CheckoutStates.cs`
- Modify: `IBillingProvider.cs`, `NullBillingProvider.cs`, `StartCheckoutCommandHandler.cs`,
  `CustomerAccountMessages.cs` (+ its message map), `CustomerAccount.cs`, `CustomerAccountDbMap.cs`, a migration
  `AddPendingCheckout`, `tests/.../Support/FakeBillingProvider.cs`, `CustomerAccountCheckoutTests.cs`, the domain
  tests of `CustomerAccount`.

**Interfaces:**
- `record CheckoutSession(string Id, Uri Url)`; `CreateCheckoutAsync` returns `BillingResult<CheckoutSession>`.
- `enum CheckoutStates { Open, Paid, Closed }`.
- `Task<BillingResult<CheckoutStates>> GetCheckoutStateAsync(string checkoutId, CancellationToken ct)`.
- `Task<BillingResult<bool>> CancelCheckoutAsync(string checkoutId, CancellationToken ct)`.
- `CustomerAccount.PendingCheckoutId`, `PendingCheckoutProvider`, `PendingCheckoutIdAt(string provider)`,
  `RecordCheckout(string provider, string checkoutId)`; `ApplySubscription` clears both.

Tests (functional, `CustomerAccountCheckoutTests`):
- `GivenACheckout_WhenStarted_ThenTheAccountRemembersItsIdAndProvider`
- `GivenAPaidPreviousCheckout_WhenCheckingOut_Then409PaymentBeingConfirmedAndNoNewCheckout`
- `GivenAnOpenPreviousCheckout_WhenCheckingOut_ThenItIsCanceledAndANewOneStarts`
- `GivenAClosedPreviousCheckout_WhenCheckingOut_ThenANewOneStartsWithoutCanceling`
- `GivenAPreviousCheckoutOfAnotherProvider_WhenCheckingOut_ThenItIsNeitherReadNorCanceled`
- `GivenTheStateReadOrTheCancelFailing_WhenCheckingOut_Then503AndNoNewCheckout` (theory: read unavailable, read
  rejected, cancel unavailable, cancel rejected)
- Domain: `GivenAPendingCheckout_WhenASubscriptionIsApplied_ThenItIsForgotten` (Active, PastDue, Ended).

### Task 2: Paddle

**Files:** `PaddleClient.cs`, `PaddleBillingProvider.cs`, `PaddleClientTests.cs`, `PaddleBillingProviderTests.cs`.

- Create reads `data.id` with the URL; a body without either is Unavailable.
- `GET transactions/{id}` → `data.status`: `draft`, `ready` → Open; `billed`, `paid`, `completed`, `past_due` →
  Paid; `canceled` → Closed; anything else → Unavailable (logged with the status, which carries no personal data).
- `PATCH transactions/{id}` `{ "status": "canceled" }` → Ok.
- Logged path templates: `transactions/{id}`.

### Task 3: Documents

UC-76 (precondition, step 3, postconditions, AF-76j, diagram), FR-BI-14 ("Heimdall shall write nothing at checkout"
becomes "only the checkout's id"), the data model and data dictionary rows, Operations §0.3 (column lengths, the
AF-79h runbook row), the Threat Model's TB-6 if it lists the calls, `scripts/error_responses.py` output, the OpenAPI
document, and the CHANGELOG under `[Unreleased]`.
