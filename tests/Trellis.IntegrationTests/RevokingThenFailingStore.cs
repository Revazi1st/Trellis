using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Results;

namespace Trellis.IntegrationTests;

/// <summary>The real store, except that a cut-off runs and then fails: a fault between the password and the commit.</summary>
internal sealed class RevokingThenFailingStore(IRefreshTokenStore inner) : IRefreshTokenStore
{
    public Task StoreAsync(Guid userId, string tokenHash, DateTimeOffset expiresAtUtc, SessionOrigin origin, CancellationToken cancellationToken)
        => inner.StoreAsync(userId, tokenHash, expiresAtUtc, origin, cancellationToken);

    public Task<Result<ConsumedRefreshToken>> ConsumeAsync(string tokenHash, CancellationToken cancellationToken)
        => inner.ConsumeAsync(tokenHash, cancellationToken);

    public Task RevokeAsync(string tokenHash, CancellationToken cancellationToken)
        => inner.RevokeAsync(tokenHash, cancellationToken);

    public async Task<SessionCutOff> RevokeAllAsync(Guid userId, CancellationToken cancellationToken)
    {
        _ = await inner.RevokeAllAsync(userId, cancellationToken);   // what it answered never reaches anyone: the fault follows
        throw new InvalidOperationException("Simulated: the revocation ran and the request failed before its commit.");
    }

    public async Task<SessionCutOff> RevokeAllInTransactionAsync(Guid userId, CancellationToken cancellationToken)
    {
        _ = await inner.RevokeAllInTransactionAsync(userId, cancellationToken);   // as above
        throw new InvalidOperationException("Simulated: the revocation ran and the request failed before its commit.");
    }
}
