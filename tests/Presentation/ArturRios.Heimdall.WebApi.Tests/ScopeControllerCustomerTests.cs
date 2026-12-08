using System.Net;
using ArturRios.Configuration.Enums;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Tests.Support;
using ArturRios.Output;
using ArturRios.Util.Http;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Functional;
using Microsoft.EntityFrameworkCore;

namespace ArturRios.Heimdall.WebApi.Tests;

// Functional tests for a customer's scopes (UC-01, UC-03, UC-04 with FR-BI-04 and FR-BI-06): a Scope Admin holding a
// customer account creates scopes billed to it and owned by them, within the plan's scope limit, with names unique
// within the account; only the account's holder updates or soft-deletes them. A System Admin's scopes stay unbilled.
[Collection(nameof(FunctionalCollection))]
public class ScopeControllerCustomerTests(PostgresFixture db) : WebApiTest<Program>(EnvironmentType.Local)
{
    private const string Route = "/api/scopes";

    private static string UniqueName(string prefix = "shop") => $"{prefix}-{Guid.NewGuid():N}";

    private async Task<(Person Holder, CustomerAccount Account)> CustomerAsync(
        long? planId = Plan.StarterId, CustomerAccountStatuses status = CustomerAccountStatuses.Active)
    {
        var holder = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using var context = db.CreateContext();
        var account = new CustomerAccount { PersonId = holder.Id, PlanId = planId, Status = status };
        context.CustomerAccounts.Add(account);
        await context.SaveChangesAsync();
        return (holder, account);
    }

    private async Task<Scope> BilledScopeAsync(CustomerAccount account, Person owner, string? name = null)
    {
        var scope = await Seeds.ScopeAsync(db, new ScopeOptions { Name = name ?? UniqueName() });
        await using var context = db.CreateContext();
        context.Attach(scope);
        scope.CustomerAccountId = account.Id;
        context.ScopeOwners.Add(new ScopeOwner { ScopeId = scope.Id, PersonId = owner.Id });
        await context.SaveChangesAsync();
        return scope;
    }

    private void ActAs(Person person) => Authorize(TestTokens.For(person.PublicId, (int)person.RoleId));

    private Task<HttpOutput<DataOutput<CreateScopeCommandOutput?>?>> CreateAsync(string name, params Guid[] ownerIds) =>
        Gateway.PostAsync<DataOutput<CreateScopeCommandOutput?>>(Route, new { name, ownerIds });

    private async Task<Scope> StoredAsync(Guid publicId)
    {
        await using var context = db.CreateContext();
        return await context.Scopes.AsNoTracking().Include(x => x.Owners).SingleAsync(x => x.PublicId == publicId);
    }

    [FunctionalFact]
    public async Task GivenAnActiveStarterCustomer_WhenCreatingAScope_Then201BilledAndOwnedByThem()
    {
        // Given
        var (holder, account) = await CustomerAsync();
        ActAs(holder);

        // When
        var response = await CreateAsync(UniqueName());

        // Then
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal([holder.PublicId], response.Body!.Data!.OwnerIds);
        var stored = await StoredAsync(response.Body.Data.Id);
        Assert.Equal(account.Id, stored.CustomerAccountId);
        Assert.Equal(holder.Id, Assert.Single(stored.Owners).PersonId);
    }

