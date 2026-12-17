using LANCommander.Interposer.Relay.Protocol;

namespace LANCommander.Interposer.Relay
{
    /// <summary>
    /// Server-wide counters, from <see cref="RelayServer.GetStatistics"/>. Totals
    /// cover the life of the <see cref="RelayServer"/> object, across restarts, and
    /// include clients that have since left.
    /// </summary>
    public sealed record RelayServerStatistics
    {
        /// <summary>When the server was last started; null if it never was.</summary>
        public DateTimeOffset? StartedAt { get; init; }

        /// <summary>Clients connected now.</summary>
        public int Clients { get; init; }

        /// <summary>Networks with members now.</summary>
        public int Networks { get; init; }

        /// <summary>The most clients connected at once.</summary>
        public int PeakClients { get; init; }

        /// <summary>Connections that have accepted but not yet finished their handshake, now.</summary>
        public int PendingHandshakes { get; init; }

        /// <summary>Clients that joined a network.</summary>
        public long Sessions { get; init; }

        /// <summary>
        /// Hellos refused with a Reject frame, by the code sent. Every code appears,
        /// with zero for those that never happened.
        /// </summary>
        public IReadOnlyDictionary<RejectCode, long> Refusals { get; init; } = new Dictionary<RejectCode, long>();

        /// <summary>
        /// Connections closed at accept because too many handshakes were already
        /// pending, in total or from that address.
        /// </summary>
        public long ConnectionsRefused { get; init; }

        /// <summary>Connections closed at accept because their address exceeded <see cref="RelayServerOptions.MaxHelloAttemptsPerAddress"/>.</summary>
        public long ConnectionsThrottled { get; init; }

        /// <summary>Connections that sent no Hello within <see cref="RelayServerOptions.HandshakeTimeout"/>.</summary>
        public long HandshakeTimeouts { get; init; }

        /// <summary>Connections that closed, or sent something other than a Hello, before their handshake finished.</summary>
        public long HandshakesAbandoned { get; init; }

        /// <summary>Clients removed by <see cref="RelayServer.Kick"/>.</summary>
        public long Kicks { get; init; }

        /// <summary>Bytes received from clients, TCP and UDP, once they had joined.</summary>
        public long BytesReceived { get; init; }

        /// <summary>Bytes sent to clients, TCP and UDP.</summary>
        public long BytesSent { get; init; }

        /// <summary>Datagrams dropped because the sender, its network or the server was over its bandwidth limit.</summary>
        public long DatagramsDroppedByLimit { get; init; }

        /// <summary>Datagrams dropped because the receiving client's TCP send queue was full.</summary>
        public long DatagramsDroppedQueueFull { get; init; }
    }
}
