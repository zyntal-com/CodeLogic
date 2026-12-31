namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>Streaming access to private broker-owned binary files. The caller retains stream ownership.</summary>
public partial interface ISandboxServices
{
    /// <summary>Replace a binary file after all chunks have passed quota checks.</summary>
    Task StoreAsync(string key, Stream source, CancellationToken ct = default);
    /// <summary>Copy a binary file to a worker stream.</summary>
    Task FetchAsync(string key, Stream destination, CancellationToken ct = default);
    /// <summary>Delete one private file by key.</summary>
    Task DeleteAsync(string key, CancellationToken ct = default);
}

internal sealed record FilePart(string Key, long Offset = 0, byte[]? Data = null, Guid Transfer = default);

internal sealed partial class Services
{
    public async Task DeleteAsync(string key, CancellationToken ct = default) =>
        (await channel.CallAsync("file:delete", new FilePart(key), ct)).OrThrow();

    public async Task StoreAsync(string key, Stream source, CancellationToken ct = default)
    {
        Guid id = Guid.NewGuid();
        var command = new FilePart(key, Transfer: id);
        (await channel.CallAsync("file:open", command, ct)).OrThrow();
        try
        {
            byte[] buffer = new byte[Transfers.Chunk];
            while (true)
            {
                int count = await source.ReadAsync(buffer, ct);
                if (count == 0) break;
                (await channel.CallAsync("file:append", command with { Data = buffer[..count] }, ct)).OrThrow();
            }
            (await channel.CallAsync("file:commit", command, ct)).OrThrow();
        }
        catch
        {
            try { await channel.CallAsync("file:abort", command, CancellationToken.None); } catch (Exception) { }
            throw;
        }
    }

    public async Task FetchAsync(string key, Stream destination, CancellationToken ct = default)
    {
        long offset = 0;
        while (true)
        {
            var bytes = (await channel.CallAsync("file:read", new FilePart(key, offset), ct)).OrThrow().GetBytesFromBase64();
            if (bytes.Length == 0) return;
            await destination.WriteAsync(bytes, ct);
            offset += bytes.Length;
        }
    }
}

internal sealed partial class Broker : IDisposable
{
    private FilePart? pending;
    private long remaining;
    private bool closed;
    private string Temporary => Path.Combine(storage, ".binary-pending");

    private object FileOperation(string method, FilePart part)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            string path = Key(part.Key);
            if (method == "file:read")
            {
                using var input = File.OpenRead(path);
                if (part.Offset < 0 || part.Offset > input.Length || input.Length > approval.StorageBytes)
                    throw new InvalidDataException();
                input.Position = part.Offset;
                byte[] bytes = new byte[Math.Min(Transfers.Chunk, input.Length - part.Offset)];
                input.ReadExactly(bytes);
                return bytes;
            }
            if (method == "file:delete" && pending == null) { File.Delete(path); return true; }
            if (method == "file:open" && pending == null && part.Transfer != Guid.Empty)
            {
                var files = new DirectoryInfo(storage).GetFiles();
                if (files.Length >= 128 && !File.Exists(path)) throw Full();
                remaining = approval.StorageBytes - files.Where(f => f.FullName != path).Sum(f => f.Length);
                if (remaining < 0) throw Full();
                using var temp = new FileStream(Temporary, FileMode.CreateNew, FileAccess.Write);
                pending = part with { Data = null };
                return true;
            }
            if (pending == null || pending.Key != part.Key || part.Transfer != pending.Transfer)
                throw new UnauthorizedAccessException();
            switch (method)
            {
                case "file:append" when part.Data is { Length: > 0 and <= Transfers.Chunk } bytes:
                    if (bytes.Length > remaining) throw Full();
                    using (var output = new FileStream(Temporary, FileMode.Append, FileAccess.Write)) output.Write(bytes);
                    remaining -= bytes.Length;
                    break;
                case "file:commit":
                    File.Move(Temporary, path, true);
                    pending = null;
                    break;
                case "file:abort":
                    File.Delete(Temporary);
                    pending = null;
                    break;
                default: throw new UnauthorizedAccessException();
            }
            return true;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            closed = true;
            if (pending != null) File.Delete(Temporary);
            pending = null;
        }
    }
}
