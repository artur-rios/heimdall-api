# Changelog

All notable changes to the Heimdall API are recorded in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed

- The Operations & Infrastructure Document gains §0.4, "A sign-up's audit entry that keeps its target", and the Data
  Retention Schedule, §7, names the case (#404). Since 7.0.0 the audit entry of a first sign-in through Google names
  the Google User it created as its target. A Google User removed with its scope by the foreign key's cascade, without
  a tombstone (the overlap #391 closes, under Fixed), left that entry naming an id the audit pass never selects and
  the database refuses to clear (NFR-21). Shown against PostgreSQL as the API's login, on that state built beside the
  real hard delete. Nothing in the API or the database changes, and there is no migration. **Operators:** §0.4 holds a
  read-only query that counts such entries. Run it on the Application Server, in production and in homologation, now
  and once more after this release is deployed; after that none can appear. No rows are expected. Only if it returns
  rows, the same section gives a one-time repair that the database's owner runs by hand (the API's login is refused):
  it writes the missing tombstones, the ordinary audit pass then clears those targets on its next run, and removes
  the tombstones a day later. The query, the repair and the check that follows it are the statements the tests run,
  word for word.

### Fixed

- A password reset retires the person's other reset links in the transaction that writes the password (#427). A
  person who asked for a link more than once holds several live ones (UC-12 issues one per request, UC-52 another),
  and nothing but the reset that follows one of them ends the others: a link carries no security stamp. The reset
  (UC-13, `POST /api/auth/password-reset`) spent its link and wrote the password in one transaction and retired the
  others afterwards, in a second one, as clean-up whose failure was only logged. Whenever that second step did not
  run, the other links kept working until they expired, against a password they were not issued for: when the
  commit was applied by the database and reported as failed (`503` since #413; the retry is answered "Token already
  used." and retired nothing), and when the retirement itself failed. Reproduced through HTTP against PostgreSQL
  with such a commit and two live links: the second link answered `200` and set the password again. The other links
  are now marked as used by the transaction that spends the link and writes the password, so a reset is kept with
  them or not at all. It first locks the person's live links in ascending id order, in one statement, and then
  writes the person's row: the order `IScopeCascades` sets (#260, #383), so a hard delete of the person or of their
  scope waits for the reset, holding nothing it asks for next. A link past expiry is left as it is, and a reset
  refused because the person changed meanwhile (AF-13e) retires nothing. **What changes for a caller:** a reset
  whose other links cannot be retired is answered as that failure, `503` "The data store is temporarily unavailable.
  Please retry." for a temporary one, with nothing kept and the link still good, where it answered `200` and left
  the links live; and of two links of one person followed at the same moment only the first sets the password,
  where both could, the second over the first: the second waits and is answered `400` "Token already used."
  (AF-13b). No status is new to the endpoint, and the OpenAPI document is unchanged. **Operators:** the Warning
  "The other password reset links of a reset password could not be retired" is no longer written; such a failure
  is the request's own `503` or `500` line. No migration. The verification of an address (UC-14) still retires the
  person's other verification links after its transaction: one left live only verifies the address it was mailed
  to again.

- The Warning line of a person's deletion that lost a race says so (#426). Since #402 a logical deletion (UC-09), a
  hard deletion (UC-10) or a person's own erasure request (UC-42) that finds a scope or a customer account of
  theirs committed after it took its locks is answered `503` "The data store is temporarily unavailable. Please
  retry." (NFR-33), and logged once at Warning: "Request to api/persons/{id:guid} answered 503 (trace …)". That is,
  word for word, the line of a write the database could not take just then, and since every temporary database
  failure answers `503` (#422) it is the line an operator watches for an outage: a lost race read as one. The
  race's line now ends with its reason: "Request to api/persons/{id:guid} answered 503 (trace …): the deletion
  met a scope of the person's committed after it took its locks", or "a customer account", "scopes", "customer
  accounts", or both kinds joined by "and". It names the kind of row and never the row: no identifier of the
  scope, the account, the person or the caller is written (NFR-22). Still one line, still at Warning, still with
  no exception beside it, and in the structured log the reason is the line's `Reason` property. **What changes
  for an operator:** a `503` line that ends with such a reason is a request to send again, not a database to look
  at; the line of a temporary database failure is unchanged. No request, response or status changes, and the
  anonymisation pass, which answers nobody and already logged what it found, is unchanged.

- Two sends of one person's verification link at the same moment leave one live link, not two (#428). A send of
  the link again, the person's own (UC-15, `POST /api/auth/resend-verification`) or an administrator's (UC-51,
  `POST /api/persons/{id}/verification-email`), retires the links the person holds and stores a new one, in one
  transaction since #405. Two of them at the same instant each read the person's links before the other had stored
  its own, so each retired what it saw and stored one: the person was mailed two links and both worked, until one
  was followed (UC-14 then retires the other) or they expired. The person's own requests cannot meet this way
  (FR-PE-16 lets one through in a cooldown), but two administrators' can, since UC-51's cooldown is best effort,
  and so can an administrator's beside the person's own. Reproduced against PostgreSQL with one send held after it had read the
  links and the other run beside it. Each such transaction now first takes a lock of the person's verification
  links, so the second waits for the first to be committed and then retires the link it stored. The lock is a
  transaction-scoped advisory lock (`pg_advisory_xact_lock`, two keys: the class `HEVL` and the person), not a row:
  the one row both could always take is the person's, which every other transaction takes after the person's
  links (#260), and a person may hold no live link. Only these two requests take it, before any row and holding
  nothing, so nothing waits for it while holding what another transaction asks for. **What changes for a caller:**
  nothing in either answer; both requests still answer `200` and both emails are still sent (UC-51's cooldown
  stays best effort), and only the link mailed last works, as when the two requests come one after the other. The
  earlier link answers `400` "Token already used." (AF-14b). The first link of a new person (UC-06) replaces none
  and takes no lock. The OpenAPI document is unchanged. No migration, and no grant: the API's login may already
  call the function, as it does for the System Admin set's lock.

- A write the customer billing pass, the anonymisation pass or the audit writer cannot store is logged with its
  errors, not with their text alone (#425). A repository returns a failed save as its errors ("The data store is
  temporarily unavailable. Please retry." for a deadlock's victim or a lost connection, a conflict, "A data-access
  error occurred."). The two passes, which answer nobody, and the audit writer, whose caller logs a lost entry and
  lets the command's answer stand (NFR-09), threw them on as an `InvalidOperationException` whose message was the
  errors joined, the shape #390 took out of the requests. They now throw a `WriteFailedException` that carries the
  errors as the repository returned them, beside the same message. No request reaches any of the four places: each
  is caught where it is thrown, so no answer changes, and no pass does anything differently: the failed account or
  person is rolled back, counted and taken again by the next run, and an audit entry the database cannot take still
  costs only the entry. **Operators:** the exception beside three log lines changes its type and nothing else: the
  Error lines `The customer billing step "<step>" failed for account <id>` and those of the anonymisation pass, and
  the Warning `Failed to write audit log entry for <command>`. The database's own error is still in EF Core's line
  for the failed save. Shown against PostgreSQL with a fault on each write: the save of an account and the delete of
  a scope in the billing pass, the delete of a scope and the update of an account in the anonymisation pass, and,
  through HTTP, the insert of an audit entry, whose command is still answered `201`.
- The OpenAPI document lists the `409` a sign-in can answer, and that of the re-application of erasures (#424). The
  catalogue of error responses the document is built from listed a repository's own failures (`409` for a unique
  violation, another integrity rule or a row changed meanwhile, `503` for a temporary failure) only for a handler that
  returns a write's errors as `WithErrors(<x>.Errors)`. Three handlers return them in another shape, as the collection
  a service or a method of their own hands back: `POST /api/auth/login` (UC-11) those of the email code it stores for
  a challenge (AF-11g, FR-2F-08), `POST /api/auth/erasure-reconciliation` (NFR-25) those of the tokens and the
  two-factor configuration it removes, and `PUT /api/persons/{id}` (UC-08) those of the links it retires with an
  address (FR-PE-17). So the document listed no `409` for the first two, and named the write's own message for the
  `503` of none of the three, which it listed only as a failure thrown to the pipeline. `scripts/error_responses.py`
  now reads any collection of errors a handler returns, but for its validator's failures, and a handler that logs a
  write's errors and returns none (the password reset, the two-factor code resend) is still listed with none. The
  catalogue and the document are regenerated: the sign-in and the re-application of erasures gain a `409`, and the
  three gain the write's message under a `503` they already listed; the person's update already listed its `409`. No
  other entry changes. Shown through HTTP against PostgreSQL: a sign-in whose two-factor configuration is deleted
  between its read of it and the insert of its code, as a person turning two-factor off from another session
  (UC-39) deletes it, is answered `409` "Conflict: the operation violates a data-integrity rule.", with a null `data`
  and no code mailed. Nothing the API answers changes; a client generated from the document gains a `409` branch for
  the two operations. Only a caller whose password checked out can get the sign-in's `409`, as for its `402` (AF-11j):
  a wrong password, an unknown address and a deleted account are still answered the one `401` (AF-11a to AF-11e).

- The OpenAPI document no longer lists a `503` for the two-factor code resend (#423). Since #412 (below)
  `POST /api/auth/2fa/challenge/resend` (UC-46) answers its one `200` whatever its reissue throws (FR-2F-16). The
  catalogue of error responses the document is built from is read from what a handler's code reaches and did not know
  the handler's catch, so the document went on listing a `503` with a `Retry-After` header for it: that of a saturated
  password-hash gate, of a deadlock's victim or a failed commit and, since #422 (below), of any other temporary
  database failure. The document's own preface, which says that this reading adds message names inside a status and
  never a status, was untrue for that one operation. The handler now states that it contains its failures
  (`[ContainsItsFailures]`), `scripts/error_responses.py` lists none of those three sources for a handler that does,
  and the catalogue and the document are regenerated. The resend is listed with what it can answer: its `200`, the
  `400`, `408`, `413`, `414`, `415`, `431` and `505` of a request that cannot be read, the `429` of the two rate
  limits, the `500` of a failure outside the catch, such as one of the check of the token, and the proxy's `500`,
  `502` and `504`. So the `503` of #422 is listed on 105 of the 112 operations, not 106, and the resend is the seventh
  without it. Shown through HTTP against PostgreSQL with the database failing every statement the request sends, its
  audit entry's included, as a database that is down fails them: a forged and a genuine challenge are both answered
  the `200` they get while it is up. Nothing the API answers changes; a client generated from the document loses a
  `503` branch that was never taken.

- A temporary failure of the database is answered `503` whichever statement meets it (#422). When the connection was
  lost or the database was shutting down, restarting or out of resources, a save through a repository answered `503`
  "The data store is temporarily unavailable. Please retry.", and so did a deadlock's victim (#382) and a failed
  commit (#413). The same failure thrown by anything else was answered `500` "Internal server error, please try again
  later", as for a fault nobody can act on: a read, a lock statement, an update or delete of several rows, a save
  outside a repository. Every request with a person's token starts with a read of its caller, so during an outage most
  of the API answered `500`. Reproduced through HTTP against PostgreSQL, with a request's server process ended between
  two of its statements (`57P01`) and with a lock statement left waiting past its command timeout. One filter now
  answers all of them (it replaces the deadlock's and the commit's), by one rule, the data-access library's for a save
  applied to the database provider's own exception; the read of the caller asks the same rule. The answer is NFR-33's:
  `503`, that message as the only error, a null `data` and no `Retry-After`, logged once at Warning with the route
  template, the status, the trace id and the failure. **What a client should know:** any operation that reaches the
  database can now answer this `503`, a `GET` included; the request was not at fault and may be sent again, and the
  API does not retry it. That covers a connection that could not be opened or was lost, a connection pool with none
  left, a database shutting down, starting up or out of resources, and a command that timed out, a wait of thirty
  seconds for a lock among them. A request that writes in one transaction keeps nothing; one that writes statement by
  statement keeps the statements before the one that failed, as it already did when that one was a save. `500` stays
  the answer for everything else: a failure the library does not call transient, a statement the database cancelled
  (`57014`), and a timeout or lost connection that is not the database's, such as the email service's or a billing
  provider's. The two-factor code resend keeps its `200` (#412), the readiness probe its own `503` and body, and a
  billing provider's webhook is answered `503` where it was answered `500`: a failed delivery either way, for the
  provider to send again. The OpenAPI document lists the `503` on every operation that takes a person's token or whose
  handler reaches the database: 106 of the 112 operations, 34 of which listed no `503` before. The six without it read
  nothing, hand the request to a queue, or answer a failure of their own: the about, liveness, readiness and key-set
  routes, the password recovery request and the waiting list's join. **Operators:** while the database is down the log
  holds one Warning line a request, "Request to {Route} answered 503", with the database's error beside it, where it
  held an Error line from the exception middleware; an alert that counts `500`s or Error lines to notice an outage
  must count these. No setting, migration or request changes.

- A two-factor setup with no method can no longer be confirmed, and a setup no longer stores one (#421). A
  configuration has at least one method (System Requirements §4.9), and nothing kept it so. A first setup (UC-36,
  `POST /api/auth/2fa/enable`) inserted the pending configuration with neither method and recorded the methods in its
  last save, and a setup that replaced a pending one cleared the method it dropped before it recorded the one
  selected. Whatever failed in between left a pending configuration with `app_enabled = false` and
  `email_enabled = false`: the code could not be stored or its transaction committed, the scope's sender could not be
  read, the email sender failed, the last save did, or a read ended the request before it saved anything (its audit
  entry is saved with what the request had changed on the configuration by then). The confirmation (UC-37,
  `POST /api/auth/2fa/confirm`) asks a code only of a method that is enabled, so of such a configuration it asked
  none: sent with an empty body it answered `200`, returned ten recovery codes, revoked the person's tokens and
  activated two-factor with no method. The person's next sign-in was given a challenge that names no method, which
  only a recovery code completes. It needed no failure either: a confirmation sent while a first setup was between its
  insert and its last save found the same row. Reproduced through HTTP against PostgreSQL with each of those failures
  in turn, at a first setup and over a pending one, followed by the empty confirmation, and with the confirmation sent
  while the setup was held just after its insert. Two things change. The confirmation refuses a pending configuration
  with no method as it refuses a person with no setup in progress (AF-37a): `404` "No pending two-factor
  authentication setup exists.", before anything is charged, spent, issued or activated. And a setup writes the
  methods selected with the configuration: a first setup inserts it with its methods, and one that replaces a pending
  setup takes the row from one selection to the other in one write, so no write stores a configuration with neither.
  **What a client may notice:** a first setup that fails after its configuration is inserted now leaves the pending
  configuration with the methods selected, where it left one with none. `GET /api/auth/2fa` reports them as pending, a
  confirmation is refused `401` "The password or code is incorrect." for the code it lacks, the person's own email
  change is refused while the email method is pending (FR-PE-18), as for any setup not yet confirmed, and the same
  setup sent again replaces it (AF-36d). A code that was mailed before the failure, when the email sender or the last
  save failed, now confirms the setup. **Operators:** a deployment that ran an earlier version may hold configurations
  with no method. This query lists them, by the person's public id; it only reads (`two_factor_auth` and `person`),
  and the API's own login may run it. Run it on the Application Server, in production's database and in
  homologation's, once this release is deployed there:

  ```sql
  SELECT p.public_id, t.is_active, t.created_at
  FROM heimdall.two_factor_auth t
  JOIN heimdall.person p ON p.id = t.person_id
  WHERE NOT t.app_enabled AND NOT t.email_enabled
  ORDER BY t.is_active DESC, t.created_at;
  ```

  Expected: no rows, and after this release no new one can appear. A row with `is_active = false` needs nothing: its
  confirmation is refused now, and the person's next setup gives it its methods. A row with `is_active = true` is a
  person whose sign-in asks for a second factor and offers no method: they sign in with one of the recovery codes that
  confirmation returned (UC-38), and turn two-factor off with their password and a recovery code (UC-39) to set it up
  again. There is no repair in this release for a person who kept none of those codes: what to do for them is to be
  decided with the rows in hand. Sign-in itself is unchanged, and still issues a challenge to an active configuration
  with no method. The query is the statement the tests run, word for word. FR-2F-04, §4.9, UC-36 (step 2) and UC-37
  (AF-37a) say so. No request or response changes shape, and there is no migration.

- An email two-factor setup whose code is stored and never mailed no longer keeps its send counted (#420). Since
  #414 (below) a setup with the email method (UC-36, `POST /api/auth/2fa/enable`) gives the send it reserved from
  the person's account-email budget (FR-PE-16) back when it fails before its code is stored. One failure after
  that was left out: the read of the scope's sender (FR-SR-17), which follows the commit of the code. When it
  failed, nothing was mailed, the code the person held from an earlier setup was already retired, and the send
  stayed counted: the same request sent again was refused `429` "An email of this kind was sent to you recently.
  Try again in a few minutes." until the cooldown ended, and the person held no code that worked meanwhile.
  Reproduced through HTTP against PostgreSQL with that read failed, at a first setup and over a pending one. The
  send is now given back for any failure before the code is handed to the email sender, stored code or not: the
  budget is put back as it was, the request still answers the failure it had, and the retry goes through at once,
  retires the stored, unmailed code and mails a new one, which confirms the setup. Once the code is handed to the
  sender the send stays counted, whatever the sender then does with it, as it does when the save of the
  configuration that follows fails. This is for a setup's code only, as #414 is. FR-PE-16, FR-2F-19 and UC-36
  (step 4, AF-36h) say so. No request or response changes shape, and there is no migration.

- A two-factor code resend the password-hash gate sheds is logged as a warning, not as an error (#419). Since #412
  (below) whatever a genuine resend (UC-46, `POST /api/auth/2fa/challenge/resend`) throws after the check of its
  token is answered the uniform `200` and logged once at Error as "A two-factor email code was not sent again: its
  reissue failed", with the exception beside it. A saturated password-hash gate (TH-03) was one of those: the gate
  refuses the derivation of the new code when its permits stay taken, which is load and not a fault, and on every
  other operation it is answered `503` and kept out of the error log. Here it was reported as an error, with a
  stack trace, once for each resend shed. Reproduced through HTTP against PostgreSQL with every permit of the gate
  held. The answer does not change: it stays the `200` and the body a forged challenge gets, since only a genuine,
  outstanding challenge reaches the hashing and a `503` would tell it from a forged one (FR-2F-16); nothing is
  mailed, the reissue stays charged (FR-2F-13) and the code the person holds still signs in. **Operators:** the
  line is now a Warning, "A two-factor email code was not sent again: the password-hash gate shed its reissue",
  logged once and without an exception, so an alert on Error no longer fires for it; every other failure of the
  reissue keeps the Error line. The audit entry of a shed resend is that of any resend, as since #412, so the
  `CREDENTIAL_VERIFICATION_SHEDDING` signal, which counts the audit entries that carry the gate's refusal, does
  not count it: the Warning is its only trace. FR-2F-16 and UC-46 say so. No request or response changes shape,
  and there is no migration.

- An email two-factor setup that fails before its code is stored no longer keeps its send counted (#414). Starting
  a setup with the email method (UC-36, `POST /api/auth/2fa/enable`) reserves one send from the person's
  account-email budget (FR-PE-16: one per cooldown, five minutes by default, and five a day) before it writes
  anything. When a write after that failed (the pending configuration could not be created, the code of an earlier
  setup could not be retired, the new code could not be stored or its transaction committed, or PostgreSQL ended
  the request to break a deadlock), the request answered its failure and mailed nothing, which was right, but the
  send stayed counted: the same request sent again was refused `429` "An email of this kind was sent to you
  recently. Try again in a few minutes." until the cooldown ended, and at a first setup the person held no earlier
  code to use meanwhile. Reproduced through HTTP against PostgreSQL with each of those writes and the commit failed
  in turn, and with the request ended as the victim of a real deadlock (`40P01`). The send is now given back: the
  budget's three columns are put back as they were before the reservation, so the retry goes through at once and
  is charged as the send it is. The request still answers the failure it had, `503` "The data store is temporarily
  unavailable. Please retry." when the database may accept the write later. The return is one conditional write
  that applies only while the budget still is exactly as this request's reservation left it, so it can only give
  back that reservation: when another of the person's requests has reserved a send since (possible only with a
  cooldown shorter than the request, such as 0), nothing is given back and the count stays at or above what was
  sent (NFR-27), shown with one request held and the other run beside it, and with ten racing. A commit that fails for a temporary reason may
  have been applied (#413): its send is given back too, since the code it stored was never mailed, and the retry
  replaces that code. Once the code is handed to the sender the send stays counted, whatever follows: the sender,
  the save of the configuration (a failed read of the scope's sender, which lies between the commit and the
  hand-over, is #420, above). If the return itself fails, the answer is unchanged, the send stays counted as
  before, and the handler logs at Error "The send reserved for a two-factor setup code could not
  be given back: its return failed", with the exception and without the address (NFR-22); when it finds the budget
  changed it logs at Warning "The send reserved for a two-factor setup code was not given back: the account-email
  budget has changed since it was reserved". This is for a setup's code only: a verification link asked for again
  (UC-15, #405) and the notice of a changed address (UC-08) keep their reserved send counted, as before. FR-PE-16,
  FR-2F-19 and UC-36 (AF-36h) say so. No request or response changes shape, and there is no migration.

- The two-factor code resend answers a genuine challenge whose reissue fails as it answers every other request
  (#412). `POST /api/auth/2fa/challenge/resend` (UC-46) answers `200` "If the challenge is still valid, a new code
  has been sent." whether the challenge is valid, unknown, forged, expired or exhausted, so that the answer says
  nothing of an account (FR-2F-16). A forged or expired challenge stops at its token. A genuine one goes on to read
  the person and their configuration, charge the reissue, lock the configuration and commit the new code, and what
  that work threw was answered by the pipeline instead: `500` when the database failed a read, the charge or a
  commit for good, and `503` when PostgreSQL ended the request to break a deadlock (#382), when the commit failed
  for a temporary reason (#413) or when password hashing was saturated (with `Retry-After`). Only a genuine,
  outstanding challenge could be answered so. Each reproduced through HTTP against PostgreSQL beside a forged
  challenge: a statement or a commit failed one at a time, the request's server process ended inside its
  transaction (`57P01`), and its lock statement ended as the victim of a deadlock with three other sessions
  (`40P01`). Everything after the check of the token now runs inside one catch: the caller gets the same `200`
  and the same body, nothing is mailed, and the handler logs the failure once, at Error, as "A two-factor email
  code was not sent again: its reissue failed", with the exception beside it and none of the address, the code or
  the challenge (NFR-22). What was done stands. A reissue already charged stays charged (FR-2F-13); until the new
  code is committed the code the person holds still signs in (#403); when the failure comes after that commit, a
  commit the database applied and reported as lost or the read of the scope's sender, the code held is retired and
  the new one was never mailed. The person asks for another code or signs in again. A failure of the token's own
  check is left as it was: it reads nothing stored and is the same for a forged token. **Operators:** while the
  database is down this endpoint answers `200` and sends nothing, so its failures no longer show as `5xx`: the
  Error line above is their trace. The audit entry of such a resend is that of any resend, as it already was for
  a forged challenge and for a code that could not be stored, where it used to record a failed command (or, for a
  saturated hash gate, "The service is busy verifying credentials. Try again shortly."). No request or response
  changes shape. The OpenAPI document's description of the operation says so; its list of responses still names
  `503`, which is derived from the code the handler reaches and is an upper bound.

- A request whose commit fails for a temporary reason is answered `503`, as a save that fails the same way already
  was (#413). When the connection was lost or the database was shutting down, restarting or out of resources, a
  save through a repository answered `503` "The data store is temporarily unavailable. Please retry.", and the
  same failure at the `COMMIT` of a request's transaction was thrown and answered `500` "Internal server error,
  please try again later", as for a fault nobody can act on. Reproduced through HTTP against PostgreSQL, with the
  request held after its last statement and its server process ended before the commit (`57P01`). Every commit
  the API makes now classifies its failure with the data-access library's own rule for a save, and one that is
  temporary is answered as NFR-33's deadlock victim is: `503`, that message as the only error, a null `data` and
  no `Retry-After`, logged once at Warning with the route template, the status, the trace id and the failure
  (a `TransientCommitException` holding the provider's). This covers a handler's transaction and the ones the
  persistence layer opens for itself (issuing an application's credential, accepting a scope owner invitation,
  opening a registration invitation, a person's change of address or role, a billing provider's event). **What a
  client should know:** a failed commit does not say whether the database applied it. The API does not retry.
  Sent again, the request goes through when nothing was kept, and gets the operation's ordinary answer for a
  repeat when it was: `400` "Token already used." for a reset link, for instance, while an operation that may be
  repeated, such as issuing a credential, does its work a second time, as for any request sent twice. The audit
  entry of the first attempt records a failed command either way. A commit that fails for any other reason stays
  `500`, and so does the same database failure raised by a read, a lock statement or a write made outside a
  repository. No request or response changes shape; every operation that can be answered this way already listed
  its `503`, and the OpenAPI document's description of it now names this case beside the deadlock. The scheduled
  passes answer nobody: one whose commit fails logs the step, now with that exception type, and takes it again
  on its next run, as before.

- An account opened for a Scope Admin while that person is being deleted is no longer left behind (#411). Opening
  an account (UC-80, `POST /api/customer-accounts`) read the person and then inserted the account, in no
  transaction and under no lock, and a deletion of the person locks and writes the accounts it finds when it reads
  them. A logical deletion (UC-09) or the person's own erasure request (UC-42) that ran between the two left the
  account `Active` on its free plan, naming a deleted person, where the deletion takes a holder's account off its
  plan (FR-BI-07); the anonymisation pass left one naming a person it had just erased; a hard deletion (UC-10)
  that had already looked for the person's accounts left the account with no holder and no scope, which nothing
  removes; one that ran between the read and the insert had the opening answered `409` "Conflict: the operation
  violates a data-integrity rule." for the foreign key it broke; and one that took the account just inserted had
  the opening answered `500`, for the account it could no longer read back. Each reproduced through HTTP against
  PostgreSQL with one request held and the other run beside it. The opening now runs in one transaction that first
  takes the System Admin set's lock, which every deletion of a person and every suspension for erasure holds from
  before it reads the person's accounts (NFR-32), and reads the person under it, so the two run one after the
  other. A deletion that follows the opening takes the account with the person, as any account of theirs: off its
  plan beside a logical deletion or an erasure, deleted beside a hard one. An opening that follows a deletion is
  refused `404` "Person not found." (AF-80a), and the second of two openings for one person `409` "This person
  already has a customer account." (AF-80b), where one of the two was answered `409` "Conflict: a record with the
  same unique value already exists.". A deletion that met an account opened after its guard was answered `503`
  and went through when sent again (#402); the opening now waits for it, and the deletion goes through at once.
  **What it costs:** the opening of an account waits for any deletion or erasure of a person that is in progress,
  whoever the person, and those wait for it; all of them are a System Admin's or a person's own rare requests. No
  other request takes that lock. No request or response changes; `POST /api/customer-accounts` already listed its
  `503`, and the OpenAPI document's description of it now names the answer of a request ended to break a deadlock
  too (NFR-33), as for every request that takes a lock. **Operators:** an account already left that way is not
  repaired by this change; none is expected unless an account was opened in the instant its person was deleted.
  One left by a hard deletion is a row of `heimdall.customer_account` with no `person_id` that no scope names in
  `customer_account_id`. One left by a logical deletion or an erasure is a row whose `status` is `Active` and
  whose holder is logically deleted; it goes with that person's hard deletion (UC-10), or with their
  anonymisation if the pass has not erased them yet.

- A verification link sent again that cannot be stored no longer costs the person the links they hold (#405). A
  person asking for their link again (UC-15, `POST /api/auth/resend-verification`) and an administrator sending one
  (UC-51, `POST /api/persons/{id}/verification-email`) retire the person's live links and then store the new one;
  each write was committed on its own, so when the new token could not be stored (a connection lost, a statement
  ended) the earlier links were already retired and nothing replaced them. Since #394 the request answered the
  failure and mailed nothing, which was right, but every link the person held then answered "Token already used.",
  and for their own request the send was already charged to the account-email budget (FR-PE-16), so the retry was
  refused `429` until the cooldown ran out. A failed retirement of the second of two links left the first retired
  the same way. Reproduced through HTTP against PostgreSQL with the insert failed. The retirement and the new token
  are now one transaction: either the new link replaces the earlier ones, or they stand and still verify the
  address. The link is mailed only once that transaction is committed, so a link is never mailed whose token was
  not stored or beside links that were not retired. A person's own send stays charged to their budget, as that
  budget is spent before anything is issued: the retry inside the cooldown is still `429`, and the link they hold
  is what works meanwhile. An administrator's retry goes through at once, since no token was issued. The answers
  are as before: `503` "The data store is temporarily unavailable. Please retry." when the database may accept the
  write later, `409` or `400` for the other failures of a write. **What changes for an operator:** the two
  requests now hold the person's live links, in ascending id order, until the new token is inserted (whose foreign
  key takes a key-share lock on the person's row): the order a hard delete of the person or of their scope takes
  the links and then the person in, so one waits for the other and neither is ended as a deadlock's victim. No
  request, response or status changes.

- A two-factor email code that cannot be stored no longer costs the person the code they hold, and the anonymous
  reissue no longer fails in silence (#403). Issuing a code retires the configuration's outstanding ones and then
  stores the new one; each write was committed on its own, so when the new code could not be stored (a connection
  lost, a statement ended) the old one was already retired and nothing replaced it. Nothing was mailed, which was
  right, but the person held a dead code. Asking for the code again at sign-in (UC-46,
  `POST /api/auth/2fa/challenge/resend`) answered its one `200` as it must (FR-2F-16) and wrote no log line: the
  person's code stopped working, one of the challenge's three reissues was spent (FR-2F-13), and nothing told an
  operator why. Initiating a pending email setup again (UC-36, `POST /api/auth/2fa/enable`) answered `503`, but the
  code mailed before no longer confirmed, and the retry was refused `429` for the account-email cooldown
  (FR-PE-16). Reproduced through HTTP against PostgreSQL with the insert failed. The retirement and the new code
  are now one transaction: either the new code replaces the old ones, or the old ones stand and the code the
  person holds still signs them in or confirms their setup. There is never more than one live code either way.
  The reissue stays charged to the challenge, and the setup's send to the account-email budget, as each budget is
  spent before anything is issued. UC-46 still answers every request alike, and now logs the failure at Error,
  once: "A two-factor email code was not sent again: its reissue could not be stored", with the data layer's fixed
  error text and neither the address, the code nor the challenge (NFR-22). A sign-in (UC-11) and a setup (UC-36)
  answer the failure as before, `503` "The data store is temporarily unavailable. Please retry." when the database
  may accept the write later. The new code is now hashed before anything is retired, so a request the password
  hash gate turns away (`503`) leaves the old code valid too. **What changes for an operator:** issuing a code
  takes the configuration's row lock first (`SELECT 1 … FOR NO KEY UPDATE`), then its outstanding codes in
  ascending id order, then inserts: the order a delete of the configuration takes them in, so a reissue beside a
  person's hard delete waits for it, or makes it wait, and neither is ended as a deadlock's victim (reproduced
  without the lock: `40P01`). No request, response or status changes.

- A person's deletion that meets a scope or a customer account of theirs committed in the same instant is told to
  retry, no longer answered `500` (#402). A logical deletion (UC-09), a hard deletion (UC-10) and a person's own
  erasure request (UC-42) lock the scopes the person owns, then the customer accounts they will write, and write
  only what they locked. A customer who creates a scope (UC-01) at that moment holds their account's row, which
  the deletion asks for after it has read which scopes to lock: when the creation commits, the deletion finds a
  billed scope of the person's that it did not lock. So it does when a System Admin opens an account for the
  person (UC-80) between the deletion's look at their account and its write of it. The deletion rightly wrote
  neither, and nothing of it was kept, but it said so with an unhandled error: `500` "Internal server error,
  please try again later", for a request that goes through when sent again. It is now answered as a request
  PostgreSQL ends to break a deadlock is (NFR-33): `503` "The data store is temporarily unavailable. Please
  retry.", with a null `data` and no `Retry-After`, the transaction rolled back, and one Warning line with the
  route template, the status and the trace id. Sent again, the deletion reads the new scope or account before it
  locks, and takes it with the person. The API does not retry by itself and takes no further lock. The
  anonymisation pass (NFR-20), which can meet the same scope when it suspends a person whose erasure was waiting,
  is unchanged: it logs the step, reports it in its run, and takes the person again on its next run. A deletion
  that reached its writes without having taken its locks at all would be a defect in the API, not this case, and
  is still an unhandled error. No request or response changes otherwise: the three operations already listed
  `503`.

- A hard delete that reaches invitations no longer ends in a deadlock with another hard delete, or with the
  anonymisation pass, that reaches the same ones. An invitation is reached by its scope, by the person it names or
  who sent it, and by the application that sent it, so a deletion passed over `heimdall.scope_owner_invitation` and
  `heimdall.registration_invitation` more than once: the hard delete of a person (UC-10) removed the owner
  invitations naming them and then, through the foreign key of their row, cleared their name from the ones they
  sent, and cleared it from the registration invitations they sent and then from the ones their applications sent;
  the anonymisation pass (NFR-20) voided the open owner invitations naming a person and then cleared the ones they
  sent. Each held the rows of its first pass while it asked for the second's. The hard delete of a scope (UC-05)
  takes a scope's invitations in one statement, under the lock of that scope alone, which neither of the others
  holds for a scope the person does not own: with one invitation of each pass in that scope it took the second,
  waited for the first, and PostgreSQL ended one of the two. Four cases were reproduced, each with two rows: on the
  owner invitations, the pass beside a scope's hard delete, a person's hard delete beside a scope's, and the hard
  delete of a customer, whose billed scope goes with them, beside the pass; on the registration invitations, the
  hard delete of a person who owns an application in a scope they no longer own (UC-22 leaves an ex-owner their
  applications) beside that scope's. The request that lost was answered `503` "The data store is temporarily
  unavailable. Please retry." (NFR-33); the pass that lost logged the step and did it again on its next run. Every
  transaction that writes several invitations now locks all of them before it writes anything, right after its
  scope, System Admin and customer account locks: one statement a table, in ascending id order, the registration
  invitations and then the scope owner invitations, over everything its statements and the foreign keys of the rows
  it deletes will reach. That is the hard delete of a scope, of a person with the billed scopes they alone own, and
  of an application (UC-20); the anonymisation of a customer whose scopes go with them; the billing pass's deletion
  of an account's scopes; and the pass's three statements over the invitations of the identities it erased, where
  clearing an erased person as a sender and deleting the invitations that registered them are now one transaction,
  as the two writes of their owner invitations were. Holding none while it waits for another, none of them can be
  one of two that wait for each other over invitations; the rule and the reasons are written down at
  `IScopeCascades`. A request that writes a single invitation (an answer, a withdrawal, a revocation, a redemption,
  the issue of a code) is unchanged. The scheduled purge (NFR-19) is unchanged too: it never waits for a row. **What
  changes for an operator:** a hard delete, and each step of the pass, sends one or two more statements (`SELECT 1 …
  ORDER BY id FOR UPDATE`), and waits there, before it has written anything, for another deletion that holds one of
  its invitations, where it used to wait at the statement that reached the row. An invitation stored after that lock
  and before the statement that reaches it (a code issued to the scope in that instant) is still taken as the table
  stores it, so a `503` from there stays possible and is answered as before. No request, response or stored data
  changes, and there is no migration.
- A password-reset or verification link whose token the database could not store is no longer mailed (#394).
  The two services that issue a link inserted its token and went on to the email whatever the insert returned,
  so a failed insert (the database unreachable for a moment, a statement ended) left the request answering as if
  the link existed and the person holding a link that `400` "Invalid token" refused when followed (AF-13c,
  AF-14c). A link is now mailed only once its token is stored, and the failure goes where each caller's does:
  - An administrator's password reset for a person (UC-52, `POST /api/persons/{id}/password-reset`) and
    verification email for a person (UC-51, `POST /api/persons/{id}/verification-email`), and a person's own
    request for their link again (UC-15, `POST /api/auth/resend-verification`), were answered `200` and are now
    answered as any failed write is: `503` "The data store is temporarily unavailable. Please retry." for a
    transient failure, `409` for a conflict with what is stored, `400` "A data-access error occurred." for one
    the data layer cannot classify. Nothing was stored, so the administrator's cooldown is not started and the
    same request sent again goes through. A person's own resend stays charged to their account-email budget
    (FR-PE-16), as it already was when retiring their earlier links failed, so theirs is answered `429` until
    the cooldown ends.
  - Creating a person (UC-06: `POST /api/persons`, `POST /api/scopes/{scopeId}/persons`,
    `POST /api/scopes/{scopeId}/owners`) has stored the person by then and still answers `201`: the person
    stands without a verification email, as when the email cannot be delivered, and asks for the link again
    (UC-15) or has an administrator send it (UC-51).
  - The anonymous password recovery (UC-12, `POST /api/auth/password-recovery`) is answered before anybody is
    looked up, so its `200` is unchanged and still says nothing about the address; the worker sends nothing.

  The OpenAPI document gains the `503` of `POST /api/persons/{id}/password-reset`, and now lists two answers
  that retiring a person's earlier links could already give: the `503` of
  `POST /api/persons/{id}/verification-email` and the `409` of `POST /api/auth/resend-verification`.
  **Operators:** where nobody is answered the failure it is logged once, at Error, with the data layer's
  error and neither the address nor the token (NFR-22): `A new person's verification link was not sent: its
  token could not be stored: <error>` for a creation, and `A password reset link was not sent: its token
  could not be stored: <error>` for a recovery. An answered `503` is logged as every `503` is.
- A scope a customer creates while their account is being written is no longer created on what the account was
  before (#393). The creation (UC-01) read the account, its holder and the plan's scope count and then inserted,
  holding no lock: beside a request that held the account's row lock, the insert only waited at its foreign key
  and then went through. A holder logically deleted at that moment (UC-09; their own erasure request, UC-42,
  suspends them through the same step) was left with a live scope, billed to an account with no plan, which the
  deletion was meant to take with it (FR-BI-07); a holder hard-deleted at that moment (UC-10) was answered `409` "Conflict: the operation violates a
  data-integrity rule." for the foreign key the insert broke; and two scopes created at once both passed the
  plan's last place, which FR-BI-06 accepted. A customer's creation now takes the account's row lock first, in a
  transaction of its own, and decides on the account as it stands under it, so it and the other writers of the
  account (a holder's deletion or erasure, the provider's events, a grant, the billing pass, a scope's move or
  hard delete) run one after the other. After the holder's deletion it is refused `403` "Only the holder of the
  account paying for this scope can change it." (AF-01c); after a suspension or a lapse, as the account's state
  says (AF-01f, AF-01g); and the second of two creations at the limit `403` "Your plan's scope limit is
  reached.". **What it costs:** the scope creations under one customer account run one at a time, and each waits
  for any other writer of that account; a System Admin's unbilled scope takes no lock. No request or response
  changes; the OpenAPI document's description of the `503` of `POST /api/scopes`, a status it already listed, now
  names the answer of a request ended to break a deadlock too (NFR-33), as for every request that takes a lock.
  **Operators:** a scope already left that way is not removed by this change; none is expected unless a
  customer created a scope in the instant they were deleted. One is a live row of `heimdall.scope` whose only
  owner is logically deleted and whose `customer_account_id` names their account; it goes with the holder's hard
  deletion or anonymisation, or is deleted by a System Admin (UC-04, UC-05).
- The scheduled purge (NFR-19) no longer ends in a deadlock with a request that writes the rows it is removing
  (#392). It deleted each batch row by row, by id, and waited for any row another transaction held, while the hard
  delete of a scope (UC-05), of a person (UC-10) or of an application (UC-20) and the disabling of two-factor
  (UC-39) take the same ended registration invitations and scope owner invitations, expired two-factor email codes
  and spent application credentials in the order the table stores them. Each side could hold one row and wait for
  the other until PostgreSQL ended one of them: the request was answered `503` "The data store is temporarily
  unavailable. Please retry." (NFR-33), or the purge's batch was logged and left to the next run. A batch is now
  one statement that locks its rows `FOR UPDATE SKIP LOCKED` and deletes the ones it got, for every table the purge
  deletes from. A transaction that never waits cannot be one of two that wait for each other, so no order of rows
  has to be kept between the purge and the requests. **What changes for an operator:** a row another transaction
  holds just as a batch reaches it is left to the next run, so it outlives its retention period by one more purge
  interval (`HEIMDALL_RETENTION_PURGE_INTERVAL_MINUTES`, an hour by default) each time that happens; the run counts
  it among the rows "still due" of its log line, where a row that is never let go shows as a backlog that does not
  drain. A batch whose rows are all held no longer ends a table's run: the rows behind it are removed in the same
  run, where a full batch that removed nothing used to stop the table until the next one. Two instances purging at
  once pass each other's rows by instead of one waiting for the other. No request, response or stored data
  changes.
- Three writes that delete several rows of one kind no longer end in a deadlock with a delete that takes the same
  rows the other way round (#392). A save deletes its rows by id, while a statement that deletes a set of rows, or
  a foreign key that removes the rows of a deleted parent, takes them in the order the table stores them, which is
  not the order of their ids once the table reuses the room of deleted rows. With two such rows stored the later
  one first, each side held one and waited for the other until PostgreSQL ended one of them. Regenerating recovery
  codes (UC-40) deleted the old codes that way beside the delete of the two-factor configuration: two-factor
  disabled (UC-39), or the person or their scope hard-deleted (UC-10, UC-05). It now locks the configuration's row
  first, as the confirmation that issues the first codes does (UC-37), so the two meet there, and it writes the new
  codes and removes the old ones in one transaction: a failure between the two used to leave the new codes, which
  nobody was shown, valid beside the old ones, and now leaves the old ones alone. Of two regenerations at the same
  moment the second now replaces the first's codes too, where both sets stayed valid. The confirmation of a
  registration (UC-47), which removes its address's other pending registrations, and the scheduled purge (NFR-19),
  which removes the expired ones, deleted a scope's pending registrations that way beside the hard delete of the
  scope (UC-05), which now locks them in ascending id order before it deletes them, the order written down at
  `IScopeCascades`. The request PostgreSQL ended was answered `503` "The data store is temporarily unavailable.
  Please retry." (NFR-33), or was the removal of the other registrations or the purge's batch, which are logged
  and left to the next run. No request, response or stored data changes. The purge's other tables are the entry
  above.
- A first sign-in through Google into a scope while that scope is being deleted no longer slips past the deletion
  (#391). Deleting a scope acts on the members it finds, and a Google User created at that moment (UC-25) was not
  among them. Beside a hard delete of the scope (UC-05), or of the person who alone owns it when it is billed
  (UC-10), which removes the scope the same way, a sign-up without an invitation code was answered `200` with a
  token and its new Google User was then removed with the scope, without the erased-subject tombstone the deletion
  writes for the members it read (NFR-21), and without which the target of the audit entry its sign-up wrote is
  never cleared: the audit pass passes it over, and the database refuses the clearing; a sign-up with a code was
  answered `409` "Conflict: the operation violates a data-integrity rule.".
  Beside a logical delete (UC-04), either sign-up left a live Google User in the deleted scope, holding a token, its
  invitation code spent. The sign-up now takes the scope's lock before it writes, the lock both deletions hold, as
  the requests that create a `User` do (#384), so the two run one after the other: a Google User created first is
  tombstoned and removed, or marked deleted, with the scope's other members, and a sign-up that follows the
  deletion is refused as for a scope that does not exist or is deleted — `403` "Google sign-in is not available
  for this scope." — nobody created and the invitation code unspent. A returning Google User's sign-in takes no
  lock and is unchanged. No request or response changes. **Operators:** nothing already stored is changed, and
  none of this is expected unless somebody first signed in through Google in the instant their scope was deleted.
  A Google User left live in a logically deleted scope cannot sign in, since the scope refuses every sign-in, and
  is marked deleted by deleting the scope again (`DELETE /api/scopes/{id}` runs its cascade again for a scope
  already deleted). An audit entry naming a Google User that a hard delete removed without a tombstone keeps
  naming that id: the Operations & Infrastructure Document, §0.4, counts such entries and says what to do about
  one (#404, under Changed).
- A database failure while a customer's billed scopes and account are written is answered as any other failed
  write is, no longer `500` "Internal server error, please try again later". Deleting a person (UC-09), hard-deleting
  one (UC-10) and a person's erasure request (UC-42) soft-delete or delete the billed scopes the person alone owns
  and take their account off its plan; hard-deleting a scope (UC-05) and moving one to another account (UC-82)
  delete the holderless account they leave empty. When one of those writes failed, the request was rolled back, as
  it should be, but answered `500`, whatever the failure was. It now gets the answer the same failure gets
  anywhere else: `503` "The data store is temporarily unavailable. Please retry." when PostgreSQL ended the
  request to break a deadlock (NFR-33) or the database could not be reached, `409` for a conflict with what is
  stored, and `400` "A data-access error occurred." for a failure the data layer cannot classify. Nothing of the
  request is kept in any of these cases, and one answered `503` can be sent again as it is. No status is new to
  these five operations; the OpenAPI document's description of the `503` of `DELETE /api/persons/{id}`,
  `POST /api/auth/erasure-request` and `PUT /api/scopes/{scopeId}/customer-account` now says the handler can
  answer it too. The anonymisation pass and the customer billing pass are unchanged: a person or an account whose
  write fails is rolled back, logged, and taken again by the next run. **Operators:** such a failure no longer
  shows as a `500` with a stack trace from the exception middleware; a `503` is logged once, as
  `Request to <route> answered 503 (trace <id>)` at Warning, and the database's own error is in EF Core's log
  line for the failed save.
- A request that PostgreSQL ends to break a deadlock with another write is answered the same way wherever it was
  ended (#382, NFR-33): `503 Service Unavailable` with "The data store is temporarily unavailable. Please
  retry.", a null `data` and no `Retry-After`. That was already the answer when the statement ended was a save
  made through a repository. When it was an update or a delete of several rows in one statement, or the taking of
  a row lock or of an advisory lock, the request was answered `500` with "Internal server error, please try again
  later", as for a fault nobody can act on: the hard delete of a scope (UC-05), for one, could get either, and a
  password reset (UC-13) ended while writing the new password got the `500`. The answer means what it meant
  before: the ended transaction was rolled back, and the same request sent again is decided anew. The API does
  not retry it itself, and no other failure is answered differently. The OpenAPI document lists this `503` on the
  55 operations that can reach such a statement, 28 of which listed no `503` before; on the 6 whose only `503`
  was the password-hash gate's, the response's schema is now the operation's own envelope, which both bodies fit.
  **Operators:** the request is logged once, as `Request to <route> answered 503 (trace <id>)` at Warning with
  PostgreSQL's error beside it, where it was an Error with a stack trace from the exception middleware. An alert
  on `500`s no longer sees a deadlock, and each such line is still worth reading: a deadlock means two writes
  took their rows in different orders.
- Hard-deleting a person no longer ends in a deadlock with a reset or a verification that is retiring the same
  person's other links (#383). Once a link has reset the password (UC-13) or verified the address (UC-14), the
  person's other live links of that kind are retired one row after another. They were taken in the order the
  table stores them, which is not the order of their ids once the table reuses the room of purged rows, while the
  hard delete of the person (UC-10) removes the same rows by id. With two such links stored the later one first,
  each request held one and waited for the other until PostgreSQL ended one of them: the deletion, answered as
  "temporarily unavailable", or the retirement, which is logged and leaves the links to expire. The links are now
  retired in ascending id order, written down at `IScopeCascades` as the order for several rows of one kind, and
  the hard delete of a person's scope (UC-05), which deletes its members' links in one statement, locks them in
  that order first, so it cannot meet the retirement the other way round either. Two links of one person followed
  at the same moment already retired the others the same way and never waited on each other in opposite orders.
  No request, response or stored data changes.
- A user created in a scope while that scope is being deleted is no longer left behind (#384). Deleting a scope
  acts on the members it finds, and a `User` created at that moment — by an owner or a System Admin (UC-06), by
  following a registration's confirmation link (UC-47) or by registering with an invitation code (UC-68) — was not
  among them: a hard delete (UC-05) left the person in the database, naming a scope that no longer existed, and
  a logical delete (UC-04) left them live in a deleted scope. The three requests now take the scope's lock before
  they write, the lock both deletions hold, so the two run one after the other: a user created first is deleted
  with the scope's other members, and a creation that follows the deletion is refused as for a scope that does
  not exist — `404` "Scope not found.", `400` "Invalid token." or `403` "This instance is not accepting new
  accounts.", the invitation code unspent. No request or response changes. **Operators:** a person already left
  that way is not removed by this change; none is expected unless a user was created in the instant their scope
  was hard-deleted. One is a row of `heimdall.person` whose `scope_id` no row of `heimdall.scope` has, and is
  removed by hard-deleting the person (UC-10).
- A holderless customer account is deleted with its last scope also when its last scopes leave it at the same
  moment (#385). Hard-deleting a scope (UC-05) asked whether a scope was still billed to the account without
  holding the account's row lock, so two requests that each removed one of its last two scopes — two hard deletes,
  or one beside a scope's move to another account (UC-82) or the hard deletion of the other scope's only owner
  (UC-10) — each still saw the other's scope and both kept the account. It was left with no holder and no scope,
  shown in the account list, and nothing deleted it any more. The hard delete of a billed scope now locks the
  account's row after the scope's and before it removes anything, as every other writer of an account does, and
  decides under it; it also acts on the account the scope is billed to once its lock is held, not the one read
  before. No request or response changes. **Operators:** an account already left that way is not removed by
  this change; none is expected unless two such requests were sent together. One shows in
  `GET /api/customer-accounts` with no holder and no scope.
- A hard delete no longer ends in a deadlock with a request that redeems something of the same person or scope
  (#260). The two took the same rows in opposite orders: resetting a password or verifying an address writes the
  token and then the person, while the hard delete of their scope locked the person and reached the token through
  its foreign key; PostgreSQL ended one of them, as a 500 or a "temporarily unavailable" answer. The same held for
  the confirmation of a second factor, a pending registration's confirmation, a registration by invitation code, a
  scope owner invitation's acceptance, a new invitation code to an address that had one while its sender, a person
  or an application, was hard-deleted, and a scope's logical delete beside the hard delete of a member who owns an
  application. Every write of these rows now follows one order, written down at `IScopeCascades`: what references
  a row before the row. A hard delete removes the tokens, the two-factor configuration and the invitations itself,
  and clears the sender's name on the invitations sent, before the person, the application or the scope; a scope's
  logical delete marks its applications before its members; a redemption locks its invitation, and a confirmation
  its two-factor configuration, before writing anything else. No request, response or stored data changes.
- A blocked erasure request names the guard that blocks it now (#261). The daily retry released a request once
  neither guard held, but kept the first reason when the block moved from one to the other: a System Admin who
  handed over the scope they alone owned was still told to transfer its ownership, in UC-43's list and in their
  data export, when what blocked them was being the last active System Admin. The retry now writes the reason
  that holds, asking the guards in the order the request does.
- The README's use case tracker lists UC-74 to UC-84, all delivered: the customer accounts and their billing, and an
  application's permission to send registration invitations. It shows the LGPD & GDPR Compliance milestone as
  complete (20 / 20), as its own tables of that milestone already did.
- The API client collections in `api-client/` hold a request for each of the API's 112 operations. They said they
  did while the `.http` files covered 84 and the Bruno collection 82. The new requests are customer accounts and
  billing, the plans, the data subject rights, scope owner invitations, the deletion impact, a scope's move to
  another customer account, the self-registration toggle and the second-factor code resend, and in Bruno also the
  readiness check and a scope's email links. The `.http` note on a scope's email links says which fields a body
  that leaves them out clears.
- FR-AP-13 and UC-56 say an application token is signed ES256, as every token has been since 3.0.0 (they said
  HMAC-SHA256).
- The Vision Document says a System Admin may be a named owner of scopes, and that an application's owner is a
  Scope Admin or System Admin who owns its scope, never a User, as FR-SC-08, FR-PE-10 and FR-AP-03 say (it said a
  System Admin owns no scope, and that a User may own an application). It no longer says a Scope Admin must own at
  least one scope: a new customer owns none until they create their first.
- FR-SC-04 and FR-SC-05 say a Scope Admin updates and logically deletes the scopes their customer account pays for,
  as FR-BI-04 and the code do (they named System Admins only).
- The API client's README says which address each collection points at, and Bruno's `Local HTTPS` environment uses
  the `https` launch profile's port, 7235 (it had 8080, where only plain HTTP is served).

## [9.0.0] - 2026-12-18

### Upgrading from 8.x to 9.0

- **Release with heimdall-ui 5.0.0:** it reads the plans' new price lists and opens Moneta's hosted checkout; an
  older heimdall-ui shows the plans without prices.
- **Operators:** `HEIMDALL_BILLING_PROVIDER=paddle` now stops start-up, and the `HEIMDALL_PADDLE_*` settings are
  gone. To take payments, set `HEIMDALL_BILLING_PROVIDER=moneta` and the `HEIMDALL_MONETA_*` settings (the base URL,
  API key, webhook secret, price ids, and success and cancel URLs are required; the return URL is optional), and point
  the Heimdall integration's webhook in Moneta at `/api/billing/moneta/webhook`. `docker-compose.yml` passes them
  through. Paddle never went live, so no subscription moves.
- **API clients:** `GET /api/plans` lists each plan's prices as `monthlyPrices` and `yearlyPrices`, one entry per
  currency ordered by currency code, in place of `monthlyPrice` and `yearlyPrice`.

### Added

- A Scope Admin's password recovery through a scope they own: `POST /api/auth/password-recovery` takes an optional
  `scopeAdmin`, and with the scope's `scopeId` it seeks the Scope Admin who owns that scope rather than a User of it
  with the same address. The email comes from the scope's sender and, while they are its only owner, links to its
  `passwordResetUrl`; with a co-owner, to Heimdall's own reset page. A System Admin is never sought this way, and a
  request that matches no owner of a live scope sends nothing and is answered as any other (FR-PR-09).
- Payments through Moneta (`ArturRios.Billing.Moneta`): a checkout opens Moneta's hosted page, sending the holder's
  email address at the first checkout; the customer area is Moneta's; Moneta's events, signed with its webhook
  secret, move the accounts.
- The account shows `cancelsAtPeriodEnd`: whether the customer canceled the subscription in Moneta, so it ends,
  rather than renews, when its period ends.
- Choosing the account's own plan and cycle again asks Moneta for them, which takes back a cheaper plan chosen for
  the next renewal: `202 Accepted` — "Your plan stays as it is…", in place of `409` "already on this plan".
- A System Admin can forget a customer account's pending checkout (UC-84, FR-BI-25):
  `DELETE /api/customer-accounts/{accountId}/pending-checkout`. It is the way out for a customer whose paid checkout
  never reached their account (after a webhook secret rotation, AF-79j), whom **Subscribe** kept answering "Your
  payment is being confirmed…". Heimdall asks Moneta first and forgets only a checkout that can no longer be paid
  (paid, failed, expired or canceled); an open one, or one whose payment is processing, answers `409`, as do an
  account with no pending checkout and one with a subscription. Refund and cancel the subscription in Moneta first,
  or the customer pays twice. The audit trail records `PendingCheckoutForgotten:<checkoutId>`.
- `GET /api/customer-accounts` and `GET /api/customer-account` show `pendingCheckout`, whether the account has a
  checkout Moneta hasn't settled on it yet, and `pendingCheckoutAt`, when it was started.

### Changed

- Status rules follow Moneta (FR-BI-17, FR-BI-21): a failed renewal makes an account `PastDue` with no grace period
  while Moneta retries it; Moneta's suspension suspends it with no deletion date, and only its cancellation starts
  the countdown to the deletion of its scopes and sends the suspension notice; paying the open bill restores it. A
  lost chargeback suspends the account as Moneta does. An ended subscription or free plan keeps its grace period.
  An account billed for no scope is suspended too, keeping its subscription so a second checkout can't charge
  twice; when Moneta cancels it, it returns to `NoPlan` rather than counting down to deleting nothing.
- The billing pass calls no provider: an account whose grace has ended is suspended, or returned to `NoPlan` when
  it is billed for no scope, under its row lock; a subscription still held then is logged for the operator. The
  pass's summary no longer counts cancel failures.
- A plan change's answer says that a change that costs more (a bigger plan, or yearly in place of monthly) shows
  once its payment is confirmed, and one that costs less from the next renewal.
- A suspended account can't change its plan (`409`, "pay the open bill in Manage payment"): a dearer plan would be
  charged while it stays suspended.
- The deletion of a suspended account's scopes waits three days after a checkout it started, while that payment's
  event may still be on its way; an account left with no billed scope is returned to `NoPlan` with no "your
  scopes have been deleted" email, and gets no deletion reminders.
- Starting a checkout settles the previous one first: a paid or processing one answers that the payment is being
  confirmed, and an open one is canceled before the new one starts.
- The Privacy Notice is version 1.8: a customer now buys a plan from the operator through Moneta, the operator's
  own billing system, with Stripe processing the card as the operator's processor, and Heimdall sends Moneta the
  holder's email address at the first checkout. The legal basis records the new version.
- The billing requirements, use cases and operations describe payments through Moneta, which decides renewals,
  retries, suspension and cancellation; Heimdall follows its events and keeps the grace period of an ended
  subscription or grant and the deletion of scopes.
- The use cases and operations say how to free a customer whose paid checkout never reached their account (UC-76
  AF-76j, UC-79 AF-79j, Operations §0.3 and "Rotating the webhook secret"): refund and cancel the subscription in
  Moneta, then forget the pending checkout (UC-84, FR-BI-25), and the customer checks out again. Canceling alone no
  longer reads as the way out: its event can't be matched to the account either.

### Security

- A checkout starts only once the account holder's email is verified: otherwise `409 Conflict` — "Verify your email
  address before subscribing: open the link we sent you, or send a new one from your profile." (UC-76 AF-76l). A first
  checkout sends the holder's email to Moneta, which joins a customer it already knows by that email, and Heimdall
  would then open that customer's area for the holder (Threat Model TH-72). The Operations & Infrastructure Document
  now says when and how to erase a departing customer in Moneta.

### Removed

- Paddle: its provider, settings and webhook route (`/api/billing/paddle/webhook` answers `404`).

## [8.5.1] - 2026-12-17

### Changed

- A code given to the caller (`"delivery": "caller"`) no longer holds back a later email to the same address: the
  cooldown only counts emailed invitations. Its audit entry is now `RegistrationInvitationSentToCaller`, with the
  invitation as target, instead of `RegistrationInvitationSent` (FR-RI-15, FR-RI-28). A caller that loses the answer
  sends again, which revokes those codes and issues new ones.
- A scope's sender name also refuses invisible formatting characters, such as a bidirectional override, a zero-width
  space, a byte order mark or a line or paragraph separator, as Hermes does. The message is now "The sender name
  must be 1 to 64 characters, with no line breaks or invisible characters and none of \" < > @ \\.".

### Fixed

- Sending a two-factor email code now stops with its request: the lookup of the scope's sender and the code's write
  get the request's cancellation.

## [8.5.0] - 2026-12-17

### Upgrading

- **Migration:** `AddScopeSenderAndInvitationDelivery` adds `email_sender_address` and `email_sender_name` to `scope`
  and `delivery` (`0`, email) to `registration_invitation`. It runs at the deploy like every migration.
- **Release with heimdall-ui, the UI first:** the new keys below (`senderAddress` and `senderName` on scopes,
  `delivery` on invitations) are unknown to heimdall-ui 4.6.0's generated models, which reject them, so an environment
  still on 4.6.0 can't read its scopes or its invitations from this API. heimdall-ui 4.7.0 reads them and works
  with heimdall-api 8.4.0: deploy it first, then this API right after. Other clients need regenerating only if their
  generated models reject unknown keys.
- A scope's sender address must be one Hermes lets Heimdall send from: list it in Heimdall's client `SENDERS` in
  Hermes (Hermes 1.2.0 or later) before setting it here.

### Added

- A scope can have its own email sender (FR-SR-16, FR-SR-17): `senderAddress` and `senderName` on
  `PUT /api/scopes/{id}/email-links`, and on every scope output. Only a System Admin may change them; an owner's
  change answers `403` — "Only a System Admin may change a scope's email sender." (TH-71), while an owner's request
  that sends them back unchanged still saves its links. An omitted field keeps its value; `null` or an empty one
  clears it. An address Hermes does not list for Heimdall answers `400` — "Heimdall may not send from this
  address."; a Hermes that can't be reached answers `503` and nothing changes. Without Hermes any valid address is
  accepted.
- Every email to a scope's users, and every invitation to the scope, goes out from that sender: verification,
  password reset, two-factor codes, the email-change notice, the restriction-lift notice, registration links and
  notices, and registration invitations. Heimdall's own administrators keep Heimdall's sender. If Hermes refuses the
  scope's sender, the email is sent once more from Heimdall's and a warning naming the scope is logged.
- An application sending its scope's invitations with its own token may ask for `"delivery": "caller"` (FR-RI-27,
  FR-RI-28): Heimdall mails nothing, applies no cooldown, and answers each sent invitation's `code` once, for the
  application to deliver itself. It is never stored or logged. A person asking for it gets `400` — "Only an
  application may receive invitation codes."; an unknown delivery `400` — "Delivery must be email or caller.".
  Invitations list their `delivery`.

### Changed

- EF Core, ASP.NET Core Data Protection and `Microsoft.Extensions.*` 10.0.15 → 10.0.16, with the `dotnet-ef` tool, and
  test-only `Microsoft.NET.Test.Sdk` 18.12.0 → 18.13.0. The HTTP API and the database schema are unchanged.

### Security

- The `Microsoft.Bcl.Cryptography` pin that 8.4.0 added for GHSA-jhxf-6qff-p2jg is gone: `ArturRios.Jwt` 1.5.0 →
  1.5.1, `ArturRios.Util.WebApi` 6.0.2 → 6.0.3 and, test-only, `ArturRios.Util.Test` 6.1.2 → 6.1.3 require the fixed
  10.0.16 themselves. Every project still resolves 10.0.16.

## [8.4.0] - 2026-12-10

### Upgrading

- **Migration:** `AddApplicationRegistrationInvitations` adds `can_send_registration_invitations` (false) to
  `application`, `invited_by_application_id` to `registration_invitation` and `actor_application_id` to `audit_log`,
  and keeps the new audit column immutable like the rest of the entry. It runs at the deploy like every migration.
- The new keys below are additions: a client whose generated models reject unknown keys needs regenerating.

### Added

- An application may send its scope's registration invitations (FR-AP-17, FR-AP-18, #341). A System Admin, or any
  owner of the scope, turns the permission on or off with
  `PUT /api/scopes/{scopeId}/applications/{id}/registration-invitations` `{ enabled }` (UC-83); it is off for every
  application until then.
- With it on, the application's own token (UC-56) is accepted by `POST`, `GET` and
  `DELETE /api/scopes/{id}/registration-invitations` for its own scope only: `401` once the token is no longer
  honoured, `403` — "This application may not manage this scope's registration invitations." for another scope or
  with the permission off. Everything else about sending is unchanged. The application lists and revokes only the
  invitations it sent, and is rate-limited per application. Every other route still refuses an application token.
- `canSendRegistrationInvitations` on applications; `invitedByApplicationId` and `invitedByApplicationName` on
  registration invitations; `actorApplicationId` on audit entries, which name the application that acted.
- An application's invitations name it as the inviter in their email, and keep working after the permission is
  turned off or the application is deleted; the scope's owners still see and revoke them.

### Security

- GHSA-jhxf-6qff-p2jg (CVE-2026-128145, a .NET denial of service): `Microsoft.Bcl.Cryptography` is pinned to the
  fixed 10.0.16, and the runtime image moves from `aspnet:10.0.15` to `aspnet:10.0.16`.

## [8.3.0] - 2026-12-08

### Upgrading

- **Release with heimdall-ui, the UI first:** the new keys below (`suspendedAt`, `deletionDueAt`, `lapseCause` and
  `customerAccountSuspended`) are unknown to heimdall-ui 4.1.0's generated models, which reject them, so an
  environment still on 4.1.0 can't read its scopes or its account from this API. The heimdall-ui release that reads
  them works with heimdall-api 8.2.0: deploy it first, then this API right after. This is a breaking change for API
  clients only if their generated models reject unknown keys.
- **Before relying on it, set the provider's payment-retry period to 14 days or more** (Operations & Infrastructure
  §0.3): the grace period starts when the account becomes `PastDue`, and the provider must not cancel the
  subscription before it ends.
- **Accounts already `PastDue`** enter the pass's schedule from its first run, and get the email for wherever they
  are in it (grace started, seven days left, two days left, or suspended).
- **A free grant that already lapsed** starts a whole grace period at the first run, with its email.
- **With billing off the pass holds every account:** no grace emails, no suspension, no deletion, until a provider is
  configured (`HEIMDALL_BILLING_PROVIDER`). The customer can't pay while billing is off. The dates are not moved: one
  that passed meanwhile is acted on at the first run once billing is on (Operations & Infrastructure, *The
  customer-billing pass*).
- **Migration:** `AddMissedPayments` adds the lapse columns to `customer_account` and the `customer_notice` table. It runs at the deploy
  like every migration.
- `HEIMDALL_BILLING_DELETION_DAYS` is optional (default 90). An invalid value refuses to start, as
  `HEIMDALL_BILLING_GRACE_DAYS` does.

### Added

- The customer billing pass (FR-BI-20 to FR-BI-24): `CustomerBillingService`, named `customer-billing`, runs every
  hour; while billing is off it holds every account and does nothing. It starts the grace period of an ended
  free grant, suspends an account whose grace period has ended, returns to `NoPlan` an account billed for no scope,
  and hard-deletes the scopes of an account suspended for the whole deletion period, logging the deleted scopes'
  public ids at Information. A run that could not finish a step logs
  `SCHEDULED_PASS_FAILED customer-billing` at Error: a cancel at the provider failed, an account failed, or a
  subscription was canceled at the provider while its account was found restored (the operator must refund it or
  restore it at the provider; Operations & Infrastructure, *The customer-billing pass*).
- Suspension and deletion: the pass cancels the subscription at the provider first and writes the account second,
  so an account is never suspended with its subscription still billing. Each step takes at most 100 accounts per run.
- Notices to the account holder, each sent once (`CustomerNotice`): `GraceStarted`, `GraceSevenDaysLeft`,
  `GraceTwoDaysLeft`, `Suspended`, `DeletionThirtyDaysLeft`, `DeletionSevenDaysLeft`, `ScopesDeleted` and
  `PlanFull`. A pass that was down sends the latest notice due, not a burst. The grace and deletion notices state
  the whole days really left, with the date, so a late reminder says "4 days", not "7 days". They go only to a
  live holder: none to an account without one, or whose holder is deleted or suspended for erasure.
- `HEIMDALL_BILLING_DELETION_DAYS`: the days between a suspension and the deletion, 90 by default, from 1 to 365.
  Like `HEIMDALL_BILLING_GRACE_DAYS`, an invalid value refuses to start.
- `suspendedAt`, `deletionDueAt` and `lapseCause` on `GET /api/customer-account` (UC-75) and the System Admin's
  account views (UC-81), and `customerAccountSuspended` on scopes.
- The billing port gains `CancelSubscriptionAsync` and `GetSubscriptionStateAsync`: a provider replacing Paddle
  implements both (Operations & Infrastructure §0.3). Paddle reads a subscription with the API key's
  **Subscriptions** (write) permission, which it already has. A cancel the provider refuses for a subscription it
  says is already canceled (an earlier run's cancel whose write was lost) suspends the account as a successful
  cancel does, instead of failing every run.

### Changed

- Ending a free grant starts a grace period instead of leaving the account without a plan, and a grant restores a
  `PastDue` or `Suspended` account to `Active`, clearing its suspension and its deletion date.
- A suspended account's scopes answer `402`: `AccountSuspended` ("This account is suspended.") to the owner's
  changes and reads, and `AppUnavailable` ("This app isn't available right now.") to end users, Google users and
  applications. A suspended scope's holder may still read and delete it. Tokens already issued are not revoked, and
  the token check answers inactive for a suspended scope's application.
- A co-owner whose only owned scopes are billed to suspended accounts they don't hold can no longer sign in
  (AF-11e): their token would grant no scope.
- A suspended account is changed only by an *active* subscription event, which restores it; any other is recorded,
  not applied, so a late event for the subscription the pass canceled can't stop the customer from paying again.
  The pass's own cancellation coming back as an *ended* event is logged at Information, not at Warning.
- Deleting or erasing an account's holder clears its grace period, suspension and deletion date with its plan.
- Privacy notice: version 1.7.
- A free grant (`PUT /api/customer-accounts/{accountId}/complimentary`, UC-80) is refused with `409` "This account
  has a subscription. The customer cancels it first, at Billing." while the account has a subscription with the
  configured payment provider, whatever its status (AF-80g): a past-due one is still billed, the provider retrying
  the card, so a grant left the customer charged on a free plan. The provider's canceled event forgets the
  subscription, and the grant then goes through. A subscription with another provider (a retired one), or any while
  billing is off, doesn't refuse the grant: the account keeps its id and a Warning names it and its provider, for the
  operator to cancel it there (Operations & Infrastructure, *The customer-billing pass*).
- A *past due* subscription event no longer puts an account whose free grant is in force in grace: it is recorded,
  not applied, and logged at Warning naming the subscription, for the operator to cancel at the provider. A grant
  made while billing was off over a subscription still billing at the provider therefore holds once billing is back
  on, instead of ending in a suspension (FR-BI-17). An *active* event still replaces the grant with the paid plan.

### Fixed

- A free grant and its end (UC-80) take the customer account's row lock, as the provider's webhook and the billing
  pass do, and read the account again under it. A grant that waited behind a canceled event no longer writes the
  ended subscription back, one behind the deletion of a suspended account's scopes no longer writes back the period
  the deletion cleared, and an end that waited behind the pass ending the same grant answers `409` "This account has
  no free plan to end." instead of overwriting the pass's grace period.
- A holder's deletion or erasure writes the customer accounts it changes under their row locks, taken after the
  scopes' locks, and as they stand under them: their own account for a logical deletion or erasure request (UC-09,
  UC-42), and for a hard deletion or the anonymisation pass's completion (UC-10) every account its purge may leave
  empty too, in ascending id order. The webhook's or the pass's change made meanwhile (a forgotten checkout, an
  event's time) is no longer written back, and a scope or account the person came to own after the locks were taken
  fails the deletion, which can be retried, rather than being written unlocked. A scope's move (UC-82) takes the
  row locks of the account it leaves and of the target, in ascending id order, before its checks, so a target
  suspended meanwhile refuses the move with `402` "This account is suspended." instead of taking the scope.
- The live-subscription guard of a holder's deletion and erasure (UC-09, UC-10, UC-42 and the anonymisation pass) is
  asked under the account's row lock: a checkout completed while the deletion waited for the lock answers `409` "The
  customer account's subscription must be canceled first." and deletes nothing, instead of leaving a live
  subscription on an account without a plan.
- The anonymisation pass leaves out of its batches the persons whose customer account still holds a live
  subscription (FR-BI-18), rather than selecting and skipping them: the oldest of them took the first places of every
  batch, and as many as a batch would have stopped all anonymisation, past NFR-20's deadlines. They are counted in
  the run's summary ("… persons held by a live subscription"), the oldest named in a Warning, and anonymised at the
  first run after the subscription ends.

## [8.2.0] - 2026-12-07

### Upgrading from 8.1 to 8.2

- **Migration:** `AddPendingCheckout` adds `pending_checkout_id` and `pending_checkout_provider` to
  `customer_account`, both nullable. It runs at the deploy like every migration.
- Nothing to configure: the Paddle API key's **Transactions** (write) permission already covers reading and canceling
  a transaction.
- Checkouts started before this release are not remembered, so the guard applies from each account's first checkout
  after it.

### Changed

- A checkout can no longer be paid twice (UC-76, AF-76j). The account remembers the last checkout it started, and
  before a new one the API asks the provider where it stands: paid, the new checkout is refused with `409` "Your
  payment is being confirmed. Check Billing again in a few minutes." until the subscription's event arrives; still
  open, it is canceled at the provider, so an old checkout page can no longer be paid; and when the provider cannot
  say, the API answers `503` and creates nothing. Applying any subscription event forgets the checkout, and so does
  the end of a subscription on a price the settings don't know (AF-79h). The checkout is recorded by a conditional
  write of its own columns: if the account changed meanwhile (its subscription arrived, or another checkout started
  at the same time), the new checkout is canceled and the request answers `409` "Your account changed while the
  checkout was opening. Reload Billing and try again." (AF-76k).
- The billing port gains `GetCheckoutStateAsync` and `CancelCheckoutAsync`, and `CreateCheckoutAsync` returns the
  checkout's id with its address: a provider replacing Paddle implements them too (Operations & Infrastructure §0.3).

## [8.1.0] - 2026-12-06

### Upgrading from 8.0 to 8.1

- **Release with heimdall-ui 4.1.0, the API first:** heimdall-ui 4.0.0's generated models reject the new keys of
  `GET /api/customer-account`, of the System Admin's account list (`GET /api/customer-accounts`, UC-81) and of the
  deletion-impact reads (`subscriptionBlocks` on `GET /api/persons/me/deletion-impact` and
  `GET /api/persons/{id}/deletion-impact`) (see Changed). This is a breaking change for API clients only if their generated
  models reject unknown keys; a client that ignores them is unaffected.
- **Billing stays off by default:** leave `HEIMDALL_BILLING_PROVIDER` empty and nothing changes for customers;
  `GET /api/plans` lists the plans without prices, and checkout, plan change, portal and webhook are refused.
- **Migration:** `AddBillingSubscriptions` adds the billing columns to `customer_account`, `billing_provider`
  among them (the provider that gave an account's billing identifiers), and the `billing_event` table. It runs at
  the deploy like every migration.
- **To turn billing on (owner):** follow the Paddle setup in Operations & Infrastructure §0.3 (products and prices,
  payment link, a retry period of at least 14 days, an API key granted only Transactions, Subscriptions and
  Customer portal sessions (write) and Prices (read), webhook destination
  `https://<api host>/api/billing/paddle/webhook`). Then, on the Application Server, as `ygg` from `/opt/yggdrasil`
  (`KEY=-` asks for the secret typed hidden), for each environment:

  ```bash
  ygg vars set heimdall-api@homologation HEIMDALL_BILLING_PROVIDER=paddle
  ygg vars set heimdall-api@homologation HEIMDALL_PADDLE_ENVIRONMENT=sandbox
  ygg vars set heimdall-api@homologation HEIMDALL_PADDLE_API_KEY=-
  ygg vars set heimdall-api@homologation HEIMDALL_PADDLE_WEBHOOK_SECRET=-
  ygg vars set heimdall-api@homologation HEIMDALL_PADDLE_PRICE_IDS=starter:pri_...:pri_...,growth:pri_...:pri_...,scale:pri_...:pri_...
  ygg vars set heimdall-api@homologation HEIMDALL_PADDLE_CHECKOUT_URL=https://<ui host>/checkout
  ygg vars set heimdall-api@homologation HEIMDALL_BILLING_GRACE_DAYS=14
  ```

  Production takes `heimdall-api@production`, `HEIMDALL_PADDLE_ENVIRONMENT=production` and the live values. The
  variables take effect at the next deploy.
- **Privacy notice:** moves to version 1.6.

### Added

- Plans with prices (FR-BI-13): `GET /api/plans` lists each plan's limits and the billing provider's prices, cached.
- Paying through a provider (UC-76 to UC-79): `POST /api/customer-account/checkout` starts a checkout,
  `PUT /api/customer-account/plan` changes the subscription's plan (`202`; the account follows when the provider's
  event arrives), `POST /api/customer-account/portal` opens the provider's billing portal, and
  `POST /api/billing/{provider}/webhook` receives the provider's events: signed, idempotent and applied in order,
  moving the account between `NoPlan`, `Active` and `PastDue`.
- A provider-neutral billing port (FR-BI-19), with Paddle as its first provider in a project of its own,
  `ArturRios.Heimdall.Billing.Paddle`. Billing events are kept for 365 days. Each account stores the provider that
  gave its billing identifiers, so after a provider is replaced the old one's are ignored: its customers can check
  out again, and its subscriptions, canceled at the old provider, no longer block deletion.
- A checkout carries a proof of the account it is for (an HMAC under a key derived from the webhook secret), and an
  event is attributed to the account it names only with that proof, so nobody can open a checkout of their own that
  pays onto someone else's account. Rotating the webhook secret leaves checkouts opened before it and paid after it
  without an account; Operations §0.3 says what to do.
- The webhook route allows 300 requests a minute per address and answers `429` beyond.
- Variables: `HEIMDALL_BILLING_PROVIDER`, `HEIMDALL_BILLING_GRACE_DAYS`, `HEIMDALL_PADDLE_ENVIRONMENT`,
  `HEIMDALL_PADDLE_API_KEY`, `HEIMDALL_PADDLE_WEBHOOK_SECRET`, `HEIMDALL_PADDLE_PRICE_IDS` and
  `HEIMDALL_PADDLE_CHECKOUT_URL`.

### Changed

- `GET /api/customer-account` (UC-75) and the System Admin's account views (UC-81) gain `billingCycle`,
  `currentPeriodEndsAt`, `graceEndsAt` and `subscribed`.
- The `docker/*.env.example` files leave billing off, with Paddle's settings as commented placeholders.
- A `PastDue` account's owner cannot add users or scopes: `403` with `PaymentOverdue` (anonymous registration
  keeps the generic message).
- Deleting a person (UC-09, UC-10), an erasure request (UC-42) and the anonymisation pass are refused with `409`, or
  skipped, while the person's account has a live subscription; the deletion-impact reads gain `subscriptionBlocks`.
- Privacy notice: version 1.6.

### Fixed

- `scripts/error_responses.py` read a message constant only up to a `;` inside its text.

## [8.0.0] - 2026-12-04

### Upgrading from 7.x to 8.0

- **Release with heimdall-ui 4.0.0:** the customer screens and the invitation kind need both; an older heimdall-ui
  cannot send a Heimdall-wide invitation any more (see below).
- **Scopes:** scope names become unique without regard to case within each paying account and among unbilled scopes.
  The migration refuses to run while two scopes' names collide that way, and its error names each as written: rename
  one of each pair, then deploy again.
- **API clients:** a Heimdall-wide invitation (`POST /api/system/registration-invitations`) must say its
  `kind`, `systemAdmin` or `customer`, or it answers `400`; a scope's invitations take none.
- **Operators:** set `HEIMDALL_CUSTOMER_INVITATION_URL` to heimdall-ui's customer sign-up page (for example
  `https://heimdall.example.com/customer-sign-up`); `docker-compose.yml` passes it through. Without it a customer invitation's email carries the code
  alone. A public host in it turns sensitive diagnostics off unless `HEIMDALL_ALLOW_SENSITIVE_DIAGNOSTICS` is `true`.
- **Privacy notice:** moves to version 1.5 (customer accounts).

### Added

- Plans and customer accounts (FR-BI-01, FR-BI-02): three plans seeded by the migration — `starter` (1 scope, 1,000
  users), `growth` (5, 10,000) and `scale` (20, 50,000) — and an account per customer, `NoPlan` or `Active` on a
  plan, paid later or granted free until a date or with no end. A lapsed free plan, or an account whose holder is
  gone, reads as `noPlan`.
- Customer invitations and registration (UC-74): a System Admin invites an address as a `customer`, optionally with a
  free plan (`complimentaryPlan`, `complimentaryUntil`; an end date without an offset is taken as UTC), which marks its waiting-list entry invited;
  `POST /api/auth/customer-registration` `{ name, email, password, invitationCode }` creates a verified Scope Admin
  with no scope and their account, spends the code and removes the waiting-list entry, in one transaction.
- A customer's scopes and limits (FR-BI-04 to FR-BI-06): a customer creates scopes, billed to their account and owned
  by them alone, and updates and deletes the scopes their account pays for. A new user in a billed scope — created by
  an owner, confirmed, invited or signing up with Google — and a customer's new scope are refused with `403` while the
  account has no plan in force or is at its limit; existing users keep signing in, and unbilled scopes have no limit.
- Deleting a customer (FR-BI-07): deleting or erasing a person takes with them the billed scopes they alone own —
  logically on deletion or an erasure request, permanently on hard deletion or once the erasure completes — and
  leaves their account without a plan, then deletes it, or keeps it holderless while a scope another owner still
  has remains, frozen. Any other owner who isn't deleted keeps a billed scope, a restricted one or one awaiting
  erasure included. `GET /api/persons/me/deletion-impact` (also for a restricted session) and
  `GET /api/persons/{id}/deletion-impact` (System Admin) list what would be deleted, which of the person's own
  account's scopes would stay frozen and with whom, and the unbilled scopes that still refuse the deletion; with
  `permanent=true` a System Admin reads what a hard deletion takes, logically deleted billed scopes and deleted
  members included. The holder of the account paying for a scope cannot be removed from its owners (`409`).
- Customer accounts for the holder and System Admins (UC-75, UC-80, UC-81, UC-82): `GET /api/customer-account`
  shows a customer their plan, usage and status; System Admins list the accounts by status, oldest first
  (`GET /api/customer-accounts`), open one for a Scope Admin (`POST /api/customer-accounts`), grant or end a free
  plan (`PUT` and `DELETE /api/customer-accounts/{accountId}/complimentary`), and bill a frozen scope to the account
  of one of its owners (`PUT /api/scopes/{scopeId}/customer-account`). An account is frozen while its holder is
  gone, logically deleted or suspended for erasure: it takes no free plan (`409`), and only its scopes move. Every
  write is audited.
- A scope's view and listing carry `customerAccountId`, the account that pays for it, and `customerAccountFrozen`,
  true while that account is frozen.

### Changed

- Sign-in (AF-11e): a Scope Admin who holds a customer account may sign in, and recover their password, before they
  own any scope; their token carries `customerAccount: "true"`.
- Registration invitations carry a `kind` — `scopeUser`, `systemAdmin` or `customer` — and the list shows it with the
  free plan a customer invitation grants. `POST /api/auth/invitations/check` takes an optional `kind`; a code of
  another kind answers `valid: false`.
- Deleting a person (UC-09, UC-10) or an erasure request (UC-42) is no longer refused for billed scopes they alone
  own (FR-BI-07); an unbilled scope they alone own still refuses it.
- Waiting list: each entry shows `invitedAt`, and `invited=true|false` filters by whether a customer invitation was
  sent (UC-72).
- Waiting list: a confirmed address that joins again, at most once an hour, is emailed a new link to leave the list
  (the earlier links stop working), so a member who lost the first email can still leave. Before, it was sent
  nothing.
- Waiting list: `POST /api/waiting-list/confirm` and `/leave` no longer return the entry's `id` in `data`, which is
  now an empty object: the caller is anonymous and holds only the token. The audit entry still names the entry.

### Fixed

- Waiting list: an unconfirmed entry is kept seven days from its last confirmation email rather than from joining,
  so a link sent again late in the week works for the seven days the email states.
- Deployment: `docker-compose.yml` passes `HEIMDALL_WAITING_LIST_URL` to the container, and the `Environments/.env`
  template lists it. Deployed with the compose file, the waiting list's emails had no link and the list read as
  closed, whatever the env file said.

## [7.1.0] - 2026-12-03

### Upgrading

- **Operators:** set `HEIMDALL_WAITING_LIST_URL` to heimdall-ui's waiting-list page (for example
  `https://heimdall.example.com/waiting-list`). While it is blank the waiting list is closed: a join answers `503`
  and stores nothing. A public host in it turns sensitive diagnostics off unless
  `HEIMDALL_ALLOW_SENSITIVE_DIAGNOSTICS` is `true`.

### Added

- Waiting list (UC-70 to UC-73). `POST /api/waiting-list` `{ email }`, anonymous and rate-limited, answers every
  valid address the same `202` before anything is looked up; after the response it stores the address, once without
  regard to case, unconfirmed, and emails a link to confirm and a link to leave, at most once an hour while
  unconfirmed. `POST /api/waiting-list/confirm` and `/leave` `{ token }` confirm the entry (keeping its first time)
  or delete it; an unknown, replaced or spent token answers one `400`. System Admins list the confirmed entries,
  oldest first, or the unconfirmed ones with `confirmed=false` (`GET /api/waiting-list`), and remove one
  (`DELETE /api/waiting-list/{entryId}`). The token is stored only as a SHA-256 digest and never reaches a
  response. Entries are kept seven days unconfirmed and 365 days from confirmation; the hourly retention run
  removes them after. A new `waiting_list_entry` table, and the privacy notice moves to version 1.4.

## [7.0.0] - 2026-12-02

### Upgrading from 6.x to 7.0

- **Scopes:** the migration turns a scope whose self-registration was off while Google sign-in was on into
  `InviteOnly`, so a new Google sign-up to it needs an invitation code from this deploy on; its existing Google Users
  sign in as before. Check each scope's registration mode after deploying. Rolling the migration back turns such a
  scope into self-registration off with Google on, which under the old model lets anyone sign up with Google: turn its
  Google sign-in off first if that matters.
- **API clients:** `selfRegistrationEnabled` now means "open to self-registration", so it is `false` for an
  `InviteOnly` scope too. A codeless `POST /api/auth/register` to an `InviteOnly` scope answers `403`, and turning
  Google sign-in on in a `Closed` scope, or closing a scope whose Google sign-in is on, answers `409`.
  `PUT /api/scopes/{id}/self-registration` still works. Release fortuna-api and fortuna-ui with this one, so Fortuna's
  sign-up passes invitation codes, and heimdall-ui for the registration-mode and invitation screens.
- **Operators:** the bundled `Environments/.env` file no longer overrides a variable the process already has
  (`ArturRios.Configuration` 2.0.0): a value set in the container's environment now wins, so check it is the one you
  want. `HEIMDALL_REGISTRATION_INVITATION_URL` and `HEIMDALL_ADMIN_INVITATION_URL` are new and optional: without them
  an invitation's email carries the code alone, and a public host in either turns sensitive diagnostics off unless
  `HEIMDALL_ALLOW_SENSITIVE_DIAGNOSTICS` is `true`.

### Added

- Scope registration modes (UC-62): `PUT /api/scopes/{id}/registration-mode` sets how anonymous callers may register
  in a scope — `Closed`, `InviteOnly`, `OpenWithInvites` or `OpenWithoutInvites`, by name (a number naming a mode is
  accepted too) — for System Admins and the scope's owners. Every scope response carries `registrationMode` beside
  `selfRegistrationEnabled`. The migration maps each scope's former flag: open to `OpenWithoutInvites`, closed to
  `Closed`, and closed with Google sign-in on to `InviteOnly`, which keeps Google sign-in on but changes who may
  sign up with it (see Changed) (#315).
- Heimdall's own registration mode (UC-63): `GET` and `PUT /api/system/registration-mode`, System Admins only,
  `Closed` or `InviteOnly` and never an open mode (the validator and a check constraint both refuse one). It lives in
  a new one-row `system_settings` table and starts `InviteOnly` (#315).
- Registration invitations (UC-64 to UC-67). System Admins and a scope's owners invite up to 50 addresses at once to
  a scope whose mode accepts invitations (`POST /api/scopes/{id}/registration-invitations`), and System Admins invite
  System Admins to Heimdall (`POST /api/system/registration-invitations`). Each address is emailed its own
  single-use code, 16 Crockford base32 characters shown as `XXXX-XXXX-XXXX-XXXX`, bound to that address, valid for
  1 hour to 30 days (7 by default) and stored only as a SHA-256 digest: never in a response, the audit trail or a
  Production log. The answer is a result per address: `Sent`, `AlreadyRegistered`, `CoolingDown` (one invitation
  per address per `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`) or `Invalid`. A new invitation revokes the address's
  open one; five wrong-address attempts exhaust a code. The same actors list a target's invitations by status
  (`GET`) and revoke one (`DELETE .../registration-invitations/{invitationId}`), and anyone may check a code with
  `POST /api/auth/invitations/check`, rate-limited, which answers `valid` and the expiry and never the address. The
  email links to the new optional `HEIMDALL_REGISTRATION_INVITATION_URL` (scopes) and `HEIMDALL_ADMIN_INVITATION_URL`
  (Heimdall), or to a scope's own `registrationInvitationUrl`, set with `PUT /api/scopes/{id}/email-links`; without
  a link it carries the code alone. Both send routes share the account-creation rate limit, 30 requests a minute
  per acting person and 30 per address, which counts requests rather than addresses (#315).
- Register by invitation (UC-68): `POST /api/auth/register` takes an optional `invitationCode`. With one, in a scope
  whose mode accepts invitations, the User is created at once with its address verified and the code spent, in one
  transaction, answering `201 Created` with `personId`. Every failure of the code answers the same `400` (#315).
- System Admin sign-up by invitation (UC-69): `POST /api/auth/admin-registration` `{ name, email, password,
  invitationCode }`, anonymous and rate-limited, creates a verified System Admin with a Heimdall code while
  Heimdall's mode is `InviteOnly`, and answers `403` while it is `Closed` (#315).
- Google sign-up by registration mode (FR-RI-23): `POST /api/auth/google` takes an optional `invitationCode`. A first
  sign-in to an `InviteOnly` scope needs the code mailed to the Google account's address (`403` without one), an
  `OpenWithInvites` scope takes one, and an `OpenWithoutInvites` scope refuses one (`400`). A code that creates the
  Google User is spent with it; an existing Google User signs in as before (#315).
- Registration-mode lookup: `GET /api/auth/registration-mode?scopeId=`, anonymous and rate-limited, answers a
  scope's mode so a sign-up page knows whether to ask for a code; a missing or deleted scope reads `Closed`, and no
  `scopeId` reads Heimdall's mode (#315).
- `GET /api/about`, public: the release version the instance runs, `{ "version": "6.0.0" }` (#315).
- Ended registration invitations — used, revoked, expired or exhausted — are purged 30 days after they end by the
  scheduled single-use-token purge, an unused one counting from the earlier of its revocation and its expiry. An
  erased person is cleared as the sender of the invitations they sent, and an erased person's or Google User's
  used invitation, which holds their address, is deleted with the erasure (#315).

### Changed

- **Behavior change:** a scope whose self-registration was off while Google sign-in was on is migrated to
  `InviteOnly`, so from this deploy a new Google sign-up to it needs an invitation code mailed to that Google
  account's address (`403` without one); its existing Google Users keep signing in as before. Check each scope's
  registration mode after deploying: Fortuna's new Google sign-ups need a code until fortuna-api and fortuna-ui pass
  one. Rolling the migration back turns such a scope into self-registration off with Google on, which under the old
  model lets anyone sign up with Google: turn its Google sign-in off first if that matters (#315).
- **Behavior change:** `selfRegistrationEnabled`, in every scope response, now means "open to self-registration":
  `true` for `OpenWithInvites` and `OpenWithoutInvites`, `false` for `Closed` and `InviteOnly`. A codeless
  `POST /api/auth/register` to an `InviteOnly` scope answers `403` "This scope accepts registrations by invitation
  only." (#315).
- `PUT /api/scopes/{id}/self-registration` is kept for older clients and now sets the registration mode: `true` sets
  `OpenWithoutInvites` and `false` sets `Closed`, under UC-62's rules (#315).
- **Behavior change:** Google sign-in cannot be on in a `Closed` scope, held by a check constraint. Turning it on in
  a `Closed` scope answers `409 Conflict` "Open the scope's registration before enabling Google sign-in.", and
  closing a scope whose Google sign-in is on answers `409` "Turn off Google sign-in before closing registration.";
  neither switches the other setting (#315).
- The Privacy Notice is at version 1.3: it describes invitations to register — the invited address, who sent it,
  and its 30-day retention — and identities created from now on record 1.3 (#315).
- The release version is now kept in the source, as `<Version>` in `Directory.Build.shared.props`, which
  `GET /api/about` reports. A release bumps it with the CHANGELOG heading (CONTRIBUTING.md), and `ApiVersionTests`
  fails when the two differ (#315).
- The command handlers now forward the `CancellationToken` they receive to validation, EF Core and the services
  they call (145 calls in 49 handlers), and rule CA2016 now holds the Command project to that as it does the rest of
  the solution. Neither the controllers nor the retention services dispatch a command with a token, so commands
  still run to completion or roll back as one unit (#219).
- The naming rules in `.editorconfig` now fail the build (IDE1006) instead of showing only as IDE suggestions:
  `s_camelCase` for non-public static fields, `_camelCase` for private and internal instance fields, PascalCase for
  constant fields, and a new rule for camelCase local constants. The existing code already follows them.
- Every dependency is on its latest stable release again: `ArturRios.Data.PostgreSql` 3.0.2 → 4.0.0 (built on the
  `ArturRios.Data.Relational.Core` 5.0.1 the API already used), EF Core, ASP.NET Core Data Protection and
  `Microsoft.Extensions.*` 10.0.13 → 10.0.15 (and the `dotnet-ef` tool 10.0.15), `Google.Apis.Auth` 1.77.0 → 1.78.0,
  OpenTelemetry 1.19 → 1.20 (`Extensions.Hosting` 1.20.1, both instrumentations 1.20.2, the Prometheus exporter
  1.20.1-beta.1) and `Microsoft.NET.Test.Sdk` 18.11.0 → 18.12.0. OpenTelemetry stays below 1.21, which requires the
  .NET 11 `System.Diagnostics.DiagnosticSource` 11.0.0. The HTTP API and the OpenAPI document are unchanged.
- The `ArturRios.*` packages are on their newest releases: `ArturRios.Util.WebApi` 5.2.0 → 6.0.0, `ArturRios.Util.Test`
  5.0.1 → 6.0.0 (test-only), `ArturRios.Data.PostgreSql` 4.0.0 → 4.0.1, `ArturRios.Data.Relational.Core` 5.0.1 →
  5.0.2, `ArturRios.Jwt` 1.4.1 → 1.4.2, `ArturRios.Mediator` 2.0.1 → 2.0.2, `ArturRios.Messaging` 1.5.0 → 1.5.1 and
  `ArturRios.Util` 2.2.0 → 2.2.1. With `ArturRios.Util.WebApi` on `Microsoft.OpenApi` 3, `Swashbuckle.AspNetCore` moves
  from 10.3.1 to 11.0.1 (on `Microsoft.OpenApi` 3.11.0) for the Web API and `tools/ArturRios.Heimdall.OpenApiGen`; the
  document is still OpenAPI 3.0.4 and the Swashbuckle move changes nothing in it.
- **Behavior change:** `ArturRios.Util.WebApi` 6.0.0 brings `ArturRios.Configuration` 2.0.0 (it was 1.2.0), so the
  `Environments/.env.<environment>` (or `.env.local`) file the API loads at startup no longer overrides an environment
  variable the process already has: a value injected by the container, Compose or the shell now wins over the file's,
  and a key repeated in the file keeps its first value. A deployment that set a variable in its environment and relied
  on the bundled file to replace it now gets the environment's value.
- `ArturRios.Output` comes in at 3.3.1 (it was 3.2.0) through the packages above, and its `PaginatedOutput` carries
  `nextPageToken` and `hasNextPage`: every paginated response now also returns `"nextPageToken": null` and
  `"hasNextPage": false`, and `docs/openapi/heimdall.json` lists both on each of the 11 `*PaginatedOutput` schemas.
  The change is additive; no existing field changes.
- A collection built some other way where a collection expression would do now fails the build (IDE0028 and
  IDE0300 to IDE0306): `[]` and `[.. source]` in place of `new List<T>()`, `new[] { ... }`, `Enumerable.Empty<T>()`,
  `.ToList()` chains and the like. The generated EF Core migrations are marked `generated_code` and left as written.
- The OpenAPI document is now OpenAPI 3.1 (`"openapi": "3.1.2"`, it was 3.0.4), both `docs/openapi/heimdall.json`
  and the one the API serves at `/swagger/v1/swagger.json` where Swagger is on. Nullable fields use 3.1's null
  type instead of the `nullable` keyword, which 3.1 dropped: `type: ["null", "string"]` and the like for the 379
  nullable scalars and arrays, and `anyOf: [{ $ref }, { type: "null" }]` for the 60 nullable references, so a
  client generator that reads 3.1 (swagger_parser 2) accepts a `"data": null`. Everything else in the document
  is unchanged, and nothing changes on the wire.

### Fixed

- Email addresses and search terms are lowercased with the invariant culture, matching the database's `lower()`,
  so a sign-in, a lookup or a filter no longer depends on the server's culture (under a Turkish culture, `I`
  lowercased to a dotless `ı` and the address stopped matching). The email-verification and password-reset
  lifetimes are parsed with the invariant culture too, so `1.5` is never read as `15`. The container runs with the
  invariant culture, so deployed instances were not affected.
- The OpenAPI document (`docs/openapi/heimdall.json`) now matches what the API answers, so a client generated from
  it accepts every answer the server gives. Nothing changes on the wire: statuses, bodies and JSON stay as they were.
  - Success statuses: the creates answer `201 Created` and `POST /api/auth/register` answers `202 Accepted`, but the
    document declared `200` for all of them. It now declares the status each operation's handler answers, read from
    the same message-to-status maps the server uses (8 operations).
  - Request bodies: the 30 operations that refuse a request without a body (400) now mark it `required`.
    `POST .../applications/{id}/credentials` keeps an optional body, as the API accepts an empty one.
  - Nullable fields: the `data` of all 59 `*DataOutput` envelopes (null whenever a response carries no payload)
    and `DataExportCommandOutput.erasure` are now marked nullable. A `$ref` cannot be marked nullable by itself, so
    these are written as `anyOf: [{ $ref }, { type: "null" }]` (OpenAPI 3.1, under Changed).
- The OpenAPI document now also lists the responses that do not come from a handler, and no longer offers a media
  type the API never sends. Nothing changes on the wire, and a client generated from the document decodes its
  success responses exactly as before.
  - `GET /api/healthcheck/ready` documents its `503 Service Unavailable`: the same `StringDataOutput` envelope as
    its 200, with `"data": "Unhealthy"`. `GET /api/healthcheck` (liveness) answers only 200, as documented.
  - Every rate-limited operation (`[EnableRateLimiting]`, including `GET /.well-known/jwks.json`) documents the
    rate limiter's `429 Too Many Requests`: an `application/json` `ObjectDataOutput` envelope with a null `data`
    and a `Retry-After` header in seconds.
  - Responses no longer list `text/plain` beside `application/json` and `text/json`. Only a bare string is written
    as `text/plain`, and no action returns one: an envelope asked for as `text/plain` is answered as
    `application/json`.
- The OpenAPI document now lists every error response an operation can answer, each with the body the server
  writes for it. The 401 and 403 it already listed had no body at all. Nothing changes on the wire, and a client
  generated from the document decodes its success responses exactly as before.
  - Handler errors: the statuses the handler can fail with, looked up in the status map its action passes, as the
    server does. That is 400 (41 operations), 401 (13), 403 (47), 404 (51), 409 (33), 422 (1), 429 (5, the email
    budgets of `POST /api/persons/{id}/verification-email` and `.../password-reset` among them) and 503 (23, a
    transient database failure). The body is the operation's own envelope with `"data": null`.
    `scripts/error_responses.py` reads them from the source into `Documentation/error-responses.json`, which the
    Web API embeds, and `scripts/openapi.py` regenerates it with the document.
  - A malformed body or query value: 400 from `MalformedRequestFilter` (49 operations).
  - Authentication and authorization: the 401 on every authenticated operation (65), the role filter's 403 (50)
    and, newly listed, the 403 the subject-rights guard answers on every authenticated operation that is not a
    data-subject right (61). Their body is `ProcessOutput`, which has no `data`, so it is documented as a new
    `ProcessOutput` schema. Where the handler answers the same status, the body is documented as the operation's
    envelope, which both bodies match.
  - `500 Internal Server Error` on every operation (78), as `application/json` `StringDataOutput`: the exception
    middleware writes an empty `data`.
  - The `503` of a saturated password-hash gate, with `Retry-After`, on the 15 operations whose handler derives a
    password hash.
- The OpenAPI document now lists the requests the web server, Kestrel, refuses on the API's behalf. Nothing changes
  on the wire.
  - A request body Kestrel refuses while an action reads it: `413 Payload Too Large` over the maximum request body
    size (30,000,000 bytes by default), `408 Request Timeout` below the minimum data rate, and `400 Bad Request` for
    a body cut short or badly chunked. That is every operation that takes a body (31). The exception middleware
    answers with `application/json` `StringDataOutput`, an empty `data` and the reason as the error. Where a 400
    also comes from model binding or the handler, it is documented as `ObjectDataOutput`, which holds all three
    bodies.
  - A request line or headers Kestrel refuses before the API sees the request: `400`, `408` (headers too slow),
    `414 URI Too Long`, `431 Request Header Fields Too Large` and `505 HTTP Version Not Supported`, on every
    operation (78). Kestrel answers these itself with an empty body, so they are documented without content.
  - `EndpointDisabledException`, which the exception middleware would answer with its own status, is not
    documented: only `[EndpointToggle]` throws it, and no action carries one. A test now holds that.
- The OpenAPI document now covers the last answers a client can receive, from every layer between it and the API.
  Nothing changes on the wire.
  - `415 Unsupported Media Type`, with no body, on every operation that takes a body (31). MVC's own
    `UnsupportedContentTypeFilter` answers it when the body's `Content-Type` is missing or not JSON, ahead of the
    `400` the document listed for that case.
  - Traefik, the proxy in front of the API in production: its `429 Too Many Requests` on the 19 operations its
    credential router limits (`POST` under `/api/auth/`, 10 a minute per source), with `Retry-After` and
    `X-Retry-In`; and its `502 Bad Gateway`, `504 Gateway Timeout` and `500` on every operation (78), as
    `text/plain` status text beside the API's JSON.
  - The `500` also says that Kestrel answers it with no body when a failure escapes the exception middleware.
  - `info.description` no longer says every endpoint answers an envelope. It explains how the error responses
    are listed, that handler statuses are an upper bound, and which answers no operation can list: the router's
    `404` and `405`, Traefik's own refusals, its `404` while no instance is routed and its HTTPS redirect,
    Cloudflare's error pages, closed or reset connections, and the developer exception page.

### Security

- `HEIMDALL_REGISTRATION_INVITATION_URL` and `HEIMDALL_ADMIN_INVITATION_URL` now count as public hosts for NFR-28,
  as the verification and reset links do: an instance whose invitation links name a public host runs with EF Core's
  sensitive logging and the developer exception page off unless `HEIMDALL_ALLOW_SENSITIVE_DIAGNOSTICS` is `true`
  (#315).

## [6.0.0] - 2026-11-10

### Upgrading from 5.x to 6.0

- **API clients:** `GET /api/healthcheck/detailed` and its root alias `/healthcheck/detailed` are gone. With a token
  they answer 404; without one, 401, like any other address the API does not have. Its only caller was the Health
  screen in heimdall-ui, so upgrade that with this release. `/api/healthcheck`, `/api/healthcheck/ready` and their root
  aliases are unchanged.
- **Operators:** give `HEIMDALL_METRICS_PORT` a port of its own, as the documentation always has: set to the API's
  port, it now closes the API. Nothing changes for Prometheus, or for a deployment on the default.

### Added

- `GET /internal/health` on the metrics port (9464, `HEIMDALL_METRICS_PORT`), for yggdrasil's status API: the status of
  the database and of Hermes, an aggregate of `Healthy`, `Degraded` or `Unhealthy`, and a reason word for a failure,
  as bare JSON. 200 unless the database is failing, then 503. It takes no credential and is not served on port 8080, or
  at all with `HEIMDALL_METRICS_PORT=0`. A report is reused for 5 seconds and each check is bounded to 3.

### Removed

- `GET /api/healthcheck/detailed`, the System Admin-only report, and its `/healthcheck/detailed` alias. The report is
  now the internal route above. Its entry in the OpenAPI document, the `api-client` samples and FR-HC-02 and 04 to 07
  changed with it.

### Security

- The metrics port serves only the scrape path and `GET /internal/health`, and answers 404 to anything else ahead of
  every other middleware. Until now every other request on it ran the whole API, without Traefik's limits, for any
  container on the telemetry network.

## [5.0.0] - 2026-11-09

### Fixed

- Behind Cloudflare the API's own rate limit and its request log counted a Cloudflare edge address, which unrelated
  visitors share. With the new optional `HEIMDALL_CLOUDFLARE_PROXIED=true` they use the visitor's address, and an entry
  a client forges in `X-Forwarded-For` changes nothing. Set it on a deployment behind Cloudflare whose reverse proxy
  keeps that header from Cloudflare's address ranges only. The request log then holds visitors' own addresses, for the
  same 12 months. Without it nothing changes, and a client that reaches the machine directly is still counted as itself.

### Changed

- All of Heimdall's email now goes through Hermes, the internal email service, with the same subjects, bodies and
  failure handling. `HERMES_BASE_URL` and `HERMES_API_KEY` replace the `MAILGUN_*` variables, which Heimdall no longer
  reads. Without them it logs instead of sending outside Production, and refuses to start in Production. Set them, and
  configure Heimdall's client in Hermes with its current sender, before this release reaches an environment.
- `scripts/security_signals.py` sends its alerts through Hermes instead of straight to Mailgun, so Heimdall holds no
  Mailgun credentials anywhere. **Operators:** add a `heimdall-signals` client to each environment's Hermes, with the
  sender `heimdall-signals@<mail domain>`, a fixed recipient list holding only the alert address, and limits of 5 a
  minute and 200 a day. Give the job `HERMES_BASE_URL` and that client's key as `HEIMDALL_SIGNAL_HERMES_API_KEY`, and
  run it in a container on the edge network, because Hermes has no published port. `HEIMDALL_SIGNAL_ALERT_FROM` and the
  job's `MAILGUN_*` variables are no longer read. Exit codes and the watermark are unchanged. A report too long for one
  message keeps every count, lists the newest signals that fit and says how to print the rest.
- Creating a person or changing an address now refuses, with the existing "Email is not valid." message, any address
  Hermes cannot deliver to: quoted local parts, display names, misplaced dots, domains with no dot and address literals.
  Login and password recovery are unchanged, so an existing account is not refused there.

### Fixed

- The `HEIMDALL_RETENTION_*` periods and `HEIMDALL_MONITORING_WINDOW_MINUTES` are read the same way on every host. A
  dot is the only decimal separator, where a host with a comma-decimal culture such as pt-BR used to read `1.5` as
  `15`. A value containing a comma, such as `1,000`, is now refused and the default applies.

## [4.3.0] - 2026-11-03

### Added

- `yggdrasil.yml` has a `sync` section: on a push to `main` whose checks pass, the pipeline copies `docs/requirements`,
  `docs/openapi/heimdall.json` and the coverage report the `test` check archives into heimdall-docs and pushes the
  commit to its `main`, replacing the copies made by hand until now. The copies start with the first release after
  yggdrasil's sync is in place.

### Changed

- The documentation site moved to heimdall-docs, at <https://docs.artur-rios.tech/heimdall-docs/>. The old address,
  `docs.artur-rios.tech/heimdall-api`, will redirect to it. The README, `CONTRIBUTING.md`, `api-client/README.md` and
  the requirements documents link to the new pages. This repository no longer holds the site's source
  (`docs/hugo.toml`, `content`, `layouts`, `assets`, `i18n`, `archetypes`, `prompts`, the npm files) or its image
  (`docs.Dockerfile`). `yggdrasil.yml` no longer describes the site, whose `heimdall-api-docs` entry is removed from
  yggdrasil's catalog (yggdrasil#135), and drops `deploy.inputs: [test]`, so an API deploy no longer runs `test` again
  to collect the coverage report. `docs/requirements`, `docs/openapi/heimdall.json` (still generated and checked by
  the `check` check) and the coverage report the `test` check archives stay here, and heimdall-docs shows them as
  copies.

## [4.2.0] - 2026-10-29

### Added

- `HEIMDALL_INSECURE_TEST_PASSWORD_HASHING=true` derives every password and code with the cheapest Argon2id cost
  (one lane, one pass, 8 KB) instead of 600 MB and 16 lanes, for the test suite, which sets it in
  `tests/default.runsettings`. At the production cost the suite's test process grew past the CI agent's memory
  limit and was killed, and Command.Tests took two and a half minutes; it now takes seconds. Unset, or any value
  but `true`, keeps the production cost. Startup refuses it in Production and Staging, since it makes every hash
  trivial to brute-force and no hash stored under it verifies once it is removed.
- A scope now holds at most `HEIMDALL_REGISTRATION_MAX_PENDING_PER_SCOPE` (default 1000) live pending
  self-registrations, whatever their addresses (FR-SR-15, AF-47m). `POST /auth/register` had only the per-IP limit
  against a caller with many source addresses, and each request stored a row and mailed a link, so the table grew
  without bound. At the cap the request is answered exactly as one that was stored, stores and mails nothing, and
  is logged at Warning with the marker `REGISTRATION_CAP_REACHED` and the scope's public id, never the address.
  The existing bound of three live registrations per address (FR-SR-13) is unchanged. The variable is in the
  `docker/*.env.example` templates, the README and `operations.md` (#206).
- A scheduled pass that fails now logs at Error with the marker `SCHEDULED_PASS_FAILED` and the pass name, where
  it was logged at Information and no alert on Warning or above could fire; a pass that throws carries the marker
  too. Each pass also publishes `heimdall_scheduled_pass_rows_processed_total` and
  `heimdall_scheduled_pass_last_success_timestamp` (unix seconds, set only by a run that completed without
  failure), labelled by `pass`, so an operator can alert on "no successful run in N hours". Both are described in
  `operations.md` (#214).
- `GET /api/healthcheck/ready`, anonymous, answers `200` while the database responds and `503` when it does not,
  with only the bare status (`Healthy` or `Unhealthy`) in the body, so an orchestrator that runs more than one
  instance can tell one that has lost its database from one that is up. The answer is cached for 5 seconds, so the
  probe costs the database one read per window however often it is called, and its `503` costs one Warning per
  window rather than one per request. `/healthcheck` stays the liveness probe and reads no database, and it stays
  the one the Compose container health check calls: each environment runs a single instance, so a readiness probe
  would take that instance out of Traefik's routing during a database outage and the public host would answer
  Traefik 404s instead of the API's JSON `503`. `operations.md` explains which to use for what and when to switch
  (#215).
- Every `5xx` a handler returns is now logged at Error with the route template, the status code and the trace
  id, and nothing of the query string, body or caller; a `503`, which is always a deliberate answer here, is
  logged at Warning. An unhandled exception was already logged, so it is not logged twice (#227).

### Fixed

- Login, password recovery, registration and Google sign-in no longer read the whole `person` table to find an
  address. They compare `LOWER(email)` without `is_deleted`, which neither the index on the raw column nor the
  partial unique indexes could serve, so each lookup was a sequential scan before the password hash. A migration
  builds `ix_person_lower_email` on `LOWER(email)` with `CREATE INDEX CONCURRENTLY`, so writes are not blocked,
  and drops the unused `ix_person_email`. On 150,000 rows a lookup went from a sequential scan of about 29 ms to an
  index scan of well under 1 ms (#207).
- The token purge, the identity anonymisation and the audit pseudonymisation now drain a backlog: each repeats its
  batch while the batch comes back full, up to `HEIMDALL_RETENTION_MAX_BATCHES_PER_TICK` batches (default 20) per
  table in one run, where one batch a run capped a table at 12,000 rows a day and a busy audit trail could fall
  behind for good. Each run's log line now ends with the rows still due after it, so a backlog that is not draining
  is visible. A run that fails part-way still counts the rows its earlier batches processed, and the
  anonymisation's erasure ledger still names every identity the run anonymised, from every batch, even when a write
  throws; if only counting what is still due fails afterwards, the run stays a success and its line says an unknown
  number is still due. The retry of blocked erasure requests takes its batches the same way, each after the last
  request of the one before, so requests still blocked can no longer keep newer ones from being retried. The
  variable is in the `docker/*.env.example` templates and `operations.md` (#206).
- The audit pseudonymisation pass no longer reads the whole attribution window on every run. It evaluated up to
  four correlated subqueries for every attributed entry, so a run with nothing due still examined every entry of
  the last eighteen months, on every instance. It now asks each ground separately, projecting ids: entries past
  the period through two new partial indexes on `audit_log(created_at)` (over the entries that still have an
  actor, and over those that still have a target), and entries naming an anonymised or hard-deleted identity
  from those identities. What it clears is unchanged. On a 305,000-entry trail with nothing due the selection
  went from 430 ms to about 80 ms, most of it the re-check of old entries whose target is not a person, which
  keep their target for good. The `AddAuditRetentionIndexes` migration builds the indexes with
  `CREATE INDEX CONCURRENTLY`, so audit writes are not blocked while it runs (#206).
- One blocked erasure request that cannot be retried no longer stops every anonymisation. The retry now runs
  best-effort: its failure is logged and reported with the run's errors, and the identities that are due are still
  anonymised. The retry reads blocked requests `PurgeBatchSize` at a time, oldest first, where it loaded them all
  (#210).
- A login the saturated password-hash gate sheds with `503` (and any other command that throws instead of
  answering) now leaves a failed audit entry, and the exception still propagates: the gate's refusal records
  `AuthenticationTemporarilyUnavailable`, anything else a fixed reason, never the exception's text. The
  `CREDENTIAL_VERIFICATION_SHEDDING` signal counts that reason, so it can now fire; before, nothing wrote it
  (#201).
- A first-time Google sign-up whose ID token carries no email claim, as when it was issued without the `email`
  scope, is now answered with AF-25a's `401 Unauthorized` — "Google authentication failed." — and creates nothing,
  where it used to fail with a 500 (#208). Use case 25's AF-25a now names the case.
- `PUT /api/persons/{id}` refuses an email longer than 256 characters with the length message creation uses, where
  it used to reach the database and fail on the index's row-size limit with a generic error (#223).
- The master System Admin the API seeds on an empty database now has its legal basis recorded (NFR-23): contract
  performance, the current privacy notice version and the time. A new migration records the same on System Admin
  rows still at Unrecorded (`legal_basis = 0`). The migration cannot tell the seeded master from another System
  Admin that predates NFR-23, so it records all of them; a row created since then is never at 0 (#213).
- `docs/content/en/docs/operations.md` described the rolling log files as `<yyyy/MM>/log-<date>.json`, a folder per
  month. They are `<HEIMDALL_LOG_DIRECTORY>/log-<yyyyMMdd>.json`, one per day, flat in the directory, as the
  retention section of the same page already said (#216).
- Confirming two-factor setup (`POST /api/auth/2fa/confirm`) checks the email code before the authenticator code,
  so a wrong email code no longer spends a right app code's 30-second step and the caller can retry with the same
  one (#225). Use case 37 now says so.
- A change of an email address that differs only in case (`PUT /api/persons/{id}`) keeps `EmailVerified = true`: it
  is the same mailbox, as sign-in, recovery and uniqueness already treat it. It is still a change for everything
  else — it asks for the password, revokes the person's tokens and notifies the previous address (#225). Use case
  8 now says so.
- The personal data export (`POST /api/auth/data-export`) now includes the audit entries where the caller is the
  target as well as those they made, such as an administrator's update of their account (#225). Each entry gains an
  `involvement` of `Actor` or `Target`; a `Target` entry does not name who acted.
- A single-use link or code is now spent only together with the write it unlocks. Resetting a password, verifying
  an address, confirming a pending registration and confirming two-factor setup each spent the token, code or
  registration first and wrote afterwards, so a database failure in between cost the caller their link and
  answered with an error; for a pending registration, a refusal after the claim (the scope closed, the address
  taken) lost the registration for good. Each now spends and writes in one transaction, and a failure leaves the
  link, code or registration usable. Retiring a person's other links, or an address's other pending
  registrations, still runs after the write, and a failure there is logged at Warning instead of turning a reset
  or verification that happened into an error. A reset or verification refused because the person changed
  meanwhile still spends the link (FR-PR-08). Use cases 13, 14 and 37 say so (#209).
- Hard-deleting a person (`DELETE /api/persons/{id}/hard`) or a scope (`DELETE /api/scopes/{id}/hard`) is now all
  or nothing. Each step — the tombstones, the applications, tokens, Google Users and Users, then the person or
  scope — committed on its own, so a failure at the last step left the dependents gone while the person or scope
  survived, with a tombstone for an identity that still existed. The steps now run in one transaction, and a
  failure removes nothing; the audit entry recording the failed attempt is still written. Use cases 5 and 10 and
  the Data Retention Schedule say so (#212).
- Deleting a scope (`DELETE /api/scopes/{id}`) is now all or nothing, and repeating it finishes a cascade an
  earlier attempt left unfinished. The scope was flagged deleted first and its Users, Google Users and
  applications in separate saves after, so a failure part-way left a deleted scope with live members, and a retry,
  finding the scope deleted, skipped the cascade and answered `200`: those members could not sign in, but still
  showed in lists and counts, held their addresses, and never started the anonymisation window. The flag and the
  cascade now run in one transaction, and an already-deleted scope has the cascade run again for any member not
  yet deleted (AF-04b). The cascade is one `UPDATE … WHERE NOT is_deleted` per kind of member instead of loading
  every member, password hash included; a hard delete of a scope reads only its members' ids and removes them
  2,000 to a statement, inside its one transaction: the 5,000 Users of a scope are deleted in one statement, and
  hard-deleted in three. Use cases 4 and 5 say so (#204).
- A scope owner whose processing is restricted, or who has requested erasure, no longer counts as the co-owner
  that lets another owner go (NFR-12). Neither can administer the scope, so removing an owner
  (`DELETE /api/scopes/{scopeId}/owners/{personId}`), deleting or hard-deleting a person, or suspending them for
  erasure could leave a scope whose only remaining owners could not act on it. These are now refused with `409`
  "This change would leave a scope without an owner." (AF-22b, AF-09e, AF-10b), and an erasure request waits as
  blocked (AF-42d), as when the co-owner is deleted. The rule is in one shared guard, and NFR-12 and the use cases
  name it (#211).
- Two requests that each take out one of a scope's last two owners at the same moment can no longer both succeed
  and leave the scope with no owner (NFR-12). Removing an owner, deleting or hard-deleting a person, an erasure
  request and the anonymisation pass's retry of a blocked one now make the last-owner check and their write in one
  transaction that first locks the rows of the scopes concerned (`SELECT … ORDER BY id FOR NO KEY UPDATE`, in id
  order, which does not hold up inserts of owners, members or applications into the scope), and deleting or
  hard-deleting a scope locks its row too, so a second such request waits for the first and is then refused with
  `409` (AF-22b, AF-09e, AF-10b) or blocked (AF-42d). The runtime login needs no new grant (#202).
- The system now always keeps an active System Admin (NFR-32): one not deleted, not restricted and not waiting on
  an erasure. Deleting or hard-deleting the last one (`DELETE /api/persons/{id}`, `DELETE /api/persons/{id}/hard`)
  is refused with `409` "This change would leave the system without an active System Admin. Add another System
  Admin first." (AF-09f, AF-10d), where two administrators deleting each other at once both succeeded. The last
  one's erasure request (`POST /api/auth/erasure-request`) is recorded with its deadline but blocked, as a last
  scope owner's is (AF-42e), and the anonymisation pass releases it once another active System Admin exists. Each
  deletion and erasure holds one transaction-scoped advisory lock on the System Admin set, taken after the scope
  row locks, and decides on the person's role and ownerships as read under the locks. A restriction on processing
  is never refused, and `PUT /api/persons/{id}` never demotes a System Admin (#203).
- Editing a person (`PUT /api/persons/{id}`), promoting a User to scope owner
  (`POST /api/scopes/{scopeId}/users/{personId}/promote`), updating a scope (`PUT /api/scopes/{id}`) and deleting a
  scope (`DELETE /api/scopes/{id}`) now write only the columns they change, where each saved the whole row it had
  read. An edit or a promotion wrote the name back as read, over a rename made in between, and an edit still
  renamed a person an erasure request had suspended in between; that edit is now answered `404`, as for any deleted
  person. A scope update or deletion wrote Google sign-in, self-registration and the email links back as read,
  undoing a change their own endpoints made in between, and a scope update revived a scope deleted in between; that
  update is now answered `404`. A person's restriction, erasure, deletion and lockout columns were already written
  only by their own handlers (#237); tests now interleave a restriction and an erasure request with every writer
  that reads a person before writing it — password reset and email verification, deletion and adding an owner among
  them — and show that both survive. Setting Google sign-in, self-registration or the email links
  (`PUT /api/scopes/{id}/google-signin`, `…/self-registration`, `…/email-links`) likewise writes only that setting,
  so none undoes another's or the scope update's, and a scope deleted in between is answered `404` rather than
  revived. A name taken by another scope in between is answered with AF-03b's own `409` message. A Google User's
  deletion, erasure-request, restriction and anonymisation columns are now written only by targeted writes, as a
  person's are: deleting, restricting, lifting a restriction on or requesting erasure for a Google User, Google
  sign-in's refresh of `EmailVerified`, and the anonymisation and re-erasure passes each write only their own
  columns, under the state they read. A sign-in whose account was deleted in between is refused `401`, and the
  anonymisation pass leaves a Google User restricted since it was selected as it stands. A name-only
  `PUT /api/persons/{id}` is answered `409` when the person's role changed in between (#205).
- Aborting a read request now stops its query. The controllers handed the mediator no cancellation token, and the
  query handlers passed it on to neither validation nor EF Core (25 called `ValidateAsync` without it), so an
  abandoned `GET /api/audit-log` with a wide filter ran to completion on the server. Every query endpoint now
  passes `HttpContext.RequestAborted`, and the Query project's validators, lookups and pagination forward it;
  commands stay uncancellable by design, so a write that has begun still finishes or rolls back as one unit. A
  cancelled request is dropped quietly by the exception middleware, as before. Rule CA2016 now fails the build
  where a method holding a token calls an overload that would take it (#219).

### Changed

- The target framework, `Nullable` and `ImplicitUsings` are now set once, in `src/Directory.Build.props` and
  `tests/Directory.Build.props`, instead of in each of the twelve project files, and nullable warnings and CA2016
  are errors. `global.json` pins the SDK band (10.0.113, `rollForward: latestFeature`), and the Dockerfile's `sdk`
  and `aspnet` tags are pinned to the patch the floating `10.0` tag resolved to (10.0.402 and 10.0.13), so an image
  rebuild no longer changes toolchain on its own (#230).
- Every CI job now has a `timeout-minutes` (60 for the tests, 15 for the container build, 10 for the rest), so a
  hung Testcontainers pull or a deadlocked test no longer holds a runner and its concurrency group for six hours.
  `tests.yml` now declares `permissions: contents: read` at the top, and the workflows that build the code take
  the SDK from `global.json` rather than a floating `10.0.x` (#218).
- CI now fails a pull request whose entity or map changes were committed without a migration: `tests.yml` runs
  `dotnet ef migrations has-pending-model-changes` after the build, with a placeholder connection string since the
  command reads no database. A new `Data.Tests` test also migrates a PostgreSQL container to the latest migration,
  runs every `Down` back to an empty database and applies the chain again, so a rollback that no longer runs is
  found before it is needed (#222).
- FluentValidation is updated from 12.1.1 to 12.2.0 and Microsoft.NET.Test.Sdk from 18.10.1 to 18.11.0 (#231).
- The detailed health check logs the exception behind "Database: Unhealthy" at Warning, so the cause is in the log
  and not only the status (#226).
- Promoting a Scope Admin to System Admin (`PUT /api/persons/{id}` with `roleId` 1) keeps their scope ownerships,
  as FR-SC-08 lets a System Admin be a named owner, and removes only a scope membership. The promotion used to
  delete the ownership rows, so the applications the person owned were left with an owner who owned no scope, and
  it was refused with `409` when the person was a scope's only owner (AF-08g); it is now accepted, and AF-08g is
  retired. FR-PE-10 and UC-08 step 5 say a System Admin is a member of no scope but may own scopes (#224).
- The WebApi functional tests seed scopes and persons through one helper, `Support/Seeds.cs`, instead of a copy in
  each of about seventy test files, so a new required column or trigger rule on either table is fixed in one place.
  Every seeded person shares one salted Argon2id hash of the test password, derived once per process, where each
  had its own, which cuts the suite's time and memory. No test now sleeps to wait for a background worker: the
  queue-drain waits poll a condition up to a deadline with `Support/Poll.cs` (the one remaining fixed wait is
  deliberate, the scheduled-pass check that no run follows a stop), and the credential list test seeds its two
  credentials with explicit creation times (#217, #228).
- The operations guide now covers what an operator needs for upgrades and alerting (#220): migrating big tables
  (`CREATE INDEX CONCURRENTLY` through `suppressTransaction`, `NOT NULL` with a default, batched backfills, and
  what the per-row public-id triggers cost a bulk update), that the container image applies migrations on start
  unless `HEIMDALL_RUN_MIGRATIONS=false` and how that fits the owner connection string, the retention throughput
  ceiling with the formula and how to see a backlog, and the log lines and metrics to alert on. CONTRIBUTING.md
  carries the matching migration rules. A "Query costs to watch" section records three data-dependent query costs
  (name filters, the audit listing's count, the per-request liveness read) and when to act on each (#229).

## [4.1.0] - 2026-10-21

### Upgrading

- **Operators:** nothing changes until you opt in. Without `HEIMDALL_MIGRATIONS_CONNECTIONSTRING` the entrypoint
  migrates, and the API runs, as the one login it always has. To make the audit triggers hold against the API's
  credentials, separate the roles with the operations guide's "Separating the migration owner from the runtime
  login": back up, run `scripts/sql/separate-owner.sql`, set the owner's password, store the owner's connection
  string as `HEIMDALL_MIGRATIONS_CONNECTIONSTRING`, redeploy, and run `scripts/sql/check-runtime-login.sql`. Once a
  database is separated, a container that migrates without the variable fails, so it is stored before the next
  deploy. The API, the HTTP API and the OpenAPI document are unchanged.

### Added

- `scripts/sql`, the database roles of NFR-29 as psql scripts, parameterised by the variables `owner`, `runtime`
  and `database`, holding no password, and safe to run again. `new-deployment.sql` creates an owner role, a
  runtime login, the database owned by the owner, the `heimdall` schema and the grants. `separate-owner.sql` moves
  a database the API's login owns to a new owner in one transaction, with a five-second `lock_timeout`: the
  database, then `REASSIGN OWNED` for the schema, tables, sequences, trigger functions and migration history. Both
  share `runtime-grants.sql`, which revokes everything the login holds and grants again `SELECT`, `INSERT`,
  `UPDATE` and `DELETE` on the `heimdall` tables, `audit_log` without `DELETE`, sequence `USAGE` and `SELECT`, and
  `SELECT` on the migration history, with default privileges for the owner so tables later migrations add are
  granted as they are created. They refuse, changing nothing, a login that is a superuser, may create roles, is a
  member of the owner or still owns anything; a database that belongs to another role; and, for
  `separate-owner.sql`, a login that also owns another database or a tablespace, which `REASSIGN OWNED` would
  move too. `check-runtime-login.sql`, run as the runtime login, fails listing every statement it is not refused
  for want of privilege, and rolls everything back.
- `scripts/migrations.py` migrates with `HEIMDALL_MIGRATIONS_CONNECTIONSTRING` when the chosen environment file
  sets it, as the entrypoint does, and with `HEIMDALL_DATA_CONNECTIONSTRING` otherwise.

### Changed

- The deployment guide, the README and the operations guide create each database with
  `scripts/sql/new-deployment.sql` instead of `createdb --owner heimdall_svc`, and the operations guide's
  "Database roles" now has the runbook for an existing deployment. The env templates and `docker-compose.yml`
  point at the scripts.
- The functional suite sets its database up with `new-deployment.sql` and runs the API as the runtime login, so a
  privilege the grants lack fails it.

### Security

- TH-18 holds in the two-role deployment: the API's login owns nothing, and cannot disable, drop or replace the
  audit triggers or their functions, nor delete or truncate audit rows. `DatabaseRoleTests` applies both scripts
  to PostgreSQL 18, the second to a database migrated the old way, and is refused each of those statements as the
  runtime login for want of privilege. In a single-login deployment, where the API's login owns the tables, the
  guarantee still does not hold; the Threat Model rates that Medium.

## [4.0.1] - 2026-10-21

### Changed

- The operations guide's "Ending the overlap" and the deployment guide's troubleshooting table now say that a
  container started from the 4.0 compose file never sees `HEIMDALL_AUTH_TOKEN_SECRET` or `_PREVIOUS`, so it never
  logs `{Variable} is set but no longer read; remove it`. Under yggdrasil, check the store with
  `ygg vars list <scope> --keys` instead.

### Fixed

- The deployment guide's PowerShell recipe for the signing key now deletes `signing.pem` once it is encoded, so the
  private key is not left on disk. The bash recipe pipes the key straight to `base64` and never writes the file.

## [4.0.0] - 2026-10-20

### Upgrading from 3.x to 4.0

- **Operators:** remove `HEIMDALL_AUTH_TOKEN_SECRET` and `_PREVIOUS`; they are no longer read, and a warning names
  them while set. Remove them from the environment after this release. In yggdrasil, fortuna-api's
  `FORTUNA_AUTH_TOKEN_SECRET` is a `${ref:}` to Heimdall's value, so Fortuna's references are removed first.
  Nothing else changes: `HEIMDALL_AUTH_SIGNING_KEY` signs as before.
- **Consumers:** HS256 tokens are refused; verify through `/.well-known/jwks.json` (fortuna-api 4.0.0 does).
  Heimdall has issued none since 3.0.0.
- **Rolling back:** to 3.x needs nothing, since 3.x does not require the secret; without it, 3.x refuses HS256
  tokens too.

### Changed

- The operations guide's "Bounding a distributed flood at the edge" now describes the credential-route limit
  yggdrasil 0.7.4 ships: the `heimdall-api-<environment>-auth` router covers `/api/auth/` on both hosts for every
  method but `GET`, `HEAD` and `OPTIONS`, 10 a minute with a burst of 10 per source. The relay router it proposed
  for Fortuna is gone: a client system on the same host calls `http://heimdall-api.<environment>:8080/` and never
  crosses the edge, as fortuna-api 3.1.0 does. A new paragraph tells the edge's `429` (plain text, `X-Retry-In`)
  from the API's (JSON, no `X-Retry-In`). Trusted caller headers may also travel over a private network nothing
  public routes to. The HTTP API and the OpenAPI document are unchanged.

### Removed

- `HEIMDALL_AUTH_TOKEN_SECRET` and `HEIMDALL_AUTH_TOKEN_SECRET_PREVIOUS`: the compose file no longer passes them,
  and start-up no longer reads or checks them, so a value 3.x refused to start with no longer stops it. While
  either is set, start-up logs `{Variable} is set but no longer read; remove it` at Warning, naming the variable
  and never its value.
- The overlap after the switch to ES256: no reader (bearer, two-factor challenge, application) accepts an HS256
  token any more, whatever it is signed with, and the `Verified a legacy HS256 {Reader} token` line is gone. The
  start-up line `Tokens: signed ES256 …; HS256 tokens {LegacyState}` keeps its template, with `refused`.

### Security

- TH-43 closed: the shared signing secret no longer exists. Only Heimdall holds a key that can sign its tokens,
  and consumers hold public keys only.

## [3.0.0] - 2026-10-19

### Upgrading from 2.x to 3.0

- **Operators:** set `HEIMDALL_AUTH_SIGNING_KEY` before deploying, one key per environment: generate it with
  `openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out signing.pem` and set the variable to
  `base64 -w0 signing.pem`. It is required: start-up refuses to run without a P-256 private key there, naming the
  variable and never its value. Keep `HEIMDALL_AUTH_TOKEN_SECRET` and `_PREVIOUS` as they are through the
  overlap: while set, the HS256 tokens issued before the upgrade stay valid. Remove them no earlier than 24 hours
  after the production deploy, and only once every consumer verifies through the key set and no legacy token has
  been verified for the longest token lifetime; 4.0.0 stops reading them. In yggdrasil, fortuna-api's
  `FORTUNA_AUTH_TOKEN_SECRET` is a `${ref:}` to Heimdall's value, so Fortuna's references are removed first, and
  its 4.0.0 release must stop reading the secret, before Heimdall's value is unset (the 4.0.0 procedure, Part E).
- **Consumers:** every token (person, subject-rights-only, two-factor challenge and application) is now signed
  ES256 and carries a `kid`, the RFC 7638 thumbprint of its key. Claims, issuer, audiences and lifetimes are
  unchanged. Verify tokens with the keys at `GET /.well-known/jwks.json` (inside yggdrasil
  `http://heimdall-api.<environment>:8080/.well-known/jwks.json`; anyone else
  `https://<PUBLIC_HOST>/.well-known/jwks.json`), accept ES256 only, and fetch the set again, at most once a
  minute, when a token names a `kid` you do not know. A consumer that verifies HS256 with the shared secret
  refuses every token issued after this upgrade.
- **alexandria-api and cerberus-api** verify HS256 only (alexandria-api#136, cerberus-api#120), so they cannot
  verify 3.0.0 tokens. Both are out of scope for this release and neither is deployed against Heimdall.
- **Deploy order:** fortuna-api 3.0.0 or later first.
- **Rolling back:** rolling Heimdall back to 2.x signs out everything 3.0.0 issued: person and subject-rights
  sessions, challenges in flight, and application tokens. At Fortuna 3.0.0, ES256 tokens keep verifying from its
  cached key set until they expire. After a Fortuna restart the key-set fetch fails and they are refused. HS256
  tokens issued after the rollback verify through Fortuna's legacy secret. Fortuna must stay at 3.0.0 or later
  while Heimdall runs 3.x. A rollback to 2.x is possible only while `HEIMDALL_AUTH_TOKEN_SECRET` is still set,
  because 2.0.0's compose requires it.

### Added

- `GET /.well-known/jwks.json`: the public ES256 keys, as a JSON Web Key Set (RFC 7517, not the usual envelope),
  anonymous, under the anonymous rate limit, with `Cache-Control: public, max-age=300`. It lists the current key
  and, during a rotation, the previous one.
- `HEIMDALL_AUTH_SIGNING_KEY` (required) and `HEIMDALL_AUTH_SIGNING_KEY_PREVIOUS` (optional): base64 of a P-256
  PKCS#8 PEM. The previous key is only published and accepted, never used to sign.

### Changed

- Tokens are now signed ES256 and carry a `kid`; claims, issuer, audiences and lifetimes are unchanged.
- `HEIMDALL_AUTH_TOKEN_SECRET` is optional. While it is set (with `_PREVIOUS`), HS256 tokens signed with it are
  still accepted, but none is issued, and each accepted one is logged without the token or the identity.
  `_PREVIOUS` without the secret stops start-up.

### Security

- Only Heimdall holds a key that can sign its tokens (Threat Model TH-43; the threat closes when 4.0.0 removes the
  shared secret). Each key verifies its own algorithm only, so a token's `alg` header never selects the kind of key.

## [2.0.0] - 2026-10-19

### Upgrading from 1.x to 2.0

- **Clients:** a Scope Admin's `POST /api/scopes/{scopeId}/owners/{personId}` answers `202` with `invited: true`
  and an invitation instead of `201` and an added owner; the person becomes an owner only when they accept. Treat
  `202` (or `invited: true`) as "invited", not "added". A System Admin's request is unchanged.
- **Deploy order:** deploy the heimdall-ui release that carries scope invitations before this one.
- **Operators:** nothing is required. `HEIMDALL_SCOPE_INVITATION_LIFETIME_IN_SECONDS` is optional (default 7 days),
  and the one migration only adds the `scope_owner_invitation` table, covered by the runtime role's schema-wide
  grants.

### Added

- Scope owner invitations. New endpoints: `GET /api/scopes/{scopeId}/owner-invitations` and `DELETE
  /api/scopes/{scopeId}/owner-invitations/{invitationId}` (`204`) for the scope's owners and System Admins, to list and
  withdraw open invitations; `GET /api/persons/me/scope-invitations`, `POST
  /api/scope-invitations/{invitationId}/accept` and `…/decline` for the invited administrator. Accepting ends the
  invitation and creates the ownership in one transaction. New messages: "The invitation was sent." (`202`),
  "The invitation was not found or is no longer open." (`404`, for an unknown, ended, expired or somebody else's
  invitation, and for one voided because its scope was deleted or its invitee is no longer an eligible
  administrator), "The invitation was accepted." and "The invitation was declined." (`200`).
- `HEIMDALL_SCOPE_INVITATION_LIFETIME_IN_SECONDS`, optional: how long an invitation can be accepted, 604800 (seven
  days) by default, 3600 to 2592000; anything else falls back to the default.
- A migration, `AddScopeOwnerInvitation`, adds the `scope_owner_invitation` table, whose `public_id` is guarded like the
  other entity tables'. Invitations are purged 90 days after they ended, or 90 days after they expired if they never
  ended. Each invitation created, withdrawn, accepted, declined or voided is audited.
- An invitation notice and an answer notice, neither with a link or token. The invitee is mailed "<inviter name>
  invited you to co-own the scope <scope name>. Sign in to Heimdall to accept or decline. The invitation expires on
  <date>."; the notice is skipped for a repeat while the invitation is open, for someone invited within
  `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS` and for someone whose processing is restricted. The inviter is told of
  either answer, unless they are deleted, anonymised or processing-restricted.
- Erasing a person voids the unended invitations made to those anonymised in that run, clears them as inviter, and
  audits each void; every scheduled run also catches up anonymised persons still named.

### Changed

- **Behaviour change:** a Scope Admin's `POST /api/scopes/{scopeId}/owners/{personId}` used to answer `201` and add
  the owner at once. It now answers `202` "The invitation was sent." with `invited: true`, `invitationId` and
  `invitationExpiresAt`, writes no ownership, and opens an invitation the person must accept; a person who already
  owns the scope still gets `200` "Person is already an owner of this scope.". **Clients:** a client that treats any
  `2xx` from this endpoint as "added" must change; treat `202` as "invited". A System Admin's request is unchanged:
  `201`, or `200` for an existing owner, with `invited: false`. The endpoint now shares the account-creation rate limit
  (thirty a minute per administrator and per address) for every caller, a System Admin included. **Deploy order:**
  deploy the heimdall-ui release that carries scope invitations before the heimdall-api release that carries them: an
  older UI shows the `202` as a plain success while the person does not appear among the owners. A Scope Admin who
  owns no live scope cannot sign in (AF-11e), so cannot accept an invitation; a System Admin adds such a person
  directly. **Operators:** no setting is required; the runtime role's schema-wide grants and default privileges cover
  the new table.

### Fixed

- An audit log entry that fails to save is now logged as a warning, naming its action and the database error. The
  repository reports a failed insert in its result rather than throwing, and the writer discarded that result, so
  the entry was lost without a trace. The request's answer is unchanged.

### Security

- A Scope Admin can no longer make another existing administrator a co-owner of a scope on their own: the ownership
  starts only when that person accepts, signed in as themselves. This closes the acceptance residual of Threat Model
  TH-41 (residual closed); the threat itself stays on the register.

## [1.7.0] - 2026-10-19

### Fixed

- A person's lifecycle columns are no longer written by whole-row saves (#237). The address and its verified flag,
  the role and scope, the login lockout, and the deletion, erasure-request, restriction and anonymisation columns are
  each written by a conditional write of their own, so a request that read the person before another changed them
  can no longer put the earlier values back: a profile edit no longer undoes a restriction, a deletion or a lockout
  made meanwhile. Adding and removing a scope owner now write only the ownership row, and removing one re-checks
  that a live co-owner remains in the same statement. **Clients:** only requests that race another change to the
  same person answer differently. An address or role change through `PUT /api/persons/{id}` or a promotion through
  `POST /api/scopes/{scopeId}/users/{personId}/promote` whose person changed meanwhile answers `409` with
  "Concurrency conflict: the record was modified or removed by another process."; a restriction, lift, erasure
  request, deletion or ownership change that lost such a race answers as the request that won leaves it, with the
  existing message for that state.

### Security

- A Google ID token is accepted once (FR-GO-21). After it is verified, and before anything is created or issued on its
  strength (at sign-in, before any scope or account is read; for an erasure request, once its subject has been
  compared with the Google User's), its use is recorded under the SHA-256 digest of its `jti` claim (of its signed
  part, the header and payload, when it has none) in the new `google_id_token_use` table; a token already recorded is
  refused exactly as an invalid one, and of two simultaneous presentations one is refused. The records are purged with
  the single-use tokens once the token has expired and the grace period has passed. This closes the replay of a copied
  token within its hour of validity (Threat Model TH-19). **Clients:** obtain a new ID token from Google for every
  call that takes one, a retry included: a verified token is spent even when the call then fails, for example with a
  `403` (scope unavailable, unverified address), a `409` or a `5xx`. Presenting a token a second time — to
  `POST /api/auth/google`, or as the proof of presence of `POST /api/auth/erasure-request` — now answers `401` with
  "Google authentication failed." or "The credential presented was not accepted." respectively. The optional `nonce`
  is unchanged. **Operators:** the migration adds one table; the runtime role's schema-wide grants and default
  privileges cover it, so no grant changes.

## [1.6.0] - 2026-10-16

### Security

- Second-factor failures at sign-in are now counted per account, across every challenge (FR-AU-12). App codes, email
  codes and recovery codes all count, a correct password no longer resets the count, and only a successful second
  factor does. The tenth failure locks second-factor verification for 15 minutes, twice as long at each repeat, up to
  24 hours; the repeat count resets after a successful second factor. While locked, `POST /api/auth/2fa/verify`
  refuses every code, the right one included, with its usual `401` and "The code or recovery code is missing,
  incorrect, or already used.", so a client sees nothing new.
- Re-authentication under a bearer token has a per-account budget of its own (FR-AU-13): `POST /api/auth/2fa/enable`,
  `2fa/confirm`, `2fa/disable`, `2fa/recovery-codes/regenerate`, `erasure-request` (a person's password) and an own
  email change through `PUT /api/persons/{id}`. Five failures within 15 minutes pause these checks for the account
  for 15 minutes. The budget never touches the login lockout or the second-factor budget, so the owner can still
  sign in. A wrong or missing password, a wrong, missing or used code, and a paused budget all answer `401` with one
  message, "The password or code is incorrect.". **Clients:** this replaces "The current password is incorrect." and
  "The code or recovery code is missing, incorrect, or already used." on those endpoints, and on `2fa/confirm` it
  replaces the `400` answers "The authenticator app code is missing or incorrect." and "The email code is missing,
  incorrect, expired, or already used." with the same `401`. A client that treats a `401` as the end of its session
  must recognise the new message as a refused credential instead. A Google User's erasure request still answers
  "The credential presented was not accepted.", but a person who sends no credential at all now gets the new message
  and is charged like a wrong password. A new migration, `AddFactorBudgets`, adds six columns to `person`, all
  starting empty; only targeted writes change them, and anonymisation clears them. The data export
  (`POST /api/auth/data-export`) now includes all six in `security`, beside `failedLoginAttempts` and
  `lockedOutUntil`. **Deploy order:** deploy the heimdall-ui release that recognises "The password or code is
  incorrect." and the `401` from `2fa/confirm` **before this API, or together with it**. Against an older UI, a
  mistyped password or code on any of these endpoints signs the user out. That UI release only adds the message, so
  it is safe to deploy first. Third-party clients need the same change before upgrading. **Operators:** no setting
  changes; the operations guide has SQL to release a second-factor lock or a re-authentication pause for a verified
  person.
- A person's own requests now share one account-email budget (FR-PE-16): asking for the verification link again (`POST
  /api/auth/resend-verification`), starting two-factor setup with the `Email` method (`POST /api/auth/2fa/enable`) and
  an own email change (`PUT /api/persons/{id}`, whose notice goes to the previous address). At most one such email per
  `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS` (five minutes by default) and five in each day-long window starting at
  the first send, reserved by one conditional write before anything is sent, so simultaneous requests cannot exceed
  it. Both refusals carry `Retry-After`, the seconds until a send would be accepted. A refusal is `429` and changes
  and sends nothing: "An email of this kind was sent to you recently. Try again in a few minutes." inside the
  cooldown, "You have reached the limit for account emails. Try again later." once the window's five are spent.
  Two-factor setup checks it before the password and charges it only after, and `App` alone is never charged; an email
  change charges it after the password and second factor, and a refusal spends no recovery or email code (an accepted
  authenticator code's time step is recorded, as for any accepted code). Administrator-initiated mail (UC-51, UC-52)
  is not charged, so a person whose account was just created by an administrator, or whose budget is spent, can still
  be helped. `resend-verification` is now also under the credential endpoints' rate limit, whose `429` is "Too many
  requests." with `Retry-After`. A new migration, `AddAccountEmailBudget`, adds three columns to `person`, starting
  empty; they are in the data export and cleared by anonymisation. **Clients:** treat both new `429`s as "wait and try
  again", not as a session end or a refused credential; the wait can be hours, and `Retry-After` gives it. An own
  email change counts toward the budget too, so asking for the new address's verification link straight after the
  change waits out the cooldown.
- Anonymous password recovery (`POST /api/auth/password-recovery`) sends at most one reset link per person per
  `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`, held to the reset link's lifetime, counting links sent by an
  administrator too (FR-PR-07). The answer is unchanged.
- A person can no longer change their own email while their email sign-in method is enabled, active or pending
  (FR-PE-18): `PUT /api/persons/{id}` answers `409` "Turn off the email sign-in method before changing your email
  address." once the password and second factor are accepted. The re-authentication budget is cleared, as after any
  accepted check, and an accepted authenticator code's time step is recorded; no account-email budget is charged, no
  recovery or email code is spent, and the email does not change. **Clients:** offer to turn the method off first;
  it can be set up again at the new address. An administrator's change is unaffected.
- Creating a person with a password (`POST /api/persons`, `POST /api/scopes/{id}/persons`,
  `POST /api/scopes/{id}/owners`) is limited to 30 requests a minute per acting administrator and 30 a minute per
  address; a rejection is `429` "Too many requests." with `Retry-After`. Only administrators' access tokens count
  against the address, so requests without a token, or with a User's, a two-factor challenge or a subject-rights
  token, from an address administrators share cannot use it up.
- Self-registration bounds the mail one address can be sent (FR-SR-13, FR-SR-14): at most three live pending
  registrations per address in a scope, and at most three "someone tried to register your address" notices per
  address a day, across every scope. A request beyond either stores and sends nothing, and is answered `202` exactly
  as before. The notice count is kept under a SHA-256 digest of the address in a new table, `attempt_notice_budget`
  (migration `AddAttemptNoticeBudget`), and purged with the single-use tokens once its day has ended.
- The credential endpoints' rate limiter counts an IPv6 caller by its `/56` rather than its `/64`, so a subscriber
  handed a `/56` is one caller instead of 256. Trusted callers' named IPv6 addresses are counted the same way.
  **Operators:** the operations guide now shows how to add a rate limit for the credential routes at Traefik,
  alongside the API's own limits.
- Two-factor recovery codes now carry 80 bits (FR-2F-20): ten random bytes written as sixteen characters of
  Crockford's base32 (the digits and the uppercase letters without I, L, O and U) and returned by
  `POST /api/auth/2fa/confirm` and `POST /api/auth/2fa/recovery-codes/regenerate` as `XXXX-XXXX-XXXX-XXXX`. Each is
  stored as the SHA-256 of its sixteen characters. Wherever a recovery code is accepted (`2fa/verify`, `2fa/disable`,
  `2fa/recovery-codes/regenerate`, the `twoFactorCode` of an own email change) it is matched ignoring hyphens,
  whitespace and case, and an O, I or L in a sixteen-character code reads as 0, 1 and 1. Codes of the earlier
  `XXXX-XXXX` shape keep working, in any case and with or without the hyphen, until used or regenerated.
  **Users:** everyone who enabled two-factor authentication before this release should regenerate their recovery
  codes to get the stronger ones; the old set stops working once you do.
  **Clients:** accept and show codes of 19 characters as well as 9, and do not restrict their alphabet beyond letters,
  digits, hyphens and spaces. No migration: the column already holds a digest.
- A first Google sign-in (`POST /api/auth/google`) now requires the ID token's `email_verified` to be `true`
  (FR-GO-07). A token where it is `false` or absent creates no Google User and is answered `403` with the new
  message "Google sign-up requires a verified email address.", before the address is compared with the scope's.
  A Google User that already exists signs in as before, whatever the claim says.
- `POST /api/auth/google` accepts an optional `nonce` (FR-GO-20): the value the client sent Google when it asked for
  the ID token. When it is present and not empty, the token's `nonce` claim must equal it exactly, or the request is
  answered `401` "Google authentication failed.", as for any token that fails verification. Without it nothing is
  compared. The nonce is a client-side check that the token it presents was issued for its own sign-in request;
  whether a token is accepted rests on its signature, issuer, audience and expiry. **Clients:** generate a fresh
  random nonce for each Google sign-in, pass it to Google, and send the same value here.
- A password-reset or verification link is checked against its account again when it is followed (FR-PR-08,
  FR-EV-08): if the person has since been restricted, deleted or anonymised, or can no longer sign in through their
  scope, `POST /api/auth/password-reset` and `POST /api/auth/verify-email` answer `400` "Invalid token.", exactly
  as for an unknown token, and nothing is written. The new password and the verified flag are written only while
  the person still holds the address they were read with; the new password and a fresh security stamp are written by
  one statement, and once a person row exists its password hash and salt are written only by such targeted writes, so
  no whole-row save of an older copy can put an old password back. An email change, by the person or an
  administrator, now retires every live reset link as well as every verification link the person holds, before the
  new address is saved and again straight after (FR-PE-17); following one afterwards answers `400` "Token already
  used.". **Clients:** no new messages; "Invalid token." and "Token already
  used." keep their meaning of "this link no longer works, ask for a new one".
- A Scope Admin reading another person now sees only the scope ownerships the two share (FR-PE-19). In
  `GET /api/persons/{id}`, `GET /api/scopes/{id}/owners`, `GET /api/scopes/{id}/persons` and the response of
  `PUT /api/persons/{id}`, `ownedScopeIds` lists, for a Scope Admin reading somebody else, only the scopes the
  Scope Admin owns too; a scope's owners are each listed with that scope among them. A System Admin, and a person
  reading themselves, still see every scope. `GET /api/persons/scope-admins` is unchanged: identifier, name and
  email. **Clients:** no status or message changes; do not read another person's `ownedScopeIds` as the full list
  of what they own.
- On an instance that serves a public host, EF Core's sensitive data logging and detailed errors and the developer
  exception page are off, whatever the environment, unless `HEIMDALL_ALLOW_SENSITIVE_DIAGNOSTICS` is `true`
  (NFR-28). One decision at start-up sets all three, the exception page the host adds by itself in Development
  included, and the instance starts as usual with one warning naming the hosts. A host is public when `PUBLIC_HOST`
  or `UI_HOST`, the host of `HEIMDALL_EMAIL_VERIFICATION_URL` or `HEIMDALL_PASSWORD_RESET_URL`, or a
  `HEIMDALL_CORS_ALLOWED_ORIGINS` entry, with or without a scheme, names anything but `localhost` or a loopback
  address; `docker-compose.yml` now passes `PUBLIC_HOST`, `UI_HOST` and the new variable into the container.
  **Operators:** nothing to change; set `HEIMDALL_ALLOW_SENSITIVE_DIAGNOSTICS=true` in an environment's env file
  only where it holds made-up people and its diagnostics are wanted. Production and a local run are unaffected.
  **Clients:** a public-host instance does not answer with the developer exception page unless the override is
  `true`; a failed request gets the usual `500` "Internal server error, please try again later".
- The supported database setup runs the migrations as an owner role and the API as a role that owns nothing
  (NFR-29). The container entrypoint migrates with `HEIMDALL_MIGRATIONS_CONNECTIONSTRING` when it is set, and with
  `HEIMDALL_DATA_CONNECTIONSTRING` as before when it is not. It hands the connection string to the migration
  bundle through the bundle's environment rather than its command line, and removes the migrations string before
  the API starts, which never reads it. **Operators:** optional, and applied by you: the operations guide's
  "Database roles" has the grants, the default privileges for tables later migrations add, the steps for a new
  database and for switching an existing one over, and the checks. Deploy this release before switching. The env
  templates list the new variable; `docker-compose.yml` passes it through.
- Every token the API reads is now checked for its issuer and audience as well as its signature and lifetime
  (NFR-30). A bearer token must name `HEIMDALL_AUTH_TOKEN_ISSUER` as its issuer and exactly one of the person,
  `.2fa-challenge` and `.subject-rights` audiences; the challenge token at `POST /api/auth/2fa/verify` and
  `2fa/challenge/resend`, the challenge audience; an application token at `GET /api/applications/self`, the
  application audience. A token Heimdall did not issue for that reader is refused however it is signed, with the
  answer the endpoint already gives a token it cannot use: as a bearer token, `401` "Invalid token", as for a bad
  signature; at `2fa/verify`, `401` "The two-factor challenge is invalid or has expired. Log in again."; at
  `2fa/challenge/resend`, the usual `200` "If the challenge is still valid, a new code has been sent.", with nothing
  sent; at `GET /api/applications/self`, `401` "The application token was not accepted.". **Clients:** tokens
  Heimdall issues are unaffected, and no new message is introduced.
- Tokens are accepted under HS256 only, the algorithm they are signed with, now that the API is on
  `ArturRios.Jwt` 1.3.0, declared directly in the Web API project. A token under HS384 or HS512 is refused as a
  bearer token with `401` "Invalid token", and at the two challenge endpoints and `GET /api/applications/self` as
  above.
- A browser front end on an origin in `HEIMDALL_CORS_ALLOWED_ORIGINS` can now read `Retry-After`: the API lists it in
  `Access-Control-Expose-Headers`, so the wait a `429` gives reaches a cross-origin client too.
- Start-up checks the signing secrets (NFR-31): `HEIMDALL_AUTH_TOKEN_SECRET`, and `HEIMDALL_AUTH_TOKEN_SECRET_PREVIOUS`
  when it is set, must each be at least 32 bytes and ASCII only, or the API refuses to start with a message that
  names the variable and never the value. A previous secret that is unset, blank or `""` means no previous key.
  **Operators:** before deploying, check that every environment's secrets meet the rule; `openssl rand -base64 48`
  gives 64 bytes.

## [1.5.0] - 2026-10-15

### Added

- UC-53 to UC-57 (#178): a registered application can authenticate to Heimdall as itself. A System Admin, or the
  Scope Admin who owns the application and its scope, issues it up to two live credentials
  (`POST /api/scopes/{scopeId}/applications/{id}/credentials`), lists them (`GET` the same path) and revokes one
  (`DELETE …/credentials/{credentialId}`). The secret (`hds_…`) is returned once and only its SHA-256 is stored;
  a third live credential is refused with `409`. The application exchanges a secret for a ten-minute token
  (`POST /api/applications/token`, anonymous and rate-limited, every refusal the same `401`), and a consumer
  re-checks that token live with `GET /api/applications/self`, which refuses it as soon as its credential is
  revoked or expired or its application or scope is deleted. Application tokens carry their own audience and no
  role, and Heimdall's own endpoints refuse them. A new migration, `AddApplicationCredential`, adds the
  `application_credential` table; the retention purge removes spent credentials. **Operators:** new variables
  `HEIMDALL_APPLICATION_TOKEN_AUDIENCE` (required) and `HEIMDALL_APPLICATION_TOKEN_EXPIRATION_IN_SECONDS`
  (default `600`); see the consumer guide, "Application authentication".
- UC-51 and UC-52: an administrator can have a verification link (`POST /api/persons/{id}/verification-email`) or
  a password-reset link (`POST /api/persons/{id}/password-reset`) mailed to a person's own address — a System
  Admin for anyone, a Scope Admin for Users of scopes they own. No token is ever returned. Deleted or restricted
  persons are refused (`409`), as are a verified address (`400`) and, for a reset, an account that could not sign
  in (`409`, UC-12's rule, now shared). At most one email of each kind per person per cooldown: a repeat answers
  `429`. The cooldown is best-effort. **Operators:** the new optional `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`
  sets it (default `300`, `0` turns it off; unusable values fall back to `300`); `docker-compose.yml` passes it
  through.
- UC-49 and UC-50: a scope's owners and System Admins can list the self-registrations awaiting confirmation
  (`GET /api/scopes/{id}/pending-registrations` — name, address, expiry, guesses left, never the password hash
  or token) and discard one (`DELETE /api/scopes/{id}/pending-registrations/{registrationId}`), after which its
  link answers "Invalid token". Discards are audited. A new migration, `AddPendingRegistrationPublicId`, gives
  each pending registration a random public id, backfilling existing rows.
- `GET /api/persons/system-admins` lists the deployment's System Admins (UC-07 read e, FR-PE-13), so one can
  see who else holds full access. System Admin only; a Scope Admin or User is answered `403`. Paginated, with
  optional case-insensitive `name` and `email` filters, ordered by name, and projected to `id`, `name` and
  `email`, as `GET /api/persons/scope-admins` is. Logically deleted and restricted (NFR-24) administrators are
  not listed.
- UC-48: `GET /api/audit-log` lists the audit trail for System Admins, newest first, filterable by when an entry
  was recorded (`from`/`to`, UTC, inclusive), `actorId`, `action` (the command's type name, matched exactly),
  `targetId` and `succeeded`. An actor the retention pass has cleared reads as `null` and is never reconstructed.
  A new migration, `AddAuditLogTargetIndex`, indexes `audit_log.target_id` so filtering by target does not scan
  the table.

### Changed

- 2FA challenge tokens and subject-rights-only tokens now carry their own audience (`HEIMDALL_AUTH_TOKEN_AUDIENCE`
  plus `.2fa-challenge` and `.subject-rights`, respectively); consumers that pin the person audience reject them.
  Full authentication tokens keep `HEIMDALL_AUTH_TOKEN_AUDIENCE`, and Heimdall accepts a challenge or
  subject-rights-only token only under its own audience. Clients that pass the challenge token back to
  `POST /api/auth/2fa/verify` unread need no change. **Operators:** no new variable; start-up logs the three
  audiences, and now refuses a `HEIMDALL_APPLICATION_TOKEN_AUDIENCE` equal to either derived audience. Challenge
  and subject-rights-only tokens issued before the upgrade are refused once, so those users sign in again; full
  tokens are unaffected. During a rolling deploy, instances not yet upgraded still issue the old tokens, which
  upgraded instances refuse, and the separation holds only once every instance is upgraded. Consumers that don't
  validate the audience should start doing so, pinned to `HEIMDALL_AUTH_TOKEN_AUDIENCE` exactly; see the consumer
  guide, "Login: audiences".
- A present but unusable `HEIMDALL_AUTH_TOKEN_EXPIRATION_IN_SECONDS`,
  `HEIMDALL_APPLICATION_TOKEN_EXPIRATION_IN_SECONDS` or `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS` now logs a warning
  at start-up naming the variable, the rejected value and the default applied. The auth token lifetime also now
  falls back to its default (`3600`) when zero, negative or not finite, where it was used as written, and the
  lifetime settings now parse with the invariant culture rather than the host's.
- A request turned away by the `AuthAnonymous` rate limit (`429`) now carries a `Retry-After` header, in whole
  seconds, and the usual error envelope with the message "Too many requests.", instead of an empty body.
- Contributors: the `dotnet-ef` tool in `.config/dotnet-tools.json` is now pinned to the version of
  `Microsoft.EntityFrameworkCore`, and `scripts/vulnerabilities.py` fails when the two drift apart.
- **Upgrading:** `HEIMDALL_APPLICATION_TOKEN_AUDIENCE` is now **required** and must differ from
  `HEIMDALL_AUTH_TOKEN_AUDIENCE`; the API refuses to start otherwise. `docker-compose.yml` defaults it to
  `heimdall-applications` and the `docker/*.env.example` templates preset that value, so a Compose deployment keeps
  starting. The Web API's `Environments/.env` holds only a placeholder; any other deployment must set it.
  Application tokens are validated with zero clock skew, so keep instance clocks synchronised (NTP).
- The audit retention pass (NFR-21) now also clears an entry's `TargetId` when it names a person or Google User,
  on the same two grounds as the actor: the entry is past the attribution period, or that identity has been
  anonymised (#184). A self-service entry, or an administrator's action on a person, therefore stops naming that
  person once its attribution is cleared. Targets naming a scope, an application, a credential or a permission are
  kept. A new migration, `AllowClearingAuditTarget`, replaces the append-only `UPDATE` trigger with
  `audit_log_attribution_clear_only()`, which permits exactly this one more change — a person target set to
  `NULL` once due, never to another value — and also makes the row `id` immutable. `GET /api/audit-log` reads a
  cleared target as `targetId: null`, and filtering by `targetId` no longer finds it. **Operators:** no setting
  changes. Existing entries already past the period are cleaned over the next scheduled runs, a batch
  (`HEIMDALL_RETENTION_PURGE_BATCH_SIZE`) at a time, and the run's log line now reports both counts.
- The audit retention pass (NFR-21) now also clears the target of a person or Google User who was hard-deleted
  (UC-10, UC-29, and the members UC-05 removes), including the hard delete's own entry, on its next run and at any
  age (#195). Before, a removed person's id stayed in the trail for good, because with the row gone the trigger could
  not tell it had named a person. Each hard delete now first writes a tombstone — the id, whether it was a person or
  a Google User, and when — to a new `erased_subject` table (migration `AddErasedSubject`); a retried delete writes
  it again without error. A trigger on that table accepts a row only for a person or Google User that still exists,
  so a tombstone cannot be planted to make any other target clearable. A target whose id is tombstoned and no longer
  resolves to a row is due, and a new migration, `AllowClearingErasedSubjectTarget`, lets the
  `audit_log_attribution_clear_only()` trigger accept exactly that clearing; nothing else it permits changes. The
  pass removes a tombstone once it is a day old and no entry names it, and its output and log line now report how
  many it removed. **Operators:** no setting changes. **Targets orphaned before this change are not recoverable:**
  the ids of persons and Google Users hard-deleted earlier were never tombstoned, so nothing records that they named
  a person, and they stay in the trail as recorded. Clearing them would need a list of those ids from outside the
  database; this release does not attempt it.
- `PUT /api/persons/{id}` and `POST /api/auth/2fa/enable` are now under the `AuthAnonymous` rate limit (10
  requests a minute per client address, `429` with `Retry-After` beyond it), like the other endpoints that check a
  password. The person update is limited whether or not it checks one, administrators' updates included.
  **Operators:** no setting changes; a deployment behind a proxy needs `HEIMDALL_TRUSTED_PROXIES` set, as for
  login, or every caller shares one budget.

### Fixed

- A sign-in attempt cut short at the lockout threshold now locks the account for the usual period instead of
  leaving it unable to sign in. An account already left at the limit without a lock is handled normally again by
  its next sign-in attempt, which locks it for the usual period, or clears it if the password is right. A new data
  migration, `ReleaseStuckLoginLockouts`, also resets such accounts.
- The Command tests no longer fail intermittently on password-hash gate timeouts under load (#196): the test
  assembly installs a gate with the production permit count and a two-minute wait, and the saturation
  exception's message now names the gate and how long it waited. Production behaviour and responses are
  unchanged.
- A request that cannot be bound now answers `400` with "The request is malformed." on every endpoint (#186),
  instead of running the action with a missing or default argument: a body that is not JSON was a `500`, and a
  query filter of the wrong type (`?succeeded=maybe`, `?actorId=not-a-guid`) was dropped and answered `200`
  unfiltered. A global `MalformedRequestFilter` replaces the two per-action guards added in #178; it runs after
  authentication and role checks, so an unauthenticated caller still receives `401`. A non-nullable query
  parameter sent empty or unparseable (`?pageNumber=`, `?pageNumber=abc`, `?includeDeleted=1`) is now a `400`
  rather than its default; a missing required field keeps its validator message.

### Security

- A `public_id` can no longer be rewritten, or borrowed from another entity (#199). The audit trail's retention rules
  (#184, #195) read a person's or Google User's id as proof that an audit target names a person, so a row given a
  scope's, an application's or a credential's id, then anonymised or tombstoned, made targets that never named a
  person clearable. Two new migrations add triggers to `person`, `google_user`, `scope`, `application`,
  `application_credential`, `scope_permission`, `role` and `pending_registration`. `ProtectIdentityPublicIds` creates
  `public_id_is_immutable()`, which refuses any `UPDATE` that changes `public_id`, and `public_id_is_unused()`, which
  refuses an `INSERT` whose `public_id` a row of any other of those tables holds, soft-deleted or not, or a hard
  delete tombstoned, and, for a person or Google User, one that an audit entry names, so a hard-deleted entity's id
  cannot be taken over while the trail still names it; it binds both to the identity tables. `ProtectEntityPublicIds`
  binds both to the other six, so `public_id` is immutable on every table the check trusts, which closes the
  rename-then-reuse path, and the check runs whichever table is written second. Every other column stays writable,
  and the API only ever creates fresh ids and never changes one, so no request behaves differently. **Operators:** no
  setting changes. The triggers guard future writes only; the migrations do not look for a duplicate already stored,
  which could exist only if somebody wrote one by hand in SQL. Operations, "Shared public ids", gives two queries to
  run before migrating; each should return no rows. Once migrated, hand-written SQL that rewrites a `public_id`, such
  as a support fix-up or a restore that remaps ids, fails with `restrict_violation`.
- Person tokens are now revoked when a credential changes. Every person token (full, 2FA challenge and
  subject-rights-only) carries the person's security stamp in a new `sst` claim, and a token whose stamp is missing
  or out of date is refused on every endpoint with `401` and "This token has been revoked. Sign in again." The stamp
  is replaced by a password reset, an email change (by the person or by an administrator), confirming or disabling
  two-factor authentication, and regenerating recovery codes; the token that made the change is revoked with the
  rest. `POST /api/auth/2fa/verify` refuses a challenge issued before such a change as an invalid challenge. A new
  migration, `AddPersonSecurityStamp`, adds `person.security_stamp`, filled with a fresh value per row; only a
  targeted write replaces it, so a concurrent whole-row save cannot restore an old one. Google User tokens are
  unchanged. **Operators:** tokens issued before the upgrade carry no stamp and are refused, so everyone signs in
  once more after deploying; during a rolling deploy, tokens issued by instances not yet upgraded are refused by
  upgraded ones until every instance is upgraded. The migration rewrites the `person` table (its default is
  evaluated per row) under an exclusive lock, which blocks sign-ins and every other read or write of the table
  until it finishes; on a large table, plan for that lock time. Consumers that validate person tokens offline
  do not see the stamp, so a revoked token stays valid at them until it expires. Revocation and the
  re-authentication below hold only once every instance runs this version: until then, an instance not yet
  upgraded still accepts revoked tokens and own email changes without a password.
- Changing your own email through `PUT /api/persons/{id}` now requires `currentPassword`, and `twoFactorCode` (an
  authenticator-app or email code, or a recovery code, which is spent) when your two-factor authentication is
  active. No endpoint sends an email code to a signed-in caller, so a person whose only method is Email uses a
  recovery code. A missing or wrong password answers `401` with "The current password is incorrect.", and a missing or
  wrong second factor `401` with "The code or recovery code is missing, incorrect, or already used.", before the
  new address is checked, and nothing changes. An administrator changing someone else's email, and anyone changing
  only their name, send neither. The email counts as changed unless it matches exactly after trimming, so a change
  of case alone also asks for the password, revokes tokens, sends the notice and resets `emailVerified`. Starting
  two-factor setup (`POST /api/auth/2fa/enable`) now requires `currentPassword` too, refused the same way. Any
  email change also sends a notice to the previous address, which names neither the new address nor a link; a
  failed delivery is logged and does not fail the update. Addresses are now stored trimmed, on creation and on
  update; an update that differs from the stored address only by surrounding whitespace is no change.
  **Clients:** send `currentPassword` (and `twoFactorCode` when 2FA is active) for an own email change, and
  `currentPassword` to enable 2FA; after an own email change, a password reset, confirming or disabling 2FA, or
  regenerating recovery codes, sign in again. **Operators:** release the heimdall-ui version that sends
  `currentPassword` together with this API, or before it; an older UI gets `401` on 2FA enable and on an own email
  change.

## [1.4.0] - 2026-10-13

### Added

- UC-47: anonymous self-registration (`POST /api/auth/register`) into scopes that open it with `PUT /api/scopes/{id}/self-registration`. Answers new and taken addresses identically; a taken address's holder is emailed about the attempt. The account is created when the emailed link is followed (`POST /api/auth/verify-email`) with the password chosen at sign-up, with its address verified; until then nothing can sign in. Confirmation needs that password: without it the answer is `422`, with a wrong one `401`, neither consumes the registration, and the 10th wrong password discards it. A link followed again once the account exists answers "Invalid token".
- Per-scope email links (FR-SR-10). `PUT /api/scopes/{id}/email-links` sets the base links a scope's
  verification (and sign-up confirmation) and password-reset emails point at, so a client system such as
  Fortuna can send its users to its own `/verify-email` and `/password-reset` screens. They replace
  `HEIMDALL_EMAIL_VERIFICATION_URL` / `HEIMDALL_PASSWORD_RESET_URL` for that scope's `User`s only;
  administrators and a scope with none set keep the global links. Each must be an absolute `http` or
  `https` URL of at most 2048 characters. `emailVerificationUrl` and `passwordResetUrl` are returned on every
  scope response. A new migration, `AddScopeEmailLinks`, adds the two nullable columns.
- Trusted caller keys for the anonymous-auth rate limit. A client system such as Fortuna's API reaches Heimdall
  from one address for every end user, so they shared one bucket of 10 requests a minute. A request carrying a
  key from the new `HEIMDALL_TRUSTED_CALLER_KEYS` in `X-Heimdall-Caller-Key` is now counted under the address in
  `X-Heimdall-Client-Address` (an IPv6 address by its /64), in a bucket of its own that a direct connection from that address does not share. A wrong or missing key, or an unusable address, falls
  back to the connection address, as before. **Operators:** the variable is optional; each key must be at least 32
  characters or start-up is refused, and two may be listed to rotate. `docker-compose.yml` passes it through.

## [1.3.0] - 2026-10-11

### Changed

- A subject whose processing is restricted (NFR-24) can sign in again, for their own rights only (#145). Until now
  `POST /api/auth/login`, `POST /api/auth/2fa/verify` and `POST /api/auth/google` refused a restricted identity
  with the uniform `401`, so once the token held at the time of the restriction expired the subject could no longer
  lift it (UC-45), export (UC-41) or request erasure (UC-42) without a System Admin. They now answer `200` with a
  **subject-rights-only token** and a new `processingRestricted: true` field (UC-11 AF-11i, UC-25 AF-25e). That
  token claims no scope, and every endpoint other than `data-export`, `erasure-request`, `processing-restriction`
  and `processing-restriction/lift` answers it `403` — still so after the restriction is lifted, when the subject
  signs in again for a full token. It never lifts anybody else's restriction, whatever role it claims. The check
  comes after the password, lockout and second-factor checks, so every refusal still answers alike, and a
  suspended (not yet anonymised) restricted subject is admitted too. A restricted person with email two-factor
  authentication is now sent the code they sign in with, and `2fa/resend` sends it again on request.

- `ArturRios.Messaging` 1.3.0 → 1.4.0 (#147). Email no longer goes out as "Mailgun Sandbox": the new `MAILGUN_FROM`
  variable sets the sender (`Heimdall <no-reply@example.com>`, or a bare address), and without it mail is sent from
  a bare `postmaster@<MAILGUN_DOMAIN>`. **Operators:** set `MAILGUN_FROM` in each environment's env file — the
  templates in `docker/` and `docker-compose.yml` now carry it. A value that is not exactly one address makes every
  send fail, logged with the variable's name. The library also stops writing recipient addresses to the log; its
  lines carry a pseudonymous `RecipientRef` instead.

- The tests run on xUnit v3: `xunit` 2.9.3 → `xunit.v3.mtp-off` 4.0.2 and `ArturRios.Util.Test` 4.0.0 → 5.0.0,
  the release built on xUnit v3. The `mtp-off` flavour runs through VSTest, so `dotnet test`, its filters and the
  `.trx` logger work as before. Test-only; the HTTP API and the OpenAPI document are unchanged.

### Fixed

- An erasure requested while the subject's processing was restricted could miss its legal deadline: NFR-24 kept the
  restricted record out of the anonymisation pass, so the request waited, unanonymised, until somebody lifted the
  restriction. `POST /api/auth/erasure-request` (UC-42) now lifts the subject's own restriction in the same write —
  only the subject can impose one (UC-44), and the request already demands their credential — whether the request
  suspends the identity or is recorded but blocked (AF-42d), for persons and Google Users alike. It is lifted as a
  subject lifts their own (UC-45), so no Art. 18(3) notification is sent. The response carries a new boolean,
  `restrictionLifted` (additive), and the audit trail records a `LiftProcessingRestrictionCommand` entry on the
  subject beside the request's own. A restriction imposed after the request still holds the erasure until it is
  lifted. UC-42, UC-44, NFR-24 and the API reference say so; the OpenAPI document is regenerated (#146).

## [1.2.0] - 2026-10-09

### Changed

- A System Admin may own a scope (FR-SC-08). `POST /api/scopes` and `POST /api/scopes/{scopeId}/owners/{personId}`
  accept a live `SystemAdmin` as an owner as well as a `ScopeAdmin`, so a System Admin can create a scope with
  themselves as its owner when no Scope Admin exists yet — before, the request was refused with "One or more owners
  do not reference an existing, non-deleted ScopeAdmin." A System Admin who owns a scope may also own its
  applications (FR-AP-03). `GET /api/persons/scope-admins` lists System Admins too when a System Admin calls it;
  a Scope Admin still sees Scope Admins only. The owner-validation messages name both roles. NFR-12 counts a
  System Admin owner like any other: deleting, hard-deleting, or erasing the last owner of a scope is refused
  whatever their role.
- Every dependency is on its latest stable release again: `Testcontainers.PostgreSql` 4.15.0 → 4.16.0 and
  `xunit.runner.visualstudio` 4.0.0 → 4.0.1 (both test-only), and the documentation site's Docsy theme 0.16.0 →
  0.18.0, which now needs Dart Sass (1.105.1 in the docs workflow) to build its stylesheets and takes the Mermaid
  settings in `docs/hugo.toml` under `params.docsy.plugins.mermaid`. The theme submodule now points at Docsy's new
  home, `github.com/docsy/docsy`. The HTTP API and the OpenAPI document are unchanged.
- The functional tests run against PostgreSQL 18 (`postgres:18-alpine`, was `postgres:16-alpine`), the major
  version the deployed environments run.

## [1.1.1] - 2026-10-09

### Fixed

- The health check moved to `GET /api/healthcheck` and `GET /api/healthcheck/detailed`. At the root it was
  unreachable from the web UI's host, which routes only `/api/` to the API, so heimdall-ui's health screen showed
  errors in every deployed environment. The root `/healthcheck` addresses still answer, for the container health
  check and yggdrasil's status page, but are no longer in the OpenAPI document.

## [1.1.0] - 2026-10-09

### Added

- `HEIMDALL_TRUSTED_PROXIES` lists the reverse proxies (addresses and CIDR networks) whose `X-Forwarded-For` and
  `X-Forwarded-Proto` headers are believed, one hop deep, so the rate limiter and the request log see the real
  caller. Unset, nothing is trusted and start-up warns.
- Every request's client IP address is logged, and kept with the application logs for 12 months. The Privacy
  Notice (now 1.2), the Data Retention Schedule and the Data Protection Document declare it.
- A Scope Admin can list scopes: `GET /api/scopes` returns the scopes they own, its total counting only those,
  with ownership read from the database. A System Admin still lists every scope; a User is still refused (`403`).

### Changed

- The credential-checking authenticated endpoints — `POST /api/auth/2fa/confirm`, `2fa/disable`,
  `2fa/recovery-codes/regenerate` and `erasure-request` — share the 10-a-minute rate limit the anonymous ones have,
  and an IPv6 caller is now counted by its `/64` rather than per address.
- A migration adds `two_factor_auth.challenge_id`. A 2FA challenge issued before the upgrade is refused after it, so
  a login in flight at deploy time has to sign in again.
- A migration adds `two_factor_auth.challenge_attempts` (integer, default `0`; additive, no table rewrite).
- `POST /api/auth/password-recovery` answers before it looks the address up: the lookup, the token and the email
  are done by a background worker, so the reset email arrives just after the response rather than before it. A
  restart drops recovery requests still queued (the person asks again), and a full queue (1,024) drops and logs.
- A login attempt is counted in `failed_login_attempts` while it is in flight, and cleared if the password was
  right, so every login now writes that counter.
- Every dependency is on its latest stable release, including `ArturRios.Util.WebApi` 5.1.0,
  `ArturRios.Data.Relational.Core` 5.0.0, `Mediator` 2.0.0, `Swashbuckle.AspNetCore` 10.3.0 and OpenTelemetry
  1.19. The HTTP API and the OpenAPI document are unchanged.
- Four deployment environments instead of three: `local` (Docker Desktop on Windows, by hand), and `development`,
  `homologation` and `production`, which share one VPS and are deployed by yggdrasil — `develop` to development,
  `release/x.y.z` to homologation, the release pull request to production. Development and homologation run on
  demand. The Development-in-WSL setup is gone. A new `docker/homologation.env.example` runs homologation as
  `Staging`; the development and production templates now describe the VPS (`PUBLIC_HOST`, `UI_HOST`, Traefik's
  Docker range in `HEIMDALL_TRUSTED_PROXIES`, one database and login per environment) and the local one points
  CORS and the e-mail links at the local heimdall-ui on `http://localhost:8081`. The e-mail templates' reset link
  is `/password-reset`, the route heimdall-ui serves. The docs page "Deploying with Docker" is now
  "Environments and deployment"; the old address redirects to it.

### Removed

- `scripts/deploy_wsl.py`, which deployed into a WSL distro for the retired Development-in-WSL environment.

### Fixed

- Login and password recovery resolve the live person when a logically deleted one still holds the same address,
  instead of refusing the live one until the deleted one is anonymised.
- A record under a restriction of processing is no longer anonymised, nor moved toward erasure when a blocked
  request clears (NFR-24).
- Re-applying erasures after a restore also removes the person's two-factor configuration, recovery and email codes,
  and reset and verification tokens, as the scheduled anonymisation does.
- An email code that authorizes a recovery-code regeneration is spent, as one that completes a login is.
- Restricted Scope Admins are withheld from the scope-owner and scope-admin listings, as restricted Users already
  were.
- A page number large enough to overflow the page offset answers `400` instead of `500`; the message now states
  the accepted range.
- The retention settings accept the lower bound of their documented ranges (1, 30 and 1 days, 1 minute).
- A restricted subject can reach the endpoints through which they exercise their own rights — data export, erasure
  request, restriction (answered `409`, already restricted) and lifting their own restriction — instead of `401`
  everywhere (NFR-24, UC-41, UC-44, UC-45). A suspended, not yet anonymised subject can export and restrict, as
  UC-41 and UC-44 say, and a repeated erasure request answers `409` rather than `401`. Every other endpoint still
  refuses them, and a restricted System Admin cannot lift anybody else's restriction.
- Validating a 2FA challenge honours the previous signing keys, as bearer tokens do, so a key rotation no longer
  voids challenges in flight.
- The OpenAPI document describes `GET /api/auth/2fa` and `POST /api/auth/data-export` with their own summaries; the
  two-factor status summary had been attached to the export.
- The OpenAPI document's `info.license` names the project's actual licence, "ArturRios.Heimdall — Proprietary
  License", instead of MIT, which it never was. Its description no longer says a 2FA challenge token works only at
  `POST /api/auth/2fa/verify`: it is never a bearer credential, and `POST /api/auth/2fa/challenge/resend` reads it
  from the request body too.

### Security

- A 2FA challenge token can be redeemed once (FR-2F-10). It stayed valid for its whole ten minutes, so whoever held
  a spent one could trade any further factor for another full token without the password. A newer login also
  replaces the previous challenge.
- A restricted identity can no longer authenticate through Google Sign-In or by completing a 2FA challenge issued
  before the restriction (NFR-24); both used to issue a full token.
- Changing a person's email retires their outstanding verification tokens, which could otherwise mark the new,
  unproven address verified.
- A Scope Admin removed as an owner of a scope can no longer read, update or delete the applications they still own
  in it.
- Two-factor email codes are hashed and checked under the process-wide Argon2id concurrency bound
  (`PasswordHashGate`), which they bypassed.
- The Mailgun library's own log lines, which wrote the recipient's address in the clear, are suppressed (NFR-22);
  Heimdall already logs every delivery outcome under a non-reversible reference.
- Password recovery takes the same time whether or not the address is registered (AF-12a). A registered address
  used to wait for the token insert and the Mailgun round trip before answering, which told an anonymous caller
  the address existed.
- Single-use items are spent once and budgets hold under concurrent requests (NFR-27): recovery codes, email codes,
  password-reset and verification tokens, the 2FA challenge and the TOTP time step are each spent by one
  conditional `UPDATE`, and the login lockout, the email-code guess limit and the code-reissue limit are charged
  before the comparison. Parallel requests could redeem one recovery code or token several times, trade one
  challenge for several tokens, and lose lockout increments so ten simultaneous wrong passwords never locked the
  account.
- A 2FA challenge allows five guesses with an authenticator-app code or a recovery code, then is retired, so further
  guessing needs the password again (FR-2F-17). Only the per-IP rate limit bounded them before.

## [1.0.0] - 2026-09-28

First release.

### Added

- Scope-based multi-tenancy: scopes, their owners, and the System Admin, Scope Admin and User roles.
- Person and application (non-human identity) management, each with logical and hard deletion and defined cascade
  rules.
- Scope-specific permissions, optionally folded into the JWT issued within the scope.
- Password login (JWT), password recovery, email verification, and email delivery through Mailgun, with a logging
  fallback when no credentials are configured.
- Two-factor authentication by authenticator app and/or email, with single-use recovery codes.
- Google Sign-In per scope, and administration of the scope's Google Users.
- LGPD and GDPR data subject rights: self-service export, erasure and restriction of processing, with the
  administrative counterparts.
- Data protection: a retention schedule, anonymisation of deleted identities, purging of expired single-use tokens,
  audit attributions cleared once due, bounded log retention with address redaction, the lawful basis and notice
  version recorded per identity, restore reconciliation against the erasure ledger, and security signal detection.
- Audit logging of write operations, rate limiting, liveness and detailed health checks, and Prometheus metrics on a
  private port.
- Deployment with Docker Compose against a host PostgreSQL, applying pending EF Core migrations at container
  start-up.

[Unreleased]: https://github.com/artur-rios/heimdall-api/compare/v9.0.0...HEAD
[9.0.0]: https://github.com/artur-rios/heimdall-api/compare/v8.5.1...v9.0.0
[8.5.1]: https://github.com/artur-rios/heimdall-api/compare/v8.5.0...v8.5.1
[8.5.0]: https://github.com/artur-rios/heimdall-api/compare/v8.4.0...v8.5.0
[8.4.0]: https://github.com/artur-rios/heimdall-api/compare/v8.3.0...v8.4.0
[8.3.0]: https://github.com/artur-rios/heimdall-api/compare/v8.2.0...v8.3.0
[8.2.0]: https://github.com/artur-rios/heimdall-api/compare/v8.1.0...v8.2.0
[8.1.0]: https://github.com/artur-rios/heimdall-api/compare/v8.0.0...v8.1.0
[8.0.0]: https://github.com/artur-rios/heimdall-api/compare/v7.1.0...v8.0.0
[7.1.0]: https://github.com/artur-rios/heimdall-api/compare/v7.0.0...v7.1.0
[7.0.0]: https://github.com/artur-rios/heimdall-api/compare/v6.0.0...v7.0.0
[6.0.0]: https://github.com/artur-rios/heimdall-api/compare/v5.0.0...v6.0.0
[5.0.0]: https://github.com/artur-rios/heimdall-api/compare/v4.3.0...v5.0.0
[4.3.0]: https://github.com/artur-rios/heimdall-api/compare/v4.2.0...v4.3.0
[4.2.0]: https://github.com/artur-rios/heimdall-api/compare/v4.1.0...v4.2.0
[4.1.0]: https://github.com/artur-rios/heimdall-api/compare/v4.0.1...v4.1.0
[4.0.1]: https://github.com/artur-rios/heimdall-api/compare/v4.0.0...v4.0.1
[4.0.0]: https://github.com/artur-rios/heimdall-api/compare/v3.0.0...v4.0.0
[3.0.0]: https://github.com/artur-rios/heimdall-api/compare/v2.0.0...v3.0.0
[2.0.0]: https://github.com/artur-rios/heimdall-api/compare/v1.7.0...v2.0.0
[1.7.0]: https://github.com/artur-rios/heimdall-api/compare/v1.6.0...v1.7.0
[1.6.0]: https://github.com/artur-rios/heimdall-api/compare/v1.5.0...v1.6.0
[1.5.0]: https://github.com/artur-rios/heimdall-api/compare/v1.4.0...v1.5.0
[1.4.0]: https://github.com/artur-rios/heimdall-api/compare/v1.3.0...v1.4.0
[1.3.0]: https://github.com/artur-rios/heimdall-api/compare/v1.2.0...v1.3.0
[1.2.0]: https://github.com/artur-rios/heimdall-api/compare/v1.1.1...v1.2.0
[1.1.1]: https://github.com/artur-rios/heimdall-api/compare/v1.1.0...v1.1.1
[1.1.0]: https://github.com/artur-rios/heimdall-api/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/artur-rios/heimdall-api/releases/tag/v1.0.0
