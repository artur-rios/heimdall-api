# Missed Payments, Stage 2c Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship stage 2c of the paid-service design: what happens when a customer stops paying.
- An hourly pass, `CustomerBillingService`, runs every time-driven step:
  - the grace period and its emails;
  - suspension, cancelling the subscription at the provider first;
  - the deletion of the billed scopes 90 days later;
  - the end of a free grant;
  - the "Your plan is full" email.
- While an account is `Suspended`, its scopes refuse their apps and every change with `402`. The account holder keeps read, export and delete.
- heimdall-ui shows a banner on every screen while an account is past due, suspended or over a limit, and shows suspended scopes as read-only.

**Architecture:**
- **heimdall-api: state.**
  - The lapse states live on `CustomerAccount` as pure domain methods: `StartGrace`, `Suspend`, `ReturnToNoPlan`, `ClearLapse`. A new `LapseCause` says why the grace started.
  - Emails are recorded first in `CustomerNotice` by a conditional insert, and sent only if the insert took a row.
- **heimdall-api: the pass.** The pass is one audited command, `RunCustomerBillingCommand`, dispatched by a `ScheduledPassService`.
  - Each account's transition is its own transaction, under a lock on the account's row, and re-reads the account first. So the pass never overwrites a provider event that landed meanwhile.
  - Suspension asks the provider port to cancel the subscription (`IBillingProvider.CancelSubscriptionAsync`) before anything is written.
- **heimdall-api: the refusals.** `IScopeOwnershipChecker` is replaced by a check that takes an intent (`Read`, `Change`, `Delete`) and answers `Allowed`, `Denied` or `Suspended`. Every scope-scoped handler must state its intent, so none can miss the rule.
- **heimdall-ui:** reads the new fields from UC-75 and the scope output. A `BillingBanner` goes in `AppShell`, and the scope screens hide their change actions on a suspended scope.
- **heimdall-docs:** a missed-payments flow page.

**Tech Stack:** .NET 10, EF Core + PostgreSQL, ArturRios.* libraries, xUnit + Testcontainers, `Microsoft.Extensions.Time.Testing`; Flutter 3.50.1, Riverpod, go_router, mocktail, the generated `heimdall_api_client`; Hugo.

**Spec:** `docs/superpowers/specs/2026-12-03-paid-service-design.md`: §6.4's "plan is full" email, §6.5 and §6.6's grant ending, limited to what §10 assigns to stage 2c.
- Stage 2a's plan (`2026-12-04-customer-accounts-stage-1.md`, rulings 3, 4 and 6) deferred the lapsed grant, the grant's end and the "plan is full" email to this stage.
- Stage 2b's plan (`2026-12-05-paddle-billing-stage-2b.md`) holds the provider port and the webhook this stage builds on.
- Their rulings stand.

## Global Constraints

- **Branches.**
  - Use `feature/missed-payments` in heimdall-api (it holds this plan), heimdall-ui and heimdall-docs.
  - Pull requests go into `develop`; heimdall-docs goes into `main`.
  - Merge only with the owner's approval.
  - No yggdrasil change: the new API variable passes through heimdall-api's own `docker-compose.yml`.
- **Commits.**
  - Lowercase Conventional Commits.
  - Subject at most 50 characters; body wrapped at 72, saying why.
  - No attribution lines.
- **Tests.**
  - Write the test first. Names follow `GivenX_WhenY_ThenZ`.
  - API unit tests are `[UnitFact]`. Functional tests are `[FunctionalFact]`, in `[Collection(nameof(FunctionalCollection))]` classes that take `PostgresFixture db`.
  - The pass's tests dispatch `RunCustomerBillingCommand` through the mediator with a `FakeTimeProvider`, and never wait for the hosted service.
  - Billing tests use `FakeBillingProvider` and `BillingTestSettings.Enabled`, as in 2b. No test reaches a provider or Hermes.
  - Run functional tests one class at a time: `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~<Class>"`.
  - Before the pull request, run CI's three shards under Release, one at a time.
- **Provider isolation.**
  - `BillingProviderIsolationTests` and the UI's isolation test stay green.
  - Nothing outside `ArturRios.Heimdall.Billing.Paddle` names Paddle.
- **API conventions:**
  - Only `PublicId` goes on the wire.
  - Every write is registered with `AddAuditedCommandHandler`.
  - Each action passes `ToActionResult(statusMap: <X>MessageMap.StatusCodes)` and fails only with constants in that map.
  - Times are UTC and come from the injected `TimeProvider`. This includes `CustomerLimits`, which reads `DateTime.UtcNow` today: it takes `TimeProvider` in Task 3.
- **Status 402.** Shared has no constant for it. Add `public const int PaymentRequired = 402;` in `src/Application/ArturRios.Heimdall.Shared/Messages/BillingStatusCodes.cs`, and use it in the maps.
- **Settings** (neutral, read in `BillingOptions`):
  - `HEIMDALL_BILLING_GRACE_DAYS` (existing, default 14);
  - `HEIMDALL_BILLING_DELETION_DAYS` (new, default 90, a whole number from 1 to 365; any other value falls back to the default with a startup warning, as `GRACE_DAYS` does).
- **The pass:** `CustomerBillingService`, `PassName` `"customer-billing"`, every hour (`TimeSpan.FromHours(1)`), first tick one interval after start, as every `ScheduledPassService`. It runs whether billing is on or off.
- **Exact copy** (constant: text, status):

  | Constant | Text | Status |
  | --- | --- | --- |
  | `CustomerAccountMessages.AccountSuspended` | "This account is suspended." | 402 |
  | `CustomerAccountMessages.AppUnavailable` | "This app isn't available right now." | 402 |
  | `CustomerAccountMessages.ComplimentaryEnded` (changed) | "The free plan was ended. The account has its grace period to choose a plan." | 200 |

- **Emails** (`CustomerNoticeText`):
  - All are plain text, addressed to the account holder.
  - They start `Hello <name>,` followed by a blank line.
  - Dates are UTC, formatted `d MMMM yyyy` in the invariant culture (`22 December 2026`).
  - `<grace>` and `<deletion>` are the configured day counts.
  - `<action>` is "update your payment method" when the cause is `PaymentFailed`, otherwise "choose a plan".

  | Kind | Subject | Body after the greeting |
  | --- | --- | --- |
  | `GraceStarted`, `PaymentFailed` | Your payment didn't go through | "Your payment didn't go through. You have <grace> days to update it.\n\nUntil <GraceEndsAt>, your scopes keep working, but they take no new users and you can't create scopes. Sign in to Heimdall and open Billing to update your payment method." |
  | `GraceStarted`, `SubscriptionEnded` | Your subscription has ended | "Your subscription has ended. You have <grace> days to choose a plan.\n\nUntil <GraceEndsAt>, your scopes keep working, but they take no new users and you can't create scopes. Sign in to Heimdall and open Billing to choose a plan." |
  | `GraceStarted`, `GrantEnded` | Your free plan has ended | "Your free plan has ended. You have <grace> days to choose a plan.\n\nUntil <GraceEndsAt>, your scopes keep working, but they take no new users and you can't create scopes. Sign in to Heimdall and open Billing to choose a plan." |
  | `GraceSevenDaysLeft` / `GraceTwoDaysLeft` | 7 days left to keep your scopes working / 2 days left to keep your scopes working | "Your account has <n> days left before it is suspended, on <GraceEndsAt>. Once it is suspended, the apps using your scopes can't sign anyone in. Sign in to Heimdall and open Billing to <action>." |
  | `Suspended` | Your account is suspended | "Your account is suspended. Your data will be deleted on <DeletionDueAt>; pay before then to restore everything.\n\nUntil then, the apps using your scopes can't sign anyone in. You can still sign in to Heimdall to view, export and delete the people, Google users and applications in your scopes." |
  | `DeletionThirtyDaysLeft` / `DeletionSevenDaysLeft` | 30 days until your scopes are deleted / 7 days until your scopes are deleted | "Your account is still suspended. On <DeletionDueAt>, every scope it pays for will be deleted, with everyone and everything in it. Sign in to Heimdall and open Billing to choose a plan and restore everything." |
  | `ScopesDeleted` | Your scopes have been deleted | "Your scopes have been deleted.\n\nYour account was suspended on <SuspendedAt> and not paid within <deletion> days, so every scope it paid for was deleted with everything in it. Your own Heimdall account remains: you can choose a plan and start again." |
  | `PlanFull` | Your plan is full | "Your plan is full.\n\nYour scopes have <users> users, your plan's limit of <MaxUsers>, so the apps using them take no new users. Existing users can still sign in. Sign in to Heimdall and open Billing to choose a larger plan." |

