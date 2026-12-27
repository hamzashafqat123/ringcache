namespace RingCache.Core;

/// <summary>One piece of work that is running for a key.</summary>
public sealed class Flight<T>
{
    internal TaskCompletionSource<T> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// True once <see cref="SingleFlight{T}.Forget"/> was called: the result may be out of date and must not be cached.
    /// </summary>
    public bool Forgotten { get; internal set; }
}

/// <summary>
/// Lets many callers who want the same key at the same time share one piece of work.
///
/// The work belongs to nobody in particular. It gets no caller's cancellation token, so a caller who gives up only stops
/// waiting. The work itself must therefore have a time limit. A result or an error goes to everyone waiting and is then
/// dropped; keeping it is the job of the work itself, and it must do so before it returns. Then a caller who arrives just
/// after the flight has ended finds the value in the cache.
/// </summary>
public sealed class SingleFlight<T>
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Flight<T>> _flights = new(StringComparer.Ordinal);
    private int _waiting;

    /// <summary>Callers waiting right now.</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    public async Task<T> RunAsync(string key, Func<Flight<T>, Task<T>> work, CancellationToken caller)
    {
        caller.ThrowIfCancellationRequested();
        Flight<T>? flight;
        var first = false;
        lock (_gate)
        {
            if (!_flights.TryGetValue(key, out flight))
            {
                flight = new Flight<T>();
                _flights.Add(key, flight);
                first = true;
            }
        }

        if (first)
        {
            // Task.Run, so that nothing the work does before its first await happens on this caller's time.
            _ = Task.Run(() => CompleteAsync(key, flight, work), CancellationToken.None);
        }

        Interlocked.Increment(ref _waiting);
        try
        {
            return await flight.Result.Task.WaitAsync(caller).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>
    /// Detaches the running flight for a key, if there is one. Callers already waiting still get its result. Callers who
    /// come later start a new flight.
    /// </summary>
    public void Forget(string key)
    {
        lock (_gate)
        {
            if (_flights.Remove(key, out var flight))
            {
                flight.Forgotten = true;
            }
        }
    }

    public void ForgetAll()
    {
        lock (_gate)
        {
            foreach (var flight in _flights.Values)
            {
                flight.Forgotten = true;
            }

            _flights.Clear();
        }
    }

    private async Task CompleteAsync(string key, Flight<T> flight, Func<Flight<T>, Task<T>> work)
    {
        try
        {
            var result = await work(flight).ConfigureAwait(false);
            Remove(key, flight);
            flight.Result.SetResult(result);
        }
        catch (Exception e)
        {
            // Every kind of failure must end the flight. One that stayed behind would block its key for good.
            Remove(key, flight);
            flight.Result.SetException(e);
            _ = flight.Result.Task.Exception; // Observed, even if every caller has left.
        }
    }

    private void Remove(string key, Flight<T> flight)
    {
        lock (_gate)
        {
            // After a Forget, the key may already belong to a newer flight.
            if (_flights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
            {
                _flights.Remove(key);
            }
        }
    }
}
