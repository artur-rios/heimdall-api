using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;

namespace ArturRios.Heimdall.WebApi.Tests;

[Collection(nameof(FunctionalCollection))]
public class AboutControllerTests() : WebApiTest<Program>(EnvironmentType.Local)
{
    [FunctionalFact]
    public async Task GivenTheApi_WhenAboutIsRequested_ThenVersionMatchesTheNewestChangelogRelease()
    {
        // Given — no credentials: the endpoint is public

        // When
        var output = await Gateway.GetAsync<Dictionary<string, string>>("/api/about");

        // Then
        Assert.Equal(HttpStatusCode.OK, output.StatusCode);
        Assert.NotNull(output.Body);
        Assert.Equal(ApiVersionTests.NewestChangelogRelease(), output.Body["version"]);
    }
}
