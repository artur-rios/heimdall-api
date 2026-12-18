using ArturRios.Billing;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Query.Handlers;
using ArturRios.Heimdall.Query.Input;
using ArturRios.Heimdall.Query.Input.Validation;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using FluentValidation.TestHelper;
using Moq;

namespace ArturRios.Heimdall.Query.Tests;

// Unit tests for ListCustomerAccountsQueryHandler (UC-81's list) and its validator: the status filter is the
// effective status — a lapsed free plan or a holderless account is noPlan whatever is stored — oldest first.
public class ListCustomerAccountsQueryHandlerTests
{
    private readonly AsyncFakeRepository<CustomerAccount, long> _accounts = new();

    private ListCustomerAccountsQueryHandler Handler(bool billingOn = false)
    {
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(x => x.UsageAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerUsage(2, 7));
        var provider = new NullBillingProvider();
        var billing = billingOn ? new BillingOptions { Provider = provider.Name } : new BillingOptions();
        return new ListCustomerAccountsQueryHandler(
            new CustomerAccountViews(_accounts, limits.Object, billing, provider), new ListCustomerAccountsQueryValidator());
    }

    private static ListCustomerAccountsQuery Query(string? status = null) =>
        new() { PageNumber = 1, PageSize = 20, Status = status };

    private async Task<CustomerAccount> SeedAsync(
        CustomerAccountStatuses status, int ageDays, bool holder = true, bool complimentary = false,
        DateTime? until = null)
    {
        var account = new CustomerAccount
        {
            Person = holder ? new Person { PublicId = Guid.NewGuid(), Name = "Ada", Email = "ada@test.local" } : null,
            PersonId = holder ? Random.Shared.NextInt64(1, long.MaxValue) : null,
            PlanId = status == CustomerAccountStatuses.Active ? Plan.GrowthId : null,
            Plan = status == CustomerAccountStatuses.Active
                ? new Plan { Id = Plan.GrowthId, Code = "growth", Name = "Growth", MaxScopes = 3, MaxUsers = 1000 }
                : null,
            Status = status,
            IsComplimentary = complimentary,
            ComplimentaryUntil = until,
            CreatedAt = DateTime.UtcNow.AddDays(-ageDays)
        };
        await _accounts.CreateAsync(account);
        return account;
    }

    [UnitFact]
    public async Task GivenAccounts_WhenListingActive_ThenOnlyEffectivelyActiveOldestFirst()
    {
        var newer = await SeedAsync(CustomerAccountStatuses.Active, 1);
        var older = await SeedAsync(CustomerAccountStatuses.Active, 5);
        await SeedAsync(CustomerAccountStatuses.NoPlan, 3);
        await SeedAsync(CustomerAccountStatuses.Active, 2, complimentary: true, until: DateTime.UtcNow.AddDays(-1));
        await SeedAsync(CustomerAccountStatuses.Active, 4, holder: false);

        var output = await Handler().HandleAsync(Query("active"));

        Assert.True(output.Success);
        Assert.Equal([older.PublicId, newer.PublicId], output.Data!.Select(x => x.Id));
        Assert.All(output.Data!, x => Assert.Equal("active", x.Status));
    }

    [UnitFact]
    public async Task GivenAHolderlessAccount_WhenListingNoPlan_ThenItIsThereWithTheNoPlanOne()
    {
        await SeedAsync(CustomerAccountStatuses.Active, 1);
        await SeedAsync(CustomerAccountStatuses.Active, 2, complimentary: true, until: DateTime.UtcNow.AddDays(-1));
        var holderless = await SeedAsync(CustomerAccountStatuses.Active, 3, holder: false);
        var none = await SeedAsync(CustomerAccountStatuses.NoPlan, 4);

        var output = await Handler().HandleAsync(Query("noPlan"));

        Assert.Equal([none.PublicId, holderless.PublicId], output.Data!.Select(x => x.Id));
        Assert.All(output.Data!, x => Assert.Null(x.Plan));
    }

