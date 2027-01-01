namespace WslcDockerSocket.Hosting;

using Engine;

/// <summary>
/// Reads the names of containers that were renamed before this process started, which wslc's listing does not show.
/// </summary>
internal sealed partial class ContainerNameRecovery(WslcDockerEngine engine, ILogger<ContainerNameRecovery> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await engine.RecoverContainerNamesAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            // Serving requests matters more than the names of renamed containers.
            LogRecoveryFailed(logger, exception);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Could not read the names of renamed containers.")]
    private static partial void LogRecoveryFailed(ILogger logger, Exception exception);
}
