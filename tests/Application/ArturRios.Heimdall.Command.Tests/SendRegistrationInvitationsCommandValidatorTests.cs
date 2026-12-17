using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SendRegistrationInvitationsCommandValidator (UC-64, FR-RI-12): 1 to 50 addresses after
// trimming and collapsing case-insensitive duplicates (AF-64a, AF-64b), and a lifetime from 3600 to 2592000
// seconds when one is given (AF-64c). A malformed address is not the validator's: it gets its own Invalid
// result (AF-64g).
public class SendRegistrationInvitationsCommandValidatorTests
{
    // A Heimdall send names its kind (FR-RI-25); these tests are about the other rules, so it is a System Admin's.
    private static SendRegistrationInvitationsCommand Command(IEnumerable<string>? emails, int? lifetime = null) =>
        new() { Emails = emails is null ? null! : [.. emails], LifetimeInSeconds = lifetime, Kind = "systemAdmin" };

    private static SendRegistrationInvitationsCommand Heimdall(
        string? kind, string? plan = null, DateTime? until = null) =>
        new()
        {
            Emails = ["ada@test.local"],
            Kind = kind,
            ComplimentaryPlan = plan,
            ComplimentaryUntil = until
        };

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

    // FR-RI-25: every invitation has a kind; a Heimdall send names it, a scope's never does.

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("scopeUser")]
    [InlineData("owner")]
    public async Task GivenAHeimdallSendWithoutAKnownKind_WhenValidating_ThenKindRequired(string? kind)
    {
        // When
        var errors = await ErrorsAsync(Heimdall(kind));

        // Then
        Assert.Equal([RegistrationInvitationMessages.KindRequired], errors);
    }

    [UnitTheory]
    [InlineData("systemAdmin")]
    [InlineData("customer")]
    [InlineData("Customer")]
    [InlineData("SYSTEMADMIN")]
    public async Task GivenAHeimdallSendWithAKnownKindInAnyCase_WhenValidating_ThenNoErrors(string kind)
    {
        // When
        var errors = await ErrorsAsync(Heimdall(kind));

        // Then
        Assert.Empty(errors);
    }

    [UnitFact]
    public async Task GivenAScopeSendWithAKind_WhenValidating_ThenKindNotAllowed()
    {
        // Given
        var command = new SendRegistrationInvitationsCommand
        {
            ScopeId = Guid.NewGuid(),
            Emails = ["ada@test.local"],
            Kind = "customer"
        };

        // When
        var errors = await ErrorsAsync(command);

        // Then
        Assert.Equal([RegistrationInvitationMessages.KindNotAllowed], errors);
    }

    [UnitFact]
    public async Task GivenAScopeSendWithoutAKind_WhenValidating_ThenNoErrors()
    {
        // When
        var errors = await ErrorsAsync(new SendRegistrationInvitationsCommand
        {
            ScopeId = Guid.NewGuid(),
            Emails = ["ada@test.local"]
        });

        // Then
        Assert.Empty(errors);
    }

    [UnitFact]
    public async Task GivenACustomerSendWithGrowthUntilNextYear_WhenValidating_ThenNoErrors()
    {
        // When
        var errors = await ErrorsAsync(Heimdall("customer", "growth", DateTime.UtcNow.AddYears(1)));

        // Then
        Assert.Empty(errors);
    }

    [UnitFact]
    public async Task GivenACustomerSendWithAPlanAndNoEnd_WhenValidating_ThenNoErrors()
    {
        // When
        var errors = await ErrorsAsync(Heimdall("customer", "Scale"));

        // Then
        Assert.Empty(errors);
    }

    [UnitFact]
    public async Task GivenAGrantOnASystemAdminSend_WhenValidating_ThenComplimentaryNotAllowed()
    {
        // When
        var errors = await ErrorsAsync(Heimdall("systemAdmin", "growth"));

        // Then
        Assert.Equal([RegistrationInvitationMessages.ComplimentaryNotAllowed], errors);
    }

    [UnitFact]
    public async Task GivenAnEndWithoutAPlan_WhenValidating_ThenComplimentaryNotAllowed()
    {
        // When
        var errors = await ErrorsAsync(Heimdall("customer", until: DateTime.UtcNow.AddDays(30)));

        // Then
        Assert.Equal([RegistrationInvitationMessages.ComplimentaryNotAllowed], errors);
    }

    [UnitFact]
    public async Task GivenAnUnknownPlan_WhenValidating_ThenPlanUnknown()
    {
        // When
        var errors = await ErrorsAsync(Heimdall("customer", "enterprise"));

        // Then
        Assert.Equal([RegistrationInvitationMessages.PlanUnknown], errors);
    }

    [UnitFact]
    public async Task GivenAnEndInThePast_WhenValidating_ThenComplimentaryUntilInPast()
    {
        // When
        var errors = await ErrorsAsync(Heimdall("customer", "starter", DateTime.UtcNow.AddMinutes(-1)));

        // Then
        Assert.Equal([RegistrationInvitationMessages.ComplimentaryUntilInPast], errors);
    }

    private static readonly ApplicationTokenPrincipal s_application =
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(10));

    private static SendRegistrationInvitationsCommand Delivered(string? delivery, bool byApplication) => new()
    {
        ScopeId = Guid.NewGuid(),
        Emails = ["ada@test.local"],
        Delivery = delivery,
        ActingApplication = byApplication ? s_application : null
    };

    [UnitTheory]
    [InlineData("email")]
    [InlineData("caller")]
    [InlineData("CALLER")]
    [InlineData(null)]
    public async Task GivenADelivery_WhenAnApplicationValidates_ThenItIsAccepted(string? delivery)
    {
        Assert.Empty(await ErrorsAsync(Delivered(delivery, byApplication: true)));
    }

    [UnitFact]
    public async Task GivenAnUnknownDelivery_WhenValidating_ThenTheErrorIsDeliveryUnknown()
    {
        Assert.Equal(["Delivery must be email or caller."], await ErrorsAsync(Delivered("post", byApplication: true)));
    }

    [UnitFact]
    public async Task GivenAPersonAskingCaller_WhenValidating_ThenTheErrorIsCallerDeliveryForApplicationsOnly()
    {
        Assert.Equal(["Only an application may receive invitation codes."],
            await ErrorsAsync(Delivered("caller", byApplication: false)));
    }

    [UnitFact]
    public async Task GivenAPersonAskingEmail_WhenValidating_ThenItIsAccepted()
    {
        Assert.Empty(await ErrorsAsync(Delivered("email", byApplication: false)));
    }
}
