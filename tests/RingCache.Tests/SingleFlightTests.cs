using RingCache.Core;

namespace RingCache.Tests;

public sealed class SingleFlightTests
{
    private readonly SingleFlight<int> _flights = new();
    private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Callers_who_overlap_share_one_run()
    {
        var runs = 0;
        var callers = await StartCallersAsync(500, async _ =>
        {
            Interlocked.Increment(ref runs);
            await _gate.Task;
            return 42;
        });

        _gate.SetResult();

        Assert.All(await Task.WhenAll(callers), value => Assert.Equal(42, value));
        Assert.Equal(1, runs);
        Assert.Equal(0, _flights.Waiting);
    }

    [Fact]
    public async Task A_failure_reaches_every_waiting_caller_and_the_next_caller_starts_again()
    {
        var callers = await StartCallersAsync(50, async _ =>
        {
            await _gate.Task;
            throw new InvalidOperationException("no");
        });

        _gate.SetResult();

        foreach (var caller in callers)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => caller);
        }

        Assert.Equal(7, await _flights.RunAsync("k", _ => Task.FromResult(7), default));
    }

    [Fact]
    public async Task Work_that_throws_before_its_first_await_does_not_block_the_key()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _flights.RunAsync("k", _ => throw new InvalidOperationException("at once"), default));

        Assert.Equal(7, await _flights.RunAsync("k", _ => Task.FromResult(7), default));
    }

    [Fact]
    public async Task The_caller_who_started_the_work_can_leave_without_stopping_it()
    {
        using var impatient = new CancellationTokenSource();
        var runs = 0;
        async Task<int> Work(Flight<int> flight)
        {
            Interlocked.Increment(ref runs);
            await _gate.Task;
            return 42;
        }

        var first = _flights.RunAsync("k", Work, impatient.Token);
        var second = _flights.RunAsync("k", Work, default);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);

        _gate.SetResult();

        Assert.Equal(42, await second);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task After_forget_new_callers_get_a_new_run_and_the_old_run_does_not_remove_it()
    {
        var newGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Flight<int>? oldFlight = null;
        var old = await StartCallersAsync(1, async flight =>
        {
            oldFlight = flight;
            await _gate.Task;
            return 1;
        });
        await Wait.UntilAsync("the old run has started", () => oldFlight is not null);

        _flights.Forget("k");
        var next = _flights.RunAsync("k", async _ => { await newGate.Task; return 2; }, default);
        _gate.SetResult();
        Assert.Equal(1, await old[0]);
        var joined = _flights.RunAsync("k", _ => Task.FromResult(3), default);
        newGate.SetResult();

        Assert.True(oldFlight!.Forgotten);
        Assert.All(await Task.WhenAll(next, joined), value => Assert.Equal(2, value));
    }

    private async Task<List<Task<int>>> StartCallersAsync(int count, Func<Flight<int>, Task<int>> work)
    {
        var callers = Enumerable.Range(0, count).Select(_ => Task.Run(() => _flights.RunAsync("k", work, default))).ToList();
        await Wait.UntilAsync("every caller waits", () => _flights.Waiting == count);
        return callers;
    }
}
