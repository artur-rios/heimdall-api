using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Logging;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for NewPersonVerificationLink (UC-06's last step before the answer, FR-EV-01/02): the link of a
// person just created. The person stands whatever becomes of the link, so a token that could not be stored (#394)
// is logged, once and without the address (NFR-22), and never thrown or returned.
public class NewPersonVerificationLinkTests
{
    private static readonly Person s_person = new() { Email = "new-person@test.local" };

    [UnitFact]
    public async Task GivenTheLinksTokenCouldNotBeStored_WhenIssuing_ThenTheFailureIsLoggedWithoutTheAddress()
    {
        // Given
        var service = new Mock<IEmailVerificationService>();
        service
            .Setup(x => x.IssueAndSendAsync(s_person))
            .ReturnsAsync(new LinkIssueResult([RelationalErrors.TransientMessage]));
        var logger = new RecordingLogger<CreateAdminCommandHandler>();

        // When
        await NewPersonVerificationLink.IssueAsync(service.Object, s_person, logger);

        // Then
        var (level, text) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, level);
        Assert.Contains("could not be stored", text);
        Assert.Contains(RelationalErrors.TransientMessage, text);
        Assert.DoesNotContain(s_person.Email, text);
    }

    [UnitFact]
    public async Task GivenTheLinkWasSent_WhenIssuing_ThenNothingIsLogged()
    {
        // Given
        var service = SentLinks.Verification();
        var logger = new RecordingLogger<CreateAdminCommandHandler>();

        // When
        await NewPersonVerificationLink.IssueAsync(service.Object, s_person, logger);

        // Then
        service.Verify(x => x.IssueAndSendAsync(s_person), Times.Once);
        Assert.Empty(logger.Entries);
    }
}
