using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Trellis.IntegrationTests;

/// <summary>
/// Holds every request that reads a named table until a set number of them have read it, then lets them all go on:
/// so many requests act on the same version of a row, with no sleep (<see cref="Arm"/>). Or holds the next reader of
/// a table alone until the fact lets it go, so the fact can act in between (<see cref="HoldNext"/>). Unarmed, or once
/// the number has arrived, it passes every command straight through. Registered by a class through
/// <c>ConfigureDbContext</c>.
/// </summary>
internal sealed class HeldReads : DbCommandInterceptor
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _allArrived;
    private string? _table;
    private int _parties;
    private int _arrived;
    private TaskCompletionSource? _released;

    /// <summary>The next <paramref name="parties"/> readers of <paramref name="table"/> wait for each other.</summary>
    public void Arm(string table, int parties)
    {
        lock (_gate)
        {
            _table = table;
            _parties = parties;
            _arrived = 0;
            _allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _released = null;
        }
    }

    /// <summary>
    /// The next reader of <paramref name="table"/> waits until <see cref="Release"/>; the task answered completes when it
    /// has read and is waiting.
    /// </summary>
    public Task HoldNext(string table)
    {
        lock (_gate)
        {
            _table = table;
            _parties = 1;
            _arrived = 0;
            _allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _allArrived.Task;
        }
    }

    /// <summary>Lets the reader <see cref="HoldNext"/> held go on.</summary>
    public void Release()
    {
        lock (_gate)
        {
            _released?.TrySetResult();
        }
    }

    /// <summary>How many readers arrived since <see cref="Arm"/>: a fact checks its readers were held.</summary>
    public int Arrived
    {
        get
        {
            lock (_gate)
            {
                return _arrived;
            }
        }
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        Task? wait = null;
        lock (_gate)
        {
            if (_allArrived is { } all && _table is { } table
                && command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains(table, StringComparison.Ordinal)
                && _arrived < _parties)
            {
                if (++_arrived == _parties)
                {
                    all.TrySetResult();
                }

                wait = _released?.Task ?? all.Task;
            }
        }

        if (wait is not null)
        {
            await wait.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        return await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }
}
