using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;
using CodeLogic.Core.Results;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>A request has a method. An answer has none, and carries data or an error.</summary>
internal sealed record Frame(long Id, string? Method, JsonElement? Data, RemoteError? Error = null);

/// <summary>
/// Two-way calls over a private pair of pipes. Everything received is treated as hostile: a message that breaks
/// the protocol closes the channel, which stops the worker.
/// </summary>
internal sealed class Channel(Stream input, Stream output) : IDisposable
{
    internal const int Limit = 256 * 1024;
    /// <summary>Calls in progress per direction. More callers wait for their turn.</summary>
    internal const int Calls = 8;
    /// <summary>Extra room for start, health and stop, so ordinary calls can never block them.</summary>
    internal const int ControlCalls = 2;
    private const string CancelMethod = "$cancel";
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Options = new() { MaxDepth = 24, AllowDuplicateProperties = false };
    private static readonly JsonElement Null = JsonSerializer.SerializeToElement<object?>(null);

    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writer = new(1);
    private readonly SemaphoreSlim slots = new(Calls);
    private readonly SemaphoreSlim controlSlots = new(ControlCalls);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<Result<JsonElement>>> requests = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> handling = new();
    private long sequence;
    private int active;
    private int stuck;
    private int disposed;

    internal CancellationToken Closed => lifetime.Token;

