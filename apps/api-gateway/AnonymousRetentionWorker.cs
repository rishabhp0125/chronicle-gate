namespace ChronicleGate.Gateway;

// Housekeeping only while this opted-in host is running. No external timer,
// network wake-up or catch-up loop. The store owns all deletion eligibility,
// restrictive schema checks, database-time expiry and cross-replica admission locking.
internal sealed class AnonymousRetentionWorker(
    GatewayAnonymousDemo gateway, ILogger<AnonymousRetentionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Malformed/missing configuration must not cause maintenance or migration.
        if (!gateway.RetentionAvailable) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            using (var sweep = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                sweep.CancelAfter(Deadline);
                try
                {
                    await gateway.RetireExpiredAsync(sweep.Token);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // Exception messages may contain DB or connection context. Never log them.
                    logger.LogWarning("Anonymous demo retention sweep did not complete.");
                }
            }
            // Wait after completion so even a slow or failed sweep cannot overlap
            // or produce an immediate retry storm. Graceful host stop cancels the wait.
            await Task.Delay(Delay, stoppingToken);
        }
    }
}
