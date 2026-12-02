# Registration Invitations (heimdall-api) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship invite mode in heimdall-api: four scope registration modes, Heimdall's own Closed/InviteOnly
System Admin sign-up, single-use address-bound invitation codes (send, list, revoke, check, redeem by
password or Google), and `GET /api/about` for the UI's About page.

**Architecture:** New `RegistrationModes` on `Scope`, a single-row `SystemSettings`, and one
`RegistrationInvitation` table (nullable scope = Heimdall). Commands go through the audited handler
decorator. Single-spend and charge-before-compare writes use conditional `ExecuteUpdate`, as
`AtomicWrites` and `ScopeOwnerInvitations` already do. A redeemed code creates the identity, already
verified, in the same transaction that spends the code.

**Tech Stack:** .NET 10, ASP.NET Core, EF Core + PostgreSQL (Npgsql), FluentValidation,
ArturRios.Mediator / Output / Util.Test, xUnit, Moq, Testcontainers.

**Spec:** `docs/superpowers/specs/2026-12-02-registration-invitations-design.md`. Read §5 before any
task. Issue: <https://git.techcraftsmen.net/artur-rios/heimdall-api/issues/315>. Branch:
`feature/registration-invitations` (already created from `develop`; the spec is committed on it).

## Global Constraints

- Enum values: `RegistrationModes { Closed = 0, OpenWithoutInvites = 1, InviteOnly = 2, OpenWithInvites = 3 }`.
  Heimdall accepts only `Closed` and `InviteOnly`.
- A mode *accepts invitations* when it is `InviteOnly` or `OpenWithInvites`. It is *open to self-registration*
  (UC-47) when it is `OpenWithInvites` or `OpenWithoutInvites`.
- `GoogleSignInEnabled` ⇒ mode ≠ `Closed` (a check constraint, plus `409`s both ways).
- The code is 16 Crockford base32 characters (80 bits), displayed `XXXX-XXXX-XXXX-XXXX`. Matching ignores
  case, hyphens and whitespace, and maps O→0, I/L→1. Stored only as `SingleUseTokenHash.Of(canonical)`
  (64-char hex).
  *(The spec says 12 characters. 16 is used because `RecoveryCodes.Encode` takes whole 5-byte groups. The
  spec is updated in Task 1.)*
- Lifetime per send: 3600–2592000 s, default 604800 s, refused (`400`) outside the bounds. Addresses per
  send: 1–50. Wrong-address attempts per code: 5. Ended invitations are purged 30 days after they end.
  Send cooldown per (target, address): `AdminEmailOptions.Cooldown` (`HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`).
- New env vars: `HEIMDALL_REGISTRATION_INVITATION_URL` and `HEIMDALL_ADMIN_INVITATION_URL` (both optional; no
  base means the email carries only the code).
- The Privacy Notice moves to version `1.3`, and `LegalBasisRecorder.CurrentPrivacyNoticeVersion = "1.3"`.
- `selfRegistrationEnabled` stays in every scope output, computed as "open to self-registration".
  `PUT /api/scopes/{id}/self-registration` stays: `true` → `OpenWithoutInvites`, `false` → `Closed`.
- Tests: `[UnitFact]` / `[FunctionalFact]`, names `GivenX_WhenY_ThenZ` with `// Given / When / Then`
  comments. Functional tests extend `WebApiTest<Program>(EnvironmentType.Local)` in
  `[Collection(nameof(FunctionalCollection))]` and use `Seeds`, `TestTokens`, `Gateway`.
- Commits: lowercase Conventional Commits, a subject of at most 50 characters, a body at 72 saying why, no
  attribution lines.
- Never run the whole WebApi functional suite in one process. Run one class at a time with
  `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~<Class>"`, or the
  whole thing through `ci/test.sh`.
- Format gate: `dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --exclude-diagnostics CS8618`.

## Review Focus

1. **Two registrations with one code at the same moment** must create exactly one identity. The other
   gets `400` invalid code. Test in Task 7: `GivenOneCode_WhenTwoRegistrationsRaceIt_ThenExactlyOneIdentityExists`.
2. **A code pasted with different case, spaces, hyphens or an O for a 0** must still match.
   Test in Task 3: `GivenACodeInLowerCaseWithSpacesAndOForZero_WhenDigested_ThenItMatchesTheIssuedDigest`.
3. **Re-inviting an address whose earlier invite expired or was exhausted** must succeed and leave only
   the new code working, and the old one is listed as Expired or Exhausted, not Revoked.
   Test in Task 5: `GivenAnExpiredInvitation_WhenTheAddressIsInvitedAgain_ThenTheOldOneListsAsExpiredAndOnlyTheNewCodeWorks`.
4. **An older client that `PUT`s email-links without `registrationInvitationUrl`** must not wipe it.
   Test in Task 4: `GivenAStoredInvitationUrl_WhenEmailLinksArePutWithoutIt_ThenItIsKept`.
5. **Register by code where the address differs only in case** from the invited one must succeed and
   not charge an attempt. Test in Task 7: `GivenTheInvitedAddressInOtherCase_WhenRegistering_ThenCreatedAndNoAttemptCharged`.

---

### Task 1: Specify the use cases (requirements documents)

The spec comes before the code (Development Workflow). These are documents only. Later tasks implement
exactly what this writes down.

**Files:**
- Modify: `docs/requirements/Use Case Specification Document.md`
  - add UC-62…UC-69 after UC-61, in the UC-47 format (field table, mermaid sequence diagram, numbered
    main flow, AF table);
  - amend UC-24 (`409` on a Closed scope), UC-25 (the code, per mode) and UC-47 (precondition = open
    mode; pointer to UC-68);
  - §1.1 range, §1.3 overview diagram (new subgraph "Registration Invitations"), §3 traceability.
- Modify: `docs/requirements/System Requirements Document.md`
  - §3.8a: FR-SR-01/02 reworded to `RegistrationMode`; FR-SR-10 gains `RegistrationInvitationUrl` and
    the omitted-keeps rule.
  - New §3.8b *Registration Invitations*, FR-RI-01…FR-RI-n: one requirement per rule of spec §5.1–§5.3,
    with this plan's Global Constraints values.
  - §4.0 identifiers, §4.1 ERD (`REGISTRATION_INVITATION`, `SYSTEM_SETTINGS`, `SCOPE.RegistrationMode`),
    new §4.x field tables.
  - §5 endpoint tables, including a new §5.x "System endpoints" and `GET /api/about`.
  - §7 authorization matrix rows; NFR-27's list gains FR-RI's single-spend and attempt budget; §9
    traceability.
