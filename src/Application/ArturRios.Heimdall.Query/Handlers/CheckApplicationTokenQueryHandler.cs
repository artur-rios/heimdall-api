using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Mediator.Query.Interfaces;
using ArturRios.Output;

namespace ArturRios.Heimdall.Query.Handlers;

/// <summary>
///     Handles <see cref="CheckApplicationTokenQuery" /> (UC-57, FR-AP-15/16): validates the token
///     offline, then confirms against the database that its application and scope are live and
///     agree with it, and that the credential it was issued from is still live.
/// </summary>
/// <remarks>
///     This is the documented revocation policy: revoking a credential (UC-55), letting it expire, or
///     deleting the application or its scope takes effect here at once, for tokens already issued as
///     much as for new ones. A consumer re-checks before every sensitive release. Every refusal is
///     <see cref="ApplicationTokenMessages.TokenNotAccepted" />, with no detail.
/// </remarks>
public class CheckApplicationTokenQueryHandler(
    IApplicationTokenValidator validator,
    IApplicationActorChecker applications)
    : IQueryHandlerAsync<CheckApplicationTokenQuery, ApplicationTokenCheckOutput>
{
    public async Task<DataOutput<ApplicationTokenCheckOutput?>> HandleAsync(
        CheckApplicationTokenQuery query, CancellationToken cancellationToken = default)
    {
        var output = DataOutput<ApplicationTokenCheckOutput?>.New;

        var principal = await validator.ValidateAsync(query.Token);

        if (principal is null)
        {
            return output.WithError(ApplicationTokenMessages.TokenNotAccepted);
        }

        // AF-57a, AF-57b: the credential, the application and its scope live and agreeing with the token, and
        // the scope's account not Suspended.
        var application = await applications.FindLiveAsync(principal, cancellationToken);

        return application is null
            ? output.WithError(ApplicationTokenMessages.TokenNotAccepted)
            : output.WithData(new ApplicationTokenCheckOutput
            {
                ApplicationId = application.PublicId,
                Name = application.Name,
                ScopeId = application.ScopePublicId,
                CredentialId = application.CredentialPublicId,
                ExpiresAt = principal.ExpiresAt
            })
                .WithMessage(ApplicationTokenMessages.TokenAccepted);
    }
}
