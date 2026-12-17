using System.Reflection;
using ArturRios.Heimdall.WebApi.Controllers;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Util.Test.Attributes;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for how the four endpoints that create a person with a password, or invite one and mail
// them, and the two that send registration invitations, are wired: each derives an Argon2id hash or
// mails a third party, so each is under the per-actor account-creation limit (Threat Model TH-03,
// TH-51). The limit itself is exercised against the real limiter
// in AccountCreationRateLimitTests.
public class AccountCreationRateLimitPolicyTests
{
    private static void AssertUnderTheAccountCreationPolicy(MethodInfo action)
    {
        var limiting = action.GetCustomAttribute<EnableRateLimitingAttribute>();

        Assert.NotNull(limiting);
        Assert.Equal(RateLimitingConfiguration.AccountCreationRateLimitPolicy, limiting.PolicyName);
    }

    [UnitFact]
    public void GivenThePersonCreationActions_WhenInspected_ThenEachIsUnderTheAccountCreationPolicy()
    {
        // Given
        string[] actions =
        [
            nameof(PersonController.CreateAdmin),
            nameof(PersonController.CreateUser),
            nameof(PersonController.CreateScopeOwner),
            nameof(PersonController.AddScopeOwner)
        ];

        // When
        var methods = actions.Select(action => typeof(PersonController).GetMethod(action)!);

        // Then
        foreach (var method in methods)
        {
            AssertUnderTheAccountCreationPolicy(method);
        }
    }

    [UnitFact]
    public void GivenTheRegistrationInvitationSendActions_WhenInspected_ThenEachIsUnderTheAccountCreationPolicy()
    {
        // Given — each mails up to fifty addresses (Threat Model TH-51)
        string[] actions =
        [
            nameof(RegistrationInvitationController.SendForScope),
            nameof(RegistrationInvitationController.SendForScopeAsApplication),
            nameof(RegistrationInvitationController.SendForHeimdall)
        ];

        // When
        var methods = actions.Select(action => typeof(RegistrationInvitationController).GetMethod(action)!);

        // Then
        foreach (var method in methods)
        {
            AssertUnderTheAccountCreationPolicy(method);
        }
    }
}
