using System.Text.Json;
using CodeLogic.Core.Results;

namespace CodeLogic.Framework.Application.Plugins.Secure;

/// <summary>What a secure plugin is doing.</summary>
public enum SecurePluginStatus
{
    /// <summary>Not ready yet.</summary>
    Starting,
    /// <summary>Ready for calls.</summary>
    Running,
    /// <summary>It stopped unexpectedly and is being started again.</summary>
    Restarting,
    /// <summary>It stopped unexpectedly too often and stays off until it's loaded again.</summary>
    Quarantined,
    /// <summary>Unloaded or revoked.</summary>
    Stopped
}

/// <summary>Runs one approved package: starts its worker, answers its calls and restarts it after a crash.</summary>
internal sealed partial class SandboxInstance(PluginCommandRegistry registry, SandboxPaths paths, Approval approval, Action<Exception> quarantined)
{
    private const int MaxCrashes = 3;
    private static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(10);

    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Approval approval = approval.Freeze();
    private Task supervisor = Task.CompletedTask;
    private volatile Channel? current;
    private volatile PluginSession? activeSession;
    private volatile bool verified;
    private volatile int generation;

    internal PackageReview Review => approval.Review;
    internal string? Snapshot { get; private set; }
    internal SecurePluginStatus Status { get; private set; }
    internal Health? Health { get; private set; }
    internal Exception? LastFailure { get; private set; }

    internal async Task StartAsync(string source, CancellationToken ct)
    {
        supervisor = Task.Run(() => SuperviseAsync(source), CancellationToken.None);
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Refuse new work at once, then end the worker.</summary>
    internal async Task StopAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        activeSession?.Dispose();
        await supervisor.ConfigureAwait(false);
    }

    private async Task SuperviseAsync(string source)
    {
        string? staged = null;
        Queue<long> crashes = new();
        try
        {
            Snapshot = Packages.Install(paths, source, approval);
            staged = Packages.Stage(paths, Snapshot, approval);
            var runtime = WorkerRuntime.Prepare(paths.Root, paths.Dotnet);
            while (true)
            {
                if (Packages.Inspect(staged).Digest != approval.Review.Digest) throw new InvalidDataException("The staged package changed.");
                generation++;
                try
                {
                    await RunOnceAsync(runtime, staged).ConfigureAwait(false);
                    LastFailure = new InvalidOperationException("The worker stopped unexpectedly.");
                }
                catch (Exception ex) when (ready.Task.IsCompletedSuccessfully && !stop.IsCancellationRequested) { LastFailure = ex; }
                finally
                {
                    verified = false;
                    activeSession = null;
                    Health = null;
                }
                stop.Token.ThrowIfCancellationRequested();

                // Only recent crashes count, so a plugin that runs for months isn't switched off by three old ones.
                long now = Environment.TickCount64;
                while (crashes.TryPeek(out long oldest) && now - oldest > CrashWindow.TotalMilliseconds) crashes.Dequeue();
                crashes.Enqueue(now);
                if (crashes.Count >= MaxCrashes) break;
                Status = SecurePluginStatus.Restarting;
                await Task.Delay(TimeSpan.FromSeconds(crashes.Count), stop.Token).ConfigureAwait(false);
            }
            Status = SecurePluginStatus.Quarantined;
            quarantined(LastFailure!);
        }
        catch (Exception ex)
        {
            if (!stop.IsCancellationRequested) LastFailure = ex;
            Status = stop.IsCancellationRequested ? SecurePluginStatus.Stopped : SecurePluginStatus.Quarantined;
            if (!ready.TrySetException(ex) && !stop.IsCancellationRequested) quarantined(ex);
        }
        finally
        {
            try { if (staged != null) Directory.Delete(staged, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a leftover copy is harmless */ }
        }
    }

    private async Task RunOnceAsync(WorkerRuntime runtime, string staged)
    {
        using var session = registry.OpenRestricted("secure:" + Review.Manifest.Id);
        activeSession = session;
        stop.Token.ThrowIfCancellationRequested();
        foreach (var grant in approval.Commands) registry.Grant(session, grant.Operation, grant.Permission, grant.Resource);
        // Storage belongs to the plugin, not to one version of it, so it's still there after an update.
        using var broker = new Broker(approval, Path.Combine(paths.Root, "data", Packages.Folder(Review.Manifest.Id)), session);
        using IWorkerProcess process = OperatingSystem.IsWindows() ? WindowsLauncher.Start(runtime, staged)
            : OperatingSystem.IsLinux() ? await LinuxLauncher.StartAsync(runtime, staged, stop.Token).ConfigureAwait(false)
            : throw new PlatformNotSupportedException("Secure plugins run on Windows and Linux only.");
        verified = true;
        CheckRequirements();
        using var channel = new Channel(process.Input, process.Output);
        await ServeAsync(channel, broker, session).ConfigureAwait(false);
    }

    private async Task ServeAsync(Channel channel, Broker broker, PluginSession session)
    {
        var pump = Task.Run(() => channel.RunAsync(async (operation, data, ct) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, ct);
            return await broker.Dispatch(operation, data, linked.Token).ConfigureAwait(false);
        }));
        var started = (await channel.CallAsync("start", Worker.Protocol, stop.Token, control: true).ConfigureAwait(false)).OrThrow();
        if (started.GetString() != Review.Manifest.Id) throw new InvalidDataException("The worker loaded a different plugin.");
        Health = await CheckHealthAsync(channel).ConfigureAwait(false);
        if (Health.Level == "Unhealthy" && !ready.Task.IsCompleted) throw new InvalidOperationException("The plugin is unhealthy: " + Health.Message);

