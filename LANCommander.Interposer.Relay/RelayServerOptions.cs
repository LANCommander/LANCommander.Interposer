using System.Net;
using LANCommander.Interposer.Relay.Protocol;

namespace LANCommander.Interposer.Relay
{
    /// <summary>
    /// Configuration for a <see cref="RelayServer"/>.
    /// <para>
    /// A running server reads its limits from this object each time it applies
    /// them, so a host changes one by setting the property on the instance it passed
    /// in, and nobody is disconnected. Lowering a limit below what is already in use
    /// (members of a network, say) refuses newcomers and removes no one.
    /// <see cref="BindAddress"/>, <see cref="Port"/>, <see cref="UdpPort"/> and
    /// <see cref="DisableUdp"/> are read by <see cref="RelayServer.StartAsync"/>,
    /// <see cref="VirtualSubnet"/> by the constructor, <see cref="AllowDirect"/> when a
    /// network is created, and <see cref="SendQueueLimit"/> when a client joins.
    /// </para>
    /// <para>For every count and rate limit below, 0 means no limit.</para>
    /// </summary>
    public sealed class RelayServerOptions
    {
        /// <summary>The address to listen on. Defaults to every IPv4 interface.</summary>
        public IPAddress BindAddress { get; set; } = IPAddress.Any;

        /// <summary>
        /// The TCP port clients connect to, and the UDP port for datagrams unless
        /// <see cref="UdpPort"/> says otherwise. 0 picks a free port for each,
        /// independently; read them back from <see cref="RelayServer.TcpEndPoint"/>
        /// and <see cref="RelayServer.UdpEndPoint"/>.
        /// </summary>
        public int Port { get; set; } = RelayProtocol.DefaultPort;

        /// <summary>
        /// The UDP port, when it differs from <see cref="Port"/>. Clients learn it
        /// from the Welcome message, so it may be anything. 0 picks a free port.
        /// </summary>
        public int? UdpPort { get; set; }

        /// <summary>
        /// Disable the UDP path entirely; datagrams then travel over each client's
        /// TCP connection. For hosts that cannot open a UDP port.
        /// </summary>
        public bool DisableUdp { get; set; }

        /// <summary>
        /// Introduce members to each other so their datagrams can go straight between
        /// them, through the server only when no direct path opens. Each member then
        /// learns the others' public addresses. Applies to members whose client asks
        /// for it (<c>NetworkRelay.Direct</c>, on by default); needs UDP. Default true.
        /// </summary>
        public bool AllowDirect { get; set; } = true;

        /// <summary>
        /// The virtual subnet every network hands addresses out of, in CIDR form.
        /// Networks are isolated from each other, so they all share it. Defaults to a
        /// private range, because many games only list LAN servers whose address is
        /// private.
        /// </summary>
        public string VirtualSubnet { get; set; } = "10.13.37.0/24";

        /// <summary>The IPX network number reported to emulated IPX sockets.</summary>
        public uint IpxNetwork { get; set; } = 1;

        /// <summary>The most members one network may have.</summary>
        public int MaxClientsPerNetwork { get; set; } = 64;

        /// <summary>The most tunnelled TCP streams one client may have open.</summary>
        public int MaxStreamsPerClient { get; set; } = 256;

        /// <summary>
        /// The most clients connected from one public address, across every network.
        /// Checked together with the join, so Hellos that arrive at once cannot
        /// overshoot it. A refused client is sent <see cref="RejectCode.AddressLimit"/>
        /// and does not retry. Players behind one NAT share an address, and a player
        /// whose earlier connection the server has not yet noticed is gone (see
        /// <see cref="ClientTimeout"/>) still counts against it. Default 0.
        /// </summary>
        public int MaxClientsPerAddress { get; set; }

        /// <summary>
        /// The most networks with members at once. A Hello that would create one more
        /// is sent <see cref="RejectCode.ServerFull"/>. Default 0.
        /// </summary>
        public int MaxNetworks { get; set; }

        /// <summary>
        /// Relayed bytes per second one client may send: datagrams and tunnelled stream
        /// data together, relay headers included. A broadcast costs its size once for
        /// every member it reaches. Over the limit, datagrams are dropped, as UDP may
        /// drop them anyway, and stream data is held back. Traffic on a direct path
        /// never reaches the server and is not limited.
        /// <see cref="RelayAuthenticationResult.MaxBytesPerSecond"/> overrides it for one
        /// client. A limit allows a burst of one second's worth, and never less than
        /// 64 KiB, so the largest datagram always gets through. Default 0.
        /// </summary>
        public long MaxBytesPerSecondPerClient { get; set; }

        /// <summary>Relayed bytes per second all the members of one network may send together. Default 0.</summary>
        public long MaxBytesPerSecondPerNetwork { get; set; }

        /// <summary>Relayed bytes per second the whole server forwards. Default 0.</summary>
        public long MaxBytesPerSecond { get; set; }

        /// <summary>
        /// The most connections accepted that have not finished their handshake. Past
        /// it, a new connection is closed at once, before anything is read from it;
        /// the client retries after its own back-off. Default 256.
        /// </summary>
        public int MaxPendingHandshakes { get; set; } = 256;

        /// <summary>The same limit for connections from one address. Default 32.</summary>
        public int MaxPendingHandshakesPerAddress { get; set; } = 32;

        /// <summary>
        /// The most connections one address may open per <see cref="HelloAttemptWindow"/>.
        /// The allowance refills steadily rather than all at once. A connection over it
        /// is closed at once without a Reject, so the client retries after its own
        /// back-off (up to 30 seconds). Default 0.
        /// </summary>
        public int MaxHelloAttemptsPerAddress { get; set; }

        /// <summary>The period <see cref="MaxHelloAttemptsPerAddress"/> counts over. Default one minute.</summary>
        public TimeSpan HelloAttemptWindow { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>How long a new connection has to send its Hello.</summary>
        public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How long a client may go without sending anything before it is dropped.
        /// Clients ping every 10 seconds.
        /// </summary>
        public TimeSpan ClientTimeout { get; set; } = TimeSpan.FromSeconds(45);

        /// <summary>
        /// Frames queued for one client before datagrams to it are dropped and
        /// stream data waits.
        /// </summary>
        public int SendQueueLimit { get; set; } = 4096;
    }
}