- Modify: `docs/superpowers/specs/2026-12-02-registration-invitations-design.md`, §5.2: 12 → 16
  characters, with the reason.

- [ ] **Step 1:** Write the UC and FR text. Each AF names its status code and message text, and the
  message texts are the constants Tasks 2–9 declare. Copy them from the message table below, so code and
  spec agree.

| Constant (class) | Text | Status |
| --- | --- | --- |
| `RegistrationModeRequired` (ScopeMessages) | "Registration mode is required." | 400 |
| `RegistrationModeUpdatedSuccessfully` (ScopeMessages) | "Registration mode updated successfully." | 200 |
| `CloseRequiresGoogleSignInOff` (ScopeMessages) | "Turn off Google sign-in before closing registration." | 409 |
| `GoogleSignInRequiresOpenRegistration` (ScopeMessages) | "Open the scope's registration before enabling Google sign-in." | 409 |
| `HeimdallModeNotAllowed` (RegistrationInvitationMessages) | "Heimdall's registration can only be Closed or InviteOnly." | 400 |
| `HeimdallRegistrationModeUpdated` (RegistrationInvitationMessages) | "Heimdall's registration mode updated successfully." | 200 |
| `EmailsRequired` | "At least one email address is required." | 400 |
| `TooManyEmails` | "At most 50 email addresses can be invited at once." | 400 |
| `LifetimeOutOfRange` | "An invitation must be valid for between 1 hour and 30 days." | 400 |
| `InvitationsNotAccepted` | "Registration here doesn't accept invitations." | 409 |
| `InvitationsProcessed` | "Invitations processed." | 200 |
| `InvitationNotFound` | "Invitation not found." | 404 |
| `InvitationAlreadyUsed` / `…Revoked` / `…Expired` | "This invitation was already used." / "…was already revoked." / "…has already expired." | 409 |
| `InvitationRevoked` | "Invitation revoked." | 200 |
| `RegistrationByInvitationOnly` (AuthMessages) | "This scope accepts registrations by invitation only." | 403 |
| `InvitationCodeInvalid` (AuthMessages) | "This invitation code is not valid." | 400 |
| `AddressAlreadyRegistered` (AuthMessages) | "This address already has an account. Sign in instead." | 409 |
| `AccountCreated` (AuthMessages) | "Your account is ready. You can sign in now." | 201 |
| `AdminRegistrationClosed` (AuthMessages) | "Sign-up is closed." | 403 |

  Unmarked rows go in a new `RegistrationInvitationMessages` class.
- [ ] **Step 2:** Update the spec's code length.
- [ ] **Step 3: Commit.** `docs: specify registration invitation use cases`.

---

### Task 2: Domain model, schema and migration

**Files:**
- Create: `src/Domain/ArturRios.Heimdall.Domain/Enums/RegistrationModes.cs`
- Create: `src/Domain/ArturRios.Heimdall.Domain/Enums/RegistrationInvitationStatuses.cs`
  (`Pending, Used, Revoked, Expired, Exhausted`)
- Create: `src/Domain/ArturRios.Heimdall.Domain/Entities/RegistrationInvitation.cs`
- Create: `src/Domain/ArturRios.Heimdall.Domain/Entities/SystemSettings.cs`
- Modify: `src/Domain/ArturRios.Heimdall.Domain/Entities/Scope.cs`: remove `SelfRegistrationEnabled`; add
  `RegistrationModes RegistrationMode`, `string? RegistrationInvitationUrl` (MaxLength 2048), and
  `static Expression<Func<Scope,bool>> OpenToSelfRegistration`.
- Create: `src/Infrastructure/ArturRios.Heimdall.Data/EntityMaps/RegistrationInvitationDbMap.cs`,
  `SystemSettingsDbMap.cs`
- Modify: `ScopeDbMap.cs` (checks), `Configuration/AppDbContext.cs` (two DbSets plus `Configure()` calls)
- Create: the migration `AddRegistrationInvitations` under `src/Infrastructure/ArturRios.Heimdall.Data/Migrations/`
- Modify: every `SelfRegistrationEnabled` reader listed in the Interfaces block below
- Test: `tests/Domain/ArturRios.Heimdall.Domain.Tests/RegistrationInvitationTests.cs`,
  `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/RegistrationInvitationSchemaTests.cs`,
  `RegistrationModeMigrationTests.cs`, and `PersonalDataPurposeTests.cs` (add the entity)
- Docs: `docs/requirements/Data Protection Document.md` §5.1 (purpose of `registration_invitation.email`,
  `invited_by_person_id`, `registered_*`), `Data Retention Schedule Document.md` (30 days after end)

**Interfaces:**
- Produces:
  - `public static bool AcceptsInvitations(this RegistrationModes mode)` and
    `public static bool OpensSelfRegistration(this RegistrationModes mode)` in `RegistrationModes.cs`, as
    an extension class `RegistrationModesExtensions`.
  - `RegistrationInvitation`:
    - `long Id`; `Guid PublicId`; `long? ScopeId`; `Scope? Scope`; `string Email`;
      `string CodeHash` (64);
    - `long? InvitedByPersonId`; `Person? InvitedBy`; `DateTime CreatedAt`, `ExpiresAt`;
      `DateTime? UsedAt`, `RevokedAt`; `int FailedAttempts`;
    - `Guid? RegisteredPersonPublicId`, `RegisteredGoogleUserPublicId`;
    - `const int MaxFailedAttempts = 5`;
    - `static Expression<Func<RegistrationInvitation,bool>> OpenAt(DateTime now)`, true when
      `UsedAt == null && RevokedAt == null && ExpiresAt > now && FailedAttempts < 5`;
    - `RegistrationInvitationStatuses StatusAt(DateTime now)`, with precedence Used → Exhausted
      (`FailedAttempts >= 5`) → Expired (`ExpiresAt <= (RevokedAt ?? now)`) → Revoked → Pending.
  - `SystemSettings`: `long Id` (always 1), `RegistrationModes RegistrationMode`, `DateTime UpdatedAt`;
    `const long SingletonId = 1`.
  - `Scope.OpenToSelfRegistration` = `s => s.RegistrationMode == OpenWithInvites || s.RegistrationMode == OpenWithoutInvites`.
