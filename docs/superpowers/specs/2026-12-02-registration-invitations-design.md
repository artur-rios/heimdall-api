# Registration invitations (invite mode) and the About page — design

Date: 2026-12-02. Spans heimdall-api, heimdall-docs, heimdall-ui, fortuna-api and fortuna-ui.

## 1. Intent

The owner wants registration that is open only to the people an administrator chose. Today a scope's
self-registration (UC-47) is open to anyone or closed to everyone, and Heimdall has no sign-up at all: a
System Admin exists only because another System Admin created one (UC-06 path b).

Invite mode gives each scope, and Heimdall itself, a middle state: registration is possible, but only
with an access code that an owner or System Admin emailed to a specific address. Fortuna, the one scope
in production, and Heimdall both start using it.

Separately, heimdall-ui gains an **About** page: the version, the author, links to the author's page,
to <https://www.artur-rios.tech/support>, and to the documentation.

## 2. Goals, non-goals, anti-goals

**Goals**

- A scope's registration mode is one of `Closed`, `InviteOnly`, `OpenWithInvites` or
  `OpenWithoutInvites`, set by its owners or a System Admin. The mode governs password **and** Google
  sign-up alike (§5.1).
- Heimdall's registration mode is `Closed` or `InviteOnly`, set by a System Admin. Signing up to
  Heimdall creates a **System Admin**.
- Owners and System Admins send as many invitations as they like, choosing for each send how long the
  codes stay valid, and can list and revoke what they sent.
- An invitation email carries a link with the code already in it, and the code itself. The registrant
  either follows the link or pastes the code on the registration page.
- An anonymous endpoint says whether a code is valid. The register endpoint (and Google sign-up) checks it
  too.
- Fortuna's own sign-up (fortuna-ui → fortuna-api → Heimdall) keeps working in invite mode.

**Non-goals**

- An `Open` mode for Heimdall. It would let anyone become a System Admin. It must not be representable.
- Google sign-up to Heimdall. Google identities are always plain `User`s (FR-GO), so they never register
  to Heimdall.
- Invitations that make the registrant a Scope Admin. A scope invitation makes a `User` of that scope,
  and a Heimdall invitation makes a System Admin. Scope ownership keeps its own invitations (UC-21,
  UC-58 to UC-61).
- Changing who may create scopes (UC-01 stays System Admin only).

**Anti-goals** (it fails even if it "works" when any of these hold)

- A forwarded or leaked code registers someone else's address.
- A code is spent twice, including under concurrent requests (NFR-27).
- The check endpoint, or a failed registration, tells a caller who an invitation was for.
- Fortuna's sign-up silently stops working once Fortuna is switched to `InviteOnly`.
- Turning Heimdall's invite mode "off" opens System Admin sign-up to anyone.

## 3. Constraints

- Layered DDD + CQRS as the repository already does it: commands under `ArturRios.Heimdall.Command`, each
  write through the audited handler decorator (NFR-09), messages in `Shared/Messages`, conditional atomic
  writes in `IAtomicWrites` for anything single-use (NFR-27).
- Public identifiers only (`PublicId`), never internal ids, in paths, bodies and tokens (§4.0).
- Email goes through Hermes, with the logging fallback when it isn't configured (functional tests stay
  off the network).
- Retention (NFR-19) and the data-protection documents cover every new piece of personal data. An
  invitation holds an email address of someone who is not yet a data subject of the system.
- The API's existing contract stays working until its consumers are updated: `selfRegistrationEnabled`
  stays in scope responses, and `PUT /api/scopes/{id}/self-registration` stays.
- Every repository follows its own CONTRIBUTING.md: a branch from `develop`, a pull request into
  `develop`, a CHANGELOG entry, tests first, Given-When-Then names.

## 4. Approaches (decided: 1)

