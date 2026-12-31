using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>What <see cref="ScopePurge.PurgeAsync" /> removed, or the errors that stopped it.</summary>
public sealed record ScopePurgeResult(int UserCount, int GoogleUserCount, int ApplicationCount, IReadOnlyList<string> Errors);

/// <summary>
///     UC-05 steps 3-6 for one scope: its members tombstoned (NFR-21) and deleted with what references them and
///     the scope (<see cref="IScopeCascades.DeleteMembersAsync" />), then the scope itself, whose ON DELETE CASCADE
///     foreign keys clear the owner, membership and permission rows. Shared by UC-05 and by the cascade of a
///     customer's deletion to the scopes they alone own. Runs inside the caller's transaction, under its lock.
/// </summary>
public static class ScopePurge
{
    public static async Task<ScopePurgeResult> PurgeAsync(
        Scope scope,
        IAsyncRepository<Scope, long> scopeWriter,
        IAsyncReadOnlyRepository<Person, long> personReader,
        IAsyncReadOnlyRepository<GoogleUser, long> googleUserReader,
        IAsyncReadOnlyRepository<Application, long> applicationReader,
        IErasedSubjects erasedSubjects,
        IScopeCascades scopeCascades,
        CancellationToken cancellationToken = default)
    {
        // The scope's members, regardless of individual deletion state. Only the ids are read (#204).
        var users = await personReader.Query()
            .Where(p => p.ScopeMembership != null && p.ScopeMembership.ScopeId == scope.Id)
            .Select(p => new { p.Id, p.PublicId })
            .ToListAsync(cancellationToken);
        var googleUsers = await googleUserReader.Query()
            .Where(g => g.ScopeId == scope.Id)
            .Select(g => new { g.Id, g.PublicId })
            .ToListAsync(cancellationToken);
        var applicationIds = await applicationReader.Query()
            .Where(a => a.ScopeId == scope.Id)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);

        // Step 3 (NFR-21, #195): tombstone exactly the persons and Google Users step 4 removes, before any of it
        // happens. Owners are not members and are not removed, so they are not tombstoned.
        var erased = users
            .Select(user => new ErasedSubject
            {
                Id = user.PublicId,
                Kind = (int)ErasedSubjectKinds.Person,
                CreatedAt = DateTime.UtcNow
            })
            .Concat(googleUsers.Select(googleUser => new ErasedSubject
            {
                Id = googleUser.PublicId,
                Kind = (int)ErasedSubjectKinds.GoogleUser,
                CreatedAt = DateTime.UtcNow
            }))
            .ToList();

        if (erased.Count > 0)
        {
            await erasedSubjects.RecordAsync(erased);
        }

        // Step 4: everything that goes before the scope's own row, in the one order every write takes these rows
        // in (IScopeCascades, #260): what references a row is deleted before it, in batches, so the foreign keys
        // find nothing left to cascade to and no request holding one of those rows waits on this one in a circle.
        await scopeCascades.DeleteMembersAsync(new ScopeMemberIds(
            scope.Id,
            applicationIds,
            [.. googleUsers.Select(googleUser => googleUser.Id)],
            [.. users.Select(user => user.Id)]));

        // Steps 5-6: the scope. Owner person records are untouched.
        var scopeDelete = await scopeWriter.DeleteAsync(scope, cancellationToken);

        return new ScopePurgeResult(users.Count, googleUsers.Count, applicationIds.Count,
            scopeDelete.Success ? [] : [.. scopeDelete.Errors]);
    }
}
