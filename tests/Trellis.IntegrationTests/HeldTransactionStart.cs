using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// Holds the next transaction to start until the fact lets it go: for a change whose last read comes before its
/// transaction, the point after its checks and before its first write, where the fact acts in between. Unarmed it
/// passes every transaction straight through.
/// </summary>
internal sealed class HeldTransactionStart : DbTransactionInterceptor
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _arrived;
    private TaskCompletionSource? _released;

    /// <summary>The next transaction waits until <see cref="Release"/>; the task answered completes when it is waiting.</summary>
    public Task HoldNext()
    {
        lock (_gate)
        {
            _arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _arrived.Task;
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _released?.TrySetResult();
        }
    }

    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        Task? wait = null;
        lock (_gate)
        {
            if (_arrived is { } arrived && _released is { } released)
            {
                _arrived = null;
                arrived.TrySetResult();
                wait = released.Task;
            }
        }

        if (wait is not null)
        {
            await wait.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        return await base.TransactionStartingAsync(connection, eventData, result, cancellationToken);
    }
}