- **Compatibility.**
  - UC-75's, UC-81's and the scope outputs gain fields, and heimdall-ui's generated models reject unknown keys. So the API and UI release together, API first.
  - Say so under `### Upgrading` in both CHANGELOGs.
- **CHANGELOG.** Add an entry under `[Unreleased]` in each repository.

## Rulings Taken While Planning

Each ruling is a call the spec leaves open, or a deviation from it. The executor must not reverse any of these silently.

1. **Why the grace started is stored.** `CustomerAccount.LapseCause` (`LapseCauses { PaymentFailed = 0, SubscriptionEnded = 1, GrantEnded = 2 }`, nullable) is set when grace starts, kept through suspension, and cleared with the lapse.
   - It picks the email's wording: the spec's day-0 copy says "payment didn't go through", which is wrong for a customer who canceled, and it asks for a free-account wording.
   - The webhook sets `PaymentFailed` for a *past due* state and `SubscriptionEnded` for an *ended* one; the end of a grant sets `GrantEnded`.
2. **A grant's end starts grace** (§6.6, replacing 2a's rulings 3 and 4). For both `DELETE …/complimentary` and the pass finding `ComplimentaryUntil ≤ now`:
   - the account becomes `PastDue` with `LapseCause = GrantEnded`;
   - it keeps its `PlanId`, so its usage still reads against the limits, and `IsComplimentary` and `ComplimentaryUntil` are cleared.
   - The pass dates the grace from when it runs, not from `ComplimentaryUntil`. A run is at most an hour late, and a grant that lapsed under 2a, which had no grace, still gets a whole grace period instead of being suspended on the first run.
   - Until the pass runs (at most an hour), `EffectiveStatusAt` reads such an account as `PastDue`, not `NoPlan`, and the limits answer `PaymentOverdue`.
3. **Granting restores.** A grant (UC-80 `PUT`) on a `PastDue` or `Suspended` account makes it `Active` and clears the lapse, as paying does. An *active* subscription event clears the lapse too (§6.5 "Paying before deletion").
4. **Suspension cancels first, then writes** (§6.3):
   - When the account has a subscription at the configured provider, the pass calls `CancelSubscriptionAsync`.
   - Only on `Ok` does it lock the account, re-read it, and suspend it if it is still `PastDue` with `GraceEndsAt ≤ now`. It clears `BillingSubscriptionId` itself, since the provider has ended it.
   - On any other outcome, including billing off, the account stays `PastDue`, and the run reports a failure (logged at Error with `SCHEDULED_PASS_FAILED`) so the operator sees it. The next run retries.
   - A subscription held at a provider no longer configured doesn't stop the suspension: the operator cancels it there (FR-BI-18).
5. **Nothing billed, nothing to suspend.** When grace ends on an account billed for no scope, live or logically deleted, the pass returns it to `NoPlan` instead of suspending it, and sends no email. Suspension protects nothing there, and "your data will be deleted" would be untrue.
6. **Reminders: only the most urgent is sent.**
   - The grace stage has three notices: `GraceStarted` (due when grace starts), `GraceSevenDaysLeft` (due 7 days before `GraceEndsAt`) and `GraceTwoDaysLeft` (due 2 days before).
   - The suspension stage has three: `Suspended`, `DeletionThirtyDaysLeft` and `DeletionSevenDaysLeft`.
   - Each run sends, per account, only the latest notice already due in its stage, so a pass that was down sends one email, not a burst. The earlier ones are never sent.
   - A reminder whose offset is at least the stage's length (a grace of 7 days or less has no seven-days-left reminder) is never due.
   - `CycleKey` is `GraceEndsAt` for the grace stage and `SuspendedAt` for the suspension stage.
7. **The deletion** (`DeletionDueAt ≤ now`, account still `Suspended` under the lock) hard-deletes every scope billed to the account, live or logically deleted, through `ScopePurge`, then returns the account to `NoPlan`.
   - This includes scopes that co-owners still own (§6.5: "every billed scope").
   - The `ScopesDeleted` notice is recorded in the same transaction, keyed by the old `SuspendedAt`, and sent after the commit.
   - Locks are taken scopes first, then the account row: the order UC-05 takes them, so the two never deadlock.
8. **"Your plan is full"** (§6.4) is sent by the pass, not on the sign-up path, so a sign-up never waits on an email.
   - It goes to an `Active` account whose users are at or past `MaxUsers`, once per billing period.
   - Its `CycleKey` is `CurrentPeriodEndsAt`, or, without one (a free grant), the first instant of the current UTC month.
9. **Batches.** Each step of a run takes at most 100 accounts, oldest due first. An account whose step fails is skipped and retried next run. The other accounts' work stays committed.
10. **Emails go only to a live holder.** A holderless account, or one whose holder is logically deleted, still moves between states but gets no email.
11. **Who a suspended scope refuses** (§6.5):

    | Caller | Read | Delete | Change |
    | --- | --- | --- | --- |
    | System Admin | yes | yes | yes |
    | The paying account's holder (an owner) | yes | yes | `402 AccountSuspended` |
    | Any other owner | `402 AccountSuspended` | `402 AccountSuspended` | `402 AccountSuspended` |
    | Not an owner | as today (`403`/`404`) | as today | as today |

    System Admins are not refused: they are the operator, not the tenant. Unbilled scopes and scopes of accounts in any other status are untouched.
12. **End users and apps are told the app is unavailable.**
    - Password sign-in (UC-11) and Google sign-in (UC-25) of a `User` or Google user whose scope is suspended answer `402 AppUnavailable`, with no word of billing.
    - So does an application token request (UC-56) for an application in a suspended scope.
    - §6.4 keeps billing out of what anonymous callers see, and "This account is suspended" would read to an end user as their own account.
    - The token check (UC-57) answers the token as inactive.
    - Registration keeps its existing `403` "This app isn't accepting new accounts right now", since a suspended account is not in force.
13. **Tokens already issued are not revoked.** An access token issued before the suspension works until it expires: apps validate offline. The Threat Model records this as accepted, bounded by the token lifetime.
14. **Owned-scope claims.** A Scope Admin's token leaves out the scopes billed to a suspended account unless they hold that account. A co-owner left with no scope falls under AF-11e, and a holder may always sign in (FR-BI-12).
15. **`CustomerNotice` lives as long as its account** (`ON DELETE CASCADE`). It holds no personal data beyond the account link, so it needs no purge of its own; the Data Retention Schedule says so.
16. **Outputs.**
    - UC-75 and UC-81 gain `suspendedAt`, `deletionDueAt` and `lapseCause` (`paymentFailed`, `subscriptionEnded`, `grantEnded`, or null).
    - The scope output gains `customerAccountSuspended`, beside 2a's `customerAccountFrozen`.
