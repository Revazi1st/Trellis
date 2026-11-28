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
        // A revoked token is never consumed, and a consumed one is never revoked: a row carries one marker at most.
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

    // Only a token that carries neither marker (one that expired unmarked included). Logout is anonymous, and a rotated token marked revoked would no longer be a replay: whoever
    // holds one copy of it could log it out, and the other copy, presented later, would not expose the chain it was
    // rotated into.
    public async Task RevokeAsync(string tokenHash, CancellationToken cancellationToken)
        => await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash && t.ConsumedAtUtc == null && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(t => t.RevokedAtUtc, timeProvider.GetUtcNow()),
                cancellationToken);

    // Every token of the user that carries neither marker: the live ones, which are the sessions this ends, and any
    // that expired unmarked, which the count includes too. A rotated token
    // stays a replay for the reason above, and because a chain that escaped this revocation (a refresh in flight,
    // docs/threat-model.md) is exposed only by a copy of a token rotated before it turning up.
    public async Task<int> RevokeAllAsync(Guid userId, CancellationToken cancellationToken)
        => await context.Set<RefreshToken>()
            .Where(t => t.UserId == userId && t.ConsumedAtUtc == null && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(t => t.RevokedAtUtc, timeProvider.GetUtcNow()),
                cancellationToken);

    /// <summary>
    /// The caller gets the same answer for every refused token; what differs is what the refusal means. A token that
    /// was rotated is the stolen-token signal (OAuth security BCP), every time it is presented: every live token of its
    /// user is revoked, not just this request refused. Nothing marks a rotated token revoked, so it stays a replay
    /// until the retention sweep removes its row. A token that was revoked (a logout, a sign-out everywhere, a
    /// replay's revocation) is only noted: its owner, or the replay, gave it up, so presenting it tells us someone
    /// still holds it and nothing about the user's other sessions. An expired or unknown token is neither.
    /// </summary>
    private async Task NoteWhyItWasRefusedAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var refused = await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => new { t.UserId, t.ConsumedAtUtc, t.RevokedAtUtc })
            .FirstOrDefaultAsync(cancellationToken);

        if (refused is { ConsumedAtUtc: not null })
        {
            int revoked = await RevokeAllAsync(refused.UserId, cancellationToken);
            SecurityEventLog.RefreshTokenReplayDetected(logger, refused.UserId, revoked);
        }
        else if (refused is { RevokedAtUtc: not null })
        {
            SecurityEventLog.RevokedRefreshTokenPresented(logger, refused.UserId);
        }
    }
}
