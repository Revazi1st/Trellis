using Trellis.UI.Common.Services;

namespace Trellis.UI.Web;

/// <summary>
/// Per-circuit, in-memory token store for Blazor Server. Demo-grade: tokens live in the user's
/// server-side circuit (ADR-0007 flags BFF/cookies for production). Scoped == one per circuit.
/// </summary>
internal sealed class CircuitTokenStore : ITokenStore
{
    private readonly TokenGate _gate = new();
    private string? _accessToken;
    private string? _refreshToken;

    public ValueTask<string?> GetAccessTokenAsync() => ValueTask.FromResult(_accessToken);

    public ValueTask<string?> GetRefreshTokenAsync() => ValueTask.FromResult(_refreshToken);

    public ValueTask SetTokensAsync(string accessToken, string refreshToken)
    {
        _accessToken = accessToken;
        _refreshToken = refreshToken;
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync()
    {
        _accessToken = null;
        _refreshToken = null;
        return ValueTask.CompletedTask;
    }

    /// <summary>The circuit's own gate: nothing else shares its pair.</summary>
    public ValueTask<IDisposable> LockAsync(CancellationToken cancellationToken = default) => _gate.EnterAsync(cancellationToken);
}
