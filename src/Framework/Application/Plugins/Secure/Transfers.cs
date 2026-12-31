using System.Collections.Concurrent;
using System.Text.Json;
using CodeLogic.Core.Results;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>Worker-side stream endpoint. The worker owns each stream until completion or abort.</summary>
public sealed record StreamEndpoint(Func<JsonElement, CancellationToken, Task<Stream>> Open,
    Func<Stream, CancellationToken, Task>? Commit = null);

public partial interface ISandboxServices
{
    /// <summary>Supply a fresh readable stream when the host requests a download.</summary>
    IDisposable OfferDownload(string name, StreamEndpoint endpoint);
    /// <summary>Supply a temporary writable stream. Publish the contents only in Commit.</summary>
    IDisposable AcceptUpload(string name, StreamEndpoint endpoint);
}

internal sealed partial class Services
{
    internal Transfers Transfers { get; } = new();
    public IDisposable OfferDownload(string name, StreamEndpoint endpoint) => Transfers.Register("download:" + name, endpoint);
    public IDisposable AcceptUpload(string name, StreamEndpoint endpoint) => Transfers.Register("upload:" + name, endpoint);
}

internal sealed record TransferFrame(Guid Id, string? Name = null, JsonElement? Metadata = null, byte[]? Bytes = null);

internal sealed class Transfers : IAsyncDisposable
{
    internal const int Chunk = 32768;
    private readonly ConcurrentDictionary<string, StreamEndpoint> endpoints = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (Stream Stream, StreamEndpoint Endpoint, bool Upload)> active = [];
    private readonly SemaphoreSlim mutex = new(1);

    internal IDisposable Register(string name, StreamEndpoint endpoint)
    {
        if (!endpoints.TryAdd(name, endpoint)) throw new InvalidOperationException("Duplicate stream endpoint.");
        return new Lease(() => endpoints.TryRemove(new KeyValuePair<string, StreamEndpoint>(name, endpoint)));
    }

    internal async Task<object> Dispatch(string method, JsonElement data, CancellationToken ct)
    {
        var frame = data.Deserialize<TransferFrame>()!;
        await mutex.WaitAsync(ct);
        try
        {
            if (method == "transfer:open")
            {
                if (active.Count >= 4 || active.ContainsKey(frame.Id) ||
                    !endpoints.TryGetValue(frame.Name!, out var endpoint)) throw new InvalidDataException();
                var stream = await endpoint.Open(frame.Metadata ?? default, ct);
                active.Add(frame.Id, (stream, endpoint, frame.Name!.StartsWith("upload:", StringComparison.Ordinal)));
                return true;
            }
            var item = active[frame.Id];
            switch (method)
            {
                case "transfer:read" when !item.Upload:
                    byte[] buffer = new byte[Chunk];
                    var size = await item.Stream.ReadAsync(buffer, ct);
                    return buffer[..size];
                case "transfer:write" when item.Upload && frame.Bytes is { Length: <= Chunk }:
                    await item.Stream.WriteAsync(frame.Bytes, ct);
                    return true;
                case "transfer:commit":
                case "transfer:abort":
                    active.Remove(frame.Id);
                    await using (item.Stream)
                    {
                        if (method == "transfer:commit" && item.Upload)
                        {
                            await item.Stream.FlushAsync(ct);
                            if (item.Endpoint.Commit != null) await item.Endpoint.Commit(item.Stream, ct);
                        }
                    }
                    return true;
                default: throw new InvalidDataException();
            }
        }
        finally { mutex.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await mutex.WaitAsync();
        try { foreach (var item in active.Values) await item.Stream.DisposeAsync(); active.Clear(); }
        finally { mutex.Release(); }
    }
}

internal sealed partial class SandboxInstance
{
    /// <summary>Copy worker output to a host-selected destination. Discard partial output on failure.</summary>
    public Task<Result<long>> DownloadAsync(string name, object metadata, Stream destination, long limit, CancellationToken ct = default) =>
        CopyAsync(false, name, metadata, destination, limit, ct);

    /// <summary>Send a bounded source to a named worker endpoint. Caller retains stream ownership.</summary>
    public Task<Result<long>> UploadAsync(string name, object metadata, Stream source, long limit, CancellationToken ct = default) =>
        CopyAsync(true, name, metadata, source, limit, ct);

    private async Task<Result<long>> CopyAsync(bool upload, string name, object metadata, Stream stream, long limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var channel = current;
        if (channel == null || stop.IsCancellationRequested)
            return Error.Unavailable(PluginErrors.Unavailable, "No running worker.");
        var id = Guid.NewGuid();
        bool opened = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, channel.Closed, ct);
        var token = lifetime.Token;
        try
        {
            (await channel.CallAsync("transfer:open", new TransferFrame(id, (upload ? "upload:" : "download:") + name,
                JsonSerializer.SerializeToElement(metadata)), token)).OrThrow();
            opened = true;
            byte[] buffer = new byte[Transfers.Chunk];
            long total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count;
                if (upload) count = await stream.ReadAsync(buffer, token);
                else
                {
                    var next = (await channel.CallAsync("transfer:read", new TransferFrame(id), token)).OrThrow();
                    buffer = next.GetBytesFromBase64();
                    count = buffer.Length;
                }
                if (count == 0) break;
                if (count > Transfers.Chunk || count > limit - total)
                    return Error.Validation("plugin.transfer_limit", "Transfer size exceeded.");
                if (upload) (await channel.CallAsync("transfer:write", new TransferFrame(id, Bytes: buffer[..count]), token)).OrThrow();
                else await stream.WriteAsync(buffer, token);
                total += count;
            }
            (await channel.CallAsync("transfer:commit", new TransferFrame(id), token)).OrThrow();
            opened = false;
            return total;
        }
        catch (SandboxException ex) { return ex.Error; }
        catch (Exception) { return Error.Unavailable(PluginErrors.Unavailable, "Transfer interrupted."); }
        finally
        {
            if (opened && !channel.Closed.IsCancellationRequested)
            {
                using var grace = new CancellationTokenSource(1000);
                await channel.CallAsync("transfer:abort", new TransferFrame(id), grace.Token);
            }
        }
    }
}
