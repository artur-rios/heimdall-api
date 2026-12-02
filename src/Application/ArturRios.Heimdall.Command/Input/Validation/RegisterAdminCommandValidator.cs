using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Shape validation for <see cref="RegisterAdminCommand" /> (UC-69 AF-69d): UC-06 path b's name, email and
///     password rules, through the same <see cref="PersonFieldRules" /> <see cref="CreateAdminCommandValidator" />
///     applies. The invitation code is not checked here: a missing or malformed one answers as any other invalid
///     code (AF-69b), so it is the handler's.
/// </summary>
public class RegisterAdminCommandValidator : AbstractValidator<RegisterAdminCommand>
{
    public RegisterAdminCommandValidator()
    {
        RuleFor(command => command.Name).PersonName();
        RuleFor(command => command.Email).AdministratorEmail();
        RuleFor(command => command.Password).PersonPassword();
    }
}
