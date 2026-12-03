using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for JoinWaitingListCommandValidator (UC-70, AF-70a): the person-email rules, answered with one message.
public class JoinWaitingListCommandValidatorTests
{
    private static readonly JoinWaitingListCommandValidator s_validator = new();

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-address")]
    [InlineData("ada@")]
    public void GivenAMissingOrMalformedEmail_WhenValidated_ThenEmailInvalid(string? email)
    {
        // When
        var result = s_validator.Validate(new JoinWaitingListCommand { Email = email });

        // Then
        Assert.Equal([WaitingListMessages.EmailInvalid], result.Errors.Select(error => error.ErrorMessage).Distinct());
    }

    [UnitFact]
    public void GivenAnAddressLongerThan256_WhenValidated_ThenEmailInvalid()
    {
        // When
        var result = s_validator.Validate(new JoinWaitingListCommand { Email = new string('a', 250) + "@test.local" });

        // Then
        Assert.Equal([WaitingListMessages.EmailInvalid], result.Errors.Select(error => error.ErrorMessage).Distinct());
    }

    [UnitFact]
    public void GivenAValidAddress_WhenValidated_ThenValid()
    {
        // When
        var result = s_validator.Validate(new JoinWaitingListCommand { Email = "ada@test.local" });

        // Then
        Assert.True(result.IsValid);
    }
}