1. **A system-settings table plus one invitations table (chosen).** A single-row `SystemSettings` table
   holds Heimdall's registration mode. One `RegistrationInvitation` table holds every invitation, with a
   nullable scope (`null` = Heimdall). Scopes replace `SelfRegistrationEnabled` with `RegistrationMode`.
   This gives one code generator, one check endpoint, one purge and one audit path.
2. **A hidden built-in "Heimdall" scope.** This would make the schema smaller, but System Admins belong to
   no scope by definition, so the fake scope would need exceptions in scope listings, dashboard counts,
   cascades and authorization. Rejected.
3. **Heimdall's mode as an environment variable.** It couldn't be changed from heimdall-ui, which the owner
   requires. Rejected.

## 5. Design, as decided with the owner

### 5.1 Data

**`Scope.RegistrationMode`** (enum `RegistrationModes`: `Closed = 0`, `OpenWithoutInvites = 1`,
`InviteOnly = 2`, `OpenWithInvites = 3`) replaces `SelfRegistrationEnabled`. *(Settled with the owner.)*

| Mode | Password sign-up | Google sign-up (Google on) | Invitations |
| --- | --- | --- | --- |
| `Closed` | none; only owners and System Admins create Users (UC-06) | Google sign-in can't be on | not accepted, can't be sent |
| `InviteOnly` | with a code only | with a code only | accepted |
| `OpenWithInvites` | anyone, through UC-47; or with a code, created at once (UC-68) | anyone, no code needed | accepted |
| `OpenWithoutInvites` | anyone, through UC-47 | anyone | not accepted, can't be sent |

A mode **accepts invitations** when it is `InviteOnly` or `OpenWithInvites`.

**Google sign-in requires a non-`Closed` scope.**
- `PUT …/google-sign-in` `{ enabled: true }` on a `Closed` scope answers `409` "Open the scope's
  registration before enabling Google sign-in".
- Setting a scope to `Closed` while Google sign-in is on answers `409` "Turn off Google sign-in before
  closing registration". It is not switched off silently.
- The invariant is that `GoogleSignInEnabled` implies mode ≠ `Closed`. A check constraint holds it in the
  database.
- Because Google's one switch also governs signing in, a `Closed` scope has no Google sign-in for its
  existing Google Users either. The owner accepted this: the projects are new and the database is
  being cleaned.

