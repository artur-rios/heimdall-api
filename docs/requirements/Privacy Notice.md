---
title: "Privacy Notice"
linkTitle: "Privacy Notice"
weight: 47
description: "What Heimdall does with personal data, told to the people it belongs to — LGPD Art. 9, GDPR Art. 13 and 14."
---

# Privacy Notice — Heimdall API

**Version 1.8 — 17 December 2026**

## 1. What this is

Heimdall is a centralised identity service. If you have an account with a system that uses it, this
notice tells you what it holds about you, why, for how long, and what you can make it do.

It is written to be read by the person it is about. The formal record behind it — legal bases,
recipients, transfer mechanisms — is the
[Data Protection Document](Data%20Protection%20Document.md).

> **The version matters.** This notice is versioned, and the version in force when your account was
> created is recorded against it, so it is always possible to say what you were actually told rather
> than what you would be told today.

## 2. Who is responsible

| | |
| --- | --- |
| **Controller** | Artur Rios |
| **Encarregado (Data Protection Officer)** | Artur Rios |
| **Contact for anything in this notice** | <arturdev@duck.com> |

Published here because LGPD Art. 41 §1 requires the Encarregado's identity and contact to be
publicly disclosed.

**If your account belongs to another organisation's system**, that organisation decides why your
data is held, and it is the controller for it — Heimdall processes it on their instructions. You can
raise anything with the address above, and it will be answered or passed to them; the
[Data Processing Agreement](Data%20Processing%20Agreement.md) sets out which.

## 3. What is held about you

| | |
| --- | --- |
| **Your name and email address** | To identify your account and to write to you about it |
| **Your password, stored only as a hash** | To check it is you signing in. The password itself is never stored and cannot be recovered from what is |
| **Two-factor settings and codes** | If you turn two-factor authentication on. The secret is encrypted; recovery codes are stored only as hashes |
| **Your Google account identifier, name, address and profile picture** | Only if you sign in with Google, and only what Google gives us |
| **Failed sign-in attempts and lockout state** | To stop somebody guessing your password |
| **A record of actions taken on your account** | To be able to say what happened, and when, if it is ever disputed |
| **If you are a Heimdall customer: your plan, any free plan and when it ends, and the scopes your account pays for** | To apply your plan's limits and show you your account |
| **If you pay for a plan: your billing cycle, when the period you paid for ends, and the payment provider's identifiers for you and your subscription** | To show you your plan, to know when your payment fails, and to let the payment provider's notices reach the right account. We do not hold your card, your billing address or your invoices: the payment provider does (§5) |
| **If you pay for a plan: a record of each notice the payment provider sent us about your subscription** | To avoid applying the same notice twice and to be able to say what changed your plan, and when. It holds the provider's own identifiers, the kind of notice and its time, and nothing else; kept 365 days (§6) |
| **If you are a Heimdall customer and a payment fails or your plan ends: why your grace period began, when it ends, when your account was suspended and when your scopes will be deleted, and a record of each reminder we emailed you about it** | To give you time to pay, to remind you before your account is suspended and before your scopes are deleted, and to send each reminder once. It holds the kind of reminder and the date it belongs to, and nothing else; it lives as long as your customer account (§6) |
| **If you were invited to register: your email address, who invited you, and when** | To send you the invitation code, and to let you — and only you, at that address — register with it. Kept even if you never register, until the invitation is purged (§6). The code itself is not kept, only a fingerprint that recognises it |

**If you joined the waiting list: your email address, when you joined, and whether you confirmed it.**
It is used only to invite you to become a Heimdall customer, and for nothing else. Until you follow the
confirmation link, nothing more is sent to you than that link, at most once an hour, however many times
the address is typed in. The same email has a link to leave the list, which deletes the entry at once.

**An invitation can reach you before you have an account.** An organisation using Heimdall, or one
of Heimdall's own administrators, may type your address to invite you to register. You did not ask
for that email, so it says who sent it and that you can ignore it; if you do, nothing else happens,
and the address is deleted on the schedule in §6. If you do not want to be invited again, tell
whoever invited you, or write to the address in §2.

