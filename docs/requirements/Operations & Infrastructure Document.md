---
title: "Operations & Infrastructure Document"
linkTitle: "Operations & Infrastructure Document"
weight: 70
slug: "operations-infrastructure-document"
description: "Hosting, the four environments, the technical foundation and the health-check feature."
---

# Operations & Infrastructure Document — Heimdall API

## 0. Hosting region

Personal data is stored in **Brazil**, and that is a constraint rather than an incidental fact: it
determines which transfer rules apply to everything leaving the deployment. Moving the region means
redoing the assessment in
[§7 of the Data Protection Document](Data%20Protection%20Document.md), because the outbound flows to
Mailgun and Google are measured from wherever the data sits.

Note also that Brazil holds no EU adequacy decision. If any tenant scope serves data subjects in the
EEA, hosting here is itself a restricted transfer under GDPR Chapter V — see §7.2 of that document,
which records this as a question the controller must answer rather than an assumption.

## 0.1 Encryption, backups, and restoring without undoing an erasure

NFR-25. This section states what the deployment must provide and what the API does about it. Two of
the three requirements are properties of the hosting rather than of this codebase, and are marked
accordingly: **the controller must confirm them** — they cannot be verified from the repository.

### Encryption at rest

| | |
| --- | --- |
| **Database volume** | ✅ **Confirmed by the controller, 10 September 2026** — the data is encrypted at rest on the server |
| **Backups** | ✅ **Confirmed, 10 September 2026** — encrypted client-side before upload, on a storage service that holds no key able to decrypt them |
| **Application-level** | ✅ Argon2id password hashes, encrypted TOTP secrets (NFR-16), hashed tokens and recovery codes |

The two rows were confirmed separately, and deliberately so: "encrypted on the server" establishes
the volume, and a backup written elsewhere is a different artefact with its own key management. A
regime that encrypts the live database while shipping plaintext dumps to object storage is common
enough to be worth ruling out rather than assuming away. Both are now confirmed.

The service was identified as **MEGA** on 10 September 2026, which settles the jurisdiction question
this section previously left open. It is answered below under *Where the backups actually are*, and
the transfer ground is recorded in
[§7.3 of the Data Protection Document](Data%20Protection%20Document.md).

The application-level protections are real and tested, and they are not a substitute. The threat
model's TB-3 covers what an attacker recovers from *stolen rows*, which presupposes the rows were
read; it says nothing about a disk or a snapshot leaving the building. Everything not listed in the
third row above — every name, every address, every audit entry — is stored in clear text within the
database and is protected only by whatever the volume beneath it provides.

### Encryption in transit

`UseHttpsRedirection` covers the inbound edge. The database connection is the other half, and the
API **warns at start-up** when the connection string does not require TLS.

Npgsql's default `SSL Mode` is `Prefer`, which silently falls back to an unencrypted connection when
the server does not offer TLS — so a deployment can be sending credentials and addresses in clear
text while looking correctly configured. Set `SSL Mode=Require`, `VerifyCA` or `VerifyFull` in
`HEIMDALL_DATA_CONNECTIONSTRING`.

It warns by default rather than refusing to start, and that is a departure from how this codebase
treats other security configuration — TH-23's email control fails start-up in Production. Failing by
default would take down a working deployment on upgrade over a setting the operator may not control
directly.

**Set `HEIMDALL_DATA_REQUIRE_TLS=true` to turn the warning into a refusal.** That is the right
setting once TLS is confirmed in place: from that point a connection string that does not ask for
encryption is a misconfiguration rather than a known state, and starting anyway would be starting in
the one condition the check exists to prevent. It is opt-in rather than the default only so that
enabling it is a decision somebody makes, not one that happens to them during an upgrade.

### The backup regime

| | | |
| --- | --- | --- |
| **Service** | MEGA — Mega Cloud Services Limited, Auckland, New Zealand | ✅ Confirmed 10 September 2026 |
| **Schedule** | Daily full backup | ✅ Confirmed 10 September 2026 |
| **Encryption** | Client-side, zero-knowledge — MEGA holds no key that decrypts the contents | ✅ Confirmed 10 September 2026 |
| **Retention** | 35 days | ✅ Confirmed 10 September 2026 |
| **Location** | Europe, or a country the European Commission has ruled adequate under GDPR Art. 45. Never the United States | ✅ Per MEGA's policy — but ⚠️ the individual facility is not selectable, see below |
| **Restore testing** | Quarterly, including the reconciliation step below | ⚠️ Proposed |

**Why 35 days**, since the figure is a decision rather than a default. The backup worth having is
usually the one from *before* the problem was noticed, and silent corruption is typically found days
or weeks late — so a short window can mean every copy held is already spoiled. Below 30 days,
recovery is capped at under a month. Above it, a backup can outlive the 30-day erasure deadline,
which is what makes the restore reconciliation below **mandatory rather than optional**. Thirty-five
clears the deadline with margin, at a cost already paid: the reconciliation is built and tested.

**One row remains.** **Restore testing** is what turns the reconciliation below from a procedure
into a capability. A restore that has never been run is a hypothesis, and the reconciliation step
that follows it has never had a real restore to reconcile.

35 days is chosen against the erasure deadline rather than against recovery convenience: it is
longer than the 30 days §4 of the retention schedule allows an erasure to take, which is what makes
the reconciliation step below **mandatory rather than optional**. A regime keeping backups for less
than 30 days would not need it — but would also cap disaster recovery at under a month, which for
most operators is unacceptable.

### Where the backups actually are

The backups leave Brazil. That is an international transfer of **every category in §3 at once** —
the whole database, not the single address the email flow sends — so it needs a ground of its own,
which [§7.3 of the Data Protection Document](Data%20Protection%20Document.md) records. What follows
is the factual basis that section rests on.

**MEGA's stated position.** Files are held *"in secure facilities in Europe or in countries (such as
New Zealand) that the European Commission has determined to have an adequate level of protection
under Article 45 of the GDPR, depending where you are based"*, and *"none of your files are stored
in, or made available from, the United States of America"*. New Zealand's adequacy is Commission
Implementing Decision 2013/65/EU, confirmed still in force in the Commission's January 2024 review
of all eleven pre-GDPR decisions.

**Three caveats, none of which is glossed here.**

1. **The facility is not selectable.** MEGA offers no region setting: "depending where you are
   based" is its own routing decision, not the account holder's. So the destination is a *set* of
   jurisdictions, not one that can be named — which is why the Location row above is marked
   confirmed for the policy and not for the facility. The transfer ground in §7.3 is written to hold
   for any member of that set rather than for a particular country, because pinning one is not
   something this deployment can do.
2. **Adequacy under Art. 45 is a GDPR finding, and the LGPD has no equivalent list.** The ANPD has
   published no adequacy decision for any country, so LGPD Art. 33 I is unavailable here no matter
   how many European Commission decisions apply. The LGPD ground is a different one, and §7.3 says
   which.
3. **Ownership is not location.** MEGA is New Zealand-incorporated and majority-held by a Hong
   Kong-registered company. That does not move the data, and it is recorded because a control
   question is worth writing down even when the answer does not change the analysis.

**What actually carries the weight is the encryption, not the geography.** The backup is encrypted
on this side before MEGA receives it, and MEGA holds no key that decrypts it. That is precisely EDPB
Recommendations 01/2020 Use Case 1 — encrypted storage in a third country, for backup, where the
data is never needed in the clear at the destination and the keys stay with the exporter — which the
EDPB accepts as an effective supplementary measure. It is what makes the unpinnable facility
tolerable: an adverse jurisdiction reaching the copy reaches ciphertext.