17. **Privacy notice 1.7.** It states that a customer's scopes and everything in them are deleted 90 days after suspension. `LegalBasisRecorder.CurrentPrivacyNoticeVersion` becomes `"1.7"`, and heimdall-ui bundles it.

## Review Focus

1. **Paying, or a grant, during suspension restores everything at once, and the deletion never runs on a restored account.** The pass re-reads under the lock before each transition. Pinned in Tasks 2, 3 and 7.
2. **A payment recovered while the pass suspends.** An *active* event applied between the cancel call and the locked write leaves the account `Active`. Pinned in Task 6 (`GivenTheAccountWasRestoredAfterTheCancel_WhenTheSuspensionIsWritten_ThenItStaysActive`).
3. **Two instances run the pass at once.** Each email is sent once, and each suspension and deletion happens once. Pinned in Tasks 5, 6 and 7.
4. **What a suspended scope refuses, and to whom** (ruling 11):
   - the holder reads and deletes but can't change;
   - a co-owner is refused everything there;
   - a System Admin is not refused;
   - other scopes are untouched.

   Pinned in Tasks 9, 10 and 11.
5. **The provider is down or billing is off when grace ends.** The account is never suspended without a successful cancel, and the run reports the failure. Pinned in Task 6.
6. **A pass that was down for days, or short configured periods.** One email per stage, never a burst; no reminder for a stage shorter than its offset. Pinned in Task 6.

---

## heimdall-api

### Task 1: Requirements and data-protection documents

**Files:**
- Modify `docs/requirements/Use Case Specification Document.md`, in the existing format:
  - **UC-79:** an *active* event clears a running grace or suspension; *past due* and *ended* record the cause (ruling 1).
  - **UC-80:** ending a grant starts grace; a grant restores a `PastDue` or `Suspended` account (rulings 2 and 3).
  - **UC-75 and UC-81:** the new fields.
  - **402 alternative flows** for ruling 11: UC-01, UC-03, UC-04, and every scope-scoped use case Task 9's table lists.
  - **Sign-in and tokens:** UC-11, UC-25, UC-56 and UC-57 for ruling 12; UC-11's AF-11e for ruling 14.
  - Update the overview and §3's traceability.
- Modify `docs/requirements/System Requirements Document.md`:
  - **New requirements:**
    - FR-BI-20, the billing pass and its notices (the email table above, rulings 6, 8, 9 and 10);
    - FR-BI-21, suspension (rulings 4 and 5);
    - FR-BI-22, what a suspended account refuses (rulings 11 to 14);
    - FR-BI-23, the deletion (ruling 7);
    - FR-BI-24, a grant's end (ruling 2).
  - **Amended requirements:**
    - FR-BI-02: the statuses and what a lapsed grant reads as;
    - FR-BI-05 and FR-BI-06: `AccountSuspended` to an owner;
    - FR-BI-09;
    - FR-BI-10;
    - FR-BI-17: the cause, and clearing the lapse;
    - FR-BI-19: (h) cancel a subscription at once;
    - §1's billing paragraph, which says stage 2c "comes later".
  - Update the data model, the endpoint table and the authorization matrix.
- Modify `docs/requirements/Operations & Infrastructure Document.md`:
  - `HEIMDALL_BILLING_DELETION_DAYS`;
  - the `customer-billing` pass;
  - runbook rows: a failed cancel (`SCHEDULED_PASS_FAILED customer-billing`), a customer who paid in the seconds before the cancel (refund them at the provider), restoring a suspended account by grant;
  - the owner's prerequisite: the provider's payment-retry period of at least `HEIMDALL_BILLING_GRACE_DAYS`.
- Modify `docs/requirements/Threat Model Document.md`:
  - suspension bypass through tokens already issued (ruling 13);
  - a forged *active* event can't lift a suspension, because 2b's proof still holds;
  - the email channel.
- Modify the data-protection documents:
  - `Privacy Notice.md` 1.7 (ruling 17);
  - `Data Retention Schedule Document.md`: `CustomerNotice` (ruling 15), and the 90-day deletion;
  - `Data Protection Document.md`'s record of processing: the notices;
  - `Data Protection Impact Assessment.md`;
  - `Data Processing Agreement.md` §9: the deletion after suspension, and what the customer keeps meanwhile.

- [ ] **Step 1:** Write the documents, matching this plan word for word where the copy is fixed.
- [ ] **Step 2:** Run `git diff --check`. Expected: no output.
- [ ] **Step 3:** Commit: `docs: specify missed payments (stage 2c)`.

### Task 2: Schema and the lapse states

**Files:**
- Create in `src/Domain/ArturRios.Heimdall.Domain/`:
  - `Enums/LapseCauses.cs`;
  - `Enums/CustomerNoticeKinds.cs`;
  - `Entities/CustomerNotice.cs`.
- Create `src/Infrastructure/ArturRios.Heimdall.Data/EntityMaps/CustomerNoticeDbMap.cs`.
- Modify:
  - `CustomerAccount.cs` and its DbMap;
  - `AppDbContext.cs`;
  - `BillingOptions.cs` (`DeletionPeriod`);
  - `LegalBasisRecorder.CurrentPrivacyNoticeVersion` to `"1.7"`;
  - `docker-compose.yml`, `Environments/.env` and `docker/*.env.example`: `HEIMDALL_BILLING_DELETION_DAYS: ${HEIMDALL_BILLING_DELETION_DAYS:-}`.
- Create the migration `AddMissedPayments` via `scripts/migrations.py`.
- Test:
  - `tests/Domain/ArturRios.Heimdall.Domain.Tests/CustomerAccountLapseTests.cs` (unit);
  - extend `CustomerAccountSubscriptionTests`;
  - `BillingOptionsTests`;
  - `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/CustomerNoticeSchemaTests.cs` (functional).

**Interfaces:**
- Produces:
  - `enum LapseCauses { PaymentFailed = 0, SubscriptionEnded = 1, GrantEnded = 2 }`.
  - `enum CustomerNoticeKinds { GraceStarted = 0, GraceSevenDaysLeft = 1, GraceTwoDaysLeft = 2, Suspended = 3, DeletionThirtyDaysLeft = 4, DeletionSevenDaysLeft = 5, ScopesDeleted = 6, PlanFull = 7 }`.
  - `CustomerAccount` gains `DateTime? SuspendedAt`, `DateTime? DeletionDueAt` and `LapseCauses? LapseCause`, and these methods:
    - `void StartGrace(DateTime start, TimeSpan grace, LapseCauses cause)`:
      - `Status = PastDue`;
      - `GraceEndsAt ??= start + grace`;
      - `LapseCause ??= cause`.
    - `void Suspend(DateTime now, TimeSpan deletion)`:
      - `Status = Suspended`;
      - `SuspendedAt = now`, `DeletionDueAt = now + deletion`;
      - `GraceEndsAt = null`, `BillingSubscriptionId = null`, `BillingCycle = null`.
    - `void ReturnToNoPlan()`:
      - `Status = NoPlan`;
      - `PlanId`, `BillingCycle` and `CurrentPeriodEndsAt` become null;
      - `IsComplimentary = false`, `ComplimentaryUntil = null`;
      - then `ClearLapse()`.
      - `BillingCustomerId` is kept, so the portal still shows invoices.
    - `void ClearLapse()`: `GraceEndsAt`, `SuspendedAt`, `DeletionDueAt` and `LapseCause` become null.
    - `void EndGrant(DateTime start, TimeSpan grace)`:
      - `IsComplimentary = false`, `ComplimentaryUntil = null`;
      - then `StartGrace(start, grace, GrantEnded)`.
  - `ApplySubscription` changes:
    - *Active* calls `ClearLapse()`;
    - *PastDue* goes through `StartGrace(now, grace, PaymentFailed)`;
    - *Ended* on an `Active` account goes through `StartGrace(now, grace, SubscriptionEnded)`.
  - `EffectiveStatusAt(now)` answers `PastDue` for an `Active` account on a free grant whose `ComplimentaryUntil ≤ now`. Everything else that is `Active` but not in force reads `NoPlan`, as before.
  - `CustomerNotice`:
    - `long Id`, `long CustomerAccountId` (FK `ON DELETE CASCADE`);
    - `CustomerNoticeKinds Kind`, `DateTime CycleKey`, `DateTime SentAt`;
    - unique on `(customer_account_id, kind, cycle_key)`.
  - `BillingOptions.DeletionPeriod : TimeSpan`, from `HEIMDALL_BILLING_DELETION_DAYS` (Global Constraints), with its variable constant `DeletionDaysVariable`.

