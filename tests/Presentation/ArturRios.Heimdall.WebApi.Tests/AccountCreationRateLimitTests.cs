using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;

namespace ArturRios.Heimdall.WebApi.Tests;

// Tests for the rate limit on the endpoints that create a person with a password (Threat Model TH-03).
// Each derives an Argon2id hash through the process-wide gate, and each needs nothing but an
// administrator's token, so without a bound one account — from one address — could keep the gate full
// and starve every sign-in. The limit is per acting person, sized for real administration.
//
// The limit is per acting person and per address too; only an administrator's person access token
// spends the address bound. The functional tests spend the budget with malformed bodies: the
// limiter counts a request before MVC sees it, so a 400 costs a slot as a created person does,
// without thirty derivations.
[Collection(nameof(FunctionalCollection))]
public class AccountCreationRateLimitTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private async Task<string> SubjectRightsTokenAsync()
    {
        var admin = (await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "creator" })).PublicId;

        return TestTokens.WithAudience(
            new IdentityUser(admin, (int)Roles.SystemAdmin)
            {
                SubjectRightsOnly = true,
                SecurityStamp = TestTokens.StampOf(admin)
            },
            TestTokens.Audiences.SubjectRights);
    }

    private Task<HttpResponseMessage> CreateAsync(Guid? actor, string clientAddress) =>
        CreateWithTokenAsync(actor is { } id ? TestTokens.For(id, (int)Roles.SystemAdmin) : null, clientAddress);

    private Task<HttpResponseMessage> CreateWithTokenAsync(string? token, string clientAddress) =>
        PostWithTokenAsync("/api/persons", token, clientAddress);

    private async Task<HttpResponseMessage> PostWithTokenAsync(string route, string? token, string clientAddress)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = JsonContent.Create(new { })
        };

        if (token is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        // A trusted caller's named address, so each test chooses the address bucket it is counted in.
        request.Headers.Add(AuthRateLimitPartition.CallerKeyHeader, PostgresFixture.TrustedCallerKey);
        request.Headers.Add(AuthRateLimitPartition.ClientAddressHeader, clientAddress);

        return await Gateway.Client.SendAsync(request);
    }

    private async Task SpendAsync(Guid? actor, string clientAddress, int requests)
    {
        for (var attempt = 1; attempt <= requests; attempt++)
        {
            using var allowed = await CreateAsync(actor, clientAddress);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, allowed.StatusCode);
        }
    }

    private static async Task<string?> FirstErrorAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return document.RootElement.TryGetProperty("errors", out var errors)
            ? errors.EnumerateArray().Select(error => error.GetString()).FirstOrDefault()
            : null;
    }

    [FunctionalFact]
    public async Task GivenOneActorSpentTheMinutesBudget_WhenTheyCreateAgainFromAnotherAddress_ThenTooManyRequests()
    {
        // Given an actor who spent thirty from one address
        var actor = (await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "creator" })).PublicId;
        await SpendAsync(actor, "203.0.113.70", RateLimitingConfiguration.AccountCreationPermitLimit);

        // When they move to an address of their own
        using var limited = await CreateAsync(actor, "203.0.113.71");

        // Then — the actor's own bound still holds
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(RateLimitMessages.TooManyRequests, await FirstErrorAsync(limited));
    }

    [FunctionalFact]
    public async Task GivenOneAddressSpentTheMinutesBudget_WhenAnotherActorCreatesFromIt_ThenTooManyRequestsAndAnotherAddressIsServed()
    {
        // Given — the address is bounded too: one actor spends thirty from an address
        var first = (await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "creator" })).PublicId;
        var second = (await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "creator" })).PublicId;
        await SpendAsync(first, "203.0.113.72", RateLimitingConfiguration.AccountCreationPermitLimit);

        // When a fresh actor creates from the same address, and from another
        using var sameAddress = await CreateAsync(second, "203.0.113.72");
        using var otherAddress = await CreateAsync(second, "203.0.113.73");

        // Then
        Assert.Equal(HttpStatusCode.TooManyRequests, sameAddress.StatusCode);
        Assert.Equal(RateLimitMessages.TooManyRequests, await FirstErrorAsync(sameAddress));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, otherAddress.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAnonymousRequestsSpentAnAddressesMinute_WhenAnAdministratorCreatesFromIt_ThenTheyAreServed()
    {
        // Given thirty requests without a token from one address
        var actor = (await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "creator" })).PublicId;
        await SpendAsync(null, "203.0.113.74", RateLimitingConfiguration.AccountCreationPermitLimit);

        // When an administrator creates from the same address
        using var response = await CreateAsync(actor, "203.0.113.74");

        // Then — anonymous traffic does not spend the address bound administrators share
        Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [FunctionalTheory]
    [InlineData("user")]
    [InlineData("challenge")]
    [InlineData("subject-rights")]
    public async Task GivenNonAdministratorTokensSpentAnAddressesMinute_WhenAnAdministratorCreatesFromIt_ThenTheyAreServed(
        string kind)
    {
        // Given thirty requests from one address with a token the endpoint refuses: a User's, an
        // administrator's two-factor challenge, or an administrator's subject-rights-only token
        var actor = (await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "creator" })).PublicId;
        var (address, token) = kind switch
        {
            "user" => ("203.0.113.75", TestTokens.For((await Seeds.PersonAsync(db, Roles.User, new PersonOptions { EmailPrefix = "user" })).PublicId, (int)Roles.User)),
            "challenge" => ("203.0.113.76",
                TestTokens.ForMfaPending((await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "creator" })).PublicId, (int)Roles.SystemAdmin)),
            _ => ("203.0.113.77", await SubjectRightsTokenAsync())
        };

        for (var attempt = 1; attempt <= RateLimitingConfiguration.AccountCreationPermitLimit; attempt++)
        {
            using var refused = await CreateWithTokenAsync(token, address);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, refused.StatusCode);
        }

        // When an administrator creates from the same address
        using var response = await CreateAsync(actor, address);

        // Then — only administrators' access tokens spend the address bound they share
        Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    // The two routes that send registration invitations (UC-64) mail up to fifty addresses a request, so they
    // share the account-creation bound (Threat Model TH-51): it counts requests, not addresses.
    // The limiter counts a request before the handler looks the scope up, so any scope id serves.
    [FunctionalTheory]
    [InlineData("/api/scopes/7d1f4c52-3c55-4f0e-9a7e-2b6f1d9e0c11/registration-invitations")]
    [InlineData("/api/system/registration-invitations")]
    public async Task GivenOneActorSpentTheMinutesBudgetSendingInvitations_WhenTheySendAgainFromAnotherAddress_ThenTooManyRequests(
        string route)
    {
        // Given a System Admin who sent thirty invitation requests from one address
        var actor = (await Seeds.PersonAsync(db, Roles.SystemAdmin, new PersonOptions { EmailPrefix = "inviter" })).PublicId;
        var token = TestTokens.For(actor, (int)Roles.SystemAdmin);
        var address = route.StartsWith("/api/system", StringComparison.Ordinal) ? "203.0.113.78" : "203.0.113.80";

        for (var attempt = 1; attempt <= RateLimitingConfiguration.AccountCreationPermitLimit; attempt++)
        {
            using var allowed = await PostWithTokenAsync(route, token, address);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, allowed.StatusCode);
        }

        // When they send again from an address of their own
        using var limited = await PostWithTokenAsync(route, token, address == "203.0.113.78" ? "203.0.113.79" : "203.0.113.81");

        // Then — the actor's own bound holds
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(RateLimitMessages.TooManyRequests, await FirstErrorAsync(limited));
    }

    [FunctionalFact]
    public async Task GivenOneAddressSpentTheMinutesBudgetSendingScopeInvitations_WhenAnotherOwnerSendsFromIt_ThenTooManyRequests()
    {
        // Given — the address is bounded too: one Scope Admin sends thirty from an address
        var route = $"/api/scopes/{Guid.NewGuid()}/registration-invitations";
        var first = (await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "owner" })).PublicId;
        var second = (await Seeds.PersonAsync(db, Roles.ScopeAdmin, new PersonOptions { EmailPrefix = "owner" })).PublicId;

        for (var attempt = 1; attempt <= RateLimitingConfiguration.AccountCreationPermitLimit; attempt++)
        {
            using var allowed = await PostWithTokenAsync(route, TestTokens.For(first, (int)Roles.ScopeAdmin), "203.0.113.82");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, allowed.StatusCode);
        }

        // When another Scope Admin sends from the same address
        using var sameAddress = await PostWithTokenAsync(route, TestTokens.For(second, (int)Roles.ScopeAdmin), "203.0.113.82");

        // Then
        Assert.Equal(HttpStatusCode.TooManyRequests, sameAddress.StatusCode);
        Assert.Equal(RateLimitMessages.TooManyRequests, await FirstErrorAsync(sameAddress));
    }
}
