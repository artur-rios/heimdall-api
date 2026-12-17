using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

public class TwoFactorEmailCodeIssuerTests
{
    [UnitFact]
    public async Task GivenARequestsToken_WhenReissuing_ThenTheScopeSenderLookupGetsIt()
    {
        // Given
        var emailCodes = new AsyncFakeRepository<TwoFactorEmailCode, long>();
        var senders = new StubScopeEmailSenders();
        var issuer = new TwoFactorEmailCodeIssuer(emailCodes, emailCodes, Mock.Of<ITwoFactorEmailSender>(), senders);
        using var cancellation = new CancellationTokenSource();

        // When
        await issuer.ReissueAsync(new TwoFactorAuth { PersonId = 7, EmailEnabled = true }, "ada@test.local",
            cancellation.Token);

        // Then
        Assert.Equal([7L], senders.PersonIdsAsked);
        Assert.Equal([cancellation.Token], senders.TokensAsked);
    }
}