> **This makes the MEGA account credentials a control on the whole database.** The encryption
> argument above holds only while the keys do, and MEGA derives them from the account password.
> Somebody who obtains that password obtains every backup in readable form — the one path by which a
> full copy of the database becomes legible to an outsider. **The account must carry a unique
> password and two-factor authentication**, and it belongs in the same custody as the production
> database credentials rather than in a personal password manager.

**What MEGA can see regardless.** File sizes, upload timestamps, and the account's IP addresses are
visible to the service whatever the contents are encrypted with. That is unremarkable for backups —
but it means **backup filenames must not carry personal data**. `heimdall-2026-09-10.dump` is fine;
a filename naming a tenant or a person is a disclosure that the encryption does not cover.

### Restoring without undoing an erasure

> An erasure that the next restore silently undoes is not an erasure.

Backups are full copies and are never edited — editing one destroys the integrity that is its whole
purpose. So a restore reinstates whatever the database held when the backup was taken, erased people
included, and the runbook has to put them back.

**Two cases, and only one needs a human.**

Where the backup was taken **after** the subject asked, the restored row still carries its deletion
and its deadline, and NFR-20's scheduled pass completes the erasure again by itself. Nothing is
required.

Where the backup **predates the request**, the row comes back with no trace of the request ever
having been made. Nothing inside the database knows to act, because the evidence was rolled back
along with everything else. This is the case the reconciliation exists for.

**The erasure ledger.** Every run of the anonymisation pass logs the public identifiers it
anonymised. That line is the ledger, and it works precisely because the logs are outside the
database and a restore cannot roll them back. The identifiers are safe to keep and to ship off the
host: a `PublicId` whose identity has been anonymised resolves to nobody, so it is not personal
data.

**The runbook step.** After any restore:

1. Collect the anonymised identifiers from the logs, covering the period from the backup's timestamp
   to now.
2. `POST /api/auth/erasure-reconciliation` with that list, as a System Admin.
3. Check the response: `anonymised` is what the restore had brought back, `alreadyAnonymised` is
   what it had not, and `notFound` is the ordinary case for most of the ledger.
4. Record the run. The reconciliation is itself audited.

The step is safe to repeat — running it twice anonymises nothing extra — and it **refuses an empty
list**, because a reconciliation with nothing to reconcile almost always means the ledger was not
loaded, and reporting success there would let a restore be signed off with erased people back in the
database.

## 0.2 Environments

