using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Command.Services;

/// <summary>
///     Why <c>IAtomicWrites.TrySetRegistrationModeAsync</c> refused a scope's mode, for UC-62 and the
///     self-registration toggle (FR-SR-02) alike.
/// </summary>
/// <remarks>
///     The write is one conditional statement — the scope not deleted and, to close it, Google sign-in off — so
///     a deletion or a Google switch landing after the handler's own read is caught by it. Its answer is only
///     that a condition failed; the scope is read again to tell which. A scope gone answers AF-62b, and a live
///     one asked to close answers AF-62d (FR-RI-03). Any other mode has no condition but the deletion.
/// </remarks>
public static class RegistrationModeRefusal
{
    public static async Task<string> ReasonAsync(
        IAsyncReadOnlyRepository<Scope, long> scopeReader, Guid scopeId, RegistrationModes requested,
        CancellationToken cancellationToken)
    {
        var stillLive = await scopeReader.Query()
            .AnyAsync(x => x.PublicId == scopeId && !x.IsDeleted, cancellationToken);

        return stillLive && requested == RegistrationModes.Closed
            ? ScopeMessages.CloseRequiresGoogleSignInOff
            : ScopeMessages.ScopeNotFound;
    }
}