Your IP address is recorded, with the time, in the service's logs for every request you make, so
that attempts to break into accounts can be detected and investigated. It is also used briefly, in
memory, to limit how many sign-in attempts can come from one place in a minute.

**Nothing here is sold, and nothing is used for advertising or profiling.** No decision affecting
you is made automatically.

## 4. Why, and on what basis

Almost everything here is held because it is **necessary to run an account you asked for** — LGPD
Art. 7 V, GDPR Art. 6(1)(b). The security data is held on **legitimate interests** (LGPD Art. 7 IX,
GDPR Art. 6(1)(f)): defending accounts against people trying to break into them. An invitation to
register is held on the **legitimate interest** of whoever invited you, in offering you an account
they expect you to want; for an organisation's invitation, that organisation decides it. A waiting-list
entry is held because **you asked to be invited**: steps taken at your request before a contract (LGPD
Art. 7 V, GDPR Art. 6(1)(b)). The erasure
records are held because the **law requires** it (LGPD Art. 7 II, GDPR Art. 6(1)(c)).

We do not ask you to consent to any of it, deliberately. Consent can be withdrawn at any moment, and
an identity service that stopped checking passwords when you withdrew it would not be protecting
you — it would be broken. Basing it on necessity instead is more honest about what is actually
happening.

## 5. Who else sees it

| | |
| --- | --- |
| **Mailgun** (United States) | Receives your email address to deliver verification, password reset, invitation, two-factor and, for a customer, payment and suspension messages |
| **The organisation whose system you use** | Sees the accounts in its own scope, and the invitations it sent: the address, who sent it, and whether it was used |
| **The hosting provider** (Brazil) | Stores the database |
| **Moneta**, our billing system | If you pay for a plan, you buy it from us, the operator of Heimdall, and pay through Moneta, our own billing system. When you first check out we send Moneta your email address, the plan and cycle you chose and your customer account's anonymous public identifier — nothing about your scopes or users. On Moneta's checkout you give your name, your billing country and, if you wish, a tax number; Moneta keeps them, with your subscription, your bills and payments, and only what identifies your card to you (its brand and last digits), for as long as the law on accounting and tax records requires. Moneta bills our other apps too: if you pay for more than one of them with the same email address, Moneta knows you as one customer, and its customer area shows all your subscriptions to them. Moneta sends us back its identifier for you and your subscription, the plan, the cycle and when the period ends, and whether your payment succeeded. The people who use your apps never reach it |
| **Stripe** (United States) | Processes your card payment for us: you type your card into Stripe's own form, so your card number never reaches Moneta or Heimdall. Stripe acts as our processor for the payment, and as a controller for its own fraud prevention and legal duties, under its own privacy policy |

Data is held in **Brazil**. If you pay for a plan, your card payment is processed by Stripe in the **United States**, an international transfer made to perform the purchase you asked for — LGPD Art. 33 IX with Art. 7 V, and where it applies, the standard contractual clauses in Stripe's terms. Your email address is also sent to the **United States** to deliver the
messages above. That is an international transfer, made because sending you the email that activates
or restores your account is part of running the account you asked for — LGPD Art. 33 IX with Art. 7
V, and where it applies, the standard contractual clauses in Sinch's own terms. The detail is in
[§7 of the Data Protection Document](Data%20Protection%20Document.md).

**If you sign in with Google, nothing about you is sent to Google by us.** Google is where your name,
address and picture *came from* — the token it issues when you sign in is checked here against
Google's published certificates, on this server. Your sign-in at Google itself is between you and
Google, under their terms.

## 6. How long it is kept

The full schedule is the [Data Retention Schedule](Data%20Retention%20Schedule%20Document.md). The
short version:

| | |
| --- | --- |
| **Your account** | While it exists |
| **If you ask to be erased** | Anonymised within **30 days** |
| **If an administrator deletes your account** | Anonymised after **90 days**, so a mistake can be undone |
| **Password reset and verification links** | A week after they expire |
| **An invitation to register** | 30 days after it ends: when it is used, withdrawn, or expires |
| **The waiting list** | Unconfirmed: 7 days. Confirmed: 12 months, or until you leave or sign up as a customer |
| **A notice from the payment provider about your subscription** | **365 days** after we received it |
| **Your customer account** | While your account exists. If you delete your account or ask to be erased, the apps only you own on Heimdall are deleted with it; one someone else also owns is kept for them, without anything identifying you |
| **If the organisation whose system you use stops paying for Heimdall** | Its account is suspended, and the apps using its scopes can't sign anyone in. If it does not pay, every scope its account pays for is deleted **90 days after the suspension**, with every account in it, yours included. If it pays first, nothing is deleted |
| **If you are a customer and your account is suspended** | The scopes your account pays for, and everything in them, are deleted **90 days after the suspension** unless you pay first; your own Heimdall account stays, and you can choose a plan and start again. Until then you can still sign in, view, export and delete the people, Google users and applications in your scopes |
| **A reminder we emailed a customer** | While the customer account exists |
| **Records of actions on your account** | 18 months, then stripped of anything identifying you |
| **Logs of your requests, including your IP address** | 12 months, then deleted |

"Anonymised" means the name, address and credentials are overwritten and cannot be recovered. The
row itself stays, because other records point at it, but nothing in it refers to you any more.

## 7. What you can do

| You can | How | By when |
| --- | --- | --- |
| **Be erased** | `POST /api/auth/erasure-request` — you will be asked for your password, or a fresh Google sign-in, because it cannot be undone | 30 days |
| **Correct your details** | Update your own record | Immediately |
| **Get a copy of your data** | `POST /api/auth/data-export` — everything held about you, plus who else sees it and how long it is kept | Immediately |
| **Have processing restricted, or object** | `POST /api/auth/processing-restriction` — suspends your account without deleting anything, while something about it is disputed | Immediately |
| **Ask anything, or complain** | <arturdev@duck.com> | 15 days |

One of those is honestly marked unavailable. Publishing a notice that promised rights the system
cannot yet deliver would be worse than admitting the gap: it is the kind of claim a regulator checks.

**You can also complain to a supervisory authority.** In Brazil that is the
[ANPD](https://www.gov.br/anpd/). If you are in the EEA, it is your national data protection
authority — the GDPR applies to this service, and the rights in this notice are yours under it as
well as under the LGPD.

If you ask to be erased and you are the last administrator of an organisation's scope, the request
is still recorded and the clock still runs, but it cannot be completed until that organisation
appoints another administrator. You will be told if that applies to you.

## 8. Changes

This notice is versioned. Material changes raise the version, and the version you were shown is
recorded against your account.

| Version | Date | Change |
| --- | --- | --- |
| 1.8 | 17 December 2026 | Paying for a plan: you now buy it from us, through Moneta, our own billing system, and Stripe processes your card as our processor; we send Moneta your email address when you first check out; what Moneta keeps, and that one customer in Moneta may hold subscriptions to several of our apps. Paddle is no longer used |
| 1.7 | 8 December 2026 | When a customer's payment fails or its plan ends: why the grace period began, when it ends, when the account was suspended and when its scopes will be deleted, and a record of each reminder emailed; that a customer's scopes, and every account in them, are deleted 90 days after the suspension unless the customer pays first; and that the apps of a suspended customer can't sign anyone in |
| 1.6 | 5 December 2026 | Paying for a plan: the payment provider (currently Paddle, the merchant of record) as an independent controller of your payment data; the identifiers it gives us for you and your subscription, your billing cycle and when your period ends, and a record of each notice it sends us, kept 365 days |
| 1.5 | 4 December 2026 | Customer accounts: which plan you are on, any free plan and when it ends, and the apps (scopes) it pays for; what deleting a customer takes with it |
| 1.4 | 3 December 2026 | The waiting list: the address, when it joined and whether it was confirmed, kept 7 days unconfirmed or 12 months confirmed |
| 1.3 | 2 December 2026 | Invitations to register: the invited address, who sent it and when, kept until 30 days after the invitation ends |
| 1.2 | 5 October 2026 | Your IP address is now recorded in the request logs, kept for 12 months |
| 1.1 | 10 September 2026 | Confirmed the GDPR applies; corrected Google's role from recipient to source |
| 1.0 | 9 September 2026 | First published |