- [ ] **Step 1: Write the failing unit tests:**
  - `GivenActive_WhenGraceStarts_ThenPastDueWithGraceAndCause`;
  - `GivenPastDueWithGrace_WhenGraceStartsAgain_ThenGraceAndCauseAreKept`;
  - `GivenPastDue_WhenSuspended_ThenDeletionDueAfterTheDeletionPeriodAndGraceCleared`;
  - `GivenSuspended_WhenReturnedToNoPlan_ThenPlanAndLapseClearedAndCustomerIdKept`;
  - `GivenAGrant_WhenEnded_ThenPastDueWithGrantEndedAndThePlanKept`;
  - `GivenSuspended_WhenAnActiveSubscriptionIsApplied_ThenActiveAndTheLapseIsCleared`;
  - `GivenActive_WhenPastDueIsApplied_ThenTheCauseIsPaymentFailed`;
  - `GivenActivePaid_WhenEndedIsApplied_ThenTheCauseIsSubscriptionEnded`;
  - `GivenSuspended_WhenPastDueIsApplied_ThenNothingChanges`;
  - `GivenALapsedGrant_WhenTheEffectiveStatusIsRead_ThenPastDue`.

  In `BillingOptionsTests`:
  - `GivenNoDeletionDays_WhenRead_ThenNinetyDays`;
  - `GivenDeletionDaysOutOfRange_WhenRead_ThenTheDefaultWithAWarning`.
- [ ] **Step 2: Write the failing functional tests:**
  - `GivenANotice_WhenTheSameAccountKindAndCycleAreInsertedAgain_ThenItFails`;
  - `GivenAnAccountWithNotices_WhenTheAccountIsDeleted_ThenItsNoticesGo`.
- [ ] **Step 3: Run them.** Expected: they fail to compile.
- [ ] **Step 4: Implement.**
- [ ] **Step 5: Run** these classes, then `CustomerAccountSchemaTests`, `CustomerAccountMigrationTests`, the tests pinning the notice version (`grep -rl CurrentPrivacyNoticeVersion tests`) and `BillingWebhookTests`. Expected: all pass.
- [ ] **Step 6: Commit:** `feat: add lapse states and customer notices`.

### Task 3: Grants, limits and the suspended messages

**Files:**
- Modify:
  - `EndComplimentaryPlanCommandHandler` (ruling 2: `EndGrant(now, grace)`);
  - `GrantComplimentaryPlanCommandHandler` (ruling 3: `ClearLapse()`);
  - `CustomerLimits` and `ICustomerLimits`;
  - `CustomerAccountMessages`;
  - create `BillingStatusCodes`;
  - `PersonMessageMap`, `ScopeMessageMap` and `CustomerAccountMessageMap`.
- Test, extending: `CustomerLimitsTests`, the UC-80 tests (`grep -rl ComplimentaryEnded tests`), and the UC-01 and UC-06 owner-limit tests (`grep -rl PaymentOverdue tests`).

**Interfaces:**
- Produces:
  - `LimitRefusal.Suspended`.
  - `CustomerLimits` takes `TimeProvider` and judges by `EffectiveStatusAt(now)`:
    - `PastDue`, including a lapsed grant, gives `PaymentOverdue`;
    - `Suspended` gives `Suspended`;
    - anything else not in force gives `NotActive`.
  - `OwnerMessage(Suspended)` is `AccountSuspended`.
  - `AccountSuspended` and `AppUnavailable` are 402 in every map that a later task uses them in (this task: `PersonMessageMap` and `ScopeMessageMap`).
  - The anonymous refusals keep their 403 copy.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAGrant_WhenASystemAdminEndsIt_ThenPastDueWithGraceAndTheNewMessage`;
  - `GivenASuspendedAccount_WhenGranted_ThenActiveAndTheLapseCleared`;
  - `GivenALapsedGrant_WhenChecked_ThenPaymentOverdue`;
  - `GivenSuspended_WhenTheOwnerCreatesAUser_Then402AccountSuspended`;
  - `GivenSuspended_WhenTheCustomerCreatesAScope_Then402AccountSuspended`;
  - `GivenSuspended_WhenAnonymousRegisters_Then403WithTheGenericCopy`.
- [ ] **Step 2: Run** each class. Expected: the new tests fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** each touched class. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: end grants into grace, refuse when suspended`.

### Task 4: Cancel a subscription at the provider

**Files:**
- Modify:
  - `IBillingProvider`;
  - `NullBillingProvider`;
  - the Paddle provider (`PaddleBillingProvider` and its client);
  - the test double `FakeBillingProvider`.
- Test: the Paddle client tests (`grep -rl ChangePlanAsync tests/*/*/Billing/Paddle`), and `NullBillingProviderTests` if it exists, else the class testing the null provider.

**Interfaces:**
- Produces:
  - `Task<BillingResult<bool>> IBillingProvider.CancelSubscriptionAsync(string subscriptionId, CancellationToken ct)`: cancels at once, so the provider takes no further payment.
  - Paddle: `POST /subscriptions/{id}/cancel` `{"effective_from":"immediately"}`, classified as every Paddle call is:
    - 2xx is `Ok`;
    - 4xx is `Rejected` with its code;
    - 5xx, a timeout or a network failure is `Unavailable`.
  - **Paddle's "already canceled" error is `Ok`.** Find its code in Paddle's error reference (developer.paddle.com, "errors", the subscriptions section). If no code says it, leave every 4xx `Rejected`, and record that ruling in the ledger.
  - `NullBillingProvider` answers `Unavailable`.
  - `FakeBillingProvider`:
    - records the ids it was asked to cancel in `CanceledSubscriptions`;
    - answers `CancelSubscriptionResult` (default `Ok`);
    - runs `WhileCancellingSubscription` (`Func<Task>?`) before answering, like 2b's `WhileCreatingCheckout`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenASubscription_WhenCanceled_ThenPaddleIsAskedToCancelImmediately` (asserts the method, path and body);
  - `GivenPaddleAnswers5xx_WhenCanceling_ThenUnavailable`;
  - `GivenPaddleRejects_WhenCanceling_ThenRejectedWithItsCode`;
  - `GivenAnAlreadyCanceledSubscription_WhenCanceling_ThenOk` (only if the code exists);
  - `GivenBillingOff_WhenCanceling_ThenUnavailable`.
