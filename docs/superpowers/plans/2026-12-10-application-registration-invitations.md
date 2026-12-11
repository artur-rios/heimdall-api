# Applications send registration invitations — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let an application of a scope send, list and revoke registration invitations for that scope through the
existing scope invitation routes, once an owner of the scope or a System Admin allows it (issue #341).

**Architecture:** Each of the three scope invitation routes gains a twin action, `[AllowAnonymous]` to the person
authentication middleware and selected by an action constraint when the bearer token says `tokenKind: application`.
A middleware validates that token offline and puts the principal in `HttpContext.Items`, where the rate limiter
(partition per application), the audit actor accessor and the twin read it. The handlers take an optional
`ActingApplication`, check it through one `IApplicationActorChecker` (UC-57's live check plus the scope and the
permission), and record the application as sender and audit actor.

**Tech Stack:** .NET 10, ASP.NET Core MVC, EF Core 10 + PostgreSQL (Npgsql), xUnit with `ArturRios.Util.Test`
attributes (`[UnitFact]`, `[FunctionalFact]`), Moq, Testcontainers.

**Spec:** `docs/superpowers/specs/2026-12-10-application-registration-invitations-design.md`

## Global Constraints

- Branch `feature/application-invitations`; commits lowercase Conventional Commits, subject ≤ 50 characters,
  body wrapped at 72 saying why, ending with the `Claude-Session:` line; no Co-Authored-By.
- Tests named `GivenX_WhenY_ThenZ`, each with `[UnitFact]`/`[UnitTheory]` or `[FunctionalFact]`, written first.
- Every change is an addition (minor release). No existing route, field, status or message changes.
- Permission: `Application.CanSendRegistrationInvitations`, wire name `canSendRegistrationInvitations`, default
  `false`.
- Endpoint: `PUT api/scopes/{scopeId:guid}/applications/{id:guid}/registration-invitations`, body `{ "enabled": bool }`.
- New `403` message: `"This application may not manage this scope's registration invitations."`
- An invalid or no-longer-live application token answers `401` with `ApplicationTokenMessages.TokenNotAccepted`
  (`"The application token was not accepted."`).
- Rate limit: `AccountCreationPermitLimit` (30) a minute, partition `application:{applicationPublicId}`; no
  address bucket for an application.
- Invitations an application sent keep working after it loses the permission, its credential or its existence.
- Heavy suites one at a time. WebApi functional tests one class at a time:
  `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~<Class>"`.
- Before each commit touching C#: `dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --exclude-diagnostics CS8618`.

## Review Focus

1. **A person forging `ActingApplication`.** The query is bound `[FromQuery]`: a person calling the list route with
   `?ActingApplication.ApplicationId=…` must not reach the application path. The person actions set
   `ActingApplication = null` explicitly, and the property carries `[BindNever]` and `[JsonIgnore]`. Test in Task 6.
2. **An application token on any other route** (`system/registration-invitations`, `GET api/scopes/{id}`,
   `PUT …/registration-invitations` of the application itself) still answers `401`. Test in Task 6.
3. **A forged token naming a real application** (bad signature, `tokenKind: application`) lands on the twin, is
   refused `401`, and spends no budget in that application's bucket. Tests in Tasks 4 and 6.
4. **A person token with a bad signature** still answers exactly what it answers today (the person action, the
   middleware's `401`), not the twin's message. Test in Task 4 (constraint) and Task 6.
5. **The permission switched off while a token is live**: the next send is refused `403` at once (the gate reads
   the database each call), and the invitations already sent still redeem. Tests in Tasks 5 and 6.

---

### Task 1: Schema — the permission, the application sender, the audit actor

**Files:**
- Modify: `src/Domain/ArturRios.Heimdall.Domain/Entities/Application.cs`, `RegistrationInvitation.cs`, `AuditLog.cs`
- Modify: `src/Infrastructure/ArturRios.Heimdall.Data/EntityMaps/ApplicationDbMap.cs`,
  `RegistrationInvitationDbMap.cs`, `AuditLogDbMap.cs`
- Create: migration `AddApplicationRegistrationInvitations` (via `dotnet ef migrations add`, with the
  `<remarks>` CONTRIBUTING asks for)
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/ApplicationRegistrationInvitationSchemaTests.cs`

**Interfaces:**
- Produces: `Application.CanSendRegistrationInvitations : bool` (column `can_send_registration_invitations`,
  `NOT NULL DEFAULT false`); `RegistrationInvitation.InvitedByApplicationId : long?` + `InvitedByApplication :
  Application?` (column `invited_by_application_id`, FK `ON DELETE SET NULL`, index); `AuditLog.ActorApplicationId :
  Guid?` (column `actor_application_id`, nullable, no default, no index). Check constraint
  `ck_registration_invitation_one_sender`: `invited_by_person_id IS NULL OR invited_by_application_id IS NULL`.

- [ ] **Step 1: Write the failing schema tests** (functional, against the migrated database, as
  `RegistrationInvitationSchemaTests` does):
  - `GivenANewApplication_WhenStored_ThenItMayNotSendInvitations` — insert without the flag, read back `false`.
  - `GivenAnInvitationWithBothSenders_WhenStored_ThenTheCheckConstraintRefusesIt` — `DbUpdateException` naming
    `ck_registration_invitation_one_sender`.
  - `GivenAnApplicationThatSentAnInvitation_WhenHardDeleted_ThenTheInvitationStandsWithNoSender` — row remains,
    `InvitedByApplicationId == null`, `UsedAt`/`RevokedAt` unchanged.
  - `GivenAnAuditEntryWithAnApplicationActor_WhenStored_ThenItReadsBack` — `ActorApplicationId` round-trips,
    `ActorPersonId` null.
- [ ] **Step 2: Run** `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~ApplicationRegistrationInvitationSchemaTests"` — expect build failure (members missing).
- [ ] **Step 3: Add the properties and maps, then generate the migration** with `dotnet ef migrations add
  AddApplicationRegistrationInvitations` from the Data project. Add the check constraint in the map
  (`ToTable(t => t.HasCheckConstraint(...))`). `audit_log` is large: its column is nullable with no default, so
  the add is metadata-only; say so in the migration's `<remarks>`. No grant changes (existing tables).
- [ ] **Step 4: Run the test class** — expect PASS. Also run `RegistrationInvitationSchemaTests` and
  `AuditLog`-related schema tests (`--filter "...FullyQualifiedName~SchemaTests"`) — expect PASS.
- [ ] **Step 5: Commit** `feat: store who may send and sent invitations`.

### Task 2: The application gate, shared with UC-57

**Files:**
- Create: `src/Application/ArturRios.Heimdall.Shared/Services/IApplicationActorChecker.cs`,
  `ApplicationActorChecker.cs`
- Modify: `src/Application/ArturRios.Heimdall.Query/Handlers/CheckApplicationTokenQueryHandler.cs` (use the
  checker's live lookup), `src/Presentation/ArturRios.Heimdall.WebApi/Registration/WebApiServiceCollectionExtensions.cs`
  (register scoped, beside `IScopeOwnershipChecker`)
- Test: `tests/Application/ArturRios.Heimdall.Shared.Tests/ApplicationActorCheckerTests.cs`; existing
  `CheckApplicationTokenQueryHandlerTests` must stay green unchanged.

**Interfaces:**
- Consumes: `ApplicationTokenPrincipal(Guid ApplicationId, Guid ScopeId, Guid CredentialId, DateTime ExpiresAt)`,
  `ApplicationCredential.LiveAt(DateTime)`.
- Produces:
  ```csharp
  public enum ApplicationActorAccess { NotAccepted, Forbidden, Allowed }
  public sealed record LiveApplication(long Id, Guid PublicId, string Name, long ScopeId, Guid ScopePublicId,
      Guid CredentialPublicId, bool CanSendRegistrationInvitations);
  public sealed record ApplicationActorCheck(ApplicationActorAccess Access, LiveApplication? Application);
  public interface IApplicationActorChecker
  {
      // UC-57's lookup, unchanged in meaning: null unless credential live, application and scope not deleted
      // and agreeing with the token, scope's account not Suspended.
      Task<LiveApplication?> FindLiveAsync(ApplicationTokenPrincipal principal, CancellationToken cancellationToken = default);
      // NotAccepted when FindLiveAsync is null; Forbidden when the scope differs from scopePublicId or the
      // permission is off; Allowed with the application otherwise.
      Task<ApplicationActorCheck> CheckInvitationsAsync(ApplicationTokenPrincipal principal, Guid scopePublicId,
          CancellationToken cancellationToken = default);
  }
  ```

- [ ] **Step 1: Write the failing tests** (`AsyncFakeRepository<ApplicationCredential, long>` with the
  application and scope navigations filled):
  - `GivenALiveApplicationWithThePermission_WhenCheckedForItsScope_ThenAllowed` — `Access == Allowed`,
    `Application.Name` is the application's.
  - `GivenThePermissionOff_WhenChecked_ThenForbidden`.
  - `GivenAnotherScopesId_WhenChecked_ThenForbidden`.
  - `GivenARevokedCredential_WhenChecked_ThenNotAccepted`; same for an expired credential, a deleted application,
    a deleted scope, a scope whose account is `Suspended`, a token whose scope id disagrees with the application's
    (one `[UnitTheory]` or one test each).
- [ ] **Step 2: Run** `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Unit&FullyQualifiedName~ApplicationActorCheckerTests"` — expect build failure.
- [ ] **Step 3: Implement** `ApplicationActorChecker(IAsyncReadOnlyRepository<ApplicationCredential, long> credentialReader)`,
  moving the `Where` of `CheckApplicationTokenQueryHandler` into `FindLiveAsync` and projecting to
  `LiveApplication`. The handler then calls `FindLiveAsync` and maps to `ApplicationTokenCheckOutput`.
- [ ] **Step 4: Run** the new class and `CheckApplicationTokenQueryHandlerTests` — expect PASS.
- [ ] **Step 5: Commit** `refactor: share the application token live check`.

### Task 3: UC-83 — allow an application to send invitations

**Files:**
- Create: `src/Application/ArturRios.Heimdall.Command/Input/SetApplicationInvitationPermissionCommand.cs`,
  `Input/Validation/SetApplicationInvitationPermissionCommandValidator.cs`,
  `Handlers/SetApplicationInvitationPermissionCommandHandler.cs`,
  `Output/SetApplicationInvitationPermissionCommandOutput.cs`
- Modify: `src/Application/ArturRios.Heimdall.Shared/Messages/ApplicationMessages.cs`, `ApplicationMessageMap.cs`;
  `src/Application/ArturRios.Heimdall.Query/Output/ApplicationOutput.cs` and the get/list handlers' projections;
  `src/Presentation/ArturRios.Heimdall.WebApi/Controllers/ApplicationController.cs`; command registration if
  handlers are not discovered automatically (check `CommandServiceCollectionExtensions`).
- Test: `tests/Application/ArturRios.Heimdall.Command.Tests/SetApplicationInvitationPermissionCommandHandlerTests.cs`,
  `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/ApplicationControllerInvitationPermissionTests.cs`

**Interfaces:**
- Produces: `SetApplicationInvitationPermissionCommand : BaseCommand, IActorScoped` with `[JsonIgnore] Guid ScopeId`,
  `[JsonIgnore] Guid Id`, `bool? Enabled`, acting fields. Output `{ Guid Id, bool CanSendRegistrationInvitations }`
  (also `IAuditTarget` with `Id`, as other outputs do). Messages:
  `ApplicationMessages.InvitationPermissionUpdated = "Application invitation permission updated successfully."` (200),
  `ApplicationMessages.EnabledRequired = "Say whether the application may send registration invitations."` (400).
  `ApplicationOutput.CanSendRegistrationInvitations : bool`.

- [ ] **Step 1: Write the failing unit tests**:
  - `GivenAnOwnerOfTheScope_WhenEnabling_ThenTheApplicationMaySend` — flag `true`, message 200.
  - `GivenAnOwnerWhoIsNotTheApplicationsOwner_WhenEnabling_ThenAllowed` (any owner of the scope, per the issue).
  - `GivenASystemAdmin_WhenDisabling_ThenTheApplicationMayNotSend`.
  - `GivenAScopeAdminNotOwningTheScope_WhenEnabling_ThenForbidden` — `ApplicationMessages.NotScopeOwner`, 403.
  - `GivenASuspendedAccount_WhenEnabling_ThenPaymentRequired` — `CustomerAccountMessages.AccountSuspended`.
  - `GivenAMissingDeletedOrOtherScopesApplication_WhenEnabling_ThenNotFound` — `ApplicationNotFound`, 404.
  - `GivenNoEnabled_WhenSent_ThenBadRequest` — `EnabledRequired`.
- [ ] **Step 2: Run** the class — expect build failure.
- [ ] **Step 3: Implement.** Order: validation, application in the scope (`404`), `IScopeOwnershipChecker.CheckAsync(…, ScopeIntents.Change)`, write, answer. Controller action `SetRegistrationInvitations(Guid scopeId, Guid id, [FromBody] command)` with `[HttpPut("{id:guid}/registration-invitations")]`, `[RoleRequirement(SystemAdmin, ScopeAdmin)]`, `ApplyActor`.
- [ ] **Step 4: Run** the unit class — PASS.
- [ ] **Step 5: Write and run the functional class** `ApplicationControllerInvitationPermissionTests`:
  `GivenAnOwner_WhenEnabling_ThenGetShowsCanSendRegistrationInvitationsTrue` (wire name checked in the JSON),
  `GivenAUser_WhenEnabling_Then403`, `GivenTheChange_WhenAudited_ThenOneEntryNamesTheApplication`
  (action name the auditing decorator gives, target the application's public id). Then run
  `ApplicationControllerGetByIdTests` and `ApplicationControllerListTests` — PASS.
- [ ] **Step 6: Commit** `feat: let owners allow an application to invite`.

### Task 4: Routing by token kind, the application middleware, the audit actor

**Files:**
- Create: `src/Presentation/ArturRios.Heimdall.WebApi/Security/BearerTokenKindAttribute.cs`,
  `Security/ApplicationTokenMiddleware.cs`, `Security/ApplicationActor.cs`
- Modify: `src/Application/ArturRios.Heimdall.Shared/Security/IActorAccessor.cs`,
  `src/Presentation/ArturRios.Heimdall.WebApi/Security/HttpContextActorAccessor.cs`,
  `src/Application/ArturRios.Heimdall.Command/Auditing/AuditLogWriter.cs`,
  `src/Presentation/ArturRios.Heimdall.WebApi/Startup.cs` (middleware just before `app.UseRateLimiter()`),
  `src/Presentation/ArturRios.Heimdall.WebApi/Registration/RateLimitingConfiguration.cs` (partition),
  the UC-48 output (`AuditLogOutput` or its equivalent) and its projection.
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/BearerTokenKindAttributeTests.cs`,
  `ApplicationTokenMiddlewareTests.cs`, extend `AccountCreationRateLimitPolicyTests.cs`,
  `tests/Application/ArturRios.Heimdall.Command.Tests/AuditLogWriterTests.cs` (or the existing writer test).

**Interfaces:**
- Produces:
  ```csharp
  public enum BearerTokenKind { Person, Application }
  [AttributeUsage(AttributeTargets.Method)]
  public sealed class BearerTokenKindAttribute(BearerTokenKind kind) : Attribute, IActionConstraint
  { public BearerTokenKind Kind { get; } public int Order => 0; public bool Accept(ActionConstraintContext context); }
  // Static helper the constraint and the middleware share:
  public static bool BearerTokenKindAttribute.IsApplicationToken(HttpRequest request); // unvalidated payload read
  public static class ApplicationActor
  {
      public const string ItemKey = "Heimdall.ApplicationActor";
      public static ApplicationTokenPrincipal? GetApplicationActor(this HttpContext context);
      public static string? BearerToken(this HttpRequest request); // moved from ApplicationTokenController
  }
  public sealed class ApplicationTokenMiddleware(RequestDelegate next) { public Task InvokeAsync(HttpContext context, IApplicationTokenValidator validator); }
  // IActorAccessor: Guid? ActorApplicationId { get; }
  ```
  The middleware acts only when the endpoint's metadata holds `BearerTokenKindAttribute { Kind: Application }`;
  then a valid token's principal goes in `Items[ItemKey]`, an invalid one leaves it empty (the twin answers 401).
  `IsApplicationToken`: `Bearer` scheme case-insensitive, `JsonWebTokenHandler.CanReadToken`, then
  `ReadJsonWebToken(token).TryGetPayloadValue<string>("tokenKind", out var kind) && kind == "application"`;
  anything else is a person token.
  Partition (account-creation policy): person as today; else `Items[ItemKey]` principal →
  `"application:" + ApplicationId`; else the address as today. `CountsAgainstCreationAddress` unchanged.

- [ ] **Step 1: Write the failing tests**:
  - Constraint: `GivenAnApplicationToken_WhenMatched_ThenOnlyTheApplicationActionAccepts`;
    `GivenAPersonToken_WhenMatched_ThenOnlyThePersonActionAccepts`; `GivenNoOrMalformedOrBasicHeader_WhenMatched_ThenThePersonActionAccepts`;
    `GivenAForgedApplicationToken_WhenMatched_ThenTheApplicationActionAccepts` (selection only; validation is later).
  - Middleware: `GivenAValidApplicationTokenOnAnApplicationEndpoint_WhenInvoked_ThenThePrincipalIsInItems`;
    `GivenAForgedToken_WhenInvoked_ThenItemsStayEmpty`; `GivenAValidApplicationTokenOnAnotherEndpoint_WhenInvoked_ThenNothingIsRead`.
  - Rate limit: `GivenAnApplicationActor_WhenPartitioned_ThenTheBucketIsTheApplications`;
    `GivenNoApplicationActorAndNoPerson_WhenPartitioned_ThenTheBucketIsTheAddress`.
  - Audit: `GivenAnApplicationActor_WhenWritten_ThenTheEntryNamesTheApplicationAndNoPerson`.
- [ ] **Step 2: Run** these classes (unit) — expect build failure.
- [ ] **Step 3: Implement** as in Interfaces; `HttpContextActorAccessor.ActorApplicationId` reads
  `GetApplicationActor()?.ApplicationId`; `AuditLogWriter` sets `ActorApplicationId`. `ApplicationTokenController`
  uses the moved `BearerToken`. UC-48 output gains `ActorApplicationId`.
- [ ] **Step 4: Run** the new classes, `AccountCreationRateLimitPolicyTests`, `AuthRateLimitPartitionTests` and
  `ApplicationTokenControllerSelfTests` (functional) — PASS.
- [ ] **Step 5: Commit** `feat: route application tokens to their own actions`.

### Task 5: The handlers' application path

**Files:**
- Modify: `src/Application/ArturRios.Heimdall.Command/Input/SendRegistrationInvitationsCommand.cs`,
  `RevokeRegistrationInvitationCommand.cs`, `src/Application/ArturRios.Heimdall.Query/Input/ListRegistrationInvitationsQuery.cs`
  (each: `[JsonIgnore, BindNever] public ApplicationTokenPrincipal? ActingApplication { get; set; }`)
- Modify: the three handlers; `src/Domain/ArturRios.Heimdall.Domain/Persistence/IRegistrationInvitations.cs` and
  `src/Infrastructure/ArturRios.Heimdall.Data/Persistence/RegistrationInvitations.cs` (`OpenAsync` gains
  `long? invitedByApplicationId = null` after `invitedByPersonId`), the test fake `InMemoryRegistrationInvitations`;
  `RegistrationInvitationOutput` (`Guid? InvitedByApplicationId`, `string? InvitedByApplicationName`);
  `RegistrationInvitationMessages` (`ApplicationMayNotInvite`), `RegistrationInvitationMessageMap`
  (`ApplicationMayNotInvite` 403, `ApplicationTokenMessages.TokenNotAccepted` 401).
- Test: extend `SendRegistrationInvitationsCommandHandlerTests`, `ListRegistrationInvitationsQueryHandlerTests`,
  `RevokeRegistrationInvitationCommandHandlerTests`, `RegistrationInvitationMessageMapTests`,
  `RegistrationInvitationsPersistenceTests`.

**Interfaces:**
- Consumes: `IApplicationActorChecker.CheckInvitationsAsync` (Task 2); `ApplicationTokenPrincipal`.
- Produces: each handler, when `ActingApplication` is set and a scope is the target, runs bounds validation, then
  the gate in place of the scope lookup and ownership check (`NotAccepted` → `TokenNotAccepted`, `Forbidden` →
  `ApplicationMayNotInvite`), then (send) the mode. When `ActingApplication` is set and no scope is the target,
  the answer is `TokenNotAccepted` (defence in depth; the controller never does this).

- [ ] **Step 1: Write the failing unit tests** (checker mocked):
  - Send: `GivenAnAllowedApplication_WhenSending_ThenTheInvitationNamesTheApplicationAndNoPerson`;
    `GivenAnAllowedApplication_WhenSending_ThenTheEmailNamesTheApplicationAsInviter` (`_sender.Sent[0].InviterName == "Moneta"`);
    `GivenAForbiddenApplication_WhenSending_ThenForbiddenAndNothingSent` (403);
    `GivenANotAcceptedApplication_WhenSending_ThenUnauthorizedAndNothingSent` (401);
    `GivenAnAllowedApplicationAndAClosedScope_WhenSending_ThenConflict` (AF-64f);
    `GivenAnApplicationAndFiftyOneAddresses_WhenSending_ThenBadRequestBeforeTheGate` (checker never called);
    `GivenAPersonsOpenInvitation_WhenAnApplicationInvitesTheSameAddressAfterTheCooldown_ThenThePersonsIsRevokedAndOneIsOpen`, and the reverse.
  - List: `GivenInvitationsFromAPersonAndTheApplication_WhenTheApplicationLists_ThenOnlyItsOwn`;
    `GivenAnApplicationsInvitation_WhenAnOwnerLists_ThenInvitedByApplicationIdAndNameAreFilled`;
    `GivenAForbiddenApplication_WhenListing_ThenForbidden`.
  - Revoke: `GivenItsOwnPendingInvitation_WhenTheApplicationRevokes_ThenRevoked`;
    `GivenAPersonsInvitation_WhenTheApplicationRevokes_ThenNotFound`.
  - Map: the two new entries' statuses.
  - Persistence (functional): `GivenAnApplicationSender_WhenOpened_ThenInvitedByApplicationIdIsStored`.
- [ ] **Step 2: Run** the unit classes — expect failures/build errors.
- [ ] **Step 3: Implement.** Send passes `invitedByApplicationId` and uses `LiveApplication.Name` as inviter name.
  List filters `x.InvitedByApplicationId == application.Id` for an application and projects the application's
  public id and name (null when the application is hard-deleted; a logically deleted one is still named).
  Revoke's `FindAsync` adds the same filter for an application.
- [ ] **Step 4: Run** the four unit classes and `RegistrationInvitationsPersistenceTests` — PASS.
- [ ] **Step 5: Commit** `feat: let an application invite to its scope`.

### Task 6: The twin actions, end to end

**Files:**
- Modify: `src/Presentation/ArturRios.Heimdall.WebApi/Controllers/RegistrationInvitationController.cs`
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/RegistrationInvitationControllerApplicationTests.cs`;
  existing `RegistrationInvitationControllerSendTests`, `RegistrationInvitationControllerListAndRevokeTests`,
  `AccountCreationRateLimitTests` stay green.

**Interfaces:**
- Consumes: Tasks 3–5.
- Produces: `SendForScopeAsApplication`, `ListForScopeAsApplication`, `RevokeForScopeAsApplication` on the same
  routes as their person twins, each `[AllowAnonymous]`, `[BearerTokenKind(BearerTokenKind.Application)]`,
  `[ApiExplorerSettings(IgnoreApi = true)]`; the send one also `[EnableRateLimiting(AccountCreationRateLimitPolicy)]`.
  Each sets `ActingApplication = HttpContext.GetApplicationActor()` and answers `401 TokenNotAccepted` when it is
  null, without dispatching. The person actions gain `[BearerTokenKind(BearerTokenKind.Person)]` and set
  `ActingApplication = null`. The person operations' summaries add one sentence: an application of the scope may
  call it with its token when an owner allowed it (UC-83).

- [ ] **Step 1: Write the failing functional tests** (seed with `ApplicationSeeds.SeedOwnedApplicationAsync`,
  `SeedCredentialAsync`, token via `POST api/applications/token`):
  - `GivenAnAllowedApplication_WhenSending_ThenOkAndTheInvitationNamesIt` (+ audit entry `RegistrationInvitationSent` with `ActorApplicationId`).
  - `GivenThePermissionOff_WhenSending_Then403`; `GivenAnotherScope_WhenSending_Then403`.
  - `GivenARevokedCredential_WhenSending_Then401`; `GivenADeletedApplication_WhenSending_Then401`.
  - `GivenAForgedApplicationToken_WhenSending_Then401` (sign with a fresh EC key).
  - `GivenAnApplicationToken_WhenCallingTheSystemRoute_Then401`; `…WhenGettingTheScope_Then401`.
  - `GivenAPersonPassingActingApplicationInTheQuery_WhenListing_ThenTheyAreListedAsThemselves` (owner sees every invitation, not only the application's).
  - `GivenThePermissionTurnedOff_WhenAnInvitationItSentIsRedeemed_ThenTheRegistrationSucceeds`.
  - `GivenThirtySendsByTheApplication_WhenThe31st_Then429AndAPersonOfTheScopeIsNotLimited`.
  - `GivenAnAllowedApplication_WhenListingAndRevokingItsOwn_ThenOkAnd404ForAPersonsInvitation`.
- [ ] **Step 2: Run** `--filter "Category=Functional&FullyQualifiedName~RegistrationInvitationControllerApplicationTests"` — expect failures.
- [ ] **Step 3: Implement** the twins and the person actions' changes.
- [ ] **Step 4: Run** the new class, then each of `RegistrationInvitationControllerSendTests`,
  `RegistrationInvitationControllerListAndRevokeTests`, `AccountCreationRateLimitTests`, one at a time — PASS.
- [ ] **Step 5: Commit** `feat: accept application tokens on invitations`.

### Task 7: Documentation, OpenAPI, changelog, requests

**Files:**
- Modify: `docs/requirements/System Requirements Document.md` (FR-AP-17, FR-AP-18, FR-RI-26, NFR-09's actor,
  the authorization matrix), `Use Case Specification Document.md` (UC-83 and its diagram node; UC-64 to UC-66
  application path and flows; UC-48 output), `Threat Model Document.md` (note at TH-35, new TH-69),
  `Data Protection Document.md` / `Data Retention Schedule Document.md` where they list the audit and invitation
  columns, `Operations & Infrastructure Document.md` if it lists rate-limit partitions.
- Regenerate: `python scripts/openapi.py` (rewrites `docs/openapi/heimdall.json` and `error-responses.json`).
- Modify: `CHANGELOG.md` `[Unreleased]` (Added: the permission and endpoint, application tokens on the three
  routes, the new response fields, the audit column); `api-client/http/…` and `api-client/bruno/…` for UC-83 and
  an application-token send, following the existing files' layout.

- [ ] **Step 1: Update the requirements**, using the numbering the builder check confirmed free (UC-83, FR-AP-17,
  FR-AP-18, FR-RI-26, TH-69). TH-69's test column names the test classes of Tasks 4–6.
- [ ] **Step 2: Run** `python scripts/openapi.py`, then `ci/check.sh` (or the check it runs for the document) — the document is current.
- [ ] **Step 3: CHANGELOG and requests.**
- [ ] **Step 4: Commit** `docs: describe application invitations`.

### Task 8: Whole-branch verification

- [ ] `dotnet build src/ArturRios.Heimdall.sln` — 0 errors, 0 new warnings.
- [ ] `dotnet format … --verify-no-changes --exclude-diagnostics CS8618` — clean.
- [ ] `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Unit"` — all pass.
- [ ] Functional, one project at a time: the Data, Query, Command projects' functional tests, then
  `ci/test.sh`-style sharding for WebApi (or the touched classes plus `ApplicationController*`,
  `AuditLog*`, `*RateLimit*` one class at a time) — all pass.
- [ ] Push the branch, open the pull request into `develop`, read the Jenkins statuses.