The API runs in four environments. Three of them share one Ubuntu VPS — one Docker engine, one
PostgreSQL instance — and are deployed by [yggdrasil](https://github.com/artur-rios/yggdrasil)'s
Jenkins; the fourth is the developer's own machine. `example.com` stands for the real domain.

| Environment | Where | Deployed by | `ASPNETCORE_ENVIRONMENT` | Public hosts | Database |
| ------ | ------ | ------ | ------ | ------ | ------ |
| `local` | The developer's Windows machine, Docker Desktop | By hand: `docker compose --env-file docker/local.env up -d --build` | `Development` | `http://localhost:8080` | `heimdall_local`, PostgreSQL on Windows |
| `development` | The VPS, on demand (started only when used) | Jenkins, on every push to `develop`; a stopped environment stays stopped, and `scripts/ygg.sh env start development` on the VPS turns it on | `Development` | `heimdall-api-dev.example.com`; `/api/` under `heimdall-dev.example.com` | `heimdall_development`, PostgreSQL on the VPS |
| `homologation` | The VPS, on demand | Jenkins, on every push of a `release/x.y.z` branch | `Staging` | `heimdall-api-hml.example.com`; `/api/` under `heimdall-hml.example.com` | `heimdall_homologation`, PostgreSQL on the VPS |
| `production` | The VPS, always on | Jenkins, on a green `release/x.y.z → main` pull request, which it then merges and tags | `Production` | `heimdall-api.example.com`; `/api/` under `heimdall.example.com` | `heimdall`, PostgreSQL on the VPS |

Each environment has its own database **and its own database login**, its own token signing key
and its own master user, so nothing issued or stored in one is accepted or readable in another. The
env files of the three VPS environments are kept on the VPS (`/etc/yggdrasil/<environment>/`), filled
in from the repository's `docker/<environment>.env.example` templates.

**Development and homologation hold no real personal data.** Development and homologation run without real email delivery, so the
API logs verification tokens, reset tokens, 2FA codes and registration invitation codes instead of
sending them, and EF Core logs parameter values outside Production — which is what TH-23 in the
[Threat Model Document](Threat%20Model%20Document.md) accepts for non-production deployments, on the
condition that no real person's data is in them. They are tested with made-up people, and production
data is never copied into them. Because both serve public hosts, the API runs there with EF Core's
parameter logging and the developer exception page off (NFR-28), unless the env file sets
`HEIMDALL_ALLOW_SENSITIVE_DIAGNOSTICS=true`; the templates leave it empty.

**Invitation links are set per environment.** A registration invitation email (FR-RI-14) carries its
code and, when a base link is configured, a link with the code in it. Two optional variables give the
bases, each the sign-up page of the environment's own front end:

| Variable | Where the link points |
| --- | --- |
| `HEIMDALL_REGISTRATION_INVITATION_URL` | A scope invitation's sign-up page, when the scope sets no `RegistrationInvitationUrl` of its own (FR-SR-10). The link appends `?code=<code>&scope=<scopeId>` |
| `HEIMDALL_ADMIN_INVITATION_URL` | heimdall-ui's System Admin sign-up page, for Heimdall's System Admin invitations. The link appends `?code=<code>` |
| `HEIMDALL_CUSTOMER_INVITATION_URL` | heimdall-ui's customer sign-up page (`/customer-sign-up`), for Heimdall's customer invitations (FR-RI-25). The link appends `?code=<code>` |

**The waiting list needs its link.** `HEIMDALL_WAITING_LIST_URL` is heimdall-ui's waiting-list base,
for example `https://heimdall.example/waiting-list`; the confirmation email (FR-WL-01) links
`<base>/confirm?token=<token>` and `<base>/leave?token=<token>`. Unlike the invitation links, it is
not optional for the feature: a confirmation has no code to type, so while it is empty the join endpoint
answers `503 Service Unavailable` — "The waiting list isn't open." — and stores nothing. A public host in
it makes the instance public for NFR-28, as the other links do.

Left empty, the email carries the code alone, which still works: the invitee types it into the
sign-up page. Like the verification and reset links, a public host in either makes the instance
public for NFR-28. Heimdall's own registration mode starts `InviteOnly` on a new database (FR-RI-06),
so `HEIMDALL_ADMIN_INVITATION_URL` is worth setting wherever System Admins will be invited, and
`HEIMDALL_CUSTOMER_INVITATION_URL` wherever customers will be.

**Deploying registration invitations (migration `20261202041522_AddRegistrationInvitations`).** The
migration maps each scope's self-registration flag to a mode, and a scope whose self-registration was
off while Google sign-in was on becomes `InviteOnly`: from the deploy, a new Google sign-up there needs
an invitation code, while its existing Google Users keep signing in. Check each scope's mode after
deploying (heimdall-ui's sign-in settings, or `GET /api/auth/registration-mode?scopeId=`): Fortuna's new
Google sign-ups need a code until fortuna-api and fortuna-ui pass one. Rolling the migration back
turns such a scope into self-registration off with Google on, which under the old model lets anyone
with a Google account sign up to it; turn the scope's Google sign-in off first if that matters.

**Sending invitations is serial.** A send (UC-64) mails its addresses one after another inside the
request, so a Hermes that hangs keeps the request open — each email up to the Hermes client's
25-second timeout. The wait is bounded by the 50-address cap, and how many such requests one actor
makes — a person, or an application with its own token (FR-AP-18), each counted on its own — by the
account-creation rate limit (thirty a minute).

The supported database setup gives each environment an owner role of its own for the migrations
(`HEIMDALL_MIGRATIONS_CONNECTIONSTRING`) and an API login that owns nothing and has only the row
privileges it needs (NFR-29, Threat Model TH-18). `scripts/sql` holds the scripts that set it up,
for a new environment and for one whose database the API's login owns, and the check an operator
runs as that login; the operations guide, "Database roles", gives the order. The operator applies
them, and until then an environment runs as one login, as before.

The step-by-step setup of each environment is on the documentation site, under
[Environments and deployment](https://docs.artur-rios.tech/heimdall-docs/docs/installation/environments-and-deployment/).

## 0.3 Payments through a provider

Customers pay for a plan through a **payment provider** (FR-BI-13 to FR-BI-19, UC-76 to UC-79): **Moneta**, the
owner's own billing system, which charges cards through the owner's Stripe account. The owner is the seller;
Stripe processes the card data for the owner. Heimdall reaches Moneta through `ArturRios.Billing`'s
provider-neutral port and the `ArturRios.Billing.Moneta` package, chosen by configuration, so replacing it later
is a bounded piece of work (see *Changing the payment provider*, below).

**Moneta decides everything about payment.** It renews each period, retries a failed renewal on days 1, 3 and 7
and emails the customer, suspends a subscription whose bill is still unpaid 14 days after its due date (or after a
lost dispute), and cancels it when the seller's suspension period ends (30 days by default, 1 to 90, set in
Moneta). Heimdall follows its events (FR-BI-17): a failed renewal makes the account `PastDue` without a grace
period, Moneta's suspension makes it `Suspended` with no deletion date, and Moneta's cancellation of a suspended
subscription starts Heimdall's deletion countdown (`HEIMDALL_BILLING_DELETION_DAYS`). At Moneta's defaults, an
unpaid renewal suspends the account on day 14, Moneta cancels on day 44 and the scopes are deleted on day 134.
Heimdall's own grace period applies only when a subscription ends while the account is in force (the customer
canceled) and when a free grant ends.

### The variables

Billing is off until `HEIMDALL_BILLING_PROVIDER` names a provider. Off, the customer endpoints and the
webhook answer `503 Service Unavailable`, and `GET /api/plans` answers the plans' limits with empty price lists;
the rest of Heimdall is unaffected. Development and homologation use homologation Moneta (`moneta-api-hml`), whose
seller is connected to Stripe's **test mode**; production uses production Moneta and the owner's **live** Stripe
account. Their values differ, so each environment's env file holds its own.

| Variable | Required | Meaning |
| --- | --- | --- |
| `HEIMDALL_BILLING_PROVIDER` | No | Empty turns billing off; `moneta` selects Moneta. Any other value fails startup (`fake` is accepted only in tests) |
| `HEIMDALL_BILLING_GRACE_DAYS` | No | Days a `PastDue` account's grace period lasts, when a subscription ends or a free grant ends (FR-BI-17, FR-BI-24); a failed payment has none. Default 14. Provider-neutral |
| `HEIMDALL_BILLING_DELETION_DAYS` | No | Days a `Suspended` account with a deletion date has before every scope it pays for is deleted (FR-BI-17, FR-BI-21, FR-BI-23). Default 90. A whole number from 1 to 365; any other value fails startup, as an invalid `HEIMDALL_BILLING_GRACE_DAYS` does. Provider-neutral, and read whether billing is on or off |
| `HEIMDALL_MONETA_BASE_URL` | With `moneta` | Moneta's API address, for example `https://moneta-api-hml.techcraftsmen.net` |
| `HEIMDALL_MONETA_API_KEY` | With `moneta` | The Heimdall integration's API key (`mk_…`). A secret |
| `HEIMDALL_MONETA_WEBHOOK_SECRET` | With `moneta` | The integration's webhook signing secret (`whsec_…`), which verifies each event and keys the checkout's reference proof. A secret |
| `HEIMDALL_MONETA_PRICE_IDS` | With `moneta` | Moneta's price identifiers, as `code:monthlyPriceId:yearlyPriceId` entries separated by commas: `starter:<m>:<y>,growth:<m>:<y>,scale:<m>:<y>`. Every seeded plan code must appear exactly once, and no price identifier twice; startup fails otherwise |
| `HEIMDALL_MONETA_SUCCESS_URL` | With `moneta` | Where Moneta sends the customer once paid: heimdall-ui's `/billing?checkout=completed` |
| `HEIMDALL_MONETA_CANCEL_URL` | With `moneta` | Where Moneta sends a customer who leaves the checkout: heimdall-ui's `/billing` |
| `HEIMDALL_MONETA_RETURN_URL` | No | Where Moneta's customer area links back to: heimdall-ui's `/billing` |

With `moneta`, startup fails naming each required variable that is missing or malformed. The API key and the
webhook secret are never logged, never returned and never written to the database. The package's request logs
carry only the request's templated path, its status and Moneta's error code.

heimdall-ui needs no billing setting: it opens the addresses the API answers, and learns whether billing is on
from the API.

### What the owner sets up in Moneta

Once for homologation, and again in production when it goes live. In the Moneta seller (the one seller that bills
Heimdall, Mosaic and Fortuna):

1. **Payment account.** The seller's Stripe account is connected (test mode in homologation, live in production),
   with its notification address registered at Stripe.
2. **Catalogue.** In Moneta's **Catalogue** (not Stripe's), three products, `Starter`, `Growth` and `Scale`, each with
   a monthly and a yearly recurring price, in BRL and USD. The amounts live only in Moneta: Heimdall reads them
   (FR-BI-13). Read the six price identifiers with
   `curl -s -H "Authorization: Bearer <key>" <base url>/api/v1/products | jq`, once the key below exists.
3. **Integration.** An integration named **Heimdall**: copy its API key, and set its webhook endpoint to
   `https://<api host>/api/billing/moneta/webhook` (homologation:
   `https://heimdall-api-hml.techcraftsmen.net/api/billing/moneta/webhook`); copy its signing secret.
4. **Suspension period.** In the seller's settings, the suspension period (30 days by default) decides how long a
   suspended customer has to pay before Moneta cancels and Heimdall's deletion countdown starts.

Then, on the Application Server, as the `ygg` user, set the variables of the environment. `ygg vars set
heimdall-api@<env> KEY=value` stores one; `KEY=-` asks for the value typed hidden, which is how the two secrets
are set so that they never appear on a command line or in a shell's history. For homologation:

```bash
ygg vars set heimdall-api@homologation HEIMDALL_BILLING_PROVIDER=moneta
ygg vars set heimdall-api@homologation HEIMDALL_MONETA_BASE_URL=https://moneta-api-hml.techcraftsmen.net
ygg vars set heimdall-api@homologation HEIMDALL_MONETA_API_KEY=-
ygg vars set heimdall-api@homologation HEIMDALL_MONETA_WEBHOOK_SECRET=-
ygg vars set heimdall-api@homologation HEIMDALL_MONETA_PRICE_IDS=starter:<m>:<y>,growth:<m>:<y>,scale:<m>:<y>
ygg vars set heimdall-api@homologation HEIMDALL_MONETA_SUCCESS_URL=https://heimdall-hml.techcraftsmen.net/billing?checkout=completed
ygg vars set heimdall-api@homologation HEIMDALL_MONETA_CANCEL_URL=https://heimdall-hml.techcraftsmen.net/billing
ygg vars set heimdall-api@homologation HEIMDALL_MONETA_RETURN_URL=https://heimdall-hml.techcraftsmen.net/billing
```

Production takes `heimdall-api@production`, production Moneta's address, its integration's key, secret and price
identifiers, and production's heimdall-ui addresses. The variables take effect at the next deploy.

