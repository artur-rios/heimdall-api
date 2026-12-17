using ArturRios.Heimdall.Domain.Email;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Domain.Tests;

// Unit tests for the scope's sender (FR-SR-16) and the invitation's delivery (FR-RI-27).
public class ScopeEmailSenderTests
{
    [UnitFact]
    public void GivenNoSenderFields_WhenReadingTheSender_ThenItIsNull()
    {
        // Given
        var scope = new Scope { Name = "Moneta" };

        // When
        var sender = scope.EmailSender();

        // Then
        Assert.Null(sender);
    }

    [UnitFact]
    public void GivenOnlyAName_WhenReadingTheSender_ThenTheAddressIsNull()
    {
        // Given
        var scope = new Scope { Name = "Moneta", EmailSenderName = "Moneta" };

        // When
        var sender = scope.EmailSender();

        // Then
        Assert.Equal(new EmailSender(null, "Moneta", scope.PublicId), sender);
    }

    [UnitFact]
    public void GivenAnAddressAndAName_WhenReadingTheSender_ThenBothAreGiven()
    {
        // Given
        var scope = new Scope
        {
            PublicId = Guid.NewGuid(),
            Name = "Moneta",
            EmailSenderAddress = "moneta@mg.example.com",
            EmailSenderName = "Moneta"
        };

        // When
        var sender = scope.EmailSender();

        // Then
        Assert.Equal(new EmailSender("moneta@mg.example.com", "Moneta", scope.PublicId), sender);
    }

    [UnitFact]
    public void GivenANewInvitation_WhenReadingItsDelivery_ThenItIsEmail()
    {
        // When
        var invitation = new RegistrationInvitation { Email = "a@test.local", CodeHash = new string('a', 64) };

        // Then
        Assert.Equal(RegistrationInvitationDeliveries.Email, invitation.Delivery);
    }
}
