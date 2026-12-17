using System.Diagnostics;

namespace LANCommander.Interposer.Relay.Internal
{
    /// <summary>
    /// A byte-rate limit. The rate is read on every use, so a host that changes the
    /// option changes the limit of everything already connected. A rate of 0 or less
    /// means unlimited. The bucket holds one second of traffic, and never less than
    /// <see cref="MinimumBurst"/>, so the largest datagram always fits.
    /// </summary>
    internal sealed class TokenBucket
    {
        /// <summary>The smallest burst allowed: one maximum-size datagram with room to spare.</summary>
        public const long MinimumBurst = 64 * 1024;

        private readonly Func<long> _rate;
        private readonly object _lock = new();
        private double _level;
        private long _stamp;
        private bool _limited;

        public TokenBucket(Func<long> rate) => _rate = rate;

        public static readonly TokenBucket Unlimited = new(() => 0);

        /// <summary>The current rate in bytes per second; 0 when unlimited.</summary>
        public long Rate => Math.Max(0, _rate());

        /// <summary>Take <paramref name="bytes"/> if they are there. For datagrams, which are dropped otherwise.</summary>
        public bool TryTake(int bytes)
        {
            var rate = _rate();
            if (rate <= 0)
                return true;

            lock (_lock)
            {
                Refill(rate);

                if (_level < bytes)
                    return false;

                _level -= bytes;
                return true;
            }
        }

        /// <summary>Give back what <see cref="TryTake"/> took, when a later limit refused the same packet.</summary>
        public void Refund(int bytes)
        {
            var rate = _rate();
            if (rate <= 0)
                return;

            lock (_lock)
            {
                Refill(rate);
                _level = Math.Min(Capacity(rate), _level + bytes);
            }
        }

        /// <summary>
        /// Take <paramref name="bytes"/> whether or not they are there, and return how
        /// long the caller must wait before the bucket is out of debt. For stream data,
        /// which waits rather than being dropped.
        /// </summary>
        public TimeSpan Consume(int bytes)
        {
            var rate = _rate();
            if (rate <= 0)
                return TimeSpan.Zero;

            lock (_lock)
            {
                Refill(rate);
                _level -= bytes;

                return _level >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-_level / rate);
            }
        }

        private static long Capacity(long rate) => Math.Max(rate, MinimumBurst);

        private void Refill(long rate)
        {
            var now = Stopwatch.GetTimestamp();

            if (!_limited)
            {
                // Unlimited until now (or never used): start full.
                _limited = true;
                _level   = Capacity(rate);
            }
            else
            {
                var elapsed = (double)(now - _stamp) / Stopwatch.Frequency;
                _level = Math.Min(Capacity(rate), _level + elapsed * rate);
            }

            _stamp = now;
        }
    }
}