**Migration.**
- `true → OpenWithoutInvites` (today's behaviour).
- `false → Closed`, except `false` with Google on → `InviteOnly`, which satisfies the invariant without
  turning Google off.
- Then the old column is dropped.

`selfRegistrationEnabled` stays in scope responses, computed as "mode is `OpenWithInvites` or
`OpenWithoutInvites`". An older client reading it never sends a codeless registration to an invite-only
scope.

**`SystemSettings`** is one row (`Id = 1`, enforced by a check constraint) with `RegistrationMode`
(`Closed` or `InviteOnly` only, enforced by a check constraint and by the validator) and `UpdatedAt`. The
migration inserts it with **`InviteOnly`**. That is how Heimdall is put on invite mode.

**`RegistrationInvitation`**:

| Field | Notes |
| --- | --- |
| `Id` | internal bigint |
| `PublicId` | GUID: how owners list and revoke it |
| `ScopeId` | nullable FK to `Scope`, `ON DELETE CASCADE`. `null` = a Heimdall (System Admin) invitation |
| `Email` | the invited address, trimmed, max as the person email |
| `CodeHash` | SHA-256 of the code, unique. The code itself is never stored (as `SingleUseTokenHash`) |
| `InvitedByPersonId` | nullable FK, `ON DELETE SET NULL`, cleared on anonymisation (as `ScopeOwnerInvitation`) |
| `CreatedAt`, `ExpiresAt` | `ExpiresAt` = `CreatedAt` + the lifetime chosen at send |
| `UsedAt`, `RevokedAt` | at most one set. Open = both null, `ExpiresAt > now` and `FailedAttempts < 5` |
| `FailedAttempts` | wrong-address attempts charged against this code (§5.2), 0 to 5 |
| `RegisteredPersonPublicId` / `RegisteredGoogleUserPublicId` | who it created, for the list. Nullable |

A partial unique index allows **at most one open invitation per (scope, lower(email))** and per
(Heimdall, lower(email)). Sending to an address that already has an open one revokes the old one in the
same write and issues a new code, so the address never holds two working codes.

### 5.2 The code

- 16 characters of Crockford base32 from a CSPRNG (80 bits), shown and mailed as
  `XXXX-XXXX-XXXX-XXXX`. Matching ignores case, hyphens and spaces, and maps `O→0` and `I/L→1`, as
  Crockford does. *(Changed from 12 characters during planning: the encoder the recovery codes already
  use, `RecoveryCodes.Encode`, takes whole 5-byte groups, so 10 random bytes give 16 characters and
  the code shares the recovery codes' alphabet, shape and normaliser instead of a second encoder.
  The extra 20 bits cost the registrant four more characters, which the emailed link types for them.)*
- Bound to **one address and one target** (a scope, or Heimdall). A code for scope A answers as invalid
  for scope B and for Heimdall.
- **Single use.** It is spent by a conditional `UPDATE … SET UsedAt WHERE open` in the same transaction
  that creates the identity. If the update touches no row, the creation rolls back (NFR-27).
- **At most 5 wrong-address attempts.** A registration that presents an open code with a different
  email is charged to the code **before** the comparison (one conditional `UPDATE … SET FailedAttempts =
  FailedAttempts + 1 WHERE open`, NFR-27). The fifth charge exhausts it, and it then answers as invalid
  everywhere. The answer to a wrong address is the same `400` as for any invalid code. Without this
  budget, someone holding a leaked code could guess addresses until one matched, learn who the
  invitation was for, and register it with their own password. With a Heimdall code, that would make
  them a System Admin. *(Settled with the owner.)*
- Lifetime chosen per send: **1 hour to 30 days, default 7 days** (in seconds on the wire, as
  `HEIMDALL_SCOPE_INVITATION_LIFETIME_IN_SECONDS` already is). Outside those bounds the request is
  refused with `400`, not clamped.

### 5.3 Use cases (heimdall-api numbering continues at UC-62)

| UC | Name | Actor | Endpoint |
| --- | --- | --- | --- |
| UC-62 | Set a Scope's Registration Mode | System Admin, scope owner | `PUT /api/scopes/{id}/registration-mode` `{ mode }` |
| UC-63 | Set Heimdall's Registration Mode | System Admin | `GET`, `PUT /api/system/registration-mode` `{ mode }` |
| UC-64 | Send Registration Invitations | System Admin, scope owner (scope); System Admin (Heimdall) | `POST /api/scopes/{id}/registration-invitations`, `POST /api/system/registration-invitations` `{ emails[], lifetimeInSeconds? }` |
| UC-65 | List Registration Invitations | same | `GET` on the same two paths: paginated, newest first, filter by status |
| UC-66 | Revoke a Registration Invitation | same | `DELETE …/registration-invitations/{invitationId}` |
| UC-67 | Check an Invitation Code | Anonymous | `POST /api/auth/invitations/check` `{ code, scopeId? }` |
| UC-68 | Register by Invitation (scope `User`) | Anonymous | `POST /api/auth/register` with `invitationCode` |
| UC-69 | Register as a System Admin by Invitation | Anonymous | `POST /api/auth/admin-registration` `{ name, email, password, invitationCode }` |
| UC-25 (amended) | Google sign-up in an invite-only scope | Anonymous | `POST /api/auth/google` with `invitationCode` |
| — | Anonymous registration mode lookup | Anonymous | `GET /api/auth/registration-mode?scopeId=` (no `scopeId` = Heimdall) |

`PUT /api/scopes/{id}/self-registration` stays: `true` sets `OpenWithoutInvites`, `false` sets `Closed`
(and is refused while Google is on, as above). Its documentation says to use UC-62.

**Email links.** `PUT /api/scopes/{id}/email-links` replaces the whole set today. A body that omits
`registrationInvitationUrl` (an older client) keeps the stored value rather than clearing it. Only an
explicit `null` or empty string clears it.

**UC-62 / UC-63.** The same authorization order as `SetSelfRegistrationCommandHandler`: missing or deleted
scope `404`, not an owner `403`. Audited with the old and new mode. Switching to a mode that doesn't accept
invitations **does not** revoke open invitations: they stop working while it doesn't, and work again if an
accepting mode comes back before they expire. *(Builder's call, see §7.)* For Heimdall, `Closed` doesn't
accept invitations and `InviteOnly` does.

**UC-64.**
- From 1 to **50 addresses** per request. Each is validated with the person-email rules, and duplicates
  within the request are collapsed (case-insensitive).
- The scope must be live and its mode must accept invitations (Heimdall: `InviteOnly`). Otherwise the
  request answers `409` "This scope doesn't accept invitations", and nothing is sent.
- The answer is a per-address result: `Sent`, `AlreadyRegistered` (the address is held by a live person or
  Google User of that scope, or for Heimdall by any administrator, which this caller may see anyway), or
  `Invalid`.
- Each `Sent` address gets an email through a new `IRegistrationInvitationSender` (Hermes with the
  logging fallback). It holds the code and a link.
- **The link** = base + `?code=<code>`, plus `&scope=<scopeId>` for a scope invitation. The base is:
  - for a scope: the scope's new `RegistrationInvitationUrl` (set alongside `EmailVerificationUrl` and
    `PasswordResetUrl` through `PUT /api/scopes/{id}/email-links`, extending FR-SR-10), else the global
    `HEIMDALL_REGISTRATION_INVITATION_URL`;
  - for Heimdall: `HEIMDALL_ADMIN_INVITATION_URL`.
  - With no base configured, the email carries the bare code (as the other emails do).
- Each send is audited (one audit entry per invitation, target = the invitation, never the address in
  the log line, NFR-22).
- Abuse bound: the 50-per-request cap, plus a per-address cooldown (reuse
  `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`, default 5 min). An address that is still cooling down
  answers `CoolingDown` and gets no new email.

**UC-65.** Returns `invitationId`, `email`, `status` (`Pending`, `Used`, `Revoked`, `Expired`),
`createdAt`, `expiresAt`, `usedAt`/`revokedAt` (`Exhausted` is also a status, for a code its 5 wrong-address
attempts used up), and who sent it (public id and name). The code is never
returned and never retrievable: a lost code means sending a new invitation.

**UC-66.** Sets `RevokedAt` with a conditional write. One that is already used, revoked or expired
answers `409` with a message saying which. An invitation of another scope answers `404`, exactly as a
missing one.

**UC-67.**
- Anonymous and rate-limited with the anonymous-auth limiter. `POST`, so the code never lands in an access
  log.
- Answers `200 { valid: true, expiresAt }` only when the code is open, belongs to the named target, and
  that target's mode currently accepts invitations (and the scope is live). Every other case answers
  `200 { valid: false }`: unknown, used, revoked, expired, exhausted, wrong target, or a target whose
  mode doesn't accept invitations.
- It never returns the address or anything else about the invitation.

**UC-68 (`POST /api/auth/register`, new optional `invitationCode`).**
- Scope `Closed`, missing or deleted: unchanged AF-47a (`403`, one message), with or without a code.
- Scope `OpenWithoutInvites`: without a code, unchanged UC-47 behaviour. With a code, `400` "This
  invitation code is not valid": the scope takes no invitations, and silently dropping into the
  confirmation flow would surprise someone who typed one.
- Scope `OpenWithInvites` without a code: unchanged UC-47 behaviour.
- Scope `InviteOnly` without a code: `403` with a distinct message, "This scope accepts registrations by
  invitation only", so a client knows to ask for a code. Revealing that a scope (addressed by an
  unguessable GUID) is invite-only discloses nothing about any person.
