using StackExchange.Redis;
using StackExchange.Redis.Profiling;

namespace VRCX.Common.Profiling;

/// <summary>
/// StackExchange.Redis's own profiling, one session per API request: the multiplexer asks
/// <see cref="CurrentSession"/> for the session of the command it is about to send, and the
/// request middleware adds up what was sent when the response starts. Outside a request there
/// is no session and the multiplexer records nothing.
/// </summary>
public static class RedisRequestProfiler
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>Hands the multiplexer the running request's session.</summary>
    public static void Register(IConnectionMultiplexer multiplexer) => multiplexer.RegisterProfiler(CurrentSession);

    public static ProfilingSession? CurrentSession() => Current.Value?.Session;

    public static Scope Begin()
    {
        var scope = new Scope();
        Current.Value = scope;
        return scope;
    }

    /// <summary>One request's session. Work the request leaves running records nothing once it is finished.</summary>
    public sealed class Scope
    {
        private ProfilingSession? _session = new();

        internal ProfilingSession? Session => Volatile.Read(ref _session);

        /// <summary>The commands sent and their time; nothing the second time.</summary>
        public (int Commands, TimeSpan Took) Finish()
        {
            var session = Interlocked.Exchange(ref _session, null);
            if (session is null) return (0, TimeSpan.Zero);
            var commands = 0;
            var took = TimeSpan.Zero;
            foreach (var command in session.FinishProfiling())
            {
                commands++;
                took += command.ElapsedTime;
            }
            return (commands, took);
        }
    }
}