- [ ] **Step 2: Run them.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** those classes and `BillingProviderIsolationTests`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: cancel subscriptions at the provider`.

### Task 5: Customer notices: record once, word, send

**Files:**
- Create:
  - `src/Domain/ArturRios.Heimdall.Domain/Persistence/ICustomerNotices.cs`;
  - `src/Infrastructure/ArturRios.Heimdall.Data/Persistence/CustomerNotices.cs`;
  - `src/Application/ArturRios.Heimdall.Command/Services/ICustomerNoticeSender.cs`;
  - `src/Application/ArturRios.Heimdall.Command/Services/CustomerNoticeText.cs`;
  - `src/Presentation/ArturRios.Heimdall.WebApi/Email/MailgunCustomerNoticeSender.cs` and `LoggingCustomerNoticeSender.cs`.
- Modify `EmailRegistrationExtensions.AddEmailSenders`: register both senders, beside the other pairs; register `ICustomerNotices` where the other persistence services are.
- Test:
  - `CustomerNoticeTextTests` (unit);
  - `CustomerNoticesTests` (functional);
  - `MailgunCustomerNoticeSenderTests` (unit, over a stub `IEmailService`, as the other Mailgun sender tests are).

**Interfaces:**
- Produces:
  - `Task<bool> ICustomerNotices.TryRecordAsync(long customerAccountId, CustomerNoticeKinds kind, DateTime cycleKey, DateTime sentAt)`:
    - one `INSERT … ON CONFLICT (customer_account_id, kind, cycle_key) DO NOTHING`;
    - true when it took a row;
    - it joins the caller's transaction when one is open.
  - `sealed record CustomerNoticeContent(CustomerNoticeKinds Kind, string HolderName, LapseCauses? Cause, DateTime? Date, int? Users, int? MaxUsers)`.
    - `Date` is `GraceEndsAt`, `DeletionDueAt` or `SuspendedAt`, by kind.
  - `static (string Subject, string Body) CustomerNoticeText.Compose(CustomerNoticeContent content, BillingOptions options)`: the email table, word for word.
  - `Task<bool> ICustomerNoticeSender.SendAsync(string email, CustomerNoticeContent content)`. The Mailgun sender logs a failure at Error with `LogSafeEmail.Reference` and answers false, as `MailgunRestrictionLiftNotifier` does.

- [ ] **Step 1: Write the failing tests:**
  - one `CustomerNoticeTextTests` case per row of the email table, asserting the subject and the whole body:
    - `GivenGraceStartedForAFailedPayment_WhenComposed_ThenTheSpecsDayZeroCopy`;
    - `…ForAnEndedSubscription…`;
    - `…ForAnEndedGrant…`;
    - `GivenAGraceReminder_WhenComposed_ThenTheDaysLeftAndTheAction`, two cases;
    - `GivenSuspended…`;
    - `GivenADeletionReminder…`, two cases;
    - `GivenScopesDeleted…`;
    - `GivenPlanFull…`;
  - `GivenAGraceOfTenDays_WhenComposed_ThenTheCopySaysTenDays`;
  - `GivenANotice_WhenRecordedTwice_ThenOnlyTheFirstTakes`;
  - `GivenTwoRecordsAtOnce_WhenRacing_ThenExactlyOneTakes`, with two DI scopes and `Task.WhenAll`;
  - `GivenHermesRefuses_WhenSending_ThenFalseAndTheAddressIsNotLogged`.
- [ ] **Step 2: Run them.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the three classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: record and send customer notices`.

### Task 6: The pass, part 1: grants, grace and suspension

**Files:**
- Create:
  - `src/Application/ArturRios.Heimdall.Command/Input/RunCustomerBillingCommand.cs`;
  - `Handlers/RunCustomerBillingCommandHandler.cs`;
  - `Output/RunCustomerBillingCommandOutput.cs`.
- Modify `IInvariantLocks` and its implementation: `LockCustomerAccountAsync`.
- Register the handler with `AddAuditedCommandHandler` in `AddBilling`.
- Test: `RunCustomerBillingTests.cs` (functional).

**Interfaces:**
- Consumes: Task 2's methods and options, Task 4's `CancelSubscriptionAsync`, Task 5's `ICustomerNotices`, `ICustomerNoticeSender` and `CustomerNoticeText`.
- Produces:
  - `Task IInvariantLocks.LockCustomerAccountAsync(long customerAccountId)`: `SELECT … FOR UPDATE` on the account row; it throws without an open transaction, as `LockAsync` does.
  - `RunCustomerBillingCommand` has no input.
  - `RunCustomerBillingCommandOutput` implements `IAuditedSideEffects`, with one `CustomerAccountAuditActions.StatusChanged(from, to)` entry per transition, each targeting its account. It carries these counts:
    - `GrantsEnded`, `Suspended`, `ReturnedToNoPlan`;
    - `ScopesDeleted` and `AccountsDeleted` (Task 7);
    - `NoticesSent`, `NoticeFailures`, `CancelFailures`.
  - The handler answers failure, with the output still set, when `CancelFailures > 0` or a step threw for some account. The other accounts' work stays committed (ruling 9).
  - It runs these steps, in order, each on at most 100 accounts, oldest due first:
    1. **Grants ended:** `Active`, `IsComplimentary`, `ComplimentaryUntil ≤ now` → `EndGrant(now, grace)` (ruling 2).
    2. **Grace ended:** `PastDue`, `GraceEndsAt ≤ now` → ruling 4, then ruling 5's `NoPlan` when nothing is billed.
    3. Task 7's deletion.
    4. **Grace notices:** `PastDue` accounts → ruling 6.
    5. Task 7's suspension notices and the "plan is full" email.
  - Every transition runs in its own transaction: `LockCustomerAccountAsync`, re-read, re-check the step's condition, change, save.
  - A notice is recorded with `TryRecordAsync` and sent only when that took a row. A failed send counts in `NoticeFailures` and is not retried: the notice stays recorded, as the spec's "recorded first" means.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAGrantThatEndedLongAgo_WhenThePassRuns_ThenPastDueWithAWholeGraceFromNow`;
  - `GivenPastDueWithGraceEnded_WhenThePassRuns_ThenTheSubscriptionIsCanceledAndTheAccountSuspended`;
  - `GivenSuspended_WhenRead_ThenDeletionIsDueNinetyDaysLater`;
  - `GivenTheProviderUnavailable_WhenGraceEnds_ThenStillPastDueAndTheRunFails`;
  - `GivenBillingOff_WhenGraceEndsWithASubscription_ThenStillPastDue`;
  - `GivenASubscriptionAtAnotherProvider_WhenGraceEnds_ThenSuspendedWithoutACancel`;
  - `GivenNoBilledScope_WhenGraceEnds_ThenNoPlanAndNoEmail`;
  - `GivenTheAccountWasRestoredAfterTheCancel_WhenTheSuspensionIsWritten_ThenItStaysActive`: `WhileCancellingSubscription` applies an *active* event through the webhook;
  - `GivenGraceJustStarted_WhenThePassRuns_ThenTheDayZeroEmailIsSentOnce`, with two runs;
  - `GivenThePassWasDownUntilTwoDaysLeft_WhenItRuns_ThenOnlyTheTwoDaysLeftEmailIsSent`;
  - `GivenAGraceOfFiveDays_WhenThePassRuns_ThenNoSevenDaysLeftEmailIsEverSent`;
  - `GivenTwoRunsAtOnce_WhenGraceEnds_ThenOneCancelOneSuspensionAndOneEmail`;
  - `GivenAHolderlessAccount_WhenGraceEnds_ThenItMovesWithoutAnEmail`;
  - `GivenATransition_WhenAudited_ThenAStatusChangedEntryTargetsTheAccount`.
