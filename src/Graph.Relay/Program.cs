using Graph.Core.Discovery;
using Graph.Relay;

var port = 47210;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] is "--port" or "-p" && int.TryParse(args[i + 1], out var parsed))
        port = parsed;
}

await using var relay = new GraphRelayServer(port);
relay.Start();

var localIp = LanDiscoveryService.GetPreferredLocalIpAddress();
Console.WriteLine("==================================================");
Console.WriteLine("  Graph Blind Relay Node (E2EE Zero-Trust)");
Console.WriteLine($"  Local LAN IP (for Modem Forward): {localIp}");
Console.WriteLine($"  Listening on TCP port:            {relay.ActualPort}");
Console.WriteLine("  Press Ctrl+C to stop.");
Console.WriteLine("==================================================");

var stop = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.TrySetResult();
};

await stop.Task;
