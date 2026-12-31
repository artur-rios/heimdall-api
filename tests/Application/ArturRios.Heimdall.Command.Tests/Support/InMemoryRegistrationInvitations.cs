using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Domain.Persistence;
using ArturRios.Util.Test.Mock;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>
///     <see cref="IRegistrationInvitations" /> over the instances a fake repository holds — the ones a handler
///     reads — applying each method's condition in memory as <c>RegistrationInvitations</c> applies it in
///     PostgreSQL. A real race is the functional tests' subject.
/// </summary>
/// <remarks>
///     Openness is the entity's own expression, <see cref="RegistrationInvitation.OpenAt" />, compiled, so this
///     double and the PostgreSQL writes cannot drift apart on it. The persons and Google Users, when given, are
///     how forgetting an identity finds the public id an invitation names it by, as the PostgreSQL join does.
/// </remarks>
public sealed class InMemoryRegistrationInvitations(
    AsyncFakeRepository<RegistrationInvitation, long> invitations,
    AsyncFakeRepository<Person, long>? persons = null,
    AsyncFakeRepository<GoogleUser, long>? googleUsers = null)
    : IRegistrationInvitations
{
    public async Task<RegistrationInvitation> OpenAsync(
        long? scopeId, string email, string codeHash, long? invitedByPersonId, DateTime now, DateTime expiresAt,
        RegistrationInvitationKinds kind, long? complimentaryPlanId = null, DateTime? complimentaryUntil = null,
        long? invitedByApplicationId = null,
        RegistrationInvitationDeliveries delivery = RegistrationInvitationDeliveries.Email)
    {
        var address = email.ToLowerInvariant();

        foreach (var earlier in invitations.Query()
                     .Where(x => x.ScopeId == scopeId && x.Email.ToLower() == address &&
                                 x.UsedAt == null && x.RevokedAt == null)
                     .ToList())
        {
            earlier.RevokedAt = now;
        }

        var invitation = new RegistrationInvitation
        {
            PublicId = Guid.NewGuid(),
            ScopeId = scopeId,
            Kind = kind,
            ComplimentaryPlanId = complimentaryPlanId,
            ComplimentaryUntil = complimentaryUntil,
            Email = email,
            CodeHash = codeHash,
            InvitedByPersonId = invitedByPersonId,
            InvitedByApplicationId = invitedByApplicationId,
            Delivery = delivery,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };

        await invitations.CreateAsync(invitation);

        return invitation;
    }

    public Task<RegistrationInvitation?> FindByHashAsync(string codeHash) =>
        Task.FromResult(invitations.Query().FirstOrDefault(x => x.CodeHash == codeHash));

    public Task<bool> TryRevokeAsync(RegistrationInvitation invitation, DateTime now)
    {
        if (!OpenAt(now)(invitation))
        {
            return Task.FromResult(false);
        }

        invitation.RevokedAt = now;

        return Task.FromResult(true);
    }

    public Task<bool> TryChargeWrongAddressAsync(RegistrationInvitation invitation, DateTime now)
    {
        if (!OpenAt(now)(invitation))
        {
            return Task.FromResult(false);
        }

        invitation.FailedAttempts++;

        return Task.FromResult(true);
    }

    /// <summary>The invitations <see cref="LockAsync" /> was called for, in order.</summary>
    public List<RegistrationInvitation> Locked { get; } = [];

    public Task LockAsync(RegistrationInvitation invitation)
    {
        Locked.Add(invitation);

        return Task.CompletedTask;
    }

    public Task<bool> TrySpendAsync(
        RegistrationInvitation invitation, string email, DateTime now, Guid? personPublicId, Guid? googleUserPublicId)
    {
        if (!OpenAt(now)(invitation) ||
            !string.Equals(invitation.Email, email, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(false);
        }

        invitation.UsedAt = now;
        invitation.RegisteredPersonPublicId = personPublicId;
        invitation.RegisteredGoogleUserPublicId = googleUserPublicId;

        return Task.FromResult(true);
    }

    public Task ForgetPersonsAsync(IReadOnlyCollection<long> personIds)
    {
        foreach (var invitation in invitations.Query().ToList())
        {
            if (invitation.InvitedByPersonId is { } inviterId && personIds.Contains(inviterId))
            {
                invitation.InvitedByPersonId = null;
            }
        }

        var registrants = persons?.Query().Where(person => personIds.Contains(person.Id))
            .Select(person => person.PublicId).ToHashSet() ?? [];

        return DeleteAsync(invitation =>
            invitation.RegisteredPersonPublicId is { } registered && registrants.Contains(registered));
    }

    public Task ForgetGoogleUsersAsync(IReadOnlyCollection<long> googleUserIds)
    {
        var registrants = googleUsers?.Query().Where(googleUser => googleUserIds.Contains(googleUser.Id))
            .Select(googleUser => googleUser.PublicId).ToHashSet() ?? [];

        return DeleteAsync(invitation =>
            invitation.RegisteredGoogleUserPublicId is { } registered && registrants.Contains(registered));
    }

    private async Task DeleteAsync(Func<RegistrationInvitation, bool> registered)
    {
        var doomed = invitations.Query().Where(registered).Select(invitation => invitation.Id).ToList();

        if (doomed.Count > 0)
        {
            await invitations.DeleteRangeAsync(doomed);
        }
    }

    private static Func<RegistrationInvitation, bool> OpenAt(DateTime now) =>
        RegistrationInvitation.OpenAt(now).Compile();
}