- [ ] **Step 2: Run the class.** Expected: it fails.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class, then `BillingWebhookTests`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: run grace and suspension in a pass`.

### Task 7: The pass, part 2: deletion and the "plan is full" email

**Files:**
- Modify:
  - `RunCustomerBillingCommandHandler`;
  - `ICustomerScopeCascade` and `CustomerScopeCascade`.
- Test: extend `RunCustomerBillingTests`.

**Interfaces:**
- Produces:
  - `Task<ScopePurgeTotals> ICustomerScopeCascade.PurgeBilledScopesAsync(long customerAccountId)`:
    - locks every scope billed to the account, live or logically deleted (`IInvariantLocks.LockAsync`), and purges each through `ScopePurge`;
    - answers `sealed record ScopePurgeTotals(int Scopes, int Users, int GoogleUsers, int Applications, IReadOnlyList<string> Errors)`;
    - runs inside the caller's transaction.
  - **Step 3, deletion:** `Suspended`, `DeletionDueAt ≤ now`.
    1. In one transaction: `PurgeBilledScopesAsync`, then `LockCustomerAccountAsync`, re-read, re-check.
    2. Record the `ScopesDeleted` notice keyed by the old `SuspendedAt`.
    3. `ReturnToNoPlan()`, save, commit.
    4. Send the email after the commit (ruling 7).
    5. Purge errors roll the account's transaction back and fail the run.
  - **Step 5, notices:**
    - `Suspended` accounts → ruling 6's suspension stage;
    - `Active` accounts at or past `MaxUsers` → `PlanFull` (ruling 8), with the usage from `ICustomerLimits.UsageAsync`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenDeletionDue_WhenThePassRuns_ThenEveryBilledScopeIsDeletedAndTheAccountIsNoPlan`, including a logically deleted scope and a co-owned one, with their members gone and tombstoned;
  - `GivenDeletionDue_WhenThePassRuns_ThenTheHolderAndTheAccountRemainAndTheEmailIsSent`;
  - `GivenDeletionDue_WhenTheAccountWasRestoredFirst_ThenNothingIsDeleted`;
  - `GivenAnUnbilledScopeAndAnotherAccountsScope_WhenTheDeletionRuns_ThenBothRemain`;
  - `GivenTwoRunsAtOnce_WhenDeletionIsDue_ThenTheScopesAreDeletedOnceAndOneEmail`;
  - `GivenSuspendedForSixtyDays_WhenThePassRuns_ThenTheThirtyDaysLeftEmailIsSent`;
  - `GivenAFullPlan_WhenThePassRunsTwiceInAPeriod_ThenOnePlanFullEmail`;
  - `GivenAFullPlan_WhenTheNextPeriodStarts_ThenAnotherPlanFullEmail`;
  - `GivenAFreeAccountWithAFullPlan_WhenTheMonthTurns_ThenAnotherPlanFullEmail`.
- [ ] **Step 2: Run the class.** Expected: the new tests fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class, then `HardDeleteScopeTests` (`grep -rl ScopeHardDeletedSuccessfully tests`) and `CustomerScopeCascadeTests`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: delete suspended scopes, warn of full plans`.

### Task 8: The hourly service

**Files:**
- Create `src/Presentation/ArturRios.Heimdall.WebApi/Billing/CustomerBillingService.cs`, a `ScheduledPassService`, modelled on `IdentityAnonymisationService`.
- Register it in `BillingRegistrationExtensions.AddBilling`, with `AddHostedService`.
- Test: `CustomerBillingServiceTests.cs` (unit), as the other passes' service tests are (`grep -rl IdentityAnonymisationService tests`).

**Interfaces:**
- `PassName` is `"customer-billing"`, with an interval of one hour.
- `StartupDescription`: `"Customer billing scheduled every 01:00:00, with a grace period of <n> days and deletion <n> days after suspension"`.
- `RunAsync`:
  - dispatches `RunCustomerBillingCommand`;
  - answers `ScheduledPassResult.Quiet` when every count is 0;
  - else a summary naming every count;
  - a failed result is reported failed, with its counts.

- [ ] **Step 1: Write the failing tests:**
  - `GivenNothingToDo_WhenRun_ThenQuiet`;
  - `GivenTransitions_WhenRun_ThenTheSummaryNamesTheCounts`;
  - `GivenACancelFailure_WhenRun_ThenFailed`;
  - `GivenTheHost_WhenBuilt_ThenTheServiceIsRegistered`, with billing on and off.
- [ ] **Step 2: Run them.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: schedule the customer billing pass`.

### Task 9: Scope access by intent: commands

**Files:**
- Modify:
  - `src/Application/ArturRios.Heimdall.Shared/Services/IScopeOwnershipChecker.cs` and `ScopeOwnershipChecker.cs`;
  - `ApplicationManagementAccess`;
  - `PersonEmailAuthorization`;
  - every command handler that calls the checker (`grep -rln ActorMayManageScopeAsync src/Application/ArturRios.Heimdall.Command`);
  - their message maps.
- Test: `ScopeOwnershipCheckerTests` (functional), and one test per intent class below in the handlers' existing test classes.

**Interfaces:**
- Produces:
  - `enum ScopeIntents { Read, Change, Delete }`;
  - `enum ScopeAccess { Allowed, Denied, Suspended }`.
  - `Task<ScopeAccess> IScopeOwnershipChecker.CheckAsync(int actingRole, Guid actingPersonId, long scopeId, ScopeIntents intent, CancellationToken ct = default)` replaces `ActorMayManageScopeAsync`, which is removed, so the compiler finds every caller:
    - a System Admin is `Allowed`;
    - a non-owner is `Denied`;
    - an owner of a scope billed to a `Suspended` account is `Suspended`, unless they hold that account and the intent is `Read` or `Delete` (ruling 11);
    - otherwise `Allowed`.
  - `Denied` keeps each caller's current error; `Suspended` fails with `AccountSuspended`, 402 in the caller's map.
- The intents:

  | Intent | Handlers |
  | --- | --- |
  | `Delete` | DeleteApplication, DeleteGoogleUser, DeletePerson, DeleteScopePermission, DiscardPendingRegistration, RevokeRegistrationInvitation, WithdrawScopeOwnerInvitation, RevokeApplicationCredential |
  | `Change` | every other command calling the checker: AddScopeOwner, CreateApplication, CreateScopeOwner, CreateScopePermission, CreateUser, PromoteScopeUser, RemoveScopeOwner, SendPersonPasswordReset, SendPersonVerificationEmail, SendRegistrationInvitations, SetGoogleSignIn, SetScopeEmailLinks, SetScopeRegistrationMode, SetSelfRegistration, UpdateApplication, UpdatePerson, UpdateScopePermission, IssueApplicationCredential, and `PersonEmailAuthorization`'s callers |

  `ApplicationManagementAccess.ResolveAsync` takes the intent from its caller.