    [FunctionalFact]
    public async Task GivenAStarterCustomerWithOneScope_WhenCreatingAnother_Then403ScopeLimitReached()
    {
        // Given
        var (holder, account) = await CustomerAsync();
        await BilledScopeAsync(account, holder);
        ActAs(holder);

        // When
        var response = await CreateAsync(UniqueName());

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.ScopeLimitReached, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenANoPlanCustomer_WhenCreatingAScope_Then403AccountNotActive()
    {
        // Given
        var (holder, _) = await CustomerAsync(planId: null, status: CustomerAccountStatuses.NoPlan);
        ActAs(holder);

        // When
        var response = await CreateAsync(UniqueName());

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.AccountNotActive, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenAScopeAdminWithoutAccount_WhenCreatingAScope_Then403()
    {
        // Given
        var scopeAdmin = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        ActAs(scopeAdmin);
        var name = UniqueName();

        // When
        var response = await CreateAsync(name);

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.NotAccountHolder, response.Body!.Errors);
        await using var context = db.CreateContext();
        Assert.False(await context.Scopes.AnyAsync(x => x.Name == name));
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenCreatingWithOwnerIds_Then400()
    {
        // Given
        var (holder, _) = await CustomerAsync();
        var other = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        ActAs(holder);

        // When
        var response = await CreateAsync(UniqueName(), other.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.OwnersNotAllowedForCustomer, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenTwoCustomers_WhenEachCreatesShop_ThenBothSucceed()
    {
        // Given — one name, two accounts (FR-BI-04)
        var name = UniqueName();
        var (first, _) = await CustomerAsync();
        var (second, _) = await CustomerAsync();

        // When
        ActAs(first);
        var firstResponse = await CreateAsync(name);
        ActAs(second);
        var secondResponse = await CreateAsync(name);

        // Then
        Assert.Equal(HttpStatusCode.Created, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Created, secondResponse.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenACustomerWithShop_WhenCreatingSHOP_Then409()
    {
        // Given
        var (holder, account) = await CustomerAsync(Plan.GrowthId);
        var existing = await BilledScopeAsync(account, holder);
        ActAs(holder);

        // When
        var response = await CreateAsync(existing.Name.ToUpperInvariant());

        // Then
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(ScopeMessages.NameAlreadyExists, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenACustomerWithAnUnbilledScopesName_WhenCreating_Then201()
    {
        // Given — a System Admin's unbilled scope does not take a name from a customer's account
        var unbilled = await Seeds.ScopeAsync(db, new ScopeOptions { Name = UniqueName() });
        var (holder, _) = await CustomerAsync();
        ActAs(holder);

        // When
        var response = await CreateAsync(unbilled.Name);

        // Then
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenUpdatingAnotherAccountsScope_Then403AndUnchanged()
    {
        // Given
        var (owner, account) = await CustomerAsync();
        var scope = await BilledScopeAsync(account, owner);
        var (stranger, _) = await CustomerAsync();
        ActAs(stranger);

        // When
        var response = await Gateway.PutAsync<DataOutput<UpdateScopeCommandOutput?>>(
            $"{Route}/{scope.PublicId}", new { name = UniqueName("renamed") });

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.NotAccountHolder, response.Body!.Errors);
        Assert.Equal(scope.Name, (await StoredAsync(scope.PublicId)).Name);
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenRenamingTheirScope_Then200()
    {
        // Given
        var (holder, account) = await CustomerAsync();
        var scope = await BilledScopeAsync(account, holder);
        ActAs(holder);
        var name = UniqueName("renamed");

        // When
        var response = await Gateway.PutAsync<DataOutput<UpdateScopeCommandOutput?>>(
            $"{Route}/{scope.PublicId}", new { name });

        // Then
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(name, (await StoredAsync(scope.PublicId)).Name);
    }

    [FunctionalFact]
    public async Task GivenACoOwnerOfABilledScope_WhenSoftDeletingIt_Then403()
    {
        // Given
        var (holder, account) = await CustomerAsync();
        var scope = await BilledScopeAsync(account, holder);
        var coOwner = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        await using (var context = db.CreateContext())
        {
            context.ScopeOwners.Add(new ScopeOwner { ScopeId = scope.Id, PersonId = coOwner.Id });
            await context.SaveChangesAsync();
        }

        ActAs(coOwner);

        // When
        var response = await Gateway.DeleteAsync<DataOutput<DeleteScopeCommandOutput?>>($"{Route}/{scope.PublicId}");

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.NotAccountHolder, response.Body!.Errors);
        Assert.False((await StoredAsync(scope.PublicId)).IsDeleted);
    }

    [FunctionalFact]
    public async Task GivenACustomer_WhenSoftDeletingTheirScope_Then200AndASlotIsFree()
    {
        // Given — a Starter account at its one scope
        var (holder, account) = await CustomerAsync();
        var scope = await BilledScopeAsync(account, holder);
        ActAs(holder);

        // When
        var deletion = await Gateway.DeleteAsync<DataOutput<DeleteScopeCommandOutput?>>($"{Route}/{scope.PublicId}");
        var creation = await CreateAsync(UniqueName());

        // Then
        Assert.Equal(HttpStatusCode.OK, deletion.StatusCode);
        Assert.True((await StoredAsync(scope.PublicId)).IsDeleted);
        Assert.Equal(HttpStatusCode.Created, creation.StatusCode);
    }

    [FunctionalFact]
    public async Task GivenASystemAdmin_WhenCreatingAScope_ThenItIsUnbilledAsBefore()
    {
        // Given
        var owner = await Seeds.PersonAsync(db, Roles.ScopeAdmin);
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await CreateAsync(UniqueName("unbilled"), owner.PublicId);

        // Then
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Null((await StoredAsync(response.Body!.Data!.Id)).CustomerAccountId);
    }

    [FunctionalFact]
    public async Task GivenASystemAdmin_WhenCreatingWithoutOwners_Then400AsBefore()
    {
        // Given
        Authorize(TestTokens.ForRole((int)Roles.SystemAdmin));

        // When
        var response = await CreateAsync(UniqueName("ownerless"));

        // Then
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(ScopeMessages.AtLeastOneOwnerRequired, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenPastDue_WhenACustomerCreatesAScope_Then403PaymentOverdue()
    {
        // Given
        var (holder, _) = await CustomerAsync(status: CustomerAccountStatuses.PastDue);
        ActAs(holder);

        // When
        var response = await CreateAsync(UniqueName());

        // Then
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.PaymentOverdue, response.Body!.Errors);
    }

    [FunctionalFact]
    public async Task GivenSuspended_WhenTheCustomerCreatesAScope_Then402AccountSuspended()
    {
        // Given
        var (holder, _) = await CustomerAsync(status: CustomerAccountStatuses.Suspended);
        ActAs(holder);

        // When
        var response = await CreateAsync(UniqueName());

        // Then
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Contains(CustomerAccountMessages.AccountSuspended, response.Body!.Errors);
    }
}
