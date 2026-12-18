using ArturRios.Billing;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Command.Tests.Support;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Domain.Enums;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.Shared.Services;
using ArturRios.Util.Test.Attributes;
using ArturRios.Util.Test.Mock;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for ForgetPendingCheckoutCommandHandler (UC-84): a System Admin forgets an account's pending checkout
// once the provider says nothing more can be paid through it, by a conditional write of the checkout's columns
// alone. The write against PostgreSQL, the route and the audit trail are proven by CustomerAccountForgetCheckoutTests.
public class ForgetPendingCheckoutCommandHandlerTests
{
    private const string Provider = "moneta";
    private const string CheckoutId = "chk_stranded";

    private static readonly DateTime s_now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private readonly AsyncFakeRepository<CustomerAccount, long> _accounts = new();
    private readonly Mock<IBillingProvider> _provider = new();

    public ForgetPendingCheckoutCommandHandlerTests()
    {
        _provider.SetupGet(x => x.Name).Returns(Provider);
        AnswerState(CheckoutStates.Paid);
    }

    private ForgetPendingCheckoutCommandHandler Handler(bool billingOn = true, InMemoryAtomicWrites? writes = null)
    {
        var limits = new Mock<ICustomerLimits>();
        limits.Setup(x => x.UsageAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerUsage(0, 0));
        var billing = billingOn ? new BillingOptions { Provider = Provider } : new BillingOptions();

        return new ForgetPendingCheckoutCommandHandler(
            _accounts,
            new CustomerAccountViews(_accounts, limits.Object, billing, _provider.Object),
            writes ?? InMemoryAtomicWrites.Instance,
            billing,
            _provider.Object,
            new FixedClock(s_now),
            NullLogger<ForgetPendingCheckoutCommandHandler>.Instance);
    }

    private void AnswerState(CheckoutStates state) =>
        _provider.Setup(x => x.GetCheckoutStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BillingResult<CheckoutStatus>.Ok(new CheckoutStatus(state, state.ToString().ToLowerInvariant())));

    private async Task<CustomerAccount> SeedAsync(Action<CustomerAccount>? change = null)
    {
        var account = new CustomerAccount
        {
            PublicId = Guid.NewGuid(),
            Person = new Person { PublicId = Guid.NewGuid(), Name = "Ada", Email = "ada@test.local" },
            PersonId = Random.Shared.NextInt64(1, long.MaxValue),
            Status = CustomerAccountStatuses.NoPlan,
            CreatedAt = s_now.AddDays(-30)
        };
        account.RecordCheckout(Provider, CheckoutId, s_now.AddDays(-1));
        change?.Invoke(account);
        await _accounts.CreateAsync(account);

        return account;
    }

    private static ForgetPendingCheckoutCommand For(CustomerAccount account) => new() { AccountId = account.PublicId };