**Checking it.** Start a checkout in homologation with a Stripe test card, and watch the account become `Active`
once the subscription event arrives. An endpoint Heimdall cannot verify shows in Moneta's delivery log as a `401`,
and in Heimdall's log as an invalid signature, which usually means the wrong secret for that environment; a `404`
means the endpoint's path is wrong.

### The customer-billing pass

`CustomerBillingService` is a scheduled pass, named `customer-billing` in its metrics and its failure log, like
the anonymisation pass. It runs every hour, the first time one hour after start, and does everything that depends
on time (FR-BI-20). It never calls the payment provider:

- an ended free grant starts its grace period (FR-BI-24);
- an account whose grace period has ended (an ended subscription or an ended grant) is suspended (FR-BI-21); an
  account billed for no scope returns to `NoPlan` instead;
- an account whose deletion date has come has every scope it pays for hard-deleted (FR-BI-23);
- the account holder is emailed at each step, once (`CustomerNotice`), and when the plan's users are used up
  (`PlanFull`). The `Suspended` email goes once the account has a deletion date: at the pass's own suspension, or
  after Moneta cancels a subscription it had suspended. A failed payment and Moneta's suspension are emailed by
  Moneta, not by Heimdall.

**With billing off it holds every account.** The pass is scheduled whether billing is on or off, but while
`HEIMDALL_BILLING_PROVIDER` is empty a run does nothing at all: the customer can't pay (the checkout answers
`503`), so a grace email would ask the impossible and a deletion couldn't be prevented. No grant ends, no grace
starts or ends, nothing is suspended or deleted, and no email goes out, until a provider is configured; the
startup line ends "billing is off, so it holds every account until a provider is configured". The dates are not
moved: one that passed while billing was off is acted on at the first run after it is turned back on, so a grace
period that ended suspends its account at once, and a deletion date that came deletes its scopes at once. Before
turning billing on, list the `PastDue` and `Suspended` accounts and those whose free grant has ended (UC-81), and
grant time (UC-80) to those that should have it. While billing is off the webhook answers `503`, and Moneta retries an event
for at most three days before marking it failed: an event that failed meanwhile — a payment that would restore an
account, a cancellation — is lost to Heimdall until it is sent again. So, right after turning billing back on, resend
the failed events from Moneta's event list (its resend action, FR-EV-11 in Moneta's requirements); an event older than
one already applied is recorded, not applied, so resending more than needed is harmless. While billing is off a grant isn't refused for a subscription the
account still has: it is granted, keeps the subscription's id, and logs the Warning below. The grant holds once
billing is back on: a *past due* or *suspended* event for that subscription is recorded, not applied, while the
grant is in force (FR-BI-17). Cancel the subscription in Moneta anyway, so the customer isn't charged on a free
plan.

When the deletion step deletes an account's scopes, it logs at Information the account and the public ids of
the scopes it deleted (no names, no emails), for the record of what went.

Each step takes at most 100 accounts per run, oldest first, so a backlog is worked off over a few hours. A run
that finds nothing logs nothing. Each account is handled alone: one that fails is retried by the next run and
does not hold up the others. Two instances running at once do no step twice. Nothing is deleted by this pass
without the account having a deletion date that has come, and the account is read again under its lock first, so
a customer who pays, or is granted a plan, during the run is not touched. A run that could not finish a step logs
at Error a line starting `SCHEDULED_PASS_FAILED customer-billing`; alert on the marker, not on the prose.

| What you see | What it means | What to do |
| --- | --- | --- |
| A suspended customer asks for their account back without paying, or the owner agrees to give them time | Nothing in Heimdall lifts a suspension but paying or a grant | While Moneta still holds the subscription (no deletion date yet), the customer pays the overdue bill in Moneta's customer area (Manage billing) and is restored at once. Otherwise, as a System Admin, grant the account a free plan (UC-80, `PUT /api/customer-accounts/{accountId}/complimentary`, with an end date if it is to be temporary): that makes it `Active` at once, clears the suspension and any deletion date, and serves every scope again; when the grant ends, a new grace period starts (FR-BI-24). A grant over a subscription Moneta still holds is refused (FR-BI-09): cancel it in Moneta first |
| A customer lost a dispute (chargeback) and is suspended | Moneta suspends the subscription after a lost dispute; there may be no bill to pay, and a new checkout is refused while Moneta holds it | Decide case by case. To let them start over, cancel the subscription in Moneta: the account's deletion countdown starts, and the customer may check out again at once, which restores it |
| A suspended customer's scopes were deleted and they want them back | The deletion is a hard deletion (FR-BI-23); Heimdall holds no copy except backups | Restoring from a backup restores every customer's data to that day and is the owner's decision, not a runbook step; see *Restoring without undoing an erasure*, above |
| Warning `Account … was granted a free plan while its subscription <id> is held at <provider>, which Heimdall can't reach (billing is off, or that provider isn't configured): it is not canceled here, and the operator cancels it there.`, or `A <provider> event … says subscription <id> is past due, and account … is on a free plan: recorded, not applied; the operator cancels the subscription at the provider.` | A System Admin granted a free plan (UC-80) to an account whose subscription Heimdall can't reach — at a retired provider, or any while billing is off (FR-BI-18, FR-BI-09) — or, once billing is back on, Moneta says that subscription is past due or suspended while the grant is in force (FR-BI-17). The subscription may still be charging the customer; the grant keeps its id on the account, and the grant stands | Cancel subscription `<id>` in that provider |

### Billing warnings and what to do

Billing logs a Warning (an Error for a rejected checkout) whenever something needs the operator's eye. None of
them carries a secret or a body. They name the provider, the event's identifier and type, and the account's public
identifier, never a customer's identifier. Find the event in Moneta's seller area (the integration's deliveries, by
its event identifier) to reach its subscription and customer. Where the table says to cancel or refund, do it in
Moneta; the subscription's own cancellation event then reaches Heimdall and the next pass of anything waiting on it
(deletion, anonymisation) goes ahead.

Moneta delivers every event of the seller to each of its integrations, so Heimdall also receives Mosaic's and
Fortuna's. They carry no reference Heimdall can verify and a price it does not know: they are recorded with no
account and logged at **Debug** only, and need nothing.

