using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SendRegistrationInvitationsCommandValidator (UC-64, FR-RI-12): 1 to 50 addresses after
// trimming and collapsing case-insensitive duplicates (AF-64a, AF-64b), and a lifetime from 3600 to 2592000
// seconds when one is given (AF-64c). A malformed address is not the validator's: it gets its own Invalid
// result (AF-64g).
public class SendRegistrationInvitationsCommandValidatorTests
{
    private static SendRegistrationInvitationsCommand Command(IEnumerable<string>? emails, int? lifetime = null) =>
        new() { Emails = emails is null ? null! : [.. emails], LifetimeInSeconds = lifetime };

    private static async Task<List<string>> ErrorsAsync(SendRegistrationInvitationsCommand command) =>
        [.. (await new SendRegistrationInvitationsCommandValidator().ValidateAsync(command)).Errors.Select(e => e.ErrorMessage)];

    private static IEnumerable<string> Addresses(int count) =>
        Enumerable.Range(0, count).Select(i => $"person{i}@test.local");

    [UnitFact]
    public async Task GivenOneAddressAndNoLifetime_WhenValidating_ThenNoErrors()
    {
        // Given
        var command = Command(["ada@test.local"]);

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Empty(errors);
    }

    [UnitFact]
    public async Task GivenAMalformedAddress_WhenValidating_ThenNoErrors()
    {
        // Given — it gets its own Invalid result rather than failing the request
        var command = Command(["not-an-address"]);

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Empty(errors);
    }

    [UnitFact]
    public async Task GivenNoAddressList_WhenValidating_ThenEmailsRequired()
    {
        // Given — "emails": null
        var command = Command(null);

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Equal([RegistrationInvitationMessages.EmailsRequired], errors);
    }

    [UnitFact]
    public async Task GivenAnEmptyAddressList_WhenValidating_ThenEmailsRequired()
    {
        // Given
        var command = Command([]);

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Equal([RegistrationInvitationMessages.EmailsRequired], errors);
    }

    [UnitFact]
    public async Task GivenOnlyBlankAddresses_WhenValidating_ThenEmailsRequired()
    {
        // Given — nothing is left once they are trimmed
        var command = Command(["", "   "]);

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Equal([RegistrationInvitationMessages.EmailsRequired], errors);
    }

    [UnitFact]
    public async Task GivenFiftyAddresses_WhenValidating_ThenNoErrors()
    {
        // Given
        var command = Command(Addresses(50));

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Empty(errors);
    }

    [UnitFact]
    public async Task GivenFiftyOneAddresses_WhenValidating_ThenTooManyEmails()
    {
        // Given
        var command = Command(Addresses(51));

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Equal([RegistrationInvitationMessages.TooManyEmails], errors);
    }

    [UnitFact]
    public async Task GivenFiftyOneAddressesOfWhichTwoDifferOnlyInCase_WhenValidating_ThenNoErrors()
    {
        // Given — the cap counts distinct addresses
        var command = Command([.. Addresses(50), " PERSON0@test.local "]);

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Empty(errors);
    }

    [UnitTheory]
    [InlineData(3599)]
    [InlineData(2592001)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task GivenALifetimeOutsideTheBounds_WhenValidating_ThenLifetimeOutOfRange(int lifetime)
    {
        // Given
        var command = Command(["ada@test.local"], lifetime);

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Equal([RegistrationInvitationMessages.LifetimeOutOfRange], errors);
    }

    [UnitTheory]
    [InlineData(3600)]
    [InlineData(604800)]
    [InlineData(2592000)]
    public async Task GivenALifetimeWithinTheBounds_WhenValidating_ThenNoErrors(int lifetime)
    {
        // Given
        var command = Command(["ada@test.local"], lifetime);

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Empty(errors);
    }
}