    internal static async Task<Frame> ReadAsync(Stream source, CancellationToken ct)
    {
        byte[] header = new byte[4];
        await source.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > Limit) throw new InvalidDataException("Invalid message length.");
        byte[] bytes = new byte[length];
        await source.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Frame>(bytes, Options) ?? throw new InvalidDataException("Empty message.");
    }

    /// <summary>
    /// Ask the other side to do something. Cancelling only gives up on this call: the other side is told to stop
    /// working on it, and the channel stays open.
    /// </summary>
    internal async Task<Result<JsonElement>> CallAsync(string method, object? payload, CancellationToken ct, bool control = false)
    {
        var data = JsonSerializer.SerializeToElement(payload, Options);
        var lane = control ? controlSlots : slots;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, Closed);
        deadline.CancelAfter(Deadline);
        try { await lane.WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Interrupted(ct); }

        long id = 0;
        bool abandoned = false;
        TaskCompletionSource<Result<JsonElement>> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await WriteAsync(() =>
            {
                id = ++sequence;
                requests[id] = reply;
                return new Frame(id, method, data);
            }, deadline.Token).ConfigureAwait(false);
            return await reply.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The slot stays taken until the other side confirms, so both sides agree on how much is in progress.
            abandoned = requests.ContainsKey(id);
            if (abandoned) _ = AbandonAsync(id, reply.Task, lane);
            return Interrupted(ct);
        }
        catch (InvalidDataException ex) { return Error.Validation(SandboxErrors.Invalid, ex.Message); }
        catch (IOException) { return Interrupted(ct); }
        finally
        {
            if (!abandoned)
            {
                requests.TryRemove(id, out _);
                lane.Release();
            }
        }
    }

    private Error Interrupted(CancellationToken ct) =>
        ct.IsCancellationRequested ? Error.Unavailable(SandboxErrors.Cancelled, "Cancelled.")
        : Closed.IsCancellationRequested ? Error.Unavailable(PluginErrors.Unavailable, "The plugin connection is closed.")
        : Error.Timeout(SandboxErrors.Timeout, "No answer in time.");

    private async Task AbandonAsync(long id, Task reply, SemaphoreSlim lane)
    {
        try
        {
            await WriteAsync(() => new Frame(id, CancelMethod, null), Closed).ConfigureAwait(false);
            await reply.WaitAsync(CancelGrace, Closed).ConfigureAwait(false);
        }
        catch (Exception) { Dispose(); } // It doesn't even confirm a cancellation: the other side hangs.
        finally
        {
            requests.TryRemove(id, out _);
            lane.Release();
        }
    }

    /// <summary>Receive until the channel closes. An exception from <paramref name="dispatch"/> becomes an error answer.</summary>
    internal async Task RunAsync(Func<string, JsonElement, CancellationToken, Task<object?>> dispatch)
    {
        try
        {
            long received = 0;
            while (true)
            {
                var frame = await ReadAsync(input, Closed).ConfigureAwait(false);
                if (frame.Id <= 0) throw new InvalidDataException("Invalid message ID.");
                if (frame.Method == null)
                {
                    if (!requests.TryRemove(frame.Id, out var reply)) throw new InvalidDataException("Unexpected answer.");
                    reply.TrySetResult(frame.Error is { } error ? error.Restore() : Result<JsonElement>.Success(frame.Data ?? Null));
                }
                else if (frame.Method == CancelMethod)
                {
                    if (frame.Id > received) throw new InvalidDataException("Unknown call.");
                    if (handling.TryGetValue(frame.Id, out var call))
                        try { _ = call.CancelAsync(); } catch (ObjectDisposedException) { /* just finished */ }
                }
                else
                {
                    if (frame.Id <= received || frame.Method.Length is 0 or > 160 || frame.Error != null ||
                        Interlocked.Increment(ref active) > Calls + ControlCalls)
                        throw new InvalidDataException("Invalid or excessive call.");
                    received = frame.Id;
                    var cancel = CancellationTokenSource.CreateLinkedTokenSource(Closed);
                    handling[frame.Id] = cancel;
                    _ = Task.Run(() => HandleAsync(frame, dispatch, cancel));
                }
            }
        }
        catch (Exception) { /* closed, or a protocol violation: either way the channel ends */ }
        finally { Dispose(); }
    }

    private async Task HandleAsync(Frame frame, Func<string, JsonElement, CancellationToken, Task<object?>> dispatch,
        CancellationTokenSource cancel)
    {
        Frame reply;
        try
        {
            cancel.CancelAfter(Deadline);
            if (Volatile.Read(ref stuck) >= Calls)
                throw new SandboxException(Error.Unavailable(SandboxErrors.Busy, "Too much unfinished work."));
            var work = dispatch(frame.Method!, frame.Data ?? Null, cancel.Token);
            object? data;
            try { data = await work.WaitAsync(cancel.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!work.IsCompleted)
            {
                // The handler ignores its cancellation. Answer anyway, but count it until it really ends.
                Interlocked.Increment(ref stuck);
                _ = work.ContinueWith(finished => { _ = finished.Exception; Interlocked.Decrement(ref stuck); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            reply = new(frame.Id, null, JsonSerializer.SerializeToElement(data, Options));
        }
        catch (Exception ex) { reply = new(frame.Id, null, null, RemoteError.From(ex)); }
        finally
        {
            handling.TryRemove(frame.Id, out _);
            cancel.Dispose();
        }

        // The other side may start a new call as soon as it has the answer, so stop counting just before writing it.
        bool counted = true;
        Frame Answer(Frame answer)
        {
            if (counted) Interlocked.Decrement(ref active);
            counted = false;
            return answer;
        }
        try
        {
            try { await WriteAsync(() => Answer(reply), Closed).ConfigureAwait(false); }
            catch (InvalidDataException ex)
            {
                var tooLarge = RemoteError.From(Error.Validation(SandboxErrors.Invalid, ex.Message));
                await WriteAsync(() => Answer(new(frame.Id, null, null, tooLarge)), Closed).ConfigureAwait(false);
            }
        }
        catch (Exception) { Dispose(); }
    }

    /// <summary>Write one whole message. <paramref name="ct"/> only applies while waiting: half a message would break the channel.</summary>
    private async Task WriteAsync(Func<Frame> create, CancellationToken ct)
    {
        await writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(create(), Options);
            if (body.Length > Limit) throw new InvalidDataException("The message is too large.");
            byte[] message = new byte[body.Length + 4];
            BinaryPrimitives.WriteInt32BigEndian(message, body.Length);
            body.CopyTo(message, 4);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Closed);
            timeout.CancelAfter(Deadline);
            try
            {
                await output.WriteAsync(message, timeout.Token).ConfigureAwait(false);
                await output.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Dispose();
                throw new IOException("The channel is closed.", ex);
            }
        }
        finally { writer.Release(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        input.Dispose();
        output.Dispose();
    }
}