| What you see | What it means | What to do |
| --- | --- | --- |
| `… event … names no known account: recorded without one.` (AF-79j) | A subscription on one of Heimdall's prices that Heimdall can attach to no account: a checkout whose reference proof was missing or wrong (someone's own checkout naming an account that isn't theirs), or one opened before the webhook secret was rotated | Find the customer in Moneta. If they paid for Heimdall and have an account, that account still remembers the paid checkout and refuses every new one ("Your payment is being confirmed…", AF-76j), and no later event of that subscription will reach it. Free it as *A customer stuck on "Your payment is being confirmed"* says, below: refund and cancel in Moneta, then **Forget pending checkout**, then the customer checks out again |
| `The payment provider refused to read the checkout <id> a System Admin asked to forget: <code>.` | A System Admin's **Forget pending checkout** (UC-84) found Moneta unwilling to say where the checkout stands, so it was kept and answered `503` (AF-84f) | Check the checkout in Moneta. If Moneta no longer knows it (a `not found` code), see the last step of *A customer stuck on "Your payment is being confirmed"* |
| `… names a subscription other than account …'s: recorded, not applied.` (AF-79g) | A second subscription for an account that already has one: stacked, or another account's | Cancel the extra subscription in Moneta and refund it |
| `… names a subscription another account holds, not account …'s: recorded, not applied.` (AF-79g) | The event names one account but its subscription belongs to another | Compare the two accounts with Moneta's subscription and customer; cancel and refund the one that is wrong |
| `… names a plan its settings don't know, for account …: recorded, not applied.` (AF-79h) | A first subscription on a price missing from `HEIMDALL_MONETA_PRICE_IDS`: the customer paid, but the account was not activated | Fix `HEIMDALL_MONETA_PRICE_IDS`, then move the subscription to a configured price in Moneta, which sends an event that applies; or cancel and refund it |
| `… names a price its settings don't have, for account …: applied on the account's current plan and cycle.` (AF-79h) | The account's own subscription is on a price no longer configured (a price change left it there) | Nothing, unless the plan should change: then change the subscription's price in Moneta |
| `… is not an active subscription, and account … is suspended: recorded, not applied.` (FR-BI-17) | An event other than *active* for a suspended account's subscription, such as a late *past due* | Usually nothing. If the account and Moneta disagree, change nothing by hand: the next event of that subscription settles it |
| `… is older than the newest applied to account …: recorded, not applied.` (AF-79f) | Moneta delivered events out of order | Usually nothing. If the account's status disagrees with the subscription's in Moneta, any change to the subscription sends a new event that settles it |
| `… persons past their retention window are not anonymised: their customer account still has a subscription (oldest: …)`, the pass's summary `… persons held by a live subscription`, or `Anonymising person … is skipped: …` (a subscription that landed during the run) / `Suspending person … for their erasure is skipped: …` | A person due for deletion or erasure still pays (FR-BI-18) | Cancel the subscription in Moneta (refund the unused period as your policy says); the next pass proceeds |
| `The payment provider rejected a checkout for plan … (…): <code>.` (**Error**) | Moneta refused to create a checkout: a configuration problem, and every customer's checkout answers `503` until it is fixed | Read the code (`billing.unknown_plan`, a price id that isn't the integration's seller's, an inactive price) and fix the settings or the Catalogue |
| `The payment provider refused to read the previous checkout: <code>.` / `… to cancel the previous checkout: <code>.` | Before a new checkout, Moneta would not say where the account's last one stands, or would not cancel it (AF-76f, AF-76g) | Nothing if it passes; the customer is told to try again later. If it repeats, check the checkout in Moneta |
| `A checkout created while account … changed could not be canceled: …` | Two checkouts raced, or a subscription arrived mid-checkout (AF-76k), and Moneta would not cancel the losing checkout. Its address was never given out | Nothing: it expires unpaid |
| `The payment provider refused a change to plan … (…): <code>.` | Moneta refused a plan change, most often over the customer's payment method; the customer was told to check it | Nothing, unless it repeats for many customers: then check the prices in the Catalogue |
| `The payment provider refused a portal session: <code>.` | Moneta refused to open the customer area | Check that the customer exists in this Moneta environment (homologation and production are separate) |
| Lines of the `ArturRios.Billing.Moneta` category | The detail behind the lines above, with the templated path and status; a 5xx, a timeout or an unreachable Moneta answers the customer `503` | Check Moneta's health (`<base url>/health`) |
| `A … webhook request was refused: its signature is invalid.` | A request with a wrong, stale or missing signature (AF-79c); nothing recorded | If Moneta's delivery log shows `401`s, the integration's secret and `HEIMDALL_MONETA_WEBHOOK_SECRET` disagree: set the variable again |
| `A … webhook request was authentic but its event couldn't be read.` | Moneta sent a body Heimdall cannot read (AF-79d) | Report it as a defect of `ArturRios.Billing.Moneta` |

**Rotating the webhook secret.** Heimdall's checkout carries a reference proof keyed by
`HEIMDALL_MONETA_WEBHOOK_SECRET` (FR-BI-17), so a new secret changes every proof. A checkout opened before the new
value is deployed and paid after it arrives with a proof the new secret does not verify: the subscription is
recorded with no account and the customer's account is not activated (the first row of the table), and the account
keeps refusing new checkouts, since the checkout it remembers stays paid. Rotate when few checkouts are open — a quiet
hour — and watch for that Warning for the rest of the day; each one found is a paying customer to free as the next
section says: refund and cancel in Moneta, then **Forget pending checkout**, then they check out again. Events Moneta signs while its secret and the variable disagree are
answered `401`; Moneta retries undelivered events, so set the variable as soon as the integration's secret changes.

### A customer stuck on "Your payment is being confirmed"

**Subscribe** answers `409` "Your payment is being confirmed. Check Billing again in a few minutes." (AF-76j) while the
account remembers a checkout Moneta says is paid or processing, until that subscription's event is applied. When the
event can never be applied — its reference proof fails, because the checkout was opened before the webhook secret was
rotated (AF-79j, the first row of the warnings table) — the customer is stuck: refunding doesn't help, and nor does
canceling, since the cancellation's event can't be matched to the account either. Give it a few minutes first: an
event Moneta is still retrying settles it on its own.

1. **Find the payment in Moneta.** In heimdall-ui, **System settings → Customer accounts** shows the account with
   "Checkout pending since <date>". Find the customer in Moneta's seller area by the holder's email and the date, and
   check that the subscription the checkout created reached no Heimdall account (the AF-79j Warning names the event).
2. **Refund the payment and cancel its subscription in Moneta.** Do this first: Heimdall can't reach that
   subscription, and forgetting the checkout while it is live leaves the customer paying for it beside the plan they
   check out next.
3. **Forget the pending checkout.** On the account's row, **Forget pending checkout** (UC-84,
   `DELETE /api/customer-accounts/{accountId}/pending-checkout`, a System Admin's). Heimdall asks Moneta where the
   checkout stands and forgets it only when nothing more can be paid through it; an open checkout, or one whose
   payment is processing, is kept (`409`), and the customer's next checkout settles an open one anyway. The audit
   trail records the System Admin's request and `PendingCheckoutForgotten:<checkoutId>`, and the API logs the account
   and the checkout at Information.
4. **Ask the customer to subscribe again from Billing.**

If Moneta refuses to read the checkout (`503`, with the Warning `The payment provider refused to read the checkout …`
naming a `not found` code), Moneta no longer knows it — an environment reset, a test-mode checkout — and Heimdall won't
guess that it can't be paid. The only way out is the database, by hand, as the schema owner: clear
`pending_checkout_id`, `pending_checkout_provider` and `pending_checkout_at` on that account's `customer_account` row,
and nothing else.

### Erasing a customer in Moneta

Moneta keeps a customer, under their email, after Heimdall has let the person go: their account is deleted, or left
holderless, so nothing in Heimdall links the person to that customer any more. A Heimdall account that later verifies the same address joins that customer at its first checkout,
because Moneta matches the email the app gives (FR-CK-36). That is right when it is the same person. When the mailbox
has changed hands (an address its email service recycled, or a work address given to someone else), the new holder
would see the old one's bills, receipts with their CPF or CNPJ, and subscriptions (Threat Model TH-72). Erasing the
Moneta customer closes that.

**When:** a person asks to be erased (UC-42), or an account is deleted for good (UC-10), and the account paid through
Moneta.

1. **Wait for the subscription to end.** Heimdall refuses the deletion or erasure while the account has a
   subscription (FR-BI-18). The person cancels it in the customer area, or you cancel it in Moneta.
2. **Find the customer in Moneta's seller area by the person's email**, as the request gave it. Once the person is gone,
   Heimdall can't point you to the customer.
3. **Check their other subscriptions.** Erasing a customer (FR-CU-06) cancels *all* of their subscriptions at once,
   to Mosaic and Fortuna as well as Heimdall, and removes their payment methods. If one is still live, don't erase:
   ask the person first, since they asked Heimdall, not the other app.
4. **Erase the customer's personal data** (Moneta's UC-41, `POST /api/sellers/{sellerId}/customers/{id}/erase`).
   A `409` while a payment of theirs is being confirmed: try again later.

Their bills, payments, refunds, receipts and invoice references stay in Moneta, with the data they carry, until their
retention period ends (FR-CU-07): they are records the seller must keep. Moneta sends `customer.deleted` to every
integration (FR-CU-08). Heimdall records it and applies nothing (AF-79i), so nothing more is needed.

