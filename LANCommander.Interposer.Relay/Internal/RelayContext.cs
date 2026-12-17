namespace LANCommander.Interposer.Relay.Internal
{
    /// <summary>What every network and client of one server shares.</summary>
    internal sealed class RelayContext
    {
        public RelayContext(RelayServerOptions options)
        {
            Options         = options;
            ServerBandwidth = new TokenBucket(() => options.MaxBytesPerSecond);
        }

        /// <summary>The host's options object, read live for every limit.</summary>
        public RelayServerOptions Options { get; }

        public TokenBucket ServerBandwidth { get; }

        public ServerCounters Counters { get; } = new();
    }
}
