using System.Diagnostics;

namespace VRCX.Testing.Infrastructure;

/// <summary>
/// How long scenario starts spend waiting for and holding what serialises them (a template to
/// clone a database from). Summed with Interlocked and printed to stderr and written to
/// lock-timings.txt beside the test binaries when the test process exits, so a run shows whether
/// the start path costs wall time.
/// </summary>
public sealed class LockTimings
{
    public static LockTimings Clone { get; } = new("database clone");

    static LockTimings() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        if (Clone.Count == 0) return;
        var report = Clone.Describe() + Environment.NewLine;
        Console.Error.Write(report);
        // The test runner does not always show a process's stderr.
        try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "lock-timings.txt"), report); }
        catch (IOException) { }
    };

    private readonly string _name;
    private long _count;
    private long _waitTicks;
    private long _holdTicks;

    private LockTimings(string name) => _name = name;

    public long Count => Interlocked.Read(ref _count);
    public TimeSpan Waited => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _waitTicks));
    public TimeSpan Held => Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _holdTicks));

    /// <summary>Call before waiting; pass the result to <see cref="Entered"/>.</summary>
    public static long Asking() => Stopwatch.GetTimestamp();

    /// <summary>Call once the wait is over; pass the result to <see cref="Left"/> when the work is done.</summary>
    public long Entered(long asked)
    {
        var got = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _count);
        Interlocked.Add(ref _waitTicks, got - asked);
        return got;
    }

    public void Left(long entered) => Interlocked.Add(ref _holdTicks, Stopwatch.GetTimestamp() - entered);

    public string Describe() =>
        $"[vrcx-test] {_name}: {Count} entries, waited {Waited.TotalSeconds:F1}s in total, held {Held.TotalSeconds:F1}s in total";
}
