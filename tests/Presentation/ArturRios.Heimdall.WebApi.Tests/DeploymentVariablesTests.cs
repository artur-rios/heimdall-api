using ArturRios.Billing;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for the deployment's variables: yggdrasil's deploy runs `docker compose --env-file`, so a variable
// reaches the container only when docker-compose.yml lists it under the service's environment, and an operator
// learns of it from the tracked Environments/.env template. Every link the API e-mails and every billing variable is checked here.
public class DeploymentVariablesTests
{
    public static TheoryData<string> LinkVariables =>
    [
        PublicHostSettings.VerificationUrlVariable,
        PublicHostSettings.PasswordResetUrlVariable,
        PublicHostSettings.RegistrationInvitationUrlVariable,
        PublicHostSettings.AdminInvitationUrlVariable,
        PublicHostSettings.CustomerInvitationUrlVariable,
        PublicHostSettings.WaitingListUrlVariable
    ];

    public static TheoryData<string> BillingVariables =>
    [
        BillingOptions.ProviderVariable,
        BillingOptions.GraceDaysVariable,
        BillingOptions.DeletionDaysVariable,
        "HEIMDALL_PADDLE_ENVIRONMENT",
        "HEIMDALL_PADDLE_API_KEY",
        "HEIMDALL_PADDLE_WEBHOOK_SECRET",
        "HEIMDALL_PADDLE_PRICE_IDS",
        "HEIMDALL_PADDLE_CHECKOUT_URL"
    ];

    [UnitTheory]
    [MemberData(nameof(LinkVariables))]
    [MemberData(nameof(BillingVariables))]
    public void GivenALinkVariable_WhenDeployedWithCompose_ThenTheComposeFilePassesItThrough(string variable)
    {
        // Given
        var compose = File.ReadAllLines(Repository.PathTo("docker-compose.yml"));

        // Then
        Assert.Contains(compose, line => line.Trim().StartsWith($"{variable}: ${{{variable}:-", StringComparison.Ordinal));
    }

    [UnitTheory]
    [MemberData(nameof(LinkVariables))]
    [MemberData(nameof(BillingVariables))]
    public void GivenALinkVariable_WhenReadingTheEnvTemplate_ThenItIsListed(string variable)
    {
        // Given
        var template = File.ReadAllLines(
            Repository.PathTo("src", "Presentation", "ArturRios.Heimdall.WebApi", "Environments", ".env"));

        // Then
        Assert.Contains(template, line => line.StartsWith($"{variable}=", StringComparison.Ordinal));
    }

    // A sample copied as it is must start: a provider named with placeholder keys would fail the start-up, so every
    // example leaves billing off and keeps the provider's settings as commented placeholders.
    [UnitTheory]
    [InlineData("local")]
    [InlineData("development")]
    [InlineData("homologation")]
    [InlineData("production")]
    public void GivenAnEnvExample_WhenRead_ThenBillingIsOffAndTheProvidersSettingsAreCommentedOut(string environment)
    {
        // Given
        var example = File.ReadAllLines(Repository.PathTo("docker", $"{environment}.env.example"));

        // Then
        Assert.Contains($"{BillingOptions.ProviderVariable}=", example);
        Assert.DoesNotContain(example, line => line.StartsWith("HEIMDALL_PADDLE_", StringComparison.Ordinal));
        Assert.Equal(5, example.Count(line => line.StartsWith("# HEIMDALL_PADDLE_", StringComparison.Ordinal)));
    }
}
