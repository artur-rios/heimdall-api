# Customer Accounts, Stage 1 (2a) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship stage 2a of the paid-service design: customer accounts without Paddle. Invited customers sign up as
Scope Admins holding a `CustomerAccount`, create and manage their own scopes within a plan's limits, and the owner
grants free plans, lists accounts and invites from the waiting list.

**Architecture:** heimdall-api gains `Plan` (seeded limits) and `CustomerAccount` tables, a nullable
`Scope.CustomerAccountId` (null = the owner's unbilled scope, never limited), a `Kind` and optional free-plan grant on
Heimdall registration invitations, and a `CustomerLimits` service consulted wherever a user or a scope is created in
a billed scope. heimdall-ui gains the customer sign-up page, a read-only Billing page, New scope for customers, the
invitation kind, Invite on the waiting list, and a Customer accounts screen.

**Tech Stack:** .NET 10, EF Core + PostgreSQL, FluentValidation, ArturRios.* libraries, xUnit + Testcontainers;
Flutter 3.50.1, Riverpod, go_router, mocktail, the generated `heimdall_api_client`.

**Spec:** `docs/superpowers/specs/2026-12-03-paid-service-design.md`: §6.1 to §6.6 and §6.7, limited to what §10
assigns to stage 2a. §5.2's waiting-list invite and `InvitedAt` are also built here.

## Global Constraints

- **Branches.** heimdall-api: `feature/customer-accounts`, which already holds the spec's §10. heimdall-ui: `feature/customer-accounts`. heimdall-docs: `feature/customer-accounts`. Pull requests go into `develop` (heimdall-docs into `main`). Merge only with the owner's approval.
- **Commits.** Lowercase Conventional Commits; subject at most 50 characters; body wrapped at 72 saying why; no attribution lines.
- **Tests.**
  - Write the test first. Names are `GivenX_WhenY_ThenZ`.
  - API unit tests are `[UnitFact]`. Functional tests are `[FunctionalFact]`, in `[Collection(nameof(FunctionalCollection))]` classes taking `PostgresFixture db`.
  - Run functional tests one class at a time: `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~<Class>"`. Run the whole suite only through `ci/test.sh`.
  - Never run two repositories' builds or suites at once.
- **API conventions.**
  - Only `PublicId` goes on the wire.
  - Every write is registered with `AddAuditedCommandHandler`. A new output implements `IAuditTarget` when its target is not its `Id`.
  - Each new action passes `ToActionResult(statusMap: <X>MessageMap.StatusCodes)` and fails only with constants in that map, or `scripts/openapi.py` refuses it.
  - Commands that need the caller implement `IActorScoped` and the controller calls `HttpContext.ApplyActor`.
- **Enumerations.**
  - `CustomerAccountStatuses { NoPlan = 0, Active = 1, PastDue = 2, Suspended = 3 }`. Nothing sets `PastDue` or `Suspended` in 2a.
  - `RegistrationInvitationKinds { SystemAdmin = 0, Customer = 1, ScopeUser = 2 }`. **Every invitation has a kind** (owner, 2026-12-04): a scope invitation is always `ScopeUser`; a Heimdall invitation must name `systemAdmin` or `customer`, with no default.
- **Plans.** Seed codes, names and limits: `starter` "Starter" 1 scope / 1,000 users; `growth` "Growth" 5 / 10,000; `scale` "Scale" 20 / 50,000. All are public. No prices and no Paddle ids (that's stage 2b).
- **Who counts.**
  - **Users** are live persons with role `User` (`Person.Active`) holding a membership in one of the account's live billed scopes, plus non-deleted Google users in those scopes. Account holders, co-owners and applications don't count.
  - **Scopes** are the account's billed scopes with `IsDeleted == false`.
- **When an account is in force.** `CustomerAccount.IsActiveAt(now)` is true when all of these hold:
  - `Status == Active`;
  - `PlanId != null`;
  - `PersonId != null` (an account whose holder is gone is **holderless**: its remaining scopes are frozen, so existing users work but new users and scopes are refused, until a System Admin moves them to another account with UC-82);
  - the account is not complimentary, or `ComplimentaryUntil` is null, or `ComplimentaryUntil > now`.

  `EffectiveStatusAt(now)` answers `NoPlan` for an `Active` account whose grant has lapsed. Stage 2c replaces that with a grace period.
- **Exact copy.**
  - Anonymous refusal: "This app isn't accepting new accounts right now." (403).
  - To a scope's owner or a System Admin: "Your plan's user limit is reached.", "Your plan's scope limit is reached." and "Your account has no active plan." (403).
  - Removing the account holder from a scope their account pays for: "The account paying for this scope can't be removed." (409).
- **Compatibility.** Adding a field to an existing response breaks heimdall-ui 3.2.0. Its generated models reject unknown keys, so API and UI releases go out together, API first. Say so under `### Upgrading` in both CHANGELOGs.
- **CHANGELOG.** An entry under `[Unreleased]` in each repository.

## Rulings Taken While Planning

Each is a call the spec leaves open or a deviation from it. The executor must not reverse any of these silently.

1. **Kind is required** (owner, 2026-12-04). `kind` on `POST /api/system/registration-invitations` has no default: a missing or unknown kind is 400 `KindRequired`. heimdall-ui 3.2.0 sends none, one more reason the releases go together. heimdall-ui's form preselects Customer.
2. **Who owns a customer's new scope.** It is owned by the customer alone. A non-empty `ownerIds` from a Scope Admin is refused with 400. Co-owners come through UC-21 afterwards. A customer can't list other Scope Admins, and must not make strangers owners.
   - Cost if wrong: the customer needs one extra step to add co-owners.
3. **Lapsed grant.** A complimentary grant past its `until` makes the account not in force (`EffectiveStatusAt` is `NoPlan`). In 2a there is no grace and no email, both of which are 2c's.
   - Cost if wrong: in 2a, a customer whose grant ends gets no warning before new sign-ups stop.
4. **Ending a grant** (`DELETE …/complimentary`) puts the account in `NoPlan` with no plan. 2c turns that into a grace period.
5. **System Admins are limited too.** The user limit also refuses a System Admin creating a user in a billed scope: the limit belongs to the scope. Unbilled scopes are never limited.
6. **"Your plan is full" email.** §6.4's once-per-period email is deferred to 2c, which brings the deduplicated `CustomerNotice` it needs and a billing period to count.
7. **Deleting a customer cascades to the paid scopes they alone own** (owner, 2026-12-04). Billed scopes only: unbilled scopes keep NFR-12's refusal, so deleting a person never deletes the owner's own scopes.
   - **Suspension steps**, UC-09's logical delete and UC-42's erasure request, soft-delete (UC-04's cascade) every live billed scope of the account whose only live owner is the holder, and set the account `NoPlan` with its grant cleared. A billed scope with another live owner stays, frozen. NFR-12 stops blocking on billed scopes; it still blocks on unbilled ones.
   - **Final steps**, UC-10's hard delete and the anonymisation pass that completes UC-42, hard-delete (UC-05's cascade) the account's billed scopes, live or soft-deleted, that have no other live owner. Then `CustomerAccount.PersonId` becomes null (FK `ON DELETE SET NULL`), leaving a holderless account if a billed scope remains; otherwise the account row is deleted. `Scope.CustomerAccountId` stays `ON DELETE RESTRICT`.
   - **UC-22** still refuses to remove a live holder from a scope their account pays for.
   - **The person is told first.** `GET /api/persons/me/deletion-impact`, and `GET /api/persons/{id}/deletion-impact` for a System Admin, list: the scopes that will be deleted, with their user and application counts; the billed scopes that will stay frozen, with their other owners; and the unbilled scopes that still block. heimdall-ui shows this in the erasure and delete confirmations.
   - Cost if wrong: a scope with real users is deleted with its only owner, which is why the confirmation lists every scope and count first.
8. **Waiting-list entry after sign-up.** When an address signs up as a customer (UC-74), its waiting-list entry is deleted in the same transaction. It has served its purpose, and §5.2's "30 days after the invitation is used" would keep it for nothing.
   - An invited entry whose invitation lapses stays under the 365-day confirmed rule, so the owner can invite it again.
9. **Knowing who is a customer.** The client learns it from a new JWT claim, `customerAccount: "true"`, written when the person holds an account. It goes stale until the next sign-in when a System Admin opens an account for an existing Scope Admin, which is rare.
10. **Plan codes in the client.** heimdall-ui takes the plan codes and names for the grant and invitation forms from its existing `pricingPlans` constants, given a `code`. `GET /api/plans` is 2b's.
11. **Billing page.** The read-only account view is UI-48 at `/billing`, labelled **Billing**. 2b adds its actions, so the screen numbering stays the spec's.
12. **Privacy notice.** It goes to version 1.5 in both repositories, adding the customer account: plan, free grant and the scopes it pays for.
13. **Moving a frozen scope (UC-82, new).** `PUT /api/scopes/{scopeId}/customer-account` `{ accountId }`, System Admin only.
    - The target account's holder must be a live owner of the scope.
    - The target must pass `CheckNewScopeAsync`.
    - The name must be free within the target.
    - A holderless source account left with no scope is deleted in the same write.

    The spec's §6.2 said a billed scope's payer can't be changed through the API. The owner's decision to freeze such scopes needs this one System Admin route.

## Review Focus

1. **Escalation.** A customer invitation code used on `/api/auth/admin-registration` must answer the same 400 as any invalid code, and create no System Admin. The reverse holds too: an administrator code on customer sign-up is refused. Pinned in Tasks 4 and 5.
2. **The owner's own scopes and Fortuna are never limited.** Creating users, self-registering, Google sign-up and invitation sign-up in an unbilled scope behave exactly as today, whatever accounts exist. Pinned in Task 8 (`GivenAnUnbilledScope_WhenUsersAreCreated_ThenNoLimitApplies`).
3. **One customer must not reach another's scope or probe its names.**
   - Updating or soft-deleting a scope another account pays for answers 403 and changes nothing.
   - Two customers may each have a scope named "Shop".
   - A co-owner who isn't the account holder gets no new powers over a billed scope.

   Pinned in Task 7.
4. **The migration on real data.** Replacing `ix_scope_name` with case-insensitive indexes fails if two existing scopes differ only by case. The handlers have always refused that, but the migration must say clearly which names collide rather than fail with a bare index error. Pinned in Task 2 (a pre-check in the migration's `Up` that raises an error naming the duplicates).
5. **Concurrent creation at the limit.** Two scopes or two users created at the same moment may pass the limit by one. The spec accepts that for users (§6.4), and this plan accepts the same for scopes. The executor must not add locks. Covered by a comment and stated in the System Requirements, not by a test.
6. **The deletion must be the one the person was shown.** The impact endpoint and the cascade use the same rule: one service, `CustomerScopeCascade`, answers both. A scope that gains or loses a co-owner between preview and deletion is decided at deletion time. Pinned in Task 9 (`GivenTheImpact_WhenTheDeletionRuns_ThenExactlyTheListedScopesAreDeleted`).

---

## heimdall-api

### Task 1: Requirements and data-protection documents

**Files:**
- Modify: `docs/requirements/Use Case Specification Document.md`.
  - New use cases in the existing format (table, diagram, main flow, alternative flows):
    - UC-74 Register as a Customer by Invitation;
    - UC-75 View My Customer Account (read-only);
    - UC-80 Grant a Complimentary Plan, with opening an account and ending a grant;
    - UC-81 List Customer Accounts.
  - Add UC-82 Move a Scope to Another Customer Account, and the deletion-impact preview (`GET /api/persons/me/deletion-impact`, `GET /api/persons/{id}/deletion-impact`) as a step of UC-09, UC-10 and UC-42.
  - Amend: UC-01, UC-03 and UC-04 (customers); UC-06, UC-25, UC-47 and UC-68 (the user limit); UC-09, UC-10, UC-42 and the anonymisation pass (the cascade to paid scopes the person alone owns, ruling 7), UC-22 (the payer stays); UC-11 AF-11e; UC-64 (kind and grant, marking waiting-list entries invited); UC-67 (the check's kind); UC-69 (refuses a customer code); UC-72 (the `invited` filter and column).
  - Update §1.1's range, the overview diagram and §3's traceability.
- Modify: `docs/requirements/System Requirements Document.md`.
  - A new FR-BI group:
    - FR-BI-01 plans and their limits;
    - FR-BI-02 the customer account and its statuses;
    - FR-BI-03 customer sign-up;
    - FR-BI-04 customers' scopes and per-account names;
    - FR-BI-05 the user limit;
    - FR-BI-06 the scope limit;
    - FR-BI-07 deleting a customer: the cascade, holderless accounts, the deletion-impact preview;
    - FR-BI-11 moving a frozen scope (UC-82);
    - FR-BI-08 complimentary grants;
    - FR-BI-09 listing accounts;
    - FR-BI-10 the `customerAccount` claim.
  - FR-RI amended for kinds and grants; FR-WL amended for `InvitedAt`.
  - The data model: `PLAN`, `CUSTOMER_ACCOUNT`, `SCOPE.CustomerAccountId`, `REGISTRATION_INVITATION.Kind/ComplimentaryPlanId/ComplimentaryUntil`, `WAITING_LIST_ENTRY.InvitedAt`.
  - The endpoint table and the authorization matrix.
  - The accepted concurrency overshoot (Review Focus 5).
- Modify: `docs/requirements/Vision Document.md`: customers as stakeholders; a Scope Admin holding a customer account may sign in with no scope.
- Modify: `docs/requirements/Threat Model Document.md`:
  - a customer becoming a System Admin through a code;
  - tenant name probing;
  - bypassing a limit;
  - a co-owner acting as the payer.
- Modify: the data-protection documents.
  - `Data Retention Schedule Document.md`: the customer account goes with its person (or stays holderless, holding no personal data, while a frozen scope remains); a customer's solely owned paid scopes are deleted with them; a waiting-list entry is deleted at customer sign-up.
  - `Privacy Notice.md`: version 1.5 (ruling 12).
  - `Data Protection Document.md`: the record of processing and the field table.
  - `Data Protection Impact Assessment.md`.
  - `LegalBasisRecorder.CurrentPrivacyNoticeVersion` stays a code change, made in Task 5.

- [ ] **Step 1:** Write the documents. Every endpoint, message and rule must match this plan's Global Constraints and rulings, word for word where the copy is fixed.
- [ ] **Step 2:** Run `python3 scripts/check_docs.py` if it exists, otherwise `git diff --check`. Expected: no output.
- [ ] **Step 3:** Commit: `docs: specify customer accounts (stage 2a)`.

### Task 2: Schema: plans, accounts, billed scopes, kinds, `InvitedAt`

**Files:**
- Create:
  - `src/Domain/ArturRios.Heimdall.Domain/Entities/Plan.cs`
  - `src/Domain/ArturRios.Heimdall.Domain/Entities/CustomerAccount.cs`
  - `src/Domain/ArturRios.Heimdall.Domain/Enums/CustomerAccountStatuses.cs`
  - `src/Domain/ArturRios.Heimdall.Domain/Enums/RegistrationInvitationKinds.cs`
- Create: `PlanDbMap.cs` and `CustomerAccountDbMap.cs` in `src/Infrastructure/ArturRios.Heimdall.Data/EntityMaps/`.
- Modify:
  - `Scope.cs`, `ScopeDbMap.cs` (drop `HasIndex(x => x.Name).IsUnique()`);
  - `RegistrationInvitation.cs` and its DbMap;
  - `WaitingListEntry.cs` and its DbMap;
  - `Configuration/AppDbContext.cs` (`DbSet<Plan> Plans`, `DbSet<CustomerAccount> CustomerAccounts`, and the two `Configure()` calls).
- Create: a migration `AddCustomerAccounts` via `scripts/migrations.py`.
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/CustomerAccountSchemaTests.cs`.

**Interfaces:**
- Produces:
  - `Plan { long Id; string Code; string Name; int MaxScopes; int MaxUsers; bool IsPublic }`, seeded by `HasData` with ids 1, 2 and 3 for starter, growth and scale.
  - `CustomerAccount { Guid PublicId; long PersonId; Person Person; long? PlanId; Plan? Plan; CustomerAccountStatuses Status; bool IsComplimentary; DateTime? ComplimentaryUntil; DateTime CreatedAt; DateTime UpdatedAt; bool IsActiveAt(DateTime now); CustomerAccountStatuses EffectiveStatusAt(DateTime now) }`.
  - `Scope.CustomerAccountId` (`long?`) and `Scope.CustomerAccount`.
  - `RegistrationInvitation.Kind` (required; the migration sets existing rows to `ScopeUser` where `scope_id` is set and `SystemAdmin` otherwise), `ComplimentaryPlanId` (`long?`), `ComplimentaryUntil` (`DateTime?`).
  - `CustomerAccount.PersonId` is `long?` (null = holderless).
  - `WaitingListEntry.InvitedAt` (`DateTime?`).
- Database:
  - Unique on `customer_account.person_id` where not null; `person_id` FK `ON DELETE SET NULL`; `plan_id` FK `RESTRICT`.
  - `scope.customer_account_id` FK `RESTRICT`.
  - The raw SQL indexes `ux_scope_billed_name` on `(customer_account_id, lower(name)) WHERE customer_account_id IS NOT NULL` and `ux_scope_unbilled_name` on `lower(name) WHERE customer_account_id IS NULL`, replacing `ix_scope_name`.
  - Before creating them, the migration's `Up` raises a PostgreSQL exception listing names that collide case-insensitively.
  - Check constraints: `complimentary_plan_id` and `complimentary_until` are null unless `kind = 1`; `kind = 2` exactly when `scope_id` is set.

- [ ] **Step 1: Write the failing tests** in `CustomerAccountSchemaTests`:
  - `GivenTheMigration_WhenApplied_ThenThreePlansAreSeeded`: codes `starter`, `growth`, `scale`, with limits (1, 1000), (5, 10000), (20, 50000).
  - `GivenAPerson_WhenASecondAccountIsAdded_ThenTheInsertFails`.
  - `GivenTwoAccounts_WhenEachHasAScopeNamedShop_ThenBothAreStored`.
  - `GivenOneAccount_WhenTwoScopesDifferOnlyInCase_ThenTheSecondFails`.
  - `GivenUnbilledScopes_WhenTwoDifferOnlyInCase_ThenTheSecondFails`.
  - `GivenAnAdministratorInvitation_WhenAComplimentaryPlanIsSet_ThenTheCheckConstraintRefusesIt`.
  - `GivenAnAccount_WhenItsPersonRowIsDeleted_ThenTheAccountBecomesHolderless`.
  - `GivenAScopeInvitation_WhenItsKindIsNotScopeUser_ThenTheCheckConstraintRefusesIt`, and `GivenExistingInvitations_WhenMigrated_ThenScopeOnesAreScopeUserAndOthersSystemAdmin`.
- [ ] **Step 2: Unit tests** for `CustomerAccount.IsActiveAt` and `EffectiveStatusAt`, in `tests/Domain/ArturRios.Heimdall.Domain.Tests/CustomerAccountTests.cs`:
  - `NoPlan` → false / `NoPlan`;
  - `Active` with a plan and not complimentary → true;
  - complimentary until tomorrow → true;
  - complimentary until yesterday → false / `NoPlan`;
  - complimentary with no end → true;
  - holderless (`PersonId == null`) and `Active` → false / `NoPlan`.
- [ ] **Step 3: Run them.** Expected: they don't compile (types missing).
- [ ] **Step 4: Implement** the entities, maps and migration. Generate it with `scripts/migrations.py`, then hand-add the collision pre-check, the two raw indexes and the check constraint, following `20261202041522_AddRegistrationInvitations.cs:186`.
- [ ] **Step 5: Run.** `dotnet test … --filter "FullyQualifiedName~CustomerAccountSchemaTests|FullyQualifiedName~CustomerAccountTests"`, then the `ScopeSchema*`, `RegistrationInvitationSchemaTests` and `WaitingListSchemaTests` classes. Expected: all pass.
- [ ] **Step 6: Commit:** `feat: add plans and customer accounts schema`.

### Task 3: `CustomerLimits`

**Files:**
- Create:
  - `src/Application/ArturRios.Heimdall.Shared/Services/ICustomerLimits.cs`
  - `src/Application/ArturRios.Heimdall.Shared/Services/CustomerLimits.cs`
- Create: `src/Application/ArturRios.Heimdall.Shared/Messages/CustomerAccountMessages.cs` and `CustomerAccountMessageMap.cs`, holding every constant listed under Task 10, plus `UserLimitReached`, `ScopeLimitReached`, `AccountNotActive`, `PayerCannotBeRemoved`, `NotAccountHolder` and `OwnersNotAllowedForCustomer`. Statuses as in Global Constraints and Task 10.
- Modify: `AuthMessages.cs` and its map, adding `ScopeNotAcceptingAccounts` (403, the anonymous copy).
- Register: next to `IScopeOwnershipChecker` (scoped).
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/CustomerLimitsTests.cs` (functional: the counts are queries).

**Interfaces:**
- Produces:
  - `enum LimitRefusal { None, NotActive, UserLimitReached, ScopeLimitReached }`.
  - `Task<LimitRefusal> CheckNewUserAsync(long scopeId, CancellationToken ct = default)`: `None` for an unbilled scope.
  - `Task<LimitRefusal> CheckNewScopeAsync(long customerAccountId, CancellationToken ct = default)`.
  - `Task<CustomerUsage> UsageAsync(long customerAccountId, CancellationToken ct = default)`.
  - `record CustomerUsage(int Scopes, int Users)`.
  - `string? OwnerMessage(LimitRefusal)`: maps to the three owner messages.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAnUnbilledScope_WhenChecked_ThenNone`;
  - `GivenAnAccountWithNoPlan_WhenChecked_ThenNotActive`;
  - `GivenStarterWithOneScope_WhenANewScopeIsChecked_ThenScopeLimitReached`;
  - `GivenStarterWithASoftDeletedScope_WhenANewScopeIsChecked_ThenNone`;
  - `GivenAnAccountAtItsUserLimit_WhenANewUserIsChecked_ThenUserLimitReached`. Use a test-only plan row with `MaxUsers = 2` inserted by the test, so it doesn't seed 1,000 people.
  - `GivenUsersAcrossTwoScopes_WhenUsageIsRead_ThenTheyArePooled`;
  - `GivenADeletedUserAndAGoogleUser_WhenUsageIsRead_ThenOnlyTheLiveOnesCount`;
  - `GivenTheAccountHolderAndACoOwner_WhenUsageIsRead_ThenNeitherCounts`;
  - `GivenALapsedGrant_WhenChecked_ThenNotActive`.
- [ ] **Step 2: Run.** Expected: they fail to compile.
- [ ] **Step 3: Implement.** One count query each. Comment that concurrent creation may overshoot by design (Review Focus 5).
- [ ] **Step 4: Run.** Expected: they pass.
- [ ] **Step 5: Commit:** `feat: count customer usage against plan limits`.

### Task 4: Customer invitations (UC-64, UC-67, UC-69) and marking the waiting list

**Files:**
- Modify:
  - `src/Application/ArturRios.Heimdall.Command/Input/SendRegistrationInvitationsCommand.cs`: `string? Kind`, `string? ComplimentaryPlan`, `DateTime? ComplimentaryUntil`.
  - The scope route sets `ScopeUser` itself and refuses a `kind` in the body with 400 `KindNotAllowed`.
  - The command's validator, for the Heimdall route: kind required, `systemAdmin` or `customer`, case-insensitive, else 400 `KindRequired`; a grant only with `customer` and only for a Heimdall target; the plan is a seeded code; until is in the future. New messages go in `RegistrationInvitationMessages` (400): `KindRequired`, `KindNotAllowed`, `ComplimentaryNotAllowed`, `PlanUnknown`, `ComplimentaryUntilInPast`.
  - `SendRegistrationInvitationsCommandHandler.cs`: store the kind and grant on each invitation. On `Sent` for a `customer` kind, set `InvitedAt = now` on the address's waiting-list entry, through a new `IWaitingList.MarkInvitedAsync(string email, DateTime now)` (one `ExecuteUpdate`, matched case-insensitively).
  - `src/Application/ArturRios.Heimdall.Command/Services/InvitationRedemption.cs`: `ClaimAsync(code, scopeId, email, now, RegistrationInvitationKinds kind)`. An invitation of another kind answers `InvalidCode` before any wrong-address charge. Scope sign-up (UC-68, UC-25) passes `ScopeUser`.
  - `RegisterAdminCommandHandler.cs`: pass `SystemAdmin`.
  - `CheckInvitationCodeQuery` and its request and handler: an optional `Kind`, defaulting to `systemAdmin` when no `ScopeId`; a mismatch answers `valid: false`.
  - The invitation list output: `Kind`, `ComplimentaryPlan` (code) and `ComplimentaryUntil`.
- Tests:
  - Extend `SendRegistrationInvitationsCommandHandlerTests`, `InvitationRedemptionTests`, `RegisterAdminCommandHandlerTests` and `RegistrationInvitationControllerSendTests`.
  - Extend `AuthControllerAdminRegistrationTests` and `AuthControllerInvitationCheckTests`.
  - Extend `WaitingListPersistenceTests` (`MarkInvitedAsync`).

- [ ] **Step 1: Write the failing tests:**
  - `GivenNoKind_WhenSentToHeimdall_Then400KindRequiredAndNothingSent` (ruling 1);
  - `GivenAScopeInvitation_WhenSent_ThenItsKindIsScopeUser`;
  - `GivenKindCustomerWithGrowthUntilNextYear_WhenSent_ThenTheInvitationCarriesTheGrant`;
  - `GivenAGrantOnAnAdministratorInvitation_WhenSent_Then400ComplimentaryNotAllowed`;
  - `GivenAnUnknownPlan_WhenSent_Then400PlanUnknown`;
  - `GivenAConfirmedWaitingListAddress_WhenACustomerInvitationIsSent_ThenItsEntryIsMarkedInvited`;
  - `GivenAnAdministratorInvitation_WhenSentToAListedAddress_ThenTheEntryIsNotMarked`;
  - `GivenACustomerCode_WhenUsedForAdminRegistration_Then400InvitationCodeInvalidAndNoPerson` (Review Focus 1);
  - `GivenACustomerCode_WhenCheckedWithoutKind_ThenNotValid`, and `GivenACustomerCode_WhenCheckedAsCustomer_ThenValid`;
  - `GivenACodeOfAnotherKind_WhenClaimed_ThenNoWrongAddressAttemptIsCharged`.
- [ ] **Step 2: Run each class.** Expected: the new tests fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** each touched class. Expected: everything passes.
- [ ] **Step 5: Commit:** `feat: send customer invitations with a grant`.

### Task 5: Register as a customer (UC-74)

**Files:**
- Create:
  - `src/Application/ArturRios.Heimdall.Command/Input/RegisterCustomerCommand.cs` (`Name`, `Email`, `Password`, `InvitationCode`), with a validator that mirrors `RegisterAdminCommand`'s;
  - `Handlers/RegisterCustomerCommandHandler.cs`;
  - `Output/RegisterCustomerCommandOutput.cs` (`IAuditTarget`, targeting the person).
- Modify:
  - `src/Presentation/ArturRios.Heimdall.WebApi/Controllers/AuthController.cs`: `POST customer-registration`, `[AllowAnonymous]`, the auth rate limit, `AuthMessageMap`.
  - `CommandServiceCollectionExtensions.cs` (audited).
  - `LegalBasisRecorder.CurrentPrivacyNoticeVersion = "1.5"`.
- Test:
  - `tests/Application/ArturRios.Heimdall.Command.Tests/RegisterCustomerCommandHandlerTests.cs`;
  - `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/AuthControllerCustomerRegistrationTests.cs`.

**Interfaces:**
- Consumes: `InvitationRedemption.ClaimAsync(…, RegistrationInvitationKinds.Customer)` and `RedeemAsync`.
- Behaviour:
  - It works as `RegisterAdminCommandHandler` does: Heimdall mode must accept invitations, else `AuthMessages.AdminRegistrationClosed`; an administrator already holding the address gets `AddressAlreadyRegistered`.
  - Inside `RedeemAsync`'s write it creates:
    - a `Person` with `RoleId = ScopeAdmin`, `EmailVerified = true`, and no scope;
    - a `CustomerAccount`: `NoPlan`, or `Active` + complimentary with the invitation's plan and until.
  - It deletes the address's waiting-list entry (ruling 8).
  - It answers 201 with `AuthMessages.AccountCreated`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenACustomerCode_WhenRegistered_Then201AndAScopeAdminWithANoPlanAccount`;
  - `GivenACustomerCodeWithAGrant_WhenRegistered_ThenTheAccountIsActiveOnThatPlan`;
  - `GivenAnAdministratorCode_WhenUsedForCustomerRegistration_Then400AndNothingCreated`;
  - `GivenTheAddressIsOnTheWaitingList_WhenRegistered_ThenItsEntryIsDeleted`;
  - `GivenHeimdallClosed_WhenRegistered_Then403SignUpClosed`;
  - `GivenAnAdministratorHoldsTheAddress_WhenRegistered_Then409`;
  - `GivenTheCode_WhenRegisteredTwice_ThenTheSecondIs400`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** both classes and `OpenApiResponseContractTests`. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: register customers by invitation (uc-74)`.

### Task 6: Signing in with no scope, and the `customerAccount` claim

**Files:**
- Modify:
  - `src/Application/ArturRios.Heimdall.Command/Services/PersonAuthTokenService.cs:37`: a Scope Admin with no live scope may sign in when they hold a `CustomerAccount`. Look it up once with the person.
  - `AuthTokenSubject`: `bool HoldsCustomerAccount`.
  - `src/Presentation/ArturRios.Heimdall.WebApi/Security/IdentityUserMapper.cs` (write `customerAccount: "true"` only when true) and `JwtAuthTokenIssuer.cs`.
- Test: extend the AF-11e tests (find them with `grep -rn "AF-11e" tests`) and the claim tests beside `IdentityUserMapper`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAScopeAdminWithACustomerAccountAndNoScope_WhenSigningIn_ThenATokenIsIssued`;
  - `GivenAScopeAdminWithoutAccountOrScope_WhenSigningIn_ThenInvalidCredentials` (unchanged answer);
  - `GivenAnAccountHolder_WhenTheTokenIsIssued_ThenItCarriesCustomerAccountTrue`;
  - `GivenAnyoneElse_WhenTheTokenIsIssued_ThenTheClaimIsAbsent`;
  - `GivenTwoFactorPending_WhenVerified_ThenTheAccountHolderWithNoScopeIsStillEligible`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the login, two-factor and claim classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: let customers sign in before any scope`.

### Task 7: Customers' scopes (UC-01, UC-03, UC-04) and per-account names

**Files:**
- Modify:
  - `CreateScopeCommand`, `UpdateScopeCommand` and `DeleteScopeCommand` now implement `IActorScoped`.
  - Their handlers.
  - `ScopeController.cs`: POST, PUT `{id}` and DELETE `{id}` allow `SystemAdmin` and `ScopeAdmin`. Hard delete stays `SystemAdmin`. Each calls `HttpContext.ApplyActor`.
  - `ScopeMessageMap` and `CustomerAccountMessageMap` hold every new failure.
- Behaviour:
  - **Create by a Scope Admin.**
    - The caller must hold an account, else 403 `NotAccountHolder`.
    - `ownerIds` must be empty, else 400 `OwnersNotAllowedForCustomer` (ruling 2).
    - `CheckNewScopeAsync` must answer `None`, else 403 with the owner message.
    - The scope gets `CustomerAccountId` and the caller as its only owner.
    - The name conflict is checked within that account.
  - **Create by a System Admin** is unchanged: unbilled, and the name is checked among unbilled scopes.
  - **Update and soft-delete by a Scope Admin.** Allowed only when the scope's `CustomerAccountId` is the caller's own account, else 403 `NotAccountHolder`, so a co-owner or a stranger gets nothing new. The update's name conflict is checked within the account. System Admins are unchanged.
  - A soft-deleted name still counts within its group, as today.
- Test: extend the scope controller functional classes (`grep -ln "api/scopes\"" tests`) and the three handler unit test classes.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAnActiveStarterCustomer_WhenCreatingAScope_Then201BilledAndOwnedByThem`;
  - `GivenAStarterCustomerWithOneScope_WhenCreatingAnother_Then403ScopeLimitReached`;
  - `GivenANoPlanCustomer_WhenCreatingAScope_Then403AccountNotActive`;
  - `GivenAScopeAdminWithoutAccount_WhenCreatingAScope_Then403`;
  - `GivenACustomer_WhenCreatingWithOwnerIds_Then400`;
  - `GivenTwoCustomers_WhenEachCreatesShop_ThenBothSucceed`;
  - `GivenACustomerWithShop_WhenCreatingSHOP_Then409`;
  - `GivenACustomer_WhenUpdatingAnotherAccountsScope_Then403AndUnchanged`;
  - `GivenACoOwnerOfABilledScope_WhenSoftDeletingIt_Then403`;
  - `GivenACustomer_WhenSoftDeletingTheirScope_Then200AndASlotIsFree`;
  - `GivenASystemAdmin_WhenCreatingAScope_ThenItIsUnbilledAsBefore`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: let customers create and manage scopes`.

### Task 8: The user limit (UC-06, UC-25, UC-47, UC-68)

**Files:**
- Modify, each calling `CustomerLimits.CheckNewUserAsync(scopeId)` just before the row is created:
  - `CreateUserCommandHandler.cs` (before line 108): the owner message, 403.
  - `RegisterCommandHandler.cs`. On the UC-68 path, inside the redeem callback: `AuthMessages.ScopeNotAcceptingAccounts`. On the UC-47 request path, before queueing: the same answer.
  - `PendingRegistrationConfirmer.cs` (before line 202): a refusal there is `Refused`, so it answers like the other refusals.
  - `GoogleSignInCommandHandler.cs` (before lines 311 and 369, the new Google user only): `AuthMessages.ScopeNotAcceptingAccounts`.
- Test: extend `CreateUserCommandHandler`'s functional class, `RegisterCommandHandlerTests`, `AuthControllerRegisterByInvitationTests`, the UC-47 confirm tests and the Google sign-in tests.

- [ ] **Step 1: Write the failing tests:**
  - `GivenABilledScopeAtItsUserLimit_WhenTheOwnerCreatesAUser_Then403UserLimitReached`;
  - `GivenANoPlanAccount_WhenAUserSelfRegisters_Then403NotAcceptingAccounts`;
  - `GivenABilledScopeAtItsLimit_WhenAPendingRegistrationIsConfirmed_ThenNoPersonIsCreated`;
  - `GivenABilledScopeAtItsLimit_WhenSigningUpByInvitation_Then403AndTheCodeIsNotSpent`;
  - `GivenABilledScopeAtItsLimit_WhenANewGoogleUserSignsIn_Then403`;
  - `GivenABilledScopeAtItsLimit_WhenAnExistingGoogleUserSignsIn_ThenTheyAreSignedIn` (anti-goal: existing users keep working);
  - `GivenAnUnbilledScope_WhenUsersAreCreated_ThenNoLimitApplies` (Review Focus 2).
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: enforce the plan's user limit`.

### Task 9: Deleting a customer: the cascade, the preview and the payer guard (UC-09, UC-10, UC-22, UC-42)

**Files:**
- Create: `src/Application/ArturRios.Heimdall.Command/Services/CustomerScopeCascade.cs`, the one rule both the preview and the deletions use (Review Focus 6):
  - `Task<DeletionImpact> ImpactAsync(long personId, CancellationToken ct = default)`;
  - `Task SuspendAsync(long personId, IWriteTransaction tx)`: soft-delete the solely owned live billed scopes through UC-04's cascade (`IScopeCascades.MarkMembersDeletedAsync`), then set the account `NoPlan` and clear its grant;
  - `Task FinishAsync(long personId, IWriteTransaction tx)`: hard-delete the solely owned billed scopes, live or soft-deleted, through UC-05's cascade, then delete the account if no billed scope references it. Otherwise leave it holderless; the person's deletion sets `PersonId` null.

  "Solely owned" means no other owner satisfies `Person.Active`, decided under the scope locks the callers already take.
- Create: `record DeletionImpact(IReadOnlyList<ScopeImpact> Deleted, IReadOnlyList<ScopeImpact> Frozen, IReadOnlyList<ScopeImpact> Blocking)` and `record ScopeImpact(Guid Id, string Name, int Users, int Applications, IReadOnlyList<string> OtherOwners)`.
  - `Deleted`: billed, solely owned.
  - `Frozen`: billed, with other live owners; it lists those owners' names.
  - `Blocking`: unbilled, where the person is the last owner. NFR-12 still refuses these.
- Create: `GetDeletionImpactQuery` (`IActorScoped`, `Guid? PersonId`: null means the caller) and its handler, and `DeletionImpactOutput`.
- Routes in `PersonController`:
  - `GET api/persons/me/deletion-impact`: any authenticated person, reachable by a restricted session (`[DataSubjectRight]`).
  - `GET api/persons/{id:guid}/deletion-impact`: SystemAdmin.
- Modify:
  - `LastScopeOwnerGuard.WouldStripLastOwnerAsync`: considers only **unbilled** scopes (`CustomerAccountId == null`). Billed scopes are the cascade's.
  - `DeletePersonCommandHandler.cs` (UC-09) and `RequestErasureCommandHandler.cs` (UC-42, where the suspension is written; not when the request is only recorded as blocked): call `SuspendAsync` in their transaction.
  - `HardDeletePersonCommandHandler.cs` (UC-10) and `AnonymiseExpiredDeletionsCommandHandler.cs`, the erasure's completion: call `FinishAsync` before the person row goes.
  - `RemoveScopeOwnerCommandHandler.cs` (before line 92): removing the live holder of the account that pays for the scope answers 409 `PayerCannotBeRemoved`.
  - `HardDeleteScopeCommandHandler.cs` (UC-05): delete a holderless account left with no scope.
- Test:
  - `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/CustomerScopeCascadeTests.cs` (functional);
  - `PersonControllerDeletionImpactTests.cs`;
  - extensions of the UC-09, UC-10, UC-22, UC-42 and anonymisation classes.

- [ ] **Step 1: Write the failing tests:**
  - `GivenACustomerWithASoleAndACoOwnedScope_WhenImpactIsRead_ThenOneDeletedOneFrozenWithTheOtherOwner`;
  - `GivenAnUnbilledScopeTheyAloneOwn_WhenImpactIsRead_ThenItIsBlocking`;
  - `GivenACustomer_WhenLogicallyDeleted_ThenTheirSoleScopeIsSoftDeletedAndTheAccountIsNoPlan`;
  - `GivenACustomer_WhenLogicallyDeleted_ThenTheCoOwnedScopeStaysAndRefusesNewUsers`;
  - `GivenACustomer_WhenHardDeleted_ThenTheSoleScopesAreGoneAndTheAccountIsHolderless`;
  - `GivenACustomerWithOnlySoleScopes_WhenHardDeleted_ThenTheAccountIsDeletedToo`;
  - `GivenACustomer_WhenErasureIsRequested_ThenItIsNotBlockedAndTheSoleScopeIsSoftDeleted`;
  - `GivenAnErasureDue_WhenTheAnonymisationPassRuns_ThenTheSoleScopesAreHardDeleted`;
  - `GivenAScopeAdminWhoIsLastOwnerOfAnUnbilledScope_WhenDeleted_Then409AsBefore` (the owner's scopes are untouched);
  - `GivenTheImpact_WhenTheDeletionRuns_ThenExactlyTheListedScopesAreDeleted` (Review Focus 6);
  - `GivenACoOwnerAddedAfterThePreview_WhenTheDeletionRuns_ThenThatScopeIsKept`;
  - `GivenTheLiveHolder_WhenRemovedFromTheirBilledScope_Then409`, and `GivenACoOwner_WhenRemovedFromABilledScope_Then200`;
  - `GivenAUser_WhenReadingAnotherPersonsImpact_Then403`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched classes. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: cascade a customer's deletion to their scopes`.

### Task 9b: Move a frozen scope to another account (UC-82)

**Files:**
- Create: `MoveScopeToCustomerAccountCommand { [JsonIgnore] Guid ScopeId; Guid AccountId }`, its validator and its handler, with output `ScopeCommandOutput`-style naming the scope as audit target.
- Route: `PUT api/scopes/{scopeId:guid}/customer-account` in `ScopeController`, SystemAdmin only, `ScopeMessageMap`.
- Behaviour:
  - Refusals:
    - the scope is unknown or deleted: 404;
    - the scope is unbilled: 409 `ScopeNotBilled`;
    - the target account is unknown: 404 `AccountNotFound`;
    - the target's holder is not a live owner of the scope: 409 `HolderNotAnOwner`;
    - the target fails `CheckNewScopeAsync`: 403 with the owner message;
    - the name is taken within the target: 409 `NameAlreadyExists`.
  - On success it sets `CustomerAccountId` and deletes a holderless source account left with no scope, in one transaction.
- Test: `ScopeControllerMoveToAccountTests.cs`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAFrozenScopeAndACoOwnersActiveAccount_WhenMoved_ThenItIsBilledThereAndTheEmptySourceIsDeleted`;
  - `GivenATargetWhoseHolderIsNotAnOwner_WhenMoved_Then409`;
  - `GivenATargetAtItsScopeLimit_WhenMoved_Then403`;
  - `GivenAnUnbilledScope_WhenMoved_Then409`;
  - `GivenAScopeAdmin_WhenMoving_Then403`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: move a frozen scope to another account`.

### Task 10: The account view, grants and the list (UC-75, UC-80, UC-81)

**Files:**
- Create:
  - Query `GetMyCustomerAccountQuery` (`IActorScoped`) and its handler.
  - Query `ListCustomerAccountsQuery : BaseQuery { string? Status }` with a validator deriving `PaginatedQueryValidator`.
  - Commands, each with a handler: `OpenCustomerAccountCommand { Guid PersonId; string? Plan; DateTime? Until }`, `GrantComplimentaryPlanCommand { [JsonIgnore] Guid AccountId; string Plan; DateTime? Until }` and `EndComplimentaryPlanCommand { Guid AccountId }`.
  - The output `CustomerAccountOutput { Guid Id; Guid? PersonId; string? Name; string? Email; string Status; string? Plan; string? PlanName; int? MaxScopes; int? MaxUsers; int Scopes; int Users; bool Complimentary; DateTime? ComplimentaryUntil; DateTime CreatedAt }`. `Status` is the effective status in camelCase.
  - Controller `CustomerAccountController`:
    - `GET api/customer-account` (ScopeAdmin);
    - `GET api/customer-accounts` (SystemAdmin, paginated, oldest first);
    - `POST api/customer-accounts` (SystemAdmin, 201);
    - `PUT api/customer-accounts/{accountId:guid}/complimentary` (SystemAdmin);
    - `DELETE api/customer-accounts/{accountId:guid}/complimentary` (SystemAdmin).
- Messages (`CustomerAccountMessages`):
  - `NoCustomerAccount` "You don't have a customer account." 404;
  - `AccountNotFound` "Customer account not found." 404;
  - `AccountAlreadyExists` "This person already has a customer account." 409;
  - `PersonNotScopeAdmin` "A customer account is for a Scope Admin." 400;
  - `PlanUnknown` "Choose a plan: starter, growth or scale." 400;
  - `UntilInPast` "The end date must be in the future." 400;
  - `NoComplimentaryPlan` "This account has no free plan to end." 409;
  - success messages `AccountOpened` 201, `ComplimentaryGranted` 200 and `ComplimentaryEnded` 200;
  - `PaginationMessages` included in the map.
- Behaviour:
  - A grant sets `Active`, the plan, `IsComplimentary = true` and until.
  - Ending a grant sets `NoPlan`, clears the plan and grant, and is refused with 409 when there is none (ruling 4).
  - Opening an account requires a live Scope Admin `PersonId`.
  - Every write is audited with the account as target.
- Test:
  - `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/CustomerAccountControllerTests.cs`;
  - unit tests for each validator;
  - `ListCustomerAccountsQueryHandlerTests`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenACustomer_WhenReadingTheirAccount_ThenPlanUsageAndStatus`;
  - `GivenAScopeAdminWithoutAccount_WhenReading_Then404`;
  - `GivenAUser_WhenReading_Then403`;
  - `GivenASystemAdmin_WhenListingByStatusActive_ThenOnlyActiveOldestFirst`;
  - `GivenAScopeAdmin_WhenOpeningAnAccountWithGrowth_Then201Active`;
  - `GivenAPersonWithAnAccount_WhenOpeningAnother_Then409`;
  - `GivenAUserRolePerson_WhenOpeningAnAccount_Then400`;
  - `GivenANoPlanAccount_WhenGrantedScaleUntilNextMonth_ThenActiveAndAudited`;
  - `GivenAGrant_WhenEnded_ThenNoPlan`;
  - `GivenNoGrant_WhenEnded_Then409`;
  - `GivenAPastUntil_WhenGranted_Then400`;
  - `GivenAScopeAdmin_WhenGranting_Then403`;
  - `GivenALapsedGrant_WhenListed_ThenItShowsNoPlan`;
  - `GivenAHolderlessAccount_WhenListed_ThenItHasNoHolderAndNoPlan`.
- [ ] **Step 2: Run.** Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run.** Run the class, the validator tests, and `OpenApi*ContractTests`. Expected: everything passes.
- [ ] **Step 5: Commit:** `feat: view, grant and list customer accounts`.

### Task 11: The waiting list shows who was invited (UC-72)

**Files:**
- Modify:
  - `ListWaitingListQuery` (`bool? Invited`);
  - its handler (filter `(InvitedAt != null) == Invited` when given);
  - `WaitingListEntryOutput` (`DateTime? InvitedAt`).
- Test: `WaitingListControllerListAndRemoveTests`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenInvitedAndUninvitedEntries_WhenListedWithInvitedFalse_ThenOnlyUninvited`;
  - `GivenAnInvitedEntry_WhenListed_ThenItsInvitedAtIsShown`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement** the filter and the output field.
- [ ] **Step 4: Run** the class. Expected: it passes.
- [ ] **Step 5: Commit:** `feat: show invited entries on the waiting list`.

### Task 12: Contract, changelog and pull request

- [ ] **Step 1:** Run `python3 scripts/openapi.py`. Commit `docs/openapi/heimdall.json` and `error-responses.json`.
- [ ] **Step 2:** Add the CHANGELOG under `[Unreleased]`.
  - `### Upgrading`:
    - release together with heimdall-ui (Compatibility);
    - the migration refuses case-colliding scope names, and says which;
    - the privacy notice is now 1.5.
  - `### Added`: UC-74, UC-75, UC-80, UC-81, customer scopes and limits.
  - `### Changed`: the AF-11e rule, kinds on invitations, `InvitedAt`.
- [ ] **Step 3:** Run `dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --no-restore --exclude-diagnostics CS8618`. Expected: exit 0.
- [ ] **Step 4:** Run `ci/test.sh`. Expected: every project passes, coverage ≥ 90%.
- [ ] **Step 5:** Push and open the pull request into `develop`, describing the rulings above. Commit the changelog first: `docs: record customer accounts in the changelog`.

---

## heimdall-ui

### Task 13: Client and repositories

**Files:**
- Modify: `api/heimdall.json` (copied from heimdall-api's branch) and `packages/heimdall_api_client`, via `dart run tool/generate_api_client.dart`.
- Create:
  - `lib/features/customer_accounts/domain/customer_account.dart`: `CustomerAccount { id, personId, name, email, status (enum CustomerAccountStatus {noPlan, active, pastDue, suspended}), plan?, planName?, maxScopes?, maxUsers?, scopes, users, complimentary, complimentaryUntil?, createdAt }`.
  - `domain/customer_account_repository.dart`: `mine()`, `list({status, page, pageSize})`, `open({personId, plan, until})`, `grant(accountId, {plan, until})`, `endGrant(accountId)`, `deletionImpact({personId})` (null means me) and `moveScope(scopeId, accountId)`, all returning `Result<…>`. Its provider throws `UnimplementedError`.
  - `data/customer_account_repository_impl.dart`.
- Modify:
  - `AuthRepository`: add `registerCustomer({name, email, password, invitationCode})` and `checkInvitationCode({code, scopeId, kind})`.
  - The registration-invitation repository's `send`: add `kind`, `complimentaryPlan` and `complimentaryUntil`. Its list item: add `kind`, `complimentaryPlan` and `complimentaryUntil`.
  - `WaitingListEntry`: add `invitedAt`. `list`: add `invited`.
  - `lib/main.dart`: wire the new repository.
  - `lib/features/welcome/domain/plans.dart`: add `code` to `PricingPlan` (ruling 10).
- Test: `test/features/customer_accounts/data/customer_account_repository_impl_test.dart`, plus extensions of the auth, invitation and waiting-list repository tests, in the style of the existing ones.

- [ ] **Step 1: Write the failing tests:** each repository method maps a success, a validation failure and a network failure.
- [ ] **Step 2: Run** `flutter test test/features/customer_accounts test/features/auth/data test/features/registration/data test/features/waiting_list/data`. Expected: the new tests fail.
- [ ] **Step 3: Implement.** Then run `ci/api-client-drift.sh`; expected: no diff.
- [ ] **Step 4: Run** the same tests. Expected: they pass.
- [ ] **Step 5: Commit** in two parts: `build: vendor the openapi document` with the regenerated client, then `feat: add the customer account repository`.

### Task 14: Who is a customer; the Billing page (UI-48, read-only)

**Files:**
- Modify:
  - `lib/features/auth/domain/session.dart`: `Principal.isCustomer`.
  - `session_controller.dart` (`principalFromToken` reads the `customerAccount` claim with `_isTrue`).
  - `lib/app/route_access.dart`: `/billing` is open to `scopeAdmin`, and `/scopes/new` to `systemAdmin` or `scopeAdmin`.
  - `lib/features/home/presentation/destinations.dart`: **Billing** after Scopes, only when `isCustomer`.
  - `router.dart`: the `/billing` route.
- Create:
  - `lib/features/customer_accounts/presentation/billing_screen.dart`, showing the status, the plan, usage bars "N of M scopes" and "N of M users", and for a free plan "Free until <date>" or "Free".
  - `billing_controller.dart`, added to `sessionScopedProviders`.
- Test:
  - `test/features/customer_accounts/presentation/billing_screen_test.dart`;
  - extensions of `session_controller` claim tests, `route_access_test.dart` and `destinations_test.dart`;
  - `session_scoped_state_test.dart`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenACustomerClaim_WhenDecoded_ThenIsCustomer`;
  - `GivenACustomer_WhenNavigating_ThenBillingFollowsScopes`;
  - `GivenAScopeAdminWithoutAccount_ThenNoBilling`;
  - `GivenAnActiveGrowthAccount_WhenShown_ThenPlanAndUsage`;
  - `GivenANoPlanAccount_WhenShown_ThenItSaysThereIsNoPlan`;
  - `GivenThreeWindowSizesAndLargeText_WhenShown_ThenNothingOverflows`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched test files. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: show customers their plan and usage`.

### Task 15: Customer sign-up (UI-47)

**Files:**
- Modify:
  - `sign_up_controller.dart`: a `SignUpTarget.customer` (`CustomerSignUpTarget`). `open()` reads Heimdall's mode, `checkCode` passes `kind: customer`, and `submit` calls `registerCustomer`.
  - `router.dart`:
    - `customerSignUpRoute = '/customer-sign-up'`;
    - in `publicRoutes`;
    - in the `Authenticated()` sign-up redirect;
    - its `GoRoute`.
  - `lib/core/entry/entry_link.dart:101`: `takesCode` includes `customer-sign-up`.
- Create: `lib/features/auth/presentation/customer_sign_up_screen.dart`, a `SignUpPage(title: 'Create your customer account', target: SignUpTarget.customer, unavailableMessage: heimdallSignUpClosedMessage, initialCode:)`.
- Test:
  - `test/features/auth/presentation/customer_sign_up_screen_test.dart`, modelled on `admin_sign_up_screen_test.dart`;
  - add the route to `_pages` in `test/app/sign_up_routes_test.dart`;
  - extend `entry_link_test.dart` and `router_test.dart`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAValidCode_WhenSubmitted_ThenRegisterCustomerIsCalledAndSignInFollows`;
  - `GivenHeimdallClosed_WhenOpened_ThenSignUpIsClosed`;
  - `GivenAnInvalidCode_WhenChecked_ThenTheFieldSaysSo`;
  - the shared `_pages` tests;
  - `GivenAnEntryLinkToCustomerSignUp_ThenTheCodeIsTaken`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched test files. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: add the customer sign-up page (ui-47)`.

### Task 16: New scope for customers

**Files:**
- Modify:
  - `scope_list_screen.dart:62` and `admin_dashboard.dart:73`: `mayCreate = isSystemAdmin || isCustomer`.
  - `scope_create_screen.dart`: for a customer, no owner picker, and `ownerIds` sent empty. An API refusal (limit, not active) is shown as the form's error.
- Test: extend `scope_list_screen_test.dart`, `scope_create_screen_test.dart` and the dashboard test.

- [ ] **Step 1: Write the failing tests:**
  - `GivenACustomer_WhenListingScopes_ThenNewScopeIsOffered`;
  - `GivenAScopeAdminWithoutAccount_ThenNewScopeIsNotOffered`;
  - `GivenACustomer_WhenCreating_ThenNoOwnerPickerAndOwnerIdsAreEmpty`;
  - `GivenTheScopeLimitIsReached_WhenCreating_ThenTheMessageIsShown`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched test files. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: let customers create scopes`.

### Task 17: Invitation kind and free plan (UI-42); Invite from the waiting list (UI-46)

**Files:**
- Modify:
  - `send_invitations_form.dart` and `send_invitations_controller.dart`. For a `HeimdallTarget`, add:
    - a **Kind** choice, Customer or System Admin, always sent (the API requires it), Customer preselected, with `Key('sendInvitations.kind')`;
    - when Customer is chosen, **Free plan** (None, Starter, Growth, Scale; `Key('sendInvitations.freePlan')`);
    - an optional **Free until** date.

    Add an optional `initialEmails` that fills the addresses field.
  - `invitations_screen.dart`: take `initialEmails` from the route's `extra` (`List<String>`). The invitation list shows the kind and the free plan.
  - `waiting_list_screen.dart`:
    - an **Invite** action (`Key('waitingList.invite')`) for the selected entries, doing `context.go('/system-settings/invitations', extra: <emails>)`;
    - an **Invited** column;
    - a filter for not-yet-invited entries.

    Update the doc comment at lines 17-19.
  - `router.dart` (pass `extra`).
- Test: extend `send_invitations_form_test.dart`, `send_invitations_controller_test.dart`, `invitations_screen_test.dart` and `waiting_list_screen_test.dart`. Replace the test at lines 184-199 that asserted no Invite.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAHeimdallTarget_WhenSendingWithDefaults_ThenKindIsCustomer`;
  - `GivenSystemAdminKind_ThenNoFreePlanIsOffered`;
  - `GivenGrowthUntilADate_WhenSent_ThenTheGrantIsPassed`;
  - `GivenAScopeTarget_ThenNoKindIsOffered`;
  - `GivenTwoSelectedEntries_WhenInvitePressed_ThenTheFormOpensWithBothAddresses`;
  - `GivenAnInvitedEntry_ThenItsInvitedDateIsShown`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched test files. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: invite customers, also from the waiting list`.

### Task 18: Customer accounts screen (UI-50)

**Files:**
- Create:
  - `lib/features/customer_accounts/presentation/customer_accounts_screen.dart`, at `/system-settings/customer-accounts`:
    - columns: holder ("No holder" for a holderless account), status, plan, free until, scopes N/M, users N/M;
    - a status filter;
    - per row, **Grant free plan** (dialog: plan, optional end date) and **End free plan**;
    - an **Open account** action whose dialog picks a Scope Admin through the person list the scope create screen uses.
  - `customer_accounts_controller.dart`, extending `PagedListController` and added to `sessionScopedProviders`.
- Modify: `system_settings_screen.dart` (a **Customer accounts** tile after **Waiting list**) and `router.dart`.
- Test: `customer_accounts_screen_test.dart`, `customer_accounts_controller_test.dart`, and an extension of `system_settings_screen_test.dart`.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAccounts_WhenShown_ThenEachRowHasStatusPlanAndUsage`;
  - `GivenAnAccount_WhenGrantingGrowth_ThenGrantIsCalledAndTheRowRefreshes`;
  - `GivenAGrant_WhenEnded_ThenEndGrantIsCalled`;
  - `GivenAConflict_WhenOpening_ThenTheMessageIsShown`;
  - `GivenThreeWindowSizesAndLargeText_ThenNothingOverflows`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched test files. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: manage customer accounts (ui-50)`.

### Task 18b: Show what a deletion takes; move a frozen scope

**Files:**
- Create: `lib/features/customer_accounts/presentation/deletion_impact_view.dart`. It renders a `DeletionImpact` in three lists:
  - **Will be deleted**: each scope with "N users, M applications";
  - **Will stay, without a paying account**: each scope and its other owners;
  - **Blocks this**: unbilled scopes where the person is the last owner.
- Modify:
  - The self-erasure confirmation (find it with `grep -rn "requestErasure" lib`): load `deletionImpact()` first and show the view above the password field. When **Will be deleted** isn't empty, the confirm button reads "Erase my account and N scopes".
  - The System Admin's person delete and hard-delete confirmations (find them with `grep -rn "hardDelete\|deletePerson" lib/features/persons`): the same view for `deletionImpact(personId:)`.
  - The scope detail screen, for a System Admin on a billed scope whose account is holderless: a **Move to account** action. Its dialog lists the accounts of the scope's live owners, read from `list()` and filtered client-side, and calls `moveScope`.
- Test: `deletion_impact_view_test.dart`, plus extensions of the erasure confirmation, person delete and scope detail tests.

- [ ] **Step 1: Write the failing tests:**
  - `GivenAnImpactWithTwoDeletedScopes_WhenConfirmingErasure_ThenBothAreListedWithTheirCounts`;
  - `GivenNoScopesAffected_ThenTheConfirmationIsUnchanged`;
  - `GivenAFrozenScope_ThenItsOtherOwnersAreNamed`;
  - `GivenAHolderlessBilledScope_WhenASystemAdminMovesIt_ThenMoveScopeIsCalled`;
  - `GivenThreeWindowSizesAndLargeText_ThenNothingOverflows`.
- [ ] **Step 2: Run** them. Expected: they fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** the touched test files. Expected: they pass.
- [ ] **Step 5: Commit:** `feat: show what a deletion takes`.

### Task 19: Documents, changelog and pull request

**Files:**
- Modify: `docs/requirements/Use Case Specification Document.md`. Add UI-47, UI-48 (read-only) and UI-50; amend UI-42 and UI-46, the scope screens, and the traceability.
- Modify: `System Requirements Document.md`: the FR ids, the screen inventory and the authorization matrix.
- Modify: `assets/legal/` privacy notice → 1.5, matching heimdall-api's text.
- Modify: `CHANGELOG.md` under `[Unreleased]`, with `### Upgrading`: "Requires heimdall-api with customer accounts; release them together."

- [ ] **Step 1:** Write the documents and the changelog.
- [ ] **Step 2:** Run `flutter analyze`, `dart format --output=none --set-exit-if-changed lib test` and `flutter test`. Expected: no issues, and every test passes.
- [ ] **Step 3:** Commit `docs: specify customer screens (stage 2a)`, push, and open the pull request into `develop`.

---

## heimdall-docs

### Task 20: The customer accounts flow

**Files:**
- Create: `content/en/docs/api/flows/customer-accounts.md`. Cover:
  - customer invitations and sign-up;
  - the account statuses in 2a;
  - customers' scopes and per-account names;
  - the limits and who counts;
  - what deleting a customer takes with it, frozen scopes and moving them (UC-82);
  - free plans;
  - inviting from the waiting list.

  Add it beside `waiting-list.md` in the section's index.
- Modify: `content/en/docs/api/flows/waiting-list.md`: the "Inviting comes with customer accounts" paragraph now describes Invite and `InvitedAt`.

- [ ] **Step 1:** Write the pages.
- [ ] **Step 2:** Run `PATH=$PWD/node_modules/.bin:$PATH hugo --minify > /tmp/…/hugo.log`, then `python3 scripts/check_site.py --public public --build-log /tmp/…/hugo.log`. Expected: 0 problems. Remove `public/` afterwards.
- [ ] **Step 3:** Commit `docs: add customer accounts`, push, and open the pull request into `main`. The page must not be merged before the API release.