- [ ] **Step 1: Write the failing tests** in `ScopeOwnershipCheckerTests`, one per row and column of ruling 11's table:
  - `GivenASystemAdmin_WhenChangingASuspendedScope_ThenAllowed`;
  - `GivenTheHolder_WhenReadingOrDeletingInASuspendedScope_ThenAllowed`;
  - `GivenTheHolder_WhenChangingASuspendedScope_ThenSuspended`;
  - `GivenACoOwner_WhenReadingASuspendedScope_ThenSuspended`;
  - `GivenAnOwner_WhenChangingAPastDueAccountsScope_ThenAllowed`;
  - `GivenAnOwner_WhenChangingAnUnbilledScope_ThenAllowed`;
  - `GivenANonOwner_WhenAnyIntent_ThenDenied`.

  In the handlers' classes:
  - `GivenASuspendedScope_WhenTheHolderCreatesAnApplication_Then402`;
  - `GivenASuspendedScope_WhenTheHolderDeletesAPerson_ThenDeleted`;
  - `GivenASuspendedScope_WhenTheHolderUpdatesAPerson_Then402`;
  - `GivenASuspendedScope_WhenACoOwnerDeletesAnApplication_Then402`.
- [ ] **Step 2: Run them.** Expected: they fail to compile.
- [ ] **Step 3: Implement,** handler by handler, until the solution builds.
- [ ] **Step 4: Run** `ScopeOwnershipCheckerTests` and every functional class of a touched handler, one at a time. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: refuse changes to suspended scopes`.

### Task 10: Scope access by intent: reads and the scope's own use cases

**Files:**
- Modify:
  - every query handler that called the checker (all `Read`);
  - `GetScopeByIdQueryHandler` and any other scope read that checks ownership itself (`grep -rln "ScopeOwnerships" src/Application/ArturRios.Heimdall.Query/Handlers`);
  - `UpdateScopeCommandHandler` (`Change`);
  - `DeleteScopeCommandHandler` (`Delete`);
  - `AcceptScopeOwnerInvitationCommandHandler` (refuses `AccountSuspended` when the scope is suspended);
  - their maps.
  - `CreateScopeCommandHandler` already refuses through Task 3's limits.
- Test: the existing classes of those handlers.

**Interfaces:**
- Consumes: Task 9's `CheckAsync`.
- Scope listings stay as they are: a suspended scope is listed, flagged by Task 12's field.

- [ ] **Step 1: Write the failing tests:**
  - `GivenASuspendedScope_WhenTheHolderReadsItsPersons_ThenAnswered`;
  - `GivenASuspendedScope_WhenACoOwnerReadsItsPersons_Then402`;
  - `GivenASuspendedScope_WhenACoOwnerReadsTheScope_Then402`;
  - `GivenASuspendedScope_WhenTheHolderUpdatesIt_Then402`;
  - `GivenASuspendedScope_WhenTheHolderLogicallyDeletesIt_ThenDeleted`;
  - `GivenASuspendedScope_WhenAnInviteeAccepts_Then402`;
  - `GivenASuspendedScope_WhenListed_ThenItIsListed`.
- [ ] **Step 2: Run** each class. Expected: the new tests fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** each touched class, one at a time. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: refuse co-owners' reads of suspended scopes`.

### Task 11: Sign-in and tokens

**Files:**
- Modify:
  - `PersonAuthTokenService`;
  - `LoginCommandHandler` and `VerifyTwoFactorAuthCommandHandler` (both finish a login through it);
  - `GoogleSignInCommandHandler`;
  - `IssueApplicationTokenCommandHandler`;
  - `CheckApplicationTokenQueryHandler`;
  - `AuthMessageMap`, `GoogleUserMessageMap` and `ApplicationTokenMessageMap`.
- Test: the existing login, two-factor, Google sign-in, application token and token check classes.

**Interfaces:**
- Produces:
  - `enum TokenEligibility { Eligible, NotEligible, ScopeSuspended }`.
  - `TokenEligibility PersonAuthTokenService.BuildSubject(Person person, out AuthTokenSubject? subject)` replaces `TryBuildSubject`:
    - a `User` whose scope is billed to a `Suspended` account is `ScopeSuspended`;
    - a Scope Admin's owned scopes leave out those billed to a `Suspended` account unless the person holds that account (ruling 14);
    - an empty result falls under AF-11e as today.

    Callers load `ScopeMembership.Scope.CustomerAccount` and `ScopeOwnerships.Scope.CustomerAccount`.
  - `ScopeSuspended` is answered `402 AppUnavailable`, after the password (or Google token) is verified, so the answer reveals nothing to someone without the credentials.
  - A Google user whose scope is suspended gets `402 AppUnavailable`, and so does a new sign-up, before the limits are checked.
  - An application token for an application in a suspended scope gets `402 AppUnavailable`, after the credential is verified.
  - The token check answers inactive for such an application.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAUserInASuspendedScope_WhenSigningIn_Then402AppUnavailable`;
  - `GivenAUserInASuspendedScope_WhenTheWrongPasswordIsGiven_ThenTheUsual401`;
  - `GivenAUserInASuspendedScope_WhenTheSecondFactorChecksOut_Then402AppUnavailable`;
  - `GivenTheHolder_WhenSigningIn_ThenTheSuspendedScopesAreClaimed`;
  - `GivenACoOwnerWithAnotherScope_WhenSigningIn_ThenOnlyTheOtherScopeIsClaimed`;
  - `GivenACoOwnerWithOnlySuspendedScopes_WhenSigningIn_ThenAF11e`;
  - `GivenAGoogleUserInASuspendedScope_WhenSigningIn_Then402AppUnavailable`;
  - `GivenAnApplicationInASuspendedScope_WhenRequestingAToken_Then402AppUnavailable`;
  - `GivenATokenIssuedBeforeTheSuspension_WhenChecked_ThenInactive`;
  - `GivenAPastDueAccount_WhenItsUsersSignIn_ThenTheyAreServed`.
- [ ] **Step 2: Run** each class. Expected: the new tests fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** each touched class, one at a time. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: refuse suspended scopes' sign-ins and apps`.

### Task 12: Outputs

**Files:**
- Modify:
  - `CustomerAccountOutput`, `CustomerAccountViews` and `CustomerAccountOutputs` (ruling 16);
  - `ScopeOutput` and the projections that fill `CustomerAccountFrozen` (`grep -rln CustomerAccountFrozen src/Application`).
- Test: `CustomerAccountControllerTests` and the scope read tests that assert `customerAccountFrozen`.

**Interfaces:**
- Produces, on the wire:
  - UC-75 and UC-81: `suspendedAt`, `deletionDueAt`, `lapseCause` (camelCase, or null);
  - scopes: `customerAccountSuspended`, true when the paying account is `Suspended`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenASuspendedAccount_WhenRead_ThenSuspendedAtDeletionDueAtAndCauseAreAnswered`;
  - `GivenAPastDueAccount_WhenListed_ThenItsCauseIsAnswered`;
  - `GivenASuspendedScope_WhenReadByTheHolder_ThenCustomerAccountSuspendedIsTrue`.
- [ ] **Step 2: Run them.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: answer the lapse in account and scope reads`.

### Task 13: Contract, changelog and pull request

- [ ] **Step 1:** Run `python3 scripts/openapi.py`, then `--check`. Expected: up to date. Regenerate `error-responses.json` the way 2b did, if the documentation tests ask.
- [ ] **Step 2:** Add CHANGELOG `[Unreleased]`:
  - **Added:** the customer billing pass; suspension and deletion; the notices; `HEIMDALL_BILLING_DELETION_DAYS`; the new fields; the provider port's cancel.
  - **Changed:**
    - ending a grant starts a grace period;
    - granting restores a lapsed account;
    - `402` on suspended scopes;
    - privacy notice 1.7.
  - **`### Upgrading`:**
    - release with heimdall-ui, API first;
    - set the provider's payment-retry period to 14 days or more before relying on it;
    - accounts already `PastDue` enter the pass's schedule from its first run, and get the email for wherever they are in it;
    - a free grant that already lapsed starts a whole grace period at the first run, with its email.
