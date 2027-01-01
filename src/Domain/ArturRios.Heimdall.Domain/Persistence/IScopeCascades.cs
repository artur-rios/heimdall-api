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
///             invitation included;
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
///         The invitations are <b>not</b> in the order of ids. The statements here that write several
///         registration invitations or scope owner invitations, and those of an anonymisation
///         (<see cref="IRegistrationInvitations" />, <see cref="IScopeOwnerInvitations" />), follow the table,
///         and a transaction that runs two of them takes its rows in two passes: a person's hard delete
///         removes the owner invitations sent to them and then, through the foreign key of the person's row,
///         clears their name from the ones they sent; an anonymisation voids and then clears in the same way.
///         A scope's hard delete that reaches the same invitations between the two passes, in the table's
///         order, can be left waiting for the other while the other waits for it, where no scope's lock is
///         common to both. A request PostgreSQL ends there is answered as NFR-33 says.
///     </para>
///     <para>
///         <b>An insert counts as a write of the row it references.</b> Its foreign key check takes a key-share
///         lock on the person, application or scope named, which a delete of that row waits for. So a
///         transaction writes the existing rows it needs first and inserts after: a confirmation claims its
///         pending registration, an acceptance ends its invitation and a redemption locks its invitation
///         (<see cref="IRegistrationInvitations.LockAsync" />) before any of them inserts a row into the scope.
///         One that creates a <c>User</c> or a Google User takes the scope's lock before all of that
///         (<see cref="IInvariantLocks" />, #384, #391), where this order puts it: the scope's deletion reads its
///         members under that lock, and must find the new one or run before it. A customer's new scope takes
///         its account's lock before its insert for the same reason (#393): the writers that decide on an
///         account's holder or scopes hold that lock, and the insert's key-share lock only waits for them.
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
///         holding one code each.
///     </para>
///     <para>
///         <b>Where the order starts again.</b> A deletion that takes the scopes a person alone owns with it
///         runs the list once for each scope and once for the person: the scopes and then the person in a
///         hard delete (UC-10) and the erasure's completion, the person's own row and then the scopes in a
///         logical one (UC-09, UC-42). Nothing crosses those runs: the transaction has held the lock of each of
///         those scopes since its start, and no other transaction writes a row of such a scope and then its
///         owner's row without holding that lock or the System Admin set.
///     </para>
/// </remarks>
public interface IScopeCascades
{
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
    ///     before they are deleted (#392). The caller deletes the scope's row next.
    /// </summary>
    Task DeleteMembersAsync(ScopeMemberIds members);

    /// <summary>
    ///     Before a person or an application is hard-deleted (UC-05, UC-10, UC-20): clears the persons
    ///     <paramref name="personIds" />, the applications they own and the applications
    ///     <paramref name="applicationIds" /> as the sender of every registration invitation — what the
    ///     invitations' foreign keys (<c>ON DELETE SET NULL</c>) would do once the person's or application's row
    ///     is locked, while the issue of a new code to the same address holds the earlier invitation and waits
    ///     to name its sender.
    /// </summary>
    Task ForgetSentInvitationsAsync(IReadOnlyCollection<long> personIds, IReadOnlyCollection<long> applicationIds);

    /// <summary>
    ///     UC-10 step 6, and UC-05 step 4 for each member: permanently deletes what hangs off the persons
    ///     <paramref name="personIds" />, in the write order above — the applications they own, their password
    ///     reset and email verification tokens, their two-factor configuration and the owner invitations naming
    ///     them as invitee — so the delete of the persons themselves, which the caller makes next, finds no
    ///     foreign key left to cascade to a row another request may hold. The tokens of each kind are locked in
    ///     ascending id order before they are deleted (#383). A row the caller has already removed costs a
    ///     statement that finds nothing.
    /// </summary>
    Task DeletePersonDependentsAsync(IReadOnlyCollection<long> personIds);
}