- Readers to switch from `SelfRegistrationEnabled`:
  - gates `RegisterCommandHandler.cs:52`, `RegistrationProcessor.cs:76` and
    `PendingRegistrationConfirmer.cs:183`, which become `OpenToSelfRegistration`. RegisterCommandHandler's
    full rewrite comes in Task 7; here only keep it compiling and behaving as today for open and closed
    scopes;
  - the outputs of `CreateScope`, `UpdateScope`, `SetScopeEmailLinks`, `SetSelfRegistration`, and the
    Query `ScopeOutput` via `GetScopeByIdQueryHandler` / `ListScopesQueryHandler`: keep
    `SelfRegistrationEnabled` (computed) and **add** `RegistrationModes RegistrationMode` and
    `string? RegistrationInvitationUrl`;
  - test `Support/Seeds.cs` `ScopeOptions`: replace the bool with `RegistrationModes RegistrationMode`
    (default `Closed`), plus a `bool SelfRegistrationEnabled` init-only shim that maps to it, so the
    existing tests keep compiling;
  - `Support/InMemoryAtomicWrites.cs`.
- `IAtomicWrites.TrySetSelfRegistrationAsync` is replaced by
  `Task<bool> TrySetRegistrationModeAsync(Scope scope, RegistrationModes mode, DateTime now)`. The write
  is conditional on `!IsDeleted`, and, when `mode == Closed`, also on `!GoogleSignInEnabled`. It
  returns `false` when no row matched.
- `TrySetGoogleSignInAsync` gains the condition `RegistrationMode != Closed` when enabling.
- `TrySetEmailLinksAsync` gains a `string? registrationInvitationUrl` parameter, plus a `bool` saying
  whether to write it.

- [ ] **Step 1: Write failing domain tests** in `RegistrationInvitationTests`:
  - `GivenEachEndState_WhenStatusIsRead_ThenPrecedenceIsUsedExhaustedExpiredRevokedPending` (table-driven);
  - `GivenARevocationAfterExpiry_WhenStatusIsRead_ThenExpired`;
  - `GivenFiveFailedAttempts_WhenOpenAtIsEvaluated_ThenFalse`;
  - `GivenEachMode_WhenAcceptsInvitationsAndOpensSelfRegistrationAreRead_ThenTheyMatchTheSpecTable`.
- [ ] **Step 2:** Run `dotnet test tests/Domain/ArturRios.Heimdall.Domain.Tests --filter Category=Unit`.
  Expected: FAIL (types missing).
- [ ] **Step 3:** Add the enums, entities, the expression and the extension methods.
- [ ] **Step 4:** Run step 2's command again. Expected: PASS.
- [ ] **Step 5: Write the maps.**
  - `registration_invitation`:
    - unique index on `code_hash`;
    - FK `scope_id` with `ON DELETE CASCADE`, FK `invited_by_person_id` with `SET NULL`;
    - check `ck_registration_invitation_attempts` `failed_attempts BETWEEN 0 AND 5`;
    - check `ck_registration_invitation_one_end` `used_at IS NULL OR revoked_at IS NULL`.
  - `system_settings`: check `id = 1` and `registration_mode IN (0, 2)`.
  - `scope`:
    - check `registration_mode BETWEEN 0 AND 3`;
    - check `ck_scope_google_requires_open_registration`
      `NOT google_sign_in_enabled OR registration_mode <> 0`;
    - `registration_mode` defaults to 0.
