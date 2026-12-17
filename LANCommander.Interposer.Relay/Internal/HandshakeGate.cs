using System.Diagnostics;
using System.Net;

namespace LANCommander.Interposer.Relay.Internal
{
    /// <summary>
    /// Decides at accept time whether a new TCP connection gets a handshake at all:
    /// how many connections may be waiting for their Hello, in total and per address,
    /// and how often one address may try. Refusing here costs the server nothing but
    /// closing the socket, which is the point -- a connection that never sends a Hello
    /// would otherwise hold a socket and a task for the whole handshake timeout.
    /// </summary>
    internal sealed class HandshakeGate
    {
        public enum Verdict { Admitted, TooManyPending, Throttled }

        private readonly object _lock = new();
        private readonly Dictionary<IPAddress, int> _pending = new();
        private readonly Dictionary<IPAddress, Attempts> _attempts = new();
        private int _total;

        private struct Attempts
        {
            public double Level;
            public long Stamp;
        }

        public int Pending
        {
            get { lock (_lock) return _total; }
        }

        public Verdict TryBegin(IPAddress address, RelayServerOptions options)
        {
            lock (_lock)
            {
                if (options.MaxHelloAttemptsPerAddress > 0 && !TakeAttempt(address, options))
                    return Verdict.Throttled;

                if (options.MaxPendingHandshakes > 0 && _total >= options.MaxPendingHandshakes)
                    return Verdict.TooManyPending;

                _pending.TryGetValue(address, out var mine);
                if (options.MaxPendingHandshakesPerAddress > 0 && mine >= options.MaxPendingHandshakesPerAddress)
                    return Verdict.TooManyPending;

                _pending[address] = mine + 1;
                ++_total;
                return Verdict.Admitted;
            }
        }

        /// <summary>The handshake <see cref="TryBegin"/> admitted is over, however it ended.</summary>
        public void End(IPAddress address)
        {
            lock (_lock)
            {
                --_total;

                if (_pending.TryGetValue(address, out var mine))
                {
                    if (mine <= 1) _pending.Remove(address);
                    else           _pending[address] = mine - 1;
                }
            }
        }

        /// <summary>Forget addresses whose attempt allowance has refilled completely.</summary>
        public void Sweep(RelayServerOptions options)
        {
            lock (_lock)
            {
                if (_attempts.Count == 0)
                    return;

                var max = options.MaxHelloAttemptsPerAddress;
                if (max <= 0)
                {
                    _attempts.Clear();
                    return;
                }

                var now = Stopwatch.GetTimestamp();
                foreach (var (address, attempts) in _attempts.ToArray())
                    if (Refilled(attempts, now, options) >= max)
                        _attempts.Remove(address);
            }
        }

        // A bucket per address holding MaxHelloAttemptsPerAddress attempts, refilled
        // at that many per HelloAttemptWindow.
        private bool TakeAttempt(IPAddress address, RelayServerOptions options)
        {
            var now = Stopwatch.GetTimestamp();

            var attempts = _attempts.TryGetValue(address, out var existing)
                ? new Attempts { Level = Refilled(existing, now, options), Stamp = now }
                : new Attempts { Level = options.MaxHelloAttemptsPerAddress, Stamp = now };

            var allowed = attempts.Level >= 1;
            if (allowed)
                attempts.Level -= 1;

            _attempts[address] = attempts;
            return allowed;
        }

        private static double Refilled(Attempts attempts, long now, RelayServerOptions options)
        {
            var max     = options.MaxHelloAttemptsPerAddress;
            var window  = Math.Max(options.HelloAttemptWindow.TotalSeconds, 0.001);
            var elapsed = (double)(now - attempts.Stamp) / Stopwatch.Frequency;

            return Math.Min(max, attempts.Level + elapsed * max / window);
        }
    }
}
