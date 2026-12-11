# Applications send registration invitations — design

Date: 2026-12-10. Issue: [heimdall-api#341](https://git.techcraftsmen.net/artur-rios/heimdall-api/issues/341).
Spans heimdall-api (this design), then heimdall-ui and heimdall-docs.

## 1. Intent

A scope's owners can already invite people to an invite-only scope from Heimdall's UI (UC-64 to UC-66,
UI-42). What is missing is for a **system** built on a scope to invite people itself, from its own
screens, as its Heimdall application (UC-53 to UC-57), with the scope owners' consent given once in
Heimdall's UI.

The need came from Moneta: its scope is invite-only, and sellers invite their team members from Moneta's
screens. Those sellers are not owners of the scope in Heimdall, so Moneta must send the invitation as its
application. The owner's ruling: **this is a Heimdall feature for every scope and every application**,
not something shaped around Moneta. Moneta is its first user (IR-23 in moneta-docs).

## 2. Goals, non-goals, anti-goals

**Goals**

- A per-application permission, off by default, that any owner of the application's scope, or a System
  Admin, turns on or off. heimdall-ui shows it as a toggle on the application page.
- With it on, an application token (UC-56) is accepted by the three scope invitation routes of its own
  scope: send (UC-64), list (UC-65) and revoke (UC-66).
- Sending behaves exactly as it does for a person: the 50-address limit, the 1-hour to 30-day lifetime,
  the per-address results (`Sent`, `AlreadyRegistered`, `CoolingDown`, `Invalid`), the cooldown, the
  email, the scope's `RegistrationInvitationUrl`, the mode check.
- An invitation sent by an application records the application as its sender, the list shows it, and
  the audit trail names the application as the actor.
- The account-creation rate limit applies, counted per application.

**Non-goals**

- Any other route accepting application tokens. TH-35 stays as it is everywhere else.
- Heimdall's own invitations (`api/system/registration-invitations`). An application belongs to a scope.
- A general permission system for applications. This is one flag for one feature.
- Changes to moneta-api: it calls the routes with the token it already gets.

**Anti-goals** (a failure even if it works)

- An application token that reaches any person route, or any scope but its own.
- An application whose credential was revoked, or whose application or scope was deleted, or whose
  account is suspended, still inviting until its ten-minute token expires.
- An attacker spending an application's rate-limit budget with a forged token naming it.
- An application listing or revoking invitations people sent.

## 3. Constraints

- Authentication is `ArturRios.Util.WebApi`'s `AuthenticationMiddleware`. It answers `401` itself for
  any non-`[AllowAnonymous]` endpoint whose token no `ITokenValidator` accepts, and Heimdall's only
  validator, `PersonTokenValidator`, refuses the application audience; `IdentityUserMapper` refuses
  `tokenKind` too. An application token never reaches a person action today, and must keep not doing so.
- UC-57 (`GET api/applications/self`) is the precedent for an application-token endpoint: anonymous to
  the middleware, and the handler validates the token itself (`IApplicationTokenValidator`, then
  `CheckApplicationTokenQueryHandler`'s live check).
- `audit_log` is large and append-only: a new column is nullable, added without a default (CONTRIBUTING
  "Migrations on large tables").
- Minor release: every change is an addition (a new column, an endpoint, response fields, a route that
  now accepts a token it refused).

## 4. Approaches (decided: 1)

1. **Same routes, a second action chosen by token kind.** Each of the three scope routes gets a twin
   action marked `[AllowAnonymous]` that handles application tokens, like UC-57. An action constraint
   picks the twin when the bearer token's payload says `tokenKind: application` and the person action
   otherwise. The person actions and their pipeline do not change. *Chosen*: it is what the issue asks
   (the same endpoint), and it reuses a pattern the code already has.
2. **A separate route for applications**, such as `api/applications/self/registration-invitations`.
   Simpler routing, but not what the issue specifies, and it would give the same operation two contracts.
3. **A second `ITokenValidator` that admits application tokens** where an endpoint opts in. It would make
   an application an `IdentityUser` with a pseudo-role. Every filter, the role gate, the actor accessor
   and the liveness filter would then have to learn about it, and a mistake anywhere would let an
   application token through a person route: the very thing TH-35 forbids. Rejected.

## 5. Design

### 5.1 Data

- `application.can_send_registration_invitations boolean NOT NULL DEFAULT false`. Small table.
- `registration_invitation.invited_by_application_id bigint NULL`, a foreign key to `application.id`,
  `ON DELETE SET NULL` (an application's hard delete, UC-20, must not fail on its invitations). Indexed,
  since the application's list filters on it.
- `audit_log.actor_application_id uuid NULL`: the application's `PublicId`, as `actor_person_id` holds a
  person's. No index (nothing filters on it yet). `actor_person_id` and `actor_role` stay null on an
  application's entries.
- A check constraint on `registration_invitation`: not both `invited_by_person_id` and
  `invited_by_application_id`.
- The data protection documents: an application is not a person, so the new columns hold no personal
  data; the pseudonymisation of audit actors (`PseudonymiseAuditActorsCommandHandler`) is unaffected.

### 5.2 The permission (new UC-83: Allow an application to send registration invitations)

- `PUT api/scopes/{scopeId}/applications/{id}/registration-invitations` with `{ "enabled": true|false }`,
  nested like every other application route (`ApplicationController`), and taking its body as
  `PUT api/scopes/{id}/google-signin` does. An application of another scope answers `404`, as UC-17 does. System Admin or Scope Admin. A Scope Admin must own the
  application's scope (`IScopeOwnershipChecker`, intent `Change`; a suspended account answers `402` as
  elsewhere). A missing or deleted application `404`; `enabled` missing `400`. Answers the application.
- Setting it to the value it already has succeeds and changes nothing.
- Audited through the command, like every write (`AuditingCommandHandler`).
- `ApplicationOutput` (UC-17 and the list) gains `canSendRegistrationInvitations`.
- The mode is not checked when the flag is set: a scope may change its mode later, and the send checks
  the mode at the time (AF-64f).

### 5.3 Routing application tokens

- `BearerTokenKindAttribute : Attribute, IActionConstraint` with a kind, `Application` or `Person`. It
  reads the `Authorization: Bearer` header and decodes the JWT payload **without validating it**
  (`JsonWebTokenHandler.ReadJsonWebToken`); `Application` matches when `tokenKind == "application"`,
  `Person` matches otherwise, a missing or unreadable token included. Choosing on an unvalidated claim is
  safe because it chooses only *which* action validates the token: a forged application token lands on
  the application action and is refused there; any other token lands on the person action, which
  behaves exactly as today.
- The three person actions of the scope routes get `[BearerTokenKind(Person)]`; their twins get
  `[BearerTokenKind(Application)]` and `[AllowAnonymous]`. The `system/…` routes are untouched, so an
  application token there is still a `401`.
- The twin reads the bearer token, validates it offline (`IApplicationTokenValidator`), and puts the
  principal on the command or query (`ActingApplication`: application, scope and credential ids). An
  invalid token answers `401` with `ApplicationTokenMessages.TokenNotAccepted`, as UC-57 does.
- The send twin carries `[EnableRateLimiting(AccountCreation)]` like the person action.
- The OpenAPI document must still show one operation per route. The twins are left out of it
  (`[ApiExplorerSettings(IgnoreApi = true)]`) and each person operation's description says an
  application token is accepted too, and when.

### 5.4 The application's gate (one service, used by the three handlers)

`IApplicationActorChecker.CheckAsync(principal, scopePublicId)` answers one of:

- `NotAccepted` (→ `401`, `TokenNotAccepted`): the credential is not live, or the application or its
  scope is deleted or disagrees with the token, or the scope's account is `Suspended`. Exactly UC-57's
  query, moved into the service so UC-57 and this share it.
- `Forbidden` (→ `403`, new message "This application may not manage this scope's registration
  invitations."): the route's scope is not the application's scope, or the permission is off.
- `Allowed`, with the application's internal id and name.

The handlers' order for an application: the bounds validation (AF-64a to AF-64c and the kind checks) as
for a person, then the gate in place of AF-64d/AF-64e/AF-64q, then the mode (AF-64f), then the
addresses. A deleted scope therefore answers `401` to an application (its token is no longer live)
rather than `404`: the application learns nothing it did not know.

### 5.5 Sending, listing and revoking as an application

- **Send**: as for a person, with `invited_by_application_id` set instead of `invited_by_person_id`. The
  email names the application as the inviter (`inviter?.Name ?? UnnamedInviter` becomes the application's
  name for an application). The audit entries (`RegistrationInvitationSent`) name the application as the
  actor.
- **List**: only the invitations whose `invited_by_application_id` is the application's, with the same
  filters, order and paging. `RegistrationInvitationOutput` gains `invitedByApplicationId` and
  `invitedByApplicationName`, filled for any caller, so owners see which application sent what.
- **Revoke**: an invitation the application did not send answers `404`, like one of another scope.
- **Invitations outlive the application's right to send** (the owner's ruling, 2026-12-10). Turning the
  permission off (UC-83), revoking a credential (UC-55), or deleting the application (UC-19, UC-20)
  stops new sends, lists and revokes by the application, but the codes it already sent keep working, as
  a removed person's do. Owners see them in the scope's list, marked with the application, and revoke
  any they want. A hard delete sets `invited_by_application_id` to null; the invitation stands.
- **One open invitation per address** stays the rule (the partial unique index, `OpenAsync`). Sending to
  an address whose open invitation another sender made supersedes it once the cooldown has passed,
  exactly as two owners supersede each other today: the invitee always holds one working code, the
  newest. This is not revoking someone else's invitation in the anti-goal's sense, and is documented and
  tested (both directions) rather than changed.

### 5.6 The actor in the audit trail

`IActorAccessor` gains `ActorApplicationId`. `HttpContextActorAccessor` reads it from an
`HttpContext.Items` entry the twin action sets as soon as the token passes the **offline** check, before
it dispatches (a small `ApplicationActor` helper beside `ActorExtensions`). The gate itself stays in the
handlers (§5.4), so the audit entries `AuditingCommandHandler` writes inside the mediator call, refusals
included, name the application: a validly signed token is Heimdall's own, so the attribution is true,
and an application's refused attempts are the evidence TH-69 needs. `AuditLogWriter` writes it to the new column. The
audit log list (UC-48) output gains `actorApplicationId`.

### 5.7 Rate limit

The account-creation policy's partition today is `actor:{personId}`, or the address when there is no
person. It becomes: a person as today; otherwise, when the bearer token is a **valid** application token
(signature, issuer, audience and lifetime checked offline with `IApplicationTokenValidator`), the
partition `application:{applicationId}`; otherwise the address as today. The global address bucket
stays for administrators only, as now: an application is counted per application, not per address, as
the issue asks. Thirty requests a minute per application, shared by the send route only (the list and
revoke routes carry no rate limit, as today).

### 5.8 Requirements documentation (this repository's `docs/requirements`)

- System Requirements: FR-AP-17 (the permission, its default and who sets it), FR-AP-18 (what an
  application token may do with it, and that no other route accepts one), FR-RI-26 (an application as
  sender), the authorization matrix row for the new endpoint and the application column on the three
  routes, NFR-09's actor.
- Use cases: UC-83 (the permission); UC-64 to UC-66 gain an application-actor path and its alternate
  flows; UC-48's output.
- Threat Model: a note next to TH-35 on the twin actions, and TH-69 (an application inviting outside its
  scope, or after its credential is revoked, or spending another application's budget), with its
  mitigations and tests.
- Data Protection documents: the new columns, and that an application's audit entries hold no personal
  data.
- OpenAPI regenerated, `error-responses.json` with it; CHANGELOG `[Unreleased]`; the `.http` and Bruno
  requests for the new endpoint and an application-token send.

### 5.9 heimdall-ui and heimdall-docs (separate pull requests, after this one merges)

- heimdall-ui: on the application page, a switch "Can send registration invitations", for System Admins
  and owners of the scope, with a line saying it works only while the scope accepts invitations. In the
  scope's invitation list, the sender shows as the application's name with an application icon when
  `invitedByApplicationName` is set.
- heimdall-docs: the consumer guide's section on application tokens says how to invite with one.

## 6. Tests (heimdall-api, written first)

- Unit: `BearerTokenKindAttribute` (application, person, none, malformed, other scheme);
  `IApplicationActorChecker` (each refusal and the allowed case); the three handlers' application paths
  (gate, mode, sender recorded, email inviter name, list filtered, revoke of another's invitation 404);
  the rate-limit partition (valid application token, forged one, person, anonymous);
  `SetApplicationInvitationPermission` handler (owner, non-owner, System Admin, suspended, missing).
- Functional (`RegistrationInvitationController` and `ApplicationController` classes): the end-to-end
  send by an application with the permission on; refused with it off, for another scope, after the
  credential is revoked, after the application is deleted; an application token still `401` on the
  `system/` routes and on a person route; a person's send unchanged; the audit entry's actor; the 31st
  request in a minute `429` for the application and not for a person of the same scope.
- Persistence: the migration's columns, the check constraint, `ON DELETE SET NULL`.

## 7. Left to the builder, and calls made in this document

Calls made here (the owner may correct them):

- The permission's API name `canSendRegistrationInvitations`, and the endpoint
  `PUT api/scopes/{scopeId}/applications/{id}/registration-invitations { enabled }`.
- Supersession across senders stays as it is (§5.5).
- An application's refused attempts are audited under its name (§5.6).
- A deleted scope answers `401` to an application rather than `404` (§5.4).
- The email names the application as the inviter.
- An application sees and revokes only the invitations it sent.
- The application's bucket is per application only, not also per address.

Left to the builder: class and file names, the migration's name, and the exact wording of the new
messages other than the `403`'s.
