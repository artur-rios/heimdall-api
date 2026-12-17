using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Security;
using ArturRios.Heimdall.WebApi.Security;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Serilog;
using static ArturRios.Heimdall.WebApi.Tests.Support.ApplicationSeeds;
using Application = ArturRios.Heimdall.Domain.Entities.Application;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for an application sending, listing and revoking its scope's registration invitations with its
// own token (FR-AP-18, FR-RI-26, UC-83), on the routes people use: allowed only for its own scope and with the
// permission, refused once its token is no longer honoured, refused on every other route (TH-35), named as sender
// and audit actor, counted per application by the account-creation limit, and never something a person can
// pretend to be. The order of checks is the handlers' and is unit-tested there.
[Collection(nameof(FunctionalCollection))]
public class RegistrationInvitationControllerApplicationTests(PostgresFixture db)
    : WebApiTest<Program>(EnvironmentType.Local)
{
    private static string Route(Guid scopeId) => $"/api/scopes/{scopeId}/registration-invitations";

    private static string NewAddress() => $"invitee-{Guid.NewGuid():N}@test.local";

    /// <summary>An invite-only scope, its owner, and an application of it with a live credential.</summary>
    private async Task<(Scope Scope, Person Owner, Application Application, ApplicationCredential Credential, string Token)>
        SeedAsync(bool mayInvite = true)
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });
        var owner = await Seeds.PersonAsync(
            db, Roles.ScopeAdmin, new PersonOptions { Name = "Owner", EmailPrefix = "owner", Owns = [scope] });
        var application = await SeedApplicationAsync(db, scope, owner);
        await SetPermissionAsync(application, mayInvite);
        var (credential, secret) = await SeedCredentialAsync(db, application);

        var issued = await Gateway.PostAsync<DataOutput<IssueApplicationTokenCommandOutput?>>(
            "/api/applications/token",
            new IssueApplicationTokenCommand
            {
                ApplicationId = application.PublicId,
                ScopeId = scope.PublicId,
                Secret = secret
            });
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);

        return (scope, owner, application, credential, issued.Body!.Data!.Token);
    }

    private async Task SetPermissionAsync(Application application, bool mayInvite)
    {
        await using var context = db.CreateContext();
        await context.Applications.Where(x => x.Id == application.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.CanSendRegistrationInvitations, mayInvite));
    }

    private Task<HttpResponseMessage> SendAsync(Guid scopeId, string token, params string[] emails)
    {
        Authorize(token);
        return Gateway.Client.PostAsJsonAsync(Route(scopeId), new { emails });
    }

    private static async Task<JsonElement> BodyOf(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private async Task<RegistrationInvitation?> StoredAsync(string email)
    {
        await using var context = db.CreateContext();
        return await context.RegistrationInvitations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Email.ToLower() == email.ToLower());
    }

    [FunctionalFact]
    public async Task GivenAnAllowedApplication_WhenSending_ThenOkAndTheInvitationAndTheAuditNameIt()
    {
        // Given
        var (scope, _, application, _, token) = await SeedAsync();
        var email = NewAddress();

        // When
        var response = await SendAsync(scope.PublicId, token, email);

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await BodyOf(response)).GetProperty("data").GetProperty("results")[0];
        Assert.Equal("Sent", result.GetProperty("outcome").GetString());

        var stored = await StoredAsync(email);
        Assert.NotNull(stored);
        Assert.Equal(scope.Id, stored.ScopeId);
        Assert.Equal(application.Id, stored.InvitedByApplicationId);
        Assert.Null(stored.InvitedByPersonId);

        await using var context = db.CreateContext();
        var entry = await context.AuditLogs.AsNoTracking().SingleAsync(a =>
            a.Action == RegistrationInvitationAuditActions.Sent && a.TargetId == stored.PublicId);
        Assert.Equal(application.PublicId, entry.ActorApplicationId);
        Assert.Null(entry.ActorPersonId);
    }

    [FunctionalFact]
    public async Task GivenThePermissionOff_WhenSending_Then403AndNothingStored()
    {
        // Given
        var (scope, _, _, _, token) = await SeedAsync(mayInvite: false);
        var email = NewAddress();

        // When
        var response = await SendAsync(scope.PublicId, token, email);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(RegistrationInvitationMessages.ApplicationMayNotInvite,
            (await BodyOf(response)).GetProperty("errors")[0].GetString());
        Assert.Null(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenAnotherScope_WhenSending_Then403()
    {
        // Given an allowed application, and a scope that is not its own
        var (_, _, _, _, token) = await SeedAsync();
        var other = await Seeds.ScopeAsync(db, new ScopeOptions { RegistrationMode = RegistrationModes.InviteOnly });

        // When
        var response = await SendAsync(other.PublicId, token, NewAddress());

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenARevokedCredential_WhenSending_Then401()
    {
        // Given a token issued before its credential was revoked
        var (scope, _, _, credential, token) = await SeedAsync();
        await using (var context = db.CreateContext())
        {
            await context.ApplicationCredentials.Where(x => x.Id == credential.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.RevokedAt, DateTime.UtcNow));
        }

        // When
        var response = await SendAsync(scope.PublicId, token, NewAddress());

        // Then (UC-57's policy: revocation takes effect at once)
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(ApplicationTokenMessages.TokenNotAccepted,
            (await BodyOf(response)).GetProperty("errors")[0].GetString());
    }

    [FunctionalFact]
    public async Task GivenADeletedApplication_WhenSending_Then401()
    {
        // Given
        var (scope, _, application, _, token) = await SeedAsync();
        await using (var context = db.CreateContext())
        {
            await context.Applications.Where(x => x.Id == application.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.IsDeleted, true));
        }

        // When
        var response = await SendAsync(scope.PublicId, token, NewAddress());

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(ApplicationTokenMessages.TokenNotAccepted,
            (await BodyOf(response)).GetProperty("errors")[0].GetString());
    }

    [FunctionalFact]
    public async Task GivenAForgedApplicationToken_WhenSending_Then401AndNothingStored()
    {
        // Given a token naming a real, allowed application, signed with a key Heimdall does not hold
        var (scope, _, application, credential, _) = await SeedAsync();
        var forged = UnitSigningKeys.TokenAt(
            UnitSigningKeys.Es256(UnitSigningKeys.Create().Key),
            new Dictionary<string, object>
            {
                [ApplicationTokenClaims.TokenKind] = ApplicationTokenClaims.ApplicationKind,
                [ApplicationTokenClaims.Id] = application.PublicId.ToString(),
                [ApplicationTokenClaims.ScopeId] = scope.PublicId.ToString(),
                [ApplicationTokenClaims.CredentialId] = credential.PublicId.ToString(),
                [ApplicationTokenClaims.Name] = application.Name
            },
            "heimdall", "heimdall-applications", DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5));
        var email = NewAddress();

        // When
        var response = await SendAsync(scope.PublicId, forged, email);

        // Then
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenAnApplicationToken_WhenCallingTheSystemRoute_Then401()
    {
        // Given
        var (_, _, _, _, token) = await SeedAsync();
        Authorize(token);

        // When
        var response = await Gateway.Client.PostAsJsonAsync(
            "/api/system/registration-invitations", new { emails = new[] { NewAddress() }, kind = "systemAdmin" });

        // Then Heimdall's own invitations are never an application's (TH-35)
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAnApplicationToken_WhenGettingItsScope_Then401()
    {
        // Given
        var (scope, _, _, _, token) = await SeedAsync();
        Authorize(token);

        // When
        var response = await Gateway.Client.GetAsync($"/api/scopes/{scope.PublicId}");

        // Then every other route still refuses an application token (TH-35)
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenAnAllowedApplication_WhenListingAndRevoking_ThenOnlyItsOwnAndA404ForAPersonsInvitation()
    {
        // Given one invitation the application sent and one its owner sent
        var (scope, owner, application, _, token) = await SeedAsync();
        var its = NewAddress();
        var owners = NewAddress();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(scope.PublicId, token, its)).StatusCode);
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin, null, scope.PublicId));
        Assert.Equal(HttpStatusCode.OK,
            (await Gateway.Client.PostAsJsonAsync(Route(scope.PublicId), new { emails = new[] { owners } })).StatusCode);
        var itsInvitation = (await StoredAsync(its))!;
        var ownersInvitation = (await StoredAsync(owners))!;

        // When the application lists
        Authorize(token);
        var list = await Gateway.Client.GetAsync(Route(scope.PublicId));

        // Then it sees its own alone, named as sent by it
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listed = Assert.Single((await BodyOf(list)).GetProperty("data").EnumerateArray());
        Assert.Equal(itsInvitation.PublicId, listed.GetProperty("id").GetGuid());
        Assert.Equal(application.PublicId, listed.GetProperty("invitedByApplicationId").GetGuid());

        // And it revokes its own, but the owner's is not there for it
        Assert.Equal(HttpStatusCode.OK,
            (await Gateway.Client.DeleteAsync($"{Route(scope.PublicId)}/{itsInvitation.PublicId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await Gateway.Client.DeleteAsync($"{Route(scope.PublicId)}/{ownersInvitation.PublicId}")).StatusCode);
        Assert.Null((await StoredAsync(owners))!.RevokedAt);
    }

    [FunctionalFact]
    public async Task GivenAPersonNamingAnApplicationInTheQuery_WhenListing_ThenTheyAreListedAsThemselves()
    {
        // Given an owner, an invitation they sent, and an allowed application they try to pass for
        var (scope, owner, application, credential, _) = await SeedAsync();
        var email = NewAddress();
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin, null, scope.PublicId));
        Assert.Equal(HttpStatusCode.OK,
            (await Gateway.Client.PostAsJsonAsync(Route(scope.PublicId), new { emails = new[] { email } })).StatusCode);

        // When the query string names the application as the actor
        var response = await Gateway.Client.GetAsync(
            $"{Route(scope.PublicId)}?ActingApplication.ApplicationId={application.PublicId}" +
            $"&ActingApplication.ScopeId={scope.PublicId}&ActingApplication.CredentialId={credential.PublicId}" +
            $"&ActingApplication.ExpiresAt={DateTime.UtcNow.AddHours(1):O}");

        // Then the owner is listed their own invitation: the application's filter never applied
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var listed = Assert.Single((await BodyOf(response)).GetProperty("data").EnumerateArray());
        Assert.Equal(owner.PublicId, listed.GetProperty("invitedById").GetGuid());
    }

    [FunctionalFact]
    public async Task GivenThePermissionTurnedOff_WhenAnInvitationTheApplicationSentIsRedeemed_ThenTheRegistrationSucceeds()
    {
        // Given an open invitation the application sent, with its code known, and then the permission withdrawn
        var (scope, _, application, _, _) = await SeedAsync();
        var email = NewAddress();
        var code = InvitationCode.New();
        await using (var context = db.CreateContext())
        {
            context.RegistrationInvitations.Add(new RegistrationInvitation
            {
                ScopeId = scope.Id,
                Kind = RegistrationInvitationKinds.ScopeUser,
                Email = email,
                CodeHash = code.Hash,
                InvitedByApplicationId = application.Id,
                CreatedAt = DateTime.UtcNow.AddMinutes(-1),
                ExpiresAt = DateTime.UtcNow.AddDays(1)
            });
            await context.SaveChangesAsync();
        }

        await SetPermissionAsync(application, false);

        // When the invitee registers with it
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/register")
        {
            Content = JsonContent.Create(new
            {
                name = "Seller",
                email,
                password = "An0ther-Str0ng-Pass!",
                scopeId = scope.PublicId,
                invitationCode = code.Display
            })
        };
        request.Headers.Add(AuthRateLimitPartition.CallerKeyHeader, PostgresFixture.TrustedCallerKey);
        request.Headers.Add(AuthRateLimitPartition.ClientAddressHeader, $"10.9.{Random.Shared.Next(256)}.7");
        var response = await Gateway.Client.SendAsync(request);

        // Then the invitation stands: withdrawing consent stops new sends, not codes already mailed
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.NotNull((await StoredAsync(email))!.UsedAt);
    }

    [FunctionalFact]
    public async Task GivenThirtySendsByTheApplication_WhenThe31st_Then429AndAPersonOfTheScopeIsNotLimited()
    {
        // Given thirty sends in the window
        var (scope, owner, _, _, token) = await SeedAsync();

        for (var i = 0; i < 30; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(scope.PublicId, token, NewAddress())).StatusCode);
        }

        // When the application sends a thirty-first
        var limited = await SendAsync(scope.PublicId, token, NewAddress());

        // Then it is limited, in a bucket of its own: the scope's owner is not
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin, null, scope.PublicId));
        var owners = await Gateway.Client.PostAsJsonAsync(Route(scope.PublicId), new { emails = new[] { NewAddress() } });
        Assert.Equal(HttpStatusCode.OK, owners.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenASystemAdminNamingAnApplicationInTheQuery_WhenListingHeimdalls_ThenTheListIsAnswered()
    {
        // Given an allowed application a System Admin names on Heimdall's own route
        var (scope, _, application, credential, _) = await SeedAsync();
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When the query string names the application as the actor
        var response = await Gateway.Client.GetAsync(
            $"/api/system/registration-invitations?ActingApplication.ApplicationId={application.PublicId}" +
            $"&ActingApplication.ScopeId={scope.PublicId}&ActingApplication.CredentialId={credential.PublicId}" +
            $"&ActingApplication.ExpiresAt={DateTime.UtcNow.AddHours(1):O}");

        // Then it is not bound: the System Admin is answered the list, not the application path's 401
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private Task<HttpResponseMessage> SendWithDeliveryAsync(Guid scopeId, string token, string delivery, string email)
    {
        Authorize(token);
        return Gateway.Client.PostAsJsonAsync(Route(scopeId), new { emails = new[] { email }, delivery });
    }

    [FunctionalFact]
    public async Task GivenAnAllowedApplication_WhenSendingWithCaller_ThenAnswers200WithTheCodeAndRecordsCaller()
    {
        // Given
        var (scope, _, _, _, token) = await SeedAsync();
        var email = NewAddress();

        // When
        var response = await SendWithDeliveryAsync(scope.PublicId, token, "caller", email);

        // Then the code is in the answer, once, and the invitation keeps only its digest
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await BodyOf(response)).GetProperty("data").GetProperty("results")[0];
        Assert.Equal("Sent", result.GetProperty("outcome").GetString());
        var code = result.GetProperty("code").GetString()!;
        Assert.Matches("^[A-Z0-9]{4}(-[A-Z0-9]{4}){3}$", code);
        var stored = (await StoredAsync(email))!;
        Assert.Equal(RegistrationInvitationDeliveries.Caller, stored.Delivery);
        Assert.Equal(InvitationCode.HashOf(code), stored.CodeHash);
    }

    [FunctionalFact]
    public async Task GivenAPersonToken_WhenSendingWithCaller_ThenAnswers400AndNothingStored()
    {
        // Given
        var (scope, owner, _, _, _) = await SeedAsync();
        var email = NewAddress();
        Authorize(TestTokens.For(owner.PublicId, (int)Roles.ScopeAdmin, null, scope.PublicId));

        // When
        var response = await Gateway.Client.PostAsJsonAsync(
            Route(scope.PublicId), new { emails = new[] { email }, delivery = "caller" });

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Only an application may receive invitation codes.", await response.Content.ReadAsStringAsync());
        Assert.Null(await StoredAsync(email));
    }

    [FunctionalFact]
    public async Task GivenACallerInvitation_WhenListing_ThenItShowsDeliveryCaller()
    {
        // Given
        var (scope, _, _, _, token) = await SeedAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendWithDeliveryAsync(scope.PublicId, token, "caller", NewAddress())).StatusCode);

        // When
        Authorize(token);
        var list = await Gateway.Client.GetAsync(Route(scope.PublicId));

        // Then
        var listed = Assert.Single((await BodyOf(list)).GetProperty("data").EnumerateArray());
        Assert.Equal("Caller", listed.GetProperty("delivery").GetString());
    }

    [FunctionalFact]
    public async Task GivenCallerDelivery_WhenSending_ThenTheCodeIsInNoLogLineAndNothingIsMailed()
    {
        // Given — a host of its own, logging to a directory of its own so its lines can be read back; the
        // logging invitation sender, which stands in for Mailgun here, writes every code it mails
        var (scope, _, _, _, token) = await SeedAsync();
        var caller = NewAddress();
        var mailed = NewAddress();
        var logDirectory = Directory.CreateTempSubdirectory("heimdall-caller-").FullName;
        var savedLogger = Log.Logger;
        var saved = new[] { "ASPNETCORE_ENVIRONMENT", "HEIMDALL_LOG_DIRECTORY" }
            .ToDictionary(variable => variable, Environment.GetEnvironmentVariable);
        string code;

        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "local");
            Environment.SetEnvironmentVariable("HEIMDALL_LOG_DIRECTORY", logDirectory);

            await using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder => builder.UseEnvironment("Local"));
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);

            // When
            var response = await client.PostAsJsonAsync(
                Route(scope.PublicId), new { emails = new[] { caller }, delivery = "caller" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            code = (await BodyOf(response)).GetProperty("data").GetProperty("results")[0]
                .GetProperty("code").GetString()!;
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(
                Route(scope.PublicId), new { emails = new[] { mailed } })).StatusCode);
        }
        finally
        {
            await Log.CloseAndFlushAsync();
            Log.Logger = savedLogger;

            foreach (var (variable, value) in saved)
            {
                Environment.SetEnvironmentVariable(variable, value);
            }
        }

        try
        {
            // Then — the mailed one was logged as sent, so the lines were captured; the caller's code is in none
            var lines = Directory.EnumerateFiles(logDirectory).SelectMany(File.ReadAllLines).ToList();
            Assert.Single(lines, line => line.Contains("Registration invitation code issued"));
            Assert.DoesNotContain(lines, line => line.Contains(code));
        }
        finally
        {
            Directory.Delete(logDirectory, recursive: true);
        }
    }
}
