# Waiting List and Public Page Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship project 1 of the paid-service design: a double-opt-in waiting list in heimdall-api (UC-70 to UC-73)
and, in heimdall-ui, the public `/welcome` page, the confirm/leave pages, the legal pages and the System Admin's
waiting-list tab (UI-45, UI-46).

**Architecture:** heimdall-api gains one table (`WaitingListEntry`), an anonymous join endpoint that answers at
once and does its work after the response through an in-process queue (the UC-47 `RegistrationQueue` pattern),
anonymous confirm/leave endpoints keyed by a hashed single-use-style token, a System-Admin list/remove pair,
and two purge rules in the existing token purge. heimdall-ui consumes them through the regenerated client.

**Tech Stack:** .NET 10, EF Core + PostgreSQL, FluentValidation, ArturRios.* libraries, xUnit +
Testcontainers; Flutter 3.50.1, Riverpod, go_router, the generated `heimdall_api_client`.

**Spec:** `docs/superpowers/specs/2026-12-03-paid-service-design.md` (§5 is this plan's scope; §6 is project 2
and is **not** built here).

## Global Constraints

- Branches: heimdall-api `feature/paid-service` (holds the spec already), heimdall-ui
  `feature/ui-45-46-waiting-list`, heimdall-docs `feature/waiting-list`. Pull requests into `develop`
  (heimdall-docs: as its CONTRIBUTING.md says). Merge only on the owner's approval.
- Commits: lowercase Conventional Commits, subject ≤ 50 chars, body wrapped at 72 saying why, **no
  attribution lines**.
- Tests first; names `GivenX_WhenY_ThenZ`; API unit tests `[UnitFact]`, functional `[FunctionalFact]` in
  `[Collection(nameof(FunctionalCollection))]` classes taking `PostgresFixture db`.
- Run functional tests one class at a time:
  `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~<Class>"`.
  Never two repositories' builds or suites at once.
- Public identifiers only on the wire. Writes through `AddAuditedCommandHandler`. Messages as constants in
  `Shared/Messages/WaitingListMessages.cs` with statuses in `WaitingListMessageMap.cs`.
- No address in any log line (NFR-22).
- Copy fixed by the spec: the invite-only notice "Heimdall is invite-only for now. Leave your email and you'll
  hear from us when there's a place."
- Retention: unconfirmed entry purged 7 days after `CreatedAt`; confirmed entry purged 12 months
  (365 days) after `ConfirmedAt`. Resend to an unconfirmed address at most once an hour.
- Pricing on the page is static until project 2: Starter 1 scope / 1,000 users / $9 mo / $90 yr; Growth 5 /
  10,000 / $29 / $290; Scale 20 / 50,000 / $79 / $790; "Larger needs: contact us" as a `mailto:`
  link to the address in the Privacy Notice's controller contact.
- `InvitedAt` and inviting from the list are project 2: not built here.
- A CHANGELOG entry under `[Unreleased]` in each repository.

## Review Focus

1. **The same address typed twice with different case or spaces** must end as one entry and one email per
   hour, not two entries. Pinned in Task 4 (`GivenTheAddressInOtherCaseAndSpaces_WhenJoined_ThenOneEntry`).
2. **A visitor pressing Join repeatedly** must not flood the address: one email, then nothing for an hour,
   with the same `202` each time. Pinned in Task 4.
3. **A leave link opened after the entry is gone** (left already, or purged) answers the plain invalid-link
   message and the UI shows it, without crashing or saying whether the address was ever listed. Pinned in
   Tasks 5 and 11.
4. **An email scanner that follows links** must not take someone off the list: the leave page acts only on a
   button press, never on load. Pinned in Task 11.
5. **The installed apps (Windows, Linux, Android)** still open on `/login`, not `/welcome`. Pinned in Task 10.

---

## heimdall-api

### Task 1: Requirements and data-protection documents

