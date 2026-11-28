using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.SharedKernel.Results;

namespace Trellis.Persistence.Identity;

internal sealed class RefreshTokenStore(
    AppDbContext context,
    TimeProvider timeProvider,
    ILogger<RefreshTokenStore> logger) : IRefreshTokenStore
{
    public Task StoreAsync(Guid userId, string tokenHash, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
    {
        // Tracked only: ports never commit. The command's UnitOfWork decorator saves it together with
        // everything else the command did, and a command that fails afterwards leaves no orphan token.
        context.Set<RefreshToken>().Add(new RefreshToken
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            TokenHash = tokenHash,
            ExpiresAtUtc = expiresAtUtc,
        });

        return Task.CompletedTask;
    }

    public async Task<Result<Guid>> ConsumeAsync(string tokenHash, CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        // Single conditional UPDATE, not read-check-write: of two concurrent presentations of the same
        // token, exactly one can flip ConsumedAtUtc from NULL — the other sees zero rows and is rejected.
        // A revoked token is never consumed.
        int consumed = await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash && t.ConsumedAtUtc == null && t.RevokedAtUtc == null && t.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.ConsumedAtUtc, now), cancellationToken);

        if (consumed == 0)
        {
            await NoteWhyItWasRefusedAsync(tokenHash, cancellationToken);
            return Result.Failure<Guid>(AuthErrors.InvalidRefreshToken);
        }

        return await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => t.UserId)
            .FirstAsync(cancellationToken);
    }

    // Only a token not yet consumed: one that was rotated stays a replay. Logout is anonymous, and marking a
    // rotated token revoked here would let whoever stole and rotated it log it out, so that its owner's next
    // presentation of it no longer revoked the stolen chain.
    public async Task RevokeAsync(string tokenHash, CancellationToken cancellationToken)
        => await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash && t.ConsumedAtUtc == null && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(t => t.RevokedAtUtc, timeProvider.GetUtcNow()),
                cancellationToken);

    public async Task<int> RevokeAllAsync(Guid userId, CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        // Every token of the user not yet consumed: the sessions this ends, and the count it answers.
        int revoked = await context.Set<RefreshToken>()
            .Where(t => t.UserId == userId && t.ConsumedAtUtc == null && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RevokedAtUtc, now), cancellationToken);

        // Then the ones already rotated. No refresh accepts them, but each would be a replay if a copy turned
        // up, and would revoke the sessions started after this revocation: marked revoked, they are refused
        // and revoke nothing. In this order a token whose rotation won the race against the first statement
        // is caught by the second.
        await context.Set<RefreshToken>()
            .Where(t => t.UserId == userId && t.ConsumedAtUtc != null && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RevokedAtUtc, now), cancellationToken);

        return revoked;
    }

    /// <summary>
    /// The caller gets the same answer for every refused token; what differs is what the refusal means, and the
    /// revoked marker is read first. A token that was revoked (a logout, a sign-out everywhere, a replay's own
    /// revocation) is only noted: its owner, or the replay, gave it up, so presenting it tells us someone still
    /// holds it and nothing about the user's other sessions. A token that was rotated and not revoked since is the
    /// stolen-token signal (OAuth security BCP): every token of its user is revoked, this one included, so a rotated
    /// token signs its user out once. An expired or unknown token is neither.
    /// </summary>
    private async Task NoteWhyItWasRefusedAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var refused = await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => new { t.UserId, t.ConsumedAtUtc, t.RevokedAtUtc })
            .FirstOrDefaultAsync(cancellationToken);

        if (refused is { RevokedAtUtc: not null })
        {
            SecurityEventLog.RevokedRefreshTokenPresented(logger, refused.UserId);
        }
        else if (refused is { ConsumedAtUtc: not null })
        {
            int revoked = await RevokeAllAsync(refused.UserId, cancellationToken);
            SecurityEventLog.RefreshTokenReplayDetected(logger, refused.UserId, revoked);
        }
    }
}