### Changing the payment provider

The provider is replaceable, and every place a second provider touches is listed here:

1. **Its package.** A provider for `ArturRios.Billing` (as `ArturRios.Billing.Moneta` is), implementing
   `IBillingProvider`: checkout and its state and cancellation, plan change, the customer area, prices, and reading
   its own webhook into neutral events with a verified reference. Its `Name` is the `{provider}` segment of its
   webhook (`/api/billing/<provider>/webhook`) and what the accounts' `BillingProvider` holds.
2. **Its registration.** In `src/Presentation/ArturRios.Heimdall.WebApi/Registration/BillingRegistrationExtensions.cs`:
   its name in the list of known providers handed to `BillingOptions.From`, and the branch that calls its
   registration when `HEIMDALL_BILLING_PROVIDER` names it.
3. **The build.** Its package version in `Directory.Packages.props` and a `PackageReference` in
   `ArturRios.Heimdall.WebApi.csproj`.
4. **Its variables.** Every setting it reads goes in `docker-compose.yml` (under the API service's
   `environment`, or the container never sees it), in the template `src/Presentation/ArturRios.Heimdall.WebApi/Environments/.env`,
   as a commented placeholder in each `docker/*.env.example`, in `DeploymentVariablesTests.BillingVariables`, in the
   variables table above, and in yggdrasil's variables for each environment (`ygg vars set heimdall-api@<env> …`).
5. **The column limits its identifiers must fit.** `customer_account.billing_customer_id`,
   `billing_subscription_id` and `pending_checkout_id` hold 64 characters, `billing_provider`,
   `pending_checkout_provider` and `billing_event.provider` 32,
   `billing_event.provider_event_id` 128 and `billing_event.event_type` 64. An identifier that does not fit needs a
   migration first.
6. **heimdall-ui.** Nothing, as long as the provider's checkout and customer area are pages of their own that the
   API's answers point at.
7. **The existing subscriptions.** A subscription lives at the provider that took it; Heimdall can neither move
   it nor read it from another provider. Every account stores which provider gave its identifiers, so from the
   moment `HEIMDALL_BILLING_PROVIDER` names the new provider the old one's are ignored without any data step: the
   customer may check out again with the new provider (UC-76), the customer area answers "Your account has no
   payments yet." until they do, the account no longer reads as subscribed, and the old subscription no longer
   blocks the holder's deletion (FR-BI-18). But the old provider keeps charging, and its webhook now answers `404`,
   so Heimdall never sees those subscriptions end: **cancel every live subscription at the old provider** before
   the setting changes, or at that moment. The accounts holding the old provider's subscription are, through the
   read-only database access:

   ```sql
   SELECT public_id, billing_subscription_id
   FROM heimdall.customer_account
   WHERE billing_provider = '<old provider>' AND billing_subscription_id IS NOT NULL;
   ```

   Keep that list: it is the only record of which old subscriptions must end. Heimdall's billing events record each
   event's provider (FR-BI-17), so the history stays attributable.
