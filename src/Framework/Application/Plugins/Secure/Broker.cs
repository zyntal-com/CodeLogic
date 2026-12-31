using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeLogic.Core.Results;

namespace CodeLogic.Framework.Application.Plugins.Secure;

internal sealed record HttpQuery(string Url, string Method, byte[]? Body = null, string? ContentType = null);
internal sealed record HttpReply(int Status, byte[] Body, string? ContentType);
internal sealed record WriteRequest(string Name, string Value);

internal sealed partial class Broker(Approval approval, string storage, PluginSession session)
{
    private readonly Lock gate = new();
    private int logCount;
    private int calls;
    private long window = Environment.TickCount64;

    internal async Task<object?> Dispatch(string method, JsonElement payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (Environment.TickCount64 - window >= 60000) { window = Environment.TickCount64; calls = logCount = 0; }
            if (++calls > 600) throw new SandboxException(Error.Unavailable(SandboxErrors.Busy, "Too many calls this minute."));
        }
        bool succeeded = false;
        try
        {
            var result = await Execute(method, payload, ct);
            succeeded = true;
            return result;
        }
        finally
        {
            var name = method.StartsWith("call:", StringComparison.Ordinal) && approval.Commands.Any(c => c.Operation == method[5..])
                ? method : method is "settings" or "permissions" or "log" or "read" or "write" or "http" or "device" or "credential" or "event" or "file:read" or "file:open" or "file:append" or "file:commit" or "file:abort" or "file:delete" ? method : "unknown";
            try { approval.Audit?.Invoke(new(approval.Review.Manifest.Id, name, succeeded)); }
            catch (Exception) { /* Observers cannot change a committed result. */ }
        }
    }

    private async Task<object?> Execute(string method, JsonElement payload, CancellationToken ct)
    {
        switch (method)
        {
            case "event":
                var item = payload.Deserialize<TopicMessage>()!;
                return (await session.PublishAsync(item.Topic, item.Value, ct)).ValueOrThrow();
            case "device":
            case "credential":
                var request = payload.Deserialize<AdapterRequest>()!;
                var resource = request.Resource;
                var operation = method + ":" + request.Action;
                var binding = approval.Adapters.SingleOrDefault(a => a.Operation == operation && a.Resource == resource);
                if (binding == null || !await session.CheckAsync(operation, binding.Permission, resource, ct))
                    throw new UnauthorizedAccessException();
                ct.ThrowIfCancellationRequested();
                return await binding.Invoke(session.Caller, request.Value, ct);
            case "settings": return approval.Settings;
            case "permissions": return new { approval.Commands, approval.HttpRules, approval.StorageBytes };
            case "log":
                var line = payload.GetString()!;
                lock (gate) if (++logCount > 60 || line.Length > 1024 || line.Any(char.IsControl)) throw new UnauthorizedAccessException();
                approval.Log?.Invoke(line);
                return true;
            case "file:read":
            case "file:open":
            case "file:append":
            case "file:commit":
            case "file:abort":
            case "file:delete":
                return FileOperation(method, payload.Deserialize<FilePart>()!);
            case "read":
                var text = Key(payload.GetString()!);
                if (new FileInfo(text).Length > 128 * 1024) throw new InvalidDataException("Use FetchAsync.");
                return File.ReadAllText(text);
            case "write":
                var write = payload.Deserialize<WriteRequest>()!;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    if (Encoding.UTF8.GetByteCount(write.Value) > 128 * 1024) throw new InvalidDataException("Use StoreAsync.");
                    if (pending != null) throw new IOException("Storage busy.");
                    var path = Key(write.Name);
                    var files = new DirectoryInfo(storage).GetFiles();
                    if ((files.Length >= 128 && !File.Exists(path)) ||
                        files.Where(f => f.FullName != path).Sum(f => f.Length) + Encoding.UTF8.GetByteCount(write.Value) > approval.StorageBytes)
                        throw Full();
                    var temp = Path.Combine(storage, ".pending");
                    File.WriteAllText(temp, write.Value);
                    File.Move(temp, path, true);
                }
                return true;
            case "http": return await SendHttp(payload.Deserialize<HttpQuery>()!, ct);
            default:
                if (method.StartsWith("call:device:", StringComparison.Ordinal) || method.StartsWith("call:credential:", StringComparison.Ordinal) ||
                    !method.StartsWith("call:", StringComparison.Ordinal)) throw new UnauthorizedAccessException();
                var result = await session.DispatchAsync(method[5..], payload, ct);
                return result.OrThrow();
        }
    }

    private static SandboxException Full() => new(Error.Conflict(SandboxErrors.StorageFull, "The storage limit is reached."));

    private string Key(string name)
    {
        if (approval.StorageBytes <= 0 || !Packages.ValidName(name) || !Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,79}\z"))
            throw new UnauthorizedAccessException();
        Directory.CreateDirectory(storage);
        Packages.Plain(storage);
        var path = Path.Combine(storage, name);
        if (File.Exists(path)) Packages.Plain(path);
        return path;
    }

    // Preview only supports exact public DNS hosts over IPv4 and HTTPS GET.
    internal static bool Public(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork || NetworkInterfaceAddresses().Contains(ip)) return false;
        return !Blocked.Any(n => n.Contains(ip));
    }

    private static IEnumerable<IPAddress> NetworkInterfaceAddresses() =>
        System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(i => i.GetIPProperties().UnicastAddresses.Select(a => a.Address));

    private static readonly System.Net.IPNetwork[] Blocked = new[] {
        "0.0.0.0/8","10.0.0.0/8","100.64.0.0/10","127.0.0.0/8","169.254.0.0/16","172.16.0.0/12",
        "192.0.0.0/24","192.0.2.0/24","192.88.99.0/24","192.168.0.0/16","198.18.0.0/15",
        "198.51.100.0/24","203.0.113.0/24","224.0.0.0/3","168.63.129.16/32"
    }.Select(System.Net.IPNetwork.Parse).ToArray();

    private async Task<HttpReply> SendHttp(HttpQuery query, CancellationToken ct)
    {
        var uri = new Uri(query.Url);
        if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || query.Url.Length > 4096 ||
            query.Method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD") ||
            query.Body?.Length > 65536 || (query.Body != null && query.Method is "GET" or "HEAD"))
            throw new UnauthorizedAccessException();
        var rule = approval.HttpRules.FirstOrDefault(r => r.Method == query.Method &&
            r.Host == uri.IdnHost && r.Port == uri.Port);
        bool local = rule?.Local == true;
        if (rule == null) throw new UnauthorizedAccessException();
        if (local)
        {
            if (!IPAddress.TryParse(uri.IdnHost, out var address) ||
                !(address.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]) ||
                NetworkInterfaceAddresses().Contains(address)) throw new UnauthorizedAccessException();
        }
        else if (uri.HostNameType != UriHostNameType.Dns) throw new UnauthorizedAccessException();
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxResponseHeadersLength = 16,
            ConnectCallback = async (context, token) =>
            {
                if (context.DnsEndPoint.Port != uri.Port || !string.Equals(context.DnsEndPoint.Host, uri.IdnHost, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException();
                var addresses = local ? new[] { IPAddress.Parse(uri.IdnHost) } : await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, AddressFamily.InterNetwork, token);
                if (addresses.Length == 0 || (!local && !addresses.All(Public))) throw new UnauthorizedAccessException();
                Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try { await socket.ConnectAsync(addresses[0], uri.Port, token); return new NetworkStream(socket, true); }
                catch { socket.Dispose(); throw; }
            }
        };
        using var http = new HttpClient(handler) { MaxResponseContentBufferSize = 32768 };
        using var request = new HttpRequestMessage(new HttpMethod(query.Method), uri);
        if (query.Body != null)
        {
            request.Content = new ByteArrayContent(query.Body);
            if (query.ContentType is "application/json" or "application/octet-stream" or "text/plain")
                request.Content.Headers.ContentType = new(query.ContentType);
            else if (query.ContentType != null) throw new UnauthorizedAccessException();
        }
        using var response = await http.SendAsync(request, ct);
        if ((int)response.StatusCode is >= 300 and < 400) throw new UnauthorizedAccessException();
        return new((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(ct), response.Content.Headers.ContentType?.MediaType);
    }
}
