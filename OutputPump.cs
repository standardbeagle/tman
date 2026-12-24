namespace Tman;

/// <summary>
/// Tees one of the child's output streams into the run's log and tman's own stream, as it arrives.
/// <para>
/// tman's own stream is read by somebody — a pager, an ssh session, an agent's tool — and a write to it waits for as
/// long as they do not read. While the child runs that is the right thing: the child waits too, as it would without
/// tman. Once it has exited there is nothing left to slow down, but what it wrote last, its failure summary as a rule,
/// may still be in the pipe behind the write that waits. So the log is written first, and <see cref="GiveUpStuckSink"/>
/// reads the rest of the pipe into the log without the sink.
/// </para>
/// </summary>
internal sealed class OutputPump(StreamReader reader, TextWriter sink, RunLog? log, Action<int> onData, CancellationToken ct)
{
    const int Reading = 0, Writing = 1, SinkGivenUp = 2;

    /// <summary>
    /// Who reads the pipe. The pump says when it is in a write; giving the sink up takes that state for good, by
    /// compare-and-swap, so a pump whose write returns after all finds it taken and stops: another reads in its place.
    /// </summary>
    int _state = Reading;

    /// <summary>Ends when the stream has, or when the pump stopped in favour of <see cref="GiveUpStuckSink"/>'s reader.</summary>
    Task _done = Task.CompletedTask;

    /// <summary>True when the sink was in a write when it was given up: its reader had stopped reading.</summary>
    public bool SinkStuck { get; private set; }

    /// <summary>Ends when the whole stream has been read.</summary>
    public Task Read => _done;

    public OutputPump Start()
    {
        // on a thread of its own from the first read: one that has output already goes straight on to the write, and the
        // caller, which holds the run's caps, would wait in it
        _done = Task.Run(() => PumpAsync(show: true));
        return this;
    }

    /// <summary>
    /// When the pump is in a write, goes on without the sink: the stream is read to its end into the log. False when it is
    /// not, and the pump is left as it is. Called by whoever awaits <see cref="Read"/>, and by nobody else.
    /// </summary>
    public bool GiveUpStuckSink()
    {
        if (Interlocked.CompareExchange(ref _state, SinkGivenUp, Writing) != Writing) return false;
        SinkStuck = true;
        _done = PumpAsync(show: false);   // with a buffer of its own: the write that waits still holds the pump's
        return true;
    }

    async Task PumpAsync(bool show)
    {
        var buf = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buf.AsMemory(), ct)) > 0)
            {
                onData(n);
                log?.Write(buf.AsSpan(0, n));
                if (!show) continue;
                Volatile.Write(ref _state, Writing);
                sink.Write(buf.AsSpan(0, n));
                if (Interlocked.CompareExchange(ref _state, Reading, Writing) != Writing) return;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        // the run stopped waiting for this pump and disposed the pipe under it
        catch (ObjectDisposedException) { }
    }
}
