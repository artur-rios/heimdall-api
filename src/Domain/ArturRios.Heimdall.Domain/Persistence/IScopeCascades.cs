namespace ArturRios.Heimdall.Domain.Persistence;

/// <summary>The scope a hard delete removes and the members it takes with it, by internal id (UC-05 step 4).</summary>
public sealed record ScopeMemberIds(
    long ScopeId,
    IReadOnlyCollection<long> ApplicationIds,
    IReadOnlyCollection<long> GoogleUserIds,
    IReadOnlyCollection<long> PersonIds);

/// <summary>
///     The writes a scope's deletion cascades to its members (UC-04, UC-05) and a person's hard deletion to what
///     hangs off them (UC-10), as set-based statements that never load a member, run inside the caller's
///     <see cref="IWriteTransaction" /> (#204), in the one order every such write takes its rows in (#260).
/// </summary>
/// <remarks>
///     <para>
///         Loading every member to change a flag on each meant a tenant's whole membership — password hashes
///         included — tracked in memory inside one request, growing with the tenant. A statement per kind
///         of member keeps the request's memory flat, whatever the scope's size. The statements bypass the
///         change tracker and so write every column the tracked saves used to — the deletion's time and
///         kind, and <c>UpdatedAt</c> — themselves.
///     </para>
///     <para>
///         <b>The write order, for every transaction that writes more than one of these rows</b> (#260). A row
///         lock is taken when a statement writes the row and held until the transaction ends, so two
///         transactions that write the same two rows in opposite orders can each hold one and wait for the
///         other: PostgreSQL ends one of them with <c>40P01</c>. After the locks of
///         <see cref="IInvariantLocks" /> — scope rows, the System Admin set, customer accounts — a transaction
///         therefore writes dependents first, each row before the row it references:
///     </para>
///     <list type="number">
///         <item>
///             a scope's pending registrations, then registration invitations, the sender's name on an
///             invitation included (locked before the list starts, as the owner invitations are: below);
///         </item>
///         <item>applications (their credentials go with them, by their foreign key);</item>
///         <item>password reset tokens, then email verification tokens;</item>
///         <item>
///             the two-factor configuration (its email and recovery codes go with it, by their foreign keys);
///         </item>
///         <item>scope owner invitations;</item>
///         <item>Google Users;</item>
///         <item>persons (their <c>SCOPE_USER</c> and <c>SCOPE_OWNER</c> rows go with or after them);</item>
///         <item>the scope's own row, when it is deleted.</item>
///     </list>
///     <para>
///         <b>Several rows of one kind, in ascending id order</b> (#383). The list orders the tables. Within
///         one, a transaction that writes more than one of a person's password reset tokens, or of their email
///         verification tokens, takes them by id. PostgreSQL stores a row wherever the table has room, not in
///         the order of the ids, and a read with no <c>ORDER BY</c> or a set-based statement follows the table,
///         while a save of several rows goes by key. Taken both ways, two of a person's links leave the
///         redemption that retires their other links (UC-13, UC-14) and a hard delete of the person or of their
///         scope each holding one and waiting for the other. So the retirement reads the links by id before it
///         writes them one after another, and <see cref="DeletePersonDependentsAsync" /> locks them by id, in
///         one statement, before the statement that deletes them. The saves that delete several — UC-10's and
///         the anonymisation pass's — go by id as EF Core sends them.
///     </para>
///     <para>
///         A reset (UC-13) retires the person's other reset links in the transaction that spends the one
///         presented and writes the password (#427), so it writes several of them with the person's row in
///         between. It locks every live link of the person by id, in one statement, before it writes any
///         (<see cref="IAtomicWrites.LockLivePasswordResetTokensAsync" />): the link presented is taken at its
///         place among the others, and all of them before the person's row, as the list has them.
///     </para>
///     <para>
///         A scope's pending registrations go the same way (#392). A save deletes several of them by id: the
///         confirmation of one (UC-47), which removes its address's others once its person is created and its
///         transaction, with the scope's lock, has ended. So <see cref="DeleteMembersAsync" /> locks the
///         scope's by id before the statement that deletes them. It is the only statement that takes several
///         of them as the table stores them.
///     </para>
///     <para>
///         <b>The purge is outside the order</b> (#392). The scheduled purge (NFR-19) deletes rows of tables in
///         this list and of tables that only follow their parent: expired links and pending registrations,
///         ended invitations, a configuration's expired email codes, an application's spent credentials. It
///         takes none of them in an order, because it never waits for one: a batch deletes the rows no other
///         transaction holds and leaves the held ones to its next run (<see cref="IPurgeBatches" />). An order
///         is what keeps two transactions that wait from waiting for each other; one that never waits cannot
///         be either of them, whichever way the other takes its rows.
///     </para>
///     <para>
///         <b>The invitations, first and all at once.</b> A transaction that writes more than one
///         registration invitation, or more than one scope owner invitation, locks every one it will write
///         before it writes any row of the list: after the locks of <see cref="IInvariantLocks" />, a table in
///         one statement, in ascending id order (<c>SELECT … ORDER BY id FOR UPDATE</c>), the registration
///         invitations and then the scope owner invitations. <see cref="LockInvitationsAsync" /> is that lock
///         for every hard delete: of a scope (UC-05), of a person and the billed scopes they alone own
///         (UC-10), of an application (UC-20), the anonymisation's of such a person's scopes and the billing
///         pass's of an account's scopes. An anonymisation's own statements take it in
///         <see cref="IScopeOwnerInvitations.ForgetPersonsAsync" />,
///         <see cref="IRegistrationInvitations.ForgetPersonsAsync" /> and
///         <see cref="IRegistrationInvitations.ForgetGoogleUsersAsync" />, each a transaction of its own that
///         writes nothing else. The statements of the list then find their invitations held, in whatever
///         order they scan. A request that writes one invitation — an answer, a withdrawal, a revocation, a
///         redemption, the issue of a code, which revokes at most the address's one earlier invitation —
///         takes that row alone and has no order to keep among them.
///     </para>
///     <para>
///         <b>Why one lock over all of them.</b> An invitation is reached by its scope, by the person it names
///         or who sent it, and by the application that sent it, so a hard delete passes over a table more than
///         once: a scope's invitations and then those its members sent; the owner invitations naming a person
///         and then those they sent, which the foreign key of the person's row clears (<c>ON DELETE SET
///         NULL</c> follows the table and cannot be given an order); and all of that again for each scope
///         that goes with the person. An anonymisation voids and then clears in the same way. A transaction
///         that takes its rows in two passes holds the first pass's while it waits for the second's, each
///         pass in id order or not: a scope's hard delete that reached the same two invitations in between
///         held the second and waited for the first, and no scope's lock is common to the two, since the
///         person's pass spans the scopes of others. So the lock is one statement over the union of the
///         passes, the rows the foreign keys will write included.
///     </para>
///     <para>
///         <b>Why first.</b> The union reaches past what the transaction is deleting at that moment: the
///         invitations of the second scope and of the person are in it while the first scope is deleted.
///         Taken at the invitations' place in the list, it would be asked for by a transaction that already
///         holds the first scope's other rows and has yet to take the applications, links and second factors
///         of the second scope's members or of the person, rows their own hard delete takes before it asks
///         for the same invitations. Taken first, every transaction that writes several invitations waits
///         for one holding nothing but its locks of <see cref="IInvariantLocks" /> and, for the second
///         table, its invitations of the first, which all of them take in that order. None of them can then
///         be waiting for a row another of them holds. A request that holds one invitation asks for no other:
///         it goes on to insert (below), which waits only for a hard delete that is deleting the scope, person
///         or application the new row names, and that hard delete took every invitation it writes before it
///         deleted anything.
///     </para>
///     <para>
///         One of them takes a lock of <see cref="IInvariantLocks" /> after its rows, as it did before the
///         invitations were locked: the billing pass's deletion locks the account's row once it has purged the
///         account's scopes. A transaction that holds that row and not the locks of those scopes, and then
///         asks for one of their invitations, meets it there as it would at any other row of those scopes. The
///         rule above does not reach that.
///     </para>
///     <para>
///         The lock takes the invitations stored when it is taken. One that comes to match later in the
///         transaction — a code issued to the scope or by the person in that instant, an application handed
///         to them — is still written by the statement or the foreign key that reaches it, as the table
///         stores it. A request PostgreSQL ends there is answered as NFR-33 says.
///     </para>
///     <para>
///         <b>An insert counts as a write of the row it references.</b> Its foreign key check takes a key-share
///         lock on the person, application or scope named, which a delete of that row waits for. So a
///         transaction writes the existing rows it needs first and inserts after: a confirmation claims its
///         pending registration, an acceptance ends its invitation and a redemption locks its invitation
///         (<see cref="IRegistrationInvitations.LockAsync" />) before any of them inserts a row into the scope.
///         The replacement of a person's verification links retires the live ones, by id, before it inserts the
///         new one (UC-15, UC-51, #405): the links and then the person, as the person's hard delete takes them.
///         It takes no lock of the person's row first: a link is in the list, deleted before its person, so
///         the parent's row is not where the two meet, as it is for a row that only follows its parent (below).
///         Two replacements of one person's links meet at a lock of their own instead, which each takes before
///         any row and holding nothing (<see cref="IAtomicWrites.LockEmailVerificationLinksAsync" />, #428): no
///         other transaction takes it, so it has no place among the rows to keep.
///         One that creates a <c>User</c> or a Google User takes the scope's lock before all of that
///         (<see cref="IInvariantLocks" />, #384, #391), where this order puts it: the scope's deletion reads its
///         members under that lock, and must find the new one or run before it. A customer's new scope takes
///         its account's lock before its insert for the same reason (#393): the writers that decide on an
///         account's holder or scopes hold that lock, and the insert's key-share lock only waits for them. And
///         the opening of an account for a person takes the System Admin set's lock before its insert (UC-80,
///         #411): the person's deletion reads their accounts under that lock, and must find the new one or run
///         before it, where the insert's key-share lock on the person's row lets a logical deletion by and only
///         waits for a hard one.
///     </para>
///     <para>
///         <b>Why dependents first.</b> A single-use code is all its caller presents, so its redemption starts
///         at the code's own row and then writes the person (UC-13, UC-14). <c>ON DELETE CASCADE</c> and
///         <c>SET NULL</c> run the other way, from the person to the row that names them, after the person's
///         row is locked. So a hard delete writes every such row itself, in this order, before the row it
///         references, and leaves the foreign keys nothing to do: <see cref="DeleteMembersAsync" />,
///         <see cref="ForgetSentInvitationsAsync" /> and <see cref="DeletePersonDependentsAsync" /> are where
///         that is done, and a new table that references a person or a scope gets its statement there, at its
///         place in the list. The foreign keys still act on a row inserted between the two statements — a
///         code issued in that instant — which is what they are left for.
///     </para>
///     <para>
///         <b>Where a parent goes first.</b> A row that only ever follows its parent is not in the list: an
///         application's credentials, a person's join rows, a two-factor configuration's codes. The request
///         that writes such a row with its parent takes the parent's row first, as the parent's delete does:
///         a new credential locks its application, and the confirmation of a second factor locks the
///         configuration (<see cref="IAtomicWrites.LockTwoFactorAuthAsync" />) before it spends the email
///         code (UC-37). So does the regeneration of the recovery codes before it deletes the old set
///         (UC-40, #392): its save takes those codes by id, and the configuration's delete takes them through
///         the foreign key, as the table stores them, so only the configuration's row keeps the two from
///         holding one code each. And so does the reissue of an email code before it retires the outstanding
///         ones, by id, and inserts the new one (UC-11, UC-36, UC-46, #403): the insert's key-share lock on
///         the configuration is one a delete of it holds out, while that delete waits for a code retired.
///     </para>
///     <para>
///         <b>Where the order starts again.</b> A deletion that takes the scopes a person alone owns with it
///         runs the list once for each scope and once for the person: the scopes and then the person in a
///         hard delete (UC-10), the person's own row and then the scopes in a logical one (UC-09, UC-42) and
///         in the erasure's completion, which anonymises the person and hard-deletes the scopes. Nothing
///         crosses those runs: the transaction has held the lock of each of those scopes since its start, and
///         no other transaction writes a row of such a scope and then its owner's row without holding that
///         lock or the System Admin set. The invitations are not left to the runs: a person who owns none of
///         those scopes reaches them, so they are locked once for every run, before the first (above).
///     </para>
/// </remarks>
public interface IScopeCascades
{
    /// <summary>
    ///     Before the first write of a transaction that hard-deletes the scopes <paramref name="scopeIds" />, the
    ///     persons <paramref name="personIds" /> or the applications <paramref name="applicationIds" /> (UC-05,
    ///     UC-10, UC-20, and the passes that do the same): locks every registration invitation and then every
    ///     scope owner invitation those deletions write, each table in one statement, in ascending id order
    ///     (the write order above, "The invitations, first and all at once").
    /// </summary>
    /// <remarks>
    ///     The rows are the union of what <see cref="DeleteMembersAsync" />,
    ///     <see cref="ForgetSentInvitationsAsync" />, <see cref="DeletePersonDependentsAsync" /> and the foreign
    ///     keys of the deleted rows reach: the invitations to the scopes; those the persons, a scope's members,
    ///     the applications, or an application of the scopes or owned by one of those persons sent; and the
    ///     owner invitations naming one of the persons or members as invitee. A transaction that deletes several
    ///     of these — a person and the billed scopes they alone own, every scope billed to an account — asks
    ///     once, for all of them.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     No transaction is open: the locks would end with the statement.
    /// </exception>
    Task LockInvitationsAsync(
        IReadOnlyCollection<long> scopeIds, IReadOnlyCollection<long> personIds,
        IReadOnlyCollection<long> applicationIds);

