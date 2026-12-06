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
    public Task StoreAsync(Guid userId, string tokenHash, DateTimeOffset expiresAtUtc, SessionOrigin origin, CancellationToken cancellationToken)
    {
        // A programmer error, not an expected failure: an explicit None would be written as it is, a chain that names no
        // credential it began with.
        if (origin.Methods == AuthenticationMethods.None)
        {
            throw new ArgumentException("A chain of refresh tokens always begins with a verified credential.", nameof(origin));
        }

        // Tracked only: ports never commit. The command's UnitOfWork decorator saves it together with
        // everything else the command did, and a command that fails afterwards leaves no orphan token.
        context.Set<RefreshToken>().Add(new RefreshToken
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            TokenHash = tokenHash,
            ExpiresAtUtc = expiresAtUtc,
            SessionEpoch = origin.Epoch,
            AuthenticatedAtUtc = origin.AuthenticatedAtUtc,
            AuthMethods = origin.Methods,
        });

        return Task.CompletedTask;
    }

    public async Task<Result<ConsumedRefreshToken>> ConsumeAsync(string tokenHash, CancellationToken cancellationToken)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        // Single conditional UPDATE, not read-check-write: of two concurrent presentations of the same token, exactly
        // one can flip ConsumedAtUtc from NULL, and the other sees zero rows and is refused. A token whose chain began
        // before the account's cut-off matches nothing, whatever a rotation in flight saved after the cut-off moved.
        // A revoked token is never consumed, and a consumed one is never revoked: a row carries one marker at most.
        int consumed = await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash && t.ConsumedAtUtc == null && t.RevokedAtUtc == null && t.ExpiresAtUtc > now
                && context.Set<ApplicationUser>().Any(u => u.Id == t.UserId && u.SessionEpoch == t.SessionEpoch))
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.ConsumedAtUtc, now), cancellationToken);

        if (consumed == 0)
        {
            await NoteWhyItWasRefusedAsync(tokenHash, now, cancellationToken);
            return Result.Failure<ConsumedRefreshToken>(AuthErrors.InvalidRefreshToken);
        }

        // The successor inherits this row's origin, never the account's epoch as it is now.
        return await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => new ConsumedRefreshToken(t.UserId, new SessionOrigin(t.SessionEpoch, t.AuthenticatedAtUtc, t.AuthMethods)))
            .FirstAsync(cancellationToken);
    }

    // Only a token that carries neither marker (one that expired unmarked included). Logout is anonymous, and a rotated token marked revoked would no longer be a replay: whoever
    // holds one copy of it could log it out, and the other copy, presented later, would not expose the chain it was
    // rotated into. The account's epoch does not move: a logout ends one session.
    public async Task RevokeAsync(string tokenHash, CancellationToken cancellationToken)
        => await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash && t.ConsumedAtUtc == null && t.RevokedAtUtc == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(t => t.RevokedAtUtc, timeProvider.GetUtcNow()),
                cancellationToken);

    public async Task<SessionCutOff> RevokeAllAsync(Guid userId, CancellationToken cancellationToken)
    {
        SessionCutOff cutOff = await CutOffAsync(userId, cancellationToken);

        // The cut-off has happened: its record is written whether or not the caller is still there.
        SecurityEventLog.SessionsEnded(logger, userId, cutOff.Epoch, cutOff.RevokedCount);
        return cutOff;
    }

    // The caller writes event 1114 after its commit: a cut-off its transaction rolls back is no cut-off.
    public Task<SessionCutOff> RevokeAllInTransactionAsync(Guid userId, CancellationToken cancellationToken)
        => CutOffAsync(userId, cancellationToken);

    /// <summary>
    /// The cut-off first: from the moment the move commits (by itself, or with the caller's transaction) every chain that
    /// began before is dead, saved yet or not. What follows is its record, so it takes <see cref="CancellationToken.None"/>:
    /// a caller that goes away once the move has returned cannot end sessions unmarked and unrecorded. A fault between the
    /// two statements leaves every old chain dead and merely unmarked. Rotated tokens are never marked: each stays a replay.
    /// </summary>
    private async Task<SessionCutOff> CutOffAsync(Guid userId, CancellationToken cancellationToken)
    {
        _ = await context.Set<ApplicationUser>()
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.SessionEpoch, u => u.SessionEpoch + 1), cancellationToken);

        int revoked = await MarkEndedAsync(userId, CancellationToken.None);
        int epoch = await EpochOfAsync(userId, CancellationToken.None);
        return new SessionCutOff(epoch, revoked);
    }

    // Marks what a cut-off ended, for the record: the tokens of an earlier epoch that carry no marker.
    // Never a rotated token: a row carries one marker at most.
    private Task<int> MarkEndedAsync(Guid userId, CancellationToken cancellationToken)
        => context.Set<RefreshToken>()
            .Where(t => t.UserId == userId && t.ConsumedAtUtc == null && t.RevokedAtUtc == null
                && context.Set<ApplicationUser>().Any(u => u.Id == t.UserId && u.SessionEpoch > t.SessionEpoch))
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RevokedAtUtc, timeProvider.GetUtcNow()), cancellationToken);

    // A projection, never the tracked entity, which holds the epoch as it was loaded.
    private Task<int> EpochOfAsync(Guid userId, CancellationToken cancellationToken)
        => context.Set<ApplicationUser>().Where(u => u.Id == userId).Select(u => u.SessionEpoch).FirstAsync(cancellationToken);

    /// <summary>
    /// The caller gets the same answer for every refused token; what differs is what the refusal means, read in this
    /// order: consumed, revoked, expired, of an earlier epoch. A token that was rotated is the stolen-token signal (OAuth
    /// security BCP), every time it is presented, and it ends its own epoch once: the move is conditional on the account
    /// still being at the token's epoch, so the first presentation signs the user out and a later one, of an earlier epoch
    /// by then, ends nothing that began after it. Either way the tokens of an earlier epoch still unmarked (a successor
    /// saved late) are marked. Nothing marks a rotated token revoked. A token that was revoked (a logout, or the marking
    /// after a cut-off) is only noted. A live token of an earlier epoch (a successor or a sign-in saved after the cut-off
    /// moved) is noted too. An expired or unknown token is none of these.
    /// </summary>
    private async Task NoteWhyItWasRefusedAsync(string tokenHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var refused = await context.Set<RefreshToken>()
            .Where(t => t.TokenHash == tokenHash)
            .Select(t => new
            {
                t.UserId,
                t.ConsumedAtUtc,
                t.RevokedAtUtc,
                t.ExpiresAtUtc,
                t.SessionEpoch,
                AccountEpoch = context.Set<ApplicationUser>().Where(u => u.Id == t.UserId).Select(u => u.SessionEpoch).First(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (refused is { ConsumedAtUtc: not null })
        {
            int moved = await context.Set<ApplicationUser>()
                .Where(u => u.Id == refused.UserId && u.SessionEpoch == refused.SessionEpoch)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.SessionEpoch, u => u.SessionEpoch + 1), cancellationToken);

            // From here what runs is the replay's record, whether or not the caller is still there.
            int revoked = await MarkEndedAsync(refused.UserId, CancellationToken.None);
            SecurityEventLog.RefreshTokenReplayDetected(logger, refused.UserId, revoked, moved == 1);
        }
        else if (refused is { RevokedAtUtc: not null })
        {
            SecurityEventLog.RevokedRefreshTokenPresented(logger, refused.UserId);
        }
        else if (refused is not null && refused.ExpiresAtUtc > now && refused.SessionEpoch < refused.AccountEpoch)
        {
            SecurityEventLog.RefreshTokenOfAnEndedSessionPresented(logger, refused.UserId);
        }
    }
}
