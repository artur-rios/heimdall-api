using System.Net;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.Http;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for the account-creation limit's partition (Threat Model TH-51, TH-69): a person is counted as
// themself, an application whose token validated as itself, and anyone else by their address. A forged token
// naming an application never becomes that application's actor, so it cannot spend its budget.
public class AccountCreationPartitionTests
{
    private static readonly TrustedCallerOptions s_noCallers = TrustedCallerOptions.Parse(null);

    private static DefaultHttpContext Request()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("172.18.0.9");
        return context;
    }

    [UnitFact]
    public void GivenAnApplicationActor_WhenPartitioned_ThenTheBucketIsTheApplications()
    {
        // Given
        var applicationId = Guid.NewGuid();
        var context = Request();
        context.Items[ApplicationActor.ItemKey] =
            new ApplicationTokenPrincipal(applicationId, Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddMinutes(5));

        // When
        var key = RateLimitingConfiguration.AccountCreationPartitionKey(context, s_noCallers);

        // Then
        Assert.Equal($"application:{applicationId}", key);
    }

    [UnitFact]
    public void GivenAPerson_WhenPartitioned_ThenTheBucketIsThePersons()
    {
        // Given
        var personId = Guid.NewGuid();
        var context = Request();
        // Where AuthenticationMiddleware attaches the caller (its key is internal to the library).
        context.Items["User"] = new IdentityUser(personId, 2, null, []);

        // When
        var key = RateLimitingConfiguration.AccountCreationPartitionKey(context, s_noCallers);

        // Then
        Assert.Equal($"actor:{personId}", key);
    }

    [UnitFact]
    public void GivenNoActor_WhenPartitioned_ThenTheBucketIsTheAddress()
    {
        // Given a request whose token, if any, validated as nobody
        var context = Request();

        // When
        var key = RateLimitingConfiguration.AccountCreationPartitionKey(context, s_noCallers);

        // Then
        Assert.Equal(AuthRateLimitPartition.KeyFor(context, s_noCallers), key);
        Assert.DoesNotContain("application:", key);
    }
}
