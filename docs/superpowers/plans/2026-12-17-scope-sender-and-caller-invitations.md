# Scope sender and invitations delivered to the application — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A scope can choose the sender (address and display name) of every email Heimdall sends its people, and an application allowed to invite can ask for the codes instead of having them mailed.

**Architecture:** `Scope` gains `EmailSenderAddress`/`EmailSenderName`, set through `PUT /api/scopes/{id}/email-links` after Hermes' `GET /api/senders` confirms the address. One lookup, `IScopeEmailSenders`, gives each scope-user email its sender; the WebApi's email base class passes it to Hermes through a new `IScopeEmailService`. `SendRegistrationInvitationsCommand.Delivery = caller` (application tokens only) skips the email and the cooldown and returns each new code once.

**Tech Stack:** .NET 10, ASP.NET Core MVC, EF Core 10 + PostgreSQL, FluentValidation, xUnit (`[UnitFact]`, `[FunctionalFact]`), Moq, Testcontainers; heimdall-ui: Flutter 3.50.1, Riverpod.

**Spec:** `/home/dev/repositories/moneta-docs/docs/superpowers/specs/2026-12-16-one-moneta-journey-design.md` (section "Heimdall"); Hermes' `GET /api/senders` and `sender`/`senderName` from `/home/dev/repositories/hermes-api/docs/superpowers/plans/2026-12-17-client-senders.md`.

## Global Constraints

- Prerequisite: Hermes with UC-06 (listed senders) released. Until then the scope sender is accepted only where Hermes is not configured.
- heimdall-api: issue "Scope sender and invitations delivered to the application" on Forgejo; branch `feature/scope-sender`; one PR into `develop`. heimdall-ui and heimdall-docs: their own branch `feature/scope-sender` and PR each. yggdrasil: `feature/hermes-senders-example`.
- Every change is an addition (minor release): no existing route, field, status or message changes. `delivery` omitted means `email`; `senderAddress`/`senderName` omitted keep the stored values.
- Wire names: `senderAddress`, `senderName` (email-links body and scope outputs), `delivery` (`email` | `caller`, case-insensitive), `code` (send result, only for `Sent` with `caller`), `delivery` (list item, `Email` | `Caller`).
- Messages, exact:
  - `400` "The sender address must be one valid email address."
  - `400` "The sender name must be 1 to 64 characters, with no line breaks and none of \" < > @ \\."
  - `400` "Heimdall may not send from this address."
  - `503` "The email service could not be reached. Nothing was changed."
  - `400` "Only an application may receive invitation codes."
  - `400` "Delivery must be email or caller."
- Scope sender applies only to emails to a User of a scope or an address invited to a scope: sign-up confirmation (`IRegistrationLinkSender`), registration attempt (`IRegistrationAttemptSender`), verification (`IEmailVerificationSender`), password reset (`IPasswordResetSender`), second-factor code (`ITwoFactorEmailSender`), email change notice (`IEmailChangeNoticeSender`), restriction lift (`IRestrictionLiftNotifier`), registration invitation (`RegistrationInvitationEmail`). Never for Scope Admins, System Admins, customers, waiting list or billing notices.
- A code returned to a caller is never written to a log, the audit trail or the database (only its digest, as today).
- Heavy suites one at a time; WebApi functional tests one class at a time: `dotnet test src/ArturRios.Heimdall.sln --filter "Category=Functional&FullyQualifiedName~<Class>"`.
- Before each commit touching C#: `dotnet format src/ArturRios.Heimdall.sln --verify-no-changes --exclude-diagnostics CS8618`.
- Commits authored as the owner through `/tmp/claude-1005/s/165234341519/scratchpad/ygc.sh`; tests `GivenX_WhenY_ThenZ`, written first.

## Review Focus

1. A scope whose sender address Hermes later stops listing: the person still gets the email from Heimdall's default sender, and a warning names the scope (Task 3 test `GivenHermesRefusesTheSender_...`).
2. A Scope Admin of a scope with a sender asking for a password reset: the email uses Heimdall's default sender (Task 5 test).
3. `delivery: "CALLER"` in upper case from an application: accepted (Task 6 validator test).
4. An application asking `caller` for an address it invited by email 1 minute ago: `Sent` with a new code, the earlier code revoked (Task 6 test).
5. Clearing only the name (`senderName: null`, address omitted) keeps the address (Task 4 test).

---

### Task 1: Specify the scope sender and caller delivery

