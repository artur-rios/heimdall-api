---
title: "Use Case Specification Document"
linkTitle: "Use Case Specification Document"
weight: 30
description: "The actor-facing use cases, each with its main flow and numbered alternative flows."
---

# Use Case Specification Document — Heimdall API

## 1. Introduction

### 1.1 Purpose

This document specifies the actor-facing use cases for the **Heimdall API** — UC-01 through UC-29 and UC-31 through UC-84. UC-76 to UC-79 specify paying through a payment provider (Moneta, the owner's billing system, is the current one); the use cases describe "the payment provider", so a second provider changes none of them. Each describes actor interactions, preconditions, postconditions, main flows, and alternative/exception flows.

What a customer's missed payments do — grace, suspension and the deletion of the scopes — is time-driven, so it has no use case of its own: the hourly billing pass (FR-BI-20, FR-BI-21, FR-BI-23, FR-BI-24; the Operations & Infrastructure Document describes its running) acts, and its effects show in UC-75, UC-79, UC-80 and UC-81 and in the `402 Payment Required` flows that FR-BI-22 adds to the use cases of a scope, of its sign-in and of its applications.

UC-30 (Check API Health) is specified in the [Operations & Infrastructure Document](Operations%20%26%20Infrastructure%20Document.md), §3.5, alongside the FR-HC requirements it realises: it describes how the system is operated rather than what it does for an actor, and keeping it with the monitoring requirements keeps the two together.

Note on identifiers: every `{id}` / `{scopeId}` / `{personId}` referenced in these flows is the entity's `PublicId` (a GUID). Internally, each entity also has an auto-increment `bigint Id` used only for storage and joins — it is never seen by any actor in these use cases (see the System Requirements Document, §4.0).

### 1.2 Actors

| Actor | Description |
| ------- | ------------- |
| **System Admin** | Has full access to all scopes, persons, and applications across the entire system; belongs to no scope |
| **Scope Admin** | Owns one or more scopes and manages the users and applications within those scopes; can add co-owners to a scope they own by creating a new Scope Admin or promoting an existing User |
| **User** | An authenticated person belonging to exactly one scope, with basic access to their own profile |
| **Anonymous** | An unauthenticated caller (can only access public endpoints) |
| **Email Service** | External system that delivers emails for verification and password recovery |
| **Google User** | A person authenticated via Google Sign-In rather than a password; always equivalent to the `User` role, stored in a separate table from Person |
| **Google Identity Platform** | External system (Google) that authenticates the end user and issues a signed ID token containing their identity claims |
| **Billing Pass** | Heimdall's own hourly scheduled pass (`CustomerBillingService`): it starts grace periods for ended free grants, suspends accounts whose grace has ended, deletes the scopes of accounts suspended too long, and emails the account holder (FR-BI-20). It acts on no request |
| **Payment Provider** | External system that takes a customer's payment and tells Heimdall of it with signed events (currently Moneta, the owner's own billing system, which charges cards through the owner's Stripe account; the owner is the seller). Stripe processes the card data for the owner; Heimdall holds only Moneta's customer and subscription identifiers and the events it sent |

### 1.3 Use Case Overview

```mermaid
graph LR
    subgraph Actors
        SA(("System Admin"))
        SCA(("Scope Admin"))
        U(("User"))
        AN(("Anonymous"))
        ES(("Email Service"))
        GU(("Google User"))
        GIP(("Google Identity Platform"))
        PP(("Payment Provider"))
        BP(("Billing Pass"))
        CA(("Client Application"))
    end

    subgraph "Scope Management"
        UC01[UC-01: Create Scope]
        UC02[UC-02: View Scope]
        UC03[UC-03: Update Scope]
        UC04[UC-04: Logical Delete Scope]
        UC05[UC-05: Hard Delete Scope]
        UC21[UC-21: Add Scope Owner]
        UC22[UC-22: Remove Scope Owner]
        UC23[UC-23: Promote User to Scope Owner]
        UC58[UC-58: Withdraw a Scope Owner Invitation]
        UC59[UC-59: List My Scope Invitations]
        UC60[UC-60: Accept a Scope Owner Invitation]
        UC61[UC-61: Decline a Scope Owner Invitation]
    end

    subgraph "Person Management"
        UC06[UC-06: Create Person]
        UC07[UC-07: View Person]
        UC08[UC-08: Update Person]
        UC09[UC-09: Logical Delete Person]
        UC10[UC-10: Hard Delete Person]
    end

    subgraph "Authentication & Security"
        UC11[UC-11: Login]
        UC12[UC-12: Password Recovery]
        UC13[UC-13: Reset Password]
        UC14[UC-14: Email Verification]
        UC15[UC-15: Resend Verification Email]
    end

    subgraph "Application Management"
        UC16[UC-16: Create Application]
        UC17[UC-17: View Application]
        UC18[UC-18: Update Application]
        UC19[UC-19: Logical Delete Application]
        UC20[UC-20: Hard Delete Application]
        UC83[UC-83: Allow an Application to Send Registration Invitations]
    end

    subgraph "Google Sign-In"
        UC24[UC-24: Enable/Disable Google Sign-In]
        UC25[UC-25: Sign Up / Sign In via Google]
        UC26[UC-26: Sign Out via Google]
        UC27[UC-27: View Google User]
        UC28[UC-28: Logical Delete Google User]
        UC29[UC-29: Hard Delete Google User]
    end

    subgraph "Scope Permission Management"
        UC31[UC-31: Create Scope Permission]
        UC32[UC-32: View Scope Permission]
        UC33[UC-33: Update Scope Permission]
        UC34[UC-34: Logical Delete Scope Permission]
        UC35[UC-35: Hard Delete Scope Permission]
    end

    subgraph "Two-Factor Authentication"
        UC36[UC-36: Enable Two-Factor Authentication]
        UC37[UC-37: Confirm Two-Factor Authentication Setup]
        UC38[UC-38: Verify Second Factor]
        UC39[UC-39: Disable Two-Factor Authentication]
        UC40[UC-40: Regenerate Recovery Codes]
    end

    subgraph "Registration Invitations"
        UC62[UC-62: Set a Scope's Registration Mode]
        UC63[UC-63: Set Heimdall's Registration Mode]
        UC64[UC-64: Send Registration Invitations]
        UC65[UC-65: List Registration Invitations]
        UC66[UC-66: Revoke a Registration Invitation]
        UC67[UC-67: Check an Invitation Code]
        UC68[UC-68: Register by Invitation]
        UC69[UC-69: Register as a System Admin by Invitation]
    end

    subgraph "Waiting List"
        UC70[UC-70: Join the Waiting List]
        UC71[UC-71: Confirm a Waiting-List Address / Leave the List]
        UC72[UC-72: List the Waiting List]
        UC73[UC-73: Remove a Waiting-List Entry]
    end
    subgraph "Customer Accounts"
        UC74[UC-74: Register as a Customer by Invitation]
        UC75[UC-75: View My Customer Account]
        UC76[UC-76: Start a Checkout]
        UC77[UC-77: Change Plan]
        UC78[UC-78: Open the Billing Portal]
        UC79[UC-79: Receive a Payment Provider Event]
        UC80[UC-80: Grant a Complimentary Plan]
        UC81[UC-81: List Customer Accounts]
        UC82[UC-82: Move a Scope to Another Customer Account]
        UC84[UC-84: Forget a Pending Checkout]
    end

    SA --> UC01 & UC02 & UC03 & UC04 & UC05
    SA --> UC21 & UC22 & UC23
    SCA --> UC02 & UC21 & UC22 & UC23
    SA & SCA --> UC58 & UC59 & UC60 & UC61
    UC21 --> ES
    UC60 --> ES
    UC61 --> ES
    SA --> UC06 & UC07 & UC08 & UC09 & UC10
    SCA --> UC06 & UC07 & UC08 & UC09
    U --> UC07 & UC08
    SA & SCA & U --> UC11 & UC15
    AN --> UC11 & UC12 & UC13 & UC14
    UC12 --> ES
    UC14 --> ES
    UC06 --> ES
    UC15 --> ES
    SA --> UC16 & UC17 & UC18 & UC19 & UC20
    SCA --> UC16 & UC17 & UC18 & UC19
    SA --> UC24 & UC27 & UC28 & UC29
    SCA --> UC24 & UC27 & UC28
    AN --> UC25
    UC25 --> GIP
    GU --> UC26 & UC27
    UC25 -.-> GU
    SA --> UC31 & UC32 & UC33 & UC34 & UC35
    SCA --> UC31 & UC32 & UC33 & UC34
    SA & SCA & U --> UC36 & UC37 & UC39 & UC40
    AN --> UC38
    UC36 --> ES
    UC38 --> ES
    SA & SCA --> UC62 & UC64 & UC65 & UC66
    SA & SCA --> UC83
    CA --> UC64 & UC65 & UC66
    SA --> UC63
    UC64 --> ES
    AN --> UC67 & UC68 & UC69
    AN --> UC70 & UC71
    UC70 --> ES
    SA --> UC72 & UC73
    AN --> UC74
    SCA --> UC75 & UC76 & UC77 & UC78
    PP --> UC79
    UC76 --> PP
    UC77 --> PP
    UC78 --> PP
    SA --> UC80 & UC81 & UC82 & UC84
    BP --> ES
    BP --> PP
    BP -.-> UC79
    BP -.-> UC80
```

---

## 2. Use Case Specifications

---

### UC-01: Create Scope

| Field | Value |
| ------- | ------- |
| **ID** | UC-01 |
| **Name** | Create Scope |
| **Actors** | System Admin |
| **Description** | Allows a System Admin to create a new scope to onboard a client system, designating at least one Scope Admin as its initial owner |
| **Preconditions** | Actor is authenticated and has the `SystemAdmin` role; each specified initial owner is an existing, non-logically-deleted person with the `ScopeAdmin` or `SystemAdmin` role |
| **Postconditions** | A new scope record exists in the system, with one or more `SCOPE_OWNER` rows linking it to its initial owners |

**Main Flow:**

```mermaid
sequenceDiagram
    actor SA as System Admin
    participant API as Heimdall API
    participant DB as Database

    SA->>API: POST /api/scopes { name, description, ownerIds }
    API->>API: Validate input
    API->>DB: Check scope name uniqueness
    DB-->>API: Name is unique
    API->>DB: Verify each ownerId is a non-logically-deleted ScopeAdmin or SystemAdmin
    DB-->>API: Owners found
    API->>DB: Insert scope record
    API->>DB: Insert SCOPE_OWNER row for each owner
    DB-->>API: Scope created
    API-->>SA: 201 Created { scope }
```

1. System Admin sends a request with scope name, optional description, and at least one owner ID.
2. The system validates the input fields.
3. The system verifies the scope name is unique.
4. The system verifies each referenced owner is an existing, non-logically-deleted person with the `ScopeAdmin` or `SystemAdmin` role (FR-SC-08).
5. The system creates the scope record with `IsDeleted = false` and a `SCOPE_OWNER` row for each initial owner.
6. The system returns the created scope.

A customer's scope (AF-01e) is created in one transaction that first takes their account's row lock and reads the
account, its holder and the plan's scope count again under it (#393): the lock the provider's events (UC-79), a grant
(UC-80), a scope's move (UC-82) or hard delete (UC-05), the holder's deletion or erasure (UC-09, UC-10, UC-42) and the
billing pass take. So the creation and each of them run one after the other. A creation that follows the holder's
deletion finds that the caller holds no account and is refused as AF-01c, where its scope used to be left live to a
logically deleted holder, under an account with no plan, and a hard-deleted holder's was answered `409 Conflict` for
the foreign key it broke; one that follows a suspension or a lapse is refused as AF-01f or AF-01g; and of two
creations at the plan's last place the second is refused as AF-01f (FR-BI-06). A deletion of the holder that follows
the creation takes the new scope with the others they alone own, unless it had taken its own locks before the scope
was committed: it then writes nothing and is answered `503 Service Unavailable` — "The data store is temporarily
unavailable. Please retry." (NFR-33, #402), as for any ownership gained after its locks, and goes through when sent
again. A System Admin's unbilled scope takes no lock.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-01a | Scope name already exists, without regard to case, in the same group: the paying account's scopes for a billed scope, the unbilled scopes for a System Admin's (FR-BI-04) | Return `409 Conflict` |
| AF-01b | Invalid input data, or no owner specified | Return `400 Bad Request` with validation errors |
| AF-01c | Actor is neither a System Admin nor a Scope Admin holding a customer account | Return `403 Forbidden` |
| AF-01d | An owner ID does not reference an existing, non-logically-deleted `ScopeAdmin` or `SystemAdmin` | Return `400 Bad Request` |
| AF-01e | The actor is a Scope Admin holding a customer account (FR-BI-04) | The scope is billed to their account and owned by them alone. A non-empty `ownerIds` is refused with `400 Bad Request` — "A customer's new scope is owned by the customer; invite co-owners afterwards." The name must be unused, without regard to case, among the account's scopes (AF-01a) |
| AF-01f | The customer's account is not in force, or already holds its plan's number of live scopes (FR-BI-06) | `403 Forbidden` — "Your account has no active plan.", "Your account's payment is overdue." while the account is `PastDue` (FR-BI-17, FR-BI-24), or "Your plan's scope limit is reached." Nothing is created |
| AF-01g | The customer's account is `Suspended` (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is created. Checked with AF-01f: the answer is `402`, not `403` |

---

### UC-02: View Scope

| Field | Value |
| ------- | ------- |
| **ID** | UC-02 |
| **Name** | View Scope |
| **Actors** | System Admin, Scope Admin, User |
| **Description** | Retrieve scope details by ID, or list scopes. There are two distinct reads: (a) a single scope by ID, via `GET /api/scopes/{id}`, open to any authenticated actor; or (b) the list of scopes, via `GET /api/scopes`, open to System Admins (every scope) and Scope Admins (the scopes they own) |
| **Preconditions** | Actor is authenticated |
| **Postconditions** | Scope information is returned |

**Main Flow (read a — scope by ID):**

1. Actor requests scope details by ID.
2. The system loads the scope, filtering out logically deleted scopes unless explicitly requested.
3. The system checks authorization:
   - System Admin: can view any scope.
   - Scope Admin: can view only the scopes they own.
   - User: can view only the scope they belong to.
4. The system returns the scope data.

**Main Flow (read b — list scopes):**

1. A System Admin or a Scope Admin requests a list of scopes, optionally filtering by name
   (case-insensitive) and paging the result (FR-SC-03).
2. For a Scope Admin, the system keeps only the scopes they own, as the scope-owner records stand now.
3. The system filters out logically deleted scopes unless explicitly requested.
4. The system returns the page of scopes, its total counting only what the caller may see.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-02a | Scope not found, or logically deleted and not explicitly requested (read a) | Return `404 Not Found` |
| AF-02b | Actor not authorized for the requested scope (read a); actor is a User (read b) | Return `403 Forbidden` |
| AF-02c | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." The holder and a System Admin read as before |

> **On who may list.** A Scope Admin's console has a scopes screen, and building it from the
> `ownedScopeIds` claim plus one read (a) per scope made the screen depend on a sign-in-time snapshot
> and cost a request per row. So read (b) is open to Scope Admins, filtered to the scopes they own
> before pagination: the total they see is their own count, and the number of scopes other tenants
> hold — the fact that kept the listing System-Admin-only — stays out of reach. Ownership is read
> from the scope-owner records, so an owner removed by UC-22 stops seeing the scope at once rather
> than when their token expires. A User has exactly one scope and reads it by ID; the collection
> stays closed to them. System Requirements Document §5.1 and §7 record the same.

---

### UC-03: Update Scope

| Field | Value |
| ------- | ------- |
| **ID** | UC-03 |
| **Name** | Update Scope |
| **Actors** | System Admin |
| **Description** | Modify an existing scope's name or description |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role; scope exists and is not logically deleted |
| **Postconditions** | Scope record is updated |

**Main Flow:**

1. System Admin sends an update request with the scope ID and new field values.
2. The system validates the input.
3. The system verifies the scope exists and is not logically deleted.
4. The system applies the updates and sets `UpdatedAt` — the name, description, default legal basis and
   privacy notice URI, and nothing else of the scope (#205). Google sign-in (UC-24), self-registration
   (FR-SR-02) and the email links have endpoints of their own and are left as they stand, whatever this
   request read; a scope deleted since step 3 is not revived, and is answered as AF-03a.
5. The system returns the updated scope.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-03a | Scope not found or logically deleted | Return `404 Not Found` |
| AF-03b | Name conflicts with another scope of the same group (FR-BI-04) | Return `409 Conflict` |
| AF-03c | The actor is a Scope Admin who does not hold the account paying for the scope — a co-owner, or the scope is unbilled | Return `403 Forbidden` |
| AF-03d | The scope is billed to an account that is `Suspended` and the actor is an owner, the holder included (FR-BI-22); checked before AF-03c | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

---

### UC-04: Logical Delete Scope

| Field | Value |
| ------- | ------- |
| **ID** | UC-04 |
| **Name** | Logical Delete Scope |
| **Actors** | System Admin |
| **Description** | Soft-delete a scope by setting `IsDeleted = true` |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role; scope exists |
| **Postconditions** | Scope `IsDeleted` is set to `true`; all Users belonging to the scope (via `SCOPE_USER`), all Google Users in the scope, and all applications in the scope are also logically deleted. Scope Admins who own the scope are unaffected, since they may own other active scopes. The response reports the scope's identifier and the total number of Users, Google Users, and applications belonging to the scope |

**Main Flow:**

```mermaid
sequenceDiagram
    actor SA as System Admin
    participant API as Heimdall API
    participant DB as Database

    SA->>API: DELETE /api/scopes/{id}
    API->>DB: Find scope by ID
    DB-->>API: Scope found
    API->>DB: Set scope.IsDeleted = true
    API->>DB: Set IsDeleted = true for all SCOPE_USER persons in scope
    API->>DB: Set IsDeleted = true for all Google Users in scope
    API->>DB: Set IsDeleted = true for all applications in scope
    DB-->>API: Updated
    API-->>SA: 200 OK
```

1. System Admin sends a delete request for a scope.
2. The system locates the scope.
3. The system sets `IsDeleted = true` on the scope.
4. The system sets `IsDeleted = true` on all Users belonging to the scope (via `SCOPE_USER`), all Google Users in the scope, and all applications in the scope that are not already deleted; one already deleted keeps the time and kind of its own deletion. Scope Admins who own the scope are not modified.
5. The system returns success, including the scope's identifier and the total number of Users, Google Users, and applications belonging to the scope (counted regardless of their individual deletion state).

Steps 3 and 4 are one transaction (#204): if either fails, the scope and every member are left as they were. Step 4 is one statement per kind of member, so no member is loaded, however large the scope.

The transaction holds the scope's lock, which the requests that create a `User` in the scope take too, first in their own transaction: UC-06 path a, the confirmation of a pending registration (UC-47, through UC-14) and a registration by invitation (UC-68). So the deletion and such a creation run one after the other (#384): a `User` created first is marked in step 4 with the other members, and a creation that follows the deletion finds the scope deleted and is refused as its use case says (AF-06b, AF-47f, AF-68a). No live `User` is left in a deleted scope.

The first sign-in through Google, which creates a Google User (UC-25 step 6), takes the scope's lock the same way, with an invitation code or without one (#391): a Google User created first is marked in step 4, and a sign-up that follows the deletion is refused as AF-25b, nobody created and its code unspent. No live Google User is left in a deleted scope. A returning Google User's sign-in creates nobody and takes no lock.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-04a | Scope not found | Return `404 Not Found` |
| AF-04b | Scope already logically deleted | Return `200 OK` (idempotent); the scope is left unchanged, and step 4 runs again, so any of its Users/Google Users/applications not yet deleted — left live by an earlier attempt that did not finish — are deleted, and those already deleted are left unchanged. The response still reports the scope's identifier and its User/Google User/application totals |
| AF-04c | The actor is a Scope Admin who does not hold the account paying for the scope (FR-BI-04) | Return `403 Forbidden`. The holder may logically delete their billed scope; hard deletion (UC-05) stays a System Admin's |
| AF-04d | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22); checked before AF-04c | `402 Payment Required` — "This account is suspended." Nothing is deleted. The holder deletes as before: the scope's own deletion is the holder's way to clear a suspended scope |

---

### UC-05: Hard Delete Scope

| Field | Value |
| ------- | ------- |
| **ID** | UC-05 |
| **Name** | Hard Delete Scope |
| **Actors** | System Admin |
| **Description** | Permanently remove a scope, its Users, its applications, and its scope permissions |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role; scope exists |
| **Postconditions** | Scope, its `SCOPE_OWNER`/`SCOPE_USER` rows, its Users, its Google Users, its applications, and its scope permissions are permanently removed from the database. Scope Admin person records are not removed, since they may own other scopes |

**Main Flow:**

1. System Admin sends a hard delete request.
2. The system locates the scope.
3. The system records a tombstone in `ERASED_SUBJECT` for each User and Google User it is about to remove — their `PublicId`, which kind, and when — before anything is deleted, so the audit entries naming them can still be cleared once their rows are gone (NFR-21, #195). Scope Admins are not removed and get none; nor does the scope.
4. The system permanently deletes all Users belonging to the scope (via `SCOPE_USER`), all Google Users in the scope, and all applications in the scope.
5. The system removes all `SCOPE_OWNER` and `SCOPE_USER` rows referencing the scope, and cascade-deletes any remaining scope permissions.
6. The system permanently deletes the scope record.
7. The system returns success, including the count of scope permissions removed.

Steps 3 to 6 are one transaction (#212): if any of them fails, nothing is removed — the scope keeps every
member, and no tombstone is left for an identity that still exists. Only the members' ids are read, and they are removed
2,000 to a statement (#204), so the request's memory does not grow with the scope.

A scope billed to a customer account takes that account's row lock too, after its own lock and before anything is
removed: the lock the provider's events (UC-79), a grant (UC-80), a move (UC-82), the holder's deletion (UC-10) and
the billing pass take. Once the scope is gone, in the same transaction, a holderless account left with no scope is
deleted with it (FR-BI-07), which is decided under that lock: two requests that each remove one of an account's last
scopes decide one after the other, and the second, finding it empty, deletes it (#385).

The scope's lock also orders the deletion and the creation of a `User` in the scope (#384). The requests that create
one — UC-06 path a, the confirmation of a pending registration (UC-47, through UC-14) and a registration by invitation
(UC-68) — take the same lock, first in their own transaction and before any row, and read the scope again under it. A
`User` created before the deletion took the lock is among the members step 3 reads, and is tombstoned and removed
with them; a creation that follows the deletion finds no scope and is refused as its use case says (AF-06b, AF-47f,
AF-68a). No `User` is left naming a scope that no longer exists.

The first sign-in through Google, which creates a Google User (UC-25 step 6), takes the scope's lock the same way,
with an invitation code or without one (#391). A Google User's row names its scope by a foreign key that removes it
with the scope, so none is ever left behind; but only the Google Users step 3 read are tombstoned. One created before
the deletion took the lock is among them, and is tombstoned and removed with the others; a sign-up that follows the
deletion finds no scope and is refused as AF-25b, with no token. No Google User is removed without its tombstone.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-05a | Scope not found | Return `404 Not Found` |

> **On NFR-12 and this use case.** There is deliberately no last-owner guard here, unlike UC-10.
> NFR-12 protects a scope from losing its owners; a scope being removed outright has nothing left to
> protect. An already logically deleted scope can be hard-deleted too — soft deletion is a state a
> cleanup pass starts from, not a block on it.
>
> **On an owner left with no scope.** A `ScopeAdmin` whose only scope this removes is left owning
> none, which FR-PE-11 describes as a state that should not exist. Their person record is kept
> anyway: they may be given another scope next (UC-21), and destroying a person as a side effect of
> deleting a scope is not something this use case promises. They cannot authenticate meanwhile
> (AF-11e), so the dangling state grants nothing; removing them is UC-10. See §8 of the System
> Requirements Document.

---

### UC-06: Create Person

| Field | Value |
| ------- | ------- |
| **ID** | UC-06 |
| **Name** | Create Person |
| **Actors** | System Admin, Scope Admin |
| **Description** | Register a new person. There are three distinct paths depending on the target role and actor: (a) a `User`, created by a Scope Admin (owner) or System Admin within a specific scope, via `POST /api/scopes/{scopeId}/persons`; (b) a `ScopeAdmin` or `SystemAdmin`, created by a System Admin with no scope, via `POST /api/persons`; or (c) a `ScopeAdmin`, created by an existing owner of a scope (or a System Admin) directly as a co-owner of that scope, via `POST /api/scopes/{scopeId}/owners` |
| **Preconditions** | Actor is authenticated; for paths (a) and (c), the target scope exists and is not logically deleted |
| **Postconditions** | A new person record exists (with a `SCOPE_USER` row for path (a), a `SCOPE_OWNER` row for path (c), and no scope association for path (b)); a verification email is sent |

**Main Flow (path a — Create User in a scope):**

```mermaid
sequenceDiagram
    actor Admin as Scope Admin (owner) / System Admin
    participant API as Heimdall API
    participant DB as Database
    participant ES as Email Service

    Admin->>API: POST /api/scopes/{scopeId}/persons { name, email, password }
    API->>API: Validate input
    API->>DB: Verify scope exists and is not logically deleted
    DB-->>API: Scope found
    API->>DB: Check email uniqueness within scope
    DB-->>API: Email is unique
    API->>API: Generate random Salt
    API->>API: Hash password using Salt
    API->>DB: Insert person record { PasswordHash, Salt, RoleId = User }
    API->>DB: Insert SCOPE_USER row { ScopeId, PersonId }
    DB-->>API: Person created
    API->>API: Generate email verification token
    API->>DB: Store verification token
    API->>ES: Send verification email
    ES-->>API: Email queued
    API-->>Admin: 201 Created { person }
```

1. Scope Admin (an owner of the scope) or System Admin sends a request with person data (name, email, password) targeting a scope.
2. The system validates all fields and verifies the scope exists and is not logically deleted.
3. The system checks that the email is unique within the scope.
4. The system generates a random `Salt` and hashes the password using it.
5. The system creates the person record with `RoleId = User`, `IsDeleted = false`, `EmailVerified = false`, storing `PasswordHash` and `Salt` as byte arrays, and inserts a `SCOPE_USER` row linking the person to the scope.
6. The system generates a verification token and sends a verification email.
7. The system returns the created person (excluding `PasswordHash` and `Salt`).

**Main Flow (path b — Create Scope Admin / System Admin, no scope):**

1. System Admin sends a request to `POST /api/persons` with person data (name, email, password, roleId referencing `ScopeAdmin` or `SystemAdmin`).
2. The system validates all fields and verifies the email is not already held by another
   `ScopeAdmin` or `SystemAdmin` anywhere in the system (FR-PE-09).
3. The system generates a random `Salt` and hashes the password using it.
4. The system creates the person record with the requested `RoleId`, `IsDeleted = false`, `EmailVerified = false`. No `SCOPE_OWNER` or `SCOPE_USER` row is created (a `ScopeAdmin` created this way becomes an owner separately, via UC-21).
5. The system generates a verification token and sends a verification email.
6. The system returns the created person.

**Main Flow (path c — Scope Admin creates a new co-owner):**

```mermaid
sequenceDiagram
    actor Owner as Scope Admin (owner) / System Admin
    participant API as Heimdall API
    participant DB as Database
    participant ES as Email Service

    Owner->>API: POST /api/scopes/{scopeId}/owners { name, email, password }
    API->>API: Validate input
    API->>DB: Verify scope exists and is not logically deleted
    DB-->>API: Scope found
    API->>DB: Check email uniqueness among admins system-wide
    DB-->>API: Email is unique
    API->>API: Generate random Salt
    API->>API: Hash password using Salt
    API->>DB: Insert person record { PasswordHash, Salt, RoleId = ScopeAdmin }
    API->>DB: Insert SCOPE_OWNER row { ScopeId, PersonId }
    DB-->>API: Person created
    API->>API: Generate email verification token
    API->>DB: Store verification token
    API->>ES: Send verification email
    ES-->>API: Email queued
    API-->>Owner: 201 Created { person }
```

1. A Scope Admin who owns the scope, or a System Admin, sends a request with person data (name, email, password) targeting the scope.
2. The system validates all fields and verifies the target scope exists and is not logically deleted.
3. The system checks that the email is not already held by another `ScopeAdmin` or `SystemAdmin`
   anywhere in the system (since `ScopeAdmin` emails are not scoped — FR-PE-09).
4. The system generates a random `Salt` and hashes the password using it.
5. The system creates the person record with `RoleId = ScopeAdmin`, `IsDeleted = false`, `EmailVerified = false`, and inserts a `SCOPE_OWNER` row linking the person to the scope as a co-owner.
6. The system generates a verification token and sends a verification email.
7. The system returns the created person.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-06a | Email already belongs to a `User` of the target scope (path a), or to a `ScopeAdmin`/`SystemAdmin` anywhere in the system (paths b, c) — see FR-PE-09 | Return `409 Conflict` |
| AF-06b | Scope not found or logically deleted (paths a, c) | Return `404 Not Found` |
| AF-06c | Actor other than System Admin attempts path (b) | Return `403 Forbidden` |
| AF-06d | Invalid input | Return `400 Bad Request` |
| AF-06e | Scope Admin attempts path (a) or (c) on a scope they do not own | Return `403 Forbidden` |
| AF-06f | Path (a) in a billed scope whose paying account is not in force, or whose users are at or past the plan's limit (FR-BI-05); a System Admin is limited too | `403 Forbidden` — "Your account has no active plan.", "Your account's payment is overdue." while the account is `PastDue` (FR-BI-17), or "Your plan's user limit is reached." Nothing is created. While the account is `Suspended`, the refusal is `402 Payment Required` — "This account is suspended." (FR-BI-05), a System Admin's included: a suspended account takes no new user, whoever creates it |
| AF-06g | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin passes this ownership check, but path (a) then refuses them at AF-06f with the same answer |

---

### UC-07: View Person

| Field | Value |
| ------- | ------- |
| **ID** | UC-07 |
| **Name** | View Person |
| **Actors** | System Admin, Scope Admin, User |
| **Description** | Retrieve a person's details or list persons. There are five distinct reads: (a) a single person by ID, via `GET /api/persons/{id}`; (b) the `User` persons of a scope, via `GET /api/scopes/{scopeId}/persons`; (c) the owners of a scope, via `GET /api/scopes/{scopeId}/owners`; (d) the persons who may own a scope, via `GET /api/persons/scope-admins`; or (e) the system's System Admins, via `GET /api/persons/system-admins` |
| **Preconditions** | Actor is authenticated; for reads (b) and (c), the target scope exists and is not logically deleted; for read (d), the scope named for exclusion — if any — exists and is not logically deleted |
| **Postconditions** | Person information is returned, never including `PasswordHash` or `Salt` |

**Main Flow (read a — person by ID):**

1. Actor requests a person by ID.
2. The system loads the person, excluding logically deleted persons unless `includeDeleted` is explicitly requested (FR-PE-08).
3. The system checks authorization, allowing the read when any of the following holds:
   - The actor is a System Admin — they may view any person.
   - The actor is the requested person — every actor may view their own record.
   - The actor is a Scope Admin and the requested person is a `User` of a scope the actor owns.
   - The actor is a Scope Admin and the requested person is another Scope Admin co-owning one of the actor's scopes.
4. The system returns the person data (excluding `PasswordHash` and `Salt`). The scopes the person owns are listed in full to a System Admin and to the person themselves; to a Scope Admin reading somebody else, only the scopes the actor owns too (FR-PE-19).

**Main Flow (read b — list the Users of a scope):**

1. A System Admin or a Scope Admin requests the Users of a scope, optionally filtering by name or email and paging the result (FR-PE-04).
2. The system verifies the scope exists and is not logically deleted.
3. The system verifies the actor may read the scope: a System Admin always may; a Scope Admin must own it.
4. The system returns the scope's `User` persons, excluding logically deleted persons unless explicitly requested. The scope's owners are not part of this listing. Each person's scope ownerships are reported as in read a (FR-PE-19).

**Main Flow (read c — list the owners of a scope):**

1. A System Admin or a Scope Admin requests the owners of a scope, optionally filtering by name or email and paging the result (FR-PE-04).
2. The system applies the same scope and authorization checks as read (b).
3. The system returns the scope's owners, excluding logically deleted persons unless explicitly requested. The scope's Users are not part of this listing. Each owner's scope ownerships are reported as in read a (FR-PE-19): to a Scope Admin, the scopes the owner shares with them, this one among them.

**Main Flow (read d — list the system's Scope Admins):**

1. A System Admin or a Scope Admin requests the persons who may own a scope, optionally filtering by name or email, optionally naming a scope whose current owners are to be excluded, and paging the result (FR-PE-12).
2. If a scope was named for exclusion, the system verifies it exists, is not logically deleted, and that the actor may manage it: a System Admin always may; a Scope Admin must own it.
3. The system returns every `ScopeAdmin` person that is not logically deleted — and, for a System Admin caller, every such `SystemAdmin` person too — less the named scope's current owners if one was named, projected to the person's identifier, name, and email only.

**Main Flow (read e — list the system's System Admins):**

1. A System Admin requests the system's `SystemAdmin` persons, optionally filtering by name or email and paging the result (FR-PE-13).
2. The system returns every `SystemAdmin` person that is not logically deleted and whose processing is not restricted, ordered by name, projected to the person's identifier, name, and email only.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-07a | Person not found, or logically deleted and not explicitly requested (read a); target scope not found or logically deleted (reads b, c); scope named for exclusion not found or logically deleted (read d) | Return `404 Not Found` |
| AF-07b | Actor not authorized to view the requested person (read a); actor is not an owner of the target scope (reads b, c); actor is not an owner of the scope named for exclusion (read d) | Return `403 Forbidden` |
| AF-07c | The actor is an owner other than the holder of a scope billed to a `Suspended` account (FR-BI-22), and reads a `User` of that scope (read a), the scope's Users or owners (reads b, c), or names it for exclusion (read d) | `402 Payment Required` — "This account is suspended." The holder and a System Admin read as before. A Scope Admin co-owning the scope is not the scope's data: read a answers them as before |

> **On read d being open to a Scope Admin.** Read a's visibility rule lets a Scope Admin see only
> the Scope Admins co-owning the scopes they own. Read d is deliberately wider: the client's UI-14
> (Manage scope owners, specified in the `heimdall-ui` repository) has a Scope Admin add a co-owner
> through UC-21, and that person by definition does not own the scope yet, so under read a's rule
> that person could never be found and the flow could not be completed at all. What makes the widening
> safe is the projection, not the audience — identifier, name, and email, and nothing else. A Scope
> Admin learns that an administrator with a given address exists, which they can already establish
> by submitting that address to UC-06 path c and reading the duplicate-email refusal. The
> exclusion parameter is gated separately, because it is a different question: subtracting a
> scope's owners from a list reveals them by comparison, so only an actor entitled to manage that
> scope may ask for it.

> **On read e being System Admin only.** Read d already offers System Admins to a System Admin
> caller, but mixed with the Scope Admins and with no role to tell them apart, because it answers a
> different question — who may own a scope. Read e answers who else holds full access to the
> deployment. Its only actor is the System Admin, and the endpoint's
> `[RoleRequirement(SystemAdmin)]` settles that: a `ScopeAdmin` or `User` is refused with `403`
> before the handler runs, and an unauthenticated caller with `401`. No data-dependent rule is left,
> which is why read e adds no alternative flow — the same reasoning UC-35 and UC-43 follow. A Scope
> Admin is excluded because a System Admin's address is not tenant-facing, the reason read d
> withholds System Admins from them too.

---

### UC-08: Update Person

| Field | Value |
| ------- | ------- |
| **ID** | UC-08 |
| **Name** | Update Person |
| **Actors** | System Admin, Scope Admin, User |
| **Description** | Modify person's name, email, or role |
| **Preconditions** | Actor is authenticated; person exists and is not logically deleted |
| **Postconditions** | Person record is updated. When the email changed, every token the person held is revoked (FR-AU-11), every live password-reset and verification link is retired (FR-PE-17), and the previous address has been sent a notice (FR-PE-15) |

**Main Flow:**

1. Actor sends an update request to `PUT /api/persons/{id}` with the person ID and new values. `Name`
   and `Email` are replaced; `RoleId` is optional and, when omitted, leaves the role unchanged. An
   actor changing their **own** email also sends `currentPassword`, and `twoFactorCode` when their
   two-factor authentication is active (step 4).
2. The system validates the input.
3. The system checks authorization, allowing the update when any of the following holds:
   - The actor is a System Admin — they may update any person, including `RoleId`.
   - The actor **is** the person being updated — every actor may update their own name and email.
   - The actor is a Scope Admin and the person is a `User` of a scope the actor owns — name and email
     only; a Scope Admin may never change `RoleId`.
4. If email changes — compared exactly, after trimming, so a change of case is a change too:
   - When the actor **is** the person being updated, the system first re-authenticates them
     (FR-PE-14): `currentPassword` must match their password, checked as UC-39 checks it (AF-08h), and
     when their two-factor authentication is active, `twoFactorCode` must be a current authenticator-app
     or email code or an unused recovery code, checked as UC-38 checks it (AF-08i). A recovery code is
     spent, as everywhere. No endpoint sends an email code to a signed-in caller, so a person whose only
     method is Email uses a recovery code here. This happens before the uniqueness check, so a caller without them learns
     nothing about the new address. An administrator changing someone else's email presents no
     credential of that person: their own authorisation (step 3) covers it. A change of name alone asks
     for nothing.
   - The system checks uniqueness per FR-PE-09 — among the scope's `User`s for a `User`, among all
     `ScopeAdmin`/`SystemAdmin` persons for an admin, evaluated against the role the person will hold
     after this update — and resets `EmailVerified = false`, **unless the new address differs from the old
     one only in case**: addresses compare case-insensitively everywhere in the system (sign-in,
     recovery, uniqueness), so it is the same mailbox and keeps its verification. Everything else in this
     step still applies to it. No verification email is sent — issuing a
     fresh token is UC-14 / UC-15's responsibility.
   - The system retires every live password-reset link and verification link the person holds
     (FR-PE-17): they were mailed to the address being replaced. It does so before the new address
     is saved and again immediately after, before the notice below, for any mailed to the old
     address in between; a reset or verification that read the person before the change writes only
     while the address is the one it read, so it cannot write after the change (FR-PR-08, FR-EV-08).
     Following a retired link answers UC-13's AF-13b or UC-14's AF-14b.
   - Just before the update is saved, the system replaces the person's security stamp, which revokes
     every token they hold (FR-AU-11) — whoever made the change — and replaces it once more after the
     save. The first replacement means a save that fails costs one extra sign-in rather than leaving
     old sessions live; the second ends any session opened while the save was in flight. The new
     address is stored trimmed; an address that differs only by surrounding whitespace is no change and
     is not written. An actor who changed their own email is answered `200 OK`, but the token that made
     the request is revoked with the rest: the client signs in again, with the new address.
   - The system sends a notice to the **previous** address (FR-PE-15): the account's email was changed,
     and if that was not the person, they should contact an administrator. The notice names neither the
     new address nor any link. A failed delivery is logged and does not fail the update.
5. If `RoleId` changes (System Admin only), the system supports **only a change to `SystemAdmin`**,
   and removes the person's `SCOPE_USER` row, since a System Admin is a member of no scope (FR-PE-10).
   Their `SCOPE_OWNER` rows are kept: a System Admin may be a named owner (FR-SC-08), and keeping them
   is what keeps a scope the person owned, and the applications they own, with a valid owner. So the
   promotion never strips a scope of an owner and NFR-12 does not refuse it. No change made here
   demotes a System Admin, so none can leave the system without an active one (NFR-32): the last
   System Admin changing their own role is refused by AF-08f like anyone else. Any other target role is
   refused: making someone a `ScopeAdmin` requires
   naming the scope they will own (FR-PE-11) and making someone a `User` requires naming the scope
   they will join (FR-PE-02), neither of which this request carries. Those transitions belong to
   UC-21 (Add Scope Owner) and UC-23 (Promote User to Scope Owner).
6. The system applies updates and sets `UpdatedAt`. The name is written with `UpdatedAt` alone, and only
   while the person is not logically deleted and still holds the role step 3 authorised against (#205):
   nothing else of the person as read is written back, so a restriction (UC-44) or an erasure request
   (UC-42) made since step 3 stands, a person suspended meanwhile is answered as AF-08a, and one whose role
   changed meanwhile as AF-08l.
7. The system returns the updated person (excluding `PasswordHash` and `Salt`), its scope ownerships reported as UC-07 read a reports them (FR-PE-19).

> **On re-authenticating an email change.** An address change requires proof of identity, because
> account recovery follows the address and a bearer token is not proof that the account holder is
> present. An own email change therefore asks for what UC-39 and UC-42 ask for. The previous address
> is told, so a change its owner did not make does not go unnoticed, and the stamp rotation ends the
> sessions opened before it.
>
> **On FR-RO-05.** FR-RO-05 states that Scope Admins may assign the `User` role to persons within
> their scope. That is satisfied by UC-06 path (a), where a Scope Admin creates a person in a scope
> they own with `RoleId = User`. UC-08 keeps role changes System-Admin-only, per step 3 and AF-08c.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-08a | Person not found or logically deleted | Return `404 Not Found` |
| AF-08b | New email conflicts within the person's scope, or among admins system-wide (FR-PE-09) | Return `409 Conflict` |
| AF-08c | Unauthorized role change (only System Admin may change `RoleId`) | Return `403 Forbidden` |
| AF-08d | Actor not authorized to update the person at all | Return `403 Forbidden` |
| AF-08e | Invalid input | Return `400 Bad Request` |
| AF-08f | Role change to a role that would require naming a target scope | Return `400 Bad Request` |
| AF-08g | *Retired (#224).* A role change used to remove the person's scope ownerships and was refused when that left a scope with no owner (NFR-12). The promotion now keeps them (step 5), so no role change can leave a scope without an owner | — |
| AF-08h | Actor changes their own email and `currentPassword` is missing or wrong (FR-PE-14), or their re-authentication budget is paused (FR-AU-13) | Return `401 Unauthorized` — "The password or code is incorrect." (UC-39's AF-39b). Nothing is changed |
| AF-08i | Actor changes their own email, their two-factor authentication is active, and `twoFactorCode` is missing, wrong, expired or already used (FR-PE-14) | Return `401 Unauthorized` — "The password or code is incorrect.", the same answer as AF-08h (UC-39's AF-39c). Nothing is changed |
| AF-08j | Actor changes their own email (which mails the previous address, FR-PE-15) and their account-email budget refuses it (FR-PE-16): one such email within the cooldown, or five in the current day-long window. Checked once the password and second factor are accepted, and before a recovery or email code is spent | Return `429 Too Many Requests` — "An email of this kind was sent to you recently. Try again in a few minutes." inside the cooldown, or "You have reached the limit for account emails. Try again later." Nothing is changed or sent, and no recovery or email code is spent; an authenticator-app code was accepted, so its time step is recorded as any accepted one's is (FR-2F-14) and a retry needs the next code |
| AF-08k | Actor changes their own email while their email two-factor method is enabled, active or pending (FR-PE-18). Checked once the password and second factor are accepted | Return `409 Conflict` — "Turn off the email sign-in method before changing your email address." Nothing is charged, changed or sent, and no recovery or email code is spent; an authenticator-app code was accepted, so its time step is recorded as any accepted one's is (FR-2F-14) and a retry needs the next code. The person disables the method (UC-39), or re-initiates a pending setup without it (UC-36), changes the address, and sets the method up again at the new one |
| AF-08l | The email or role changes, and the person no longer holds the address and role the request read — or only the name changes, and the person no longer holds the role the request read — another request changed, deleted or anonymised them meanwhile (#237) | Return `409 Conflict` — "Concurrency conflict: the record was modified or removed by another process."; or "Conflict: a record with the same unique value already exists." when the new address was taken meanwhile (FR-PE-09). Neither the change nor the name is written. As for a failed save, the steps before the write stand: the person's tokens are revoked and their reset and verification links retired, and for an own change the account-email budget is charged and any recovery or email code presented is spent. The client reads the person again before retrying |
| AF-08m | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

---

### UC-09: Logical Delete Person

| Field | Value |
| ------- | ------- |
| **ID** | UC-09 |
| **Name** | Logical Delete Person |
| **Actors** | System Admin, Scope Admin |
| **Description** | Soft-delete a person by setting `IsDeleted = true` |
| **Preconditions** | Actor is authenticated; person exists; the actor is not the person being deleted |
| **Postconditions** | Person's `IsDeleted` is `true`. Nothing else changes: their `SCOPE_USER`/`SCOPE_OWNER` rows, tokens, and owned applications are left untouched (see §8 of the System Requirements Document) |

**Main Flow:**

1. Actor sends `DELETE /api/persons/{id}` for a person.
2. The system loads the person **in any deletion state** — an already-deleted person must be found so
   AF-09b can answer idempotently rather than as a `404`.
3. The system checks authorization: System Admin may delete any person; a Scope Admin may only delete
   a `User` within a scope they own.
4. The system sets `IsDeleted = true` on the person record and stamps `UpdatedAt`.
5. The system returns success, reporting whether the person was already deleted.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-09a | Person not found | Return `404 Not Found` |
| AF-09b | Already logically deleted | Return `200 OK` (idempotent) |
| AF-09c | Actor not authorized to delete the person (a Scope Admin targeting a person who is not a `User` of a scope they own) | Return `403 Forbidden` |
| AF-09d | Actor is the person being deleted | Return `403 Forbidden` |
| AF-09e | Person is the only active owner of one or more **unbilled** scopes, whatever their role: no other owner is live, unrestricted and without an erasure request (NFR-12). Billed scopes never refuse it (AF-09g) | Return `409 Conflict` — "This change would leave a scope without an owner. Add another owner first." |
| AF-09f | Person is the last active System Admin: no other System Admin is live, unrestricted and without an erasure request (NFR-32) | Return `409 Conflict` — "This change would leave the system without an active System Admin. Add another System Admin first." Nothing is written |
| AF-09h | Person holds a customer account with a subscription (`BillingSubscriptionId` set by the configured provider, or by any while billing is off) (FR-BI-18) | Return `409 Conflict` — "The customer account's subscription must be canceled first." Nothing is written. The person cancels it in the payment provider's customer area (UC-78); once the provider's cancellation event arrives (UC-79) the subscription is forgotten and the deletion proceeds. Checked before AF-09g, under the account's row lock: a checkout the provider completed while the deletion waited for the lock refuses it too |
| AF-09g | Person holds a customer account (FR-BI-07) | In the same transaction, every live billed scope the person alone owns — their account's, or another account's they are the last owner of who isn't deleted — is logically deleted as UC-04 does, with its Users, Google Users and applications, and the account becomes `NoPlan` with any free grant cleared. A billed scope with another owner who isn't deleted (restricted or awaiting erasure included) stays, frozen if their own account pays for it, untouched otherwise: its users keep working, and new users and scopes are refused until a System Admin moves it (UC-82). The account is written under its row lock — the lock the provider's events (UC-79), a grant (UC-80) and the billing pass take — taken after the scopes' locks, and read again under it: the write is made on the account as the last of them committed it. The actor reads what will happen first from `GET /api/persons/{id}/deletion-impact`, whose `subscriptionBlocks` says whether AF-09h refuses it |
| AF-09i | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is deleted. The holder and a System Admin delete as before |

> **On AF-09e.** NFR-12 names only *removing* an owner (UC-22) and *hard*-deleting the last owning
> person (UC-10). It is applied to a logical deletion too because a soft-deleted `ScopeAdmin` can no
> longer authenticate, so a scope whose only owner is soft-deleted is effectively ownerless — the
> state NFR-12 exists to prevent. For the same reason a co-owner who is restricted (UC-44) or has
> requested erasure (UC-42) does not count: neither can administer the scope (#211).
>
> **On AF-09f.** AF-09d keeps an administrator from deleting themselves, but not from deleting the
> other one: two System Admins deleting each other at once each passed AF-09d, and no administrator was
> left. The check and the deletion hold the System Admin set's lock (NFR-32, #203), so the second of
> two such requests waits for the first and is refused. A restricted or erasure-requesting
> administrator does not count as the one that remains, since neither can administer the system.
>
> **On the order of AF-09b and AF-09e.** An already-deleted person is answered before the last-owner
> check runs. Such an owner is already out of the scope, so re-checking would turn the idempotent
> success AF-09b requires into a conflict.
>
> **On AF-09d.** UC-09 grants a System Admin the right to delete "any person", which would literally
> include themselves. Self-deletion is refused so a single call cannot lock an administrator out of
> the system.

---

### UC-10: Hard Delete Person

| Field | Value |
| ------- | ------- |
| **ID** | UC-10 |
| **Name** | Hard Delete Person |
| **Actors** | System Admin |
| **Description** | Permanently remove a person record from the database |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role; person exists; the actor is not the person being deleted; if the person owns any scope, removing them must not leave it without an owner |
| **Postconditions** | Person record, all associated tokens, their `SCOPE_USER`/`SCOPE_OWNER` rows, and any applications they own are permanently removed |

**Main Flow:**

1. System Admin sends a hard delete request to `DELETE /api/persons/{id}/hard`.
2. The system loads the person **in any deletion state** — a logically deleted person is exactly what a
   cleanup pass starts from, so soft deletion must not block a hard one.
3. If the person owns any scope, the system verifies that every scope they own has at least one other owner.
4. The system records a tombstone for the person in `ERASED_SUBJECT` — their `PublicId`, that it was a person, and when — before anything is deleted, so the audit entries naming them, this hard delete's own among them, can still be cleared once the row is gone (NFR-21, #195). A retry records it again without error.
5. The system permanently deletes all tokens (password reset, email verification) associated with the person.
6. The system permanently deletes any applications owned by the person.
7. The system removes the person's `SCOPE_USER` row (if a `User`) or `SCOPE_OWNER` rows (if they own any scope).
8. The system permanently deletes the person record.
9. The system returns success, reporting how many applications and tokens went with the person.

Steps 4 to 8 are one transaction (#212): if any of them fails, nothing is removed — the person keeps every
application and token, and no tombstone is left for a person who still exists.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-10a | Person not found | Return `404 Not Found` |
| AF-10b | Person is the only active owner of one or more **unbilled** scopes: no other owner is live, unrestricted and without an erasure request (NFR-12). Billed scopes never refuse it (AF-10e) | Return `409 Conflict` — "This change would leave a scope without an owner. Add another owner first." |
| AF-10c | Actor is the person being deleted | Return `403 Forbidden` |
| AF-10d | Person is a live System Admin and the last active one: no other System Admin is live, unrestricted and without an erasure request (NFR-32) | Return `409 Conflict` — "This change would leave the system without an active System Admin. Add another System Admin first." Nothing is removed. A logically deleted System Admin is no longer one of the set, so hard-deleting them is not refused |
| AF-10f | Person holds a customer account with a subscription (`BillingSubscriptionId` set by the configured provider, or by any while billing is off) (FR-BI-18) | Return `409 Conflict` — "The customer account's subscription must be canceled first." Nothing is removed. Checked before AF-10e, under the row locks of the accounts it writes, as AF-09h |
| AF-10e | Person holds a customer account (FR-BI-07) | Before the person row goes, in the same transaction, the billed scopes the person alone owns, live or logically deleted, are hard-deleted as UC-05 does. If no billed scope remains, the account is deleted; otherwise it stays holderless (`PersonId` null) and its scopes frozen. The accounts it writes — the person's, and those its purge may leave empty — are written under their row locks, taken after the scopes' locks and in ascending id order, as in AF-09g. The actor reads what will happen first from `GET /api/persons/{id}/deletion-impact?permanent=true`, which also lists the logically deleted billed scopes the purge takes and counts every member of each, deleted or not, and whose `subscriptionBlocks` says whether AF-10f refuses it |

> **On AF-10c.** UC-10 grants a System Admin the right to remove a person, which would literally include
> themselves. Self-deletion is refused so a single, irreversible call cannot destroy the caller's own
> account. UC-09 refuses the same thing for the same reason (AF-09d).
>
> **On AF-10b and an already-deleted target.** The last-owner check runs even when the person is
> *already* logically deleted — deliberately the opposite of UC-09, where the idempotent AF-09b is
> answered before the guard. NFR-12 names hard-deleting the last owning person outright, and applying
> the guard unconditionally keeps every scope backed by at least one `SCOPE_OWNER` row. Removing a
> soft-deleted sole owner therefore takes two steps: add another owner (UC-21) or hard-delete the scope
> (UC-05) first.
>
> **On the cascade.** Hard deletion is the mirror image of UC-09: where a logical deletion touches
> nothing but the flag, this removes the person's tokens, the applications they own (NFR-11), and their
> join rows (System Requirements Document §8). Google Users are unaffected — they belong to a scope
> rather than to a person, and cannot own an application.

---

### UC-11: Login

| Field | Value |
| ------- | ------- |
| **ID** | UC-11 |
| **Name** | Login (Authenticate) |
| **Actors** | Anonymous, User, Scope Admin, System Admin |
| **Description** | Authenticate a person with email and password to obtain a token. A `User` must also provide their scope ID, since their email is only unique within that scope; a `ScopeAdmin` or `SystemAdmin` logs in with email and password only |
| **Preconditions** | None |
| **Postconditions** | An authentication token is issued, and the response reports whether the person's email is verified |

**Main Flow (User):**

```mermaid
sequenceDiagram
    actor U as User
    participant API as Heimdall API
    participant DB as Database

    U->>API: POST /api/auth/login { email, password, scopeId }
    API->>DB: Find SCOPE_USER person by email and scopeId
    DB-->>API: Person found { PasswordHash, Salt, RoleId }
    API->>API: Hash provided password using stored Salt
    API->>API: Compare computed hash to stored PasswordHash
    API->>API: Check IsDeleted == false
    API->>API: Check scope.IsDeleted == false
    API->>API: Generate JWT token { personId, role, scopeId }
    API-->>U: 200 OK { token, expiresAt, emailVerified }
```

**Main Flow (Scope Admin / System Admin):**

```mermaid
sequenceDiagram
    actor A as Scope Admin / System Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: POST /api/auth/login { email, password }
    API->>DB: Find person by email (system-wide)
    DB-->>API: Person found { PasswordHash, Salt, RoleId }
    API->>API: Hash provided password using stored Salt
    API->>API: Compare computed hash to stored PasswordHash
    API->>API: Check IsDeleted == false
    API->>DB: If ScopeAdmin, load owned ScopeIds and check at least one is live and not billed to a Suspended account they do not hold
    API->>API: Generate JWT token { personId, role, ownedScopeIds? }
    API-->>A: 200 OK { token, expiresAt, emailVerified }
```

1. Caller sends email and password to `POST /api/auth/login` (a `User` also sends their scope ID). The endpoint is open to anonymous callers — it is where every other endpoint's token comes from.
2. The system locates the person: a `User` is looked up by email within the given scope; a `ScopeAdmin`/`SystemAdmin` is looked up by email system-wide. Emails are compared case-insensitively, and the lookup does not filter logically deleted persons — AF-11c rejects them at step 4.
3. The system hashes the provided password using the person's stored `Salt` and compares it to the stored `PasswordHash`.
4. The system confirms the person is not logically deleted.
5. For a `User`, the system confirms their scope is not logically deleted. For a `ScopeAdmin`, the system confirms at least one owned scope is not logically deleted and not billed to a `Suspended` account they do not hold (FR-BI-22), unless they hold a customer account (AF-11e).
   If processing of the person is restricted (NFR-24), steps 4 and 5 do not apply and the login ends in AF-11i instead.
6. If the person does not have active two-factor authentication (`TWO_FACTOR_AUTH.IsActive`), the system generates and returns the full authentication token containing the person's `PublicId`, display name and role, plus: the scope's `PublicId` for a `User`; the list of owned scopes' `PublicId`s for a `ScopeAdmin` — only those not logically deleted and not billed to a `Suspended` account the person does not hold (FR-BI-22); no scope claim for a `SystemAdmin`. The response also reports when the token expires. Every token issued to a person — this one, AF-11g's challenge token and AF-11i's subject-rights-only token — also carries the person's current security stamp, and is refused on every later request once the stamp has been replaced by a credential change (FR-AU-11). If the person does have active two-factor authentication, go to AF-11g instead.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-11a | Person not found | Return `401 Unauthorized` |
| AF-11b | Password mismatch | Return `401 Unauthorized` |
| AF-11c | Person is logically deleted | Return `401 Unauthorized` |
| AF-11d | User's scope is logically deleted | Return `401 Unauthorized` |
| AF-11e | Scope Admin's owned scopes are all logically deleted, or billed to a `Suspended` account they do not hold (FR-BI-22), and they hold no customer account | Return `401 Unauthorized`. A Scope Admin holding a customer account signs in with no live scope (FR-BI-12), as a new customer does |
| AF-11f | Email missing or malformed, or password missing | Return `400 Bad Request` |
| AF-11g | Person has active two-factor authentication (FR-2F-07) | Return `200 OK` with a short-lived challenge token and the available second-factor methods, instead of the full authentication token; if the Email method is enabled, also send a fresh email code (FR-2F-08). See UC-38 for how the login is completed |
| AF-11h | The person's account is locked out after ten consecutive failed password attempts (FR-AU-09); the tenth attempt locks the account when it is counted, and a correct password on that tenth attempt still signs in and clears the lock | Return `401 Unauthorized`, the same answer and the same message as AF-11a through AF-11e |
| AF-11i | The password checks out and processing of the person is restricted (NFR-24, UC-44), whether or not they are logically deleted | Return `200 OK` with a **subject-rights-only token** and `processingRestricted: true`, instead of the full token. The token names the person and their role and claims no scope; it is accepted only by UC-41, UC-42, UC-44 and UC-45, and every other endpoint answers it `403 Forbidden`. A person with active two-factor authentication gets AF-11g's challenge first, and UC-38 ends the same way |
| AF-11j | The password checks out, the person is a `User`, and their scope is billed to an account that is `Suspended` (FR-BI-22); also at the end of UC-38, once the second factor checks out | `402 Payment Required` — "This app isn't available right now." A wrong password is AF-11b as before: the answer is given only to someone holding the credential, and says nothing of billing |

> **On the lockout.** AF-11h joins the collapse deliberately. Answering it distinctly would tell an
> anonymous caller that an address is registered *and* that they have made it stop responding,
> which is the pair of facts the uniform rejection exists to withhold. FR-AU-10 keeps the timing
> uniform too, so the lockout is not detectable by how quickly the refusal arrives. It expires on
> its own after fifteen minutes — no operator action clears it — because reaching the threshold
> needs nothing but wrong guesses, and a lock that persisted would hand any caller a denial of
> service against any address they know.
>
> **On the single rejection.** AF-11a through AF-11e are five different conditions with one
> indistinguishable response: the same `401` and the same message. Telling them apart would turn the
> login endpoint into a directory — confirming which emails are registered, which accounts have been
> deleted, and which scopes still exist — to a caller who has proved nothing. UC-12 takes the same
> position for password recovery.
>
> **On AF-11i.** A restriction used to be a refusal here, folded into the uniform `401`. That left
> a restricted subject only the token they held when they asked for it — an hour by default — to
> lift their own restriction (UC-45), export (UC-41) or erase (UC-42); after that only a System Admin
> could act for them. A token confined to those four endpoints gives the subject their rights back
> without letting the restricted record be processed for anything else. It comes after the password
> and lockout checks, so only someone holding the credential learns that the account is restricted,
> and it skips the deletion and scope checks because a suspended subject keeps their rights until
> the record is anonymised (NFR-20), and a token that claims no scope has no scope to check. It stays
> confined once the restriction is lifted: the subject signs in again for a full token.
>
> **On AF-11f.** NFR-10 requires every input to be validated, so a request missing an email or
> password is refused as malformed before any lookup happens. The validation deliberately stops
> short of a minimum password length, unlike person creation: at login a short password is a wrong
> password (401), and answering `400` to it would tell the caller their guess was too short to be
> anyone's password.

---

### UC-12: Password Recovery

| Field | Value |
| ------- | ------- |
| **ID** | UC-12 |
| **Name** | Request Password Recovery |
| **Actors** | Anonymous |
| **Description** | Request a password reset email |
| **Preconditions** | None |
| **Postconditions** | A password reset token is generated and emailed to the person |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant DB as Database
    participant ES as Email Service

    U->>API: POST /api/auth/password-recovery { email, scopeId?, scopeAdmin? }
    API->>DB: Find person by email (and scopeId, if provided, for a User, or with scopeAdmin for the scope's owner)
    DB-->>API: Person found
    API->>API: Generate time-limited reset token
    API->>DB: Store reset token
    API->>ES: Send recovery email with reset link
    ES-->>API: Email queued
    API-->>U: 200 OK "If the email exists, a reset link has been sent"
```

1. Caller provides their email (and scope ID, if they are a `User`, since email is only unique within a scope for Users). A `ScopeAdmin` may name a scope they own, with `scopeAdmin: true` (FR-PR-09).
2. The system locates the person: with a scope ID, a `User` of that scope, or with `scopeAdmin` a `ScopeAdmin` who owns it; without one, an administrator.
3. The system generates a time-limited password reset token.
4. The system stores the token and sends a recovery email.
5. The system returns a generic success message (does not reveal whether the email exists).

Steps 2 to 4 run after step 5, outside the request: the API validates the request, queues it, and
answers; a background worker then does the lookup, the token and the email (FR-PR-02). The answer
is therefore identical in time as well as in content for a registered and an unknown address —
while the work ran on the request, a registered address answered a Mailgun round trip later, which
gave away exactly what AF-12a withholds. The queue lives in memory, so a restart drops pending
requests; a person who receives nothing asks again, as for any email that does not arrive.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-12a | Email not found, or the person is logically deleted, restricted (NFR-24), or cannot sign in because their scope or scopes are deleted; with `scopeAdmin`, also no scope ID, a scope the person does not own or that is deleted, or a `SystemAdmin` | Return `200 OK` with the same generic message, in the same time (prevents enumeration). No token is issued and nothing is sent |
| AF-12b | A reset token was issued for the person within the cooldown (`HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`, five minutes by default), by an earlier request or by UC-52, used or not (FR-PR-07) | Return `200 OK` with the same generic message. Nothing is issued or sent; the link already mailed keeps working |

> **A Scope Admin's own recovery (FR-PR-09).** An application on Heimdall whose owner is the Scope Admin of its
> scope relays that owner's recovery too, and the owner should see that application, not Heimdall. A scope ID alone
> cannot say so: one address can be a `User` of a scope and the Scope Admin who owns it, so `scopeAdmin: true` says
> which is meant. The email then comes from the scope's sender and links to the scope's reset page, but only while
> the admin is the scope's only live owner: any owner may set that page, and a co-owner's page must never receive
> another owner's token (TH-72). A co-owned scope's admin gets Heimdall's own reset page, still from the scope's
> sender. A `SystemAdmin` is never sought this way, even one who owns the scope, so a System Admin's token never
> passes through a scope's page. Everything that does not match is AF-12a, answered before the lookup like every
> request, so nothing is learned about who owns a scope.

---

### UC-13: Reset Password

| Field | Value |
| ------- | ------- |
| **ID** | UC-13 |
| **Name** | Reset Password |
| **Actors** | Anonymous |
| **Description** | Set a new password using a valid reset token |
| **Preconditions** | A valid, non-expired reset token exists |
| **Postconditions** | Person's password is updated; the token is marked as used, and so is every other live reset token of the person; every token the person held is revoked (FR-AU-11) |

**Main Flow:**

1. Caller provides the reset token and a new password.
2. The system validates the token (exists, its person may still be acted on, not expired, not used).
   The person is checked by UC-12's rule as they stand now (FR-PR-08, AF-13e).
3. The system generates a new random `Salt` and hashes the new password using it.
4. The system marks the token as used, then writes the new `PasswordHash` and `Salt` together with a
   fresh security stamp, which revokes every token issued to the person before the reset (FR-AU-11) —
   full, challenge and subject-rights-only alike. It is one conditional write that repeats step 2's
   checks on the person and requires the address they were read with, so no sign-in can read the new
   password beside the old stamp, and a write refused because the person changed meanwhile leaves the
   person, stamp included, as it was (answered as AF-13e). Marking the token and writing the password
   are one transaction: if the write fails, neither is kept, and the same link can be followed again
   (#209). The person's other live reset tokens are marked as used in that transaction too (#427): once a
   reset has changed the password, no other reset link of the person works, for nothing else ends one (a
   link carries no security stamp). If they cannot be retired, nothing of the reset is kept, the answer is
   that failure's, and the same link can be followed again. A write refused because the person changed
   retires none of them. The transaction takes the locks of the person's live links first, in ascending id
   order, and then the person's row, the order the hard deletions take them in (NFR-33): another link of
   the same person followed at the same moment waits for them, and is then answered AF-13b.
5. The system returns success. The person signs in again with the new password; a session opened with
   the old one, by them or by anybody else, ends at its next request.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-13a | Token expired | Return `400 Bad Request` — "Token expired" |
| AF-13b | Token already used — including by a request carrying the same token at the same time (NFR-27): exactly one of them sets a password — or retired by the reset another of the person's links made (step 4) | Return `400 Bad Request` — "Token already used" |
| AF-13c | Token not found | Return `400 Bad Request` — "Invalid token" |
| AF-13d | New password fails validation | Return `400 Bad Request` with validation errors |
| AF-13e | The token's person may no longer be acted on: since the link was mailed they were put under a restriction on processing (NFR-24), logically deleted or anonymised, or can no longer sign in (FR-AU-06, FR-AU-07); checked before the token's expiry and use, and again by the write in step 4 (FR-PR-08) | As AF-13c: `400 Bad Request` — "Invalid token". Nothing is written, the token included, so a restricted record is preserved |

---

### UC-14: Email Verification

| Field | Value |
| ------- | ------- |
| **ID** | UC-14 |
| **Name** | Verify Email |
| **Actors** | Anonymous (via email link) |
| **Description** | Confirm a person's email address |
| **Preconditions** | A valid, non-expired verification token exists |
| **Postconditions** | Person's `EmailVerified` is set to `true`; the token is marked as used |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Person
    participant API as Heimdall API
    participant DB as Database

    U->>API: POST /api/auth/verify-email { token }
    API->>DB: Find verification token
    DB-->>API: Token found
    API->>API: Validate token (not expired, not used)
    API->>DB: Set person.EmailVerified = true
    API->>DB: Mark token as used
    DB-->>API: Updated
    API-->>U: 200 OK "Email verified"
```

1. Person clicks the verification link which calls the API with the token.
2. The system locates and validates the token, and checks the person by UC-12's rule as they stand
   now (FR-EV-08, AF-14d).
3. The system sets `EmailVerified = true` on the person record, in one conditional write that repeats
   step 2's checks and requires the address the person was read with.
4. The system marks the token as used — in the same transaction as step 3, so if the write fails neither
   is kept and the same link can be followed again (#209) — and then marks the person's other live
   verification tokens as used, which is clean-up: a failure there is logged and does not change the
   answer.
5. The system returns success.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-14a | Token expired | Return `400 Bad Request` — "Token expired" |
| AF-14b | Token already used — including by a request carrying the same token at the same time (NFR-27) | Return `400 Bad Request` — "Token already used" |
| AF-14c | Token not found | Return `400 Bad Request` — "Invalid token" |
| AF-14d | The token's person may no longer be acted on, as UC-13's AF-13e (FR-EV-08) | As AF-14c: `400 Bad Request` — "Invalid token". Nothing is written, the token included |

> **A token may name a pending registration.** A token that matches no verification token is looked up among pending registrations (UC-47). If one matches, the request must also carry `password`, the one chosen at sign-up (FR-SR-09), and with it the confirmation creates the account: the system checks the password, claims the row, re-checks that the scope is still open and the address still free, creates the `User` with its address verified, and removes the address's other pending registrations. The claim, the re-checks and the creation are one transaction: a refusal or a failed creation puts the registration back, so the link can be followed again until it expires (#209). An expired one answers AF-14a. Without a password the answer is `422 Unprocessable Entity`, and with a wrong one `401 Unauthorized`; neither consumes the registration, so the registrant may try again, but each guess is charged before it is compared, and after 10 wrong passwords the registration is discarded and the token answers AF-14c. A link followed again once the account exists finds no registration and answers AF-14c — "Invalid token" — not AF-14b, which here means only a concurrent request that claimed the registration first. One the system refuses to act on, because the scope closed or the address was taken, also answers AF-14c. `password` is ignored for an ordinary verification token.

---

### UC-15: Resend Verification Email

| Field | Value |
| ------- | ------- |
| **ID** | UC-15 |
| **Name** | Resend Verification Email |
| **Actors** | User, Scope Admin, System Admin |
| **Description** | Resend the email verification message |
| **Preconditions** | Actor is authenticated; email is not already verified |
| **Postconditions** | A new verification token is generated and emailed |

**Main Flow:**

1. Authenticated person requests a new verification email.
2. The system checks that the email is not already verified, and reserves the send against the person's account-email budget (FR-PE-16).
3. The system invalidates any existing verification tokens.
4. The system generates a new time-limited verification token.
5. The system sends the verification email.
6. The system returns success.

Steps 3 and 4 are one transaction (#405), and the email of step 5 is sent only once it is committed: if the new token cannot be stored, the request is answered as any failed write is (`503 Service Unavailable` when the database may accept it later), nothing is mailed and the links already mailed stay valid. The send reserved in step 2 stays charged (FR-PE-16), so the same request inside the cooldown is AF-15b, and a link the person already holds verifies their address meanwhile.

One replacement of a person's links runs at a time (#428). The transaction of steps 3 and 4 first takes a lock of the person's verification links, which an administrator's send for the same person (UC-51) takes too, so of two sends at the same moment the second waits for the first to be committed and then retires the link the first stored. Both links are mailed, and the one mailed last is the one that works, as when the two requests come one after the other; before, each retired only the links it had read and the person was left with two live ones. The lock is of the person's links as a set, not of a row: it is taken before any row, holding nothing, and nothing else takes it, so no request waits for it while holding what another asks for (NFR-33).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-15a | Email already verified | Return `400 Bad Request` — "Email already verified" |
| AF-15b | The person's own requests had an account email sent within the cooldown (`HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`, five minutes by default) — a resend, a setup code or an email-change notice (FR-PE-16) | Return `429 Too Many Requests` — "An email of this kind was sent to you recently. Try again in a few minutes." Nothing is retired or sent, so the link already mailed keeps working |
| AF-15c | The person's own requests have had five account emails sent in the current day-long window (FR-PE-16) | Return `429 Too Many Requests` — "You have reached the limit for account emails. Try again later." Nothing is retired or sent |

> **On the cooldown and the rate limit.** The endpoint mails the account's own address on every
> successful call, and a bearer token is all it asks for, so without a bound whoever held one could
> mail that address once per request — and the address may be one the account holder set without
> proving it. The resend shares one budget with the person's other self-service account mail (FR-PE-16),
> reserved by one write before anything is sent, so even a burst of simultaneous requests sends one.
> A link an administrator sent (UC-06, UC-51) is not charged to it, so the person may still ask once
> straight after. The endpoint is also under the credential endpoints' rate limit, whose own `429` is
> "Too many requests." with a `Retry-After` header.

---

### UC-16: Create Application

| Field | Value |
| ------- | ------- |
| **ID** | UC-16 |
| **Name** | Create Application |
| **Actors** | System Admin, Scope Admin |
| **Description** | Register a new application (a non-person identity representing another system) within a scope |
| **Preconditions** | Actor is authenticated; target scope exists and is not logically deleted; the owner is an existing, non-logically-deleted `ScopeAdmin` or `SystemAdmin` who owns the scope (via `SCOPE_OWNER`) |
| **Postconditions** | A new application record exists, associated with the scope and owned by the specified owner |

**Main Flow:**

```mermaid
sequenceDiagram
    actor Caller
    participant API as Heimdall API
    participant DB as Database

    Caller->>API: POST /api/scopes/{scopeId}/applications { name, ownerId }
    API->>API: Validate input
    API->>DB: Verify scope exists and is not logically deleted
    DB-->>API: Scope found
    API->>DB: Verify owner is a ScopeAdmin or SystemAdmin with a SCOPE_OWNER row for the scope, and not logically deleted
    DB-->>API: Owner found
    API->>DB: Insert application record
    DB-->>API: Application created
    API-->>Caller: 201 Created { application }
```

1. Caller sends a request with application data (name, ownerId) targeting a scope.
2. The system validates all fields.
3. The system verifies the target scope exists and is not logically deleted.
4. The system verifies the owner is an existing, non-logically-deleted `ScopeAdmin` or `SystemAdmin` who owns the scope.
5. The system creates the application record with `IsDeleted = false`.
6. The system returns the created application.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-16a | Scope not found or logically deleted | Return `404 Not Found` |
| AF-16b | Owner not found, logically deleted, neither a `ScopeAdmin` nor a `SystemAdmin`, or not an owner of the scope (no `SCOPE_OWNER` row) | Return `400 Bad Request` |
| AF-16c | Scope Admin attempts to set an owner other than themself | Return `403 Forbidden` |
| AF-16d | Invalid input | Return `400 Bad Request` |
| AF-16e | Scope Admin does not own the target scope | Return `403 Forbidden` |
| AF-16f | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

---

### UC-17: View Application

| Field | Value |
| ------- | ------- |
| **ID** | UC-17 |
| **Name** | View Application |
| **Actors** | System Admin, Scope Admin |
| **Description** | Retrieve an application's details or list applications within a scope |
| **Preconditions** | Actor is authenticated |
| **Postconditions** | Application information is returned |

**Main Flow:**

1. Actor requests an application by ID, or a list of the applications within a scope.
2. The system checks authorization:
   - System Admin: can view every application, in any scope.
   - Scope Admin: can view only the applications they own. To list a scope's applications they must also own that scope.
3. Logically deleted applications are excluded unless explicitly requested.
4. The system returns application data.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-17a | Application not found, or — when listing — the scope is not found or is logically deleted | Return `404 Not Found` |
| AF-17b | Actor not authorized: a Scope Admin who does not own the requested application, a Scope Admin who does not own the scope being listed, or a `User` | Return `403 Forbidden` |
| AF-17c | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." The holder and a System Admin read as before |

---

### UC-18: Update Application

| Field | Value |
| ------- | ------- |
| **ID** | UC-18 |
| **Name** | Update Application |
| **Actors** | System Admin, Scope Admin |
| **Description** | Modify an application's name or owner |
| **Preconditions** | Actor is authenticated; application exists and is not logically deleted |
| **Postconditions** | Application record is updated |

**Main Flow:**

1. Actor sends an update request with the application ID and new values.
2. The system validates the input.
3. The system checks authorization:
   - System Admin: can update any application.
   - Scope Admin: can update only the applications they own.
4. If the owner changes, the system verifies the new owner is an existing, non-logically-deleted `ScopeAdmin` or `SystemAdmin` who owns the application's scope.
5. The system applies the updates and sets `UpdatedAt`.
6. The system returns the updated application.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-18a | Application not found or logically deleted | Return `404 Not Found` |
| AF-18b | New owner not found, logically deleted, neither a `ScopeAdmin` nor a `SystemAdmin`, or not an owner of the application's scope | Return `400 Bad Request` |
| AF-18c | Actor not authorized | Return `403 Forbidden` |
| AF-18d | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

---

### UC-19: Logical Delete Application

| Field | Value |
| ------- | ------- |
| **ID** | UC-19 |
| **Name** | Logical Delete Application |
| **Actors** | System Admin, Scope Admin |
| **Description** | Soft-delete an application by setting `IsDeleted = true` |
| **Preconditions** | Actor is authenticated; application exists |
| **Postconditions** | Application's `IsDeleted` is `true` |

**Main Flow:**

1. Actor sends a delete request for an application.
2. The system checks authorization (System Admin, or the `ScopeAdmin` who owns the application).
3. The system sets `IsDeleted = true` on the application record.
4. The system returns success.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-19a | Application not found | Return `404 Not Found` |
| AF-19b | Already logically deleted | Return `200 OK` (idempotent) |
| AF-19c | Actor not authorized | Return `403 Forbidden` |
| AF-19d | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is deleted. The holder and a System Admin delete as before |

---

### UC-20: Hard Delete Application

| Field | Value |
| ------- | ------- |
| **ID** | UC-20 |
| **Name** | Hard Delete Application |
| **Actors** | System Admin |
| **Description** | Permanently remove an application record from the database |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role; application exists |
| **Postconditions** | Application record is permanently removed, and with it, by cascade, every credential issued to it (UC-53), live, revoked or expired |

**Main Flow:**

1. System Admin sends a hard delete request.
2. The system permanently deletes the application record.
3. The system returns success.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-20a | Application not found | Return `404 Not Found` |

---

### UC-21: Add Scope Owner

| Field | Value |
| ------- | ------- |
| **ID** | UC-21 |
| **Name** | Add Scope Owner |
| **Actors** | System Admin, Scope Admin (existing owner), Email Service |
| **Description** | Add an existing `ScopeAdmin` or `SystemAdmin` person as an additional owner of a scope. A System Admin adds them at once; a Scope Admin invites them, and the ownership starts only when they accept it (UC-60). To make a brand-new person a co-owner, see UC-06 (path c); to make an existing `User` of the scope a co-owner, see UC-23 (Promote User to Scope Owner) |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role, or is an existing owner of the target scope; the target person exists, is not logically deleted, and has the `ScopeAdmin` or `SystemAdmin` role |
| **Postconditions** | System Admin: a new `SCOPE_OWNER` row links the scope to the person. Scope Admin: one open `SCOPE_OWNER_INVITATION` for the scope and the person, and the person has been notified unless AF-21f applies |

**Main Flow:**

```mermaid
sequenceDiagram
    actor Admin as System Admin / Existing Owner
    participant API as Heimdall API
    participant DB as Database
    participant ES as Email Service

    Admin->>API: POST /api/scopes/{id}/owners/{personId}
    API->>DB: Verify scope exists and is not logically deleted
    API->>DB: Verify person exists, is not logically deleted, and has the ScopeAdmin or SystemAdmin role
    alt System Admin
        API->>DB: Insert SCOPE_OWNER row { ScopeId, PersonId }
        API-->>Admin: 201 Created
    else Scope Admin
        API->>DB: Open a SCOPE_OWNER_INVITATION, or find the one already open
        API->>ES: Notice to the person (a new invitation only; no link, no token)
        API-->>Admin: 202 Accepted — "The invitation was sent."
    end
```

1. Actor sends a request to add a person as an owner of a scope.
2. The system verifies the scope exists and is not logically deleted.
3. The system verifies the person exists, is not logically deleted, and has the `ScopeAdmin` or `SystemAdmin` role.
4. For a System Admin actor, the system inserts a `SCOPE_OWNER` row and answers `201 Created` "Scope owner added successfully."
5. For a Scope Admin actor, the system opens an invitation that expires after `HEIMDALL_SCOPE_INVITATION_LIFETIME_IN_SECONDS` (seven days by default), audits it with the invitation as target, mails the person "<inviter name> invited you to co-own the scope <scope name>. Sign in to Heimdall to accept or decline. The invitation expires on <date>." (unless AF-21f), and answers `202 Accepted` "The invitation was sent." with `invited`, `invitationId` and `invitationExpiresAt`. The person owns nothing until they accept (UC-60); an owner may withdraw it meanwhile (UC-58).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-21a | Scope not found or logically deleted | Return `404 Not Found` |
| AF-21b | Person not found, logically deleted, or neither a `ScopeAdmin` nor a `SystemAdmin` | Return `400 Bad Request` |
| AF-21c | Actor not authorized (not System Admin nor an existing owner) | Return `403 Forbidden` |
| AF-21d | Person is already an owner of the scope | Return `200 OK` "Person is already an owner of this scope." (idempotent), for either actor; no invitation is opened |
| AF-21e | Scope Admin actor, and an invitation for this scope and person is already open | `202 Accepted` "The invitation was sent." with that invitation; nothing is mailed. An invitation that ran out unanswered does not count as open: it is closed and a new one is opened |
| AF-21f | Scope Admin actor, and the person is processing-restricted (AF-51c), or was invited, to any scope, within `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS` | The invitation is opened and answered as in step 5; the notice is not sent. A restricted person cannot accept, and accepting voids the invitation |
| AF-21g | More than thirty requests a minute by the actor, or from their address, to this endpoint (System Admin included) | `429 Too Many Requests` — "Too many requests." with `Retry-After` |
| AF-21h | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

> **On the person added.** A System Admin's add takes effect at once. A Scope Admin's never does: the
> person becomes an owner only by accepting, signed in as themselves (UC-60, Threat Model TH-41). A
> Scope Admin who owns no live scope cannot sign in (AF-11e) and so cannot accept; a System Admin adds
> such a person directly.

---

### UC-22: Remove Scope Owner

| Field | Value |
| ------- | ------- |
| **ID** | UC-22 |
| **Name** | Remove Scope Owner |
| **Actors** | System Admin, Scope Admin (existing owner) |
| **Description** | Remove a Scope Admin's ownership of a scope |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role, or is an existing owner of the target scope; the scope has more than one owner |
| **Postconditions** | The `SCOPE_OWNER` row linking the scope to the person is removed |

**Main Flow:**

1. Actor sends a request to remove a person's ownership of a scope.
2. The system verifies the scope exists and that the person is currently an owner.
3. The system verifies the scope has more than one owner.
4. The system removes the `SCOPE_OWNER` row.
5. The system returns success.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-22a | Scope not found, or person is not an owner of it | Return `404 Not Found` |
| AF-22b | No other active owner of the scope remains: every other owner, if any, is logically deleted, restricted or has requested erasure (NFR-12) | Return `409 Conflict` — "This change would leave a scope without an owner. Add another owner first." |
| AF-22c | Actor not authorized (not System Admin nor an existing owner) | Return `403 Forbidden` |
| AF-22d | The person removed is the live holder of the account paying for the scope (FR-BI-08) | `409 Conflict` — "The account paying for this scope can't be removed." Co-owners may be removed as before |
| AF-22e | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

> **On AF-22b under concurrency.** The check and the removal hold the scope's row (NFR-12, #202), as
> does every other request that can take an owner out of the scope — a deletion of an owner (UC-09,
> UC-10), an erasure request (UC-42), the scope's own deletion (UC-04, UC-05). Two requests taking out
> the scope's last two owners at once therefore run one after the other: the second sees the first's
> outcome and is refused with AF-22b, and the scope keeps an active owner.

---

### UC-23: Promote User to Scope Owner

| Field | Value |
| ------- | ------- |
| **ID** | UC-23 |
| **Name** | Promote User to Scope Owner |
| **Actors** | System Admin, Scope Admin (existing owner) |
| **Description** | Promote an existing `User` of a scope to `ScopeAdmin`, making them a co-owner of that scope |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role, or is an existing owner of the target scope; the target person exists, is not logically deleted, and is currently a `User` belonging to that scope (via `SCOPE_USER`) |
| **Postconditions** | The person's `RoleId` is changed to `ScopeAdmin`; their `SCOPE_USER` row is removed; a new `SCOPE_OWNER` row links them to the scope |

**Main Flow:**

```mermaid
sequenceDiagram
    actor Admin as System Admin / Existing Owner
    participant API as Heimdall API
    participant DB as Database

    Admin->>API: POST /api/scopes/{id}/users/{personId}/promote
    API->>DB: Verify scope exists and is not logically deleted
    DB-->>API: Scope found
    API->>DB: Verify person is a non-logically-deleted SCOPE_USER of the scope
    DB-->>API: Person found
    API->>DB: Set person.RoleId = ScopeAdmin
    API->>DB: Remove SCOPE_USER row { ScopeId, PersonId }
    API->>DB: Insert SCOPE_OWNER row { ScopeId, PersonId }
    DB-->>API: Person promoted
    API-->>Admin: 200 OK { person }
```

1. Actor sends a request to promote a person to owner of a scope.
2. The system verifies the scope exists and is not logically deleted.
3. The system verifies the person exists, is not logically deleted, and is currently a `User` belonging to that scope.
4. The system changes the person's `RoleId` to `ScopeAdmin`.
5. The system removes the person's `SCOPE_USER` row and inserts a `SCOPE_OWNER` row linking them to the scope.
   Steps 4 and 5 write those rows and columns only, in one transaction (#205): nothing else of the person
   as read is written back, so a rename, restriction or erasure request made meanwhile stands.
6. The system returns the updated person.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-23a | Scope not found or logically deleted | Return `404 Not Found` |
| AF-23b | Person not found, logically deleted, or not a `User` of that scope | Return `400 Bad Request` |
| AF-23c | Actor not authorized (not System Admin nor an existing owner) | Return `403 Forbidden` |
| AF-23d | Person is already a `ScopeAdmin` | Return `409 Conflict` — "Person already holds the ScopeAdmin role" |
| AF-23e | Person's email collides with an existing `ScopeAdmin`/`SystemAdmin` elsewhere in the system (FR-PE-09) — the promoted person moves from the scope-local `User` email namespace to the global admin namespace | Return `409 Conflict` |
| AF-23f | The person is no longer the `User` the request read — another request changed their role, promoted or deleted them meanwhile (#237) | Return `409 Conflict` — "Concurrency conflict: the record was modified or removed by another process."; or "Conflict: a record with the same unique value already exists." when an administrator took the address meanwhile (FR-PE-09). Nothing is written. The client reads the person again before retrying |
| AF-23g | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

> **On AF-23e.** A `User`'s email is unique only within their scope; a `ScopeAdmin`'s is unique
> system-wide (FR-PE-09). Promotion moves the person between those two namespaces, so the same email
> that was fine as a `User` can collide with an existing admin the moment it becomes global. This is
> checked the same way UC-08's role change re-checks uniqueness against the role the person is about
> to hold.

---

### UC-24: Enable/Disable Google Sign-In

| Field | Value |
| ------- | ------- |
| **ID** | UC-24 |
| **Name** | Enable/Disable Google Sign-In |
| **Actors** | System Admin, Scope Admin (existing owner) |
| **Description** | Turn Google Sign-In on or off for a scope, controlling whether Users of that scope may sign up/sign in with a Google account |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role, or is an existing owner of the target scope; the scope exists; to enable, the scope's registration mode is not `Closed` (FR-RI-03) |
| **Postconditions** | The scope's `GoogleSignInEnabled` flag is updated |

**Main Flow:**

```mermaid
sequenceDiagram
    actor Admin as System Admin / Existing Owner
    participant API as Heimdall API
    participant DB as Database

    Admin->>API: PUT /api/scopes/{id}/google-signin { enabled }
    API->>DB: Verify scope exists
    DB-->>API: Scope found
    API->>DB: Set scope.GoogleSignInEnabled = enabled (to enable, only while RegistrationMode ≠ Closed)
    DB-->>API: Updated
    API-->>Admin: 200 OK { scope }
```

1. Actor sends a request to enable or disable Google Sign-In for a scope.
2. The system validates the input fields.
3. The system verifies the scope exists.
4. The system checks authorization: System Admin, or an existing owner of the scope.
5. The system sets `GoogleSignInEnabled` to the requested value — that flag and `UpdatedAt` alone, and only
   while the scope is not logically deleted (#205): the scope's name, description and other settings are
   left as they stand, and a scope deleted since step 3 is answered as AF-24a. Enabling also requires the
   scope's registration mode not to be `Closed` in the same write (FR-RI-03), so a scope closed since step 3
   is answered as AF-24d. The registration mode (UC-62) and the email links are written the same way by
   their own endpoints.
6. The system returns the updated scope.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-24a | Scope not found | Return `404 Not Found` |
| AF-24b | Actor not authorized (not System Admin nor an existing owner) | Return `403 Forbidden` |
| AF-24c | `enabled` not supplied | Return `400 Bad Request` |
| AF-24d | `enabled` is `true` and the scope's registration mode is `Closed` (FR-RI-03) | Return `409 Conflict` — "Open the scope's registration before enabling Google sign-in." Google sign-in stays off. Disabling is never refused for this reason |
| AF-24e | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

> **On AF-24c.** The request body carries a single boolean, so an omitted `enabled` cannot be
> distinguished from an explicit `false` once bound — a malformed request would silently perform the
> *disable* half of this use case. The value is therefore required rather than defaulted, and is
> checked before the scope is looked up (step 2, as in UC-01). NFR-10 already asks for this; the flow
> is named here so the refusal is specified rather than incidental.

---

### UC-25: Sign Up / Sign In via Google

| Field | Value |
| ------- | ------- |
| **ID** | UC-25 |
| **Name** | Sign Up / Sign In via Google |
| **Actors** | Anonymous, Google Identity Platform |
| **Description** | Authenticate with a Google account against a specific scope. If no Google User exists yet for that Google account in that scope, one is created (sign-up); otherwise the existing Google User is authenticated (sign-in). Only usable for scopes with `GoogleSignInEnabled = true`, and only ever produces a `User`-equivalent identity. Whether a sign-up needs an invitation code is set by the scope's registration mode (FR-RI-23) |
| **Preconditions** | The target scope exists, is not logically deleted, and has `GoogleSignInEnabled = true` (so its registration mode is not `Closed`, FR-RI-03); the caller holds a valid Google ID token; for a sign-up to an `InviteOnly` scope, the caller holds an invitation code sent to the Google account's address |
| **Postconditions** | A Google User record exists for this Google account within the scope (created if this was the first sign-in), with its stored `EmailVerified` refreshed from the token's claims when they differ, or left unchanged when the token carries no `email_verified` claim (FR-GO-19); an invitation code that created it is spent; an authentication token is issued, and the response reports whether the account's email is verified |

**Main Flow:**

```mermaid
sequenceDiagram
    actor Caller as Anonymous
    participant GIP as Google Identity Platform
    participant API as Heimdall API
    participant DB as Database

    Caller->>GIP: Authenticate with Google
    GIP-->>Caller: ID token { sub, email, email_verified, name, picture }
    Caller->>API: POST /api/auth/google { scopeId, idToken, nonce?, invitationCode? }
    API->>GIP: Verify ID token signature, issuer, audience, expiration
    GIP-->>API: Token valid, claims
    API->>DB: Verify scope exists, is not logically deleted, and GoogleSignInEnabled = true
    DB-->>API: Scope found
    API->>DB: Find GOOGLE_USER by GoogleId (sub) and scopeId
    alt Google User does not exist
        API->>API: Require email_verified == true
        API->>API: Gate by the scope's registration mode: code required, optional or refused (FR-RI-23)
        opt An invitation code is given
            API->>DB: Find the open code for this scope, charge it first if for another address (FR-RI-11)
        end
        API->>DB: Check email uniqueness in scope (jointly with User persons)
        DB-->>API: Email is unique
        API->>DB: BEGIN — insert GOOGLE_USER row { GoogleId, Name, Email, EmailVerified, ProfilePictureUrl, ScopeId }, spend the code if any — COMMIT
        DB-->>API: Google User created
    else Google User exists
        API->>DB: Check IsDeleted == false
        DB-->>API: Confirmed
        API->>DB: Refresh EmailVerified from the token claims if it differs
    end
    API->>API: Generate JWT token { googleUserId, role = User, scopeId }
    API-->>Caller: 200 OK { token, expiresAt, emailVerified }
```

1. The caller authenticates with Google (outside this API) and obtains a signed ID token.
2. The caller sends the ID token and target scope ID to the API, optionally the `nonce` it sent Google when asking for the token, and optionally an invitation code (FR-RI-23).
3. The system verifies the ID token's signature, issuer, audience, and expiration. When the request carries a `nonce`, the token's `nonce` claim must equal it (FR-GO-20, AF-25g).
4. The system verifies the target scope exists, is not logically deleted, and has `GoogleSignInEnabled = true`.
5. The system looks up a Google User by `GoogleId` (the token's `sub` claim) within the scope.
6. If none exists: the system requires the token's `email_verified` claim to be `true` (AF-25f), then applies the scope's registration mode (FR-RI-23): an `InviteOnly` scope requires an invitation code (AF-25h), an `OpenWithInvites` scope takes one optionally, and an `OpenWithoutInvites` scope refuses one (AF-25i). A code given must be open, for this scope and for the token's `email`, compared case-insensitively; one for another address is charged a wrong-address attempt before it is answered (FR-RI-11, AF-25i). The system then verifies the token's `email` is unique within the scope (jointly with `User` persons' emails), and creates a new Google User populated from the token's claims (`Name`, `Email`, `EmailVerified`, `ProfilePictureUrl`), spending the code, if one was given, in the same transaction (FR-RI-10); if the code was spent by someone else meanwhile, nothing is created (AF-25i). The Google User is created in a transaction that first takes the scope's lock, the lock a deletion of the scope holds (UC-04, UC-05), and reads the scope again under it (#391): a scope deleted since step 4 takes no sign-up, which is answered as AF-25b, nothing created and the code not spent. The sign-up is audited with the created Google User as target (NFR-09).
7. If one exists: an invitation code, if given, is ignored — neither checked nor spent. The system confirms it is not under a restriction on processing (AF-25e) and not logically deleted, and refreshes the stored `EmailVerified` from the token's claims when the two differ (FR-GO-19). A token carrying no `email_verified` claim asserts nothing about the address, so the stored value is left as it stands. The refresh writes the flag and `UpdatedAt` alone, and only while the account is still neither deleted, restricted nor anonymised (#205); one that became so since this step's checks is answered as AF-25d.
8. The system issues an authentication token containing the Google User's ID, display name, `role = User`, and the scope ID. When Google supplied no name, the verified email is used as the display name.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-25a | ID token invalid, expired, already used (FR-GO-21), or fails verification; or, for a first sign-in that would create a Google User, the token carries a missing or blank `email` claim (as when it was issued without the `email` scope) | Return `401 Unauthorized` — "Google authentication failed.". Nothing is created |
| AF-25b | Scope not found, logically deleted, or `GoogleSignInEnabled = false` | Return `403 Forbidden` |
| AF-25c | Email from the token already used by another Google User or `User` person in the scope | Return `409 Conflict`. An invitation code given is not spent |
| AF-25d | Existing Google User is logically deleted, and not under a restriction on processing | Return `401 Unauthorized` |
| AF-25e | Existing Google User is under a restriction on processing (NFR-24), whether or not logically deleted | Return `200 OK` with a subject-rights-only token and `processingRestricted: true`, as UC-11's AF-11i. Nothing is refreshed from the ID token, since that would be processing the record |
| AF-25f | No Google User exists yet and the token's `email_verified` claim is not `true` — false or absent (FR-GO-07); checked before AF-25c | Return `403 Forbidden` — "Google sign-up requires a verified email address." Nothing is created |
| AF-25g | The request carries a `nonce` and the token's `nonce` claim is absent or differs (FR-GO-20); checked with AF-25a, before the scope is read | As AF-25a: `401 Unauthorized` — "Google authentication failed." |
| AF-25h | No Google User exists yet, the scope is `InviteOnly`, and no invitation code is given (FR-RI-23); checked after AF-25f | Return `403 Forbidden` — "This scope accepts registrations by invitation only." Nothing is created |
| AF-25i | No Google User exists yet and the code given is not valid — malformed, unknown, used, revoked, expired, exhausted, another target's, for another address (which is charged, FR-RI-11), or spent by a concurrent registration — or the scope is `OpenWithoutInvites` and a code is given; checked after AF-25h and before AF-25c | Return `400 Bad Request` — "This invitation code is not valid." One message for every cause. Nothing is created |
| AF-25j | No Google User exists yet and the scope is billed to an account that is not in force (a `PastDue` one included) or at its user limit (FR-BI-05); a returning Google User is never refused by it. The caller is anonymous, so the answer never says why: "Your account's payment is overdue." is for a scope's owner or a System Admin (UC-06) | `403 Forbidden` — "This app isn't accepting new accounts right now." Nothing is created and a code given is not spent |
| AF-25k | The scope is billed to an account that is `Suspended` (FR-BI-22): a returning Google User, or a new sign-up, once the ID token is verified; checked before AF-25j | `402 Payment Required` — "This app isn't available right now." Nothing is created and the invitation code is not spent. A scope's anonymous registration keeps AF-25j's `403` |

---

### UC-26: Sign Out via Google

| Field | Value |
| ------- | ------- |
| **ID** | UC-26 |
| **Name** | Sign Out via Google |
| **Actors** | Google User |
| **Description** | End a Google User's session in the client |
| **Preconditions** | The caller holds a valid authentication token issued via UC-25 |
| **Postconditions** | The client has been told to discard the token. Heimdall keeps no Google session and records no issued token, so nothing server-side ends: a copy of the token kept elsewhere stays valid until it expires (FR-GO-18) |

**Main Flow:**

1. The Google User sends a sign-out request with their current token.
2. The system confirms the token still names a live Google User and instructs the client to discard it. It revokes nothing: Heimdall's tokens are stateless (NFR-03), a Google User's token carries no security stamp (FR-AU-11), and Heimdall holds no session with Google to end.
3. The system returns success.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-26a | Token missing or already invalid | Return `401 Unauthorized` |

---

### UC-27: View Google User

| Field | Value |
| ------- | ------- |
| **ID** | UC-27 |
| **Name** | View Google User |
| **Actors** | System Admin, Scope Admin, Google User |
| **Description** | Retrieve a Google User's details or list Google Users within a scope |
| **Preconditions** | Actor is authenticated |
| **Postconditions** | Google User information is returned |

**Main Flow:**

1. Actor requests a Google User by ID or a list of Google Users within a scope.
2. The system checks authorization:
   - System Admin: can view any Google User.
   - Scope Admin: can view the Google Users of the scopes they own.
   - Google User: can view only their own record.
3. Logically deleted Google Users are excluded unless explicitly requested.
4. The system returns Google User data.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-27a | Google User not found | Return `404 Not Found` |
| AF-27b | Actor not authorized | Return `403 Forbidden` |
| AF-27c | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." The holder and a System Admin read as before |

---

### UC-28: Logical Delete Google User

| Field | Value |
| ------- | ------- |
| **ID** | UC-28 |
| **Name** | Logical Delete Google User |
| **Actors** | System Admin, Scope Admin |
| **Description** | Soft-delete a Google User by setting `IsDeleted = true` |
| **Preconditions** | Actor is authenticated; Google User exists |
| **Postconditions** | Google User's `IsDeleted` is `true` |

**Main Flow:**

1. Actor sends a delete request for a Google User.
2. The system checks authorization: System Admin, or an owner of the Google User's scope.
3. The system sets `IsDeleted = true` on the Google User record, with `DeletedAt` and `DeletionKind`, and
   writes nothing else of it (#205): a restriction or an erasure request made since step 1 stands, and a
   Google User deleted since — by their own erasure request, say — is answered as AF-28b.
4. The system returns success.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-28a | Google User not found | Return `404 Not Found` |
| AF-28b | Already logically deleted | Return `200 OK` (idempotent) |
| AF-28c | Actor not authorized | Return `403 Forbidden` |
| AF-28d | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is deleted. The holder and a System Admin delete as before |

---

### UC-29: Hard Delete Google User

| Field | Value |
| ------- | ------- |
| **ID** | UC-29 |
| **Name** | Hard Delete Google User |
| **Actors** | System Admin |
| **Description** | Permanently remove a Google User record from the database |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role; Google User exists |
| **Postconditions** | Google User record is permanently removed |

**Main Flow:**

1. System Admin sends a hard delete request.
2. The system records a tombstone for the Google User in `ERASED_SUBJECT` — their `PublicId`, that it was a Google User, and when — before the record is deleted, so the audit entries naming them, this hard delete's own among them, can still be cleared once the row is gone (NFR-21, #195). A retry records it again without error.
3. The system permanently deletes the Google User record.
4. The system returns success.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-29a | Google User not found | Return `404 Not Found` |

---

### UC-31: Create Scope Permission

| Field | Value |
| ------- | ------- |
| **ID** | UC-31 |
| **Name** | Create Scope Permission |
| **Actors** | System Admin, Scope Admin |
| **Description** | Register a new scope-specific permission within a scope. The permission carries a `Name`, an optional `Description`, and an `IncludeAsJwtClaim` flag controlling whether the `Name` is folded into the JWT issued to identities acting within the scope (FR-AU-08). A scope permission has no separate owner of its own — owning the scope is the whole of the authorization |
| **Preconditions** | Actor is authenticated; target scope exists and is not logically deleted; for a Scope Admin, the actor must own the target scope |
| **Postconditions** | A new scope permission record exists, associated with the scope, with `IsDeleted = false` and `IncludeAsJwtClaim` set as supplied (default `false`) |

**Main Flow:**

```mermaid
sequenceDiagram
    actor Caller as System Admin / Scope Admin (owner)
    participant API as Heimdall API
    participant DB as Database

    Caller->>API: POST /api/scopes/{scopeId}/permissions { name, description?, includeAsJwtClaim? }
    API->>API: Validate input
    API->>DB: Verify scope exists and is not logically deleted
    DB-->>API: Scope found
    API->>API: Verify actor may manage the scope (System Admin bypasses, Scope Admin must own it)
    API->>DB: Insert scope permission record { Name, Description, IncludeAsJwtClaim, ScopeId, IsDeleted = false }
    DB-->>API: Permission created
    API-->>Caller: 201 Created { permission }
```

1. Caller sends a request with the permission `Name`, an optional `Description`, and an optional `IncludeAsJwtClaim` flag, targeting a scope.
2. The system validates the input shape: `Name` is required and at most 200 characters; `Description`, when supplied, is at most 500 characters.
3. The system verifies the target scope exists and is not logically deleted.
4. The system verifies the actor may manage the scope — a System Admin bypasses the check; a Scope Admin must own it.
5. The system creates the scope permission record with `IsDeleted = false` and `IncludeAsJwtClaim` as supplied (defaulting to `false` when omitted).
6. The system returns the created permission.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-31a | Scope not found or logically deleted | Return `404 Not Found` |
| AF-31d | Invalid input — `Name` missing or over 200 characters, or `Description` over 500 characters | Return `400 Bad Request` with validation errors |
| AF-31e | Scope Admin does not own the target scope | Return `403 Forbidden` |
| AF-31f | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

> **On the role gate.** The endpoint carries `[RoleRequirement(SystemAdmin, ScopeAdmin)]`, so a `User` is refused with `403` before the handler runs — independently of the data-dependent AF-31e. The same framework-level refusal applies to every scope-permission endpoint in UC-31 through UC-34; only UC-35 restricts further, to `SystemAdmin` alone. These framework refusals are not listed as separate alternative flows because they are settled by the attribute, not by the use case's data rules.

---

### UC-32: View Scope Permission

| Field | Value |
| ------- | ------- |
| **ID** | UC-32 |
| **Name** | View Scope Permission |
| **Actors** | System Admin, Scope Admin |
| **Description** | Retrieve a scope permission's details or list the permissions within a scope. There are two distinct reads: (a) a single permission by ID, via `GET /api/scopes/{scopeId}/permissions/{id}`; or (b) the permissions of a scope, via `GET /api/scopes/{scopeId}/permissions` |
| **Preconditions** | Actor is authenticated |
| **Postconditions** | Scope permission information is returned |

**Main Flow (read a — permission by ID):**

1. Actor requests a scope permission by ID within a scope.
2. The system loads the permission, qualifying the lookup by the route's `scopeId`, and excluding logically deleted permissions unless `includeDeleted` is explicitly requested (FR-SP-09).
3. The system checks authorization: a System Admin sees any permission; a Scope Admin must own the permission's scope.
4. The system returns the permission data.

**Main Flow (read b — list a scope's permissions):**

1. A System Admin or a Scope Admin requests the permissions of a scope, optionally filtering by `Name` (case-insensitive) and paging the result (FR-SP-05).
2. The system verifies the scope exists and is not logically deleted.
3. The system verifies the actor may manage the scope: a System Admin always may; a Scope Admin must own it.
4. The system returns the page of the scope's permissions, excluding logically deleted permissions unless explicitly requested. There is no per-owner narrowing — a scope permission has no owner of its own, so owning the scope is the whole of the rule.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-32a | Permission not found under the addressed scope, or logically deleted and not explicitly requested (read a) | Return `404 Not Found` |
| AF-32b | Scope not found or logically deleted (read b — reuses AF-31a) | Return `404 Not Found` |
| AF-32e | Actor not authorized — a Scope Admin who does not own the target scope (reads a, b) | Return `403 Forbidden` |
| AF-32f | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." The holder and a System Admin read as before |

---

### UC-33: Update Scope Permission

| Field | Value |
| ------- | ------- |
| **ID** | UC-33 |
| **Name** | Update Scope Permission |
| **Actors** | System Admin, Scope Admin |
| **Description** | Modify a scope permission's `Name`, `Description`, and `IncludeAsJwtClaim` flag |
| **Preconditions** | Actor is authenticated; permission exists under the addressed scope and is not logically deleted |
| **Postconditions** | Scope permission record is updated |

**Main Flow:**

1. Actor sends an update request to `PUT /api/scopes/{scopeId}/permissions/{id}` with the new `Name`, `Description`, and `IncludeAsJwtClaim` values.
2. The system validates the input shape, reusing UC-31's rules.
3. The system loads the permission inside the addressed scope, excluding logically deleted permissions.
4. The system checks authorization: a System Admin may update any permission; a Scope Admin must own the permission's scope.
5. The system applies the updates and stamps `UpdatedAt`.
6. The system returns the updated permission.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-33a | Permission not found under the addressed scope, or logically deleted | Return `404 Not Found` |
| AF-33d | Invalid input (reuses AF-31d) | Return `400 Bad Request` with validation errors |
| AF-33e | Scope Admin does not own the permission's scope | Return `403 Forbidden` |
| AF-33f | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

---

### UC-34: Logical Delete Scope Permission

| Field | Value |
| ------- | ------- |
| **ID** | UC-34 |
| **Name** | Logical Delete Scope Permission |
| **Actors** | System Admin, Scope Admin |
| **Description** | Soft-delete a scope permission by setting `IsDeleted = true`. Nothing cascades — a scope permission owns no dependent row |
| **Preconditions** | Actor is authenticated; the permission exists under the addressed scope |
| **Postconditions** | The permission's `IsDeleted` is `true` |

**Main Flow:**

1. Actor sends `DELETE /api/scopes/{scopeId}/permissions/{id}`.
2. The system locates the permission inside the addressed scope in **any** deletion state — an already-deleted permission must be found so AF-34b can answer idempotently rather than as a `404`.
3. The system checks authorization: a System Admin may delete any permission; a Scope Admin must own the permission's scope. This runs before the idempotent check, so an already-deleted permission cannot be used to probe for scopes the caller may not act on.
4. If the permission is already logically deleted, the system returns success with `alreadyDeleted = true` and writes nothing.
5. Otherwise the system sets `IsDeleted = true`, stamps `UpdatedAt`, and returns success with `alreadyDeleted = false`.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-34a | Permission not found under the addressed scope | Return `404 Not Found` |
| AF-34b | Already logically deleted | Return `200 OK` (idempotent), with `alreadyDeleted = true` |
| AF-34e | Scope Admin does not own the permission's scope | Return `403 Forbidden` |
| AF-34f | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is deleted. The holder and a System Admin delete as before |

---

### UC-35: Hard Delete Scope Permission

| Field | Value |
| ------- | ------- |
| **ID** | UC-35 |
| **Name** | Hard Delete Scope Permission |
| **Actors** | System Admin |
| **Description** | Permanently remove a scope permission record from the database |
| **Preconditions** | Actor is authenticated with `SystemAdmin` role; the permission exists under the addressed scope |
| **Postconditions** | The scope permission record is permanently removed. Nothing cascades — a scope permission is a leaf in the data model |

**Main Flow:**

1. System Admin sends `DELETE /api/scopes/{scopeId}/permissions/{id}/hard`.
2. The system locates the permission inside the addressed scope in **any** deletion state — a logically deleted permission is exactly what a cleanup pass starts from, so soft deletion must not block a hard one.
3. The system permanently deletes the record. No dependent is removed first — no entity carries a foreign key to a scope permission.
4. The system returns success.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-35a | Permission not found under the addressed scope (includes a repeated call — the row is already gone, and UC-35 has no idempotent path) | Return `404 Not Found` |

> **On UC-35's only refusals.** Authorization is settled entirely by the endpoint's `[RoleRequirement(SystemAdmin)]`: a `ScopeAdmin` or `User` is refused with `403` before the handler runs, and an unauthenticated caller is refused with `401`. No data-dependent authorization rule is left for the handler to apply, which is why no AF-35e appears here — unlike UC-31 through UC-34, whose scope-ownership rule is data-dependent and lives in the handler.

---

### UC-36: Enable Two-Factor Authentication

| Field | Value |
| ------- | ------- |
| **ID** | UC-36 |
| **Name** | Enable Two-Factor Authentication (Initiate Setup and Read Status) |
| **Actors** | User, Scope Admin, System Admin |
| **Description** | Begin opting an authenticated person into two-factor authentication, selecting an authenticator-app method, an email method, or both; and read a person's own current two-factor state. Setup is inactive until confirmed by UC-37. There are two operations: (a) initiate setup, via `POST /api/auth/2fa/enable`; and (b) read the caller's own status, via `GET /api/auth/2fa` |
| **Preconditions** | Actor is authenticated; for (a), the person has no active two-factor configuration (`TWO_FACTOR_AUTH.IsActive` is not already `true`); for (b), none beyond authentication |
| **Postconditions** | For (a): a `TWO_FACTOR_AUTH` row exists for the person with `IsActive = false` and the method(s) selected; for the App method, a TOTP secret has been generated and returned; for the Email method, a first code has been emailed. For (b): nothing is changed |

**Main Flow (a — initiate setup):**

```mermaid
sequenceDiagram
    actor P as Person
    participant API as Heimdall API
    participant DB as Database
    participant ES as Email Service

    P->>API: POST /api/auth/2fa/enable { methods: ["App", "Email"], currentPassword }
    API->>API: Verify currentPassword against PasswordHash/Salt
    API->>DB: Find or create TWO_FACTOR_AUTH row for the person (IsActive = false)
    API->>API: If App selected, generate TOTP secret and encrypt it
    API->>DB: Store encrypted secret, AppEnabled = true
    API->>ES: If Email selected, send first 6-digit code
    ES-->>API: Email queued
    API-->>P: 200 OK { otpAuthUri?, emailCodeSent? }
```

1. Caller sends `POST /api/auth/2fa/enable` with the method(s) they want: `App`, `Email`, or both, and their `currentPassword` (FR-2F-18).
2. The system confirms the caller has no already-active two-factor configuration, that their account-email budget would admit a send when `Email` is selected (AF-36f, AF-36g), and that `currentPassword` matches their password (AF-36e); with `Email`, it then reserves the send (FR-2F-19), and creates (or reuses a not-yet-confirmed) `TWO_FACTOR_AUTH` row for them. The row is written with the selection on it: a new row is inserted with its method(s), and a not-yet-confirmed one goes from its earlier selection to the new one in one write, so a row never has neither method (System Requirements §4.9, #421), whatever fails in the steps that follow and whenever it is read between them. A first setup that fails after this step leaves the pending row with the method(s) selected; UC-37 refuses it for the code it lacks (AF-37b, AF-37c), and the same request sent again replaces it (AF-36d).
3. If `App` was selected, the system generates a random TOTP secret (RFC 6238), stores it encrypted, and returns an `otpauth://` provisioning URI for QR scanning. The plaintext secret is never stored — only the encrypted form.
4. If `Email` was selected, the system generates a random 6-digit code, stores it (hashed, 10-minute expiry), and sends it through the email service. Retiring the code of an earlier, unconfirmed setup (AF-36d) and storing the new one are one transaction (#403): if the new code cannot be stored, the request is answered as any failed write is (`503 Service Unavailable` when the database may accept it later), nothing is mailed, the send reserved in step 2 is returned (AF-36h), and a code already mailed still confirms. If the code is stored and the setup then fails before it is handed to the email service (the scope's sender, FR-SR-17, cannot be read), nothing is mailed and the send is returned too (AF-36h, #420): a code already mailed is retired by then, and the same request sent again replaces the stored, unmailed code.
5. The system returns success, confirming which method(s) are pending confirmation. Nothing is active yet — UC-37 finishes the job.

**Main Flow (b — read the caller's own status):**

1. An authenticated person requests their own two-factor state through `GET /api/auth/2fa` (FR-2F-15). The person read is always the caller, taken from their token — a configuration is never addressed by an identifier in a path.
2. The system loads the caller's `TWO_FACTOR_AUTH` row, if one exists.
3. The system returns whether two-factor authentication is active, which methods are configured, and how many issued recovery codes remain unused. No secret is returned: never the TOTP secret, never a recovery code.
4. A caller with no `TWO_FACTOR_AUTH` row is answered successfully, with every flag false and a zero count. Never having enabled two-factor authentication is an ordinary state, not a fault, and a setup initiated but not yet confirmed is reported as inactive with its selected methods set.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-36a | Two-factor authentication is already active for the person | Return `409 Conflict` |
| AF-36b | Caller is not a person eligible for two-factor authentication — a Google User, or a token naming no live person (either operation) | Return `403 Forbidden` — Google Users are not eligible (FR-2F-01) |
| AF-36c | Neither `App` nor `Email` selected | Return `400 Bad Request` |
| AF-36e | `currentPassword` missing or wrong (FR-2F-18), or the re-authentication budget is paused (FR-AU-13) | Return `401 Unauthorized` — "The password or code is incorrect." (UC-39's AF-39b). Nothing is created or sent |
| AF-36d | Re-initiating setup while a prior, unconfirmed setup exists | Overwrite the pending configuration with the new selection (regenerates the TOTP secret and/or resends the email code); return `200 OK` exactly as the main flow |
| AF-36f | `Email` is selected and the person's own requests had an account email sent within the cooldown (`HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`, five minutes by default), FR-PE-16, FR-2F-19 | Return `429 Too Many Requests` — "An email of this kind was sent to you recently. Try again in a few minutes." Checked after AF-36a and before the password, so it costs no password check and no re-authentication charge. Nothing is changed or sent; a code already mailed still confirms. Selecting `App` alone is not affected |
| AF-36g | As AF-36f, but five account emails have been sent in the current day-long window | Return `429 Too Many Requests` — "You have reached the limit for account emails. Try again later." As AF-36f otherwise |
| AF-36h | `Email` is selected and, once the send is reserved (step 2), the setup fails before its code is handed to the email service: the pending configuration cannot be created, the code of an earlier setup cannot be retired, the new code cannot be stored or its transaction committed, the scope's sender (FR-SR-17) cannot be read once the code is stored, or the request is ended there, as a deadlock's victim is (NFR-33). FR-PE-16, #414, #420 | The request answers its failure as any other does (`503 Service Unavailable` when the database may accept the write later). Nothing is mailed, and a reserved send that mailed nothing is returned: one conditional write puts the person's budget back as it was, and only while it still is as this request's reservation left it, so the same request is admitted at once, and a send reserved since is never returned. It is returned whether the code was stored or not: a commit that fails for a temporary reason may have been applied (#413), and a failed read of the scope's sender leaves the code stored (#420). Neither code was mailed, and the same request sent again replaces it. Never after the hand-over: a failure once the code is handed to the email service (the email service failing, the configuration's last save) leaves the send charged, whatever became of the mail. If the return itself fails, the answer is the same, the send stays charged, and the failure is logged |

> **On requiring the password.** Adding a second factor requires proof of identity, as removing one
> does (UC-39): the method chosen here is what UC-38 demands at every later login, and a bearer token
> is not proof that the account holder is present.

---

### UC-37: Confirm Two-Factor Authentication Setup

| Field | Value |
| ------- | ------- |
| **ID** | UC-37 |
| **Name** | Confirm Two-Factor Authentication Setup |
| **Actors** | User, Scope Admin, System Admin |
| **Description** | Prove control of every method selected in UC-36 to activate two-factor authentication and receive the one-time set of recovery codes |
| **Preconditions** | A pending (`IsActive = false`) `TWO_FACTOR_AUTH` row exists for the person, from UC-36, with at least one method |
| **Postconditions** | `TWO_FACTOR_AUTH.IsActive` is `true`; exactly ten recovery codes exist, hashed, and were returned to the caller in plaintext this one time; every token the person held is revoked, the one that confirmed included (FR-AU-11) |

**Main Flow:**

```mermaid
sequenceDiagram
    actor P as Person
    participant API as Heimdall API
    participant DB as Database

    P->>API: POST /api/auth/2fa/confirm { appCode?, emailCode? }
    API->>DB: Load the pending TWO_FACTOR_AUTH row
    API->>API: Verify emailCode against the stored hash, if EmailEnabled
    API->>API: Verify appCode against the TOTP secret, if AppEnabled
    API->>DB: Set IsActive = true
    API->>API: Generate 10 recovery codes, hashing each
    API->>DB: Store the 10 hashed recovery codes
    API-->>P: 200 OK { enabled: true, recoveryCodes: [10 plaintext codes] }
```

1. Caller sends `POST /api/auth/2fa/confirm` with a code for every method they selected in UC-36 (an `appCode` if `AppEnabled`, an `emailCode` if `EmailEnabled` — both, if both).
2. The system verifies each provided code against its method: the email code against its stored hash and expiry, then the TOTP code against the stored secret. The email code goes first because an accepted TOTP code is spent (FR-2F-14) and a wrong email code must not burn it: the caller retries with the same app code while its 30-second step lasts.
3. Only once every required code checks out, the system replaces the person's security stamp, which
   revokes every token issued before the second factor was required, the caller's own included
   (FR-AU-11). Spending the email code, this step, step 4 and step 5 are one transaction: if any of
   them fails, none is kept, the email code can be presented again, and no recovery codes are left
   that nobody was shown (#209). An accepted app code stays spent.
4. The system generates ten random recovery codes, hashes each, and stores the hashes. Each is 80 bits, sixteen characters of Crockford's base32 shown as `XXXX-XXXX-XXXX-XXXX` (FR-2F-20).
5. The system sets `IsActive = true`.
6. The system returns the ten recovery codes in plaintext. This is the only response that will ever contain them — they are not retrievable again (only regenerable, via UC-40). The client keeps them, then signs in again; that login now goes through UC-38.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-37a | No pending setup exists for the person: they have no `TWO_FACTOR_AUTH` row, or a pending one with neither method (System Requirements §4.9), which a setup that failed between its writes could leave before #421 | Return `404 Not Found` — "No pending two-factor authentication setup exists." Checked before anything is charged or compared, so nothing is changed: no code is spent, no recovery code is issued, and the row is not activated. A row with no method asks no code of anybody, and confirming it would activate a second factor no sign-in could ask for; UC-36 sent again gives it its method(s) (AF-36d) |
| AF-37b | `appCode` missing or incorrect, when `AppEnabled` — or the re-authentication budget is paused (FR-AU-13) | Return `401 Unauthorized` — "The password or code is incorrect." |
| AF-37c | `emailCode` missing, incorrect, expired, already used, or retired after five wrong guesses (FR-2F-13), when `EmailEnabled` | Return `401 Unauthorized` — "The password or code is incorrect.", the same answer as AF-37b. The code is not spent |
| AF-37d | Setup is already active (repeated confirm) | Return `409 Conflict` |

> **On requiring every selected method's code.** If both `App` and `Email` were chosen in UC-36, both codes are required in the same confirmation request. Confirming with only one channel would activate a method whose configuration was never actually exercised — for the app, that a QR code was scanned into a real authenticator; for email, that the address reliably receives mail — leaving a silently broken second factor discovered only at the next login.

---

### UC-38: Verify Second Factor (Login Challenge)

| Field | Value |
| ------- | ------- |
| **ID** | UC-38 |
| **Name** | Verify Second Factor |
| **Actors** | Anonymous (holding a challenge token from UC-11) |
| **Description** | Complete a login for a person with active two-factor authentication by exchanging a short-lived challenge token and a code — app, email, or a recovery code — for the real authentication token |
| **Preconditions** | UC-11's password check succeeded for a person with `TWO_FACTOR_AUTH.IsActive = true`, and UC-11 issued a challenge token instead of a full authentication token |
| **Postconditions** | A full authentication token is issued, exactly as FR-AU-03/FR-AU-04 describe for a direct login; if a recovery code was used, it is marked used |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant DB as Database

    U->>API: POST /api/auth/2fa/verify { challengeToken, code }
    API->>API: Validate challengeToken (signature, not expired, MFA-pending claim)
    API->>DB: Load the person's TWO_FACTOR_AUTH row
    API->>API: Verify code as a current TOTP/email code, or as an unused recovery code
    API->>DB: If a recovery code was used, mark it Used = true
    API->>API: Generate full JWT token { personId, role, scopeId/ownedScopeIds? }
    API-->>U: 200 OK { token, expiresAt, emailVerified }
```

1. Caller sends the challenge token from UC-11's login response, together with either a current app/email code or a recovery code.
2. The system validates the challenge token: signature, expiration, and that it carries the MFA-pending claim (FR-2F-10) — this endpoint is the only one that accepts such a token. The token must also still name the person's outstanding challenge: redeeming a challenge spends it, and a newer login replaces it, so a challenge is redeemable once (FR-2F-10).
3. The system checks the supplied value: a TOTP code against the stored secret, an email code against its stored hash and expiry, or a recovery code against the stored hashes — ignoring its hyphens, whitespace and case, and reading an O, I or L in a sixteen-character code as 0, 1 and 1; a code of the shorter `XXXX-XXXX` shape issued before still matches as it was stored (FR-2F-20). A guess with an app code or a recovery code is first charged to the challenge, which allows five (FR-2F-17); an email code's guesses are charged to the code (FR-2F-13). Every guess is also charged to the person, across challenges, and a correct password does not reset that count: the tenth failure locks the second factor, for fifteen minutes and twice as long at each repeat, up to a day, and only a second factor that checks out resets it (FR-AU-12).
4. If a recovery code was used, the system marks it consumed — it cannot be used again.
5. The system marks the challenge redeemed, then generates and returns the full authentication token, identical in shape to a direct UC-11 success. A person whose processing is restricted (NFR-24) — including one restricted after the challenge was issued — gets UC-11's AF-11i subject-rights-only token instead, and AF-38d's scope check does not apply to them.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-38a | Challenge token expired or invalid, already redeemed — by an earlier request or a simultaneous one (NFR-27) — or superseded by a newer login (FR-2F-10), retired after five app-code or recovery-code guesses (FR-2F-17), issued before the person's last credential change, so its security stamp is no longer theirs (FR-AU-11), or naming a person who is anonymised, or logically deleted and not under a restriction on processing (NFR-24) | Return `401 Unauthorized` |
| AF-38b | Code does not match any valid app code, email code, or unused recovery code — including an app code already accepted once (FR-2F-14) and an email code retired after five wrong guesses (FR-2F-13) — or the person's second factor is locked (FR-AU-12), whatever the code | Return `401 Unauthorized`. A locked second factor answers exactly as a wrong code does. The code is still checked, so a correct app code's time step is used up (FR-2F-14) and an email code's guess is counted (FR-2F-13), but no recovery or email code is spent and no token is issued |
| AF-38c | Recovery code already used | Return `401 Unauthorized`, same message as AF-38b (does not reveal that the code existed) |
| AF-38d | The submitted factor checks out, but the person's scope eligibility (AF-11d/AF-11e) no longer holds by the time this runs | Return `401 Unauthorized` with a distinct message, since — unlike AF-38a through AF-38c — nothing about the challenge token or the factor was wrong |
| AF-38e | The submitted factor checks out, but the person is a `User` whose scope is billed to an account that is `Suspended` (FR-BI-22) | `402 Payment Required` — "This app isn't available right now.", as UC-11's AF-11j |

> **On the single rejection.** As with UC-11's own AF-11a..e, AF-38a through AF-38c collapse to one indistinguishable `401` — telling an unauthenticated caller which part of their guess was wrong would leak whether a challenge token is merely expired versus outright forged, or whether a recovery code was ever real.
>
> **On AF-38d being separate.** AF-38d is not folded into that collapse: the caller who reaches it proved both a valid challenge token and a genuine factor, so the failure is not "you guessed wrong" but "your account stopped qualifying between UC-11 and now." There is nothing to hide by distinguishing it — the caller already holds proof they are who they say they are.

---

### UC-39: Disable Two-Factor Authentication

| Field | Value |
| ------- | ------- |
| **ID** | UC-39 |
| **Name** | Disable Two-Factor Authentication |
| **Actors** | User, Scope Admin, System Admin |
| **Description** | Turn off two-factor authentication for the caller's own account |
| **Preconditions** | Actor is authenticated; `TWO_FACTOR_AUTH.IsActive = true` for the person |
| **Postconditions** | The person's `TWO_FACTOR_AUTH` row and all of its recovery codes are permanently removed; every token the person held is revoked, the caller's own included (FR-AU-11) |

**Main Flow:**

```mermaid
sequenceDiagram
    actor P as Person
    participant API as Heimdall API
    participant DB as Database

    P->>API: POST /api/auth/2fa/disable { password, code }
    API->>DB: Load person and TWO_FACTOR_AUTH row
    API->>API: Verify password against PasswordHash/Salt
    API->>API: Verify code as a current TOTP/email code, or as an unused recovery code
    API->>DB: Delete TWO_FACTOR_AUTH row (cascades to recovery codes)
    API-->>P: 200 OK
```

1. Caller sends their current password together with a valid second factor — an app/email code or a recovery code.
2. The system verifies the password, exactly as UC-11 does.
3. The system verifies the second factor, exactly as UC-38 does.
4. Only when both check out, the system replaces the person's security stamp, revoking every token
   issued while the factor stood (FR-AU-11), then deletes the `TWO_FACTOR_AUTH` row, which cascades to
   its recovery codes.
5. The system returns success. The token that made the request is revoked with the rest, so the client signs in again; two-factor authentication no longer applies to that login.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-39a | Two-factor authentication is not active for the person | Return `404 Not Found` |
| AF-39b | Password mismatch, or the re-authentication budget is paused (FR-AU-13) | Return `401 Unauthorized` — "The password or code is incorrect." |
| AF-39c | Second factor invalid (per AF-38b/AF-38c) | Return `401 Unauthorized` — "The password or code is incorrect.", the same answer as AF-39b, so it does not say which of the two was wrong |

> **On requiring both factors to disable.** Password alone is not enough: an attacker holding only a stolen session or a leaked password should not be able to strip two-factor protection off an account they don't fully control. Requiring the second factor too makes disabling exactly as hard as a login.

---

### UC-40: Regenerate Recovery Codes

| Field | Value |
| ------- | ------- |
| **ID** | UC-40 |
| **Name** | Regenerate Recovery Codes |
| **Actors** | User, Scope Admin, System Admin |
| **Description** | Invalidate the caller's current recovery codes and issue a fresh set of ten |
| **Preconditions** | Actor is authenticated; `TWO_FACTOR_AUTH.IsActive = true` for the person |
| **Postconditions** | The previous ten recovery codes no longer validate; ten new ones exist, hashed, and were returned to the caller in plaintext this one time; every token the person held is revoked, the caller's own included (FR-AU-11) |

**Main Flow:**

```mermaid
sequenceDiagram
    actor P as Person
    participant API as Heimdall API
    participant DB as Database

    P->>API: POST /api/auth/2fa/recovery-codes/regenerate { code }
    API->>DB: Load TWO_FACTOR_AUTH row
    API->>API: Verify code as a current TOTP/email code, or as an unused recovery code
    API->>DB: Delete all existing TWO_FACTOR_RECOVERY_CODE rows for the person
    API->>API: Generate 10 new recovery codes, hashing each
    API->>DB: Store the 10 new hashed recovery codes
    API-->>P: 200 OK { recoveryCodes: [10 plaintext codes] }
```

1. Caller sends a valid second factor — an app/email code, or one of their remaining recovery codes.
2. The system verifies it, exactly as UC-38 does.
3. The system replaces the person's security stamp, revoking every token issued before (FR-AU-11): the
   codes are usually replaced because the old set may be known to somebody else, and so may a session
   opened with one.
4. The system generates ten new codes of the current shape (FR-2F-20), hashes each, and stores them,
   then deletes every earlier recovery code row for the person, including any still unused. This is
   also how a person holding the shorter codes issued before FR-2F-20 gets the stronger ones.
5. The system returns the ten new codes in plaintext — the only response that will ever contain them. The client keeps them, then signs in again.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-40a | Two-factor authentication is not active for the person | Return `404 Not Found` |
| AF-40b | Second factor invalid (per AF-38b/AF-38c), or the re-authentication budget is paused (FR-AU-13) | Return `401 Unauthorized` — "The password or code is incorrect." |

> **On invalidating the whole set.** Regeneration replaces all ten codes at once rather than topping up the used ones back to ten: a partial refill would leave old, already-distributed codes valid alongside new ones, defeating the point of rotating them.

---

### UC-46: Resend Second-Factor Email Code

| Field | Value |
| ------- | ------- |
| **ID** | UC-46 |
| **Name** | Resend Second-Factor Email Code |
| **Actors** | Anonymous (holding a challenge token from UC-11) |
| **Description** | Reissue the email code for a challenge that is still outstanding, so a person who never received the first one can ask for another without restarting sign-in |
| **Preconditions** | UC-11 issued a challenge token for a person whose `TWO_FACTOR_AUTH` has `EmailEnabled = true`, and that token has not yet expired |
| **Postconditions** | The person's outstanding email codes are retired and a fresh one is mailed to them; the challenge's reissue count is incremented. The challenge token itself is unchanged and its expiry is not moved |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant DB as Database
    participant M as Mail

    U->>API: POST /api/auth/2fa/challenge/resend { challengeToken }
    API->>API: Validate challengeToken (signature, not expired, MFA-pending claim)
    API->>DB: Load the person and their active TWO_FACTOR_AUTH row
    API->>DB: Increment the challenge's reissue count (refuse past the cap)
    API->>DB: Mark outstanding email codes Used = true
    API->>DB: Store a fresh 6-digit code, hashed, expiring per FR-2F-03
    API->>M: Send the code to the person's stored address
    API-->>U: 200 OK
```

1. Caller sends the challenge token UC-11's login response returned. Nothing else — no address, no scope, no credential.
2. The system validates the challenge token exactly as UC-38 step 2 does: signature, expiration, and the MFA-pending claim (FR-2F-10).
3. The system resolves the person the token names and their active two-factor configuration, and confirms the email method is enabled for them.
4. The system confirms the challenge has reissues left (FR-2F-13) and charges one against it.
5. The system retires the person's outstanding email codes and stores a fresh one, hashed, expiring per FR-2F-03.
6. The system mails the code to the person's stored address.
7. The system answers `200 OK`, carrying no data.

Step 5 is one transaction (#403): if the fresh code cannot be stored, the outstanding codes stay valid and nothing is mailed, so the person keeps the code they hold. The reissue of step 4 stays charged, since the budget is spent before the code goes out (NFR-27), and the answer is still step 7's: only a genuine challenge with reissues left can meet the failure, which is what the single answer keeps to itself. The failure is logged instead, without the address, the code or the challenge (NFR-22).

The same holds for whatever steps 3 to 6 throw (#412): a read, the charge or the lock the database fails, the request ended to break a deadlock or a commit that fails, which any other operation answers `500` or `503` (NFR-33), and a saturated password-hash gate. A forged or expired token stops at step 2 and reaches none of them, so only a genuine challenge can meet such a failure. It is caught, logged once at Error without the address, the code or the challenge (NFR-22), and answered as step 7. A reissue the password-hash gate sheds is the exception to the level only (#419): it is load, not a fault, so it is logged once at Warning, with a text of its own and no stack trace, and answered as step 7 all the same, since only a genuine challenge reaches the hashing and a `503` would tell it from a forged one. Its audit entry is that of any resend. What was done stands: a reissue already charged stays charged, and until step 5 commits the person keeps the code they hold; a failure after that commit leaves the old code retired and the fresh one unmailed. The person asks again or signs in again. While the database is down the operation therefore answers `200 OK` and sends nothing. Step 2 is not covered: the check of the token reads nothing stored and is the same for a forged token, so a failure of it is an ordinary error. A request its caller aborted is not logged as an error.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-46a | Challenge token missing, malformed, unsigned by this API, expired, or not carrying the MFA-pending claim — or no longer the person's outstanding challenge, because it was redeemed or a newer login replaced it (FR-2F-10), or issued before the person's last credential change (FR-AU-11) | Return `200 OK`, identical to the main flow. Nothing is sent |
| AF-46b | The challenge names a person who no longer exists, is anonymised, or is logically deleted and not under a restriction on processing (NFR-24) | Return `200 OK`, identical to the main flow. Nothing is sent. A restricted person's code is sent: they asked for it to finish signing in for their own rights (UC-11 AF-11i), which is the consent Art. 18(2) asks for |
| AF-46c | The person has no active two-factor configuration, or has one without the email method — an authenticator-app holder has no code to resend | Return `200 OK`, identical to the main flow. Nothing is sent |
| AF-46d | The challenge has already authorized its maximum reissues (FR-2F-13) | Return `200 OK`, identical to the main flow. Nothing is sent |
| AF-46e | A full authentication token is presented in place of a challenge token | Treated as AF-46a — the MFA-pending claim is absent, so it is not a challenge token (FR-2F-10) |

> **On the single answer.** Every flow above, and the main flow, return the same `200 OK` with the same message and no data. That is the point of the endpoint's design rather than an economy in writing it: this route is anonymous, and an answer that varied would say whether an address is registered, whether it has email two-factor enabled, and how much of its guessing budget is left. It is the same reasoning behind UC-11's AF-11a…AF-11e and UC-38's AF-38a…AF-38c, with the sign flipped — those collapse to one `401` because the caller asked to be let in; this collapses to one `200` because they asked for something to be sent, and "we have sent it if there was anything to send" is the most that can be said without answering a question they did not earn the right to ask.
>
> **On the challenge not being extended.** A reissue puts a fresh code inside the existing challenge's window; it never lengthens it and never returns a new challenge token. This is forced rather than chosen: a new token could only be returned for a challenge that was genuine, so returning one would be precisely the oracle the paragraph above rules out. The window's ceiling is therefore NFR-17's, which is the same ten minutes FR-2F-03 gives the code — so a reissue inside the window is worth having rather than a formality.
>
> **On the reissue cap.** FR-2F-13 retires an email code after five wrong guesses. Without a cap, this use case would turn that bound into five guesses times however many reissues a caller could obtain, which would make it a property of the rate limiter's configuration rather than of the specification. Three reissues per challenge keeps it stated: at most twenty guesses at a six-digit code per authentication, after which a further code costs a fresh password check — which is what FR-2F-13 always charged.

---

### UC-47: Register a Password User

| Field | Value |
| ------- | ------- |
| **ID** | UC-47 |
| **Name** | Register a Password User |
| **Actors** | Anonymous |
| **Description** | Create a password `User` in a scope without an administrator, where the scope's owners have opened self-registration. A registration that carries an invitation code is UC-68 instead |
| **Preconditions** | The scope exists, is not logically deleted, and its registration mode is open to self-registration — `OpenWithInvites` or `OpenWithoutInvites` (FR-SR-01, FR-RI-02); the request carries no invitation code |
| **Postconditions** | Either a pending registration exists and its link was sent, or the holder of the address was told of the attempt. The caller cannot tell which. No `User` exists until the link is followed with the password chosen at sign-up (FR-SR-07, FR-SR-09) |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant Q as Registration queue
    participant DB as Database
    participant M as Mail

    U->>API: POST /api/auth/register { name, email, password, scopeId }
    API->>API: Validate the request
    API->>DB: Confirm the scope is open
    API->>API: Hash the password
    API->>Q: Queue { scopeId, name, email, hash, salt }
    API-->>U: 202 Accepted
    Q->>DB: Re-check the scope, look the address up in the scope
    Q->>DB: Write a pending registration (address free)
    Q->>M: Send the confirmation email (UC-14 link)
    U->>API: POST /api/auth/verify-email { token, password } (UC-14)
    API->>API: Check the password against the stored hash
    API->>DB: Re-check the scope and the address
    API->>DB: Create the User, verified; remove the address's pending registrations
    API-->>U: 200 OK
```

1. Caller sends a name, an email address, a password and the scope's `PublicId`.
2. The system validates the request with the rules UC-06 path a applies (FR-SR-03).
3. The system confirms the scope exists, is live and is open to self-registration (its mode is `OpenWithInvites` or `OpenWithoutInvites`). A request with an `invitationCode` leaves this flow for UC-68.
4. The system hashes the password, queues the request and answers `202 Accepted` with a fixed message.
5. Afterwards, the system re-checks the scope and confirms the address is held by no live person and no Google User of the scope (FR-SR-04).
6. The system writes a pending registration — name, address, password hash and salt, and the hash of a single-use token, expiring with the email-verification token lifetime (FR-SR-08) — and mails the token's link (FR-EV-01/02), in a message that tells the registrant to enter the password chosen at sign-up. It creates no `User`.
7. The person follows the link (UC-14) and enters the password chosen at sign-up (FR-SR-09).
8. The system checks the password against the stored hash, re-checks that the scope is still open and the address still free, creates the `User`, verified, records its legal basis (NFR-23), and removes the address's pending registrations (FR-SR-07).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-47a | The scope is missing, logically deleted, or `Closed` — with or without an invitation code | `403 Forbidden` — "This instance is not accepting new accounts.", one message for all three. Nothing is queued |
| AF-47b | The address is already held in the scope by a live person or a Google User | `202 Accepted`, identical to the main flow. Nothing is created; the holder is emailed, at the address on their record, that someone tried to register their address, unless their processing is restricted (NFR-24) or they are a Google User who has been logically deleted, who could not act on it (FR-SR-05) |
| AF-47c | The request is malformed | `400 Bad Request` with the field's message. Nothing is queued |
| AF-47d | The scope is deleted, or its mode stops being open to self-registration, while the request waits | Nothing is created or sent |
| AF-47e | The link is followed after it expired | UC-14 AF-14a: `400 Bad Request` — "Token expired". No `User` is created |
| AF-47f | The scope is deleted or its mode stops being open to self-registration, or the address is taken, before the link is followed | UC-14 AF-14c: `400 Bad Request` — "Invalid token". No `User` is created |
| AF-47g | The registrant signs in before following the link | UC-11 AF-11a: `401 Unauthorized`, identical to a wrong password — no `Person` exists to find |
| AF-47h | The link is followed without the password chosen at sign-up | `422 Unprocessable Entity` — "Enter the password you chose when you signed up to finish creating your account." The registration is not consumed (FR-SR-09) |
| AF-47i | The link is followed with a wrong password | `401 Unauthorized` — "That password does not match the one chosen when signing up." The registration is not consumed, but the guess is charged before it is compared (NFR-27): on the 10th wrong password the registration is discarded, that attempt is still answered `401`, and the link then answers UC-14 AF-14c (FR-SR-09) |
| AF-47j | The link is followed again after the account exists | UC-14 AF-14c: `400 Bad Request` — "Invalid token". The registration was removed when the account was created, so there is nothing to claim and nothing is created |
| AF-47k | The address already has three live pending registrations in the scope (FR-SR-13) | `202 Accepted`, identical to the main flow. Nothing is stored or mailed; the three links already sent keep working |
| AF-47l | The address is held (AF-47b), and three attempt notices have gone to it within the current day, whichever scopes they were for (FR-SR-14) | `202 Accepted`, identical to the main flow. Nothing is created and no notice is sent |
| AF-47m | The address is free, but the scope already holds `HEIMDALL_REGISTRATION_MAX_PENDING_PER_SCOPE` (1000 by default) live pending registrations, whatever their addresses (FR-SR-15) | `202 Accepted`, identical to the main flow. Nothing is stored or mailed; a Warning with the marker `REGISTRATION_CAP_REACHED` and the scope's id is logged, never the address |
| AF-47n | The scope is `InviteOnly` and the request carries no invitation code (FR-RI-20) | `403 Forbidden` — "This scope accepts registrations by invitation only.", so a client knows to ask for a code; the scope is addressed by an unguessable identifier, so this discloses nothing about any person. Nothing is queued. With a code, see UC-68 |
| AF-47o | When the link is followed, the scope is billed to an account that is not in force (a `PastDue` one included) or at its user limit (FR-BI-05); the caller is anonymous, so the answer never says why, and "Your account's payment is overdue." is for an owner (UC-06) | `403 Forbidden` — "This app isn't accepting new accounts right now." No `User` is created; the registration is kept until it expires, so the link works again once there is room |

> **On the single answer.** As UC-12 and UC-46 do, this anonymous route answers a free and a taken address alike, in content and in time (FR-SR-06). Everything whose cost depends on the answer runs after the response. The scope check stays on the request path because it says nothing about any address.

> **On the mail an address can be sent.** Each request may mail the address it names, and the caller
> cannot see whether it did, so the bound has to be on the recipient rather than the caller: the
> per-IP rate limit does nothing against a sender with many source addresses. AF-47k bounds the
> confirmation mail to three live links per scope; AF-47l bounds the notices to three a day per
> address across every scope; AF-47m bounds the scope, whatever the addresses, since many source
> addresses outpace the per-IP limit and a pending registration is purged only once it expires. All
> three are applied after the response, like everything else that depends on the address, so they
> change nothing the caller sees.

---

## UC-41: Export Own Personal Data

| | |
| --- | --- |
| **ID** | UC-41 |
| **Name** | Export Own Personal Data |
| **Actor** | Any authenticated identity — a person of any role, or a Google User |
| **Description** | A data subject obtains a copy of everything held about them, with the context that makes it intelligible (GDPR Art. 15 and 20, LGPD Art. 18 II and V). |
| **Preconditions** | The caller holds a valid authentication token. |
| **Postconditions** | None; the use case discloses. One audit entry records that it did. |

**Main flow**

1. The system resolves the subject from the authentication token — never from the request, which carries no identifier for one.
2. The system assembles the identity, the security state — whether a password and second factor are set, and the counters and locks of the login lockout (FR-AU-09), the second-factor budget (FR-AU-12) and the re-authentication budget (FR-AU-13) — the lawful basis and notice version, the deletion and erasure state, scope memberships and ownerships, owned applications, and the audit entries still attributed to the subject — those the subject made (`involvement` `Actor`) and those another identity made about them (`Target`), the second without naming who acted.
3. The system adds the context Art. 15 requires alongside the data: who else receives it, how long each category is kept, and what is held but not reproduced.
4. The system returns the document with `Cache-Control: no-store`.

**Alternative flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-41a | The token names no person and no Google User | `NotEligible` (403) |
| AF-41b | More audit entries exist than the document carries | The copy is returned with `auditEntriesTruncated` set. A silently truncated copy is not the copy Art. 15 asks for |

**Notes**

- **`POST`, for something that reads.** A `GET` response is cacheable, and this one is a document containing everything about a person — exactly what must not sit in a proxy or browser cache. The export is also the highest-value action a stolen token can take, so it must reach the audit trail, which here means being a command.
- **One endpoint, not one per identity type.** The subject is the token's, so a second endpoint would be a second way to say the same thing and a second place to get authorization wrong.
- **Secret material is named, not reproduced.** Art. 15(4) says the right to a copy must not adversely affect others' rights, and reproducing a password hash or a TOTP secret would hand whoever holds the document the material to attack the account. Each is listed with the reason, so the subject learns what exists.
- **A suspended identity can still export.** The lookups omit the `!IsDeleted` filter most handlers apply: somebody suspended pending erasure has more reason to want a copy than anyone, and Art. 15 is not conditional on the account being in good standing.
- **So can a restricted one** (NFR-24: "remaining reachable by its own subject's export"). The liveness check that refuses a restricted or suspended identity's token everywhere else steps aside for this endpoint and for UC-42, UC-44 and UC-45; an anonymised identity is still refused.
- **Entries about the subject are included.** Art. 15 covers data about them, whoever acted: an administrator's update of their account is one. Each entry says which it is, and a `Target` entry carries no identifier of the actor, whose data Art. 15(4) protects.
- **Cleared audit attributions cannot appear.** Once NFR-21 clears an attribution, nothing connects the entry to the person; reporting it would itself be a re-identification.

---

## UC-42: Request Erasure of Own Identity

| | |
| --- | --- |
| **ID** | UC-42 |
| **Name** | Request Erasure of Own Identity |
| **Actor** | Any authenticated identity — a person of any role, or a Google User |
| **Description** | A data subject asks for their own identity to be erased (GDPR Art. 17, LGPD Art. 18 VI). The request is recorded, the deadline starts, and the identity is suspended immediately; the anonymisation pass (NFR-20) carries the erasure out. |
| **Preconditions** | The caller holds a valid authentication token and has not already requested erasure. |
| **Postconditions** | The request and its deadline are recorded, and any restriction the subject had in place (UC-44) is lifted. The identity is suspended, unless something blocks it, in which case the blocking reason is recorded and the deadline still runs. |

**Main flow**

1. The caller submits their credential: a password if they are a person, a freshly issued Google ID token if they are a Google User.
2. The system resolves the subject from the authentication token — never from the request, which carries no identifier for one.
3. The system verifies the credential against that identity.
4. The system records `ErasureRequestedAt` and computes `ErasureDueAt` from the statutory deadline, storing it so a later configuration change cannot move an obligation that has already attached.
5. If the subject's processing is restricted (UC-44), the system lifts the restriction in the same write, as UC-45 does for a subject lifting their own — no notification — and records the lift in the audit trail (NFR-09).
6. The system suspends the identity, marking the deletion as subject-requested so the shorter deadline applies.
7. The system returns the request timestamp, the deadline, and whether a restriction was lifted.

**Alternative flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-42a | The credential is absent, wrong, unverifiable, a Google ID token already used (FR-GO-21), or names a different Google account — or, for a person, their re-authentication budget is paused (FR-AU-13) | 401. A person's password is refused with "The password or code is incorrect.", the answer every re-authentication shares; a Google User's ID token with `CredentialNotAccepted`. Nothing is recorded. A bearer token alone must not be able to trigger an irreversible operation. |
| AF-42b | The token names no live person and no live Google User | `NotEligible` (403), answered alike for every such condition. |
| AF-42c | An erasure has already been requested | `ErasureAlreadyRequested` (409). Checked before the credential, so a repeat costs no password derivation — and before AF-42b, so a subject whose first request suspended them is told it exists rather than that they are not eligible. |
| AF-42d | The caller is the only active owner of an **unbilled** scope: no other owner is live, unrestricted and without an erasure request (NFR-12). Billed scopes never block it (AF-42f) | `ErasureRequestedButBlocked` (200). The request is recorded and the deadline runs; the identity is **not** suspended, and the reason is stored for UC-43. A restriction is still lifted (step 5). The anonymisation pass retries it once an owner has been transferred (UC-21). |
| AF-42e | The caller is the last active System Admin: no other System Admin is live, unrestricted and without an erasure request (NFR-32) | As AF-42d, with the reason "The account is the last active System Admin; another System Admin must be added first." The anonymisation pass retries it once another active System Admin exists (UC-08 promotes one, UC-06 creates one). AF-42d's reason is recorded when both apply; the retry checks both |
| AF-42g | The caller holds a customer account with a subscription (`BillingSubscriptionId` set by the configured provider, or by any while billing is off) (FR-BI-18) | `409 Conflict` — "The customer account's subscription must be canceled first." The request is not recorded and the identity is not suspended, so the payment provider cannot keep charging a suspended or erased person. Checked first, before AF-42a's credential, and again under the account's row lock as the request is recorded, as AF-09h. The anonymisation pass asks it under the same lock, both when it completes an erasure and when it retries a blocked suspension. It skips a person whose account holds a subscription: the erasure stays pending, the pass logs it, and takes the person on its next run once the subscription is gone |
| AF-42f | The caller holds a customer account (FR-BI-07) | When the identity is suspended, the live billed scopes the caller alone owns are logically deleted with it, as UC-09's AF-09g, and the account becomes `NoPlan` under its row lock, as there. The anonymisation pass that completes the erasure hard-deletes them, as UC-10's AF-10e, under the same lock. The caller reads what will happen first from `GET /api/persons/me/deletion-impact`, which a restricted session may call and whose `subscriptionBlocks` says whether AF-42g refuses the request |

**Notes**

- The suspension is immediate and deliberate: a subject who has asked to be erased has withdrawn the basis on which the account operates, so continuing to authenticate them while the deadline runs would be processing they have objected to.
- AF-42d is a success rather than a refusal. The subject's right does not depend on the scope's ownership arrangements, and GDPR Art. 12(3)'s clock starts at the request whether or not anything blocks it. Answering 4xx would tell the subject their right had been refused when it has not.
- Because it verifies a password, this use case's endpoint is governed by NFR-18 rather than NFR-05.
- **A restricted subject may request erasure, and the request lifts the restriction** (NFR-24). The right does not lapse with the restriction, and the request is the subject's own consent to the processing it involves (Art. 18(2)). Left in place, the restriction would keep the record out of the anonymisation pass while the deadline ran out. Only the subject can impose a restriction (UC-44), and only the subject, credential in hand, can reach this step — so the request is their later and more specific instruction, and it supersedes their wish that the record be preserved. No Art. 18(3) notification is sent: the subject is the person it would inform (UC-45). The response says so (`restrictionLifted`), and the audit trail records a `LiftProcessingRestrictionCommand` entry on the subject beside the request's own.
- **A restriction imposed after the request holds the erasure.** A suspended identity may still restrict (UC-44), and that later instruction is not overridden: NFR-24 keeps the record out of the anonymisation pass until it is lifted — by the subject (UC-45), or by a System Admin after informing them — and UC-43 shows it meanwhile. Repeating the erasure request is AF-42c and lifts nothing.
- This use case does **not** change UC-09 or UC-10. Those remain administrative operations and keep refusing self-deletion; this is a separate path with a different actor and a different meaning.

---

## UC-44: Restrict Processing of Own Identity

| | |
| --- | --- |
| **ID** | UC-44 |
| **Name** | Restrict Processing of Own Identity |
| **Actor** | Any authenticated identity — a person of any role, or a Google User |
| **Description** | A data subject suspends processing of their identity without anything being deleted (GDPR Art. 18, LGPD Art. 18 III–IV), while something about it is disputed. |
| **Preconditions** | The caller holds a valid authentication token and is not already restricted. |
| **Postconditions** | The identity is restricted. Nothing is deleted, and no retention window starts. |

**Main flow**

1. The caller names one of Art. 18(1)'s four grounds.
2. The system resolves the subject from the authentication token — never from the request.
3. The system records the restriction and the ground.
4. From that moment the identity can authenticate only for its subject's own rights (a subject-rights-only token — UC-11 AF-11i, UC-25 AF-25e), receives no email but the second-factor codes its subject asks for when signing in, and is withheld from tenant-facing listings.

**Alternative flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-44a | Already restricted | `ProcessingAlreadyRestricted` (409) |
| AF-44b | The ground is not one of Art. 18(1)'s four | `RestrictionGroundUnknown` (400) |
| AF-44c | The token names no live identity | `NotEligible` (403) |

**Notes**

- **Never refused for the last System Admin** (NFR-32). A restriction is the subject's right, so the last active System Admin may restrict their own processing, leaving none active until they lift it (UC-45) or another is added.
- **Restriction is not deletion, and the two are independent states.** `IsDeleted` means the identity is on its way out — excluded from reads, cascaded by UC-04, eventually anonymised by NFR-20. A restriction means the opposite: the record is disputed and must be preserved exactly as it stands. Reusing the flag would start an erasure clock on data the subject has specifically asked be kept.
- **No credential is required, unlike UC-42.** Erasure is irreversible and demands proof the person is present. A restriction destroys nothing and is liftable, and somebody asking for one may be doing so precisely because they believe the account is compromised — demanding the password of a person in that position would be the wrong way round.
- **A suspended identity may still restrict.** Art. 18 does not require the account to be in good standing, and a person pending erasure may well want to contest what is held about them. Such a restriction holds the erasure until it is lifted (UC-45), because it is the subject's later instruction; the reverse order differs — an erasure request lifts a restriction already in place (UC-42).
- **A restricted identity can still reach this use case and its siblings.** Every other endpoint refuses its token (NFR-24), but UC-41, UC-42, UC-44 and UC-45 are how the subject exercises their rights over the restricted record, so they admit a restricted or suspended (not anonymised) subject and answer with their own flows — here, AF-44a.
- The grounds are an enum rather than free text: Art. 18(1) is exhaustive, so prose would add unbounded personal data with no purpose the ground does not already serve.

---

## UC-45: Lift a Restriction on Processing

| | |
| --- | --- |
| **ID** | UC-45 |
| **Name** | Lift a Restriction on Processing |
| **Actor** | The subject, for their own; a System Admin, for anyone's |
| **Description** | Ends a restriction, after informing the subject where the law requires it (GDPR Art. 18(3)). |
| **Preconditions** | The named identity is restricted. |
| **Postconditions** | The restriction is cleared. Where somebody else lifted it, the notification is recorded. |

**Main flow**

1. The system resolves the subject — the caller's own identity, or the one named where a System Admin is acting.
2. Where the caller is not the subject, the system informs the subject **before** proceeding.
3. The system clears the restriction and records that the notification happened.

**Alternative flows**

| ID | Condition | Outcome |
| --- | --- | --- |
| AF-45a | The identity is not restricted | `NotRestricted` (404) |
| AF-45b | The subject could not be informed | `RestrictionLiftNotificationFailed` (503). The restriction stands |
| AF-45c | A non-System-Admin names somebody else, or a System Admin who is themselves restricted or suspended, or who holds a subject-rights-only token, does | `NotEligible` (403) |

**Notes**

- **AF-45b is the opposite of how every other delivery in this API behaves.** Elsewhere a failed send is deliberately not the caller's problem: a verification email that does not arrive is re-requested, and surfacing the failure would leak whether an address exists. Art. 18(3) makes this one a precondition — the subject "shall be informed before the restriction is lifted" — so a lift that proceeded after a failed send would be unlawful, and would look identical to one that worked.
- **The subject can reach this while restricted.** Their token is refused everywhere else (NFR-24), but lifting their own restriction is their right, so this endpoint admits it. It admits nothing more: a restricted System Admin is a subject here, not an administrator (AF-45c).
- **Signing in still reaches it.** A subject whose earlier tokens have expired signs in as usual and is issued a subject-rights-only token (UC-11 AF-11i, UC-25 AF-25e, UC-38), which this endpoint admits. That token acts for its subject alone — a System Admin holding one is refused somebody else's (AF-45c) — and stays confined to UC-41, UC-42, UC-44 and UC-45 after the lift, so the subject signs in again for a full token.
- **A subject lifting their own needs no notification.** They are the person Art. 18(3) exists to inform. Requiring an email to somebody standing in front of you, and refusing their request when it bounces, would be the article's letter against its purpose.

---

## UC-43: List Outstanding Erasure Requests

| | |
| --- | --- |
| **ID** | UC-43 |
| **Name** | List Outstanding Erasure Requests |
| **Actor** | System Admin |
| **Description** | Lists the erasure requests that have been made and not yet carried out, soonest deadline first, flagging those already overdue. |
| **Preconditions** | The caller is a System Admin. |
| **Postconditions** | None; the use case reads. |

**Main flow**

1. The system reads the outstanding requests from both identity tables — those with a request recorded and no anonymisation yet.
2. The system marks each as overdue or not, against the moment the queue is read.
3. The system returns them paginated, soonest deadline first, optionally filtered to the overdue ones.

**Notes**

- The listing exists because a deadline nobody can see is a deadline nobody meets. Most requests need no human at all — the anonymisation pass carries them out — but the ones AF-42d blocks need an owner transferred first, and without this they would sit unnoticed until the deadline had passed.
- A Scope Admin is deliberately excluded, though they administer their scope's users: which of them has asked to be erased is not something the request entitles anyone to know.
- The projection carries no name and no email address. The subject has asked to be erased; a queue an administrator works from is the last place to widen who sees their details.

---

### UC-48: List the Audit Trail

| Field | Value |
| ------- | ------- |
| **ID** | UC-48 |
| **Name** | List the Audit Trail |
| **Actors** | System Admin |
| **Description** | Read the audit trail (NFR-09) through the API via `GET /api/audit-log`, newest first, filtered by when an entry was recorded, by actor, action, target and outcome |
| **Preconditions** | Actor is authenticated as a System Admin |
| **Postconditions** | None; the use case reads, and the read itself is not audited |

**Main Flow:**

```mermaid
sequenceDiagram
    actor SA as System Admin
    participant API as Heimdall API
    participant DB as Database

    SA->>API: GET /api/audit-log?from&to&actorId&action&targetId&succeeded&pageNumber&pageSize
    API->>API: Validate the filters and the page
    API->>DB: Read the matching AUDIT_LOG rows, newest first
    API-->>SA: 200 OK — a page of entries
```

1. A System Admin requests the audit trail, optionally filtering by an inclusive range of when entries were recorded (`from`, `to`, UTC; a value without an offset is read as UTC), by the actor's identifier, by the exact action (the command's type name, e.g. `CreateScopeCommand`), by the affected entity's identifier, and by outcome (`succeeded`), and paging the result (FR-AT-01). Filters combine with AND; an empty `action` is no filter.
2. The system validates the request: the range must not run backwards, the action must fit its column (200 characters), and the page must be within NFR-10's bounds.
3. The system returns the matching entries newest first, ties broken by the order they were written, each with its identifier, when it was recorded, the actor and their role — or, for an application that acted with its own token (FR-AP-18), the application's identifier (`actorApplicationId`) and no person —, the action, the target, whether it succeeded and, for a refusal, the canonical reason (FR-AT-02).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-48a | A filter or the page is invalid — the range ends before it starts, the action is longer than 200 characters, or the page is out of bounds | `400 Bad Request` — "The end of the date range must not be earlier than its start." or the pagination message |
| AF-48b | The caller is not a System Admin | `403 Forbidden`; an anonymous caller gets `401 Unauthorized` |
| AF-48c | No entry matches | `200 OK` with an empty page |

> **On cleared actors.** The listing shows each entry as stored and never reconstructs a cleared
> actor — no join to `PERSON`, no inference from other entries (NFR-09, NFR-21, Data Retention
> Schedule §7.1). An entry whose attribution period is over, or whose actor has been anonymised,
> reads `actorId: null`, and filtering by `actorId` cannot find it. The same holds for targets: an
> entry whose target was a person or Google User has that target cleared on the same two grounds and
> reads `targetId: null`, so filtering by `targetId` cannot find it either. So does an entry whose
> target was hard-deleted (UC-05, UC-10, UC-29) — the hard delete's own entry included — on the pass
> after the delete, at any age, because the hard delete tombstoned the id first (#195). Targets
> naming anything else — a scope, an application, a credential, a permission — are kept and stay
> filterable, as is the id of a person hard-deleted before tombstones existed, which nothing
> recorded.
>
> **On Scope Admins.** `AUDIT_LOG` has no scope column, and an old entry's target may since have been
> deleted or anonymised, so the trail cannot be divided by scope reliably. The listing is therefore
> System Admins' only.

---

### UC-49: List Pending Registrations

| Field | Value |
| ------- | ------- |
| **ID** | UC-49 |
| **Name** | List Pending Registrations |
| **Actors** | System Admin, Scope Admin |
| **Description** | List the self-registrations (UC-47) of a scope that are awaiting confirmation, via `GET /api/scopes/{id}/pending-registrations` |
| **Preconditions** | Actor is authenticated; the scope exists and is not logically deleted |
| **Postconditions** | None; the use case reads |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Scope Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: GET /api/scopes/{id}/pending-registrations?pageNumber&pageSize
    API->>DB: Find the live scope
    API->>DB: Confirm the actor may manage it
    API->>DB: Read the scope's PENDING_REGISTRATION rows, newest first
    API-->>A: 200 OK — a page of registrations
```

1. A System Admin or a Scope Admin requests a scope's pending registrations, paging the result (FR-SR-11).
2. The system confirms the scope exists and is not logically deleted.
3. The system confirms the actor may manage the scope: a System Admin always may; a Scope Admin must own it.
4. The system returns the scope's pending registrations, newest first, each with its identifier, name, address, when it was stored and expires, how many wrong confirmation passwords it may still take (never below zero), and whether it has already expired. Whether the scope is still open to self-registration does not matter. The password hash, salt and token hash are never returned.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-49a | The scope is not found or is logically deleted | `404 Not Found` — "Scope not found." |
| AF-49b | The actor is neither a System Admin nor an owner of the scope | `403 Forbidden` — "You are not an owner of the target scope."; a `User` is refused `403` by the role gate, an anonymous caller `401` |
| AF-49c | Nothing is pending | `200 OK` with an empty page |
| AF-49d | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." The holder and a System Admin read as before |

> **On anti-enumeration.** FR-SR-06's guarantee is about the anonymous `POST /api/auth/register`,
> which still answers free and taken addresses alike. This listing is authenticated and limited to
> the scope's owners, who would see the same name and address in their user list once the
> registration is confirmed, and a taken address never produces a pending row — so it reveals
> nothing about existing accounts.

---

### UC-50: Discard a Pending Registration

| Field | Value |
| ------- | ------- |
| **ID** | UC-50 |
| **Name** | Discard a Pending Registration |
| **Actors** | System Admin, Scope Admin |
| **Description** | Remove one of a scope's pending self-registrations, so its link stops working, via `DELETE /api/scopes/{id}/pending-registrations/{registrationId}` |
| **Preconditions** | Actor is authenticated; the scope exists and is not logically deleted; the registration belongs to it |
| **Postconditions** | The registration no longer exists; following its link answers as for any unknown token; the discard is audited with the registration as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Scope Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: DELETE /api/scopes/{id}/pending-registrations/{registrationId}
    API->>DB: Find the live scope, confirm the actor may manage it
    API->>DB: Find the registration within that scope
    API->>DB: Delete it
    API->>DB: Write the audit entry (target: the registration)
    API-->>A: 200 OK
```

1. A System Admin or a Scope Admin asks to discard a scope's pending registration, by the identifier UC-49 returned (FR-SR-12).
2. The system confirms the scope exists, is not logically deleted, and that the actor may manage it.
3. The system finds the registration among that scope's.
4. The system deletes it, records the discard in the audit trail with the registration as target (NFR-09), and answers with its identifier. Following its link now behaves as for any unknown token (UC-14 AF-14c); the registrant may sign up again.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-50a | The scope is not found or is logically deleted | `404 Not Found` — "Scope not found." |
| AF-50b | The actor is neither a System Admin nor an owner of the scope | `403 Forbidden` — "You are not an owner of the target scope."; a `User` `403`, an anonymous caller `401` |
| AF-50c | No registration with that identifier belongs to the scope — it never existed, belongs to another scope, or was confirmed or purged a moment earlier | `404 Not Found` — "Pending registration not found." Nothing is removed |
| AF-50d | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is deleted. The holder and a System Admin delete as before |

---

### UC-51: Send a Verification Email on a Person's Behalf

| Field | Value |
| ------- | ------- |
| **ID** | UC-51 |
| **Name** | Send a Verification Email on a Person's Behalf |
| **Actors** | System Admin, Scope Admin, Email Service |
| **Description** | An administrator has a fresh verification link mailed to a person's own address, via `POST /api/persons/{id}/verification-email` |
| **Preconditions** | Actor is authenticated; the person exists; a Scope Admin acts only on a `User` of a scope they own |
| **Postconditions** | The person's live verification links are retired and a new one is mailed to their stored address; the request is audited with the person as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Scope Admin
    participant API as Heimdall API
    participant DB as Database
    participant M as Email Service

    A->>API: POST /api/persons/{id}/verification-email
    API->>DB: Find the person, confirm the actor may act on them
    API->>API: Refuse if restricted, deleted or already verified
    API->>DB: Any verification token issued within the cooldown?
    API->>DB: Retire live verification tokens, write a new one
    API->>M: Send the link to the person's stored address
    API-->>A: 200 OK
```

1. A System Admin or a Scope Admin asks for a verification email for a person, by the person's identifier; there is no body (FR-EV-06).
2. The system finds the person and confirms the actor may act on them: a System Admin on anyone; a Scope Admin only on a `User` of a scope they own.
3. The system refuses a person whose processing is restricted (NFR-24), who is logically deleted, or whose address is already verified.
4. The system refuses if a verification email went to this person within the cooldown — any verification token issued for them in that window, by anyone, used or not (FR-EV-07).
5. As UC-15 does, the system retires the person's live verification tokens, issues a new one and mails its link to the person's stored address, using the scope's verification URL when it has one. Retiring the live tokens and storing the new one are one transaction (#405), and the link is mailed only once it is committed: if the new token cannot be stored, the request is answered as any failed write is (`503 Service Unavailable` when the database may accept it later), nothing is mailed, the person's live links stay valid, and no cooldown starts (step 4), since no token was issued.
6. The system answers with a fixed message; the token is never returned, logged or accepted.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-51a | No person has that identifier (including a Google User's identifier) | `404 Not Found` — "Person not found." |
| AF-51b | The actor may not act on this person — a Scope Admin aiming at anyone but a `User` of a scope they own | `403 Forbidden` — "You are not allowed to send email to this person."; a `User` is refused `403` by the role gate, an anonymous caller `401` |
| AF-51c | The person's processing is restricted, or they are logically deleted | `409 Conflict` — "Processing of this person's data is restricted, so no email was sent." or "This person is deleted, so no email was sent." |
| AF-51d | The address is already verified | `400 Bad Request` — "Email already verified." |
| AF-51e | A verification email went to this person within the cooldown (`HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS`, 5 minutes by default) | `429 Too Many Requests` — "An email of this kind was sent to this person recently. Try again in a few minutes." Nothing is sent |
| AF-51f | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

> **Best effort.** The cooldown is read from the issued token rows, not held under a lock, so
> simultaneous requests for the same person can both pass it. Both then send, one after the other
> (UC-15, #428): the second retires the link the first stored, so the person is mailed two links and
> only the later one works.
>
> **On delivery.** `200` means the email was handed to the sender. A delivery failure is logged and
> swallowed, as for every email this API sends.

---

### UC-52: Send a Password Reset on a Person's Behalf

| Field | Value |
| ------- | ------- |
| **ID** | UC-52 |
| **Name** | Send a Password Reset on a Person's Behalf |
| **Actors** | System Admin, Scope Admin, Email Service |
| **Description** | An administrator has a password-reset link mailed to a person's own address, via `POST /api/persons/{id}/password-reset` |
| **Preconditions** | Actor is authenticated; the person exists and could sign in (UC-12's eligibility); a Scope Admin acts only on a `User` of a scope they own |
| **Postconditions** | A new reset token exists for the person and its link was mailed to their stored address; the request is audited with the person as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Scope Admin
    participant API as Heimdall API
    participant DB as Database
    participant M as Email Service

    A->>API: POST /api/persons/{id}/password-reset
    API->>DB: Find the person, confirm the actor may act on them
    API->>API: Apply UC-12's eligibility
    API->>DB: Any reset token issued within the cooldown?
    API->>DB: Write a reset token
    API->>M: Send the link to the person's stored address
    API-->>A: 200 OK
```

1. A System Admin or a Scope Admin asks for a password reset for a person, by the person's identifier; there is no body (FR-PR-05).
2. The system finds the person and confirms the actor may act on them, as UC-51.
3. The system applies UC-12's eligibility, shared with it: the person's processing must not be restricted, the person must not be logically deleted, and the account must be able to sign in — a `User`'s scope live, a `ScopeAdmin` owning at least one live scope.
4. The system refuses if a reset email went to this person within the cooldown — any reset token issued for them in that window, by anyone, used or not (FR-PR-06).
5. The system issues a reset token and mails its link to the person's stored address, using the scope's reset URL when it has one. Unlike UC-12 the work is not queued: the caller is authenticated and is owed a real answer. Earlier live reset links are left as UC-12 leaves them.
6. The system answers with a fixed message; neither a token nor a password is returned, logged or accepted.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-52a | No person has that identifier | `404 Not Found` — "Person not found." |
| AF-52b | The actor may not act on this person | `403 Forbidden` — "You are not allowed to send email to this person."; a `User` `403`, an anonymous caller `401` |
| AF-52c | The person's processing is restricted, or they are logically deleted | `409 Conflict` — the restricted or deleted message of AF-51c |
| AF-52d | The account cannot sign in — a `User` whose scope is logically deleted, or a `ScopeAdmin` with no live scope | `409 Conflict` — "This person's account cannot sign in, so no password reset was sent." |
| AF-52e | A reset email went to this person within the cooldown | `429 Too Many Requests` — "An email of this kind was sent to this person recently. Try again in a few minutes." Nothing is sent |
| AF-52f | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |


> **Best effort.** As for UC-51, simultaneous requests for the same person can both pass the cooldown.

---

### UC-53: Issue an Application Credential

| Field | Value |
| ------- | ------- |
| **ID** | UC-53 |
| **Name** | Issue an Application Credential |
| **Actors** | System Admin, Scope Admin |
| **Description** | Give a registered application a secret it can exchange for a token (UC-56), via `POST /api/scopes/{scopeId}/applications/{id}/credentials`. The body is optional and carries only `expiresAt` |
| **Preconditions** | Actor is authenticated as a System Admin, or as a Scope Admin who owns the application and still owns its scope (UC-17 AF-17b); the application is live and sits in the addressed, live scope; it holds fewer than two live credentials |
| **Postconditions** | A credential exists whose SHA-256 hash alone is stored; the secret was returned once and is held nowhere; the issue is audited with the credential as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Scope Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: POST /api/scopes/{scopeId}/applications/{id}/credentials (expiresAt?)
    API->>API: Validate the expiry
    API->>DB: Find the live application in the live scope
    API->>API: Confirm the actor may manage it
    API->>API: Generate a secret, hash it
    API->>DB: Lock the application's row, count live credentials, insert if fewer than two
    API-->>A: 201 Created — id, secret, createdAt, expiresAt
```

1. A System Admin or a Scope Admin asks for a credential for an application, optionally with an expiry (`expiresAt`) (FR-AP-10).
2. The system validates the expiry: it must be in the future, and a value without an offset (what a `datetime-local` input produces) is read as UTC.
3. The system resolves the application in the addressed scope; it must be live, and so must the scope.
4. The system checks the actor may manage the application: a System Admin always may; a Scope Admin only if they own the application and still own its scope (FR-AP-12).
5. The system generates a secret (`hds_` plus 32 random bytes, base64url, 47 characters) and stores only its SHA-256, under a lock on the application's row, provided fewer than two live credentials exist (FR-AP-11). Two administrators issuing at the same moment cannot leave three live secrets.
6. The system answers `201 Created` with the credential's `id`, the `secret`, `createdAt` and `expiresAt`. The audit entry names the credential as target and never holds the secret (NFR-09).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-53a | No live application with that id in the addressed, live scope (also a logically deleted application, or one in another scope) | `404 Not Found` — "Application not found." |
| AF-53b | A Scope Admin who does not own the application, or no longer owns its scope | `403 Forbidden` — "You are not allowed to manage this application's credentials."; a `User` `403`, an anonymous caller `401` |
| AF-53c | `expiresAt` is not in the future, or the body cannot be read (not JSON, or an `expiresAt` that is not a date-time) | `400 Bad Request` — "The expiry must be in the future." or, for a body that cannot be read, "The request is malformed." (answered before the use case runs, NFR-10); never a credential without expiry |
| AF-53d | The application already holds two live credentials | `409 Conflict` — "This application already has two live credentials. Revoke one before issuing another." |
| AF-53e | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

> **Why two.** A secret is rotated without downtime by issuing the second, deploying it to the
> consumer, and only then revoking the first (FR-AP-11). A third would only let spent secrets pile
> up unrevoked. A credential that has expired or been revoked does not count towards the two.
>
> **Why the secret is never shown again.** Heimdall keeps the hash alone, so neither the database,
> a backup nor a log can leak it, and no later call can return it. A lost secret is replaced, not
> recovered: issue another and revoke the lost one. The `hds_` prefix lets a secret scanner
> recognise a leak (TH-33).

---

### UC-54: List an Application's Credentials

| Field | Value |
| ------- | ------- |
| **ID** | UC-54 |
| **Name** | List an Application's Credentials |
| **Actors** | System Admin, Scope Admin |
| **Description** | Read an application's credentials, newest first, via `GET /api/scopes/{scopeId}/applications/{id}/credentials`. Each carries `id`, `createdAt`, `expiresAt`, `revokedAt`, `lastUsedAt` and `live`; never the secret or its hash |
| **Preconditions** | As UC-53: the actor may manage the application, which is live in a live scope |
| **Postconditions** | None; the use case reads, and the read itself is not audited |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Scope Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: GET /api/scopes/{scopeId}/applications/{id}/credentials
    API->>DB: Find the live application in the live scope
    API->>API: Confirm the actor may manage it
    API->>DB: Read the application's credentials, newest first
    API-->>A: 200 OK — the credentials
```

1. A System Admin or a Scope Admin asks for an application's credentials (FR-AP-12).
2. The system resolves the application and checks the actor may manage it, exactly as UC-53 does, not-found before authorization.
3. The system answers `200 OK` with every credential, newest first, each with whether it is live now (not revoked, and not expired). The list is not paginated: at most two credentials are live, and spent ones are purged (Data Retention Schedule §5).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-54a | As AF-53a | `404 Not Found` — "Application not found." |
| AF-54b | As AF-53b | `403 Forbidden` — "You are not allowed to manage this application's credentials."; a `User` `403`, an anonymous caller `401` |
| AF-54c | The application has no credentials | `200 OK` with an empty list |
| AF-54d | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." The holder and a System Admin read as before |

---

### UC-55: Revoke an Application Credential

| Field | Value |
| ------- | ------- |
| **ID** | UC-55 |
| **Name** | Revoke an Application Credential |
| **Actors** | System Admin, Scope Admin |
| **Description** | Withdraw one credential via `DELETE /api/scopes/{scopeId}/applications/{id}/credentials/{credentialId}` |
| **Preconditions** | As UC-53: the actor may manage the application, which is live in a live scope; the credential belongs to the application and is not yet revoked |
| **Postconditions** | The credential's `RevokedAt` is set. UC-56 refuses its secret, and UC-57 refuses every token already issued from it. The revocation is audited with the credential as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Scope Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: DELETE /api/scopes/{scopeId}/applications/{id}/credentials/{credentialId}
    API->>DB: Find the live application in the live scope
    API->>API: Confirm the actor may manage it
    API->>DB: Find the credential on this application
    API->>DB: Set RevokedAt
    API-->>A: 200 OK — id, revokedAt
```

1. A System Admin or a Scope Admin asks to revoke a credential of an application (FR-AP-12).
2. The system resolves the application and checks the actor may manage it, as UC-53 does.
3. The system finds the credential on that application; one that belongs to another application is not found.
4. The system sets `RevokedAt` and answers `200 OK` with the credential's `id` and `revokedAt` (FR-AP-16, NFR-09).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-55a | As AF-53a | `404 Not Found` — "Application not found." |
| AF-55b | As AF-53b | `403 Forbidden` — "You are not allowed to manage this application's credentials."; a `User` `403`, an anonymous caller `401` |
| AF-55c | No credential with that id on this application | `404 Not Found` — "Application credential not found." |
| AF-55d | The credential is already revoked | `409 Conflict` — "This application credential is already revoked." |
| AF-55e | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is deleted. The holder and a System Admin delete as before |

> **Expired credentials.** A credential that has expired may still be revoked: it is stored until the
> retention purge, and revoking it only records the decision.
>
> **Revocation is immediate.** It does not wait for the tokens already issued from the credential
> to expire; they fail UC-57's live check at once (FR-AP-16).

---

### UC-56: Obtain an Application Token

| Field | Value |
| ------- | ------- |
| **ID** | UC-56 |
| **Name** | Obtain an Application Token |
| **Actors** | Application (anonymous; the secret authenticates) |
| **Description** | Exchange a live credential's secret for an application token via `POST /api/applications/token`, with the body `applicationId`, `scopeId` and `secret` |
| **Preconditions** | The credential is live (not revoked, not expired), belongs to the application, the application is live, and sits in the given live scope |
| **Postconditions** | A token has been issued; the credential's `LastUsedAt` is stamped; the issue is audited with no actor and the application as target. The token is not stored |

**Main Flow:**

```mermaid
sequenceDiagram
    participant App as Application
    participant API as Heimdall API
    participant DB as Database

    App->>API: POST /api/applications/token (applicationId, scopeId, secret)
    API->>API: Validate the fields
    API->>DB: Find a live credential by the hash of the trimmed secret
    API->>API: Confirm credential, application and scope match and are live
    API->>API: Sign a token under the application audience
    API->>DB: Stamp LastUsedAt, write the audit entry
    API-->>App: 200 OK — token, expiresAt
```

1. The application sends its `applicationId`, the `scopeId` and the `secret`.
2. The system validates their shape: each field is present and the secret is at most 100 characters.
3. The system trims the secret (a secret read from a file often carries a trailing newline), hashes it and looks the hash up among live credentials.
4. The system confirms the credential belongs to that application, the application to that scope, and that the application and scope are live.
5. The system issues a token signed like person tokens (ES256, the same keys) but under `HEIMDALL_APPLICATION_TOKEN_AUDIENCE`, valid for `HEIMDALL_APPLICATION_TOKEN_EXPIRATION_IN_SECONDS` (default 600), with the claims `tokenKind`, `id`, `scopeId`, `credentialId` and `name` and no role (FR-AP-13).
6. The system stamps the credential's `LastUsedAt`, audits the issue (no actor; the application as target), and answers `200 OK` with `id`, `token` and `expiresAt`.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-56a | A field is missing, the secret is over 100 characters, or the body cannot be read (not JSON, or an id that is not a GUID) | `400 Bad Request` — the field's message ("Application id is required.", "Scope id is required.", "Secret is required.", "Secret must be at most 100 characters.") or, for a body that cannot be read, "The request is malformed." (answered before the use case runs, NFR-10) |
| AF-56b | Anything else is wrong: an unknown, revoked or expired secret; another application's secret; the application or scope deleted; the wrong scope | `401 Unauthorized` — "The application credentials were not accepted.", always the same |
| AF-56c | The credential checks out, but the application's scope is billed to an account that is `Suspended` (FR-BI-22) | `402 Payment Required` — "This app isn't available right now." No token is issued. An unknown or wrong secret is AF-56b as before |

> **One refusal.** As for UC-11, every refusal of the exchange is the same `401` with the same
> message, whatever failed, so the endpoint reveals nothing about which applications, scopes or
> credentials exist (FR-AP-14). Only a malformed request is told apart, and it learns nothing about
> any credential.
>
> **Rate limit.** The endpoint shares the `AuthAnonymous` limit with person sign-in, per client
> address; TH-32's trusted-caller key applies to it as to them.

---

### UC-57: Check an Application Token

| Field | Value |
| ------- | ------- |
| **ID** | UC-57 |
| **Name** | Check an Application Token |
| **Actors** | Consumer service, holding the application's token |
| **Description** | Confirm, live, that an application token is valid and that the application, its scope and the credential it came from are all still live, via `GET /api/applications/self` with `Authorization: Bearer <token>` |
| **Preconditions** | A token obtained through UC-56, still within its lifetime |
| **Postconditions** | None; the use case reads, and the read itself is not audited |

**Main Flow:**

```mermaid
sequenceDiagram
    participant C as Consumer service
    participant API as Heimdall API
    participant DB as Database

    C->>API: GET /api/applications/self (Authorization: Bearer token)
    API->>API: Validate the token
    API->>DB: Is the credential live, the application and scope live and matching?
    API-->>C: 200 OK — applicationId, name, scopeId, credentialId, expiresAt
```

1. The system validates the token: signature against the published ES256 key named by the token's `kid`, ES256 only, the issuer (when one is configured), the application audience, the lifetime with zero clock skew, and `tokenKind = application`.
2. The system confirms the credential named in the token is live, and that the application and scope it names are live and match the token (FR-AP-15).
3. The system answers `200 OK` with `applicationId`, `name`, `scopeId`, `credentialId` and `expiresAt`.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-57a | No or malformed token; wrong signature, issuer, audience or kind; expired; the application, scope or credential no longer live; or the scope not the token's | `401 Unauthorized` — "The application token was not accepted.", always the same |
| AF-57b | The application's scope is billed to an account that is `Suspended` (FR-BI-22) | `401 Unauthorized` — "The application token was not accepted.", as AF-57a: the token is inactive. A token issued before the suspension is not revoked, but this check refuses it until the account is restored |

> **Revocation policy (FR-AP-16).** Revoking or expiring a credential, or deleting the application
> or its scope, takes effect at the next check for every token already issued. A token's `exp` is
> fixed at issue, so a consumer validating it offline alone would accept it for up to its whole
> lifetime after its credential expires or is revoked. Only this check reflects that at once, which
> is why consumers re-check here before every sensitive release.
>
> **Clock skew.** Tokens are validated with zero skew. Instances whose clocks differ can refuse a
> freshly issued token for the length of the drift; keep them synchronised (NTP).

---

### UC-58: Withdraw a Scope Owner Invitation

| Field | Value |
| ------- | ------- |
| **ID** | UC-58 |
| **Name** | Withdraw a Scope Owner Invitation |
| **Actors** | System Admin, Scope Admin (existing owner) |
| **Description** | List a scope's open owner invitations via `GET /api/scopes/{scopeId}/owner-invitations`, and withdraw one via `DELETE /api/scopes/{scopeId}/owner-invitations/{invitationId}` |
| **Preconditions** | Actor is authenticated; the scope exists and is not logically deleted; the actor is a System Admin or an owner of it |
| **Postconditions** | The invitation has ended as withdrawn and can no longer be accepted; the withdrawal is audited with the invitation as target |

**Main Flow:**

1. The actor lists the scope's open invitations: for each, its id, the invitee's id, name and address, the inviter's name (absent when the inviter was removed, restricted or anonymised), and when it was made and expires, newest first and paginated. Ended and expired invitations, and those of a logically deleted or processing-restricted invitee (NFR-24), are not listed.
2. The actor asks to withdraw one by its id.
3. The system confirms the scope and the actor's right to manage it, ends the invitation as withdrawn — only while it is still open — and answers `204 No Content`.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-58a | The scope is not found or is logically deleted | `404 Not Found` — "Scope not found." |
| AF-58b | The actor is neither a System Admin nor an owner of the scope | `403 Forbidden` — "You are not an owner of the target scope."; a `User` `403`, an anonymous caller `401` |
| AF-58c | No open invitation with that id belongs to the scope — unknown, another scope's, ended, expired, or answered a moment earlier | `404 Not Found` — "The invitation was not found or is no longer open." Nothing changes |
| AF-58d | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22); the list and the withdrawal alike | `402 Payment Required` — "This account is suspended." The holder and a System Admin list and withdraw as before |

---

### UC-59: List My Scope Invitations

| Field | Value |
| ------- | ------- |
| **ID** | UC-59 |
| **Name** | List My Scope Invitations |
| **Actors** | Scope Admin, System Admin (the invitee) |
| **Description** | List the caller's own open scope owner invitations via `GET /api/persons/me/scope-invitations` |
| **Preconditions** | Actor is authenticated as a `ScopeAdmin` or `SystemAdmin` |
| **Postconditions** | None; the use case reads |

**Main Flow:**

1. The actor asks for their invitations.
2. The system answers with their open invitations, soonest to expire first and paginated: each one's id, the scope's id and name, the inviter's name (absent when the inviter was removed, restricted or anonymised), and when it was made and expires. Invitations to a logically deleted scope are not listed.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-59a | The caller has no open invitation | `200 OK` with an empty page |
| AF-59b | The caller is a `User` | `403 Forbidden`; an anonymous caller `401` |

---

### UC-60: Accept a Scope Owner Invitation

| Field | Value |
| ------- | ------- |
| **ID** | UC-60 |
| **Name** | Accept a Scope Owner Invitation |
| **Actors** | Scope Admin, System Admin (the invitee), Email Service |
| **Description** | Accept an open invitation via `POST /api/scope-invitations/{invitationId}/accept`, becoming an owner of the scope |
| **Preconditions** | Actor is authenticated as the invitee |
| **Postconditions** | The invitation has ended as accepted and a `SCOPE_OWNER` row links the scope to the invitee — both or neither; the inviter has been notified, where they can be |

**Main Flow:**

```mermaid
sequenceDiagram
    actor I as Invitee
    participant API as Heimdall API
    participant DB as Database
    participant ES as Email Service

    I->>API: POST /api/scope-invitations/{invitationId}/accept
    API->>DB: Find the caller's own open invitation
    API->>DB: Scope live? Caller a live, unrestricted administrator?
    API->>DB: BEGIN — end it as accepted only while open; insert SCOPE_OWNER only if that took — COMMIT
    API->>ES: Notice to the inviter
    API-->>I: 200 OK — "The invitation was accepted."
```

1. The invitee asks to accept an invitation by its id.
2. The system finds the invitation among the caller's own open ones.
3. The system confirms the scope is still live and the caller still a non-deleted, non-restricted, non-anonymised `ScopeAdmin` or `SystemAdmin`.
4. In one transaction, the system ends the invitation as accepted — only while it is still open, with the conditions of step 3 checked again — and, only if that took, inserts the `SCOPE_OWNER` row. The acceptance is audited with the invitation as target.
5. The system notifies the inviter, if there still is one who may be mailed (not deleted, anonymised or processing-restricted; AF-51c, NFR-24), and answers `200 OK` "The invitation was accepted." with the invitation's and the scope's ids. The scope appears in the caller's scope list at once.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-60a | No open invitation with that id was made to the caller — unknown, somebody else's (the inviter's own included), ended, expired, or withdrawn or answered between steps 2 and 4 | `404 Not Found` — "The invitation was not found or is no longer open." Inviter, invitee and outsider get the same answer; nothing changes |
| AF-60b | The scope was deleted, or the caller is no longer an eligible administrator (step 3) — whether before step 3 or in the instant before the write of step 4 | The invitation ends as voided, audited with the invitation as target; `404 Not Found` with AF-60a's message |
| AF-60c | The caller is a `User` | `403 Forbidden`; an anonymous caller `401` |
| AF-60d | The scope is billed to an account that is `Suspended` (FR-BI-22); checked with step 3 | `402 Payment Required` — "This account is suspended." The invitation is left open and nothing is written |

---

### UC-61: Decline a Scope Owner Invitation

| Field | Value |
| ------- | ------- |
| **ID** | UC-61 |
| **Name** | Decline a Scope Owner Invitation |
| **Actors** | Scope Admin, System Admin (the invitee), Email Service |
| **Description** | Decline an open invitation via `POST /api/scope-invitations/{invitationId}/decline` |
| **Preconditions** | Actor is authenticated as the invitee |
| **Postconditions** | The invitation has ended as declined, audited with the invitation as target; the inviter has been notified, where they can be; an owner may invite the person again |

**Main Flow:**

1. The invitee asks to decline an invitation by its id.
2. The system finds the invitation among the caller's own open ones and ends it as declined, only while it is still open.
3. The system notifies the inviter, if there still is one who may be mailed (not deleted, anonymised or processing-restricted; AF-51c, NFR-24), and answers `200 OK` "The invitation was declined."

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-61a | As AF-60a | `404 Not Found` — "The invitation was not found or is no longer open." |
| AF-61b | The caller is a `User` | `403 Forbidden`; an anonymous caller `401` |

> **How an invitation ends.** Exactly once: accepted (UC-60), declined (UC-61), withdrawn (UC-58), voided
> (AF-60b, or when the invitee is anonymised), or by running out unanswered. One that ended is purged
> 90 days after it ended, and one that ran out unanswered 90 days after it expired (Data Retention
> Schedule). When the inviter is anonymised the invitation stays, with no inviter.

---

### UC-62: Set a Scope's Registration Mode

| Field | Value |
| ------- | ------- |
| **ID** | UC-62 |
| **Name** | Set a Scope's Registration Mode |
| **Actors** | System Admin, Scope Admin (existing owner) |
| **Description** | Choose how anonymous callers may register in a scope — `Closed`, `InviteOnly`, `OpenWithInvites` or `OpenWithoutInvites` (FR-RI-01) — via `PUT /api/scopes/{id}/registration-mode` `{ mode }`. It replaces the boolean `PUT /api/scopes/{id}/self-registration`, which stays for older clients and maps `true` to `OpenWithoutInvites` and `false` to `Closed` under this use case's rules (FR-SR-02) |
| **Preconditions** | Actor is authenticated as a System Admin or an existing owner of the scope; the scope exists and is not logically deleted; to close it, its Google sign-in is off (FR-RI-03) |
| **Postconditions** | The scope's `RegistrationMode` and `UpdatedAt` are updated, nothing else; the change is audited by its action, with the scope as target (NFR-09). Open invitations are not revoked: they work while the mode accepts invitations (FR-RI-05) |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Existing Owner
    participant API as Heimdall API
    participant DB as Database

    A->>API: PUT /api/scopes/{id}/registration-mode { mode }
    API->>API: Validate the mode
    API->>DB: Find the live scope, confirm the actor may manage it
    API->>DB: Set RegistrationMode — only while the scope is live and, for Closed, Google sign-in is off
    DB-->>API: Updated
    API->>DB: Write the audit entry (target: the scope)
    API-->>A: 200 OK { scope }
```

1. The actor sends the mode, by name, for a scope (a number that names a mode is accepted too, FR-RI-01).
2. The system validates it: one of the four modes (FR-RI-01).
3. The system confirms the scope exists and is not logically deleted.
4. The system checks authorization: a System Admin, or an existing owner of the scope.
5. The system writes the mode and `UpdatedAt` alone, by one conditional write that requires the scope still not to be logically deleted and, when the mode is `Closed`, Google sign-in to be off (FR-RI-03, FR-RI-04). Invitations already sent are left as they are (FR-RI-05).
6. The system records the change in the audit trail, with the scope as target, and answers `200 OK` — "Registration mode updated successfully." with the scope, whose `registrationMode` is the new mode and whose `selfRegistrationEnabled` is `true` for the two open modes (FR-RI-02).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-62a | The mode is missing, or is a number that names none of the four | `400 Bad Request` — "Registration mode is required."; a name that is none of the four, or a body that does not parse, "The request is malformed." (NFR-10). Checked before the scope is read. Nothing changes |
| AF-62b | The scope is not found or is logically deleted, including one deleted between steps 3 and 5 | `404 Not Found` — "Scope not found." |
| AF-62c | The actor is neither a System Admin nor an owner of the scope | `403 Forbidden` — "You are not an owner of the target scope."; a `User` `403`, an anonymous caller `401` |
| AF-62d | The mode is `Closed` and the scope's Google sign-in is on, including one turned on between steps 3 and 5 (FR-RI-03) | `409 Conflict` — "Turn off Google sign-in before closing registration." The mode is unchanged; Google sign-in is not switched off |
| AF-62e | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |

> **On open invitations.** Switching to a mode that does not accept invitations suspends a scope's open
> invitations rather than revoking them: UC-67 answers them as invalid and UC-68 refuses them while the
> mode stays so, and they work again if an accepting mode comes back before they expire. An owner who
> wants them gone for good revokes them (UC-66).

---

### UC-63: Set Heimdall's Registration Mode

| Field | Value |
| ------- | ------- |
| **ID** | UC-63 |
| **Name** | Set Heimdall's Registration Mode |
| **Actors** | System Admin |
| **Description** | Read whether System Admins may be registered by invitation, via `GET /api/system/registration-mode`, and set it, via `PUT /api/system/registration-mode` `{ mode }`: `Closed` or `InviteOnly` (FR-RI-06) |
| **Preconditions** | Actor is authenticated as a System Admin |
| **Postconditions** | For a `PUT`, the single `SYSTEM_SETTINGS` row holds the new mode and `UpdatedAt`; the change is audited by its action (NFR-09). Open Heimdall invitations are not revoked (FR-RI-05) |

**Main Flow:**

```mermaid
sequenceDiagram
    actor SA as System Admin
    participant API as Heimdall API
    participant DB as Database

    SA->>API: GET /api/system/registration-mode
    API->>DB: Read SYSTEM_SETTINGS
    API-->>SA: 200 OK { mode, updatedAt }
    SA->>API: PUT /api/system/registration-mode { mode }
    API->>API: Validate: Closed or InviteOnly
    API->>DB: Set RegistrationMode, UpdatedAt
    API->>DB: Write the audit entry
    API-->>SA: 200 OK { mode, updatedAt }
```

1. The System Admin reads Heimdall's registration mode; the system answers `200 OK` with the mode and when it was last set. A fresh installation answers `InviteOnly`, which the migration sets.
2. The System Admin sends a new mode, by name.
3. The system validates it: `Closed` or `InviteOnly`, and nothing else (FR-RI-06).
4. The system writes the mode and `UpdatedAt`, records the change in the audit trail, and answers `200 OK` — "Heimdall's registration mode updated successfully." with the mode and `UpdatedAt`.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-63a | The mode is missing, or is a number that names no mode | `400 Bad Request` — "Registration mode is required."; a name that is no mode, or a body that does not parse, "The request is malformed." Nothing changes |
| AF-63b | The mode is `OpenWithInvites` or `OpenWithoutInvites` | `400 Bad Request` — "Heimdall's registration can only be Closed or InviteOnly." Nothing changes |
| AF-63c | The caller is not a System Admin | `403 Forbidden`; an anonymous caller `401` |

> **Why no open mode.** An open Heimdall registration would let anyone become a System Admin, so the
> value is refused by the validator and by a check constraint in the database alike: it cannot be
> represented, not merely not offered. Turning invite mode "off" means `Closed`.

---

### UC-64: Send Registration Invitations

| Field | Value |
| ------- | ------- |
| **ID** | UC-64 |
| **Name** | Send Registration Invitations |
| **Actors** | System Admin, Scope Admin (existing owner) or the scope's own application once allowed (UC-83) for a scope; System Admin for Heimdall; Email Service |
| **Description** | Invite up to 50 addresses at once to register — in a scope, as `User`s, via `POST /api/scopes/{id}/registration-invitations`, or in Heimdall, as `SystemAdmin`s or customers, via `POST /api/system/registration-invitations` — with `{ emails, lifetimeInSeconds? }`, and for Heimdall a required `kind` (`systemAdmin` or `customer`) and, for a customer, an optional free plan `{ complimentaryPlan, complimentaryUntil? }` (FR-RI-25). A scope's invitations are of kind `ScopeUser`. Each invited address is emailed its own single-use code; a `Sent` customer invitation marks the address's waiting-list entry invited (`InvitedAt`) |
| **Preconditions** | Actor is authenticated and may manage the target (for a scope, a System Admin or an owner; for Heimdall, a System Admin); a scope target exists and is not logically deleted; the target's mode accepts invitations (FR-RI-02) |
| **Postconditions** | Each `Sent` address has one open invitation, bound to it and the target, whose code was emailed and is stored only as its digest; an earlier unused, unrevoked invitation of that address to the target is revoked; each new invitation is audited with the invitation as target. Nothing changes for any other address |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Existing Owner
    participant API as Heimdall API
    participant DB as Database
    participant ES as Email Service

    A->>API: POST /api/scopes/{id}/registration-invitations { emails, lifetimeInSeconds? }
    API->>API: Validate: 1 to 50 addresses after collapsing duplicates, lifetime bounds
    API->>DB: Find the live scope, confirm the actor may manage it
    API->>DB: Confirm the scope's mode accepts invitations
    loop each address
        API->>DB: Held in the scope? Sent an invitation within the cooldown?
        API->>API: Generate a code
        API->>DB: Revoke the address's unused invitation, insert the new one (code digest only)
        API->>ES: Send the code and its link
        API->>DB: Write the audit entry (target: the invitation)
    end
    API-->>A: 200 OK — a result per address
```

1. The actor sends a list of addresses and, optionally, how long the codes stay valid, in seconds, and how they
   are delivered: by email (the default), or to the calling application (`caller`, FR-RI-27).
2. The system trims the addresses and collapses duplicates, compared case-insensitively. It refuses the request if none remain or more than 50 do, or if the lifetime is outside 3600 to 2592000 seconds; without one, it uses 604800 (seven days) (FR-RI-12).
3. For a scope, the system confirms it exists and is not logically deleted, and that the actor is a System Admin or an owner of it. For Heimdall, only a System Admin reaches this step.
4. The system confirms the target's mode accepts invitations: a scope's mode is `InviteOnly` or `OpenWithInvites`; Heimdall's is `InviteOnly`.
5. For each address, in the order given, the system decides its result (FR-RI-13):
   - `Invalid` when it fails the person-email rules;
   - `AlreadyRegistered` when it is already held — in a scope, by a live person or a Google User of the scope; for Heimdall, by any `ScopeAdmin` or `SystemAdmin` that is not logically deleted;
   - `CoolingDown` when the target sent it an invitation within `HEIMDALL_ADMIN_EMAIL_COOLDOWN_IN_SECONDS` (five minutes by default);
   - otherwise `Sent`.
6. For each `Sent` address, the system generates a code (FR-RI-09) and, in one write, revokes the address's earlier unused, unrevoked invitation to the target, if any, and stores the new one with the code's digest, the sender and `ExpiresAt` = now + the lifetime (FR-RI-08). It emails the code, and a link with the code in it when a link base is configured (FR-RI-14), and records the invitation in the audit trail with the invitation as target (FR-RI-15).
7. The system answers `200 OK` — "Invitations processed." with each address's result, and for a `Sent` one the new invitation's identifier and expiry. The code is never in the answer, except with `caller` delivery (FR-RI-28): then no email is sent at step 6, the cooldown of step 5 does not apply, and each `Sent` result carries its code, this once. A code given to the caller does not count toward a later email's cooldown either, and its audit entry is `RegistrationInvitationSentToCaller` instead of `RegistrationInvitationSent`. The code exists nowhere else: if the answer is lost on its way to the caller, or the request fails part-way after earlier addresses were processed, those addresses' earlier codes are already revoked and their new ones unrecoverable; sending to them again revokes those and issues fresh codes.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-64a | No address is given | `400 Bad Request` — "At least one email address is required." Nothing is sent |
| AF-64b | More than 50 distinct addresses are given | `400 Bad Request` — "At most 50 email addresses can be invited at once." Nothing is sent |
| AF-64c | The lifetime is below 3600 or above 2592000 seconds | `400 Bad Request` — "An invitation must be valid for between 1 hour and 30 days." It is not clamped. Nothing is sent |
| AF-64d | The scope is not found or is logically deleted | `404 Not Found` — "Scope not found." |
| AF-64e | The actor is neither a System Admin nor an owner of the scope; for Heimdall, not a System Admin | `403 Forbidden` — "You are not an owner of the target scope." for a Scope Admin aiming at a scope they do not own; a `User`, or a Scope Admin on the Heimdall path, `403` by the role gate; an anonymous caller `401` |
| AF-64f | The target's mode does not accept invitations — a scope that is `Closed` or `OpenWithoutInvites`, or Heimdall `Closed` | `409 Conflict` — "Registration here doesn't accept invitations." Nothing is sent |
| AF-64g | An address fails the person-email rules | That address's result is `Invalid`; the others are processed |
| AF-64h | An address is already held in the target | That address's result is `AlreadyRegistered`; nothing is sent to it. The caller may see the target's identities anyway |
| AF-64i | The target sent the address an invitation within the cooldown — any invitation created in the window counts, one revoked or ended since included | That address's result is `CoolingDown`; it gets no new email, and its earlier code keeps working unless it was revoked or has ended; a revoked address can be invited again after the cooldown |
| AF-64j | The email cannot be delivered | Logged and swallowed, as for every email this API sends; the result is still `Sent`, and the owner can send again once the cooldown passes |
| AF-64k | More than thirty requests a minute by the actor, or from their address, to the account-creation endpoints, these two routes included (System Admin included) | `429 Too Many Requests` — "Too many requests." with `Retry-After`. Nothing is sent |
| AF-64l | Heimdall is the target and no `kind` is given, or one other than `systemAdmin` or `customer` (FR-RI-25) | `400 Bad Request` — "Choose the invitation's kind: systemAdmin or customer." Nothing is sent |
| AF-64m | A scope is the target and a `kind` is given | `400 Bad Request` — "A scope's invitations have no kind to choose." Nothing is sent |
| AF-64n | A free plan is given with a kind other than `customer`, or a free-plan end without a plan | `400 Bad Request` — "Only a customer invitation can carry a free plan." Nothing is sent |
| AF-64o | The free plan is not one of `starter`, `growth` or `scale` | `400 Bad Request` — "Unknown plan." Nothing is sent |
| AF-64p | The free plan's end is not in the future | `400 Bad Request` — "The free plan must end in the future." Nothing is sent |
| AF-64q | The scope is billed to an account that is `Suspended` and the actor is an owner, the account's holder included (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is written. A System Admin is not refused |
| AF-64r | An application's token is no longer honoured: invalid or expired, its credential revoked or expired, its application or scope deleted or disagreeing with it, or its scope's account `Suspended` | `401 Unauthorized` — "The application token was not accepted." Nothing is sent. A deleted scope answers this, not AF-64d: the application learns nothing it did not know |
| AF-64s | An application's token is honoured, but the route names another scope, or the permission is off (UC-83) | `403 Forbidden` — "This application may not manage this scope's registration invitations." Nothing is sent |
| AF-64t | A person asks for `caller` delivery | `400 Bad Request` — "Only an application may receive invitation codes." Nothing is sent |
| AF-64u | `delivery` is neither `email` nor `caller` | `400 Bad Request` — "Delivery must be email or caller." Nothing is sent |

**Application path (FR-AP-18, FR-RI-26).** An application of the scope sends with its own token (UC-56) on
the scope route, once an owner has allowed it (UC-83); Heimdall's route never accepts one. Steps 1, 2 and 4
to 7 are as above. Step 3 becomes the token's live check, UC-57's: the credential live, the application
and its scope not deleted and agreeing with the token, and the scope's account not `Suspended`; then the
route's scope must be the application's and the permission on. Each invitation records the application as
its sender (`InvitedByApplicationId`, never a person), the email names the application as the inviter, and
the audit entries name it as the actor. A later send to the same address, past the cooldown, supersedes the
application's invitation whoever sends it, and the application's supersedes a person's, as two owners'
do (AF-64i). AF-64d, AF-64e and AF-64q do not apply to an application: AF-64r and AF-64s replace them.

> **On the mail an address can be sent.** The 50-address cap bounds one request, and the per-address
> cooldown bounds how often one target can mail one address, so an owner's session cannot be used to
> flood an inbox. The cooldown reuses the administrator-mail setting rather than adding a new one. The
> account-creation rate limit (AF-64k) bounds how many requests one actor sends: it counts requests, not
> addresses, so its worst case is about 1,500 mails a minute per actor (Threat Model TH-51). An application is
> counted on its own (`application:{id}`), never by its address, so two applications, or an application and
> the scope's owners, never spend each other's budget (TH-69).

---

### UC-65: List Registration Invitations

| Field | Value |
| ------- | ------- |
| **ID** | UC-65 |
| **Name** | List Registration Invitations |
| **Actors** | System Admin, Scope Admin (existing owner) or the scope's own application once allowed (UC-83) for a scope; System Admin for Heimdall |
| **Description** | List a target's registration invitations — `GET /api/scopes/{id}/registration-invitations` or `GET /api/system/registration-invitations` — paginated, newest first, optionally filtered by status |
| **Preconditions** | Actor is authenticated and may manage the target, as in UC-64; a scope target exists and is not logically deleted |
| **Postconditions** | None; the use case reads |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Existing Owner
    participant API as Heimdall API
    participant DB as Database

    A->>API: GET /api/scopes/{id}/registration-invitations?pageNumber&pageSize&status
    API->>DB: Find the live scope, confirm the actor may manage it
    API->>DB: Read the target's REGISTRATION_INVITATION rows, newest first
    API-->>A: 200 OK — a page of invitations
```

1. The actor requests a target's invitations, paging the result and optionally naming one status: `Pending`, `Used`, `Exhausted`, `Expired` or `Revoked`.
2. For a scope, the system confirms it exists, is not logically deleted, and that the actor may manage it.
3. The system answers with the target's invitations of that status, or of every status, newest first (FR-RI-16). Each has its identifier, address, status, when it was created and expires, when it was used or revoked, and the identifier and name of whoever sent it, withheld while that person's processing is restricted (NFR-24) and absent once they are removed or anonymised. An invitation an application sent carries instead the application's identifier and name (`invitedByApplicationId`, `invitedByApplicationName`, FR-RI-26), while the application exists, deleted or not. Each also says how it was delivered: `Email` or `Caller` (FR-RI-27).
4. Each status is the first that applies of: `Used` (the code was spent); `Exhausted` (5 wrong-address attempts); `Expired` (`ExpiresAt` no later than `RevokedAt`, or than now when it is not revoked); `Revoked`; `Pending`. So an invitation that ran out before a newer one replaced it lists as `Expired`, not `Revoked`.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-65a | The scope is not found or is logically deleted | `404 Not Found` — "Scope not found." |
| AF-65b | The actor may not manage the target | As AF-64e |
| AF-65c | The page or the status is invalid | `400 Bad Request` — the pagination message, or for a status that is not one of the five, "The request is malformed." |
| AF-65d | No invitation matches | `200 OK` with an empty page |
| AF-65e | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." The holder and a System Admin read as before |
| AF-65f | An application lists with its own token (FR-AP-18) | Step 2 is UC-64's application check, refused as AF-64r and AF-64s; the list holds only the invitations the application sent, with the same filters, order and paging |

> **On the code.** The list never shows a code or its digest, and nothing else does: the code exists
> only in the email (FR-RI-09). An owner who has lost one sends a new invitation, which revokes the
> old code.

---

### UC-66: Revoke a Registration Invitation

| Field | Value |
| ------- | ------- |
| **ID** | UC-66 |
| **Name** | Revoke a Registration Invitation |
| **Actors** | System Admin, Scope Admin (existing owner) or the scope's own application once allowed (UC-83) for a scope; System Admin for Heimdall |
| **Description** | Make an open invitation's code stop working, via `DELETE /api/scopes/{id}/registration-invitations/{invitationId}` or `DELETE /api/system/registration-invitations/{invitationId}` |
| **Preconditions** | Actor is authenticated and may manage the target, as in UC-64; the invitation belongs to the target and is open |
| **Postconditions** | The invitation is revoked (`RevokedAt` set) and its code answers as invalid everywhere; the revocation is audited with the invitation as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Existing Owner
    participant API as Heimdall API
    participant DB as Database

    A->>API: DELETE /api/scopes/{id}/registration-invitations/{invitationId}
    API->>DB: Find the live scope, confirm the actor may manage it
    API->>DB: Find the invitation within that target
    API->>DB: Set RevokedAt — only while it is open
    API->>DB: Write the audit entry (target: the invitation)
    API-->>A: 200 OK — "Invitation revoked."
```

1. The actor asks to revoke an invitation, by the identifier UC-64 or UC-65 returned.
2. For a scope, the system confirms it exists, is not logically deleted, and that the actor may manage it.
3. The system finds the invitation among the target's.
4. The system sets `RevokedAt` by one conditional write that takes only while the invitation is open (FR-RI-17), records the revocation in the audit trail with the invitation as target, and answers `200 OK` — "Invitation revoked." with its identifier.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-66a | The scope is not found or is logically deleted | `404 Not Found` — "Scope not found." |
| AF-66b | The actor may not manage the target | As AF-64e |
| AF-66c | No invitation with that identifier belongs to the target — unknown, or another scope's or Heimdall's | `404 Not Found` — "Invitation not found." Exactly as a missing one. Nothing changes |
| AF-66d | The invitation's code was already spent, including a moment earlier | `409 Conflict` — "This invitation was already used." |
| AF-66e | The invitation was already revoked, before it expired | `409 Conflict` — "This invitation was already revoked." |
| AF-66f | The invitation has expired or was exhausted (FR-RI-11), including one revoked after it expired: the reason follows UC-65's status order (FR-RI-17) | `409 Conflict` — "This invitation has already expired." |
| AF-66g | The scope is billed to an account that is `Suspended` and the actor is an owner other than the account's holder (FR-BI-22) | `402 Payment Required` — "This account is suspended." Nothing is deleted. The holder and a System Admin delete as before |
| AF-66h | An application revokes with its own token (FR-AP-18) | Step 2 is UC-64's application check, refused as AF-64r and AF-64s; an invitation the application did not send answers as AF-66c, `404 Not Found`. The revocation is audited with the application as the actor |

---

### UC-67: Check an Invitation Code

| Field | Value |
| ------- | ------- |
| **ID** | UC-67 |
| **Name** | Check an Invitation Code |
| **Actors** | Anonymous |
| **Description** | Ask whether an invitation code would be accepted for a target, via `POST /api/auth/invitations/check` `{ code, scopeId? }` (no `scopeId` names Heimdall), so a sign-up page can say so as soon as the code is typed or prefilled from the emailed link |
| **Preconditions** | None |
| **Postconditions** | None: nothing is written, and no wrong-address attempt is charged |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant DB as Database

    U->>API: POST /api/auth/invitations/check { code, scopeId? }
    API->>API: Normalise the code and digest it
    API->>DB: Find the invitation by digest
    API->>DB: Open? For this target? Target live and accepting invitations?
    API-->>U: 200 OK { valid: true, expiresAt } or { valid: false }
```

1. The caller sends a code and, for a scope, the scope's identifier.
2. The system normalises the code (case, hyphens, whitespace and Crockford's aliases, FR-RI-09) and finds the invitation by its digest.
3. The system answers `200 OK` with `valid: true` and the invitation's `expiresAt` when the invitation is open, is for the named target, and that target is live and its mode accepts invitations now (FR-RI-18).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-67a | The code is missing, malformed or unknown; the invitation is used, revoked, expired or exhausted; it is for another scope or for Heimdall (or a Heimdall code checked against a scope); or the target is deleted or its mode does not accept invitations now | `200 OK` with `valid: false` and nothing else. One answer for every cause |
| AF-67b | The body does not parse | `400 Bad Request` — "The request is malformed." |
| AF-67c | More requests from the caller's address than the anonymous authentication endpoints' rate limit allows | `429 Too Many Requests` — "Too many requests." with `Retry-After` |
| AF-67d | The code's kind is not the one checked: `kind` is optional and defaults to `systemAdmin` for a Heimdall check; a scope's code is always `scopeUser` (FR-RI-25) | `200 OK` — `{ "valid": false }`, as AF-67a |

> **On disclosure.** The answer never carries the address the invitation was sent to, its sender, or
> anything else about it: only whether the code would work, and until when. It is a `POST` so the code
> stays out of access logs. Guessing codes is bounded by the code's 80 bits and the rate limit.

> **Looking up the registration mode.** A sign-up page that has no code yet asks
> `GET /api/auth/registration-mode?scopeId=` whether to show a code field at all (FR-RI-19). It is
> anonymous and rate-limited like this use case, and answers `200 OK` with `{ mode }`: the scope's
> mode, `Closed` for a scope that is missing or logically deleted alike, and Heimdall's mode when no
> `scopeId` is given.

---

### UC-68: Register by Invitation

| Field | Value |
| ------- | ------- |
| **ID** | UC-68 |
| **Name** | Register by Invitation |
| **Actors** | Anonymous |
| **Description** | Create a password `User` in a scope at once, with an invitation code that an owner or a System Admin sent to the registrant's address (UC-64), via `POST /api/auth/register` `{ name, email, password, scopeId, invitationCode }`. A registration without a code is UC-47 |
| **Preconditions** | The scope exists, is not logically deleted, and its mode accepts invitations (`InviteOnly` or `OpenWithInvites`); the caller holds an open invitation code for this scope, sent to the address they register |
| **Postconditions** | A `User` of the scope exists with its address verified and its legal basis recorded, and the code is spent — both or neither. No pending registration or confirmation link is involved |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant DB as Database

    U->>API: POST /api/auth/register { name, email, password, scopeId, invitationCode }
    API->>API: Validate the request
    API->>DB: Confirm the scope is live and its mode accepts invitations
    API->>DB: Find the open code for this scope
    API->>DB: Another address? Charge a wrong-address attempt first (FR-RI-11)
    API->>API: Hash the password
    API->>DB: BEGIN — insert the User, verified, unless the address is held, and spend the code only while open — COMMIT
    API-->>U: 201 Created { personId } — "Your account is ready. You can sign in now."
```

1. The caller sends a name, an email address, a password, the scope's `PublicId` and the invitation code, typed or taken from the emailed link.
2. The system validates the request with the rules UC-06 path a applies, as UC-47 does (AF-47c).
3. The system confirms the scope exists, is live and is not `Closed` (AF-47a), and that its mode accepts invitations: `InviteOnly` or `OpenWithInvites` (FR-RI-20).
4. The system normalises the code and finds an open invitation by its digest, for this scope (FR-RI-09, FR-RI-10).
5. The system compares the invitation's address with the one given, case-insensitively. When they differ, it first charges the invitation a wrong-address attempt, then refuses (FR-RI-11, AF-68b).
6. The system hashes the password, then, in one transaction, creates the `User` — `EmailVerified = true`, since the invitation email proved the address, with its `SCOPE_USER` row and its legal basis recorded (NFR-23) — unless the address is now held in the scope by a live person or a Google User (AF-68c), and spends the code by a conditional write that takes only while it is open, recording the new person's public identifier on the invitation (FR-RI-10, FR-RI-21). If either fails, nothing is kept.
7. The system answers `201 Created` — "Your account is ready. You can sign in now." with the new person's public identifier, and audits the registration with the new person as target: the request is anonymous, so the entry has no actor (NFR-09). The person can sign in (UC-11) at once.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-68a | The scope is missing, logically deleted or `Closed` | As AF-47a: `403 Forbidden` — "This instance is not accepting new accounts." The code is not looked at |
| AF-68b | The code is not valid: malformed, unknown, used, revoked, expired or exhausted; for another scope or for Heimdall; for another address (which is charged first, FR-RI-11); spent by a concurrent registration in the moment before step 6's write; or given to an `OpenWithoutInvites` scope, which takes no invitations | `400 Bad Request` — "This invitation code is not valid." One message for every cause. Nothing is created |
| AF-68c | The address is already held in the scope by a live person or a Google User | `409 Conflict` — "This address already has an account. Sign in instead." The code is not spent and no attempt is charged: the caller has shown they hold the code mailed to that address, so this tells a stranger nothing |
| AF-68d | The request is malformed | As AF-47c: `400 Bad Request` with the field's message. Nothing is created |
| AF-68e | The scope is `InviteOnly` and no code is given | As AF-47n: `403 Forbidden` — "This scope accepts registrations by invitation only." |
| AF-68f | More requests from the caller's address than the anonymous authentication endpoints' rate limit allows | `429 Too Many Requests` — "Too many requests." with `Retry-After` |
| AF-68g | The scope is billed to an account that is not in force (a `PastDue` one included) or at its user limit (FR-BI-05); the caller is anonymous, so the answer never says why, and "Your account's payment is overdue." is for an owner (UC-06) | `403 Forbidden` — "This app isn't accepting new accounts right now." Nothing is created and the code is not spent |

> **Why not UC-47's queue.** UC-47 answers every request alike and decides afterwards, because its
> caller has proven nothing about the address. A registrant here presents a code that was mailed to
> that address alone, so the request is decided before it is answered, the account is created verified,
> and no confirmation link is sent. The wrong-address budget (FR-RI-11) keeps a leaked code from being
> turned into a way to discover, or register, the address it was meant for.

> **Two registrations, one code.** Of simultaneous registrations with the same code, exactly one creates
> a `User`; the conditional write of step 6 refuses the others, which are answered as AF-68b, and their
> transaction leaves nothing behind (NFR-27).

---

### UC-69: Register as a System Admin by Invitation

| Field | Value |
| ------- | ------- |
| **ID** | UC-69 |
| **Name** | Register as a System Admin by Invitation |
| **Actors** | Anonymous |
| **Description** | Create a `SystemAdmin` with a Heimdall invitation code a System Admin sent to the registrant's address (UC-64), via `POST /api/auth/admin-registration` `{ name, email, password, invitationCode }` |
| **Preconditions** | Heimdall's registration mode is `InviteOnly` (UC-63); the caller holds an open Heimdall invitation code sent to the address they register |
| **Postconditions** | A `SystemAdmin` exists with its address verified, no scope, and its legal basis recorded, and the code is spent — both or neither |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant DB as Database

    U->>API: POST /api/auth/admin-registration { name, email, password, invitationCode }
    API->>API: Validate the request
    API->>DB: Read Heimdall's registration mode
    API->>DB: Find the open Heimdall code, charge it first if for another address
    API->>API: Hash the password
    API->>DB: BEGIN — insert the SystemAdmin, verified, unless an administrator holds the address, and spend the code only while open — COMMIT
    API-->>U: 201 Created { personId } — "Your account is ready. You can sign in now."
```

1. The caller sends a name, an email address, a password and the invitation code.
2. The system validates the request with the rules UC-06 path b applies.
3. The system reads Heimdall's registration mode, and refuses while it is `Closed` (AF-69a).
4. The system finds an open Heimdall invitation by the code's digest (FR-RI-09, FR-RI-10); a scope's code does not qualify.
5. The system compares the invitation's address with the one given, case-insensitively, charging a wrong-address attempt first when they differ (FR-RI-11).
6. The system hashes the password, then, in one transaction, creates the person with `RoleId = SystemAdmin`, `EmailVerified = true`, no scope membership and its legal basis recorded (NFR-23) — unless the address is now held by any `ScopeAdmin` or `SystemAdmin` (FR-PE-09, AF-69c) — and spends the code by a conditional write that takes only while it is open (FR-RI-10, FR-RI-22). If either fails, nothing is kept.
7. The system answers `201 Created` — "Your account is ready. You can sign in now." with the new person's public identifier, and audits the registration with the new administrator as target, without an actor (NFR-09).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-69a | Heimdall's registration mode is `Closed` | `403 Forbidden` — "Sign-up is closed." The code is not looked at |
| AF-69b | The code is missing or not valid: malformed, unknown, used, revoked, expired or exhausted; a scope's code; for another address (which is charged first, FR-RI-11); or spent by a concurrent registration | `400 Bad Request` — "This invitation code is not valid." One message for every cause. Nothing is created |
| AF-69c | The address is already held by a `ScopeAdmin` or `SystemAdmin` (as AF-06a) | `409 Conflict` — "This address already has an account. Sign in instead." The code is not spent |
| AF-69d | The request is malformed | `400 Bad Request` with the field's message, as UC-06 path b (AF-06d) |
| AF-69e | More requests from the caller's address than the anonymous authentication endpoints' rate limit allows | `429 Too Many Requests` — "Too many requests." with `Retry-After` |

> **On the stakes.** A Heimdall code makes its holder a System Admin. That is why Heimdall has no open
> mode (UC-63), why the code is bound to one address with five wrong-address attempts (FR-RI-11), and
> why the endpoint is rate-limited with the other anonymous authentication endpoints.

---

### UC-70: Join the Waiting List

| Field | Value |
| ------- | ------- |
| **ID** | UC-70 |
| **Name** | Join the Waiting List |
| **Actors** | Anonymous |
| **Description** | Leave an email address on Heimdall's waiting list, via `POST /api/waiting-list` `{ email }`, so the owner can later invite its holder to become a customer. The address joins only once its holder follows the emailed confirmation link (UC-71) |
| **Preconditions** | None |
| **Postconditions** | For an address not yet listed, an unconfirmed entry exists and a confirmation email is sent; for one already listed, at most a new link is sent: to confirm and leave while unconfirmed, only to leave once confirmed (FR-WL-03). The answer is the same in every case (FR-WL-02) |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant Q as Waiting-list queue
    participant DB as Database
    participant ES as Email Service

    U->>API: POST /api/waiting-list { email }
    API->>API: Validate the address
    API->>Q: Enqueue the request
    API->>DB: Write the audit entry (no target)
    API-->>U: 202 Accepted — one message for every case
    Q->>DB: Insert an unconfirmed entry with a token digest — or, for a listed address last mailed an hour ago or more, replace its digest
    Q->>ES: Send the confirmation email (confirm and leave links), or to a confirmed address the leave link
```

1. The caller sends an email address.
2. The system validates it with the person-email rules (FR-PE-09's format and length).
3. The system queues the request and answers `202 Accepted` — "Thanks. If the address is new, a confirmation email is on its way." before doing anything else, so the answer and its timing say nothing about the address (FR-WL-02).
4. The request is audited without a target, as UC-47's is: which entry it touches is decided only after the response.
5. After the response, the system inserts an unconfirmed entry for the address (trimmed, compared without regard to case) with the digest of a fresh token and the privacy notice version in force, and emails a link to confirm (UC-71) and a link to leave (UC-71).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-70a | The address is missing, malformed or too long | `400 Bad Request` — "Enter a valid email address." Nothing is queued |
| AF-70b | The address is listed and unconfirmed, and its last email was sent an hour ago or more | The same `202`. The entry's token is replaced by a fresh one, so the earlier links stop working, and a new confirmation email is sent (FR-WL-03) |
| AF-70c | The address is listed and unconfirmed, and its last email was sent less than an hour ago | The same `202`. Nothing is written or sent |
| AF-70d | The address is listed and confirmed, and its last email was sent an hour ago or more | The same `202`. The entry's token is replaced, so the earlier links stop working, and an email says the address is on the list and confirmed and carries only a link to leave (FR-WL-03). `ConfirmedAt` is unchanged |
| AF-70e | More requests from the caller's address than the anonymous authentication endpoints' rate limit allows | `429 Too Many Requests` — "Too many requests." with `Retry-After` |
| AF-70f | `HEIMDALL_WAITING_LIST_URL` is not configured, so no confirmation link could be sent | `503 Service Unavailable` — "The waiting list isn't open." Nothing is queued or stored |
| AF-70g | The address is listed and confirmed, and its last email was sent less than an hour ago | The same `202`. Nothing is written or sent |

> **On disclosure and abuse.** Someone can type a stranger's address. Double opt-in is the answer: the
> stranger gets one email they can ignore, at most one an hour, and an unconfirmed entry is purged seven
> days after its last email (FR-WL-08). Nobody is invited from an address that was never confirmed.

---

### UC-71: Confirm a Waiting-List Address / Leave the List

| Field | Value |
| ------- | ------- |
| **ID** | UC-71 |
| **Name** | Confirm a Waiting-List Address / Leave the List |
| **Actors** | Anonymous (the holder of the emailed link) |
| **Description** | Confirm a waiting-list entry, via `POST /api/waiting-list/confirm` `{ token }`, or remove it, via `POST /api/waiting-list/leave` `{ token }`, with the token from UC-70's email |
| **Preconditions** | The token is the entry's current one |
| **Postconditions** | Confirm: the entry's `ConfirmedAt` is set, if it was not. Leave: the entry no longer exists. Each is audited with the entry as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Link holder
    participant API as Heimdall API
    participant DB as Database

    U->>API: POST /api/waiting-list/confirm { token }
    API->>DB: Find the entry by the token's digest; set ConfirmedAt if unset
    API->>DB: Write the audit entry (target: the entry)
    API-->>U: 200 OK — "Your place on the waiting list is confirmed."
```

1. The holder follows the confirmation link; the page sends its token.
2. The system digests the token, finds the entry, and sets `ConfirmedAt` unless it is already set (FR-WL-04).
3. The system audits the confirmation and answers `200 OK` — "Your place on the waiting list is confirmed." The answer carries no data: the caller holds only the token, and the entry's identifier, which the audit entry records, is not theirs to know.

**Leaving.** The holder follows the leave link and presses the page's button; the page sends
`POST /api/waiting-list/leave` with the token. The system deletes the entry with that digest, audits it,
and answers `200 OK` — "You've left the waiting list." (FR-WL-05). The same token works for leaving
whether or not the entry was confirmed, until the entry is gone.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-71a | The token is missing, malformed or matches no entry — never issued, replaced by a later email (AF-70b, AF-70d), or its entry left or purged | `400 Bad Request` — "This link isn't valid." One message for every cause. Nothing changes |
| AF-71b | The entry is already confirmed (confirm only) | `200 OK` as the main flow. `ConfirmedAt` keeps its first value |
| AF-71c | More requests from the caller's address than the anonymous authentication endpoints' rate limit allows | `429 Too Many Requests` — "Too many requests." with `Retry-After` |

---

### UC-72: List the Waiting List

| Field | Value |
| ------- | ------- |
| **ID** | UC-72 |
| **Name** | List the Waiting List |
| **Actors** | System Admin |
| **Description** | Page through the waiting list, via `GET /api/waiting-list?pageNumber=&pageSize=&confirmed=&invited=`, oldest first |
| **Preconditions** | Actor is an authenticated System Admin |
| **Postconditions** | None |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: GET /api/waiting-list?pageNumber=1&pageSize=20
    API->>DB: Confirmed entries (by default), oldest first, one page
    API-->>A: 200 OK — the page of entries
```

1. The System Admin asks for a page of the list; `confirmed` defaults to `true`, and `false` lists the unconfirmed entries instead; `invited`, when given, keeps only the entries sent a customer invitation (`true`) or the others (`false`).
2. The system answers `200 OK` with the page: each entry's identifier, address, `joinedAt`, `confirmedAt` and `invitedAt`, oldest first (FR-WL-06). No token or digest is on the wire.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-72a | The caller is not authenticated | `401 Unauthorized` |
| AF-72b | The caller is not a System Admin | `403 Forbidden` |
| AF-72c | The paging values are out of range | `400 Bad Request` with the pagination message, as the other lists |
| AF-72d | `invited` is given and is not `true` or `false` | `400 Bad Request` — "The request is malformed." |

---

### UC-73: Remove a Waiting-List Entry

| Field | Value |
| ------- | ------- |
| **ID** | UC-73 |
| **Name** | Remove a Waiting-List Entry |
| **Actors** | System Admin |
| **Description** | Delete an entry from the waiting list, via `DELETE /api/waiting-list/{entryId}` |
| **Preconditions** | Actor is an authenticated System Admin |
| **Postconditions** | The entry no longer exists; the removal is audited with the entry as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: DELETE /api/waiting-list/{entryId}
    API->>DB: Delete the entry
    API->>DB: Write the audit entry (target: the entry)
    API-->>A: 200 OK — "The entry was removed."
```

1. The System Admin asks to remove an entry by the identifier UC-72 returned.
2. The system deletes it, audits the removal, and answers `200 OK` — "The entry was removed." (FR-WL-07).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-73a | No entry has that identifier, including one removed a moment earlier | `404 Not Found` — "Waiting-list entry not found." |
| AF-73b | The caller is not authenticated, or not a System Admin | `401 Unauthorized` / `403 Forbidden` |

---

### UC-74: Register as a Customer by Invitation

| Field | Value |
| ------- | ------- |
| **ID** | UC-74 |
| **Name** | Register as a Customer by Invitation |
| **Actors** | Anonymous |
| **Description** | Create a `ScopeAdmin` holding a customer account with a `Customer` invitation code a System Admin sent to the registrant's address (UC-64), via `POST /api/auth/customer-registration` `{ name, email, password, invitationCode }` |
| **Preconditions** | Heimdall's registration mode is `InviteOnly` (UC-63); the caller holds an open `Customer` code sent to the address they register |
| **Postconditions** | A verified `ScopeAdmin` with no scope exists with its legal basis recorded; a customer account belongs to it, `NoPlan` or `Active` on the invitation's free plan; the code is spent; the address's waiting-list entry is gone — all or nothing |

**Main Flow:**

```mermaid
sequenceDiagram
    actor U as Anonymous
    participant API as Heimdall API
    participant DB as Database

    U->>API: POST /api/auth/customer-registration { name, email, password, invitationCode }
    API->>API: Validate the request
    API->>DB: Read Heimdall's registration mode
    API->>DB: Find the open Customer code, charge it first if for another address
    API->>API: Hash the password
    API->>DB: BEGIN — insert the ScopeAdmin, verified, and its customer account; spend the code while open; delete the waiting-list entry — COMMIT
    API-->>U: 201 Created { personId } — "Your account is ready. You can sign in now."
```

1. The caller sends a name, an email address, a password and the invitation code.
2. The system validates the request with the rules UC-06 path b applies.
3. The system reads Heimdall's registration mode, and refuses while it is `Closed` (AF-74a).
4. The system finds an open Heimdall invitation of kind `Customer` by the code's digest (FR-RI-25); a `SystemAdmin` or scope code does not qualify, and is not charged.
5. The system compares the invitation's address with the one given, case-insensitively, charging a wrong-address attempt first when they differ (FR-RI-11).
6. The system hashes the password, then, in one transaction: creates the person with `RoleId = ScopeAdmin`, `EmailVerified = true`, no scope and its legal basis recorded (NFR-23), unless the address is held by any `ScopeAdmin` or `SystemAdmin` (AF-74c); creates their customer account, `Active` on the invitation's free plan until its end when it carries one, `NoPlan` otherwise (FR-BI-03); spends the code by a conditional write that takes only while it is open; and deletes the waiting-list entry for the address, if any.
7. The system answers `201 Created` — "Your account is ready. You can sign in now." with the new person's public identifier, and audits the registration with the new person as target, without an actor (NFR-09). Signing in, the customer's token carries `customerAccount: "true"` (FR-BI-12).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-74a | Heimdall's registration mode is `Closed` | `403 Forbidden` — "Sign-up is closed." The code is not looked at |
| AF-74b | The code is missing or not valid: malformed, unknown, used, revoked, expired or exhausted; of another kind; for another address (charged first); or spent by a concurrent registration | `400 Bad Request` — "This invitation code is not valid." Nothing is created |
| AF-74c | The address is already held by a `ScopeAdmin` or `SystemAdmin` | `409 Conflict` — "This address already has an account. Sign in instead." The code is not spent |
| AF-74d | The request is malformed | `400 Bad Request` with the field's message, as AF-06d |
| AF-74e | More requests from the caller's address than the anonymous authentication endpoints' rate limit allows | `429 Too Many Requests` — "Too many requests." with `Retry-After` |

---

### UC-75: View My Customer Account

| Field | Value |
| ------- | ------- |
| **ID** | UC-75 |
| **Name** | View My Customer Account |
| **Actors** | Scope Admin holding a customer account |
| **Description** | Read one's own customer account, via `GET /api/customer-account` |
| **Preconditions** | The caller is authenticated and holds a customer account |
| **Postconditions** | None; nothing is written |

**Main Flow:**

```mermaid
sequenceDiagram
    actor C as Customer
    participant API as Heimdall API
    participant DB as Database

    C->>API: GET /api/customer-account
    API->>DB: Read the caller's account, its plan and its usage
    API-->>C: 200 OK { id, status, plan, complimentary, complimentaryUntil, billingCycle, currentPeriodEndsAt, graceEndsAt, suspendedAt, deletionDueAt, lapseCause, subscribed, scopes, maxScopes, users, maxUsers }
```

1. The customer asks for their account.
2. The system reads it, with its effective status (FR-BI-02: a lapsed free grant reads as `PastDue` until the billing pass starts its grace period), its plan's code and name, whether the plan is a free grant and until when, and the live billed scopes and users counted as FR-BI-01 counts them against the plan's limits. Paying adds `billingCycle` (`monthly` or `yearly`, null without a subscription), `currentPeriodEndsAt` (the end of the period paid for), `graceEndsAt` (while `PastDue`, the date the grace period ends), `suspendedAt` and `deletionDueAt` (while `Suspended`, the date it was suspended and the date its scopes are deleted), `lapseCause` (`paymentFailed`, `subscriptionEnded` or `grantEnded`, null without a lapse) `subscribed` (whether the account has a subscription at the payment provider) and `cancelsAtPeriodEnd` (whether that subscription ends, rather than renews, at `currentPeriodEndsAt`: the customer canceled it in the provider's customer area). The provider's own identifiers are never sent.
3. The system answers `200 OK` with them (FR-BI-10, FR-BI-14). A suspended holder still reads their account: it is how they see the date their scopes are deleted (FR-BI-22).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-75a | The caller holds no customer account | `404 Not Found` — "You don't have a customer account." |
| AF-75b | The caller is not authenticated | `401 Unauthorized` |

---

### UC-76: Start a Checkout

| Field | Value |
| ------- | ------- |
| **ID** | UC-76 |
| **Name** | Start a Checkout |
| **Actors** | Scope Admin holding a customer account; Payment Provider |
| **Description** | Subscribe to a plan, via `POST /api/customer-account/checkout` `{ plan, cycle }`, where `plan` is a plan code and `cycle` is `monthly` or `yearly`. The system asks the payment provider (currently Moneta) for a hosted checkout and answers its address; the customer pays on the provider's page, not in Heimdall, and the provider sends them back to the billing page |
| **Preconditions** | The caller is authenticated and holds a customer account; billing is on (`HEIMDALL_BILLING_PROVIDER` names a provider); the account has no subscription, and is `NoPlan`, `PastDue`, or `Active` on a free grant that has an end; the last checkout it started, if any, is not paid |
| **Postconditions** | A checkout for the plan's price exists at the payment provider, carrying the account's public identifier as its signed reference, and the account remembers its identifier, with the provider that gave it, in place of any earlier checkout's; an earlier checkout still open is canceled at the provider. The account's plan and status are unchanged: they move only when the provider's event arrives (UC-79), which also forgets the checkout. The request is audited with the account as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor C as Customer
    participant API as Heimdall API
    participant DB as Database
    participant PP as Payment Provider

    C->>API: POST /api/customer-account/checkout { plan, cycle }
    API->>API: Validate the plan code and the cycle
    API->>DB: Read the caller's account
    opt The account remembers an earlier checkout
        API->>PP: Where does it stand?
        PP-->>API: Open (then cancel it), closed, or paid or processing (409, AF-76j)
    end
    API->>PP: Create a hosted checkout for the plan's price, its reference the account's PublicId
    PP-->>API: The checkout's id and address
    API->>DB: Remember the checkout's id
    API-->>C: 200 OK { checkoutUrl }
```

1. The customer sends a plan code and a billing cycle. Any other field of the body is ignored: the price is never taken from the caller.
2. The system validates the code against the plans and the cycle against `monthly` and `yearly` (AF-76a, AF-76b).
3. The system reads the caller's account, and refuses it when it already has a subscription (AF-76d) or is on a free grant with no end (AF-76e), and while its holder's email is not verified (AF-76l). When the account remembers an earlier checkout, the system asks the provider where it stands: paid or processing, it refuses (AF-76j); still open, it cancels it at the provider, so that it can no longer be paid (a cancel answered *already expired* goes on, *already paid* refuses as AF-76j, *not cancelable* as AF-76f); failed, expired or canceled, it goes on. Identifiers a payment provider no longer configured gave are none to the configured one: they neither refuse the checkout nor are sent to the provider.
4. The system asks the payment provider to create a hosted checkout for the price the provider's configuration holds for that plan and cycle, for a quantity of 1, with the account's public identifier as its reference, signed with a proof only Heimdall and the provider's integration can compute (UC-79 step 4), with the provider's customer when the account already has one, else the holder's email, under a new idempotency key, and to return the checkout's address (FR-BI-14). That address is the provider's own payment page; once paid the provider sends the customer to heimdall-ui's billing page (`HEIMDALL_MONETA_SUCCESS_URL`), and when they leave without paying to the same page (`HEIMDALL_MONETA_CANCEL_URL`).
5. The system stores the new checkout's identifier on the account, with the provider's name, in place of any earlier one, by a write of those columns alone that takes only while the account is as read in step 3 (AF-76k); applying any subscription event to the account later forgets it (UC-79), and so does the end of a subscription on a price the settings don't know.
6. The system answers `200 OK` with `{ checkoutUrl }` and audits the request with the account as target.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-76a | The plan code is missing or unknown | `400 Bad Request` — "Choose a plan: starter, growth or scale." |
| AF-76b | The cycle is missing or neither `monthly` nor `yearly` | `400 Bad Request` — "Choose a billing cycle: monthly or yearly." |
| AF-76c | The caller holds no customer account | `404 Not Found` — "You don't have a customer account." |
| AF-76d | The account already has a subscription at the configured provider, whatever its status | `409 Conflict` — "Your account already has a subscription: change its plan, or update its payment method." A second subscription is never started; UC-77 and UC-78 serve it |
| AF-76e | The account is on a free grant with no end date | `409 Conflict` — "Your free plan has no end date, so there's nothing to pay for." |
| AF-76f | Billing is off, or the payment provider is unreachable, answers with a server error or times out — when creating the checkout, or when reading or canceling the earlier one (step 3) | `503 Service Unavailable` — "Billing isn't available right now. Try again later." No checkout is created and the account is unchanged; an earlier checkout already canceled at step 3 stays canceled, which costs nothing, since its page could no longer be paid anyway. An earlier checkout's status the system does not know counts as unreachable: it is never guessed to be closed |
| AF-76g | The payment provider rejects the request (a client error) — including a refusal to cancel an earlier checkout that was paid in the meantime | `503 Service Unavailable`, as AF-76f; the provider's error code is logged, never sent. A retry then finds the earlier checkout paid (AF-76j) |
| AF-76h | The caller is not authenticated | `401 Unauthorized` |
| AF-76i | The caller is not a Scope Admin | `403 Forbidden` |
| AF-76j | The last checkout the account started is paid, or its payment is processing, at the provider, and its subscription's event has not been applied yet | `409 Conflict` — "Your payment is being confirmed. Check Billing again in a few minutes." No checkout is created, so the customer cannot pay twice. The event, when it is applied, forgets the checkout, and the subscription then refuses a new one (AF-76d). A paid checkout whose event is never applied keeps refusing until it is resolved. When the event names the account but a plan the settings don't know (UC-79 AF-79h), the operator moves the subscription to a configured price, which applies it. When no event can be matched to the account — its reference proof fails, as for a checkout opened before the webhook secret was rotated (UC-79 AF-79j) — no later event of that subscription reaches the account, so canceling it forgets nothing: the operator refunds and cancels the subscription at the provider, then a System Admin forgets the checkout (UC-84) and the customer checks out again |
| AF-76k | The account changes while the checkout is being created — the earlier checkout's subscription is applied, or another checkout of the account is recorded first (a double click, another tab) | `409 Conflict` — "Your account changed while the checkout was opening. Reload Billing and try again." The new checkout is canceled at the provider and its address never given out; the account keeps what the other change wrote. The checkout is recorded by one conditional write of its own columns alone, which takes only while the account's pending checkout, subscription and newest applied event are as read |
| AF-76l | The holder's email is not verified — never verified, or changed since (UC-08 step 4) | `409 Conflict` — "Verify your email address before subscribing: open the link we sent you, or send a new one from your profile." The provider is not asked, and the account is unchanged. A first checkout sends the holder's email, and the provider joins a customer it already knows by that email (Moneta's FR-CK-36), whose customer area Heimdall would then open: only an address the holder proved may name it (Threat Model TH-72) |

---

### UC-77: Change Plan

| Field | Value |
| ------- | ------- |
| **ID** | UC-77 |
| **Name** | Change Plan |
| **Actors** | Scope Admin holding a customer account; Payment Provider |
| **Description** | Move an existing subscription to another plan or cycle, via `PUT /api/customer-account/plan` `{ plan, cycle }`. The payment provider (currently Moneta) applies a dearer price at once, billing the prorated difference, and a cheaper one at the next renewal |
| **Preconditions** | The caller is authenticated and holds a customer account that has a subscription; billing is on |
| **Postconditions** | The provider has been told to change the subscription. Heimdall's account is unchanged until the provider's event arrives (UC-79); the new plan shows on the account only once the provider confirms it: at once for a dearer plan once its payment is confirmed, at the next renewal for a cheaper one. The request is audited with the account as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor C as Customer
    participant API as Heimdall API
    participant DB as Database
    participant PP as Payment Provider

    C->>API: PUT /api/customer-account/plan { plan, cycle }
    API->>API: Validate the plan code and the cycle
    API->>DB: Read the caller's account
    API->>PP: Change the subscription's price
    PP-->>API: Accepted
    API-->>C: 202 Accepted — "Your plan change was sent: a change that costs more shows on your account once its payment is confirmed, and one that costs less from your next renewal."
    PP--)API: Subscription event (UC-79)
```

1. The customer sends a plan code and a billing cycle; the price comes from configuration, as UC-76 step 1.
2. The system validates them (AF-77a, AF-77b), reads the account, and refuses one with no subscription (AF-77d) or a `Suspended` one (AF-77j). The account's own plan and cycle go on (AF-77e).
3. The system asks the payment provider to change the subscription's price, under a new idempotency key (FR-BI-15): the provider applies a dearer price at once, billing the prorated difference on the default payment method, and a cheaper one at the next renewal.
4. The system answers `202 Accepted` — "Your plan change was sent: a change that costs more shows on your account once its payment is confirmed, and one that costs less from your next renewal." and audits the request with the account as target. It changes no plan, status or limit: the account takes the new plan when the provider's event reaches UC-79. Moving to a smaller plan than the account's usage is allowed; nothing is deleted, and the account is over its limit until it is brought back under it.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-77a | The plan code is missing or unknown | `400 Bad Request` — "Choose a plan: starter, growth or scale." |
| AF-77b | The cycle is missing or neither `monthly` nor `yearly` | `400 Bad Request` — "Choose a billing cycle: monthly or yearly." |
| AF-77c | The caller holds no customer account | `404 Not Found` — "You don't have a customer account." |
| AF-77d | The account has no subscription at the configured provider (one a provider no longer configured gave counts as none) | `409 Conflict` — "Your account has no subscription. Choose a plan to subscribe." UC-76 serves it |
| AF-77e | The plan and cycle are the account's own | The provider is asked as in step 3: its rule is that the current terms again drop a change scheduled for the renewal, so this is how a customer takes back a cheaper plan they chose. `202 Accepted` — "Your plan stays as it is: a change waiting for your next renewal, if any, is canceled." |
| AF-77f | The payment provider refuses the change (a client error: for example, the payment method fails) | `409 Conflict` — "The payment provider refused the change. Check your payment method and try again." Nothing is changed |
| AF-77g | Billing is off, or the payment provider is unreachable, answers with a server error or times out | `503 Service Unavailable` — "Billing isn't available right now. Try again later." Nothing is changed |
| AF-77h | The caller is not authenticated | `401 Unauthorized` |
| AF-77i | The caller is not a Scope Admin | `403 Forbidden` |
| AF-77j | The account is `Suspended` (the provider suspended it for an unpaid bill and keeps the subscription) | `409 Conflict` — "Your account is suspended: pay the open bill in Manage payment before changing your plan." A dearer plan would be charged while it stays suspended; paying the bill in the customer area restores it (UC-78, UC-79). Nothing is asked of the provider |

---

### UC-78: Open the Billing Portal

| Field | Value |
| ------- | ------- |
| **ID** | UC-78 |
| **Name** | Open the Billing Portal |
| **Actors** | Scope Admin holding a customer account; Payment Provider |
| **Description** | Reach the payment provider's own customer area — update the card, pay an overdue bill, cancel, read bills — via `POST /api/customer-account/portal`; the system answers its address |
| **Preconditions** | The caller is authenticated and holds a customer account that has paid before (it has a customer at the provider); billing is on |
| **Postconditions** | A customer-area session exists at the payment provider. Nothing is written in Heimdall, and the request is audited with the account as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor C as Customer
    participant API as Heimdall API
    participant DB as Database
    participant PP as Payment Provider

    C->>API: POST /api/customer-account/portal
    API->>DB: Read the caller's account
    API->>PP: Create a customer-area session for the account's customer
    PP-->>API: The session's address
    API-->>C: 200 OK { url }
```

1. The customer asks for the customer area. The request has no body.
2. The system reads the caller's account, and refuses one with no customer at the provider (AF-78b).
3. The system asks the provider for a customer-area session for that customer, returning to heimdall-ui's billing page (`HEIMDALL_MONETA_RETURN_URL`), and reads back its address. Moneta keeps one customer per email across the owner's apps billed through the same seller, so the customer area also shows that customer's subscriptions to those apps.
4. The system answers `200 OK` with `{ url }`. The client opens it as it opens a checkout's address (heimdall-ui, UI-48).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-78a | The caller holds no customer account | `404 Not Found` — "You don't have a customer account." |
| AF-78b | The account has no customer at the configured payment provider: nothing was ever paid, or only to a provider no longer configured | `409 Conflict` — "Your account has no payments yet." |
| AF-78c | Billing is off, or the payment provider is unreachable, answers with an error or times out | `503 Service Unavailable` — "Billing isn't available right now. Try again later." |
| AF-78d | The caller is not authenticated | `401 Unauthorized` |
| AF-78e | The caller is not a Scope Admin | `403 Forbidden` |

---

### UC-79: Receive a Payment Provider Event

| Field | Value |
| ------- | ------- |
| **ID** | UC-79 |
| **Name** | Receive a Payment Provider Event |
| **Actors** | Payment Provider |
| **Description** | The payment provider (currently Moneta) tells Heimdall of a change to a subscription, via `POST /api/billing/{provider}/webhook`, where `{provider}` names the configured provider (`moneta`; the Heimdall integration's endpoint in Moneta is `/api/billing/moneta/webhook`). The route is anonymous: the event is trusted only because the provider signs it |
| **Preconditions** | Billing is on; the provider's integration for Heimdall points its endpoint at the route and shares its signing secret with Heimdall |
| **Postconditions** | The event is recorded once as a billing event. When it names the account's own subscription, is not older than one already applied and names a known plan, the account takes its plan, cycle, period end and status, with any change of status audited and the lapse's cause recorded or cleared; an event for the account's own subscription whose price is no longer configured is applied on the plan and cycle the account already has; otherwise it is recorded and not applied |

**Main Flow:**

```mermaid
sequenceDiagram
    participant PP as Payment Provider
    participant API as Heimdall API
    participant DB as Database

    PP->>API: POST /api/billing/{provider}/webhook (raw body, signature headers)
    API->>API: Find the configured provider; it authenticates and reads the event
    API->>DB: BEGIN — record the billing event once
    API->>DB: Lock the account's row; check order, subscription and plan
    API->>DB: Apply the status, plan, cycle and period; audit the transition — COMMIT
    API-->>PP: 200 OK — "Event received."
```

1. The provider sends its event: the exact body and the headers it signs.
2. The system finds the configured provider by the `{provider}` segment (AF-79a, AF-79b), and hands it the raw body and headers. The provider alone checks the signature and reads the payload, and answers one of three things: invalid (AF-79c), unreadable (AF-79d) or an event (FR-BI-17). Heimdall's commands never see a signature or a payload.
3. The system records the event in the billing events with the provider's name, the provider's event identifier, its type, its time, the time it was received and the account it concerns. An event whose identifier was already recorded is answered `200 OK` and does nothing more (AF-79e).
4. The system resolves the account: by the account's public identifier the checkout carried, when the provider proves that Heimdall's own checkout carried it, otherwise by the subscription's identifier as the configured provider gave it. The public identifier is not a secret, so the provider reads the reference only with its proof: the checkout's metadata carries the reference beside an HMAC of it under a key derived from the webhook secret, checked in constant time (`ArturRios.Billing`'s reference proof). Without a valid proof the event names no account; another app's event (Moneta sends every event of the seller to each of its integrations) carries none Heimdall can verify. An event for an unknown account is recorded with no account and logged at Warning, or at Debug when its price is not one of Heimdall's, which marks it as another app's; it applies nothing (AF-79j).
5. The system locks the account's row, so events for one account are applied one at a time, then decides whether to apply the event (FR-BI-17). It records it without applying it, logging a Warning, when the event is older than the newest one already applied (AF-79f), names a subscription other than the account's current one or one another account holds (AF-79g), or, for an account taking its first subscription, names a plan the provider's configuration does not know (AF-79h), or, for a `Suspended` account, is neither *active* nor an *ended* one for the subscription it holds (FR-BI-17), or is a *past due* or *suspended* one for an account whose free grant is in force, which the grant keeps from lapsing (FR-BI-17; the Warning names the subscription, for the operator to cancel at the provider). An *ended* event for a subscription a `Suspended` account no longer holds is logged at Information instead. An event for the account's own subscription whose price is no longer configured is applied on the plan and cycle the account already has, logging a Warning (AF-79h). An event that carries no subscription is recorded and not applied (AF-79i).
6. The system applies a subscription event by the subscription's state, not by the event's type:
   - **Active:** the account is `Active` on the event's plan and billing cycle, with the period's end, the provider's customer and subscription identifiers stored with the provider's name, and its lapse cleared: a running grace period, or a suspension with its deletion date, and the cause. Paying restores a suspended account at once, with every scope as it was. Paying ends a free grant: the grant and its end are cleared.
   - **Past due** (a failed renewal, which the provider retries and tells the customer of): an `Active` account becomes `PastDue` with the cause `paymentFailed` unless one is recorded, and no grace period; Heimdall sends no grace notice.
   - **Suspended** (the provider's `unpaid` state: a bill unpaid 14 days, or a lost dispute): an `Active` or `PastDue` account becomes `Suspended` at once, with `SuspendedAt` now, no deletion date, the cause `paymentFailed` unless one is recorded, and the subscription kept, so paying the overdue bill in the provider's customer area brings an *active* event that restores it. An account billed for no scope, live or logically deleted, is suspended too: forgetting the subscription the provider still holds would let a second checkout charge the customer twice (UC-76 refuses it, AF-76d, while the subscription is held); when the provider ends it, the account returns to `NoPlan` (step 6, Ended).
   - **Ended** (canceled, paused or expired): the account forgets the subscription, so paying again is a new checkout (UC-76). A `Suspended` account that held it keeps `SuspendedAt` and its deletion date is set, `HEIMDALL_BILLING_DELETION_DAYS` days from now; the billing pass sends the `Suspended` notice (FR-BI-20). One billed for no scope, live or logically deleted, has nothing to delete: it returns to `NoPlan` instead, with no countdown and no notice, and may check out again. An `Active` account that is not on a free grant becomes `PastDue` with a grace period of `HEIMDALL_BILLING_GRACE_DAYS` days (default 14) and the cause `subscriptionEnded`; a `PastDue` account with no grace period (a failed payment) starts one now with the cause `subscriptionEnded`; a running grace period is kept.
   - **Other states** the provider never sends Heimdall (incomplete, unknown): recorded, not applied, logged at Warning.
7. The system stores the event's time as the account's newest applied event, audits a change of status as a side effect named `CustomerAccountStatusChanged:<old>-><new>` with the account as target, and commits.
8. The system answers `200 OK` — "Event received." The webhook's own audit entry targets the account, or nothing when the account is unknown.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-79a | Billing is off | `503 Service Unavailable` — "Billing isn't available right now. Try again later." Nothing is recorded |
| AF-79b | `{provider}` is not the configured provider's name | `404 Not Found` — "Unknown payment provider." |
| AF-79c | The signature is absent, malformed, wrong, made over a different body, or its timestamp is more than 5 minutes old or ahead (the Standard Webhooks tolerance); a rotated secret's second signature is accepted | `401 Unauthorized` — "The event's signature is invalid." Nothing is recorded |
| AF-79d | The signature holds but the body cannot be read as an event | `400 Bad Request` — "The event couldn't be read." Nothing is recorded |
| AF-79e | The provider's event identifier is already recorded (the provider re-sends events) | `200 OK` — "Event received." Nothing is applied twice |
| AF-79f | The event is older than the account's newest applied event (the provider promises no order) | `200 OK`; recorded, not applied, logged at Warning. An older past-due event never undoes a newer activation |
| AF-79g | The event names a subscription other than the account's current one, while the account has one | `200 OK`; recorded, not applied, logged at Warning. A customer cannot stack a second subscription or move another's. An event whose subscription another account holds at the configured provider is recorded and not applied in the same way. A subscription a provider no longer configured gave is not the account's current one to the configured provider: its event attaches its subscription in that one's place |
| AF-79h | The event's price is not one of the provider's configured plans | `200 OK`, logged at Warning. For the account's own current subscription (a price since removed from the configuration, its subscribers kept on it) the event is applied on the plan and cycle the account already has: its status, period end and grace period still move, and an ending still releases the subscription. For an account taking its first subscription it is recorded, not applied |
| AF-79i | The event is not a subscription event, or names no subscription | `200 OK`; recorded, not applied |
| AF-79j | The account is unknown: the event carries no account identifier with a valid proof (another app's event, a stranger's own checkout naming another's account, or a checkout opened before the webhook secret was rotated), and no account holds its subscription | `200 OK`; recorded with no account, logged at Warning, or at Debug when the event's price is not one of Heimdall's (another app's event). Nothing is applied. When it is the account's own paid checkout (opened before the webhook secret was rotated), the account keeps it as pending and UC-76 refuses every new checkout (AF-76j): the operator refunds and cancels the subscription at the provider, then a System Admin forgets the checkout (UC-84), and the customer checks out again (Operations & Infrastructure Document, §0.3) |
| AF-79k | Two events for one account arrive at once | Each takes the account's row lock in turn; the second reads what the first wrote |

---

### UC-80: Grant a Complimentary Plan

| Field | Value |
| ------- | ------- |
| **ID** | UC-80 |
| **Name** | Grant a Complimentary Plan |
| **Actors** | System Admin |
| **Description** | Open a customer account for an existing Scope Admin (`POST /api/customer-accounts` `{ personId, plan?, until? }`), grant an account a free plan (`PUT /api/customer-accounts/{accountId}/complimentary` `{ plan, until? }`), or end a grant (`DELETE /api/customer-accounts/{accountId}/complimentary`) |
| **Preconditions** | Actor is an authenticated System Admin |
| **Postconditions** | The account exists, `Active` on the free plan until its end, or `PastDue` with a grace period after a grant ends (FR-BI-24); a grant restores a `PastDue` or `Suspended` account; each write is audited with the account as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: PUT /api/customer-accounts/{accountId}/complimentary { plan, until? }
    API->>API: Validate the plan code and the end
    API->>DB: Set the plan, Active, complimentary until the end
    API-->>A: 200 OK { account }
```

1. To open an account, the System Admin names a live `ScopeAdmin` with no account, and optionally a plan and its end; the account is created `Active` on that plan as a free grant, or `NoPlan` without one.
2. To grant, the System Admin names a plan code and, optionally, an end in the future; the account becomes `Active` on that plan, complimentary, until the end or with none. A `PastDue` or `Suspended` account is restored at once and its lapse cleared, as paying clears it (UC-79); the scopes of a suspended account are served again. An account the configured payment provider still bills is not granted (AF-80g): the customer cancels first. A subscription another provider holds — a retired one, or any while billing is off — can't be canceled through Heimdall, so it doesn't block the grant: the account keeps its id, and the system logs a Warning naming the account, the subscription and its provider, so the operator cancels it there.
3. To end a grant, the account becomes `PastDue` with a grace period of `HEIMDALL_BILLING_GRACE_DAYS` days from now and the cause `grantEnded`, keeping its plan so its usage still reads against the limits; the grant and its end are cleared (FR-BI-09, FR-BI-24). The answer is `200 OK` — "The free plan was ended. The account has its grace period to choose a plan." The same happens when the billing pass finds a grant whose end has passed: it dates the grace period from when it runs, not from the end date, so a grant that lapsed without one still gets a whole grace period. The holder is told by email (FR-BI-20).
4. The system answers `200 OK` (`201 Created` on opening) with the account as UC-81 lists it, and audits the write with the account as target.

The holder's token learns of a newly opened account at their next sign-in (FR-BI-12).

The opening of an account runs in one transaction that first takes the System Admin set's lock (NFR-32) and reads
the person under it (#411): the lock a person's logical deletion (UC-09), hard deletion (UC-10) and suspension for
erasure (UC-42, and the anonymisation pass's retry of a blocked request) hold from before they read which accounts
the person holds. So the opening and a deletion of that person run one after the other. A deletion that follows the
opening finds the account and treats it as any account of the person's: it leaves it `NoPlan` with the grant cleared
(AF-09g, AF-42f) or deletes it (AF-10e). An opening that follows a deletion finds the person deleted or gone and is
refused as AF-80a, and of two openings for one person the second is refused as AF-80b. The opening used to read the
person and then insert, holding no lock: a logical deletion or an erasure in between left the account `Active` on its
free plan to a person deleted or erased, a hard deletion that had already looked for the person's accounts left it
with no holder and no scope, and one in between had the opening answered `409 Conflict` for the foreign key it broke.

A grant and its end take the account's row lock — the lock the provider's events (UC-79) and the billing pass take — in one transaction, and read the account again under it: every check, and the write, are made on the account as the last of them committed it. A grant that waited behind the deletion of a suspended account's scopes (FR-BI-23) makes the account `Active` with no scope; an end that waited behind the pass ending the same grant answers AF-80e, and the pass's grace period stands.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-80a | The person is not found, is logically deleted, or is not a `ScopeAdmin` | `404 Not Found` — "Person not found." / `400 Bad Request` — "A customer account is for a Scope Admin." |
| AF-80b | The person already holds an account | `409 Conflict` — "This person already has a customer account." |
| AF-80c | The account is not found, is holderless, or is frozen (its holder logically deleted or suspended for erasure, FR-BI-02) | `404 Not Found` — "Customer account not found." / `409 Conflict` — "This account has no holder." / "This account's holder is deleted; move its scopes instead." (a grant only) |
| AF-80d | No person is named, the plan is unknown (or an end is given without one), or the end is not in the future | `400 Bad Request` — "Choose the person to open the account for." / "Choose a plan: starter, growth or scale." / "The end date must be in the future." |
| AF-80e | Ending a grant on an account that has none | `409 Conflict` — "This account has no free plan to end." |
| AF-80f | The caller is not a System Admin | `403 Forbidden` |
| AF-80g | Granting to an account that has a subscription with the configured payment provider, whatever its status (a past-due one is still billed, the provider retrying the card) | `409 Conflict` — "This account has a subscription. The customer cancels it first, at Billing." Nothing changes; the provider's *ended* event forgets the subscription (UC-79), and the grant then goes through. A subscription with another provider, or any while billing is off, doesn't refuse: see step 2 |

---

### UC-81: List Customer Accounts

| Field | Value |
| ------- | ------- |
| **ID** | UC-81 |
| **Name** | List Customer Accounts |
| **Actors** | System Admin |
| **Description** | List customer accounts, oldest first, paginated, optionally by `status`, via `GET /api/customer-accounts` |
| **Preconditions** | Actor is an authenticated System Admin |
| **Postconditions** | None; nothing is written |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: GET /api/customer-accounts?status=&pageNumber=&pageSize=
    API->>DB: Read a page of accounts with their holders, plans and usage
    API-->>A: 200 OK — the page of accounts
```

1. The System Admin asks for a page, optionally by effective status.
2. The system answers each account's identifier, holder (identifier, name and address, or none for a holderless account), effective status, plan, free-grant end, `suspendedAt`, `deletionDueAt` and `lapseCause` (as UC-75 gives them), scope and user counts against the plan's limits (FR-BI-10), and `pendingCheckout` with `pendingCheckoutAt`: whether the account has a checkout at the configured provider that no subscription event has settled yet, and when it was started (`null` when unknown), so a client can offer UC-84 (FR-BI-25). While billing is off, `pendingCheckout` is `false`.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-81a | The status is not `noPlan`, `active`, `pastDue` or `suspended` | `400 Bad Request` — "Choose a status: noPlan, active, pastDue or suspended." |
| AF-81b | The paging values are out of range | `400 Bad Request` with the pagination message, as the other lists |
| AF-81c | The caller is not a System Admin | `403 Forbidden` |

---

### UC-82: Move a Scope to Another Customer Account

| Field | Value |
| ------- | ------- |
| **ID** | UC-82 |
| **Name** | Move a Scope to Another Customer Account |
| **Actors** | System Admin |
| **Description** | Bill a frozen scope — one whose paying account's holder is gone, logically deleted or suspended for erasure (FR-BI-02, FR-BI-07) — to the account of one of its remaining owners, via `PUT /api/scopes/{scopeId}/customer-account` `{ accountId }`. A scope's view (UC-02) and listing carry `customerAccountId` and `customerAccountFrozen`, so a client tells a frozen scope apart |
| **Preconditions** | Actor is an authenticated System Admin; the scope is live, billed and frozen |
| **Postconditions** | The scope is billed to the target account; a holderless source account left with no scope is deleted; the move is audited with the scope as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin
    participant API as Heimdall API
    participant DB as Database

    A->>API: PUT /api/scopes/{scopeId}/customer-account { accountId }
    API->>DB: BEGIN — lock the scope, then both accounts; check the target's holder owns it, the target's plan has room, the name is free there
    API->>DB: Set CustomerAccountId; delete the source if holderless and empty — COMMIT
    API-->>A: 200 OK { scope }
```

1. The System Admin names the scope and the target account.
2. The system checks that the target's holder is a live owner of the scope, that the target is in force and below its scope limit (FR-BI-06), and that the scope's name is free, without regard to case, among the target's scopes.
3. The system bills the scope to the target and, in the same transaction, deletes the source account if it is holderless and pays for no other scope (FR-BI-11).
4. The system answers `200 OK` with the scope, and audits the move with the scope as target.

A move takes the scope's lock, then the row locks of the account the scope leaves and of the target — the lock the provider's events (UC-79), a grant (UC-80) and the billing pass take — in ascending id order, in one transaction, and reads both accounts again under them: every check, and the write, are made on the accounts as the last of those writers committed them. A move that waited behind the pass suspending the target is refused as a suspended target is.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-82a | The scope is not found or is logically deleted | `404 Not Found` — "Scope not found." |
| AF-82b | The scope is unbilled, or its account is not frozen | `409 Conflict` — "This scope isn't billed to a customer account." / "This scope's account still has its holder." |
| AF-82c | The target account is not found | `404 Not Found` — "Customer account not found." |
| AF-82d | The target's holder is not a live owner of the scope | `409 Conflict` — "The account's holder must own this scope." |
| AF-82e | The target is not in force or at its scope limit | `403 Forbidden` — "Your account has no active plan.", "Your account's payment is overdue." (a lapsed payment or free grant, FR-BI-17) or "Your plan's scope limit is reached."; `402 Payment Required` — "This account is suspended." for a suspended target (FR-BI-22) |
| AF-82f | The name is taken among the target's scopes | `409 Conflict`, as AF-01a |
| AF-82g | The caller is not a System Admin | `403 Forbidden` |

---

### UC-83: Allow an Application to Send Registration Invitations

| Field | Value |
| ------- | ------- |
| **ID** | UC-83 |
| **Name** | Allow an Application to Send Registration Invitations |
| **Actors** | System Admin, Scope Admin (any owner of the application's scope) |
| **Description** | Turn on or off an application's permission to send, list and revoke its scope's registration invitations with its own token (FR-AP-17, FR-AP-18), via `PUT /api/scopes/{scopeId}/applications/{id}/registration-invitations` `{ enabled }`. The permission is off for every application until an owner turns it on |
| **Preconditions** | Actor is authenticated as a System Admin or an owner of the scope; the application and its scope exist and are not logically deleted |
| **Postconditions** | The application's `CanSendRegistrationInvitations` is the value given; the change is audited with the application as target |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin / Scope Owner
    participant API as Heimdall API
    participant DB as Database

    A->>API: PUT /api/scopes/{scopeId}/applications/{id}/registration-invitations { enabled }
    API->>DB: Find the live application in the live scope, confirm the actor owns the scope
    API->>DB: Set CanSendRegistrationInvitations, UpdatedAt — only while both are live
    API->>DB: Write the audit entry (target: the application)
    API-->>A: 200 OK { id, canSendRegistrationInvitations }
```

1. The actor says whether the application may send its scope's invitations.
2. The system finds the application in the scope named, confirms neither is logically deleted, and that the actor is a System Admin or an owner of the scope — any owner, not only the application's.
3. The system writes the flag and `UpdatedAt` by one conditional write that takes only while the application and its scope are live, audits it with the application as target, and answers `200 OK` — "Application invitation permission updated successfully." with the application's identifier and the flag. Setting the value it already has succeeds and changes nothing.

The scope's registration mode is not checked here: the mode may change later, and each send checks it at
the time (AF-64f). Turning the permission off stops the application sending, listing and revoking at
once, on its next request; the invitations it already sent keep working, and the scope's owners still
see and revoke them (FR-RI-26). An application allowed to send may ask for either delivery (FR-RI-27).

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-83a | `enabled` is missing | `400 Bad Request` — "Say whether the application may send registration invitations." |
| AF-83b | The application is not found, is logically deleted, or is not in the scope named, or the scope is logically deleted | `404 Not Found` — "Application not found." |
| AF-83c | The actor is a Scope Admin who does not own the scope, or a `User` | `403 Forbidden` — "You are not an owner of the target scope." (a `User` by the role gate) |
| AF-83d | The scope is billed to an account that is `Suspended` and the actor is an owner (FR-BI-22) | `402 Payment Required` — "This account is suspended." A System Admin is not refused |

> **On who may turn it on.** Any owner of the scope may, where only an application's own owner may update
> it (UC-18): the permission is about the scope's registrations, which every owner of the scope already
> manages (UC-64 to UC-66). The application's page (UC-17) shows a Scope Admin only their own
> applications, so a co-owner who is not the application's owner sets it through the API.

---

### UC-84: Forget a Pending Checkout

| Field | Value |
| ------- | ------- |
| **ID** | UC-84 |
| **Name** | Forget a Pending Checkout |
| **Actors** | System Admin; Payment Provider |
| **Description** | Forget the checkout a customer account remembers as pending, via `DELETE /api/customer-accounts/{accountId}/pending-checkout`, so its holder can check out again. It is the way out of a paid checkout whose subscription can never reach the account — its event is recorded with no account because the reference proof Heimdall's own checkout carried fails, as for a checkout opened before the webhook secret was rotated (UC-79 AF-79j) — which UC-76 otherwise refuses for good (AF-76j). **Refund the payment and cancel its subscription at the provider first**, or the customer pays twice |
| **Preconditions** | Actor is an authenticated System Admin; billing is on; the account has a pending checkout the configured provider gave and no subscription at it |
| **Postconditions** | The account remembers no pending checkout: its holder's next checkout (UC-76) asks the provider about none. Nothing else of the account changes, and nothing is asked of the provider but where the checkout stands. The request is audited with the account as target, and the checkout forgotten as a side effect `PendingCheckoutForgotten:<checkoutId>` |

**Main Flow:**

```mermaid
sequenceDiagram
    actor A as System Admin
    participant API as Heimdall API
    participant DB as Database
    participant PP as Payment Provider

    A->>API: DELETE /api/customer-accounts/{accountId}/pending-checkout
    API->>DB: Read the account
    API->>PP: Where does its pending checkout stand?
    PP-->>API: Paid, failed, expired or canceled (open or processing: 409, AF-84e)
    API->>DB: Forget it, while it is still the one asked about and no subscription has arrived
    API-->>A: 200 OK { account } — "The pending checkout was forgotten. The customer can check out again."
```

1. The System Admin names the account. The request has no body. heimdall-ui offers the action only on an account whose listing (UC-81) shows `pendingCheckout`.
2. The system reads the account, and refuses one that is unknown (AF-84a), while billing is off (AF-84b), one with a subscription at the configured provider (AF-84c), and one with no pending checkout that provider gave (AF-84d): a checkout another provider gave blocks no checkout (UC-76 step 3).
3. The system asks the provider where the checkout stands. Paid, failed, expired or canceled, nothing more can be paid through it, and it goes on. Still open, or its payment processing, it refuses (AF-84e): forgetting a checkout that can still be paid would let the customer pay it and a new one too, since UC-76 would no longer cancel it; an open checkout strands nobody, as the customer's next checkout cancels it. A state the provider does not give is never guessed (AF-84f).
4. The system forgets the checkout — its identifier, provider and start — by one write of those columns alone, which takes only while the account's pending checkout is still the one the provider was asked about and no subscription at the configured provider has been applied (AF-84g). No provider call is made inside a transaction.
5. The system logs the account and the checkout at Information, for the operator to find it at the provider, and answers `200 OK` — "The pending checkout was forgotten. The customer can check out again." — with the account as UC-81 lists it. The request is audited with the account as target, and the checkout's identifier as a side effect named `PendingCheckoutForgotten:<checkoutId>`, never in the response.

The system does not refund, cancel or otherwise touch the subscription the checkout created: Heimdall can attach it to no account, so it can't reach it. The operator does that at the provider first (Operations & Infrastructure Document, §0.3). A paid checkout forgotten while its subscription is still live leaves the customer paying for it beside the plan they check out next.

**Alternative Flows:**

| ID | Condition | Outcome |
| ---- | ----------- | --------- |
| AF-84a | The account is not found | `404 Not Found` — "Customer account not found." |
| AF-84b | Billing is off | `503 Service Unavailable` — "Billing isn't available right now. Try again later." No provider can say where the checkout stands, and no checkout can start anyway |
| AF-84c | The account has a subscription at the configured provider | `409 Conflict` — "This account has a subscription, so it has no pending checkout." The subscription's event forgot the checkout it settled (UC-79) |
| AF-84d | The account has no pending checkout, or only one a provider no longer configured gave | `409 Conflict` — "This account has no pending checkout." |
| AF-84e | The provider says the checkout is still open, or its payment is processing | `409 Conflict` — "The checkout is still open. The customer can check out again, which cancels it." / "The checkout's payment is being processed. Try again later." Nothing is written, and nothing is canceled |
| AF-84f | The provider is unreachable, answers with a server error or times out, or refuses to read the checkout (a client error, such as a checkout it no longer knows) | `503 Service Unavailable` — "Billing isn't available right now. Try again later." Nothing is written; a refusal is logged at Warning with the provider's error code. A state the system does not know is never guessed to be closed. When the provider keeps refusing for a checkout it no longer knows, the operator's only way out is the database, by hand (Operations & Infrastructure Document, §0.3) |
| AF-84g | The account changes while the provider is asked: the checkout's subscription is applied (UC-79), or the customer records another checkout (UC-76) | `409 Conflict` — "The account changed meanwhile. Reload and try again." Nothing is written; what the other change wrote stands |
| AF-84h | The caller is not authenticated | `401 Unauthorized` |
| AF-84i | The caller is not a System Admin | `403 Forbidden` |

---

## 3. Use Case — Requirements Traceability

| Use Case | Requirements Covered |
| ---------- | --------------------- |
| UC-01: Create Scope | FR-SC-01, FR-SC-08, FR-BI-04, FR-BI-06, FR-BI-17, FR-BI-22 |
| UC-02: View Scope | FR-SC-02, FR-SC-03, FR-SC-07, FR-BI-22 |
| UC-03: Update Scope | FR-SC-04, FR-BI-04, FR-BI-22 |
| UC-04: Logical Delete Scope | FR-SC-05, FR-SC-07, FR-BI-04, FR-BI-22 |
| UC-05: Hard Delete Scope | FR-SC-06 |
| UC-06: Create Person | FR-PE-01, FR-PE-02, FR-PE-09, FR-PE-10, FR-PE-11, FR-RO-01, FR-RO-02, FR-RO-03, FR-SC-12, FR-EV-01, FR-EV-02, FR-BI-05, FR-BI-17, FR-BI-22 |
| UC-07: View Person | FR-PE-03, FR-PE-04, FR-PE-08, FR-PE-12, FR-PE-13, FR-PE-19, FR-BI-22 |
| UC-08: Update Person | FR-PE-05, FR-PE-14, FR-PE-15, FR-PE-17, FR-PE-19, FR-AU-11, FR-AU-13, FR-RO-02, FR-RO-03, FR-RO-05, FR-BI-22 |
| UC-09: Logical Delete Person | FR-PE-06, FR-PE-08, FR-BI-07, FR-BI-18, FR-BI-22 |
| UC-10: Hard Delete Person | FR-PE-07, FR-BI-07, FR-BI-18 |
| UC-11: Login | FR-AU-01, FR-AU-02, FR-AU-03, FR-AU-04, FR-AU-05, FR-AU-06, FR-AU-07, FR-AU-09, FR-AU-11, FR-2F-07, NFR-27, FR-BI-12, FR-BI-22 |
| UC-12: Password Recovery | FR-PR-01, FR-PR-02, FR-PR-09 |
| UC-13: Reset Password | FR-PR-03, FR-PR-04, FR-PR-08, FR-PE-17, FR-AU-11, NFR-24, NFR-27 |
| UC-14: Email Verification | FR-EV-03, FR-EV-08, FR-PE-17, NFR-24, NFR-27 |
| UC-15: Resend Verification Email | FR-EV-04 |
| UC-16: Create Application | FR-AP-01, FR-AP-02, FR-AP-03, FR-BI-22 |
| UC-17: View Application | FR-AP-04, FR-AP-05, FR-AP-09, FR-BI-22 |
| UC-18: Update Application | FR-AP-06, FR-BI-22 |
| UC-19: Logical Delete Application | FR-AP-07, FR-AP-09, FR-BI-22 |
| UC-20: Hard Delete Application | FR-AP-08 |
| UC-21: Add Scope Owner | FR-SC-08, FR-SC-09, FR-SC-14, FR-SC-18, FR-BI-22 |
| UC-22: Remove Scope Owner | FR-SC-08, FR-SC-10, FR-BI-08, FR-BI-22 |
| UC-23: Promote User to Scope Owner | FR-SC-08, FR-SC-13, FR-RO-03, FR-BI-22 |
| UC-24: Enable/Disable Google Sign-In | FR-GO-01, FR-GO-02, FR-RI-03, FR-BI-22 |
| UC-25: Sign Up / Sign In via Google | FR-GO-03 through FR-GO-11, FR-GO-19, FR-GO-20, FR-RI-09 through FR-RI-11, FR-RI-23, NFR-27, FR-BI-05, FR-BI-22 |
| UC-26: Sign Out via Google | FR-GO-18 |
| UC-27: View Google User | FR-GO-14, FR-GO-17, FR-BI-22 |
| UC-28: Logical Delete Google User | FR-GO-15, FR-GO-17, FR-BI-22 |
| UC-29: Hard Delete Google User | FR-GO-16 |
| UC-31: Create Scope Permission | FR-SP-01, FR-SP-02, FR-SP-03, FR-BI-22 |
| UC-32: View Scope Permission | FR-SP-04, FR-SP-05, FR-SP-09, FR-BI-22 |
| UC-33: Update Scope Permission | FR-SP-06, FR-BI-22 |
| UC-34: Logical Delete Scope Permission | FR-SP-07, FR-SP-09, FR-BI-22 |
| UC-35: Hard Delete Scope Permission | FR-SP-08 |
| UC-36: Enable Two-Factor Authentication | FR-2F-01, FR-2F-02, FR-2F-03, FR-2F-15, FR-2F-18, FR-AU-13 |
| UC-37: Confirm Two-Factor Authentication Setup | FR-2F-04, FR-2F-05, FR-2F-20, FR-AU-11, FR-AU-13 |
| UC-38: Verify Second Factor | FR-2F-06, FR-2F-08, FR-2F-09, FR-2F-10, FR-2F-17, FR-2F-20, FR-AU-11, FR-AU-12, NFR-27, FR-BI-22 |
| UC-39: Disable Two-Factor Authentication | FR-2F-11, FR-AU-11, FR-AU-13 |
| UC-40: Regenerate Recovery Codes | FR-2F-12, FR-2F-20, FR-AU-11, FR-AU-13, NFR-27 |
| UC-46: Resend Second-Factor Email Code | FR-2F-03, FR-2F-13, FR-2F-16, FR-AU-11, NFR-27 |
| UC-47: Register a Password User | FR-SR-01 through FR-SR-10, FR-SR-13 through FR-SR-15, FR-RI-02, FR-RI-20, FR-EV-01, FR-EV-02, NFR-23, NFR-24, FR-BI-05 |
| UC-48: List the Audit Trail | FR-AT-01, FR-AT-02, NFR-09, NFR-21 |
| UC-49: List Pending Registrations | FR-SR-11, FR-BI-22 |
| UC-50: Discard a Pending Registration | FR-SR-12, NFR-09, FR-BI-22 |
| UC-51: Send a Verification Email on a Person's Behalf | FR-EV-06, FR-EV-07, NFR-24, FR-BI-22 |
| UC-52: Send a Password Reset on a Person's Behalf | FR-PR-05, FR-PR-06, NFR-24, FR-BI-22 |
| UC-53: Issue an Application Credential | FR-AP-10, FR-AP-11, FR-AP-12, NFR-09, FR-BI-22 |
| UC-54: List an Application's Credentials | FR-AP-12, FR-BI-22 |
| UC-55: Revoke an Application Credential | FR-AP-12, FR-AP-16, NFR-09, FR-BI-22 |
| UC-56: Obtain an Application Token | FR-AP-13, FR-AP-14, NFR-09, FR-BI-22 |
| UC-57: Check an Application Token | FR-AP-15, FR-AP-16, FR-BI-22 |
| UC-58: Withdraw a Scope Owner Invitation | FR-SC-15, NFR-09, FR-BI-22 |
| UC-59: List My Scope Invitations | FR-SC-16 |
| UC-60: Accept a Scope Owner Invitation | FR-SC-17, FR-SC-18, NFR-09, NFR-24, FR-BI-22 |
| UC-61: Decline a Scope Owner Invitation | FR-SC-17, NFR-09, NFR-24 |
| UC-62: Set a Scope's Registration Mode | FR-SR-01, FR-SR-02, FR-RI-01 through FR-RI-05, NFR-09, FR-BI-22 |
| UC-63: Set Heimdall's Registration Mode | FR-RI-05, FR-RI-06, NFR-09 |
| UC-64: Send Registration Invitations | FR-RI-02, FR-RI-08, FR-RI-09, FR-RI-12 through FR-RI-15, FR-SR-10, FR-SR-16, FR-SR-17, NFR-09, NFR-22, FR-RI-25 through FR-RI-28, FR-AP-18, FR-BI-22 |
| UC-65: List Registration Invitations | FR-RI-16, FR-RI-26, FR-RI-27, FR-AP-18, FR-BI-22 |
| UC-66: Revoke a Registration Invitation | FR-RI-17, FR-AP-18, NFR-09, NFR-27, FR-BI-22 |
| UC-67: Check an Invitation Code | FR-RI-09, FR-RI-18, FR-RI-19, FR-RI-25 |
| UC-68: Register by Invitation | FR-RI-09 through FR-RI-11, FR-RI-20, FR-RI-21, FR-SR-03, NFR-23, NFR-27, FR-BI-05, FR-RI-25 |
| UC-69: Register as a System Admin by Invitation | FR-RI-06, FR-RI-09 through FR-RI-11, FR-RI-21, FR-RI-22, FR-PE-09, NFR-23, NFR-27, FR-RI-25 |
| UC-70: Join the Waiting List | FR-WL-01, FR-WL-02, FR-WL-03, NFR-09, NFR-27 |
| UC-71: Confirm a Waiting-List Address / Leave the List | FR-WL-04, FR-WL-05, NFR-09 |
| UC-72: List the Waiting List | FR-WL-06 |
| UC-73: Remove a Waiting-List Entry | FR-WL-07, NFR-09 |
| UC-74: Register as a Customer by Invitation | FR-BI-03, FR-RI-09 through FR-RI-11, FR-RI-25, NFR-23, NFR-27 |
| UC-75: View My Customer Account | FR-BI-01, FR-BI-02, FR-BI-10, FR-BI-14, FR-BI-22 |
| UC-76: Start a Checkout | FR-BI-13, FR-BI-14, FR-BI-19, NFR-09 |
| UC-77: Change Plan | FR-BI-13, FR-BI-15, FR-BI-19, NFR-09 |
| UC-78: Open the Billing Portal | FR-BI-16, FR-BI-19, NFR-09 |
| UC-79: Receive a Payment Provider Event | FR-BI-17, FR-BI-19, NFR-09, FR-BI-21, FR-BI-24 |
| UC-80: Grant a Complimentary Plan | FR-BI-09, NFR-09, FR-BI-20, FR-BI-24 |
| UC-81: List Customer Accounts | FR-BI-10, FR-BI-02, FR-BI-25 |
| UC-82: Move a Scope to Another Customer Account | FR-BI-11, NFR-09 |
| UC-83: Allow an Application to Send Registration Invitations | FR-AP-17, FR-AP-18, FR-RI-27, NFR-09, FR-BI-22 |
| UC-84: Forget a Pending Checkout | FR-BI-25, FR-BI-14, FR-BI-19, NFR-09 |

---

## 4. State Diagrams

### 4.1 Person Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Created: UC-06 Create Person
    Created --> Active: UC-14 Email Verified
    Created --> LogicallyDeleted: UC-09 Logical Delete
    Active --> LogicallyDeleted: UC-09 Logical Delete
    Active --> Active: UC-08 Update Person
    LogicallyDeleted --> Active: Restore (set IsDeleted = false)
    LogicallyDeleted --> [*]: UC-10 Hard Delete
    Active --> [*]: UC-10 Hard Delete
    Created --> [*]: UC-10 Hard Delete
```

### 4.2 Scope Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Active: UC-01 Create Scope
    Active --> Active: UC-03 Update Scope
    Active --> LogicallyDeleted: UC-04 Logical Delete
    LogicallyDeleted --> Active: Restore (set IsDeleted = false)
    LogicallyDeleted --> [*]: UC-05 Hard Delete
    Active --> [*]: UC-05 Hard Delete
```

Note: Ownership (`SCOPE_OWNER` rows, added/removed via UC-21/UC-22) can change at any time while a scope is `Active`, independently of this lifecycle.

### 4.3 Application Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Active: UC-16 Create Application
    Active --> Active: UC-18 Update Application
    Active --> LogicallyDeleted: UC-19 Logical Delete
    LogicallyDeleted --> Active: Restore (set IsDeleted = false)
    LogicallyDeleted --> [*]: UC-20 Hard Delete
    Active --> [*]: UC-20 Hard Delete
```

### 4.4 Google User Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Active: UC-25 Sign Up via Google (first sign-in)
    Active --> Active: UC-25 Sign In via Google (subsequent sign-ins)
    Active --> LogicallyDeleted: UC-28 Logical Delete
    LogicallyDeleted --> Active: Restore (set IsDeleted = false)
    LogicallyDeleted --> [*]: UC-29 Hard Delete
    Active --> [*]: UC-29 Hard Delete
```

Note: A Google User has no `Created`/unverified-email intermediate state — Google has already verified the account before the ID token is issued, so the record is `Active` immediately upon sign-up.

### 4.5 Scope Permission Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Active: UC-31 Create Scope Permission
    Active --> Active: UC-33 Update Scope Permission
    Active --> LogicallyDeleted: UC-34 Logical Delete
    LogicallyDeleted --> Active: Restore (set IsDeleted = false)
    LogicallyDeleted --> [*]: UC-35 Hard Delete
    Active --> [*]: UC-35 Hard Delete
```

Note: Logically deleting a scope (UC-04) does **not** cascade to its scope permissions — they keep whatever `IsDeleted` state they had. They become unreachable through the listing endpoint (which gates on the scope's deletion) and are excluded from the JWT-claim fold at login, but are not purged; a restored scope recovers its permission set unchanged. Hard-deleting a scope (UC-05) does purge its scope permissions, via the `scope_permission → scope` foreign key's `ON DELETE CASCADE`.

### 4.6 Two-Factor Authentication Lifecycle

```mermaid
stateDiagram-v2
    [*] --> Pending: UC-36 Enable (Initiate)
    Pending --> Pending: UC-36 Re-initiate (change method selection)
    Pending --> Active: UC-37 Confirm Setup
    Active --> Active: UC-40 Regenerate Recovery Codes
    Pending --> [*]: UC-39 Disable (n/a — nothing to disable until Active)
    Active --> [*]: UC-39 Disable
```

Note: There is no `Pending → [*]` transition through UC-39 in practice — UC-39's precondition requires `IsActive = true`, so an abandoned `Pending` configuration is only ever replaced (UC-36 re-initiation) or superseded by hard-deleting the person (UC-10), never explicitly disabled. UC-38 (Verify Second Factor) does not appear on this diagram — it acts on a login attempt, not on the two-factor configuration's own state.
