using FluentValidation;

namespace ArturRios.Heimdall.Command.Input.Validation;

/// <summary>
///     Shape validation for <see cref="RegisterCustomerCommand" /> (UC-74 AF-74d): UC-06 path b's name, email and
///     password rules, as <see cref="RegisterAdminCommandValidator" /> applies them. The invitation code is the
///     handler's: a missing or malformed one answers as any other invalid code (AF-74b).
/// </summary>
public class RegisterCustomerCommandValidator : AbstractValidator<RegisterCustomerCommand>
{
    public RegisterCustomerCommandValidator()
    {
        RuleFor(command => command.Name).PersonName();
        RuleFor(command => command.Email).AdministratorEmail();
        RuleFor(command => command.Password).PersonPassword();
    }
}
