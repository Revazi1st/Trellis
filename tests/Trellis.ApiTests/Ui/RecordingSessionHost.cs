#if (IncludeUI)
using Trellis.UI.Common.Services;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// A session host that records what a page handed it and goes nowhere: which pair a session was started with and
/// where to, and how many sessions were ended. The values are compared, never printed.
/// </summary>
internal sealed class RecordingSessionHost : ISessionHost
{
    private readonly List<(string Access, string Refresh, string? ReturnUrl)> _started = [];

    public IReadOnlyList<(string Access, string Refresh, string? ReturnUrl)> Started => _started;

    public int Ended { get; private set; }

    public Task StartSessionAsync(string accessToken, string refreshToken, string? returnUrl, CancellationToken cancellationToken = default)
    {
        _started.Add((accessToken, refreshToken, returnUrl));
        return Task.CompletedTask;
    }

    public Task EndSessionAsync(CancellationToken cancellationToken = default)
    {
        Ended++;
        return Task.CompletedTask;
    }
}
#endif
