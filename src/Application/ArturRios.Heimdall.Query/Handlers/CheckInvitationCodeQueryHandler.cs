using ArturRios.Data.Relational.Core.Interfaces;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="CheckInvitationCodeQuery" /> (UC-67, FR-RI-18): whether a code would be accepted for the
///     named target now. It reads and never writes, so it charges no wrong-address attempt, and every cause of
///     refusal answers alike — <c>valid: false</c> and nothing else — so the answer discloses nothing about an
///     invitation, its address or its target.
/// </summary>
public class CheckInvitationCodeQueryHandler(
    IAsyncReadOnlyRepository<RegistrationInvitation, long> invitationReader,
    IAsyncReadOnlyRepository<Scope, long> scopeReader,
    IAsyncReadOnlyRepository<SystemSettings, long> settingsReader)
    : IQueryHandlerAsync<CheckInvitationCodeQuery, InvitationCodeCheckOutput>
{
    public async Task<DataOutput<InvitationCodeCheckOutput?>> HandleAsync(
        CheckInvitationCodeQuery query, CancellationToken cancellationToken = default)
    {

        // FR-RI-09: anything that is not a code never reaches the database.
        var hash = InvitationCode.HashOf(query.Code);

        if (hash is null)
        {
            return Invalid();
        }

        // FR-RI-25: a code is valid only for the kind the page asks about.
        if (ExpectedKind(query) is not { } kind)
        {
            return Invalid();
        }

        var now = DateTime.UtcNow;
        var invitation = await invitationReader.Query()
            .Where(RegistrationInvitation.OpenAt(now))
            .FirstOrDefaultAsync(x => x.CodeHash == hash, cancellationToken);

        if (invitation is null || invitation.Kind != kind)
        {
            return Invalid();
        }

        RegistrationModes mode;

        if (query.ScopeId is { } scopeId)
        {
            // The code is for the named scope, and the scope is live.
            var scope = await scopeReader.Query()
                .FirstOrDefaultAsync(x => x.PublicId == scopeId && !x.IsDeleted, cancellationToken);

            if (scope is null || invitation.ScopeId != scope.Id)
            {
                return Invalid();
            }

            mode = scope.RegistrationMode;
        }
        else
        {
            // No scope names Heimdall, whose codes have none.
            if (invitation.ScopeId is not null)
            {
                return Invalid();
            }

            var settings = await settingsReader.Query()
                               .FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId, cancellationToken)
                           ?? throw new InvalidOperationException("The system settings row is missing.");

            mode = settings.RegistrationMode;
        }

        return mode.AcceptsInvitations()
            ? DataOutput<InvitationCodeCheckOutput?>.New.WithData(
                new InvitationCodeCheckOutput { Valid = true, ExpiresAt = invitation.ExpiresAt })
            : Invalid();
    }

    /// <summary>
    ///     The kind <paramref name="query" /> checks for: a scope's codes are <c>ScopeUser</c>, and a Heimdall check is a
    ///     System Admin's unless it names <c>customer</c>; <c>null</c> for a kind that does not fit the target.
    /// </summary>
    private static RegistrationInvitationKinds? ExpectedKind(CheckInvitationCodeQuery query) =>
        (query.ScopeId, query.Kind?.Trim().ToLowerInvariant()) switch
        {
            (not null, null or "scopeuser") => RegistrationInvitationKinds.ScopeUser,
            (null, null or "systemadmin") => RegistrationInvitationKinds.SystemAdmin,
            (null, "customer") => RegistrationInvitationKinds.Customer,
            _ => null
        };

    private static DataOutput<InvitationCodeCheckOutput?> Invalid() =>
        DataOutput<InvitationCodeCheckOutput?>.New.WithData(new InvitationCodeCheckOutput { Valid = false });
}
