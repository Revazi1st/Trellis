using Microsoft.EntityFrameworkCore;

namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>
/// The rows of <c>RecoveryCodes</c>. A code is redeemed by deleting its row in one statement, so of two requests with
/// one code exactly one redeems it (spec 9.6.8: the redemption is a member of its own, where T5 can race it).
/// </summary>
internal sealed class RecoveryCodeStore(AppDbContext context)
{
    /// <summary>Deletes the user's row for <paramref name="code"/>; true when this call deleted it.</summary>
    public async Task<bool> RedeemAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        string hash = RecoveryCodes.HashOf(code);
        return await context.Set<RecoveryCode>()
            .Where(c => c.UserId == userId && c.CodeHash == hash)
            .ExecuteDeleteAsync(cancellationToken) == 1;
    }

    public Task<int> CountAsync(Guid userId, CancellationToken cancellationToken)
        => context.Set<RecoveryCode>().CountAsync(c => c.UserId == userId, cancellationToken);

    /// <summary>Deletes the user's codes and stores ten new ones; answers them as they are shown, the only time they are.</summary>
    public async Task<IReadOnlyList<string>> ReplaceAsync(Guid userId, CancellationToken cancellationToken)
    {
        await DeleteAllAsync(userId, cancellationToken);

        IReadOnlyList<string> codes = RecoveryCodes.Generate();
        context.Set<RecoveryCode>().AddRange(codes.Select(code => new RecoveryCode
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            CodeHash = RecoveryCodes.HashOf(code),
        }));
        await context.SaveChangesAsync(cancellationToken);
        return codes;
    }

    public Task<int> DeleteAllAsync(Guid userId, CancellationToken cancellationToken)
        => context.Set<RecoveryCode>().Where(c => c.UserId == userId).ExecuteDeleteAsync(cancellationToken);
}
