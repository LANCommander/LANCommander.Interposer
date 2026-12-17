using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using LANCommander.Interposer.Relay.Internal;
using LANCommander.Interposer.Relay.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LANCommander.Interposer.Relay
{
    /// <summary>
    /// The relay server the Interposer's network relay connects to. Each client
    /// joins a named network, is handed a virtual LAN address in it, and from then
    /// on its game's broadcasts, datagrams and TCP connections reach the other
    /// members of that network as though they shared a LAN.
    /// <para>
    /// Clients hold one TCP connection, for control messages and tunnelled game
    /// streams, and send datagrams over UDP once both directions are proven to work
    /// (over the TCP connection until then).
    /// </para>
    /// <para>
    /// Host it by calling <see cref="StartAsync"/> and <see cref="StopAsync"/> --
    /// from an <c>IHostedService</c> in a LANCommander server, or a console app.
    /// </para>
    /// </summary>
    public sealed class RelayServer : IAsyncDisposable
    {
        // SIO_UDP_CONNRESET: without it, an ICMP port-unreachable from a client that
        // went away fails the next ReceiveFrom on the shared socket.
        private const int SioUdpConnReset = unchecked((int)0x9800000C);

        private static readonly TimeSpan UdpStopPoll = TimeSpan.FromSeconds(1);

        private readonly RelayServerOptions _options;
        private readonly IRelayAuthenticator _authenticator;
        private readonly ILogger _logger;
        private readonly uint _subnet;
        private readonly uint _mask;

        private readonly RelayContext _context;
        private readonly HandshakeGate _gate = new();

        // Joining and leaving -- membership of _networks and _clients, and
        // _clientsPerAddress -- happen under _joinLock, so the admission limits are
        // checked against counts nobody else can change before the join lands. Taken
        // before any network's own lock, never after.
        private readonly object _joinLock = new();
        private readonly Dictionary<IPAddress, int> _clientsPerAddress = new();
        private readonly ConcurrentDictionary<string, RelayNetwork> _networks = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<uint, RelayClient> _clients = new();
        private readonly ConcurrentDictionary<Task, byte> _connections = new();

        private DateTimeOffset? _startedAt;
        private TcpListener? _listener;
        private Socket? _udp;
        private CancellationTokenSource? _cts;
        private Task? _acceptLoop;
        private Task? _udpLoop;
        private Task? _sweeper;
        private int _nextClientId;

        /// <summary>Creates a server. Nothing listens until <see cref="StartAsync"/>.</summary>
        /// <param name="options">Server configuration.</param>
        /// <param name="authenticator">Decides who may join; defaults to letting everyone in.</param>
        /// <param name="logger">Optional logger.</param>
        public RelayServer(RelayServerOptions options, IRelayAuthenticator? authenticator = null, ILogger<RelayServer>? logger = null)
        {
            _options       = options ?? throw new ArgumentNullException(nameof(options));
            _authenticator = authenticator ?? new AllowAllRelayAuthenticator();
            _logger        = (ILogger?)logger ?? NullLogger.Instance;
            _context       = new RelayContext(options);

            (_subnet, _mask) = Addressing.ParseCidr(options.VirtualSubnet);
        }

        /// <summary>The TCP endpoint actually bound, once started.</summary>
        public IPEndPoint? TcpEndPoint { get; private set; }

        /// <summary>The UDP endpoint actually bound, once started; null when UDP is disabled.</summary>
        public IPEndPoint? UdpEndPoint { get; private set; }

        /// <summary>True between <see cref="StartAsync"/> and <see cref="StopAsync"/>.</summary>
        public bool IsRunning => _cts is { IsCancellationRequested: false };

        /// <summary>Raised after a client has joined a network and been told its address.</summary>
        public event EventHandler<RelayClientEventArgs>? ClientJoined;

        /// <summary>Raised after a client has left, for whatever reason.</summary>
        public event EventHandler<RelayClientEventArgs>? ClientLeft;

        /// <summary>Bind the ports and start accepting clients.</summary>
        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            if (_cts != null)
                throw new InvalidOperationException("The relay server is already running.");

            _cts = new CancellationTokenSource();

            _listener = new TcpListener(_options.BindAddress, _options.Port);
            _listener.Start();
            TcpEndPoint = (IPEndPoint)_listener.LocalEndpoint;

            if (!_options.DisableUdp)
            {
                _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                    _udp.IOControl(SioUdpConnReset, new byte[4], null);

                // The configured port, not the TCP port actually bound: with Port 0
                // that number is only known to be free for TCP, and UDP may find it
                // taken or inside a range Windows reserves. Clients learn the UDP
                // port from Welcome, so the two need not match.
                _udp.Bind(new IPEndPoint(_options.BindAddress, _options.UdpPort ?? _options.Port));
                UdpEndPoint = (IPEndPoint)_udp.LocalEndPoint!;

                // The bound on how long a blocked receive goes without looking at the
                // cancellation token, should disposing the socket not wake it.
                _udp.ReceiveTimeout = (int)UdpStopPoll.TotalMilliseconds;

                _udpLoop = StartDedicatedThread("Interposer relay UDP", () => RunUdp(_cts.Token));
            }

            _acceptLoop = Task.Run(() => RunAcceptAsync(_cts.Token));
            _sweeper    = Task.Run(() => RunSweeperAsync(_cts.Token));
            _startedAt  = DateTimeOffset.UtcNow;

            _logger.LogInformation("Relay listening on TCP {Tcp}, UDP {Udp}, subnet {Subnet}",
                TcpEndPoint, UdpEndPoint?.ToString() ?? "disabled", _options.VirtualSubnet);

            return Task.CompletedTask;
        }

        /// <summary>Disconnect every client and release the ports.</summary>
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (_cts == null)
                return;

            _cts.Cancel();
            _listener?.Stop();
            _udp?.Dispose();

            foreach (var client in _clients.Values)
                client.Close();

            var pending = new List<Task>(_connections.Keys);
            if (_acceptLoop != null) pending.Add(_acceptLoop);
            if (_udpLoop != null)    pending.Add(_udpLoop);
            if (_sweeper != null)    pending.Add(_sweeper);

            try
            {
                await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }

            _cts.Dispose();
            _cts = null;
            _listener = null;
            _udp = null;
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

        /// <summary>Every network that currently has members.</summary>
        public IReadOnlyList<RelayNetworkInfo> GetNetworks()
            => _networks.Values
                .Select(n => new RelayNetworkInfo(n.Name, n.Members().Select(c => c.Snapshot()).ToArray()))
                .Where(n => n.Clients.Count > 0)
                .ToArray();

        /// <summary>Every connected client, across all networks.</summary>
        public IReadOnlyList<RelayClientInfo> GetClients()
            => _clients.Values.Select(c => c.Snapshot()).ToArray();

        /// <summary>Counters for the whole server, including clients that have left.</summary>
        public RelayServerStatistics GetStatistics()
            => _context.Counters.Snapshot(_startedAt, _clients.Count, _networks.Count, _gate.Pending);

        /// <summary>
        /// Drop a client's connection. Its game treats that as a lost connection and
        /// reconnects within seconds; use <see cref="Kick"/> to keep it out. Returns
        /// false when no such client is connected.
        /// </summary>
        public bool Disconnect(uint clientId)
        {
            if (!_clients.TryGetValue(clientId, out var client))
                return false;

            client.Close();
            return true;
        }

        /// <summary>
        /// Remove a client for good: it is sent a Reject with
        /// <see cref="RejectCode.Kicked"/> and <paramref name="message"/>, which its game
        /// logs, and does not reconnect until the game is restarted. Whether it may
        /// join again then is up to the authenticator. Returns false when no such
        /// client is connected.
        /// </summary>
        public bool Kick(uint clientId, string? message = null)
        {
            if (!_clients.TryGetValue(clientId, out var client))
                return false;

            var text = string.IsNullOrWhiteSpace(message) ? "removed from the relay by its host" : message.Trim();
            if (text.Length > 512)
                text = text[..512];

            client.CloseWith(RejectFrame(RejectCode.Kicked, text), "kicked: " + text);
            _context.Counters.Kicked();
            return true;
        }

        // ---- TCP ---------------------------------------------------------------------

        private async Task RunAcceptAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient tcp;

                try
                {
                    tcp = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex)
                {
                    _logger.LogDebug(ex, "Accept failed");
                    continue;
                }

                IPEndPoint remote;

                try
                {
                    remote = (IPEndPoint)tcp.Client.RemoteEndPoint!;
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    tcp.Dispose();
                    continue;
                }

                var address = Normalize(remote.Address);

                switch (_gate.TryBegin(address, _options))
                {
                case HandshakeGate.Verdict.Throttled:
                    _context.Counters.ConnectionThrottled();
                    _logger.LogDebug("Throttled a connection from {Remote}: too many attempts", remote);
                    tcp.Dispose();
                    continue;

                case HandshakeGate.Verdict.TooManyPending:
                    _context.Counters.ConnectionRefused();
                    _logger.LogDebug("Refused a connection from {Remote}: too many handshakes pending", remote);
                    tcp.Dispose();
                    continue;
                }

                var task = Task.Run(() => HandleConnectionAsync(tcp, remote, address, ct));
                _connections.TryAdd(task, 0);
                _ = task.ContinueWith(t => _connections.TryRemove(t, out _), TaskScheduler.Default);
            }
        }

        private static IPAddress Normalize(IPAddress address)
            => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        private async Task HandleConnectionAsync(TcpClient tcp, IPEndPoint remote, IPAddress address, CancellationToken ct)
        {
            RelayClient? client = null;
            var reason = "disconnected";

            try
            {
                tcp.NoDelay = true;
                var stream = tcp.GetStream();

                try
                {
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    handshake.CancelAfter(_options.HandshakeTimeout);

                    try
                    {
                        client = await HandshakeAsync(stream, remote, address, handshake.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        _context.Counters.HandshakeTimedOut();
                        _logger.LogDebug("{Remote} sent no Hello in time", remote);
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or SocketException)
                    {
                        _context.Counters.HandshakeAbandoned();
                        return;
                    }
                }
                finally
                {
                    _gate.End(address);
                }

                if (client == null)
                    return;

                using var closing = client.Closing.Register(tcp.Dispose);
                var writer = client.RunWriterAsync(stream);

                ClientJoined?.Invoke(this, new RelayClientEventArgs(client.Snapshot()));

                while (!client.Closing.IsCancellationRequested)
                {
                    var frame = await ReadFrameAsync(stream, client.Closing).ConfigureAwait(false);
                    if (frame == null)
                        break;

                    client.Touch();
                    client.CountReceived(frame.Value.Body.Length + 3);

                    if (client.CloseReason != null)
                        continue;

                    if (!await DispatchAsync(client, frame.Value.Type, frame.Value.Body).ConfigureAwait(false))
                    {
                        reason = "left";
                        break;
                    }
                }

                if (client.CloseReason != null)
                    reason = client.CloseReason;
                else if (client.Idle > _options.ClientTimeout)
                    reason = "timed out";

                client.Close();
                await writer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                reason = "error: " + ex.Message;
                _logger.LogWarning(ex, "Relay connection failed");
            }
            finally
            {
                if (client != null)
                {
                    client.Close();

                    if (client.CloseReason != null)
                        reason = client.CloseReason;

                    lock (_joinLock)
                    {
                        _clients.TryRemove(client.Id, out _);

                        if (client.Network.Leave(client))
                            _networks.TryRemove(new KeyValuePair<string, RelayNetwork>(client.Network.Name, client.Network));

                        if (_clientsPerAddress.TryGetValue(address, out var count))
                        {
                            if (count <= 1) _clientsPerAddress.Remove(address);
                            else            _clientsPerAddress[address] = count - 1;
                        }
                    }

                    _logger.LogInformation("{Player} ({Address}) left network {Network}: {Reason}",
                        client.PlayerName, Addressing.ToIPAddress(client.Address), client.Network.Name, reason);

                    ClientLeft?.Invoke(this, new RelayClientEventArgs(client.Snapshot(), reason));
                }

                tcp.Dispose();
            }
        }

        private async Task<RelayClient?> HandshakeAsync(NetworkStream stream, IPEndPoint remote, IPAddress address,
            CancellationToken ct)
        {
            var hello = await ReadFrameAsync(stream, ct).ConfigureAwait(false);
            if (hello == null || hello.Value.Type != FrameType.Hello)
            {
                _context.Counters.HandshakeAbandoned();
                return null;
            }

            byte version;
            string network, ticket, player;
            uint requested;
            var direct = false;
            IPEndPoint? localCandidate = null;

            {
                var reader = new PacketReader(hello.Value.Body.Span);
                version   = reader.U8();
                network   = reader.Str();
                ticket    = reader.Str();
                player    = reader.Str();
                requested = reader.U32();

                if (!reader.Ok)
                {
                    await RefuseAsync(stream, RejectCode.BadRequest, "malformed Hello", ct).ConfigureAwait(false);
                    return null;
                }

                // Optional, so a client that predates direct paths still gets in.
                if (reader.Remaining.Length >= 7)
                {
                    var flags     = reader.U8();
                    var localIp   = reader.U32();
                    var localPort = reader.U16();

                    direct = (flags & RelayProtocol.HelloFlagDirect) != 0;
                    if (localIp != 0 && localPort != 0)
                        localCandidate = new IPEndPoint(Addressing.ToIPAddress(localIp), localPort);
                }
            }

            if (version != RelayProtocol.Version)
            {
                await RefuseAsync(stream, RejectCode.Protocol,
                    $"protocol version {version} is not supported; this server speaks {RelayProtocol.Version}", ct)
                    .ConfigureAwait(false);
                return null;
            }

            var auth = await _authenticator
                .AuthenticateAsync(new RelayAuthenticationRequest(network, ticket, player, remote), ct)
                .ConfigureAwait(false);

            if (!auth.Allowed)
            {
                _logger.LogInformation("Refused {Remote} for network {Network}: {Message}", remote, network, auth.Message);
                await RefuseAsync(stream, RejectCode.Unauthorized, auth.Message ?? "unauthorized", ct).ConfigureAwait(false);
                return null;
            }

            var networkName = auth.Network ?? network;
            var playerName  = (auth.PlayerName ?? player).Trim();
            if (playerName.Length > 64)
                playerName = playerName[..64];

            var id    = (uint)Interlocked.Increment(ref _nextClientId);
            var token = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));

            if (playerName.Length == 0)
                playerName = $"Player {id}";

            Func<long> bandwidth = auth.MaxBytesPerSecond is { } own
                ? () => own
                : () => _options.MaxBytesPerSecondPerClient;

            var (client, refusal, message) = Join(networkName, requested, address, net =>
                vip => new RelayClient(id, token, vip, playerName, net, remote, auth.State,
                    _options.SendQueueLimit, bandwidth, _context.Counters, _cts!.Token)
                {
                    DirectCapable  = direct,
                    LocalCandidate = localCandidate,
                });

            if (client == null)
            {
                _logger.LogInformation("Refused {Remote} for network {Network}: {Message}", remote, networkName, message);
                await RefuseAsync(stream, refusal, message, ct).ConfigureAwait(false);
                return null;
            }

            _logger.LogInformation("{Player} ({Address}) joined network {Network} from {Remote}",
                client.PlayerName, Addressing.ToIPAddress(client.Address), networkName, remote);

            return client;
        }

        /// <summary>
        /// Check the server-wide admission limits and join the network, as one step:
        /// nothing that changes the counts the limits read can happen in between, so
        /// any number of Hellos arriving at once cannot overshoot them.
        /// </summary>
        private (RelayClient? Client, RejectCode Refusal, string Message) Join(string networkName, uint requested,
            IPAddress address, Func<RelayNetwork, Func<uint, RelayClient>> create)
        {
            lock (_joinLock)
            {
                var perAddress = _options.MaxClientsPerAddress;
                _clientsPerAddress.TryGetValue(address, out var fromAddress);

                if (perAddress > 0 && fromAddress >= perAddress)
                    return (null, RejectCode.AddressLimit,
                        $"too many players are connected from {address} (the limit is {perAddress})");

                var created = false;

                if (!_networks.TryGetValue(networkName, out var net))
                {
                    var maxNetworks = _options.MaxNetworks;
                    if (maxNetworks > 0 && _networks.Count >= maxNetworks)
                        return (null, RejectCode.ServerFull,
                            $"the relay server cannot host another network (the limit is {maxNetworks})");

                    net = NewNetwork(networkName);
                    _networks[networkName] = net;
                    created = true;
                }

                var status = net.Join(requested, create(net), Welcome, out var client);

                if (status == RelayNetwork.JoinStatus.Retired)
                {
                    net = NewNetwork(networkName);
                    _networks[networkName] = net;
                    created = true;
                    status = net.Join(requested, create(net), Welcome, out client);
                }

                if (status != RelayNetwork.JoinStatus.Joined)
                {
                    if (created)
                        _networks.TryRemove(new KeyValuePair<string, RelayNetwork>(networkName, net));

                    return (null, RejectCode.NetworkFull, $"network '{networkName}' is full");
                }

                _clients[client!.Id] = client;
                _clientsPerAddress[address] = fromAddress + 1;
                _context.Counters.Joined(_clients.Count);

                return (client, default, string.Empty);
            }
        }

        private RelayNetwork NewNetwork(string name)
            => new(name, _subnet, _mask, _context, _udp != null ? SendUdpDatagram : null,
                allowDirect: _options.AllowDirect && _udp != null);

        private byte[] Welcome(RelayClient client)
            => new PacketWriter(24)
                .U32(client.Id)
                .U32(client.Token)
                .U32(client.Address)
                .U32(_mask)
                .U16((ushort)(UdpEndPoint?.Port ?? 0))
                .U32(_options.IpxNetwork)
                .ToFrame(FrameType.Welcome);

        private static byte[] RejectFrame(RejectCode code, string message)
            => new PacketWriter(message.Length + 8).U8((byte)code).Str(message).ToFrame(FrameType.Reject);

        /// <summary>Refuse a Hello: count it and send the Reject. The caller closes the connection.</summary>
        private async Task RefuseAsync(NetworkStream stream, RejectCode code, string message, CancellationToken ct)
        {
            _context.Counters.Refused(code);

            try
            {
                await stream.WriteAsync(RejectFrame(code, message), ct).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
        }

        /// <summary>Returns false when the client asked to leave.</summary>
        private async ValueTask<bool> DispatchAsync(RelayClient client, FrameType type, ReadOnlyMemory<byte> body)
        {
            switch (type)
            {
            case FrameType.Ping:
                await client.SendAsync(PacketWriter.Frame(FrameType.Pong, body.Span)).ConfigureAwait(false);
                break;

            case FrameType.Datagram:
                // A client only falls back to TCP when it has stopped hearing our
                // UDP acks, so stop sending it UDP as well.
                client.UdpVerified = false;
                client.Network.RouteDatagram(client, body.Span);
                break;

            case FrameType.StreamOpen:
                await client.Network.OpenStreamAsync(client, body).ConfigureAwait(false);
                break;

            case FrameType.StreamAccept:
            case FrameType.StreamReject:
            case FrameType.StreamData:
            case FrameType.StreamClose:
                await client.Network.ForwardStreamAsync(client, type, body).ConfigureAwait(false);
                break;

            case FrameType.Leave:
                return false;
            }

            return true;
        }

        private static async Task<(FrameType Type, ReadOnlyMemory<byte> Body)?> ReadFrameAsync(
            NetworkStream stream, CancellationToken ct)
        {
            var header = new byte[2];
            if (await stream.ReadAtLeastAsync(header, 2, throwOnEndOfStream: false, ct).ConfigureAwait(false) < 2)
                return null;

            var length = BinaryPrimitives.ReadUInt16BigEndian(header);
            if (length == 0)
                return null;

            var buffer = new byte[length];
            if (await stream.ReadAtLeastAsync(buffer, length, throwOnEndOfStream: false, ct).ConfigureAwait(false) < length)
                return null;

            return ((FrameType)buffer[0], buffer.AsMemory(1));
        }

        // ---- UDP ---------------------------------------------------------------------

        /// <summary>
        /// Receives and forwards datagrams -- most of a game's traffic once UDP is up --
        /// on a thread of its own, with blocking socket calls. Nothing on this path
        /// touches the thread pool: forwarding over UDP is a synchronous SendTo, and a
        /// datagram for a member still on TCP is only queued for its writer. So a host
        /// process that starves or floods the pool cannot delay game traffic.
        /// </summary>
        private void RunUdp(CancellationToken ct)
        {
            var socket = _udp!;
            var buffer = new byte[65536];

            while (!ct.IsCancellationRequested)
            {
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                int received;

                try
                {
                    received = socket.ReceiveFrom(buffer, SocketFlags.None, ref remote);
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { continue; } // timed out, interrupted by Stop, or ICMP noise

                try
                {
                    HandleUdp(buffer.AsSpan(0, received), (IPEndPoint)remote);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Dropped a malformed UDP packet from {Remote}", remote);
                }
            }
        }

        /// <summary>
        /// Runs <paramref name="loop"/> on a new background thread, rather than the
        /// shared thread pool, and returns a task that completes when it exits.
        /// </summary>
        private Task StartDedicatedThread(string name, Action loop)
        {
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var thread = new Thread(() =>
            {
                try
                {
                    loop();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "{Thread} thread failed", name);
                }
                finally
                {
                    exited.TrySetResult();
                }
            })
            {
                Name         = name,
                IsBackground = true,
                // Game traffic is latency-sensitive; keep it ahead of the host's own
                // work when the machine is busy.
                Priority     = ThreadPriority.AboveNormal,
            };

            thread.Start();
            return exited.Task;
        }

        private void HandleUdp(ReadOnlySpan<byte> packet, IPEndPoint remote)
        {
            if (packet.Length < RelayProtocol.UdpHeaderSize)
                return;

            var clientId = BinaryPrimitives.ReadUInt32BigEndian(packet);
            var token    = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
            var type     = (FrameType)packet[8];

            if (!_clients.TryGetValue(clientId, out var client) || client.Token != token || client.CloseReason != null)
                return;

            client.Touch();
            client.CountReceived(packet.Length);

            // Follow the client across NAT rebinding: the newest source wins. It is
            // also where the other members can try to reach it directly.
            if (!remote.Equals(client.UdpEndPoint))
            {
                client.UdpEndPoint = remote;
                client.Network.AnnounceDirectPaths(client);
            }

            switch (type)
            {
            case FrameType.UdpHello:
                SendUdp(client, PacketWriter.UdpPacket(client.Id, client.Token, FrameType.UdpHelloAck, ReadOnlySpan<byte>.Empty));
                break;

            case FrameType.Datagram:
                client.UdpVerified = true;
                client.Network.RouteDatagram(client, packet[RelayProtocol.UdpHeaderSize..]);
                break;
            }
        }

        private void SendUdpDatagram(RelayClient client, byte[] body)
            => SendUdp(client, PacketWriter.UdpPacket(client.Id, client.Token, FrameType.Datagram, body));

        private void SendUdp(RelayClient client, byte[] packet)
        {
            var endPoint = client.UdpEndPoint;
            var socket   = _udp;

            if (endPoint == null || socket == null)
                return;

            try
            {
                socket.SendTo(packet, endPoint);
                client.CountSent(packet.Length);
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        // ---- housekeeping ------------------------------------------------------------

        private async Task RunSweeperAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

                    foreach (var client in _clients.Values)
                        if (client.Idle > _options.ClientTimeout)
                            client.Close();

                    _gate.Sweep(_options);
                }
            }
            catch (OperationCanceledException) { }
        }
    }
}