- Scope `InviteOnly` or `OpenWithInvites` with a code: validated **synchronously**. Name, email and password follow UC-06
  path a. The code must be open, for this scope, and for this email (case-insensitive). Every code failure
  answers `400` "This invitation code is not valid", one message for all causes. If the address is now
  held in the scope, the answer is `409` and the code is not spent; the caller has already proved they
  hold the code mailed to that address, so this discloses nothing to a stranger. Otherwise the `User` is
  created **already verified** (the invitation email proved the address), its legal basis recorded
  (NFR-23), and the code spent, all in one transaction. The answer is `201` with the person's public id
  and a message saying they can sign in now.
- The queue / pending-registration / confirmation path of UC-47 is **not** used for invitation
  registrations.

**UC-69 (`POST /api/auth/admin-registration`).**
- Heimdall `Closed`: `403` "Sign-up is closed".
- Heimdall `InviteOnly`: as UC-68, but the code must be a Heimdall invitation for this email.
- Admin emails stay unique system-wide among administrators (AF-06a). A held address answers `409`
  without spending the code.
- Creates a `SystemAdmin`, verified, with its legal basis recorded, and spends the code in one
  transaction. Answers `201`.
- Rate-limited with the anonymous-auth limiter.

**UC-25 amended.** `GoogleSignInCommand` gains an optional `InvitationCode`. Google sign-in needs
`GoogleSignInEnabled`, which can't be on in a `Closed` scope (§5.1). When the sign-in would **create** a
Google User:
- `InviteOnly`:
  - the code is required, must be open, for this scope, and for the Google account's verified email
    (charged as §5.2), and is spent in the creation transaction;
  - a missing code answers `403` with the invite-only message, and a bad code answers `400` with the
    invalid-code message.
