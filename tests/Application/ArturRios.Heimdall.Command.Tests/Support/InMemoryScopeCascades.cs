using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>
///     <see cref="IScopeCascades" /> over the fake repositories a test's handler reads, applying each
///     statement's condition and write to the instances they hold, as the database applies them to the rows.
///     That the statements are set-based, batched and never load a member is the functional suite's to show
///     (<c>ScopeDeleteCascadeTests</c>), as are the rows the fakes don't hold — tokens, two-factor rows,
///     invitations, pending registrations — and the order they are written in (<c>LockOrderTests</c>).
/// </summary>
public sealed class InMemoryScopeCascades(
    IAsyncRepository<Person, long> persons,
    IAsyncRepository<GoogleUser, long> googleUsers,
    IAsyncRepository<Application, long> applications) : IScopeCascades
{
    /// <summary>
    ///     The persons each <see cref="DeletePersonDependentsAsync" /> call was given, and whether they were all
    ///     still stored when it was made: their dependents go before them (#260).
    /// </summary>
    public List<(IReadOnlyCollection<long> PersonIds, bool PersonsStillStored)> DependentsDeletions { get; } = [];

    public Task MarkMembersDeletedAsync(long scopeId, DateTime at)
    {
        const int administrative = (int)DeletionKinds.Administrative;
        _written = true;

        foreach (var application in applications.Query().Where(x => x.ScopeId == scopeId && !x.IsDeleted))
        {
            application.IsDeleted = true;
            application.UpdatedAt = at;
        }

        foreach (var googleUser in googleUsers.Query().Where(x => x.ScopeId == scopeId && !x.IsDeleted))
        {
            googleUser.IsDeleted = true;
            googleUser.DeletedAt = at;
            googleUser.DeletionKind = administrative;
            googleUser.UpdatedAt = at;
        }

        foreach (var person in persons.Query().Where(x => !x.IsDeleted && x.ScopeMembership != null && x.ScopeMembership.ScopeId == scopeId))
        {
            person.IsDeleted = true;
            person.DeletedAt = at;
            person.DeletionKind = administrative;
            person.UpdatedAt = at;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    ///     What each <see cref="LockInvitationsAsync" /> call was asked to lock the invitations of, and whether it
    ///     was made before any write through this fake: the invitations are locked first. Nothing is locked: the
    ///     fakes hold no invitation.
    /// </summary>
    public List<InvitationLock> InvitationLocks { get; } = [];

    private bool _written;

    public sealed record InvitationLock(
        IReadOnlyCollection<long> ScopeIds, IReadOnlyCollection<long> PersonIds,
        IReadOnlyCollection<long> ApplicationIds, bool BeforeAnyWrite);

    public Task LockInvitationsAsync(
        IReadOnlyCollection<long> scopeIds, IReadOnlyCollection<long> personIds,
        IReadOnlyCollection<long> applicationIds)
    {
        InvitationLocks.Add(new InvitationLock(scopeIds, personIds, applicationIds, !_written));

        return Task.CompletedTask;
    }

    public async Task DeleteMembersAsync(ScopeMemberIds members)
    {
        _written = true;
        await applications.DeleteRangeAsync(members.ApplicationIds);
        await DeletePersonDependentsAsync(members.PersonIds);
        await googleUsers.DeleteRangeAsync(members.GoogleUserIds);
        await persons.DeleteRangeAsync(members.PersonIds);
    }

    /// <summary>
    ///     The applications named as senders, with whether each was still stored when the call was made. Nothing
    ///     else: the fakes hold no registration invitation.
    /// </summary>
    public List<(long ApplicationId, bool StillStored)> ForgottenSenders { get; } = [];

    public async Task ForgetSentInvitationsAsync(
        IReadOnlyCollection<long> personIds, IReadOnlyCollection<long> applicationIds)
    {
        _written = true;
        var stored = (await applications.GetAllAsync()).Data!.Select(application => application.Id).ToHashSet();

        ForgottenSenders.AddRange(applicationIds.Select(id => (id, stored.Contains(id))));
    }

    public async Task DeletePersonDependentsAsync(IReadOnlyCollection<long> personIds)
    {
        _written = true;
        var stored = persons.Query().Count(x => personIds.Contains(x.Id));
        DependentsDeletions.Add((personIds, stored == personIds.Count));

        // Of what hangs off a person, the fakes hold the applications alone.
        var owned = applications.Query().Where(x => personIds.Contains(x.OwnerId)).Select(x => x.Id).ToList();

        if (owned.Count > 0)
        {
            await applications.DeleteRangeAsync(owned);
        }
    }
}
