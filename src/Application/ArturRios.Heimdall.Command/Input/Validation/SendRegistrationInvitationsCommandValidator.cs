using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Shape validation for <see cref="SendRegistrationInvitationsCommand" /> (UC-64, FR-RI-12): 1 to 50 distinct
///     addresses (AF-64a, AF-64b), and a lifetime within 3600 to 2592000 seconds when one is given (AF-64c),
///     refused rather than clamped. A malformed address does not fail the request: it is answered
///     <c>Invalid</c> on its own (AF-64g).
/// </summary>
public class SendRegistrationInvitationsCommandValidator : AbstractValidator<SendRegistrationInvitationsCommand>
{
    public SendRegistrationInvitationsCommandValidator()
    {
        RuleFor(command => command.DistinctEmails().Count)
            .Cascade(CascadeMode.Stop)
            .GreaterThan(0)
            .WithMessage(RegistrationInvitationMessages.EmailsRequired)
            .LessThanOrEqualTo(SendRegistrationInvitationsCommand.MaxEmails)
            .WithMessage(RegistrationInvitationMessages.TooManyEmails)
            .OverridePropertyName(nameof(SendRegistrationInvitationsCommand.Emails));

        RuleFor(command => command.LifetimeInSeconds)
            .InclusiveBetween(
                SendRegistrationInvitationsCommand.MinLifetimeInSeconds,
                SendRegistrationInvitationsCommand.MaxLifetimeInSeconds)
            .When(command => command.LifetimeInSeconds is not null)
            .WithMessage(RegistrationInvitationMessages.LifetimeOutOfRange);
    }
}
