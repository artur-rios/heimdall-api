using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Domain.Entities;
using Moq;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary>
///     Mocks of the two services that issue a link, answering as they do once its token is stored and the link
///     handed to the sender. A bare mock answers <see langword="null" />, which neither service ever does.
/// </summary>
public static class SentLinks
{
    public static Mock<IEmailVerificationService> Verification()
    {
        var service = new Mock<IEmailVerificationService>();
        service.Setup(x => x.IssueAndSendAsync(It.IsAny<Person>())).ReturnsAsync(LinkIssueResult.Sent);
        service.Setup(x => x.ReissueAndSendAsync(It.IsAny<Person>())).ReturnsAsync(LinkIssueResult.Sent);

        return service;
    }

    public static Mock<IPasswordResetService> PasswordReset()
    {
        var service = new Mock<IPasswordResetService>();
        service.Setup(x => x.IssueAndSendAsync(It.IsAny<Person>())).ReturnsAsync(LinkIssueResult.Sent);
        service
            .Setup(x => x.IssueAndSendForOwnedScopeAsync(It.IsAny<Person>(), It.IsAny<long>()))
            .ReturnsAsync(LinkIssueResult.Sent);

        return service;
    }
}
