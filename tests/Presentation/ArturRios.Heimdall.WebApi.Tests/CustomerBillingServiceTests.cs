using ArturRios.Billing;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Billing;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Heimdall.WebApi.Retention;
using ArturRios.Mediator.Command;
using ArturRios.Mediator.Command.Interfaces;
using ArturRios.Output;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArturRios.Heimdall.WebApi.Tests;

/// <summary>
///     What <see cref="CustomerBillingService" /> reports for a run (FR-BI-20..24), and that the host schedules it
///     whether billing is on or off.
/// </summary>
public class CustomerBillingServiceTests
{
    private sealed class StubHandler(DataOutput<RunCustomerBillingCommandOutput?> result)
        : ICommandHandlerAsync<RunCustomerBillingCommand, RunCustomerBillingCommandOutput>
    {
        public Task<DataOutput<RunCustomerBillingCommandOutput?>> HandleAsync(
            RunCustomerBillingCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class Service(IServiceScopeFactory factory, BillingOptions? billing = null)
        : CustomerBillingService(factory, billing ?? new BillingOptions(), NullLogger<CustomerBillingService>.Instance)
    {
        public Task<ScheduledPassResult> Run(IServiceProvider scope) => RunAsync(scope);

        public string Description => StartupDescription;
    }

    private static async Task<(ScheduledPassResult Result, Service Service)> RunAsync(
        DataOutput<RunCustomerBillingCommandOutput?> handled)
    {
        var provider = new ServiceCollection()
            .AddScoped<CommandMediator>()
            .AddScoped<ICommandHandlerAsync<RunCustomerBillingCommand, RunCustomerBillingCommandOutput>>(
                _ => new StubHandler(handled))
            .BuildServiceProvider();
        var service = new Service(provider.GetRequiredService<IServiceScopeFactory>());

        return (await service.Run(provider), service);
    }

    private static DataOutput<RunCustomerBillingCommandOutput?> Ok(RunCustomerBillingCommandOutput data) =>
        DataOutput<RunCustomerBillingCommandOutput?>.New.WithData(data);

    [UnitFact]
    public async Task GivenNothingToDo_WhenRun_ThenQuiet()
    {
        var (result, _) = await RunAsync(Ok(new RunCustomerBillingCommandOutput()));

        Assert.Null(result.Summary);
        Assert.False(result.Failed);
        Assert.Equal(0, result.RowsProcessed);
    }

    [UnitFact]
    public async Task GivenTransitions_WhenRun_ThenTheSummaryNamesTheCounts()
    {
        var (result, _) = await RunAsync(Ok(new RunCustomerBillingCommandOutput
        {
            GrantsEnded = 1,
            Suspended = 2,
            ReturnedToNoPlan = 3,
            ScopesDeleted = 4,
            DeletionsCompleted = 5,
            NoticesSent = 6,
            NoticeFailures = 7,
            CancelFailures = 0,
            CanceledButRestored = 0,
            AccountsFailed = 0
        }));

        Assert.False(result.Failed);
        Assert.Equal(1 + 2 + 3 + 5 + 6, result.RowsProcessed);
        Assert.Contains("1 grants ended", result.Summary);
        Assert.Contains("2 suspended", result.Summary);
        Assert.Contains("3 returned to no plan", result.Summary);
        Assert.Contains("4 scopes deleted", result.Summary);
        Assert.Contains("5 deletions completed", result.Summary);
        Assert.Contains("6 notices sent", result.Summary);
        Assert.Contains("7 notice failures", result.Summary);
        Assert.Contains("0 cancel failures", result.Summary);
        Assert.Contains("0 canceled but restored", result.Summary);
        Assert.Contains("0 accounts failed", result.Summary);
    }

    [UnitFact]
    public async Task GivenACancelFailure_WhenRun_ThenFailed()
    {
        var data = new RunCustomerBillingCommandOutput { Suspended = 1, CancelFailures = 2 };

        var (result, _) = await RunAsync(
            DataOutput<RunCustomerBillingCommandOutput?>.New.WithData(data).WithError("2 accounts could not be canceled"));

        Assert.True(result.Failed);
        Assert.Equal(1, result.RowsProcessed);
        Assert.Contains("2 accounts could not be canceled", result.Summary);
        Assert.Contains("2 cancel failures", result.Summary);
        Assert.Contains("1 suspended", result.Summary);
    }

    [UnitFact]
    public async Task GivenAFailureWithNoOutput_WhenRun_ThenFailedWithTheErrors()
    {
        var (result, _) = await RunAsync(DataOutput<RunCustomerBillingCommandOutput?>.New.WithError("boom"));

        Assert.True(result.Failed);
        Assert.Equal(0, result.RowsProcessed);
        Assert.Contains("boom", result.Summary);
    }

    [UnitFact]
    public void GivenBillingOn_WhenDescribed_ThenItNamesTheHourAndBothPeriods()
    {
        var service = new Service(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new BillingOptions { Provider = BillingOptions.FakeProvider });

        Assert.Equal("customer-billing", service.PassName);
        Assert.Equal(
            "Customer billing scheduled every 01:00:00, with a grace period of 14 days and deletion 90 days after suspension",
            service.Description);
    }

    [UnitFact]
    public async Task GivenBillingOff_WhenDescribed_ThenItStatesTheHold()
    {
        var (_, service) = await RunAsync(Ok(new RunCustomerBillingCommandOutput()));

        Assert.Equal(
            "Customer billing scheduled every 01:00:00, with a grace period of 14 days and deletion 90 days after " +
            "suspension; billing is off, so it holds every account until a provider is configured",
            service.Description);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("fake")]
    public void GivenTheHost_WhenBuilt_ThenTheServiceIsRegistered(string? provider)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(provider is null
                ? []
                : new Dictionary<string, string?> { [BillingOptions.ProviderVariable] = provider })
            .Build();
        var services = new ServiceCollection();

        services.AddBilling(configuration, new TestHostEnvironment { EnvironmentName = "local" });

        Assert.Contains(services, d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(CustomerBillingService));
    }

    /// <summary>An <see cref="IHostEnvironment" /> to hand the registration, not the host's internal one.</summary>
    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "";

        public string ApplicationName { get; set; } = "ArturRios.Heimdall.WebApi.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
