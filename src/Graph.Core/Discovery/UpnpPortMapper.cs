using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;

namespace Graph.Core.Discovery;

public sealed record UpnpResult(bool Success, string? ExternalIp, string Message);

/// <summary>
/// Lightweight local-router-only UPnP IGD port mapper (zero external internet calls).
/// Automatically opens TCP+UDP ports on compatible home routers/modems so friends
/// can connect directly on LAN or domestic national internet.
/// </summary>
public static class UpnpPortMapper
{
    private const string SsdpMulticastIp = "239.255.255.250";
    private const int SsdpPort = 1900;

    public static async Task<UpnpResult> TryMapPortAsync(int port, string localIp, CancellationToken ct = default)
    {
        try
        {
            var controlUrl = await DiscoverIgdControlUrlAsync(ct);
            if (controlUrl is null)
                return new UpnpResult(false, null, "UPnP router not detected (manual port forward or Relay available)");

            var tcpOk = await AddPortMappingAsync(controlUrl, port, "TCP", localIp, "Graph Messenger TCP", ct);
            var udpOk = await AddPortMappingAsync(controlUrl, port, "UDP", localIp, "Graph Voice UDP", ct);
            var extIp = await GetExternalIpAsync(controlUrl, ct);

            if (tcpOk || udpOk)
                return new UpnpResult(true, extIp, $"UPnP mapped port {port}");

            return new UpnpResult(false, extIp, "Router rejected automatic UPnP port mapping");
        }
        catch (Exception ex)
        {
            return new UpnpResult(false, null, $"UPnP skipped: {ex.Message}");
        }
    }

    private static async Task<Uri?> DiscoverIgdControlUrlAsync(CancellationToken ct)
    {
        var searchTargets = new[]
        {
            "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
            "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
            "urn:schemas-upnp-org:service:WANIPConnection:1"
        };

        using var udp = new UdpClient(0);
        udp.Client.ReceiveTimeout = 2000;
        var endpoint = new IPEndPoint(IPAddress.Parse(SsdpMulticastIp), SsdpPort);

        foreach (var st in searchTargets)
        {
            var req =
                "M-SEARCH * HTTP/1.1\r\n" +
                "HOST: 239.255.255.250:1900\r\n" +
                "MAN: \"ssdp:discover\"\r\n" +
                "MX: 2\r\n" +
                $"ST: {st}\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(req);
            await udp.SendAsync(bytes, endpoint, ct);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(2200);

        while (!timeoutCts.IsCancellationRequested)
        {
            try
            {
                var res = await udp.ReceiveAsync(timeoutCts.Token);
                var resp = Encoding.UTF8.GetString(res.Buffer);
                var locLine = resp.Split('\n')
                    .FirstOrDefault(l => l.StartsWith("LOCATION:", StringComparison.OrdinalIgnoreCase));
                if (locLine is null)
                    continue;

                var location = locLine["LOCATION:".Length..].Trim();
                if (!Uri.TryCreate(location, UriKind.Absolute, out var descUri))
                    continue;

                // Only allow local/private router URLs
                if (!IPAddress.TryParse(descUri.Host, out var hostIp) || !IsPrivateOrLoopback(hostIp))
                    continue;

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                var xmlText = await http.GetStringAsync(descUri, timeoutCts.Token);
                var doc = XDocument.Parse(xmlText);

                var service = doc.Descendants().FirstOrDefault(e =>
                    e.Name.LocalName == "service" &&
                    (e.Elements().FirstOrDefault(x => x.Name.LocalName == "serviceType")?.Value
                        .Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase) == true ||
                     e.Elements().FirstOrDefault(x => x.Name.LocalName == "serviceType")?.Value
                        .Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase) == true));

                var ctrl = service?.Elements().FirstOrDefault(x => x.Name.LocalName == "controlURL")?.Value;
                if (!string.IsNullOrWhiteSpace(ctrl))
                    return new Uri(descUri, ctrl);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }

        return null;
    }

    private static async Task<bool> AddPortMappingAsync(
        Uri controlUrl,
        int port,
        string protocol,
        string localIp,
        string description,
        CancellationToken ct)
    {
        const string serviceType = "urn:schemas-upnp-org:service:WANIPConnection:1";
        var soap = $"""
            <?xml version="1.0"?>
            <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/">
              <s:Body>
                <u:AddPortMapping xmlns:u="{serviceType}">
                  <NewRemoteHost></NewRemoteHost>
                  <NewExternalPort>{port}</NewExternalPort>
                  <NewProtocol>{protocol}</NewProtocol>
                  <NewInternalPort>{port}</NewInternalPort>
                  <NewInternalClient>{localIp}</NewInternalClient>
                  <NewEnabled>1</NewEnabled>
                  <NewPortMappingDescription>{description}</NewPortMappingDescription>
                  <NewLeaseDuration>3600</NewLeaseDuration>
                </u:AddPortMapping>
              </s:Body>
            </s:Envelope>
            """;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        using var content = new StringContent(soap, Encoding.UTF8, "text/xml");
        content.Headers.Add("SOAPACTION", $"\"{serviceType}#AddPortMapping\"");
        var resp = await http.PostAsync(controlUrl, content, ct);
        return resp.IsSuccessStatusCode;
    }

    private static async Task<string?> GetExternalIpAsync(Uri controlUrl, CancellationToken ct)
    {
        const string serviceType = "urn:schemas-upnp-org:service:WANIPConnection:1";
        var soap = $"""
            <?xml version="1.0"?>
            <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/">
              <s:Body>
                <u:GetExternalIPAddress xmlns:u="{serviceType}"></u:GetExternalIPAddress>
              </s:Body>
            </s:Envelope>
            """;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        using var content = new StringContent(soap, Encoding.UTF8, "text/xml");
        content.Headers.Add("SOAPACTION", $"\"{serviceType}#GetExternalIPAddress\"");
        var resp = await http.PostAsync(controlUrl, content, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        var xml = await resp.Content.ReadAsStringAsync(ct);
        var doc = XDocument.Parse(xml);
        var ip = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "NewExternalIPAddress")?.Value?.Trim();
        return string.IsNullOrWhiteSpace(ip) ? null : ip;
    }

    private static bool IsPrivateOrLoopback(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
            return true;
        var b = ip.GetAddressBytes();
        if (b.Length != 4)
            return false;
        return b[0] == 10 ||
               (b[0] == 172 && b[1] is >= 16 and <= 31) ||
               (b[0] == 192 && b[1] == 168);
    }
}
