namespace Tman;

/// <summary>
/// Tees one of the child's output streams into the run's log and tman's own stream, as it arrives.
/// <para>
/// tman's own stream is read by somebody — a pager, an ssh session, an agent's tool — and a write to it waits for as
/// long as they do not read. While the child runs that is the right thing: the child waits too, as it would without
/// tman. Once it has exited there is nothing left to slow down, but what it wrote last, its failure summary as a rule,
/// may still be in the pipe behind the write that waits. So the log is written first, and <see cref="GoesOnAfterGrace"/>
/// reads the rest of the pipe into the log without the sink.
/// </para>
/// </summary>
internal sealed class OutputPump(StreamReader reader, TextWriter sink, RunLog? log, Action<int> onData, CancellationToken ct, OutputTail? tail = null)
{
    const int Reading = 0, Writing = 1, SinkGivenUp = 2;

    /// <summary>
    /// Who reads the pipe. The pump says when it is in a write; giving the sink up takes that state for good, by
    /// compare-and-swap, so a pump whose write returns after all finds it taken and stops: another reads in its place.
    /// </summary>
    int _state = Reading;

    /// <summary>How many writes to the sink have returned, and how many had when the grace under way began.</summary>
    int _written, _writtenBefore;

    /// <summary>Ends when the stream has, or when the pump stopped in favour of <see cref="GoesOnAfterGrace"/>'s reader.</summary>
    Task _done = Task.CompletedTask;

    /// <summary>True when the sink was in a write when it was given up: its reader had stopped reading.</summary>
    public bool SinkStuck { get; private set; }

    /// <summary>Ends when the whole stream has been read.</summary>
    public Task Read => _done;

    public OutputPump Start()
    {
        // on a thread of its own from the first read: one that has output already goes straight on to the write, and the
        // caller, which holds the run's caps, would wait in it
        _done = Task.Run(() => PumpAsync(show: true, ct));
        return this;
    }

    /// <summary>A wait for <see cref="Read"/> begins, which <see cref="GoesOnAfterGrace"/> judges when it is over.</summary>
    public void StartGrace() => _writtenBefore = Volatile.Read(ref _written);

    /// <summary>
    /// The stream did not end within a grace: true when another one is worth it, for the sink is what the pump waits
    /// for. A sink that took something in that time is slow and gets the rest, while <paramref name="waitForSlowReader"/>.
    /// One that took nothing is given up, and the stream is read to its end into the log. False when the pump waits
    /// for the stream itself. Called by whoever awaits <see cref="Read"/>, and by nobody else.
    /// </summary>
    public bool GoesOnAfterGrace(bool waitForSlowReader)
    {
        var written = Volatile.Read(ref _written);
        var slow = written != _writtenBefore;
        _writtenBefore = written;
        if (slow && waitForSlowReader) return Volatile.Read(ref _state) == Writing;
        if (Interlocked.CompareExchange(ref _state, SinkGivenUp, Writing) != Writing) return false;
        SinkStuck = true;
        // with a buffer of its own, for the write that waits still holds the pump's; and to the end whatever stopped the
        // run: the caller bounds the wait
        _done = PumpAsync(show: false, CancellationToken.None);
        return true;
    }

    async Task PumpAsync(bool show, CancellationToken stop)
    {
        var buf = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buf.AsMemory(), stop)) > 0)
            {
                onData(n);
                log?.Write(buf.AsSpan(0, n));
                tail?.Write(buf.AsSpan(0, n));
                if (!show) continue;
                Volatile.Write(ref _state, Writing);
                // a sink that cannot be written any more ends the showing, not the reading: the child would fill its pipe and stop
                try { sink.Write(buf.AsSpan(0, n)); }
                catch (IOException) { show = false; }
                Interlocked.Increment(ref _written);
                if (Interlocked.CompareExchange(ref _state, Reading, Writing) != Writing) return;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        // the run stopped waiting for this pump and disposed the pipe under it
        catch (ObjectDisposedException) { }
    }
}
