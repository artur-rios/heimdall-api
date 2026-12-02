using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Shape validation for <see cref="CreateAdminCommand" /> (UC-06 path b, AF-06d). Business rules
///     (email uniqueness) are enforced by the handler.
/// </summary>
public class CreateAdminCommandValidator : AbstractValidator<CreateAdminCommand>
{
    public CreateAdminCommandValidator()
    {
        RuleFor(command => command.Name).PersonName();

        RuleFor(command => command.Email).AdministratorEmail();

        RuleFor(command => command.Password).PersonPassword();

        RuleFor(command => command.Role)
            .Must(role => role == (int)Roles.SystemAdmin || role == (int)Roles.ScopeAdmin)
            .WithMessage(PersonMessages.InvalidRole);
    }
}