**Files:**
- Modify: `docs/requirements/System Requirements Document.md` — new FR-SR-16 (scope sender, set with the links; the address must be one Hermes lists for Heimdall), FR-SR-17 (which emails carry it; fallback to the default sender when Hermes refuses it), FR-RI-27 (`delivery`, `caller` only for an application token), FR-RI-28 (caller: no email, no cooldown, `code` once, never logged or audited); FR-RI-13 and FR-RI-16 mention `code` and `delivery`; data model `Scope.EmailSenderAddress`, `Scope.EmailSenderName`, `RegistrationInvitation.Delivery`; the email-links endpoint row; traceability.
- Modify: `docs/requirements/Use Case Specification Document.md` — UC-64 (step for `caller`, AF-64 rows for the two new 400s), UC-65 (`delivery` in the list), UC-83 (allowing sending allows `caller` too).
- Modify: `docs/requirements/Threat Model Document.md` — TH-70: an application holding a code could register the address itself, choosing the password; mitigations as in the design.

- [ ] **Step 1: Write the requirement, use case and threat entries above** with the exact messages from Global Constraints.
- [ ] **Step 2: Check** — `grep -c "FR-SR-16\|FR-SR-17\|FR-RI-27\|FR-RI-28\|TH-70" docs/requirements/*.md`. Expected: each id defined once and traced.
- [ ] **Step 3: Commit** — `docs: specify scope sender and caller delivery`

### Task 2: Schema

**Files:**
- Modify: `src/Domain/ArturRios.Heimdall.Domain/Entities/Scope.cs:81-96` (two properties beside the links), `Entities/RegistrationInvitation.cs`
- Create: `src/Domain/ArturRios.Heimdall.Domain/Enums/RegistrationInvitationDeliveries.cs`, `src/Domain/ArturRios.Heimdall.Domain/ValueObjects/EmailSender.cs` (or the folder the domain uses for value records)
- Create: migration `AddScopeSenderAndInvitationDelivery` under `src/Infrastructure/ArturRios.Heimdall.Data/Migrations`
- Test: `tests/Domain/ArturRios.Heimdall.Domain.Tests/ScopeTests.cs`

**Interfaces:**
- Produces: `Scope.EmailSenderAddress : string?` (max 254), `Scope.EmailSenderName : string?` (max 64); `Scope.EmailSender() : EmailSender?` — `null` when both are null; `public sealed record EmailSender(string? Address, string? Name)`; `enum RegistrationInvitationDeliveries { Email = 0, Caller = 1 }`; `RegistrationInvitation.Delivery` (column default `0`).

- [ ] **Step 1: Write the failing tests** — `GivenNoSenderFields_WhenReadingTheSender_ThenItIsNull()`; `GivenOnlyAName_WhenReadingTheSender_ThenTheAddressIsNull()` (`new EmailSender(null, "Moneta")`).
- [ ] **Step 2: Run** — `dotnet test tests/Domain/ArturRios.Heimdall.Domain.Tests --filter FullyQualifiedName~ScopeTests`. Expected: FAIL (no member).
- [ ] **Step 3: Implement**, then `dotnet ef migrations add AddScopeSenderAndInvitationDelivery` the way the repository's earlier migrations were made (see `20261210205029_AddApplicationRegistrationInvitations`).
- [ ] **Step 4: Run** the same tests and `tests/Infrastructure/ArturRios.Heimdall.Data.Tests` (migration applies). Expected: PASS.
- [ ] **Step 5: Commit** — `feat: store a scope sender and invitation delivery`

### Task 3: Send through Hermes with a sender, and read Hermes' senders

**Files:**
- Create: `src/Presentation/ArturRios.Heimdall.WebApi/Email/IScopeEmailService.cs`, `Email/HermesSenderList.cs`
- Create: `src/Application/ArturRios.Heimdall.Command/Services/IHermesSenderList.cs`
- Modify: `Email/HermesEmailService.cs`, `Email/MailgunSender.cs`, `Registration/EmailRegistrationExtensions.cs:74`
- Test: `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/HermesEmailServiceTests.cs` (create if absent), `HermesSenderListTests.cs`

**Interfaces:**
- Produces:
  - `IScopeEmailService : IEmailService` with `Task<ProcessOutput> SendEmailAsync(string to, string subject, string body, EmailSender? sender, CancellationToken cancellationToken = default)`; `HermesEmailService` implements it, posting `{ to, subject, body, sender, senderName }` (each only when set).
  - Fallback: when Hermes answers 400 with "This client may not send from this address.", send once more without `sender`/`senderName` and log Warning "Hermes refused the sender of a scope email; sent from the default sender" (no address in the log).
  - `MailgunSender.DeliverAsync(string email, string subject, string body, EmailSender? sender = null)`, taking `IScopeEmailService`.
  - `IHermesSenderList.ListAsync(CancellationToken) : Task<HermesSenders>` with `record HermesSenders(HermesSendersState State, IReadOnlyList<string> Addresses)` and `enum HermesSendersState { NotConfigured, Unavailable, Listed }`; `HermesSenderList` calls `GET {HERMES_BASE_URL}/api/senders` with the key and reads `data[].address`; logging setup (no Hermes) registers one answering `NotConfigured`.

