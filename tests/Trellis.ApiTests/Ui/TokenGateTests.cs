#if (IncludeUI)
using Shouldly;
using Trellis.UI.Common.Services;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The gate a token pair is rotated and forgotten behind (<see cref="TokenGate"/>, what
/// <c>ITokenStore.LockAsync</c> hands out): one holder at a time, a waiter that gives up leaves nothing
/// behind, and leaving twice frees the gate once. No clock, no sleep: each fact reads whether a task has
/// completed at the moment it matters.
/// </summary>
public sealed class TokenGateTests
{
    [Fact]
    public async Task The_second_to_arrive_waits_until_the_first_leaves()
    {
        var gate = new TokenGate();
        IDisposable first = await gate.EnterAsync(TestContext.Current.CancellationToken);

        ValueTask<IDisposable> second = gate.EnterAsync(TestContext.Current.CancellationToken);

        second.IsCompleted.ShouldBeFalse("the second holder entered while the first was still in");
        first.Dispose();
        using IDisposable entered = await second.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_waiter_that_gives_up_does_not_keep_the_gate()
    {
        var gate = new TokenGate();
        IDisposable holder = await gate.EnterAsync(TestContext.Current.CancellationToken);
        using var giveUp = new CancellationTokenSource();

        Task<IDisposable> waiter = gate.EnterAsync(giveUp.Token).AsTask();
        await giveUp.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(waiter);
        ValueTask<IDisposable> next = gate.EnterAsync(TestContext.Current.CancellationToken);
        next.IsCompleted.ShouldBeFalse("the next waiter entered while the holder was still in");
        holder.Dispose();
        using IDisposable entered = await next.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Leaving_twice_lets_one_in_not_two()
    {
        var gate = new TokenGate();
        IDisposable first = await gate.EnterAsync(TestContext.Current.CancellationToken);
        first.Dispose();

        IDisposable second = await gate.EnterAsync(TestContext.Current.CancellationToken);
        first.Dispose();
        ValueTask<IDisposable> third = gate.EnterAsync(TestContext.Current.CancellationToken);

        third.IsCompleted.ShouldBeFalse("leaving a second time let a holder in beside the one already there");
        second.Dispose();
        using IDisposable entered = await third.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
#endif
