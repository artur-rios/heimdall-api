using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for RegisterAdminCommandValidator (UC-69 AF-69d): UC-06 path b's name, email and password rules. The
// code is the handler's: a missing one answers as an invalid one (AF-69b), never as a malformed request.
public class RegisterAdminCommandValidatorTests
{
    private static RegisterAdminCommand Valid() => new()
    {
        Name = "Admin",
        Email = "admin@test.local",
        Password = "Str0ngPass!",
        InvitationCode = "ABCD-EFGH-JKMN-PQRS"
    };

    [UnitFact]
    public async Task GivenAValidCommand_WhenValidating_ThenNoErrors()
    {
        // Given / When
        var result = await new RegisterAdminCommandValidator().ValidateAsync(Valid());

        // Then
        Assert.True(result.IsValid);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GivenNoCode_WhenValidating_ThenNoErrors(string? code)
    {
        // Given
        var command = Valid();
        command.InvitationCode = code;

        // When
        var result = await new RegisterAdminCommandValidator().ValidateAsync(command);

        // Then
        Assert.True(result.IsValid);
    }

    [UnitTheory]
    [InlineData("", "admin@test.local", "Str0ngPass!", PersonMessages.NameRequired)]
    [InlineData("Admin", "", "Str0ngPass!", PersonMessages.EmailRequired)]
    [InlineData("Admin", "not-an-email", "Str0ngPass!", PersonMessages.EmailInvalid)]
    [InlineData("Admin", "admin@test.local", "", PersonMessages.PasswordRequired)]
    [InlineData("Admin", "admin@test.local", "short", PersonMessages.PasswordTooShort)]
    public async Task GivenAMalformedField_WhenValidating_ThenItsMessage(
        string name, string email, string password, string message)
    {
        // Given
        var command = new RegisterAdminCommand { Name = name, Email = email, Password = password };

        // When
        var result = await new RegisterAdminCommandValidator().ValidateAsync(command);

        // Then
        Assert.Contains(result.Errors, e => e.ErrorMessage == message);
    }

    [UnitFact]
    public async Task GivenANameTooLong_WhenValidating_ThenNameTooLong()
    {
        // Given
        var command = Valid();
        command.Name = new string('a', 201);

        // When
        var result = await new RegisterAdminCommandValidator().ValidateAsync(command);

        // Then
        Assert.Contains(result.Errors, e => e.ErrorMessage == PersonMessages.NameTooLong);
    }
}