- [ ] **Step 1: Write the failing tests** (a stub `HttpMessageHandler` records requests)

```csharp
[UnitFact] GivenASender_WhenSending_ThenTheBodyCarriesSenderAndSenderName()
[UnitFact] GivenOnlyAName_WhenSending_ThenTheBodyCarriesSenderNameAlone()
[UnitFact] GivenNoSender_WhenSending_ThenTheBodyHasNeitherField()
[UnitFact] GivenHermesRefusesTheSender_WhenSending_ThenItSendsAgainWithoutItAndLogsAWarning()
[UnitFact] GivenHermesListsSenders_WhenListing_ThenTheAddressesAreReturned()
[UnitFact] GivenHermesIsDown_WhenListing_ThenTheStateIsUnavailable()
```

- [ ] **Step 2: Run** — `dotnet test tests/Presentation/ArturRios.Heimdall.WebApi.Tests --filter "FullyQualifiedName~HermesEmailServiceTests|FullyQualifiedName~HermesSenderListTests"`. Expected: FAIL.
- [ ] **Step 3: Implement** as in Interfaces; register `IScopeEmailService` and `IHermesSenderList`.
- [ ] **Step 4: Run** the same command. Expected: PASS.
- [ ] **Step 5: Commit** — `feat: send scope email from a chosen sender`

### Task 4: Set the scope sender

**Files:**
- Modify: `src/Application/ArturRios.Heimdall.Command/Input/SetScopeEmailLinksCommand.cs` (`SenderAddress`, `SenderName`, each with a `…Specified` flag set by its `init`, as `RegistrationInvitationUrl`)
- Modify: `Input/Validation/SetScopeEmailLinksCommandValidator.cs`, `Handlers/SetScopeEmailLinksCommandHandler.cs`, `Output/SetScopeEmailLinksCommandOutput.cs`, the scope read outputs that carry the links (`Output/SetScopeRegistrationModeCommandOutput.cs` and the scope query output)
- Modify: the email-links message map (the 503)
- Test: `tests/Application/ArturRios.Heimdall.Command.Tests/SetScopeEmailLinksCommandValidatorTests.cs`, `SetScopeEmailLinksCommandHandlerTests.cs`, `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/ScopeControllerSetEmailLinksTests.cs`

**Interfaces:**
- Consumes: `IHermesSenderList` (Task 3), `Scope.EmailSenderAddress/Name` (Task 2).
- Produces: outputs carry `senderAddress`, `senderName`. heimdall-ui (Task 8) reads these names.

- [ ] **Step 1: Write the failing tests**

```csharp
[UnitFact] GivenAnInvalidSenderAddress_WhenValidating_ThenTheErrorIs("The sender address must be one valid email address.")
[UnitTheory] GivenAnInvalidSenderName_WhenValidating_ThenTheErrorIs(...)   // "", 65 chars, "A\nB", "A<B", "a@b"
[UnitFact] GivenAnAddressHermesLists_WhenSetting_ThenBothAreStored()            // Listed ["moneta@mg.example.com"], "MONETA@mg.example.com" accepted
[UnitFact] GivenAnAddressHermesDoesNotList_WhenSetting_ThenAnswers400AndNothingChanges()
[UnitFact] GivenHermesUnavailable_WhenSettingAnAddress_ThenAnswers503AndNothingChanges()
[UnitFact] GivenHermesNotConfigured_WhenSettingAnAddress_ThenItIsStored()
[UnitFact] GivenOnlyANameNull_WhenSetting_ThenTheNameIsClearedAndTheAddressKept()
[UnitFact] GivenNeitherField_WhenSetting_ThenBothAreKept()                       // an older client
[FunctionalFact] GivenAnOwner_WhenSettingTheSender_ThenTheScopeAnswersIt()       // ScopeControllerSetEmailLinksTests, Hermes stubbed NotConfigured
```

- [ ] **Step 2: Run** — `dotnet test tests/Application/ArturRios.Heimdall.Command.Tests --filter FullyQualifiedName~SetScopeEmailLinks`, then the functional class. Expected: FAIL.
- [ ] **Step 3: Implement**: Hermes is asked only when an address is being set to a non-empty value; the audit entry is the existing one.
- [ ] **Step 4: Run** the same commands. Expected: PASS.
- [ ] **Step 5: Commit** — `feat: let an owner set the scope sender`