    [UnitFact]
    public async Task GivenALapsedGrant_WhenListingPastDue_ThenItIsThereWithItsPlan()
    {
        await SeedAsync(CustomerAccountStatuses.Active, 1);
        var lapsed = await SeedAsync(CustomerAccountStatuses.Active, 2, complimentary: true,
            until: DateTime.UtcNow.AddDays(-1));

        var output = await Handler().HandleAsync(Query("pastDue"));

        Assert.Equal([lapsed.PublicId], output.Data!.Select(x => x.Id));
        Assert.All(output.Data!, x => Assert.NotNull(x.Plan));
    }

    [UnitFact]
    public async Task GivenNoStatus_WhenListing_ThenEveryAccountWithItsUsage()
    {
        var account = await SeedAsync(CustomerAccountStatuses.Active, 1);
        await SeedAsync(CustomerAccountStatuses.NoPlan, 2);

        var output = await Handler().HandleAsync(Query());

        Assert.Equal(2, output.Data!.Count);
        var listed = output.Data!.Single(x => x.Id == account.PublicId);
        Assert.Equal("growth", listed.Plan);
        Assert.Equal("Growth", listed.PlanName);
        Assert.Equal(3, listed.MaxScopes);
        Assert.Equal(2, listed.Scopes);
        Assert.Equal(7, listed.Users);
        Assert.Equal(account.Person!.PublicId, listed.PersonId);
    }

    [UnitTheory]
    [InlineData("gold")]
    [InlineData("Active ")]
    public void GivenAnUnknownStatus_WhenValidating_ThenStatusUnknown(string status)
    {
        var result = new ListCustomerAccountsQueryValidator().TestValidate(Query(status));

        result.ShouldHaveValidationErrorFor(x => x.Status).WithErrorMessage(CustomerAccountMessages.StatusUnknown);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("noPlan")]
    [InlineData("active")]
    [InlineData("pastDue")]
    [InlineData("suspended")]
    public void GivenAKnownOrNoStatus_WhenValidating_ThenItIsValid(string? status)
    {
        var result = new ListCustomerAccountsQueryValidator().TestValidate(Query(status));

        result.ShouldNotHaveAnyValidationErrors();
    }

    [UnitFact]
    public async Task GivenAPendingCheckoutAtTheConfiguredProvider_WhenListing_ThenItIsShownWithWhenItStarted()
    {
        // Given
        var startedAt = new DateTime(2026, 12, 17, 9, 30, 0, DateTimeKind.Utc);
        var pending = await SeedAsync(CustomerAccountStatuses.NoPlan, 2);
        pending.RecordCheckout(new NullBillingProvider().Name, "chk_pending", startedAt);
        await SeedAsync(CustomerAccountStatuses.NoPlan, 1);

        // When
        var output = await Handler(billingOn: true).HandleAsync(Query());

        // Then — UC-81 offers the System Admin to forget it (UC-84)
        Assert.True(output.Success);
        var listed = output.Data!.ToList();
        Assert.True(listed[0].PendingCheckout);
        Assert.Equal(startedAt, listed[0].PendingCheckoutAt);
        Assert.False(listed[1].PendingCheckout);
        Assert.Null(listed[1].PendingCheckoutAt);
    }

    [UnitFact]
    public async Task GivenAPendingCheckoutAnotherProviderGave_WhenListing_ThenNoneIsShown()
    {
        // Given — another provider's checkout blocks no checkout, so there is nothing to forget
        var account = await SeedAsync(CustomerAccountStatuses.NoPlan, 1);
        account.RecordCheckout("retired", "chk_retired", DateTime.UtcNow.AddDays(-3));

        // When
        var output = await Handler(billingOn: true).HandleAsync(Query());

        // Then
        var listed = Assert.Single(output.Data!);
        Assert.False(listed.PendingCheckout);
        Assert.Null(listed.PendingCheckoutAt);
    }

    [UnitFact]
    public async Task GivenBillingOff_WhenListingAnAccountWithAPendingCheckout_ThenNoneIsShown()
    {
        // Given — with billing off no provider can be asked about it, and no checkout can start
        var account = await SeedAsync(CustomerAccountStatuses.NoPlan, 1);
        account.RecordCheckout("moneta", "chk_pending", DateTime.UtcNow.AddDays(-1));

        // When
        var output = await Handler().HandleAsync(Query());

        // Then
        Assert.False(Assert.Single(output.Data!).PendingCheckout);
    }
}