        foreach (var topic in approval.Commands.Where(c => c.Operation == "events.subscribe").Select(c => c.Resource))
            session.Subscribe<JsonElement>(topic, async (_, value, ct) =>
                (await channel.CallAsync("event", new TopicMessage(topic, value), ct).ConfigureAwait(false)).OrThrow());

        current = channel;
        Status = SecurePluginStatus.Running;
        ready.TrySetResult();
        try
        {
            while (true)
            {
                await Task.WhenAny(pump, Task.Delay(5000, stop.Token)).ConfigureAwait(false);
                stop.Token.ThrowIfCancellationRequested();
                if (pump.IsCompleted) return;
                Health = await CheckHealthAsync(channel).ConfigureAwait(false);
            }
        }
        finally
        {
            current = null;
            session.Dispose();
            if (stop.IsCancellationRequested && !pump.IsCompleted)
            {
                using var grace = new CancellationTokenSource(1500);
                await channel.CallAsync("stop", null, grace.Token, control: true).ConfigureAwait(false);
            }
        }
    }

    private async Task<Health> CheckHealthAsync(Channel channel)
    {
        var health = (await channel.CallAsync("health", null, stop.Token, control: true).ConfigureAwait(false)).OrThrow().Deserialize<Health>()
            ?? throw new InvalidDataException("Invalid health answer.");
        string message = new([.. (health.Message ?? "").Take(200).Select(c => char.IsControl(c) ? ' ' : c)]);
        return new(health.Level is "Healthy" or "Degraded" ? health.Level : "Unhealthy", message);
    }

    internal async Task<Result<TResult>> CallAsync<TRequest, TResult>(Command<TRequest, TResult> command, TRequest request, CancellationToken ct)
    {
        if (current is not { } channel || stop.IsCancellationRequested)
            return Error.Unavailable(PluginErrors.Unavailable, $"'{Review.Manifest.Id}' isn't running.");
        return await channel.InvokeAsync(command, request, ct).ConfigureAwait(false);
    }
}

/// <summary>Health as the worker reports it.</summary>
internal sealed record Health(string Level, string? Message);

internal static class ChannelExtensions
{
    internal static async Task<Result<TResult>> InvokeAsync<TRequest, TResult>(this Channel channel, Command<TRequest, TResult> command, TRequest request, CancellationToken ct)
    {
        var answer = await channel.CallAsync("call:" + command.Name, request, ct).ConfigureAwait(false);
        if (answer.IsFailure) return answer.Error!;
        try { return Result<TResult>.Success(answer.ValueOrThrow().Deserialize<TResult>()!); }
        catch (JsonException) { return Error.Validation(SandboxErrors.Invalid, "The answer has an unexpected format."); }
    }
}
