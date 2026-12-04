using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OmniAI.Application.Marketing;

namespace OmniAI.Infrastructure.Persistence.Repositories;

internal sealed partial class CampaignScheduleWorker(IServiceScopeFactory scopes, ILogger<CampaignScheduleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Check the indexed due queue frequently; persisted workspace pacing controls the actual dispatch interval.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ICampaignStudio>().TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                PollFailed(logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The local campaign scheduler could not finish this pass.")]
    private static partial void PollFailed(ILogger logger, Exception exception);
}