    [UnitFact]
    public async Task GivenAPaidCheckout_WhenForgettingIt_ThenTheAccountForgetsItAndTheAnswerSaysSo()
    {
        // Given
        var account = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Equal([CustomerAccountMessages.PendingCheckoutForgotten], output.Messages);
        Assert.Null(account.PendingCheckoutId);
        Assert.Null(account.PendingCheckoutProvider);
        Assert.Null(account.PendingCheckoutAt);
        Assert.Equal(s_now, account.UpdatedAt);
        Assert.Equal(account.PublicId, output.Data!.Id);
        _provider.Verify(x => x.GetCheckoutStateAsync(CheckoutId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [UnitTheory]
    [InlineData(CheckoutStates.Failed)]
    [InlineData(CheckoutStates.Expired)]
    [InlineData(CheckoutStates.Canceled)]
    public async Task GivenACheckoutNothingCanBePaidThrough_WhenForgettingIt_ThenItIsForgotten(CheckoutStates state)
    {
        // Given
        AnswerState(state);
        var account = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then
        Assert.True(output.Success, string.Join("; ", output.Errors));
        Assert.Null(account.PendingCheckoutId);
    }

    [UnitTheory]
    [InlineData(CheckoutStates.Open, CustomerAccountMessages.CheckoutStillOpen)]
    [InlineData(CheckoutStates.Processing, CustomerAccountMessages.CheckoutPaymentProcessing)]
    public async Task GivenACheckoutThatCanStillBePaid_WhenForgettingIt_ThenRefusedAndKept(
        CheckoutStates state, string refusal)
    {
        // Given
        AnswerState(state);
        var account = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then — forgetting it would let the customer pay it and a new checkout too
        Assert.Equal([refusal], output.Errors);
        Assert.Equal(CheckoutId, account.PendingCheckoutId);
        _provider.Verify(
            x => x.CancelCheckoutAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [UnitFact]
    public async Task GivenTheProviderUnreachable_WhenForgettingACheckout_ThenBillingUnavailableAndKept()
    {
        // Given
        _provider.Setup(x => x.GetCheckoutStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BillingResult<CheckoutStatus>.Unavailable());
        var account = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then — a state the system doesn't know is never guessed
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], output.Errors);
        Assert.Equal(CheckoutId, account.PendingCheckoutId);
    }

    [UnitFact]
    public async Task GivenTheProviderRefusesToRead_WhenForgettingACheckout_ThenBillingUnavailableAndKept()
    {
        // Given
        _provider.Setup(x => x.GetCheckoutStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BillingResult<CheckoutStatus>.Rejected("checkout.not_found"));
        var account = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], output.Errors);
        Assert.Equal(CheckoutId, account.PendingCheckoutId);
    }

    [UnitFact]
    public async Task GivenAnUnknownAccount_WhenForgettingItsCheckout_ThenAccountNotFound()
    {
        // When
        var output = await Handler().HandleAsync(new ForgetPendingCheckoutCommand { AccountId = Guid.NewGuid() });

        // Then
        Assert.Equal([CustomerAccountMessages.AccountNotFound], output.Errors);
    }

    [UnitFact]
    public async Task GivenBillingOff_WhenForgettingACheckout_ThenBillingUnavailableAndTheProviderIsNotAsked()
    {
        // Given
        var account = await SeedAsync();

        // When
        var output = await Handler(billingOn: false).HandleAsync(For(account));

        // Then
        Assert.Equal([CustomerAccountMessages.BillingUnavailable], output.Errors);
        Assert.Equal(CheckoutId, account.PendingCheckoutId);
        _provider.Verify(x => x.GetCheckoutStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenNoPendingCheckout_WhenForgettingOne_ThenNoPendingCheckout()
    {
        // Given
        var account = await SeedAsync(a => a.ForgetCheckout());

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then
        Assert.Equal([CustomerAccountMessages.NoPendingCheckout], output.Errors);
        _provider.Verify(x => x.GetCheckoutStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenACheckoutAnotherProviderGave_WhenForgettingIt_ThenNoPendingCheckout()
    {
        // Given — another provider's id names nothing at the configured one, and blocks no checkout
        var account = await SeedAsync(a => a.RecordCheckout("retired", "chk_retired", s_now.AddDays(-9)));

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then
        Assert.Equal([CustomerAccountMessages.NoPendingCheckout], output.Errors);
        Assert.Equal("chk_retired", account.PendingCheckoutId);
    }

    [UnitFact]
    public async Task GivenASubscription_WhenForgettingTheCheckout_ThenRefusedAsSubscribed()
    {
        // Given
        var account = await SeedAsync(a =>
        {
            a.BillingSubscriptionId = "sub_live";
            a.BillingProvider = Provider;
        });

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then
        Assert.Equal([CustomerAccountMessages.SubscribedNoPendingCheckout], output.Errors);
        Assert.Equal(CheckoutId, account.PendingCheckoutId);
        _provider.Verify(x => x.GetCheckoutStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [UnitFact]
    public async Task GivenTheSubscriptionAppliedWhileTheProviderWasAsked_WhenForgetting_ThenChangedMeanwhileAndKept()
    {
        // Given — the paid checkout's event arrives between the provider's answer and the write
        var account = await SeedAsync();
        var writes = new InMemoryAtomicWrites
        {
            BeforeAccountWrite = a =>
            {
                a.ForgetCheckout();
                a.BillingSubscriptionId = "sub_arrived";
                a.BillingProvider = Provider;
            }
        };

        // When
        var output = await Handler(writes: writes).HandleAsync(For(account));

        // Then — the subscription the event wrote stands
        Assert.Equal([CustomerAccountMessages.AccountChangedMeanwhile], output.Errors);
        Assert.Equal("sub_arrived", account.BillingSubscriptionId);
    }

    [UnitFact]
    public async Task GivenANewCheckoutRecordedWhileTheProviderWasAsked_WhenForgetting_ThenChangedMeanwhileAndTheNewOneIsKept()
    {
        // Given — the customer started another checkout meanwhile: the provider was asked about the old one only
        var account = await SeedAsync();
        var writes = new InMemoryAtomicWrites
        {
            BeforeAccountWrite = a => a.RecordCheckout(Provider, "chk_new", s_now)
        };

        // When
        var output = await Handler(writes: writes).HandleAsync(For(account));

        // Then
        Assert.Equal([CustomerAccountMessages.AccountChangedMeanwhile], output.Errors);
        Assert.Equal("chk_new", account.PendingCheckoutId);
    }

    [UnitFact]
    public async Task GivenAForgottenCheckout_WhenAudited_ThenASideEffectNamesTheCheckout()
    {
        // Given
        var account = await SeedAsync();

        // When
        var output = await Handler().HandleAsync(For(account));

        // Then — the id goes to the trail, never to the response
        IAuditedSideEffects sideEffects = output.Data!;
        Assert.Equal(
            [new AuditedSideEffect($"{CustomerAccountAuditActions.PendingCheckoutForgottenPrefix}{CheckoutId}", account.PublicId)],
            sideEffects.AuditedSideEffectEntries(account.PublicId));
    }

    [UnitFact]
    public void GivenAnAccountOutputOfAnotherWrite_WhenAudited_ThenItHasNoSideEffect()
    {
        // Given
        IAuditedSideEffects output = new CustomerAccountCommandOutput { Id = Guid.NewGuid() };

        // Then
        Assert.Empty(output.AuditedSideEffects());
    }

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
