using ArturRios.Heimdall.Command.Services;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Works through <see cref="WaitingListQueue" />: one fresh DI scope and one
///     <see cref="WaitingListProcessor" /> run per request, after the caller has been answered. One
///     request at a time; a failure is logged and the next request taken. See
///     <see cref="PasswordRecoveryDispatcher" />, which this mirrors.
/// </summary>
public sealed class WaitingListDispatcher(
    WaitingListQueue queue,
    IServiceScopeFactory scopeFactory,
    ILogger<WaitingListDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var request in queue.Reader.ReadAllAsync(stoppingToken))
            {
                await ProcessAsync(request);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown. Whatever is still queued is dropped, as in the recovery queue.
        }
    }

    private async Task ProcessAsync(WaitingListRequest request)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();

            await scope.ServiceProvider.GetRequiredService<WaitingListProcessor>().ProcessAsync(request);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "A waiting-list request could not be processed");
        }
    }
}