- `OpenWithInvites`: no code is needed. A supplied valid code is spent (so the owner's list shows it as
  used), and a supplied invalid one answers `400`.
- `OpenWithoutInvites`: no code is needed, and a supplied code answers `400`, as for password sign-up.

An existing Google User signs in as before, with or without a code.

**Anonymous registration-mode lookup.** `GET /api/auth/registration-mode?scopeId=` answers
`{ mode }` (one of the four, or for Heimdall without `scopeId`, `Closed` / `InviteOnly`). A missing or
deleted scope answers `Closed`, the same as a closed one. It is rate-limited. heimdall-ui and fortuna-ui use it to decide
whether to show the code field.

### 5.4 Requirements documentation (heimdall-api `docs/requirements`)

- **System Requirements:**
  - a new §3.8b *Registration Invitations* with `FR-RI-01…` covering everything in §5.1 to §5.3;
  - FR-SR-01/02 reworded from the boolean to `RegistrationMode`;
  - FR-SR-10 gains `RegistrationInvitationUrl`;
  - §4 gains the ERD entities and field tables (`REGISTRATION_INVITATION`, `SYSTEM_SETTINGS`);
  - §5 gains the endpoints;
  - §7 gains authorization matrix rows;
  - NFR-27 lists FR-RI's single-spend;
  - §9 traceability.
- **Use Case Specification:** UC-62 to UC-69 written in the existing format (table, sequence diagram,
  main flow, alternative flows), UC-24, UC-25 and UC-47 amended (UC-47's precondition becomes an open mode,
  with a pointer to UC-68; UC-24 gains the `409` for a `Closed` scope), the overview diagram and §3 traceability updated, and §1.1's range updated.
- **Data Retention Schedule:** invitations are purged by `PurgeExpiredTokens` 30 days after they end (used,
  revoked or expired). *(Builder's call: the window matches nothing existing exactly; 30 days keeps the
  "used/expired" list useful to the owner and is short for an unsolicited address.)*
- **Data Protection Document:** the record of processing gains "invitation addresses" (purpose: sending the
  invitation; basis: the inviting controller's legitimate interest / the tenant's contract; retention as
  above). The **Privacy Notice** gains a sentence on it and **its version goes from 1.2 to 1.3**, with
  `LegalBasisRecorder.CurrentPrivacyNoticeVersion` and `PrivacyNoticeVersionTests` moved with it, so that
  identities created from then on record the notice that describes this processing. *(Settled with the
  owner.)*