8. **The legal texts.** The seller, the payment processor and the billing system are named in the
   [Privacy Notice](Privacy%20Notice.md) (a new version, which heimdall-ui then bundles with
   `tool/refresh_privacy_notice.dart`, and `LegalBasisRecorder`'s version with it), the
   [Data Processing Agreement](Data%20Processing%20Agreement.md), the
   [Data Protection Document](Data%20Protection%20Document.md), the
   [Data Protection Impact Assessment](Data%20Protection%20Impact%20Assessment.md) and the
   [Threat Model Document](Threat%20Model%20Document.md) (TB-6). heimdall-ui's own terms and refund policy name
   them too; its Operations document lists them.

## 0.4 A sign-up's audit entry that keeps its target

NFR-21, #404. The audit pass clears the target of an entry once the person or Google User it names is anonymised, is
hard-deleted with a tombstone, or the attribution period has passed
([Data Retention Schedule, §7](Data%20Retention%20Schedule%20Document.md)). One kind of entry falls outside all three.
This section is what an operator does about it: a count to run twice, and a repair to run only if the count finds
something.

**What it is.** Since 7.0.0 the audit entry of a first sign-in through Google (UC-25) names the Google User it created
as its target. Until #391 was fixed, a sign-up without an invitation code could be written in the instant a deletion
was removing its scope: after the hard delete of the scope (UC-05), or of the person who alone owned it when it was
billed (UC-10), had read the members it tombstones, and before it deleted the scope. The new Google User then went
with the scope by the foreign key's cascade, and no tombstone recorded its id. Nothing of that Google User is left but
the sign-up's own entry, and that entry keeps its target: no row and no tombstone says the id was a person's, so the
pass never selects it, and the database refuses to clear it, to write its tombstone late, and to give the id to a new
Google User ([Threat Model, §6.1](Threat%20Model%20Document.md)). The entry holds the id, the action and the time, and
nothing else about the person.

**Which deployments.** One that ran a version from 7.0.0 up to the release that carries #391's fix, and only if
somebody first signed in through Google in the instant their scope was deleted. None is expected. From that release
on the sign-up waits for the deletion, so no new one can appear.

**Count them.** Run this on the Application Server, in production's database and in homologation's: now, and once more
after the release carrying #391's fix is deployed there. After that second run it never needs running again. It only
reads (`audit_log`, `google_user`, `person` and `erased_subject`), and the API's own login may run it:

```sql
SELECT a.public_id, a.target_id, a.created_at
FROM heimdall.audit_log a
WHERE a.action = 'GoogleSignInCommand'
  AND a.target_id IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM heimdall.google_user g WHERE g.public_id = a.target_id)
  AND NOT EXISTS (SELECT 1 FROM heimdall.person p WHERE p.public_id = a.target_id)
  AND NOT EXISTS (SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = a.target_id)
ORDER BY a.created_at;
```

Expected: no rows. `action` has no index, so the query reads every entry that has a target, once. No rows both times
means there is nothing to do.

**If it returns rows: the one-time repair.** Only then, and only as the database's owner: the API's login is refused,
because it does not own the table. Read the rows first. Each should be a sign-up whose `created_at` falls in the
moment a scope was hard-deleted; the `HardDeleteScopeCommand` or `HardDeletePersonCommand` entry of the same instant
says which. Then run this, as it stands, in one session as the schema owner:

```sql
BEGIN;
ALTER TABLE heimdall.erased_subject DISABLE TRIGGER erased_subject_names_a_person;
INSERT INTO heimdall.erased_subject (public_id, kind)
SELECT DISTINCT a.target_id, 2
FROM heimdall.audit_log a
WHERE a.action = 'GoogleSignInCommand'
  AND a.target_id IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM heimdall.google_user g WHERE g.public_id = a.target_id)
  AND NOT EXISTS (SELECT 1 FROM heimdall.person p WHERE p.public_id = a.target_id)
  AND NOT EXISTS (SELECT 1 FROM heimdall.erased_subject e WHERE e.public_id = a.target_id)
  AND NOT EXISTS (SELECT 1 FROM heimdall.audit_log b
                  WHERE b.target_id = a.target_id AND b.action <> 'GoogleSignInCommand')
ON CONFLICT (public_id) DO NOTHING;
ALTER TABLE heimdall.erased_subject ENABLE TRIGGER erased_subject_names_a_person;
COMMIT;
```

It writes the tombstones the deletion did not write, as Google Users' (`kind` 2), with the tombstone table's guard,
`erased_subject_names_a_person`, switched off for that transaction only. The guard refuses a tombstone for an id that
nobody holds, which is exactly what these are. The audit trail and its triggers are not touched. If a statement fails,
the transaction is aborted and `COMMIT` rolls all of it back, the guard's state included. The audit pass does the rest
under the rule it always had: its next run (hourly unless `HEIMDALL_RETENTION_PURGE_INTERVAL_MINUTES` says otherwise)
clears those targets, as for any hard-deleted Google User, and its first run after the tombstones are a day old
removes them (Data Retention Schedule, §7.2).

The last condition, `NOT EXISTS (… b.action <> 'GoogleSignInCommand')`, leaves out an id that an entry of any other
action names too. A tombstone makes every target naming its id clearable, and the API's login may insert audit
entries. Somebody holding its credentials could plant a sign-up entry naming a hard-deleted scope's id and wait for
this repair to tombstone it: the pass would then forget which scope every entry about it was about. With the
condition a planted entry earns a tombstone only for an id nothing else names, and so clears nothing but itself. An
id the condition leaves out stays in the count: look at its entries before doing anything more about it.

**Check afterwards.** The guard is on again when this read-only query answers one row, `erased_subject_names_a_person`
with `O` (`D` would be off):

```sql
SELECT tgname, tgenabled
FROM pg_trigger
WHERE tgrelid = 'heimdall.erased_subject'::regclass AND NOT tgisinternal;
```

After the audit pass's next run the count query returns no rows, or only the rows the last condition left out.

## 1. Introduction

### 1.1 Purpose

This document captures **cross-cutting platform concerns** for the **Heimdall API** that fall outside the identity domain modeled in the [Vision Document](Vision%20Document.md), [System Requirements Document](System%20Requirements%20Document.md), and [Use Case Specification Document](Use%20Case%20Specification%20Document.md).

It covers two areas:

- The **technical foundation** — the project scaffolding, solution architecture, and initial data infrastructure the domain features are built on.
- **Health & monitoring** — the operational endpoints used to observe that the API and its dependencies are up, and the Prometheus metrics that show how it is performing.

These are functional/operational capabilities of the *platform* rather than the identity domain, so they are documented here to keep the domain documents focused while still tracking the work formally. The specific technologies and versions this platform is built on are defined once in the [Technology Stack Document](Technology%20Stack%20Document.md) and referenced from here rather than duplicated.

### 1.2 Related Backlog Items

| Item | GitHub Issue | Status |
| ------ | -------------- | -------- |
| Project scaffolding & initial infrastructure | [#31](https://github.com/artur-rios/heimdall-api/issues/31) | ✅ Implemented |
| Health Check feature | [#32](https://github.com/artur-rios/heimdall-api/issues/32) | ✅ Implemented |

---

## 2. Technical Foundation (Project Scaffolding & Initial Infrastructure)

> Corresponds to issue [#31](https://github.com/artur-rios/heimdall-api/issues/31). **Status: Implemented** (delivered via PR #1 — `feat/data-infrastructure` — and preceding commits).

### 2.1 Overview

The solution is a **layered (DDD-style) .NET Web API**. The foundational scaffolding establishes the project structure, the Entity Framework Core data layer with the initial migration, startup seeding, and the functional test harness that the identity use cases (UC-01 … UC-29) are implemented on top of.

### 2.2 Solution Architecture

```mermaid
graph TD
    subgraph Presentation
        WebApi[ArturRios.Heimdall.WebApi<br/>ASP.NET Core Web API host]
    end
    subgraph Application
        Command[ArturRios.Heimdall.Command]
        Query[ArturRios.Heimdall.Query]
        Shared[ArturRios.Heimdall.Shared]
    end
    subgraph Domain
        DomainLayer[ArturRios.Heimdall.Domain<br/>Entities & data model]
    end
    subgraph Infrastructure
        Data[ArturRios.Heimdall.Data<br/>EF Core DbContext & migrations]
        DB[(Database)]
    end

    WebApi --> Command
    WebApi --> Query
    Command --> Domain
    Query --> Domain
    Command --> Shared
    Query --> Shared
    Command --> Data
    Query --> Data
    Data --> DomainLayer
    Data --> DB
```

### 2.3 Delivered Capabilities

| Area | Requirement | Status |
| ------ | ------------ | -------- |
| IR-01 | The solution shall be organized into `Domain`, `Application` (`Command` / `Query` / `Shared` — CQRS split), `Infrastructure/Data`, and `Presentation/WebApi` layers | ✅ |
| IR-02 | The data layer shall use Entity Framework Core with a design-time factory and an initial migration | ✅ |
| IR-03 | Database tables shall use `snake_case`, singular naming, with EF diagnostics gated | ✅ |
| IR-04 | Role IDs shall be pinned to the `Roles` enum values | ✅ |
| IR-05 | On startup, the system shall seed the roles and the master System Admin | ✅ |
| IR-06 | A migration menu script shall be provided under `scripts/` | ✅ |
| IR-07 | Environment configuration files shall be copied to the build output | ✅ |
| IR-08 | A functional test container shall apply migrations and assert the resulting schema | ✅ |
| IR-09 | The data infrastructure design spec and implementation plan shall be documented under `docs/` | ✅ |

### 2.4 Technology Baseline

The concrete technologies, libraries, and versions behind this foundation (.NET 10 / C# 14, the `ArturRios.*` libraries, Entity Framework Core, PostgreSQL, and the testing tools) are defined in the [Technology Stack Document](Technology%20Stack%20Document.md). This section intentionally does not restate them.

---

## 3. Health & Monitoring

> Corresponds to issue [#32](https://github.com/artur-rios/heimdall-api/issues/32). **Status: Implemented** (delivered via PR #39 — `feature/uc-30-check-api-health`). The detailed report moved from a System Admin-only endpoint to the internal route on the metrics port.

### 3.1 Overview

The API exposes health endpoints so that operators, load balancers, orchestrators, and uptime monitors can observe whether the API process is running and whether its dependencies are healthy. Three are provided:

1. A **basic liveness ("hello world") endpoint** — a lightweight, **public** check that the API is up.
2. A **readiness endpoint** — a **public** check that the database answers, with the bare status only.
3. An **internal health report** — on the **metrics port only**, for yggdrasil's status API: the status of each verified service plus an aggregate general status.

The report is intentionally **extensible**: it verifies the database connection and Hermes today, and new verifications (cache, external identity providers, etc.) can be added later without changing the response contract.

### 3.2 Functional Requirements

| ID | Requirement | Priority |
| ---- | ------------ | ---------- |
| FR-HC-01 | The system shall expose a **public** liveness endpoint (`GET /api/healthcheck`) that confirms the API process is running and responding, requiring **no authentication** | High |
| FR-HC-02 | The system shall expose a **detailed** health report (`GET /internal/health`) on the **metrics port only**, with no credential, the port being the access control. It shall not exist on the application port, nor when metrics are switched off | High |
| FR-HC-03 | The report shall verify the **database connection**, which is **required**, and **Hermes**, which is not | High |
| FR-HC-04 | The report shall give the status of **each verified service individually**, as a name, a status and optionally a reason from a fixed vocabulary: never exception text | High |
| FR-HC-05 | The report shall give an **aggregate general status**: `Unhealthy` when any required service is not `Healthy`; otherwise `Degraded` when any other service is `Degraded` or `Unhealthy`; otherwise `Healthy`. `NotConfigured` on a service that is not required does not count | High |
| FR-HC-06 | The health check design shall be **extensible**, allowing new service verifications to be added without changing the response contract | Medium |
| FR-HC-07 | The report shall map the aggregate status to an HTTP status: `200 OK` when `Healthy` or `Degraded`, `503 Service Unavailable` when `Unhealthy`, with the same body either way | Medium |
| FR-HC-08 | The system shall expose a **public** readiness endpoint (`GET /api/healthcheck/ready`) that answers `200 OK` when the database responds and `503 Service Unavailable` when it does not, with only the bare status (`Healthy` / `Unhealthy`) in the body and no per-service detail | Medium |
| FR-HC-09 | The metrics port shall serve **only** the scrape path and `GET /internal/health`, and answer `404` to anything else ahead of every other middleware | High |
| FR-HC-10 | A report shall be reused for **5 seconds** from when its checks finished, callers who arrive during a run shall share it, each check shall be bounded to **3 seconds**, and a failed check shall be logged once per change of status, with the reason word and no stack trace | Medium |

### 3.3 Endpoints

| Method | Endpoint | Port | Description | Auth Required |
| -------- | ---------- | ------ | ------------- | --------------- |
| GET | `/api/healthcheck` | Application | Basic liveness check — confirms the API is on ("hello world") | **No (Public)** |
| GET | `/api/healthcheck/ready` | Application | Readiness check — `200` while the database answers, `503` when it does not; bare status only | **No (Public)** |
| GET | `/internal/health` | Metrics | Internal health report — per-service status and an aggregate general status | **No**: the port is the access control (§3.8) |

### 3.4 Internal Health Report — Response Contract

The report is bare JSON, not wrapped in the API's `DataOutput` envelope. It has a `status` (the aggregate general status) and a `services` array with one entry per verified service. Every `status` is `Healthy`, `Degraded`, `Unhealthy` or `NotConfigured`.

**All services up:**

```json
{
  "status": "Healthy",
  "services": [
    { "name": "Database", "status": "Healthy" },
    { "name": "Hermes", "status": "Healthy" }
  ]
}
```

**An integration down (`200 OK`):**

```json
{
  "status": "Degraded",
  "services": [
    { "name": "Database", "status": "Healthy" },
    { "name": "Hermes", "status": "Unhealthy", "reason": "connection refused" }
  ]
}
```

**Database connection down (`503 Service Unavailable`):**

```json
{
  "status": "Unhealthy",
  "services": [
    { "name": "Database", "status": "Unhealthy", "reason": "connection refused" },
    { "name": "Hermes", "status": "Healthy" }
  ]
}
```

`reason` is omitted when there is none. It is one of `timeout`, `connection refused`, `connection failed`, `connection reset`, `connection closed`, `name not resolved`, `host unreachable`, `tls error`, `invalid response` or `request failed`, or `HTTP <code>` for a non-2xx answer from Hermes. Containers on the internal networks can read the report, so it carries nothing else. Adding a new verification (FR-HC-06) simply appends another entry to `services` and participates in the same aggregation rule (FR-HC-05).

The Hermes check is a plain `GET` of Hermes's public `/healthcheck`. It sends no key, follows no redirect, and is `NotConfigured`, with no call made, where Hermes's settings are absent.

### 3.5 Use Case — UC-30: Check API Health

| Field | Value |
| ------- | ------- |
| **ID** | UC-30 |
| **Name** | Check API Health |
| **Actors** | Anonymous / Monitoring System (liveness and readiness), yggdrasil's status API (internal report) |
| **Description** | Observe whether the API is running (liveness) and whether its dependencies are healthy (internal report) |
| **Preconditions** | For the internal report, the actor can reach the metrics port, which is never published. The liveness check has no preconditions |
| **Postconditions** | Health information is returned; no system state is modified |

**Main Flow (liveness):**

1. A caller (monitor, load balancer, or anonymous user) sends `GET /api/healthcheck`.
2. The system returns a success response indicating the API is on. No authentication is required.

**Main Flow (internal report):**

```mermaid
sequenceDiagram
    participant SA as Status API
    participant API as Heimdall API
    participant DB as Database
    participant H as Hermes

    SA->>API: GET /internal/health (metrics port)
    alt A report finished under 5 seconds ago
        API-->>SA: The same report
    else
        API->>DB: Verify database connection
        API->>H: GET /healthcheck
        DB-->>API: OK or failure
        H-->>API: Answer or failure
        API->>API: Aggregate the statuses
        API-->>SA: 200 OK / 503 { status, services[] }
    end
```

1. The status API sends `GET /internal/health` to the metrics port.
2. The system verifies each registered service (currently: the database connection and Hermes), each within 3 seconds, unless a report finished under 5 seconds ago.
3. The system computes the aggregate general status (FR-HC-05).
4. The system returns the per-service statuses and the aggregate status.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-30a | Any request on the metrics port other than the scrape and `GET /internal/health` | `404 Not Found` (FR-HC-09) |
| AF-30b | `GET /internal/health` on the application port | Not served: the API has no such route |
| AF-30c | A required service is not healthy | `503 Service Unavailable` with `status = Unhealthy` and the failing service marked |
| AF-30d | A service that is not required is failing | `200 OK` with `status = Degraded` and the failing service marked |

### 3.6 Authorization

| Action | SystemAdmin | ScopeAdmin | User | Anonymous |
| -------- | :-----------: | :----------: | :----: | :---------: |
| Basic liveness (`GET /api/healthcheck`) | ✅ | ✅ | ✅ | ✅ |
| Readiness (`GET /api/healthcheck/ready`) | ✅ | ✅ | ✅ | ✅ |

The internal report (`GET /internal/health`) takes no token: it answers whoever reaches the metrics port, and only there (§3.8).

### 3.7 Extensibility

The report is designed so that additional service verifications can be registered over time. Each new verification contributes one entry to the `services` array, says whether it is required, and is folded into the same aggregate rule (FR-HC-05). Candidate future checks include the caching layer and the Google Identity Platform integration. Adding them requires no change to the response contract or to consumers that already read `status` + `services`.

### 3.8 Metrics

The health endpoints answer "is it up"; metrics answer "how is it doing". The API exposes them for **Prometheus** at `GET /metrics`, collected in-process with **OpenTelemetry** (see the [Technology Stack Document](Technology%20Stack%20Document.md)).

| Property | Value |
| -------- | ----- |
| Endpoint | `GET /metrics`, Prometheus text format |
| Port | `9464` — `HEIMDALL_METRICS_PORT`; blank means the default, `0` disables the exporter entirely |
| Authentication | None — the port is the access control, see below |
| Collected | ASP.NET Core request metrics and Kestrel connections, outbound `HttpClient` calls, the built-in `System.Runtime` meter (GC, heap, thread pool, exceptions), EF Core, and the Npgsql connection pool |
| Resource | `service.name = heimdall-api` |

**Access control is the port, not the host name.** The API runs behind Traefik, which forwards the client's own `Host` header, so any check on it is a check on an attacker-chosen value. The scrape endpoint is instead answered only when the connection arrived on the metrics port (`HttpContext.Connection.LocalPort`), which the socket decides. Traefik forwards to 8080; Prometheus scrapes 9464 directly over a private Docker network; Compose never publishes 9464. A request for `/metrics` on 8080 falls through to the API, which has no such route.

**The port serves nothing else** (FR-HC-09). Kestrel runs one pipeline on both ports, so this is enforced there: on the metrics port only the scrape path and `GET /internal/health` are answered, and anything else gets `404` ahead of every other middleware. Left open, a container on the telemetry network could reach the whole API without Traefik's limits. `HEIMDALL_METRICS_PORT` therefore has to name a port of its own: set to the API's port, it would close the API. With `0` neither route exists and the pipeline is as if the port were never there.

These branches are the first in the request pipeline, so authentication, authorization, rate limiting and CORS never apply to them, and they are not part of the OpenAPI document.

---

## 4. Traceability

| Capability | Requirements | Use Case | Issue |
| ------------ | ------------- | ---------- | ------- |
| Project scaffolding & initial infrastructure | IR-01 … IR-09 | — | [#31](https://github.com/artur-rios/heimdall-api/issues/31) |
| Health & monitoring | FR-HC-01 … FR-HC-10 | UC-30 | [#32](https://github.com/artur-rios/heimdall-api/issues/32) |
