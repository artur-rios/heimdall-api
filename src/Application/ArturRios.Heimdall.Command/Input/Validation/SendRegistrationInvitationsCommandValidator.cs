using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Time;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Shape validation for <see cref="SendRegistrationInvitationsCommand" /> (UC-64, FR-RI-12): 1 to 50 distinct
///     addresses (AF-64a, AF-64b), and a lifetime within 3600 to 2592000 seconds when one is given (AF-64c),
///     refused rather than clamped; the kind and the free plan (AF-64l to AF-64p). A malformed address does not fail the request: it is answered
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

        // FR-RI-25, AF-64l to AF-64p: a Heimdall send names its kind and a scope's never does; only a customer
        // invitation carries a free plan, a seeded one, ending in the future if it ends.
        // FR-RI-27 (AF-64u, AF-64t): a delivery it knows, and the codes only for an application.
        RuleFor(command => command.TargetDelivery())
            .NotNull()
            .WithMessage(RegistrationInvitationMessages.DeliveryUnknown)
            .Must(delivery => delivery != RegistrationInvitationDeliveries.Caller)
            .When(command => command.ActingApplication is null, ApplyConditionTo.CurrentValidator)
            .WithMessage(RegistrationInvitationMessages.CallerDeliveryForApplicationsOnly);

        RuleFor(command => command.Kind)
            .Must(kind => kind is null)
            .When(command => command.ScopeId is not null)
            .WithMessage(RegistrationInvitationMessages.KindNotAllowed);

        RuleFor(command => command.TargetKind())
            .NotNull()
            .When(command => command.ScopeId is null)
            .WithMessage(RegistrationInvitationMessages.KindRequired)
            .OverridePropertyName(nameof(SendRegistrationInvitationsCommand.Kind));

        RuleFor(command => command.ComplimentaryPlan)
            .Cascade(CascadeMode.Stop)
            .Must((command, plan) => plan is null && command.ComplimentaryUntil is null ||
                                     plan is not null &&
                                     command.TargetKind() == RegistrationInvitationKinds.Customer)
            .WithMessage(RegistrationInvitationMessages.ComplimentaryNotAllowed)
            .Must(plan => plan is null || Plan.SeededIds.ContainsKey(plan.Trim()))
            .WithMessage(RegistrationInvitationMessages.PlanUnknown)
            .When(command => command.TargetKind() is not null);

        RuleFor(command => command.ComplimentaryUntil)
            .Must(until => until is { } value && UtcInstant.Of(value) > DateTime.UtcNow)
            .When(command => command.ComplimentaryUntil is not null && command.ComplimentaryPlan is not null &&
                             command.TargetKind() == RegistrationInvitationKinds.Customer)
            .WithMessage(RegistrationInvitationMessages.ComplimentaryUntilInPast);

        RuleFor(command => command.LifetimeInSeconds)
            .InclusiveBetween(
                SendRegistrationInvitationsCommand.MinLifetimeInSeconds,
                SendRegistrationInvitationsCommand.MaxLifetimeInSeconds)
            .When(command => command.LifetimeInSeconds is not null)
            .WithMessage(RegistrationInvitationMessages.LifetimeOutOfRange);
    }
}