### Task 5: Every scope-user email carries the scope sender

**Files:**
- Create: `src/Application/ArturRios.Heimdall.Command/Services/IScopeEmailSenders.cs`, `ScopeEmailSenders.cs`
- Modify the eight sender contracts and their Mailgun*/Logging* implementations: add `EmailSender? sender` as the last parameter (`RegistrationInvitationEmail` gains `EmailSender? Sender`; `IRestrictionLiftNotifier.NotifyAsync(string email, EmailSender? sender)`)
- Modify the call sites: `Services/EmailVerificationService.cs:46-58`, `Services/RegistrationProcessor.cs:96,112,172`, `Services/PasswordResetService.cs`, `Services/TwoFactorEmailCodeIssuer.cs:56`, `Handlers/UpdatePersonCommandHandler.cs`, `Handlers/LiftProcessingRestrictionCommandHandler.cs`, `Handlers/SendRegistrationInvitationsCommandHandler.cs:205`
- Test: the existing tests of those services and handlers (`EmailVerificationServiceTests`, `PasswordResetServiceTests`, `RegistrationProcessorTests`, `TwoFactorEmailCodeIssuerTests`, …)

**Interfaces:**
- Produces: `IScopeEmailSenders.ForScopeAsync(long scopeId, CancellationToken) : Task<EmailSender?>`, `ForPersonAsync(Person person, CancellationToken) : Task<EmailSender?>` — the person's scope's sender for a `User` (or Google User) with a scope membership; `null` for Scope Admins and System Admins.

- [ ] **Step 1: Write the failing tests** — one per call site, each asserting the sender mock got `new EmailSender("moneta@mg.example.com", "Moneta")` for a User of a scope with that sender, e.g. `GivenAUserOfAScopeWithASender_WhenResettingThePassword_ThenTheEmailCarriesTheScopeSender()`; plus `GivenAScopeAdmin_WhenResettingThePassword_ThenTheEmailHasNoSender()` and `GivenAScopeInvitation_WhenSendingByEmail_ThenTheEmailCarriesTheScopeSender()`.
- [ ] **Step 2: Run** — `dotnet test tests/Application/ArturRios.Heimdall.Command.Tests --filter Category=Unit`. Expected: FAIL (signatures).
- [ ] **Step 3: Implement**; each Mailgun* sender passes `sender` to `DeliverAsync`; Logging* ignore it.
- [ ] **Step 4: Run** the Command unit tests, then the WebApi unit tests. Expected: PASS.
- [ ] **Step 5: Commit** — `feat: send scope users' email from the scope`

### Task 6: Invitations delivered to the calling application

**Files:**
- Modify: `Input/SendRegistrationInvitationsCommand.cs` (`public string? Delivery { get; init; }`, `TargetDelivery() : RegistrationInvitationDeliveries?`), `Input/Validation/SendRegistrationInvitationsCommandValidator.cs`, `Output/SendRegistrationInvitationsCommandOutput.cs` (`InvitationSendResult` gains `string? Code = null`), `Handlers/SendRegistrationInvitationsCommandHandler.cs:171-215`, the list query output (UC-65 `delivery`), the invitation message map
- Test: `SendRegistrationInvitationsCommandValidatorTests.cs`, `SendRegistrationInvitationsCommandHandlerTests.cs`, `tests/Presentation/ArturRios.Heimdall.WebApi.Tests/RegistrationInvitationControllerApplicationTests.cs`, `RegistrationInvitationControllerSendTests.cs`, `RegistrationInvitationControllerListAndRevokeTests.cs`, `OpenApiContractTests.cs`

**Interfaces:**
- Produces: request `{ emails, lifetimeInSeconds?, delivery? }`; result `{ email, outcome, invitationId, expiresAt, code? }`. moneta-api's plan reads `results[0].code` and `results[0].outcome`.

- [ ] **Step 1: Write the failing tests**

