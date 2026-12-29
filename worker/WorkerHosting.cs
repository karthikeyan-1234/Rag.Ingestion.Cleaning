using System.ComponentModel.DataAnnotations;
using Rag.Ingestion.Cleaning;
using Rebus.Config;
using Rebus.Encryption;
using Rebus.Retry.Simple;
using Rebus.Routing.TypeBased;
using Rebus.Serialization.Json;

namespace Rag.Ingestion.Worker;

public sealed class WorkerOptions
{
    [Required] public string ConnectionString { get; init; } = "";

    /// <summary>Base64 AES-256 key shared by every producer and consumer. Inject from the secret store.</summary>
    [Required] public string MessageEncryptionKey { get; init; } = "";

    public string TableName { get; init; } = "rag_messages";
    public string InputQueue { get; init; } = "rag-clean";
    public string IndexQueue { get; init; } = "rag-index";
    public string ReviewQueue { get; init; } = "rag-review";
    public string ErrorQueue { get; init; } = "rag-clean-error";

    [Range(1, 64)] public int MaxParallelism { get; init; } = 4;

    [Range(1, 20)] public int MaxDeliveryAttempts { get; init; } = 5;

    /// <summary>Back-off for dependency outages; after the last one the document goes to review.</summary>
    public TimeSpan[] RetryDelays { get; set; } = [];

    public static readonly TimeSpan[] DefaultRetryDelays =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)];
}

public static class WorkerHosting
{
    public static IServiceCollection AddCleaningWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddCleanupStage(configuration);
        services.AddOpaPrivacyPolicies(configuration);
        services.AddOpenBaoPseudonymVault(configuration);

        services.AddOptions<WorkerOptions>().Bind(configuration.GetSection("Worker")).ValidateDataAnnotations().ValidateOnStart();
        // The configuration binder appends to arrays, so defaults are applied only when nothing was configured.
        services.PostConfigure<WorkerOptions>(o =>
        {
            if (o.RetryDelays.Length == 0) o.RetryDelays = WorkerOptions.DefaultRetryDelays;
        });

        var w = configuration.GetSection("Worker").Get<WorkerOptions>() ?? new WorkerOptions();
        services.AddRebus(rebus => rebus
            .Transport(t => t.UsePostgreSql(w.ConnectionString, w.TableName, w.InputQueue))
            .Routing(r => r.TypeBased().Map<DocumentCleaned>(w.IndexQueue).Map<DocumentHeld>(w.ReviewQueue))
            .Serialization(s => s.UseSystemTextJson())
            .Options(o =>
            {
                o.EnableEncryption(w.MessageEncryptionKey);
                o.RetryStrategy(errorQueueName: w.ErrorQueue, maxDeliveryAttempts: w.MaxDeliveryAttempts);
                o.SetNumberOfWorkers(1);
                o.SetMaxParallelism(w.MaxParallelism);
            }));
        services.AddRebusHandler<CleanDocumentHandler>();
        return services;
    }
}
