namespace Trellis.UI.Web.Authentication;

/// <summary>Once a minute: ends the sessions that ran out and drops the tickets nobody came for.</summary>
internal sealed class SessionSweeper(WebSessionStore sessions, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // WaitForNextTickAsync throws OperationCanceledException at shutdown, which BackgroundService takes as a
        // stop. Sweep's count is for the facts; nobody needs it here.
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            sessions.Sweep();
        }
    }
}
