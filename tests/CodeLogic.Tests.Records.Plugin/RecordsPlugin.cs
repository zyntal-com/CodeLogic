using CodeLogic.Core.Results;
using CodeLogic.Framework.Application.Plugins;
using CodeLogic.Framework.Libraries;

namespace CodeLogic.Tests.Records;

/// <summary>A normal plugin, written the way plugins always were, that also offers a command.</summary>
public sealed class RecordsPlugin : IPlugin
{
    public PluginManifest Manifest { get; } = new() { Id = "CodeLogic.Tests.Records.Plugin", Name = "Records", Version = "1.0.0" };
    public PluginState State { get; private set; }
    public Task OnConfigureAsync(PluginContext context) => Task.CompletedTask;
    public Task OnInitializeAsync(PluginContext context) => Task.CompletedTask;

    public Task OnStartAsync(PluginContext context)
    {
        context.Commands!.Expose(new Command<int, string>("records.v1/read"), "records.read",
            (id, _) => Task.FromResult(id < 100 ? "public" : "private"),
            (caller, id, _) => Task.FromResult<Result<string>>(id == 0 ? Error.NotFound("records.missing", "No such record") : $"record {id} for {caller.Id}"));
        // Calls the secure plugin like any other command.
        context.Commands.Handle(new Command<int, string>("records.v1/report"),
            (_, id, ct) => context.Commands.CallAsync(new Command<int, string>("probe/read-record"), id, ct));
        State = PluginState.Started;
        return Task.CompletedTask;
    }

    public Task OnUnloadAsync() { State = PluginState.Stopped; return Task.CompletedTask; }
    public Task<HealthStatus> HealthCheckAsync() => Task.FromResult(HealthStatus.Healthy());
    public void Dispose() { }
}
