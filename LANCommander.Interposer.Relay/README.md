# LANCommander.Interposer.Relay

The relay server for the LANCommander Interposer's network relay. Games running under the Interposer
connect to it instead of a VPN; players who join the same relay network see each other's LAN games
(broadcasts, UDP, TCP and IPX) as if they shared a LAN, each with a virtual LAN address.

Host it from any .NET process, such as a LANCommander server plugin or a console app:

```csharp
await using var relay = new RelayServer(
    new RelayServerOptions { Port = 41300 },
    new SharedSecretRelayAuthenticator("letmein"),
    logger);

relay.ClientJoined += (_, e) => Console.WriteLine($"{e.Client.PlayerName} joined {e.Client.Network}");

await relay.StartAsync();
```

An `IRelayAuthenticator` decides who may join, and can place a client in a network and name it,
whatever the client asked for, and give it a bandwidth limit of its own. `GetNetworks()`, `GetClients()`
and `GetStatistics()` give a host an admin view. `Disconnect(clientId)` drops a connection, which the
game re-establishes; `Kick(clientId, message)` removes a player for good.

`RelayServerOptions` carries the limits a public server needs: connections pending their handshake
and Hello attempts per address (checked at accept), clients per address and networks per server
(checked together with the join), and bytes per second per client, network and server. Every limit
can be changed on a running server by setting the property.

Games connect through the Interposer DLL, configured in `.interposer\Config.yml` or by a launcher
through `InterposerService.Relay` in the `LANCommander.Interposer` package. See
[Network Relay](https://github.com/LANCommander/LANCommander.Interposer/blob/main/LANCommander.Interposer.Documentation/NetworkRelay.md)
for the options and the wire protocol.
