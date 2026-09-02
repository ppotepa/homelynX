using TorrentBot.Contracts.Bus;
using TorrentBot.Contracts.Capabilities;
using TorrentBot.Contracts.Context;
using TorrentBot.Contracts.Invocation;
using TorrentBot.Contracts.Jobs;
using TorrentBot.Contracts.Plugins;
using TorrentBot.Contracts.Query;
using TorrentBot.Contracts.Repositories;
using TorrentBot.Engine.Context;

namespace TorrentBot.Engine;

public interface IEngine
{
    bool IsRunning { get; }
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    void RegisterPlugin(IPlugin plugin);
    Task<ExecutionResult> SubmitAsync(Invocation invocation, CancellationToken cancellationToken = default);

    Job? GetJob(string jobId);
    IReadOnlyList<Job> ListJobs();
    Task<JobCancellationResult> CancelJobAsync(string jobId, UserContext actor, IRequestContext request, CancellationToken ct = default);
    IDisposable Subscribe<T>(Action<CorrelatedMessage<T>> handler) where T : class;
    IReadOnlyList<QuerySourceMeta> GetQuerySourceManifests();
    Task<QueryResult> QueryAsync(string source, QuerySpec spec, CancellationToken ct = default);
    IReadOnlyList<CapabilityContract> GetCapabilityContracts(string? scope = null);
    IReadOnlyList<PluginDescriptor> GetRegisteredPlugins();
    ConversationContextStore? ConversationContextStore { get; }
}
