using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Trellis.IntegrationTests;

/// <summary>
/// Fails the next commit without letting it stand, the way a connection that dropped before the commit reached the
/// server does: the transaction is rolled back, then what happens in between runs, then the caller hears the fault the
/// retrying strategy takes for a transient one. <see cref="LostCommitAcknowledgement"/> is its twin for a commit that
/// stood.
/// </summary>
internal sealed class CommitThatDoesNotStand : DbTransactionInterceptor
{
    private int _armed;
    private int _fired;
    private Func<Task>? _inBetween;

    public bool Fired => Volatile.Read(ref _fired) == 1;

    /// <param name="inBetween">Run once the commit was rolled back and before its caller hears the fault.</param>
    public void Arm(Func<Task>? inBetween = null)
    {
        _inBetween = inBetween;
        Volatile.Write(ref _armed, 1);
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 1)
        {
            Volatile.Write(ref _fired, 1);
            await transaction.RollbackAsync(CancellationToken.None);
            if (_inBetween is { } inBetween)
            {
                // Disarmed already, so a commit this makes passes through.
                await inBetween();
            }

            throw new TimeoutException("Simulated: the connection dropped before the commit reached the server.");
        }

        return await base.TransactionCommittingAsync(transaction, eventData, result, cancellationToken);
    }
}