- [ ] **Step 3:** Run, in order:
  1. `dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --exclude-diagnostics CS8618`;
  2. the unit tests;
  3. every functional class this plan touched, one at a time;
  4. CI's three shards under Release, one at a time.

  Expected: all pass, and coverage stays above 90%.
- [ ] **Step 4:** Run the final whole-branch review, then push and open the pull request into `develop`, with the owner's steps as commands. It ends with the Claude Code line.

## heimdall-ui

### Task 14: Client and models

**Files:**
- Modify:
  - `api/heimdall.json`, from heimdall-api's branch, regenerated with `dart run tool/generate_api_client.dart`;
  - `lib/features/customer_accounts/domain/customer_account.dart` and its repository mapping;
  - `lib/features/scopes/domain/scope.dart` and its mapping.
- Test: the repositories' existing tests.

**Interfaces:**
- Produces:
  - `CustomerAccount` gains:
    - `DateTime? suspendedAt` and `DateTime? deletionDueAt`;
    - `LapseCause? lapseCause`, with `enum LapseCause { paymentFailed, subscriptionEnded, grantEnded }`;
    - `bool get atUserLimit` (`maxUsers != null && users >= maxUsers`);
    - `bool get overScopeLimit` (`maxScopes != null && scopes > maxScopes`).
  - `Scope` gains `bool customerAccountSuspended`, carried by `withPrivacySettingsOf`.

- [ ] **Step 1:** Regenerate the client, then run `ci/api-client-drift.sh`. Expected: clean.
- [ ] **Step 2: Write the failing tests:**
  - `given a suspended account, when mapped, then the dates and cause are read`;
  - `given a suspended scope, when mapped, then customerAccountSuspended is true`.
- [ ] **Step 3: Implement.** Then run the tests. Expected: they pass.
- [ ] **Step 4: Commit:** `feat: read the account lapse and suspended scopes`.

### Task 15: The billing banner and Billing (UI-48)

**Files:**
- Create `lib/features/customer_accounts/presentation/billing_banner.dart`, shown in `AppShell` under `VerificationBanner`, for a session whose token carries `customerAccount`.
- Modify `billing_screen.dart`.
- Test: `test/features/customer_accounts/presentation/billing_banner_test.dart`, and `billing_screen_test.dart`.

**Interfaces:**
- Consumes: Task 14's fields, and the existing provider of the account (`my_customer_account.dart`).
- **The banner.** One message, chosen in this order of priority. Each has an **Open Billing** button to `/billing`, and dates use `formatDate`.

  | Condition | Text |
  | --- | --- |
  | `suspended` | "Your account is suspended: your apps can't sign anyone in. Your scopes will be deleted on <deletionDueAt>; choose a plan before then to restore everything." |
  | `pastDue`, `paymentFailed` | "Your payment didn't go through. Update it by <graceEndsAt> to keep your scopes working." |
  | `pastDue`, `subscriptionEnded` | "Your subscription has ended. Choose a plan by <graceEndsAt> to keep your scopes working." |
  | `pastDue`, `grantEnded` | "Your free plan has ended. Choose a plan by <graceEndsAt> to keep your scopes working." |
  | `active` and `overScopeLimit` | "Your account has more scopes than its plan allows. Choose a larger plan or delete a scope." |
  | `active` and `atUserLimit` | "Your plan is full: your apps take no new users. Choose a larger plan." |

  Nothing is shown otherwise, nor while the account loads or fails to load.
- **Billing.** A suspended account shows "Suspended since <suspendedAt>. Your scopes will be deleted on <deletionDueAt>." and the plan choice (checkout). A past-due account's existing line uses the cause's wording from the banner table.

- [ ] **Step 1: Write the failing widget tests:**
  - one per banner row;
  - `given an active account within its limits, then no banner`;
  - `given suspended and over a limit, then only the suspended banner`;
  - `given a suspended account, when Billing opens, then the deletion date and the plan choice show`.
- [ ] **Step 2: Run them.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the tests. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: warn of lapsed and full accounts`.

### Task 16: Suspended scopes in the scope screens

**Files:**
- Modify:
  - the scope detail screen and every screen reached from it that offers a create or edit action (persons, Google users, applications, credentials, permissions, owners, invitations, the scope's settings);
  - `lib/features/scopes/domain/scope.dart` (`bool get acceptsChanges => !customerAccountSuspended`).
- Test: the scope detail screen's tests, and one list screen's.

**Interfaces:**
- On a scope with `customerAccountSuspended`:
  - a notice at the top: "This scope's account is suspended. Its apps can't sign anyone in, and nothing in it can be created or changed.";
  - every create and edit action is hidden;
  - view, export and delete actions stay.
- A 402 answer anywhere (a co-owner opening the scope) shows the API's message through the existing failure handling. Check that a 402 reaches it as a failure with the message, not as a generic error.

- [ ] **Step 1: Write the failing widget tests:**
  - `given a suspended scope, then the notice shows and New person is hidden`;
  - `given a suspended scope, then Delete stays`;
  - `given a 402 on opening a scope, then the API's message shows`.
- [ ] **Step 2: Run them.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the tests. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: show suspended scopes as read-only`.

### Task 17: Documents, privacy notice, changelog and pull request

- [ ] **Step 1: Update the UI requirement documents:**
  - Use Case Specification: UI-48's banner and suspended state, and the scope screens' suspended state;
  - System Requirements and the traceability table.
- [ ] **Step 2:** Bundle privacy notice 1.7 the way 1.6 was bundled.
- [ ] **Step 3:** Add CHANGELOG `[Unreleased]`, with `### Upgrading`: requires heimdall-api with stage 2c, released first.
- [ ] **Step 4:** Run `ci/api-client-drift.sh`, `flutter analyze`, `dart format --set-exit-if-changed lib test`, the full `flutter test` and `ci/build-web.sh`. Expected: all pass.
- [ ] **Step 5:** Run the final whole-branch review, then push and open the pull request into `develop`, ending with the Claude Code line.

## heimdall-docs

### Task 18: The missed-payments flow

**Files:** create `content/en/docs/api/flows/missed-payments.md`, following `billing.md`:
- the timeline (the email table's moments, with the configured day counts);
- what a suspended account refuses, and to whom (ruling 11's table);
- paying or a grant restores;
- the deletion;
- the variables;
- the provider's retry period.

Link it from `flows/_index.md` and `billing.md`.

- [ ] **Step 1:** Write the page.
- [ ] **Step 2:** Run `hugo --minify`, then `python3 scripts/check_site.py --public public --build-log log`, then `rm -rf public`. Expected: no errors.
- [ ] **Step 3:** Commit `docs: add the missed-payments flow`, push, and open the pull request into `main`, held until the API release.

## The owner's steps (in the pull request bodies, as commands)

1. **In each Paddle dashboard (sandbox, then live):** Checkout settings → Payment retries: a retry period of 14 days or more (§8).
2. **Optional, on the Application Server, as `ygg`:** set `HEIMDALL_BILLING_DELETION_DAYS` only to change the default of 90. Leaving it unset keeps 90.
3. **Before deploying the API:** in UI-50 (System settings → Customer accounts), look for free plans that already ended. Each starts a grace period and gets an email at the first run: extend any you didn't mean to end.