- **Testing Specification:** rows for the new use cases.
- **Operations:** the two new environment variables, in the README's table and in `Environments/.env`,
  `docker/*.env.example` and `docker-compose.yml`.
- **README:** a new tracker section *Registration Invitations* with UC-62 to UC-69 and the issue link.
- `api-client/http` and `api-client/bruno` requests for every new endpoint. `docs/openapi/heimdall.json`
  regenerated.

### 5.5 heimdall-ui

Its use cases continue at UI-40, written in its own `docs/requirements` with its own tests (widget and
controller tests, as the repository does).

- **UI-40 About.**
  - A left-bar destination "About" (info icon) for every role, and the route `/about`, reachable signed
    out too. The login screen links to it.
  - It shows:
    - the UI version (`appVersionLabel`) and the API version (from `GET /api/about`, see below);
    - "Author: Artur Rios", linking to `https://www.artur-rios.tech`;
    - "Support the project" → `https://www.artur-rios.tech/support`;
    - "Documentation" → `https://docs.artur-rios.tech/heimdall-docs/docs/`.
  - Links open in a new tab or the platform browser (`url_launcher`).
- **UI-41 Registration settings.** In the scope's sign-in settings screen, the self-registration switch
  becomes a four-way choice (Closed / Invite only / Open with invites / Open without invites). The
  Google switch is disabled, with the reason shown, while the scope is Closed, and Closed is disabled
  while Google is on, plus the invitation-link base next to the
  two existing email links. A System Admin gets a "Heimdall sign-up" section (Closed / Invite only) on a
  new **System settings** screen in the left bar.
- **UI-42 Invitations.** A scope's "Invitations" tab, and the same screen under System settings for
  Heimdall:
  - send: several addresses (one per line or comma-separated) and a validity picker of 1 hour, 1 day,
    7 days (default), 14 days, 30 days or custom within the bounds;
  - the per-address result after sending;
  - a paginated list with a status filter and a revoke action with confirmation.
- **UI-43 Sign up to a scope.**
  - `/sign-up`, using the scope from session storage as `/login` does, and linked from the login screen
    **only when the scope's mode accepts invitations**, and the page always requires a code.
    Registering without a code (the UC-47 confirmation flow) is not served here: completing it needs a
    password step on `/verify-email` that heimdall-ui doesn't have, and the clients that open their
    scopes (Fortuna) have their own sign-up screens. *(Settled with the owner.)*
  - Fields: name, email, password, confirm password, and the invitation code. It is prefilled from `?code=` (read once at start-up, then removed from the address
    bar, as `scope` is).
  - It checks the code with UC-67 as soon as it is prefilled or pasted, and shows valid or invalid.
  - On success it goes to `/login` with a "your account is ready" message.
  - Google sign-up on this page passes the code too.
- **UI-44 Sign up to Heimdall.** `/admin-sign-up?code=…`: the same form without a scope, calling UC-69,
  and shown only when Heimdall's mode is `InviteOnly`.
- The API client is regenerated from the new OpenAPI document, as the repository's Technology Stack
  document describes.

