using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>
/// Checks an authenticator code and accepts each 30-second step once (D22, with 9.6.2's INT2 and 9.6.3's order). A code
/// is the one of step T−1, T or T+1 from the host's clock, compared in fixed time; a step is accepted only through one
/// conditional statement that names the envelope the code was computed from, so of two requests with one code exactly
/// one is accepted, and a key replaced in between accepts nothing. Reading and comparing write nothing.
/// <para>
/// The members are separate because <c>IdentityService</c> opens the seed, counts the attempt and only then checks
/// (9.6.3); <see cref="VerifyAsync"/> is the three in one, for a caller that counts nothing.
/// </para>
/// </summary>
internal sealed class TotpVerifier(AppDbContext context, SecondFactorProtector protector, TimeProvider timeProvider)
{
    /// <summary>
    /// The user's confirmed authenticator (<paramref name="pending"/> false) or the one waiting for its first code (true),
    /// with its seed opened; null when there is no such row.
    /// </summary>
    public async Task<StoredAuthenticator?> OpenAsync(Guid userId, bool pending, CancellationToken cancellationToken)
    {
        var row = await context.Set<TotpAuthenticator>()
            .AsNoTracking()
            .Where(a => a.UserId == userId && (pending ? a.ConfirmedAtUtc == null : a.ConfirmedAtUtc != null))
            .Select(a => new { a.ProtectedSecret, a.LastAcceptedStep })
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        bool readable = protector.TryUnprotect(userId, row.ProtectedSecret, out byte[] seed, out bool underCurrentKey);
        return new StoredAuthenticator
        {
            UserId = userId,
            Envelope = row.ProtectedSecret,
            LastAcceptedStep = row.LastAcceptedStep,
            Seed = readable ? seed : null,
            UnderCurrentKey = underCurrentKey,
        };
    }

    /// <summary>
    /// The step whose code <paramref name="code"/> is, among T−1, T and T+1 (spaces ignored, exactly six digits); null
    /// otherwise. All three are computed and compared in fixed time whatever matches. Writes nothing.
    /// </summary>
    public long? Match(StoredAuthenticator authenticator, string code)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        if (authenticator.Seed is not { } seed || Normalise(code) is not { } typed)
        {
            return null;
        }

        long current = Totp.StepOf(timeProvider.GetUtcNow());
        long? matched = null;
        for (long step = current - 1; step <= current + 1; step++)
        {
            byte[] expected = Encoding.ASCII.GetBytes(Totp.Compute(seed, step));
            if (CryptographicOperations.FixedTimeEquals(expected, typed) && matched is null)
            {
                matched = step;
            }
        }

        return matched;
    }

    /// <summary>
    /// Checks a code against a confirmed authenticator read by <see cref="OpenAsync"/> and, when it is right, accepts its
    /// step: one conditional update of the row as read (still confirmed, the same envelope, a lower last step), which
    /// also writes the seed back under the first key when a later one opened it.
    /// </summary>
    public async Task<TotpOutcome> CheckAsync(StoredAuthenticator authenticator, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        if (!authenticator.Readable)
        {
            return TotpOutcome.Unreadable;
        }

        if (Match(authenticator, code) is not { } step)
        {
            return TotpOutcome.Incorrect;
        }

        if (step <= authenticator.LastAcceptedStep)
        {
            return TotpOutcome.Replayed;
        }

        string? rewritten = authenticator.UnderCurrentKey ? null : protector.Protect(authenticator.UserId, authenticator.Seed);
        Guid userId = authenticator.UserId;
        string envelope = authenticator.Envelope;
        int accepted = await context.Set<TotpAuthenticator>()
            .Where(a => a.UserId == userId && a.ConfirmedAtUtc != null && a.LastAcceptedStep < step && a.ProtectedSecret == envelope)
            .ExecuteUpdateAsync(
                setters =>
                {
                    setters.SetProperty(a => a.LastAcceptedStep, step);
                    if (rewritten is not null)
                    {
                        setters.SetProperty(a => a.ProtectedSecret, rewritten);
                    }
                },
                cancellationToken);

        // No row: another request accepted this step or a later one first (or the authenticator went away under it).
        return accepted == 1 ? TotpOutcome.Accepted : TotpOutcome.Replayed;
    }

    /// <summary>Opens the user's confirmed authenticator and checks the code against it; <see cref="TotpOutcome.Incorrect"/> without one.</summary>
    public async Task<TotpOutcome> VerifyAsync(Guid userId, string code, CancellationToken cancellationToken)
        => await OpenAsync(userId, pending: false, cancellationToken) is { } authenticator
            ? await CheckAsync(authenticator, code, cancellationToken)
            : TotpOutcome.Incorrect;

    /// <summary>
    /// The confirming statement (INT2): the pending row as it was read becomes confirmed at <paramref name="step"/>. One
    /// row, or false when the row was confirmed or given another key since it was read.
    /// </summary>
    public async Task<bool> ConfirmAsync(StoredAuthenticator authenticator, long step, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        Guid userId = authenticator.UserId;
        string envelope = authenticator.Envelope;
        DateTimeOffset now = timeProvider.GetUtcNow();
        int confirmed = await context.Set<TotpAuthenticator>()
            .Where(a => a.UserId == userId && a.ConfirmedAtUtc == null && a.ProtectedSecret == envelope)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(a => a.ConfirmedAtUtc, now).SetProperty(a => a.LastAcceptedStep, step),
                cancellationToken);
        return confirmed == 1;
    }

    private static byte[]? Normalise(string code)
    {
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        Span<byte> digits = stackalloc byte[Totp.Digits];
        int count = 0;
        foreach (char c in code)
        {
            if (c == ' ')
            {
                continue;
            }

            if (c is < '0' or > '9' || count == Totp.Digits)
            {
                return null;
            }

            digits[count++] = (byte)c;
        }

        return count == Totp.Digits ? digits.ToArray() : null;
    }
}
