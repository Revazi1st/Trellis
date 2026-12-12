using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Trellis.IntegrationTests;

/// <summary>
/// Lets the next commit stand and then throws the fault the retrying strategy takes for a transient one, the way a
/// connection that dropped after the server committed would: the commit's acknowledgement is lost.
/// </summary>
internal sealed class LostCommitAcknowledgement : DbTransactionInterceptor
{
    private int _armed;
    private int _fired;
    private Func<Task>? _beforeTheFault;

    public bool Fired => Volatile.Read(ref _fired) == 1;

    /// <param name="beforeTheFault">Run once the commit stood and before its caller hears the fault: what happens in between.</param>
    public void Arm(Func<Task>? beforeTheFault = null)
    {
        _beforeTheFault = beforeTheFault;
        Volatile.Write(ref _armed, 1);
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _armed, 0) == 1)
        {
            Volatile.Write(ref _fired, 1);
            if (_beforeTheFault is { } inBetween)
            {
                // Disarmed already, so a commit this makes passes through.
                await inBetween();
            }

            throw new TimeoutException("Simulated: the commit's acknowledgement was lost.");
        }

        await base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }
}