**API version for the About page.** Add an anonymous `GET /api/about` to heimdall-api answering
`{ version }` from the assembly's informational version (without the commit hash). Then set `<Version>`
in `Directory.Build.shared.props` and keep it in step with the CHANGELOG's newest release, with a unit test
that fails when they disagree (as heimdall-ui's `app_version_test.dart` does). Today the assembly says
`1.0.0` while the last tag is `v6.0.0`, so the first value is `6.0.0`, and CONTRIBUTING's release section
gains "bump `<Version>`". *(My call, see §7.)*

### 5.6 Fortuna

- **fortuna-api**: `HeimdallAuthGateway.RegisterAsync` and the Google sign-in pass-through carry an
  optional `invitationCode`. Fortuna's own sign-up endpoint accepts it, forwards it, and relays the new
  answers (`201` created / `403` invite-only / `400` invalid code / `409` taken) to its client without
  rewording the meaning. fortuna-ui reaches Heimdall only through fortuna-api's `/api/auth/*`, so
  fortuna-api also gains pass-throughs for the code check (UC-67) and the registration-mode lookup.
- **fortuna-ui**: the sign-up screen gains the invitation-code field (shown when the mode is invite only,
  prefilled from a `code` query parameter on its sign-up route) and the "account ready, sign in" outcome.
- **Switching Fortuna on** (owner, after both are deployed):
  1. set Fortuna's invitation-link base to fortuna-ui's sign-up URL;
  2. set Fortuna's mode to *Invite only* in heimdall-ui.

  The order matters: fortuna-api and fortuna-ui must be live before the mode flips, or Fortuna's sign-up
  answers "invitation only" with no field to type a code in. This goes in the pull requests' after-merge
  steps.

### 5.7 Delivery

1. **heimdall-api**: the Forgejo issue first (feature, labels as the repository uses, the use cases
   listed). Then a branch `feature/registration-invitations` with the requirements documents, this
   design, the code, the tests and the CHANGELOG, in one pull request into `develop`.
2. **heimdall-docs**: copy the updated requirements and OpenAPI document as its CONTRIBUTING describes, and
   add the sequence diagrams for "invite and register" to *Flows*.
3. **heimdall-ui**: one pull request covering UI-40 to UI-44.
4. **fortuna-api**, then **fortuna-ui**: one pull request each.

Each repository's own CONTRIBUTING.md and checks govern its pull request. Only one heavy suite runs at a
time on this machine. heimdall-api's functional tests are run one class at a time or through
`ci/test.sh`.

## 6. Test outline (heimdall-api)

- **Unit:**
  - code generation, normalization and hashing;
  - validators (email list bounds, lifetime bounds, mode values, Heimdall refusing the open modes);
  - the per-address outcomes of sending;
  - each handler's branches with fakes.
- **Functional (Testcontainers):**
  - every endpoint's success and alternative flows;
  - concurrency: two simultaneous registrations with one code create exactly one identity (NFR-27);
  - scope isolation (a code for A on B, a Heimdall code on a scope and the reverse);
  - email binding;
  - each of the four modes against password and Google sign-up, with and without a code;
  - the Google/`Closed` invariant both ways (UC-24 and UC-62);
  - Google creation with and without a code (with the fake `IGoogleIdTokenVerifier` the suite already
    uses);
  - the migration maps existing flags and seeds `SystemSettings` as `InviteOnly`;
  - purge after the retention window;
  - audit entries.

## 7. Left to the builder, and calls made in this document

Settled with the owner after review:

- Four scope modes. Google sign-in can't be on in a `Closed` scope, and Google sign-up follows the mode
  like password sign-up does (§5.1).
- The Privacy Notice moves to version 1.3.
- 5 wrong-address attempts per code.
- heimdall-ui's sign-up page serves only scopes that accept invitations, and always with a code.

Calls made here, which the owner can overturn:

- Switching to a mode that doesn't accept invitations suspends open ones rather than revoking them.
- A code given to an `OpenWithoutInvites` scope is refused rather than ignored.
- Switching to `Closed` while Google is on is refused rather than turning Google off.
- The migration maps "closed with Google on" to `InviteOnly`.
- 50 addresses per send, the cooldown reused from `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`, and a
  30-day retention of ended invitations.
- `selfRegistrationEnabled` is true for the two open modes.
- The About page shows both the UI and the API version, which adds `GET /api/about` and the `<Version>`
  bump to the API's release flow. The author link is `https://www.artur-rios.tech`.
- The code format (16 Crockford base32 characters, §5.2).

Left to the builder: exact message texts, the shape of the migration, file and class names beyond those
named, and the UI layouts within the existing design system.