- [ ] **Step 6: Generate the migration.**
  `HEIMDALL_DATA_CONNECTIONSTRING="Host=localhost;Database=design;Username=x;Password=x" dotnet ef migrations add AddRegistrationInvitations --output-dir Migrations --project src/Infrastructure/ArturRios.Heimdall.Data --startup-project src/Infrastructure/ArturRios.Heimdall.Data`
  (`migrations add` doesn't connect).
  Then hand-edit `Up` so that:
  1. it adds `registration_mode`;
  2. it runs `UPDATE heimdall.scope SET registration_mode = CASE WHEN self_registration_enabled THEN 1 WHEN google_sign_in_enabled THEN 2 ELSE 0 END`;
  3. only after that does it add the scope checks and drop `self_registration_enabled`;
  4. it inserts `system_settings (id, registration_mode, updated_at) VALUES (1, 2, now())`;
  5. it creates the partial unique index by raw SQL, with a comment pointing at the map (the
     `PersonDbMap.cs:20-44` precedent):
     `CREATE UNIQUE INDEX ux_registration_invitation_open_address ON heimdall.registration_invitation (COALESCE(scope_id, 0), lower(email)) WHERE used_at IS NULL AND revoked_at IS NULL`.

  `Down` reverses it (`true` where mode ∈ {1,3}).
- [ ] **Step 7: Write the failing schema and migration tests.** Use the `PendingRegistrationMigrationTests`
  pattern: migrate to just before, insert, then migrate the rest.
  - `GivenScopesInEachOldState_WhenMigrated_ThenModesAreOpenWithoutInvitesClosedAndInviteOnly` covers
    (true, *), (false, Google off) and (false, Google on).
  - `GivenAFreshDatabase_WhenMigrated_ThenHeimdallIsInviteOnly`
  - `GivenAClosedScope_WhenGoogleIsSetOnInSql_ThenCheckViolation` (SqlState 23514)
  - `GivenTwoOpenInvitationsForOneAddressAndScope_WhenInserted_ThenUniqueViolation` (23505), and the same
    insert with the first one used succeeds.
  - `GivenSystemSettings_WhenASecondRowOrOpenModeIsInserted_ThenCheckViolation`
  - Add `RegistrationInvitation` to `PersonalDataPurposeTests.s_personalDataEntities`, and write the Data
    Protection §5.1 rows and the Retention row that test demands.
- [ ] **Step 8: Switch the readers** listed in Interfaces.
  - `dotnet build src/ArturRios.Heimdall.sln` must have 0 errors.
  - Run the unit suites with `--filter Category=Unit`. Expected: PASS.
  - Run these one at a time: `RegistrationInvitationSchemaTests`, `RegistrationModeMigrationTests`,
    `PersonalDataPurposeTests`, `ScopeControllerSetSelfRegistrationTests`, `AuthControllerRegisterTests`,
    `AuthControllerConfirmRegistrationTests`. Expected: PASS.
- [ ] **Step 9: Commit.** `feat: add registration modes and invitation schema`.

---

### Task 3: The invitation code

**Files:**
- Create: `src/Application/ArturRios.Heimdall.Shared/Security/CrockfordBase32.cs`. Move `Alphabet`,
  `Encode(ReadOnlySpan<byte>)` and the normalising canonicaliser (strip `-` and whitespace, upper-case,
  O→0, I/L→1, reject anything outside the alphabet) out of `RecoveryCodes`, which then delegates.
  Recovery-code behaviour is unchanged.
- Create: `src/Application/ArturRios.Heimdall.Shared/Security/InvitationCode.cs`
- Test: `tests/Application/ArturRios.Heimdall.Shared.Tests/InvitationCodeTests.cs`. The existing
  `RecoveryCodes` tests must stay green.

**Interfaces:**
- Produces:
  - `public sealed record IssuedInvitationCode(string Display, string Hash)`
  - `public static IssuedInvitationCode InvitationCode.New()`: 10 random bytes, 16 characters, displayed
    in groups of 4.
  - `public static string? InvitationCode.HashOf(string? presented)`: null for anything that doesn't
    canonicalise to 16 alphabet characters; otherwise `SingleUseTokenHash`-equivalent lowercase hex
    SHA-256 of the canonical form. Shared can't see Command, so implement the hex SHA-256 here, and have
    `SingleUseTokenHash.Of` call it if that removes a duplicate.

- [ ] **Step 1: Write the failing tests.**
  - `GivenANewCode_WhenDisplayed_ThenItIsFourGroupsOfFourCrockfordCharacters` (regex
    `^[0-9A-HJKMNP-TV-Z]{4}(-[0-9A-HJKMNP-TV-Z]{4}){3}$`)
  - `GivenACodeInLowerCaseWithSpacesAndOForZero_WhenDigested_ThenItMatchesTheIssuedDigest`
  - `GivenFifteenOrSeventeenCharacters_WhenDigested_ThenNull`
  - `GivenNonAsciiOrPunctuation_WhenDigested_ThenNull`
  - `GivenManyNewCodes_WhenGenerated_ThenAllHashesAreDistinct` (1000 codes)
- [ ] **Step 2:** Run `dotnet test tests/Application/ArturRios.Heimdall.Shared.Tests --filter Category=Unit`.
  Expected: FAIL.
- [ ] **Step 3:** Implement and move the code.
- [ ] **Step 4:** Run the Shared and Command unit tests. Expected: PASS, including the recovery-code tests.
- [ ] **Step 5: Commit.** `feat: add invitation code generation and hashing`.

---

### Task 4: Registration modes: UC-62, UC-63, UC-24 rule and email links

**Files:**
- Create:
  - `Command/Input/SetScopeRegistrationModeCommand.cs`, its validator and handler;
  - `Command/Output/SetScopeRegistrationModeCommandOutput.cs` (the same shape as `SetSelfRegistrationCommandOutput`);
  - `Command/Input/SetHeimdallRegistrationModeCommand.cs`, its validator, handler and output;
  - `Query/Input/GetHeimdallRegistrationModeQuery.cs`, its handler and output.
- Create: `src/Application/ArturRios.Heimdall.Shared/Messages/RegistrationInvitationMessages.cs`,
  `RegistrationInvitationMessageMap.cs`
- Create: `src/Presentation/ArturRios.Heimdall.WebApi/Controllers/SystemController.cs`
  (`[Route("api/system")]`, System Admin only)
- Modify:
  - `SetSelfRegistrationCommandHandler` (maps the bool to a mode, and gets the Closed/Google `409`);
  - `SetGoogleSignInCommandHandler` (the `409` on Closed);
  - `SetScopeEmailLinksCommand` / handler (`RegistrationInvitationUrl`, keep-when-omitted);
  - `ScopeController` (the `PUT {id:guid}/registration-mode` action);
  - `ScopeMessages` / `ScopeMessageMap`;
  - `CommandServiceCollectionExtensions` (audited registrations).
- Test:
  - Command.Tests: `SetScopeRegistrationModeCommandHandlerTests`, `SetHeimdallRegistrationModeCommandHandlerTests`,
    and new cases in `SetGoogleSignInCommandHandlerTests` / `SetSelfRegistrationCommandHandlerTests`;
  - Shared.Tests: `RegistrationInvitationMessageMapTests` (the every-const-mapped reflection check);
  - WebApi.Tests: `ScopeControllerSetRegistrationModeTests`, `SystemControllerRegistrationModeTests`,
    `ScopeControllerSetEmailLinksTests` (extend).

**Interfaces:**
- Consumes: `IAtomicWrites.TrySetRegistrationModeAsync`, `RegistrationModes` (Task 2).
- Produces:
  - `SetScopeRegistrationModeCommand : BaseCommand, IActorScoped { [JsonIgnore] Guid Id; RegistrationModes? Mode; … }`
    (enum serialized as a string: check how `Program`/`Startup` configures `JsonStringEnumConverter`, and
    if it doesn't, use `[JsonConverter(typeof(JsonStringEnumConverter<RegistrationModes>))]` on the
    property);
  - `PUT /api/system/registration-mode` `{ mode }` and `GET /api/system/registration-mode`, both
    answering `{ mode, updatedAt }`;
  - `SetScopeEmailLinksCommand.RegistrationInvitationUrl` with a `[JsonIgnore] bool RegistrationInvitationUrlSpecified`
    that the property setter sets. System.Text.Json calls a setter only for a property present in the
    body, which is how an omitted field is told apart from `null`.
  - The order of checks in the handlers is the same as `SetSelfRegistrationCommandHandler`: validate,
    scope live (404), owner (403), then the conditional write. When the write returns false, re-read: if
    the scope is gone → `ScopeNotFound`, else → `CloseRequiresGoogleSignInOff` /
    `GoogleSignInRequiresOpenRegistration`.

- [ ] **Step 1: Write the failing unit tests.** For each handler: the success case, invalid mode (400),
  scope missing (404), not an owner (403), and:
  - `GivenGoogleOn_WhenModeSetToClosed_ThenConflictAndModeUnchanged`
  - `GivenAClosedScope_WhenGoogleEnabled_ThenConflictAndGoogleStaysOff`
  - `GivenHeimdall_WhenModeSetToOpenWithInvites_ThenBadRequest`
  - `GivenSelfRegistrationTrue_WhenPut_ThenModeIsOpenWithoutInvites`
  - `RegistrationInvitationMessageMapTests.GivenEveryMessage_WhenTheMapIsRead_ThenEachHasAStatus`
- [ ] **Step 2:** Run `dotnet test tests/Application/ArturRios.Heimdall.Command.Tests --filter Category=Unit`
  and the same for Shared.Tests. Expected: FAIL.
- [ ] **Step 3:** Implement the commands, handlers, controller actions and messages, with their status maps.
- [ ] **Step 4: Write the functional tests.**
  - `ScopeControllerSetRegistrationModeTests`: System Admin and owner succeed; a User or non-owner gets
    403; the Google conflict both ways; the response carries `registrationMode` and
    `selfRegistrationEnabled`.
  - `SystemControllerRegistrationModeTests`: GET as System Admin answers `InviteOnly` on a fresh DB; PUT
    `Closed` then GET answers `Closed`; a Scope Admin gets 403; the open modes get 400.
  - Extend `ScopeControllerSetEmailLinksTests`:
    - `GivenAStoredInvitationUrl_WhenEmailLinksArePutWithoutIt_ThenItIsKept`
    - `GivenAStoredInvitationUrl_WhenPutWithNull_ThenCleared`
    - `GivenANonHttpInvitationUrl_WhenPut_ThenBadRequest`
- [ ] **Step 5:** Run each new or changed functional class on its own (filter as in Global Constraints).
  Expected: PASS.
- [ ] **Step 6: Commit.** `feat: set scope and heimdall registration modes`.

---

### Task 5: Persistence and sending: UC-64

**Files:**
- Create: `src/Domain/ArturRios.Heimdall.Domain/Persistence/IRegistrationInvitations.cs`
- Create: `src/Infrastructure/ArturRios.Heimdall.Data/Persistence/RegistrationInvitations.cs` (register
  in `DataServiceCollectionExtensions`)
- Create: `Command/Services/IRegistrationInvitationSender.cs`, `RegistrationInvitationEmail.cs` (record),
  `RegistrationInvitationText.cs` (subject and body)
- Create: `WebApi/Email/MailgunRegistrationInvitationSender.cs`, `LoggingRegistrationInvitationSender.cs`;
  register both in `EmailRegistrationExtensions.AddEmailSenders`
- Modify: `WebApi/Email/EmailDeliveryOptions.cs` (`RegistrationInvitationUrl`, `AdminInvitationUrl`, read
  from the two new env vars)
- Create:
  - `Command/Input/SendRegistrationInvitationsCommand.cs`: `Guid? ScopeId` ([JsonIgnore], from the
    route; null = Heimdall), `List<string> Emails`, `int? LifetimeInSeconds`, actor;
  - its validator and handler;
  - `Command/Output/SendRegistrationInvitationsCommandOutput.cs`, which implements `IAuditedSideEffects`.
- Create: `WebApi/Controllers/RegistrationInvitationController.cs` (`[Route("api")]`), with
  `POST scopes/{id:guid}/registration-invitations` (System Admin, Scope Admin) and
  `POST system/registration-invitations` (System Admin)
- Create: `tests/Application/ArturRios.Heimdall.Command.Tests/Support/InMemoryRegistrationInvitations.cs`,
  `RecordingRegistrationInvitationSender.cs`
- Test: `SendRegistrationInvitationsCommandHandlerTests`, `SendRegistrationInvitationsCommandValidatorTests`,
  WebApi `RegistrationInvitationControllerSendTests`, `RegistrationInvitationsPersistenceTests`
  (functional, the real `RegistrationInvitations`), and `EmailSenderRegistrationTests` (extend)

**Interfaces:**
- Produces `IRegistrationInvitations`:
  - `Task<RegistrationInvitation> OpenAsync(long? scopeId, string email, string codeHash, long? invitedByPersonId, DateTime now, DateTime expiresAt)`.
    One transaction: it sets `RevokedAt = now` on every unused, unrevoked row of the same
    (scope, lower(email)), then inserts. A `UniqueViolation` from a concurrent open is retried once.
  - `Task<RegistrationInvitation?> FindByHashAsync(string codeHash)`
  - `Task<bool> TryRevokeAsync(RegistrationInvitation invitation, DateTime now)`, conditional on `OpenAt(now)`
  - `Task<bool> TryChargeWrongAddressAsync(RegistrationInvitation invitation, DateTime now)`, conditional
    on `OpenAt(now)`, with `FailedAttempts + 1`
  - `Task<bool> TrySpendAsync(RegistrationInvitation invitation, string email, DateTime now, Guid? personPublicId, Guid? googleUserPublicId)`,
    conditional on `OpenAt(now)` and `lower(email)` matching. It must be called inside the caller's
    `IWriteTransaction`.
  - `Task ForgetPersonsAsync(IReadOnlyCollection<long> personIds)`, which clears `InvitedByPersonId`
- Produces
  `public sealed record RegistrationInvitationEmail(string To, string Code, string TargetName, string InviterName, DateTime ExpiresAt, Guid? ScopeId, string? ScopeLinkBase)`
  and `IRegistrationInvitationSender.SendAsync(RegistrationInvitationEmail email)`. The Mailgun sender
  chooses its base:
  - for a scope: `ScopeLinkBase ?? options.RegistrationInvitationUrl`, with `code` and `scope` appended
    as query parameters;
  - for Heimdall: `options.AdminInvitationUrl`, with `code` appended;
  - with no base, the body carries only the code.
- Produces output
  `{ List<InvitationSendResult> Results }`, where
  `InvitationSendResult(string Email, InvitationSendOutcomes Outcome, Guid? InvitationId, DateTime? ExpiresAt)`
  and `InvitationSendOutcomes { Sent, AlreadyRegistered, CoolingDown, Invalid }`. `AuditedSideEffects()`
  yields one entry per `Sent`, formatted the way existing `IAuditedSideEffects` outputs format theirs.
- Handler order:
  1. validate: 1–50 emails after trimming and case-insensitive de-duplication, and the lifetime bounds.
     An individual malformed address doesn't fail the request; it gets `Invalid`.
  2. For a scope: scope live (404) and owner (403). For Heimdall: the actor's role is checked by the
     controller.
  3. The mode accepts invitations, else 409 `InvitationsNotAccepted`. Heimdall's comes from
     `SystemSettings`.
  4. Per address:
     - taken → `AlreadyRegistered`. For a scope that means a live Person whose membership is this scope,
       or a GoogleUser of this scope, compared as lower-case. For Heimdall it means a non-deleted
       SystemAdmin or ScopeAdmin, as `CreateAdminCommandHandler` checks.
     - the newest invitation for (target, address) has `CreatedAt > now - Cooldown` → `CoolingDown`.
     - otherwise `InvitationCode.New()`, then `OpenAsync`, then `SendAsync` → `Sent`.

- [ ] **Step 1: Write the failing unit tests.**
  - `GivenThreeAddressesOneTakenOneMalformed_WhenSent_ThenSentAlreadyRegisteredInvalid`
  - `GivenFiftyOneAddresses_WhenSent_ThenBadRequest`
  - `GivenLifetime3599Or2592001_WhenSent_ThenBadRequest`
  - `GivenNoLifetime_WhenSent_ThenExpiresInSevenDays`
  - `GivenAScopeInOpenWithoutInvites_WhenSent_ThenConflict`
  - `GivenHeimdallClosed_WhenSent_ThenConflict`
  - `GivenAnAddressInvitedOneMinuteAgo_WhenSentAgain_ThenCoolingDownAndNoEmail`
  - `GivenTheSameAddressTwiceInDifferentCase_WhenSent_ThenOneInvitation`
  - `GivenAScopeWithAnInvitationUrl_WhenSent_ThenTheEmailCarriesTheScopeBase`
  - `GivenANonOwnerScopeAdmin_WhenSent_ThenForbidden`
- [ ] **Step 2:** Run the Command unit tests. Expected: FAIL.
- [ ] **Step 3:** Implement the persistence, the sender and the handler, then register them.
- [ ] **Step 4: Write the functional tests.**
  - `RegistrationInvitationsPersistenceTests`:
    - `GivenAnExpiredInvitation_WhenTheAddressIsInvitedAgain_ThenTheOldOneListsAsExpiredAndOnlyTheNewCodeWorks`
    - `GivenAnOpenInvitation_WhenTwoSpendsRace_ThenExactlyOneSucceeds`
    - `GivenFourChargedAttempts_WhenTwoChargesRace_ThenFailedAttemptsIsFiveAndTheCodeIsClosed`
  - `RegistrationInvitationControllerSendTests`: the System Admin and owner paths, a User gets 403, the
    Heimdall path (System Admin only), and rows are stored with hashed codes. The code is never in the
    response.
  - Extend `EmailSenderRegistrationTests`: the logging sender without Hermes, and the Mailgun sender with it.
- [ ] **Step 5:** Run each class on its own. Expected: PASS.
- [ ] **Step 6: Commit.** `feat: send registration invitations`.

---

### Task 6: List, revoke and check: UC-65, UC-66, UC-67, mode lookup

**Files:**
- Create: `Query/Input/ListRegistrationInvitationsQuery.cs`, its handler, and
  `Query/Output/RegistrationInvitationOutput.cs`. Pagination follows `ListPendingRegistrationsQuery`
  exactly, plus an optional `RegistrationInvitationStatuses? Status` filter.
- Create: `Command/Input/RevokeRegistrationInvitationCommand.cs`, its handler and output
- Create: `Query/Input/CheckInvitationCodeQuery.cs`, its handler and output (`bool Valid`, `DateTime? ExpiresAt`)
- Create: `Query/Input/GetRegistrationModeQuery.cs`, its handler and output (`RegistrationModes Mode`)
- Modify: `RegistrationInvitationController`:
  - `GET` and `DELETE …/{invitationId:guid}` on both the scope and system paths;
  - `[AllowAnonymous][EnableRateLimiting(AuthEndpointRateLimitPolicy)]`
    `POST api/auth/invitations/check` and `GET api/auth/registration-mode`. Put these two in
    `AuthController` if its route prefix makes them `api/auth/...`; they use the anonymous-auth policy and
    the 429 documentation (`OpenApiResponseContractTests`).
- Test: Query.Tests `ListRegistrationInvitationsQueryHandlerTests`, `CheckInvitationCodeQueryHandlerTests`;
  Command.Tests `RevokeRegistrationInvitationCommandHandlerTests`; WebApi `RegistrationInvitationControllerListAndRevokeTests`,
  `AuthControllerInvitationCheckTests`

**Interfaces:**
- `RegistrationInvitationOutput`: `Guid Id`, `string Email`, `RegistrationInvitationStatuses Status`,
  `DateTime CreatedAt`, `ExpiresAt`, `UsedAt?`, `RevokedAt?`, `Guid? InvitedById`, `string? InvitedByName`.
  It has no code or hash field.
- Check: `{ code, scopeId? }`. Valid only if `HashOf(code)` matches, the invitation is open, its target
  equals the one named (null = Heimdall), and that target accepts invitations now (a live scope's mode,
  or `SystemSettings`). It never charges an attempt and never returns the address.
- Mode lookup: a missing or deleted scope answers `Closed`; no `scopeId` answers `SystemSettings`' mode.

- [ ] **Step 1: Write the failing tests.**
  - `GivenEachStatus_WhenListedWithThatFilter_ThenOnlyThoseReturnNewestFirst`
  - `GivenAnotherScopesInvitation_WhenRevoked_ThenNotFound`
  - `GivenAUsedInvitation_WhenRevoked_ThenConflictWithAlreadyUsed`, and the same for revoked and expired
  - `GivenAValidCodeForScopeA_WhenCheckedForScopeB_ThenInvalid`
  - `GivenAHeimdallCode_WhenCheckedForAScope_ThenInvalid`
  - `GivenAValidCodeAndScopeSwitchedToOpenWithoutInvites_WhenChecked_ThenInvalid`
  - `GivenAValidCode_WhenChecked_ThenValidWithExpiryAndNoAddressInTheBody` (assert the raw JSON doesn't
    contain the email)
  - `GivenADeletedScope_WhenModeIsLookedUp_ThenClosed`
- [ ] **Step 2:** Run the unit tests. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the unit tests, then the two WebApi classes on their own. Expected: PASS.
- [ ] **Step 5: Commit.** `feat: list, revoke and check invitations`.

---

### Task 7: Redemption by password: UC-68 and UC-69

**Files:**
- Create: `Command/Services/InvitationRedemption.cs` (interface `IInvitationRedemption`, plus its
  implementation; registered scoped)
- Modify: `Command/Input/RegisterCommand.cs` (`string? InvitationCode`), `RegisterCommandHandler.cs`,
  `RegisterCommandOutput.cs` (`Guid? PersonId`)
- Create: `Command/Input/RegisterAdminCommand.cs`, its validator (the UC-06 path b name, email and
  password rules), handler and output
- Modify: `AuthController`: `POST admin-registration` (`[AllowAnonymous]`, anonymous-auth rate limit);
  `Register` documents 201, 403 and 409 as well as 202. `AuthMessages` / `AuthMessageMap` get the rows
  from Task 1.
- Test: Command.Tests `InvitationRedemptionTests`, `RegisterCommandHandlerTests` (extend),
  `RegisterAdminCommandHandlerTests`; WebApi `AuthControllerRegisterByInvitationTests`,
  `AuthControllerAdminRegistrationTests`

**Interfaces:**
- Consumes: `IRegistrationInvitations` (Task 5), `InvitationCode.HashOf` (Task 3), `IWriteTransactions`,
  `PasswordHashGate.Shared.EncodeWithRandomSaltAsync`, `LegalBasisRecorder.Record`.
- Produces:
  - `enum RedemptionFailures { InvalidCode, AddressTaken }`
  - `Task<(RegistrationInvitation? invitation, RedemptionFailures? failure)> IInvitationRedemption.ClaimAsync(string? code, long? scopeId, string email, DateTime now)`:
    - hash the code and find it; a code that isn't open, or whose target differs, gives `InvalidCode`;
    - if the address differs (case-insensitive), `TryChargeWrongAddressAsync`, then `InvalidCode`;
    - otherwise return the invitation. Nothing is spent here.
  - `Task<RedemptionFailures?> IInvitationRedemption.RedeemAsync(RegistrationInvitation invitation, string email, Func<IWriteTransaction, Task<(bool created, Guid? personId, Guid? googleUserId)>> createIdentity, DateTime now)`:
    - inside `IWriteTransactions.BeginAsync()`, call `createIdentity`;
    - `false` or a unique violation → roll back and return `AddressTaken`;
    - then `TrySpendAsync`; `false` → roll back and return `InvalidCode`;
    - commit and return null.
  - `RegisterCommandHandler`, by mode, exactly as spec §5.3 UC-68:
    - with a code it hashes the password **before** the transaction;
    - the created Person is `RoleId = User`, `EmailVerified = true`, with
      `ScopeMembership = new ScopeUser{ScopeId}`, `ScopeId`, and `LegalBasisRecorder.Record(person, scope, now)`;
    - it answers `AccountCreated` (201) with `PersonId`.
  - `RegisterAdminCommandHandler`:
    - Heimdall `Closed` → `AdminRegistrationClosed`;
    - otherwise claim and redeem;
    - the address is taken if any non-deleted SystemAdmin or ScopeAdmin has it;
    - it creates `RoleId = SystemAdmin`, `EmailVerified = true`, recorded with `scope: null`.

- [ ] **Step 1: Write the failing unit tests.**
  - `GivenInviteOnlyWithoutCode_WhenRegistering_ThenForbiddenByInvitationOnly`
  - `GivenOpenWithoutInvitesAndACode_WhenRegistering_ThenInvalidCode`
  - `GivenOpenWithInvitesWithoutCode_WhenRegistering_ThenQueuedAsUC47`
  - `GivenAClosedScopeAndACode_WhenRegistering_ThenRegistrationUnavailable`
  - `GivenAValidCode_WhenRegistering_ThenVerifiedUserCreatedAndCodeSpent`
  - `GivenTheWrongAddress_WhenRegistering_ThenInvalidCodeAndOneAttemptCharged`
  - `GivenTheInvitedAddressInOtherCase_WhenRegistering_ThenCreatedAndNoAttemptCharged`
  - `GivenTheAddressTakenSinceInvitation_WhenRegistering_ThenConflictAndCodeNotSpent`
  - `GivenAScopeCode_WhenRegisteringAsAdmin_ThenInvalidCode`
  - `GivenHeimdallClosed_WhenRegisteringAsAdmin_ThenForbidden`
  - `GivenAValidHeimdallCode_WhenRegisteringAsAdmin_ThenVerifiedSystemAdminCreated`
- [ ] **Step 2:** Run the Command unit tests. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4: Write the functional tests.** Cover every unit case above end to end, plus:
  - `GivenOneCode_WhenTwoRegistrationsRaceIt_ThenExactlyOneIdentityExists` (two `Task.WhenAll` posts;
    assert one 201, one 400, one Person row);
  - `GivenACreatedUser_WhenLoggingIn_ThenTokenIssued` (proves `EmailVerified` and the password);
  - `GivenFiveWrongAddresses_WhenTheRightOneIsTried_ThenInvalid`.
- [ ] **Step 5:** Run each class on its own, plus the unchanged `AuthControllerRegisterTests`.
  Expected: PASS.
- [ ] **Step 6: Commit.** `feat: register by invitation code`.

---

### Task 8: Google sign-up by mode (UC-25 amended)

**Files:**
- Modify: `Command/Input/GoogleSignInCommand.cs` (`string? InvitationCode`),
  `Handlers/GoogleSignInCommandHandler.cs` (`SignUpAsync`, l.212–285, and its call at l.96)
- Test: `GoogleSignInCommandHandlerTests` (extend), WebApi `AuthControllerGoogleSignInTests` (extend)

**Interfaces:**
- Consumes: `IInvitationRedemption` (Task 7).
- Behaviour per spec §5.3 UC-25:
  - `InviteOnly` → a code is required (`RegistrationByInvitationOnly` if missing). Claim it with the Google
    email, then redeem with the GoogleUser creation as `createIdentity`.
  - `OpenWithInvites` → a code is optional; if given, it is claimed and redeemed the same way.
  - `OpenWithoutInvites` → a given code answers `InvitationCodeInvalid`.
  - An existing GoogleUser is unaffected.

- [ ] **Step 1: Write the failing unit tests.**
  - `GivenInviteOnlyAndNoCode_WhenANewGoogleUserSignsIn_ThenForbidden`
  - `GivenInviteOnlyAndAValidCode_WhenANewGoogleUserSignsIn_ThenCreatedAndCodeSpentWithGoogleUserId`
  - `GivenInviteOnlyAndACodeForAnotherAddress_WhenSigningIn_ThenInvalidAndCharged`
  - `GivenOpenWithInvitesAndNoCode_WhenSigningIn_ThenCreated`
  - `GivenOpenWithoutInvitesAndACode_WhenSigningIn_ThenInvalid`
  - `GivenAnExistingGoogleUserInAnInviteOnlyScope_WhenSigningInWithoutCode_ThenSignedIn`
- [ ] **Step 2:** Run the Command unit tests. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run the unit tests, `AuthControllerGoogleSignInTests`, `GoogleIdTokenReuseTests` and
  `GoogleUserInterleavedWriteTests` (each on its own). Expected: PASS.
- [ ] **Step 5: Commit.** `feat: gate google sign-up by registration mode`.

---

### Task 9: Retention, anonymisation and the API version

**Files:**
- Modify: `PurgeExpiredTokensCommandHandler.cs` and `PurgeExpiredTokensCommandOutput.cs`
  (`RegistrationInvitationsPurged`); `Shared/Retention/DataRetentionOptions.cs`
  (`RegistrationInvitationRetention = 30 days`, fixed, like `ScopeInvitationRetention`)
- Modify: `Services/ErasedPersonInvitations.cs`, which also calls `IRegistrationInvitations.ForgetPersonsAsync`
- Modify: `Directory.Build.shared.props` (`<Version>6.0.0</Version>`), `CONTRIBUTING.md` (the release
  section bumps `<Version>`)
- Create: `WebApi/Controllers/AboutController.cs`: `[AllowAnonymous] GET api/about` → `{ version }`, from
  `typeof(Program).Assembly`'s `AssemblyInformationalVersionAttribute` with the `+…` suffix cut
- Test: `PurgeExpiredTokensCommandHandlerTests` (extend), WebApi `TokenRetention…`/purge functional
  test (extend the existing one), `AboutControllerTests`, and `ApiVersionTests` (unit: reads
  `CHANGELOG.md`'s newest `## [x.y.z]` heading that isn't Unreleased, and asserts it equals the
  assembly version)

- [ ] **Step 1: Write the failing tests.**
  - `GivenInvitationsEndedThirtyOneAndTwentyNineDaysAgo_WhenPurged_ThenOnlyTheOlderIsRemoved`
    (used, revoked and expired variants)
  - `GivenAnInviterErased_WhenAnonymised_ThenTheirInvitationsLoseInvitedBy`
  - `GivenTheApi_WhenAboutIsRequested_ThenVersionMatchesTheNewestChangelogRelease`
  - `GivenTheAssembly_WhenItsVersionIsRead_ThenItEqualsTheNewestChangelogRelease`
- [ ] **Step 2:** Run them. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run them, plus the existing anonymisation and purge classes. Expected: PASS.
- [ ] **Step 5: Commit.** `feat: purge invitations and expose api version`.

---

### Task 10: Operational docs, clients, contract and the full gate

**Files:**
- Modify:
  - `docs/requirements/Privacy Notice.md`: the invitations sentence, `**Version 1.3**`, and its change log;
  - `LegalBasisRecorder.cs:34` (`"1.3"`);
  - `Data Protection Document.md`: record of processing, invitation addresses as a new category;
  - `Data Protection Impact Assessment.md`: an unsolicited-email and leaked-code risk row with its
    controls (address binding, 5 attempts, cooldown, hash-only storage);
  - `Threat Model Document.md`: the invitation-code threats;
  - `Testing Specification Document.md`: rows for UC-62 to UC-69;
  - `Operations & Infrastructure Document.md`: the two env vars.
- Modify: README:
  - the env table, with `HEIMDALL_REGISTRATION_INVITATION_URL` and `HEIMDALL_ADMIN_INVITATION_URL`;
  - a new tracker section "Registration Invitations" with UC-62 to UC-69, each ✅ with
    [#315](https://git.techcraftsmen.net/artur-rios/heimdall-api/issues/315).
- Modify: `src/Presentation/ArturRios.Heimdall.WebApi/Environments/.env`, `docker/*.env.example`,
  `docker-compose.yml`: the two new vars, and the missing `HEIMDALL_SCOPE_INVITATION_LIFETIME_IN_SECONDS`
  in `.env`.
- Modify: `api-client/http/scopes.http`, `auth.http`, a new `system.http`;
  `api-client/bruno/{Scopes,Auth,System}/*.bru`: one request per new endpoint.
- Regenerate: `python scripts/openapi.py` (rewrites `error-responses.json` and `docs/openapi/heimdall.json`).
- Modify: `CHANGELOG.md` `[Unreleased]`: under *Added*, the modes, invitations, admin sign-up, the Google
  gate and `GET /api/about`; under *Changed*, `selfRegistrationEnabled`'s meaning, the self-registration
  endpoint's mapping, and Privacy Notice 1.3. All link #315.

- [ ] **Step 1:** Write the docs and the client files, and bump the version.
- [ ] **Step 2:** Run `dotnet test --filter "FullyQualifiedName~PrivacyNoticeVersionTests"` (WebApi
  project, unit category). Expected: PASS at 1.3.
- [ ] **Step 3:** Run `python scripts/openapi.py`, then `python scripts/openapi.py --check`. Expected: no
  diff on the second run.
- [ ] **Step 4:** Run `dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --exclude-diagnostics CS8618`.
  Expected: exit 0.
- [ ] **Step 5:** Run the full suite through `ci/test.sh` (it shards the WebApi functional tests). Nothing
  else heavy may run at the same time. Expected: every project passes; record the counts.
- [ ] **Step 6: Commit.** `docs: document registration invitations`.
- [ ] **Step 7:** Push the branch, then `tea pr create --base develop --head feature/registration-invitations`.
  The PR body covers:
  - what changes and why;
  - how it was tested (the step 5 output);
  - the after-merge steps: set Fortuna's invitation URL and switch Fortuna to InviteOnly only after
    fortuna-api and fortuna-ui are live; Heimdall is already InviteOnly from the migration; set the two
    env vars per environment;
  - `Closes #315`, and the Claude Code line.

  Then read the Jenkins status with
  `tea api repos/artur-rios/heimdall-api/commits/<sha>/status` and fix any red check on the branch.

---

## Later plans (written when this one is merged or its OpenAPI document is stable)

- `heimdall-docs`: copy the requirements and the OpenAPI document, and add the "Invite and register" flow.
- `heimdall-ui`: UI-40 About, UI-41 registration settings and System settings, UI-42 invitations, UI-43
  scope sign-up, UI-44 Heimdall sign-up.
- `fortuna-api` and `fortuna-ui`: pass the code through, add the check and mode pass-throughs, and add
  the sign-up field and `code` link.
