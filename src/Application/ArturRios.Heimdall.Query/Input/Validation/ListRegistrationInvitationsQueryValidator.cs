using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Query.Input.Validation;

/// <summary>Input validation for <see cref="ListRegistrationInvitationsQuery" /> (UC-65, NFR-10): the page bounds and a known status.</summary>
public class ListRegistrationInvitationsQueryValidator : PaginatedQueryValidator<ListRegistrationInvitationsQuery>
{
    public ListRegistrationInvitationsQueryValidator()
    {
        // AF-65c: a number that names no status is as malformed as a word that does not.
        RuleFor(query => query.Status)
            .IsInEnum()
            .When(query => query.Status is not null)
            .WithMessage(RequestMessages.Malformed);
    }
}