```csharp
[UnitTheory] GivenADelivery_WhenValidating_ThenItIsAccepted("email" | "caller" | "CALLER" | null)
[UnitFact] GivenAnUnknownDelivery_WhenValidating_ThenTheErrorIs("Delivery must be email or caller.")
[UnitFact] GivenAPersonAskingCaller_WhenValidating_ThenTheErrorIs("Only an application may receive invitation codes.")
[UnitFact] GivenAnApplicationAskingCaller_WhenSending_ThenNoEmailIsSentAndTheResultCarriesTheCode()   // code matches ^[A-Z0-9]{4}(-[A-Z0-9]{4}){3}$, stored digest verifies it
[UnitFact] GivenAnAddressInvitedAMinuteAgo_WhenSendingWithCaller_ThenItIsSentAndTheEarlierCodeRevoked()
[UnitFact] GivenAnAlreadyRegisteredAddress_WhenSendingWithCaller_ThenNoCodeIsReturned()
[UnitFact] GivenEmailDelivery_WhenSending_ThenTheResultHasNoCode()
[UnitFact] GivenCallerDelivery_WhenSending_ThenTheInvitationRecordsCaller()
[FunctionalFact] GivenAnAllowedApplication_WhenSendingWithCaller_ThenAnswers200WithTheCodeAndNothingIsMailed()
[FunctionalFact] GivenAPersonToken_WhenSendingWithCaller_ThenAnswers400()
[FunctionalFact] GivenCallerDelivery_WhenSending_ThenTheCodeIsInNoLogLine()      // capture logs
[FunctionalFact] GivenACallerInvitation_WhenListing_ThenItShowsDeliveryCaller()
```

- [ ] **Step 2: Run** — the Command tests by filter `FullyQualifiedName~SendRegistrationInvitations`, then each functional class alone. Expected: FAIL.
- [ ] **Step 3: Implement**: with `Caller`, skip the cooldown branch (`:188-196`), skip `sender.SendAsync`, return `code.Display` in the result; the audit entry is unchanged.
- [ ] **Step 4: Run** the same commands, and regenerate the OpenAPI document the way CONTRIBUTING says. Expected: PASS, `OpenApiContractTests` green.
- [ ] **Step 5: Commit** — `feat: deliver invitation codes to the application`

### Task 7: heimdall-api docs, changelog, whole check

**Files:** `CHANGELOG.md` (`[Unreleased]` Added: scope sender; `delivery: caller`), `docs/openapi/heimdall.json` (regenerated), the `.http` request samples if the repository keeps them for these routes, README env notes (Hermes must list each scope's address in Heimdall's `SENDERS`).

- [ ] **Step 1: Edit.**
- [ ] **Step 2: Run** `ci/test.sh` (it shards the functional suite). Expected: exit 0.
- [ ] **Step 3: Commit** — `docs: document scope sender and caller delivery`; push, PR into develop, wait for Jenkins.

### Task 8: heimdall-ui — the sender fields

**Files (heimdall-ui):**
- Modify: `lib/features/scopes/domain/scope.dart` (`emailSenderAddress`, `emailSenderName`, read from `senderAddress`, `senderName`), `domain/scope_repository.dart:86` and `data/scope_repository_impl.dart:383` (`setEmailLinks` gains `senderAddress`, `senderName`, sent only when changed), `presentation/scope_sign_in_settings_controller.dart:166`, `presentation/scope_sign_in_settings_screen.dart`
- Modify: the ARB files for the labels "Sender address", "Sender name", hint "Who your users see as the sender of these emails. Empty: Heimdall's."
- Test: `test/features/scopes/data/…`, `test/features/scopes/presentation/…` (the existing sign-in settings tests)

- [ ] **Step 1: Write the failing tests** — repository: `given a sender, when setting email links, then the body carries senderAddress and senderName`; screen: `given a scope with a sender, when the settings open, then both fields show it`; `given the API answers "Heimdall may not send from this address.", when saving, then the message shows under the address field`.
- [ ] **Step 2: Run** — `flutter test test/features/scopes`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `flutter analyze` and `flutter test`. Expected: no issues, all pass.
- [ ] **Step 5: Commit** `feat: set a scope's email sender`, CHANGELOG entry, push, PR.

### Task 9: heimdall-docs and yggdrasil

**Files:**
- heimdall-docs: `content/en/docs/api/flows/registration-invitations.md` (caller delivery, for an application that sends its own email), `content/en/docs/api/operations.md` (the scope sender; Heimdall's Hermes client must list each scope's address in `SENDERS`), and the scope settings page of the UI guide if it lists the email links.
- yggdrasil: `docs/examples/docker-desktop-and-vps/env/*/hermes-api.env.example` — Heimdall's client gains a commented `HERMES_CLIENTS__<n>__SENDERS__0=` with the hint "one address per scope that sends as itself (Moneta, Fortuna, …), on the Mailgun domain"; CHANGELOG.

- [ ] **Step 1: Edit; build the site** — `npm ci && PATH=$PWD/node_modules/.bin:$PATH hugo`. Expected: builds without errors.
- [ ] **Step 2: Commit, push, PR** in each repository.