    /// <summary>
    ///     UC-04 step 4: marks every application, Google User and User (via <c>SCOPE_USER</c>) of the scope
    ///     that is not yet deleted as deleted at <paramref name="at" />, in that order (the write order above), a
    ///     deletion of kind <c>Administrative</c> for the identities (NFR-20). Members already deleted keep the
    ///     time and kind of their own deletion. Scope owners are not touched.
    /// </summary>
    Task MarkMembersDeletedAsync(long scopeId, DateTime at);

    /// <summary>
    ///     UC-05 step 4: permanently deletes everything of the scope that goes before its own row, in the write
    ///     order above — its pending registrations and registration invitations, the applications in
    ///     <paramref name="members" />, what hangs off its persons (<see cref="ForgetSentInvitationsAsync" />,
    ///     <see cref="DeletePersonDependentsAsync" />), its owner invitations, then its Google Users and persons —
    ///     a bounded batch of ids per statement. The pending registrations are locked in ascending id order
    ///     before they are deleted (#392). The caller has locked the invitations
    ///     (<see cref="LockInvitationsAsync" />), and deletes the scope's row next.
    /// </summary>
    Task DeleteMembersAsync(ScopeMemberIds members);

    /// <summary>
    ///     Before a person or an application is hard-deleted (UC-05, UC-10, UC-20): clears the persons
    ///     <paramref name="personIds" />, the applications they own and the applications
    ///     <paramref name="applicationIds" /> as the sender of every registration invitation — what the
    ///     invitations' foreign keys (<c>ON DELETE SET NULL</c>) would do once the person's or application's row
    ///     is locked, while the issue of a new code to the same address holds the earlier invitation and waits
    ///     to name its sender. The caller has locked those invitations (<see cref="LockInvitationsAsync" />).
    /// </summary>
    Task ForgetSentInvitationsAsync(IReadOnlyCollection<long> personIds, IReadOnlyCollection<long> applicationIds);

    /// <summary>
    ///     UC-10 step 6, and UC-05 step 4 for each member: permanently deletes what hangs off the persons
    ///     <paramref name="personIds" />, in the write order above — the applications they own, their password
    ///     reset and email verification tokens, their two-factor configuration and the owner invitations naming
    ///     them as invitee — so the delete of the persons themselves, which the caller makes next, finds no
    ///     foreign key left to cascade to a row another request may hold. The tokens of each kind are locked in
    ///     ascending id order before they are deleted (#383), and the caller has locked the owner invitations
    ///     (<see cref="LockInvitationsAsync" />). A row the caller has already removed costs a statement that
    ///     finds nothing.
    /// </summary>
    Task DeletePersonDependentsAsync(IReadOnlyCollection<long> personIds);
}
