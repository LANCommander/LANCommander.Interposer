using LANCommander.Interposer.Relay.Protocol;

namespace LANCommander.Interposer.Relay.Internal
{
    /// <summary>The counters behind <see cref="RelayServerStatistics"/>, updated lock-free.</summary>
    internal sealed class ServerCounters
    {
        private readonly long[] _refusals = new long[256];
        private long _sessions;
        private long _connectionsRefused;
        private long _connectionsThrottled;
        private long _handshakeTimeouts;
        private long _handshakesAbandoned;
        private long _kicks;
        private long _bytesReceived;
        private long _bytesSent;
        private long _droppedByLimit;
        private long _droppedQueueFull;
        private int _peakClients;

        public void Refused(RejectCode code) => Interlocked.Increment(ref _refusals[(byte)code]);
        public void ConnectionRefused() => Interlocked.Increment(ref _connectionsRefused);
        public void ConnectionThrottled() => Interlocked.Increment(ref _connectionsThrottled);
        public void HandshakeTimedOut() => Interlocked.Increment(ref _handshakeTimeouts);
        public void HandshakeAbandoned() => Interlocked.Increment(ref _handshakesAbandoned);
        public void Kicked() => Interlocked.Increment(ref _kicks);
        public void Received(int bytes) => Interlocked.Add(ref _bytesReceived, bytes);
        public void Sent(int bytes) => Interlocked.Add(ref _bytesSent, bytes);
        public void DroppedByLimit() => Interlocked.Increment(ref _droppedByLimit);
        public void DroppedQueueFull() => Interlocked.Increment(ref _droppedQueueFull);

        public void Joined(int clientsNow)
        {
            Interlocked.Increment(ref _sessions);

            int peak;
            while (clientsNow > (peak = Volatile.Read(ref _peakClients)) &&
                   Interlocked.CompareExchange(ref _peakClients, clientsNow, peak) != peak) { }
        }

        public RelayServerStatistics Snapshot(DateTimeOffset? startedAt, int clients, int networks, int pending)
            => new()
            {
                StartedAt            = startedAt,
                Clients              = clients,
                Networks             = networks,
                PeakClients          = Volatile.Read(ref _peakClients),
                PendingHandshakes    = pending,
                Sessions             = Interlocked.Read(ref _sessions),
                Refusals             = Enum.GetValues<RejectCode>()
                    .ToDictionary(code => code, code => Interlocked.Read(ref _refusals[(byte)code])),
                ConnectionsRefused   = Interlocked.Read(ref _connectionsRefused),
                ConnectionsThrottled = Interlocked.Read(ref _connectionsThrottled),
                HandshakeTimeouts    = Interlocked.Read(ref _handshakeTimeouts),
                HandshakesAbandoned  = Interlocked.Read(ref _handshakesAbandoned),
                Kicks                = Interlocked.Read(ref _kicks),
                BytesReceived        = Interlocked.Read(ref _bytesReceived),
                BytesSent            = Interlocked.Read(ref _bytesSent),
                DatagramsDroppedByLimit   = Interlocked.Read(ref _droppedByLimit),
                DatagramsDroppedQueueFull = Interlocked.Read(ref _droppedQueueFull),
            };
    }
}