**Files:**
- Modify: `docs/requirements/Use Case Specification Document.md` (UC-70 to UC-73 in the existing format:
  table, sequence diagram, main flow, alternative flows; §1.1's range "UC-01 through UC-29 and UC-31 through
  UC-73"; the overview diagram; §3 traceability)
- Modify: `docs/requirements/System Requirements Document.md` (a new FR-WL group: FR-WL-01 join, -02 one
  answer for every case, -03 hourly resend budget, -04 confirm, -05 leave, -06 list, -07 remove, -08
  retention; the data model's `WAITING_LIST_ENTRY`; the endpoint table; the authorization matrix)
- Modify: `docs/requirements/Data Retention Schedule Document.md`, `Privacy Notice.md`,
  `Data Protection Document.md` (record of processing: purpose "inviting people to become customers",
  basis consent), `Data Protection Impact Assessment.md`, `Threat Model Document.md` (list stuffing with
  strangers' addresses — answered by double opt-in and the resend budget; enumeration — one answer)
- Modify: `docs/requirements/Operations & Infrastructure Document.md` (`HEIMDALL_WAITING_LIST_URL`)

- [ ] **Step 1:** Write UC-70 (Join), UC-71 (Confirm / Leave), UC-72 (List), UC-73 (Remove) exactly as Tasks
  4 to 6 below specify their endpoints, answers and alternative flows (AF-70a invalid email `400`, AF-71a
  invalid token `400`, AF-73a unknown entry `404`).
- [ ] **Step 2:** Add the FR-WL group, data model, endpoints and matrix rows; the retention rows (7 days
  unconfirmed, 12 months confirmed); the Privacy Notice section; the RoPA entry; the DPIA and threat entries.
- [ ] **Step 3:** Run `npx markdownlint-cli2` the way `ci/` runs it on `docs/` (see `yggdrasil.yml`'s docs
  check) and expect no errors.
- [ ] **Step 4: Commit** `docs: specify the waiting list (uc-70 to uc-73)`

### Task 2: `WaitingListEntry` entity, map and migration

**Files:**
- Create: `src/Domain/ArturRios.Heimdall.Domain/Entities/WaitingListEntry.cs`
- Create: `src/Infrastructure/ArturRios.Heimdall.Data/EntityMaps/WaitingListEntryDbMap.cs`
- Modify: `src/Infrastructure/ArturRios.Heimdall.Data/Configuration/AppDbContext.cs` (`DbSet<WaitingListEntry> WaitingListEntries`)
- Create: migration `AddWaitingList` through `python scripts/migrations.py` (create)
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/WaitingListSchemaTests.cs`

**Interfaces:**
- Produces: `class WaitingListEntry : Entity<long>` with `Guid PublicId` (init, `Guid.NewGuid()`),
  `string Email` (max as `Person.Email`), `string ConfirmationTokenHash` (length `SingleUseTokenHash.Length`),
  `DateTime CreatedAt`, `DateTime? ConfirmedAt`, `DateTime LastEmailSentAt`, `string PrivacyNoticeVersion`.

- [ ] **Step 1: Write the failing schema tests**
  - `GivenAnEntry_WhenAnotherIsInsertedForTheSameAddressInOtherCase_ThenUniqueViolation` (unique index on
    `lower(email)`, created in the migration as `PersonDbMap`'s functional indexes are).
  - `GivenAnEntry_WhenAnotherIsInsertedWithItsTokenHash_ThenUniqueViolation`.
- [ ] **Step 2:** Run `--filter "Category=Functional&FullyQualifiedName~WaitingListSchemaTests"`; expect FAIL
  (table missing).
- [ ] **Step 3:** Add the entity, map (table `waiting_list_entry`, unique `public_id`, unique
  `confirmation_token_hash`), `DbSet`, and generate the migration; add the `lower(email)` unique index in it;
  grant the runtime role row privileges on the table in `scripts/sql` the way the
  `registration_invitation` table's grants were added.
- [ ] **Step 4:** Run the schema tests and `DatabaseRoleTests`; expect PASS.
- [ ] **Step 5: Commit** `feat: add the waiting-list table`

### Task 3: `IWaitingList` atomic writes

**Files:**
- Create: `src/Domain/ArturRios.Heimdall.Domain/Persistence/IWaitingList.cs`
- Create: `src/Infrastructure/ArturRios.Heimdall.Data/Persistence/WaitingList.cs`
- Modify: `src/Infrastructure/ArturRios.Heimdall.Data/Registration/DataServiceCollectionExtensions.cs`
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/WaitingListPersistenceTests.cs`

**Interfaces:**
- Produces:
  - `Task<bool> TryAddAsync(WaitingListEntry entry)` — inserts; `false` (no throw) on the `lower(email)`
    unique violation.
  - `Task<bool> TryRenewUnconfirmedAsync(string email, string newTokenHash, DateTime now, TimeSpan resendAfter)`
    — one conditional `UPDATE … SET confirmation_token_hash, last_email_sent_at = now WHERE lower(email) =
    lower(@email) AND confirmed_at IS NULL AND last_email_sent_at <= now - resendAfter`; `true` when a row
    was touched (NFR-27).
  - `Task<WaitingListEntry?> ConfirmAsync(string tokenHash, DateTime now)` — sets `ConfirmedAt` when null;
    returns the entry (already confirmed is still returned), `null` for no match.
  - `Task<bool> DeleteByTokenAsync(string tokenHash)`; `Task<bool> DeleteAsync(Guid publicId)`.

- [ ] **Step 1: Write the failing tests**
  - `GivenAnUnconfirmedEntryMailedTwoHoursAgo_WhenRenewed_ThenTrueAndTheHashChanges`
  - `GivenAnUnconfirmedEntryMailedTenMinutesAgo_WhenRenewed_ThenFalse`
  - `GivenAConfirmedEntry_WhenRenewed_ThenFalse`
  - `GivenTwoConcurrentRenewals_WhenRun_ThenExactlyOneIsTrue` (use the `PauseBeforeCommit` support as
    `ConcurrentSingleUseTests` does)
  - `GivenAnEntry_WhenAddedAgainInOtherCase_ThenFalse`
  - `GivenAToken_WhenConfirmedTwice_ThenTheFirstConfirmedAtIsKept`
- [ ] **Step 2:** Run the class; expect FAIL.
- [ ] **Step 3:** Implement `WaitingList` with `ExecuteUpdateAsync`/`ExecuteDeleteAsync` as
  `RegistrationInvitations` does; register it scoped.
- [ ] **Step 4:** Run the class; expect PASS.
- [ ] **Step 5: Commit** `feat: add waiting-list atomic writes`

### Task 4: Join the waiting list (UC-70)

**Files:**
- Create: `src/Application/ArturRios.Heimdall.Command/Input/JoinWaitingListCommand.cs` (`string? Email`,
  `[JsonIgnore] string PrivacyNoticeVersion`)
- Create: `.../Input/Validation/JoinWaitingListCommandValidator.cs` (the person-email rules
  `CreateUserCommandValidator` applies to `Email`)
- Create: `.../Output/JoinWaitingListCommandOutput.cs` (empty marker; the anonymous answer carries no data)
- Create: `.../Handlers/JoinWaitingListCommandHandler.cs`
- Create: `.../Services/IWaitingListConfirmationSender.cs` with
  `record WaitingListConfirmationEmail(string To, string ConfirmUrl, string LeaveUrl)` and
  `Task SendAsync(WaitingListConfirmationEmail email)`
- Create: `.../Services/IWaitingListQueue.cs` (`bool TryEnqueue(JoinWaitingListCommand command)`)
- Create: `src/Presentation/ArturRios.Heimdall.WebApi/Email/WaitingListQueue.cs`, `WaitingListDispatcher.cs`
  (copies of `RegistrationQueue`/`RegistrationDispatcher`'s shape),
  `LoggingWaitingListConfirmationSender.cs`, `MailgunWaitingListConfirmationSender.cs`
- Create: `src/Presentation/ArturRios.Heimdall.WebApi/Controllers/WaitingListController.cs`
- Create: `src/Application/ArturRios.Heimdall.Shared/Messages/WaitingListMessages.cs`, `WaitingListMessageMap.cs`
- Modify: `EmailRegistrationExtensions.cs` (both senders, queue singleton, dispatcher hosted service),
  `CommandServiceCollectionExtensions.cs`
- Test: `tests/.../WaitingListControllerJoinTests.cs`, `tests/.../MailgunWaitingListConfirmationSenderTests.cs`,
  `tests/Application/ArturRios.Heimdall.Command.Tests/JoinWaitingListCommandValidatorTests.cs`

**Interfaces:**
- Consumes: `IWaitingList` (Task 3), `SingleUseToken.New()`, `SingleUseTokenHash.Of(string)`.
- Produces: `POST /api/waiting-list` `{ email }` → always `202` with
  `WaitingListMessages.JoinAccepted = "Thanks. If the address is new, a confirmation email is on its way."`
  for a valid body; `400` with `WaitingListMessages.EmailInvalid` for an invalid one. Config
  `HEIMDALL_WAITING_LIST_URL` (heimdall-ui's base, e.g. `https://heimdall.example/waiting-list`): links are
  `{url}/confirm?token={token}` and `{url}/leave?token={token}`.

- [ ] **Step 1: Write the failing tests**
  - Validator: `GivenAMalformedEmail_WhenValidated_ThenEmailInvalid`, `GivenNoEmail_WhenValidated_ThenEmailInvalid`.
  - Functional (poll for the dispatcher with `Poll`, read mail from the logging sender's capture as
    `AuthControllerRegisterTests` does):
    - `GivenANewAddress_WhenJoined_Then202AndOneUnconfirmedEntryAndOneEmail`
    - `GivenTheAddressInOtherCaseAndSpaces_WhenJoined_ThenOneEntry`
    - `GivenAnUnconfirmedEntryMailedNow_WhenJoinedAgain_ThenTheSame202AndNoSecondEmail`
    - `GivenAnUnconfirmedEntryMailedTwoHoursAgo_WhenJoinedAgain_ThenANewLinkIsSentAndTheOldTokenNoLongerConfirms`
    - `GivenAConfirmedEntry_WhenJoinedAgain_ThenTheSame202AndNoEmail`
    - `GivenAnInvalidEmail_WhenJoined_Then400EmailInvalid`
    - `GivenEachCase_WhenJoined_ThenTheResponseBodiesAreIdentical` (new, unconfirmed, confirmed)
    - `GivenTheAnonymousLimit_WhenExceeded_Then429` (the `AuthAnonymous` policy)
  - Sender: `GivenAnEmail_WhenSent_ThenBothLinksAreInTheBodyAndNoAddressIsLogged`.
- [ ] **Step 2:** Run each class; expect FAIL.
- [ ] **Step 3:** Implement. The controller validates synchronously (so `400` is immediate), stamps
  `PrivacyNoticeVersion` from the current notice version used at registration, enqueues, and answers `202`.
  The handler (run by the dispatcher, audited, anonymous actor, target the entry): `TryAddAsync` a new entry
  with a fresh token and `LastEmailSentAt = now`, then send; if it already exists, `TryRenewUnconfirmedAsync`
  with one hour and send only when it returns `true`.
- [ ] **Step 4:** Run each class; expect PASS.
- [ ] **Step 5: Commit** `feat: join the waiting list (uc-70)`

### Task 5: Confirm and leave (UC-71)

**Files:**
- Create: `ConfirmWaitingListEntryCommand` / `LeaveWaitingListCommand` (`string? Token`) with handlers,
  validators (token required) and outputs in the Command project
- Modify: `WaitingListController.cs`, `WaitingListMessages.cs`, `WaitingListMessageMap.cs`,
  `CommandServiceCollectionExtensions.cs`
- Test: `tests/.../WaitingListControllerConfirmAndLeaveTests.cs`

**Interfaces:**
- Produces: `POST /api/waiting-list/confirm` `{ token }` → `200` `Confirmed = "Your place on the waiting list
  is confirmed."`; `POST /api/waiting-list/leave` `{ token }` → `200` `Left = "You've left the waiting
  list."`; both `400` `InvalidLink = "This link isn't valid."` for an unknown, malformed or missing token.
  Both rate-limited `AuthAnonymous`.

- [ ] **Step 1: Write the failing tests**
  - `GivenAnUnconfirmedEntry_WhenConfirmed_Then200AndConfirmedAtSet`
  - `GivenAConfirmedEntry_WhenConfirmedAgain_Then200AndConfirmedAtUnchanged`
  - `GivenAnUnknownToken_WhenConfirmed_Then400InvalidLink`
  - `GivenAnEntry_WhenLeft_Then200AndTheEntryIsGone`
  - `GivenAnEntryAlreadyLeft_WhenLeftAgain_Then400InvalidLink`
  - `GivenAConfirmedEntry_WhenLeftWithItsToken_Then200` (the token stays valid for leaving)
  - `GivenEachWrite_WhenDone_ThenAnAuditEntryNamesTheEntryAndNoAddress`
- [ ] **Step 2:** Run; expect FAIL.
- [ ] **Step 3:** Implement with `IWaitingList.ConfirmAsync` / `DeleteByTokenAsync` over
  `SingleUseTokenHash.Of(token)`.
- [ ] **Step 4:** Run; expect PASS.
- [ ] **Step 5: Commit** `feat: confirm or leave the waiting list (uc-71)`

### Task 6: List and remove (UC-72, UC-73)

**Files:**
- Create: `src/Application/ArturRios.Heimdall.Query/Input/ListWaitingListQuery.cs` (paging as the other list
  queries, `bool? Confirmed`, default `true`), `.../Output/WaitingListEntryOutput.cs` (`Guid Id`,
  `string Email`, `DateTime JoinedAt`, `DateTime? ConfirmedAt`), `.../Handlers/ListWaitingListQueryHandler.cs`
- Create: `RemoveWaitingListEntryCommand` (`[JsonIgnore] Guid EntryId`) + handler + output
- Modify: `WaitingListController.cs`, registrations, message map
- Test: `tests/.../WaitingListControllerListAndRemoveTests.cs`

**Interfaces:**
- Produces: `GET /api/waiting-list?pageNumber&pageSize&confirmed=` → `PaginatedOutput<WaitingListEntryOutput>`,
  oldest first; `DELETE /api/waiting-list/{entryId:guid}` → `200` `EntryRemoved = "The entry was removed."`,
  `404` `EntryNotFound = "Waiting-list entry not found."`. Both `[RoleRequirement((int)Roles.SystemAdmin)]`.

- [ ] **Step 1: Write the failing tests**
  - `GivenConfirmedAndUnconfirmedEntries_WhenListedByDefault_ThenOnlyConfirmedOldestFirst`
  - `GivenConfirmedFalse_WhenListed_ThenOnlyUnconfirmed`
  - `GivenAnEntry_WhenListed_ThenNoTokenHashOnTheWire`
  - `GivenAnEntry_WhenRemoved_Then200AndGone`; `GivenAnUnknownId_WhenRemoved_Then404`
  - `GivenAScopeAdminOrUser_WhenListingOrRemoving_Then403`; `GivenNoToken_WhenListing_Then401`
- [ ] **Step 2:** Run; expect FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run; expect PASS.
- [ ] **Step 5: Commit** `feat: list and remove waiting-list entries`

### Task 7: Retention

**Files:**
- Modify: `src/Application/ArturRios.Heimdall.Command/Handlers/PurgeExpiredTokensCommandHandler.cs` and its
  output (`int WaitingListEntriesPurged`), the summary line `TokenRetentionService` logs
- Test: `tests/.../TokenRetentionPurgeTests.cs`, `TokenRetentionSummaryTests.cs`

- [ ] **Step 1: Write the failing tests**
  - `GivenAnUnconfirmedEntryEightDaysOld_WhenPurged_ThenGone`; `…SixDaysOld…_ThenKept`
  - `GivenAnEntryConfirmed366DaysAgo_WhenPurged_ThenGone`; `…364DaysAgo…_ThenKept`
  - the summary counts the purged entries
- [ ] **Step 2:** Run both classes; expect FAIL.
- [ ] **Step 3:** Add two batched deletes in the handler's existing batch loop (fixed periods, not the token
  grace: 7 days after `CreatedAt` when `ConfirmedAt` is null; 365 days after `ConfirmedAt`).
- [ ] **Step 4:** Run; expect PASS.
- [ ] **Step 5: Commit** `feat: purge ended waiting-list entries`

### Task 8: Contract, clients, changelog and pull request

**Files:**
- Modify: `docs/openapi/heimdall.json` (`python scripts/openapi.py` as CONTRIBUTING.md says)
- Create: `api-client/http/…` and `api-client/bruno/Waiting List/…` requests for the five endpoints
- Modify: `CHANGELOG.md` (`[Unreleased]` → Added), `README.md` (a *Waiting List* tracker section, UC-70 to
  UC-73), the env-file examples under `docker/` with `HEIMDALL_WAITING_LIST_URL`

- [ ] **Step 1:** Regenerate the OpenAPI document; run the contract test that guards it
  (`--filter "FullyQualifiedName~OpenApi"`); expect PASS.
- [ ] **Step 2:** `dotnet build src/ArturRios.Heimdall.sln` with no warnings; `--filter Category=Unit`
  PASS; `ci/test.sh` (sharded functional suite) PASS.
- [ ] **Step 3: Commit** `docs: record the waiting list in the changelog`
- [ ] **Step 4:** Push; open the PR into `develop` (what, why, how tested, owner's after-merge step: set
  `HEIMDALL_WAITING_LIST_URL` in each env file); read the Jenkins status with
  `tea api repos/artur-rios/heimdall-api/commits/<sha>/status` until green.

## heimdall-ui

### Task 9: Client and repository

**Files:**
- Modify: `api/heimdall.json`, `packages/heimdall_api_client/lib/**` (via
  `dart run tool/refresh_openapi.dart ../heimdall-api/docs/openapi/heimdall.json` then
  `dart run tool/generate_api_client.dart`)
- Create: `lib/features/waiting_list/domain/waiting_list_repository.dart`,
  `lib/features/waiting_list/domain/waiting_list_entry.dart`,
  `lib/features/waiting_list/data/waiting_list_repository_impl.dart`
- Modify: `lib/main.dart` (provider override, as `aboutRepositoryProvider`)
- Test: `test/features/waiting_list/data/waiting_list_repository_impl_test.dart`

**Interfaces:**
- Produces: `abstract interface class WaitingListRepository` with
  `Future<Result<String>> join(String email)` (the server's message),
  `Future<Result<String>> confirm(String token)`, `Future<Result<String>> leave(String token)`,
  `Future<Result<Page<WaitingListEntry>>> list({required int page, required int pageSize, bool confirmed = true})`,
  `Future<Result<void>> remove(String entryId)`; `waitingListRepositoryProvider`.
  `WaitingListEntry { String id; String email; DateTime joinedAt; DateTime? confirmedAt; }`.
  Use the existing paging type the invitation repository returns.

- [ ] **Step 1:** Write the failing tests: each method maps a success envelope, a `400` to a
  `FailureResult` carrying the server's message, and a network error to `FailureKind.unreachable` (as
  `registration_invitation_repository_impl_test.dart` does).
- [ ] **Step 2:** `flutter test test/features/waiting_list`; expect FAIL.
- [ ] **Step 3:** Regenerate the client; implement.
- [ ] **Step 4:** `flutter test test/features/waiting_list test/api_client`; expect PASS.
- [ ] **Step 5: Commit** `feat: add the waiting-list repository`

### Task 10: The public page (UI-45)

**Files:**
- Create: `lib/features/welcome/presentation/welcome_screen.dart`,
  `lib/features/welcome/presentation/waiting_list_form.dart`,
  `lib/features/welcome/presentation/waiting_list_form_controller.dart`,
  `lib/features/welcome/domain/plans.dart` (the static plan table from Global Constraints)
- Modify: `lib/app/router.dart` (`const String welcomeRoute = '/welcome'`, in `publicRoutes`; `GoRoute`;
  `redirectFor` gains `bool web = kIsWeb` and sends `Unauthenticated()` at `/` to `welcomeRoute` when `web`)
- Modify: `lib/features/auth/presentation/login_screen.dart` (a link to `/welcome` beside About, web only)
- Test: `test/features/welcome/presentation/welcome_screen_test.dart`,
  `.../waiting_list_form_controller_test.dart`, `test/app/router_test.dart`

**Interfaces:**
- Consumes: `WaitingListRepository.join`.
- Produces: `welcomeRoute`.

- [ ] **Step 1: Write the failing tests**
  - Router: `givenSignedOutOnWeb_whenOpeningRoot_thenWelcome`, `givenSignedOutOnDesktop_whenOpeningRoot_thenLogin`,
    `givenSignedIn_whenOpeningWelcome_thenNoRedirect`.
  - Screen: shows the sections in order (what it is, the projects with links to heimdall-api, heimdall-ui
    and the docs site, the three plans with monthly and yearly prices, the invite-only sentence verbatim, the
    form, the footer links: sign in, About, documentation, `/privacy`, `/terms`, `/refunds`).
  - Form: an invalid address is refused before sending; a success shows the server's message and clears the
    field; a failure shows the error and **keeps the typed address**; the submit button is disabled while
    sending; the consent line links `/privacy`.
- [ ] **Step 2:** `flutter test` on those files; expect FAIL.
- [ ] **Step 3:** Implement within the existing theme and `AdaptiveScaffold` breakpoints.
- [ ] **Step 4:** Run; expect PASS. `flutter analyze` clean.
- [ ] **Step 5: Commit** `feat(ui-45): add the public page`

### Task 11: Confirm and leave pages

**Files:**
- Create: `lib/features/waiting_list/presentation/waiting_list_confirm_screen.dart`,
  `.../waiting_list_leave_screen.dart`
- Modify: `lib/app/router.dart` (`/waiting-list/confirm`, `/waiting-list/leave`, both public; the token from
  `?token=`)
- Test: `test/features/waiting_list/presentation/…_test.dart`

- [ ] **Step 1: Write the failing tests**
  - Confirm: calls `confirm` once on load and shows the message; with no token shows "This link isn't valid."
    without calling; a failure shows the server's message and a link to `/welcome`.
  - Leave: **does not call `leave` on load**; calls it on the button press; shows the message after; an
    invalid-link answer is shown as-is.
- [ ] **Step 2:** Run; expect FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run; expect PASS.
- [ ] **Step 5: Commit** `feat: add the waiting-list link pages`

### Task 12: Terms and refund pages

**Files:**
- Create: `assets/legal/terms_of_service.md`, `assets/legal/refund_policy.md` (drafts, each headed
  "Draft — pending the owner's review"; they state Paddle is the merchant of record and Paddle's buyer terms
  govern payment)
- Create: `lib/features/legal/presentation/legal_document_screen.dart` (renders an asset as
  `PrivacyNoticeScreen` does)
- Modify: `pubspec.yaml` (assets), `lib/app/router.dart` (`/terms`, `/refunds`, public)
- Test: `test/features/legal/presentation/legal_document_screen_test.dart`

- [ ] **Step 1:** Failing test: each route renders its asset's first heading; both are public signed out.
- [ ] **Step 2:** Run; expect FAIL. **Step 3:** Implement. **Step 4:** Run; expect PASS.
- [ ] **Step 5: Commit** `feat: add draft terms and refund pages`

### Task 13: The System Admin's waiting-list tab (UI-46)

**Files:**
- Create: `lib/features/waiting_list/presentation/waiting_list_screen.dart`,
  `.../waiting_list_controller.dart` (on the shared `PagedListController`)
- Modify: `lib/app/router.dart` (`/system-settings/waiting-list`), `system_settings_screen.dart` (a link
  to it beside the invitations link)
- Test: `test/features/waiting_list/presentation/waiting_list_screen_test.dart`,
  `.../waiting_list_controller_test.dart`

- [ ] **Step 1: Write the failing tests:** lists email, joined, confirmed; the confirmed/unconfirmed filter;
  multi-select **Remove** asks through `ConfirmDialog` and removes each; a removal failure is shown per entry;
  no **Invite** action exists yet; route reachable only by a System Admin (`route_access_test.dart`).
- [ ] **Step 2:** Run; expect FAIL. **Step 3:** Implement. **Step 4:** Run; expect PASS.
- [ ] **Step 5: Commit** `feat(ui-46): add the waiting-list screen`

### Task 14: Documents, changelog and pull request

**Files:**
- Modify: `docs/requirements/Use Case Specification Document.md` (UI-45, UI-46; the range "UI-01 … UI-46"),
  `System Requirements Document.md` (screen inventory, matrix), `CHANGELOG.md`, `README.md`

- [ ] **Step 1:** Write UI-45 and UI-46 as Tasks 10 to 13 built them.
- [ ] **Step 2:** `flutter analyze` clean; `flutter test` all PASS; `ci-check` the web build check if
  `yggdrasil.yml` has one.
- [ ] **Step 3: Commit** `docs: specify ui-45 and ui-46`; push; PR into `develop` after the heimdall-api PR
  is merged (the client needs its OpenAPI on `develop`); wait for green.

## heimdall-docs

### Task 15: Site copies

- [ ] **Step 1:** Refresh the copied requirements of both repositories and the OpenAPI document as its
  CONTRIBUTING.md says; add the waiting-list flow (join → email → confirm) to the flows page.
- [ ] **Step 2:** `npm ci`, then `PATH=$PWD/node_modules/.bin:$PATH hugo`; expect a clean build.
- [ ] **Step 3: Commit** `docs: add the waiting list`; PR as that repository's flow says, held until the
  heimdall-api and heimdall-ui releases (merging it deploys the site).
