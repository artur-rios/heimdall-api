using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ArturRios.Data.Relational.Core.Repositories;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Services;
using ArturRios.Heimdall.Data.Configuration;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using ArturRios.Util.WebApi.Middleware;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     A write of a customer's account that fails inside the cascade of their deletion
///     (<c>ICustomerScopeCascade</c>), against the real database. A request is answered as it is when one of the
///     handler's own repository writes fails, with the status <c>DataAccessMessageMap</c> gives the failure, and
///     keeps nothing; the anonymisation pass, which is answered to nobody, reports the failure in its run and
///     leaves the person to its next one.
/// </summary>
/// <remarks>
///     The account's row is locked by the time the cascade writes it, so no other transaction can make that write
///     wait or miss its row: the failure is injected, as <see cref="SingleUseWriteFailureTests" /> injects its
///     own (<see cref="FailingCommand" />), where <see cref="DeadlockVictimTests" /> ends the cascade's two deletes
///     in a real deadlock. A request runs through HTTP, in a host whose every context carries the fault.
/// </remarks>
[Collection(nameof(FunctionalCollection))]
public class CustomerScopeCascadeFailureTests(PostgresFixture db)
{
    /// <summary>Older than any date another class seeds, so the pass takes this class's person first.</summary>
    private static readonly DateTime s_longAgo = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [FunctionalTheory]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage)]
    [InlineData(false, HttpStatusCode.BadRequest, RelationalErrors.GenericMessage)]
    public async Task GivenTheAccountsWriteFails_WhenItsHolderIsDeleted_ThenItAnswersAsARepositoryFailureAndARetryGoesThrough(
        bool transient, HttpStatusCode status, string error)
    {
        // Given a customer with a billed scope they alone own, and a fault on the write that takes the account's plan
        var customer = await CustomerAsync();
        var fault = new FailingCommand("UPDATE", "customer_account", transient: transient);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When (UC-09)
        using var failed = await api.Host.Client.DeleteAsync($"/api/persons/{customer.Holder.PublicId}");

        // Then the answer is the one a handler gives the same failure of a write of its own, and nothing is kept
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(failed, status, error);
        Assert.Empty(api.Unhandled.Entries);
        await AssertUntouchedAsync(customer);

        // And sent again, it goes through
        using var retry = await api.Host.Client.DeleteAsync($"/api/persons/{customer.Holder.PublicId}");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.True((await PersonAsync(customer.Holder))!.IsDeleted);
        Assert.True((await ScopeAsync(customer.Sole))!.IsDeleted);
        Assert.Equal(CustomerAccountStatuses.NoPlan, (await AccountAsync(customer.Account))!.Status);
    }

    [FunctionalFact]
    public async Task GivenTheAccountsWriteFails_WhenItsHolderRequestsErasure_ThenItAnswers503AndARetryGoesThrough()
    {
        // Given
        var customer = await CustomerAsync();
        var fault = new FailingCommand("UPDATE", "customer_account", transient: true);
        using var api = StartApi(fault);
        api.Host.Authorize(TestTokens.For(customer.Holder.PublicId, (int)Roles.ScopeAdmin));

        // When (UC-42)
        using var failed = await api.Host.Client.PostAsJsonAsync(
            "/api/auth/erasure-request", new { password = Seeds.Password });

        // Then no request is recorded and nobody is suspended
        Assert.True(fault.Fired);
        await AssertFailedWithAsync(failed, HttpStatusCode.ServiceUnavailable, RelationalErrors.TransientMessage);
        Assert.Empty(api.Unhandled.Entries);
        await AssertUntouchedAsync(customer);
        Assert.Null((await PersonAsync(customer.Holder))!.ErasureRequestedAt);

        // And sent again, it goes through
        using var retry = await api.Host.Client.PostAsJsonAsync(
            "/api/auth/erasure-request", new { password = Seeds.Password });
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var holder = (await PersonAsync(customer.Holder))!;
        Assert.NotNull(holder.ErasureRequestedAt);
        Assert.True(holder.IsDeleted);
        Assert.True((await ScopeAsync(customer.Sole))!.IsDeleted);
    }

    // The scheduled pass is not a request: a cascade that fails ends that person's transaction, the run says so,
    // and the next run takes the person again. Unchanged by how the cascade hands its failure over.

    [FunctionalFact]
    public async Task GivenTheScopesDeletionFails_WhenTheAnonymisationPassRuns_ThenThePersonIsLeftWholeForTheNextRun()
    {
        // Given a customer deleted long ago, past the window, whose scope's deletion fails
        var customer = await CustomerAsync();
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == customer.Holder.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.IsDeleted, true)
                .SetProperty(x => x.DeletedAt, s_longAgo));
        }

        var fault = new FailingCommand("DELETE", "scope");
        var logs = new RecordingLogger<AnonymiseExpiredDeletionsCommandHandler>();

        // When
        await using (var context = db.CreateContext(fault))
        {
            var run = await IdentityAnonymisationTests.Handler(context, logger: logs)
                .HandleAsync(new AnonymiseExpiredDeletionsCommand());

            // Then the run reports that it was interrupted, and does not name the person as anonymised
            Assert.True(fault.Fired);
            Assert.Contains(RetentionMessages.AnonymisationInterrupted, run.Errors);
            Assert.DoesNotContain(customer.Holder.PublicId, run.Data!.AnonymisedIds);

            // And what it logs carries the delete's errors, as the repository returned them (#425)
            var thrown = Assert.Single(logs.Exceptions.OfType<WriteFailedException>());
            Assert.Equal([RelationalErrors.GenericMessage], thrown.Errors);
        }

        // And nothing of the person's erasure was kept
        Assert.Null((await PersonAsync(customer.Holder))!.AnonymisedAt);
        Assert.NotNull(await ScopeAsync(customer.Sole));
        Assert.NotNull(await PersonAsync(customer.SoleMember));
        Assert.Equal(customer.Holder.Id, (await AccountAsync(customer.Account))!.PersonId);

        // And the next run erases them, with their scope and their account
        await using (var context = db.CreateContext())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        Assert.NotNull((await PersonAsync(customer.Holder))!.AnonymisedAt);
        Assert.Null(await ScopeAsync(customer.Sole));
        Assert.Null(await AccountAsync(customer.Account));
    }

    [FunctionalFact]
    public async Task GivenTheAccountsWriteFails_WhenTheAnonymisationPassRetriesABlockedErasure_ThenThePersonIsNotSuspendedUntilTheNextRun()
    {
        // Given a customer whose erasure was blocked when they asked and no longer is, and a fault on the write that
        // takes their account's plan
        var customer = await CustomerAsync();
        await using (var context = db.CreateContext())
        {
            await context.Persons.Where(x => x.Id == customer.Holder.Id).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ErasureRequestedAt, s_longAgo)
                .SetProperty(x => x.ErasureBlockedReason, ErasureMessages.BlockedByLastScopeOwnership));
        }

        var fault = new FailingCommand("UPDATE", "customer_account", transient: true);
        var logs = new RecordingLogger<AnonymiseExpiredDeletionsCommandHandler>();

        // When
        await using (var context = db.CreateContext(fault))
        {
            var run = await IdentityAnonymisationTests.Handler(context, logger: logs)
                .HandleAsync(new AnonymiseExpiredDeletionsCommand());

            // Then the run reports the retry that failed
            Assert.True(fault.Fired);
            Assert.Contains(RetentionMessages.BlockedErasureRetryFailed, run.Errors);

            // And what it logs carries the update's errors, as the repository returned them (#425)
            var thrown = Assert.Single(logs.Exceptions.OfType<WriteFailedException>());
            Assert.Equal([RelationalErrors.TransientMessage], thrown.Errors);
        }

        // And the person is not suspended, with their scope and their account as they were
        Assert.NotNull((await PersonAsync(customer.Holder))!.ErasureBlockedReason);
        await AssertUntouchedAsync(customer);

        // And the next run suspends them
        await using (var context = db.CreateContext())
        {
            await IdentityAnonymisationTests.Handler(context).HandleAsync(new AnonymiseExpiredDeletionsCommand());
        }

        var holder = (await PersonAsync(customer.Holder))!;
        Assert.True(holder.IsDeleted);
        Assert.Null(holder.ErasureBlockedReason);
    }

    private sealed record Customer(CustomerAccount Account, Person Holder, Scope Sole, Person SoleMember);

    /// <summary>A customer on a plan, with one billed scope they alone own and one User in it.</summary>
    private async Task<Customer> CustomerAsync()
    {
        var account = await CustomerSeeds.AccountAsync(db);
        var sole = await CustomerSeeds.BilledScopeAsync(db, account);
        var member = await Seeds.PersonAsync(db, Roles.User, new PersonOptions { MemberOf = sole });

        return new Customer(account, await CustomerSeeds.HolderAsync(db, account), sole, member);
    }

    /// <summary>The customer is live, on their plan, and their scope and its member are live.</summary>
    private async Task AssertUntouchedAsync(Customer customer)
    {
        Assert.False((await PersonAsync(customer.Holder))!.IsDeleted);
        Assert.False((await ScopeAsync(customer.Sole))!.IsDeleted);
        Assert.False((await PersonAsync(customer.SoleMember))!.IsDeleted);

        var account = (await AccountAsync(customer.Account))!;
        Assert.Equal(CustomerAccountStatuses.Active, account.Status);
        Assert.Equal(Plan.StarterId, account.PlanId);
        Assert.Equal(customer.Holder.Id, account.PersonId);
    }

    /// <summary>The envelope a handler answers a failed write with: a null <c>data</c> and the one error.</summary>
    private static async Task AssertFailedWithAsync(HttpResponseMessage response, HttpStatusCode status, string error)
    {
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(status == response.StatusCode, $"{(int)response.StatusCode}: {body}");

        var envelope = JsonDocument.Parse(body).RootElement;
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal([error], envelope.GetProperty("errors").EnumerateArray().Select(x => x.GetString()));
        Assert.False(envelope.GetProperty("success").GetBoolean());
    }

    private async Task<Person?> PersonAsync(Person person)
    {
        await using var context = db.CreateContext();
        return await context.Persons.AsNoTracking().SingleOrDefaultAsync(x => x.Id == person.Id);
    }

    private async Task<Scope?> ScopeAsync(Scope scope)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.AsNoTracking().SingleOrDefaultAsync(x => x.Id == scope.Id);
    }

    private async Task<CustomerAccount?> AccountAsync(CustomerAccount account)
    {
        await using var context = db.CreateContext();
        return await context.CustomerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == account.Id);
    }

    /// <summary>
    ///     A host whose every request context carries <paramref name="fault" />, with the exception middleware's
    ///     logger recorded: a failure answered by the handler never reaches it.
    /// </summary>
    private static Api StartApi(FailingCommand fault)
    {
        var unhandled = new RecordingLogger<ExceptionMiddleware>();
        var host = WebApiHost<Program>.Start(new WebApiHostOptions
        {
            EnvironmentName = "local",
            ConfigureServices = services =>
            {
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(fault));
                services.AddSingleton<ILogger<ExceptionMiddleware>>(unhandled);
            }
        });

        return new Api(host, unhandled);
    }

    private sealed record Api(WebApiHost<Program> Host, RecordingLogger<ExceptionMiddleware> Unhandled) : IDisposable
    {
        public void Dispose() => Host.Dispose();
    }
}
