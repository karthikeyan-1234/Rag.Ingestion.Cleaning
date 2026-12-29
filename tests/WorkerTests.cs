using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Rag.Ingestion.Cleaning;
using Rag.Ingestion.Worker;
using Rebus.Activation;
using Rebus.Bus;
using Rebus.Config;
using Rebus.Encryption;
using Rebus.Serialization.Json;
using Xunit;

namespace Rag.Ingestion.Cleaning.Tests;

/// <summary>Needs PostgreSQL (RAG_PG) plus the Presidio, OPA and OpenBao Agent used by the stack tests.</summary>
public sealed class WorkerFactAttribute : FactAttribute
{
    public WorkerFactAttribute()
    {
        if (new[] { "RAG_PG", "PRESIDIO_URL", "OPA_URL", "BAO_AGENT_URL" }.Any(v => Environment.GetEnvironmentVariable(v) is null))
            Skip = "RAG_PG / PRESIDIO_URL / OPA_URL / BAO_AGENT_URL not set";
    }
}

public class WorkerTests
{
    private static string Env(string name) => Environment.GetEnvironmentVariable(name)!;

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _table = "rag_test_" + Guid.NewGuid().ToString("N")[..10];
        private readonly string _key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        private readonly List<IDisposable> _buses = [];
        private IHost? _worker;

        public TaskCompletionSource<DocumentCleaned> Cleaned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<DocumentHeld> Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IBus Listen(string queue)
        {
            var activator = new BuiltinHandlerActivator();
            activator.Handle<DocumentCleaned>(m => { Cleaned.TrySetResult(m); return Task.CompletedTask; });
            activator.Handle<DocumentHeld>(m => { Held.TrySetResult(m); return Task.CompletedTask; });
            var bus = Configure.With(activator)
                .Transport(t => t.UsePostgreSql(Env("RAG_PG"), _table, queue))
                .Serialization(s => s.UseSystemTextJson())
                .Options(o => o.EnableEncryption(_key))
                .Start();
            _buses.Add(activator);
            return bus;
        }

        public async Task StartWorker(string presidio)
        {
            var config = new Dictionary<string, string?>
            {
                ["Cleanup:Presidio:AnalyzerBaseUri"] = presidio,
                ["Cleanup:Opa:Address"] = Env("OPA_URL"),
                ["Cleanup:OpenBao:Address"] = Env("BAO_AGENT_URL"),
                ["Worker:ConnectionString"] = Env("RAG_PG"),
                ["Worker:MessageEncryptionKey"] = _key,
                ["Worker:TableName"] = _table,
                ["Worker:MaxDeliveryAttempts"] = "2",
                ["Worker:RetryDelays:0"] = "00:00:03",
                ["Worker:RetryDelays:1"] = "00:00:03"
            };
            _worker = new HostBuilder()
                .ConfigureServices(s => s.AddLogging().AddCleaningWorker(new ConfigurationBuilder().AddInMemoryCollection(config).Build()))
                .Build();
            await _worker.StartAsync();
        }

        public async Task<List<(string Recipient, string Body)>> Rows()
        {
            await using var connection = new NpgsqlConnection(Env("RAG_PG"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"select recipient, body from {_table}", connection);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<(string, string)>();
            while (await reader.ReadAsync())
                rows.Add((reader.GetString(0), Encoding.UTF8.GetString((byte[])reader.GetValue(1))));
            return rows;
        }

        public async ValueTask DisposeAsync()
        {
            if (_worker is not null) { await _worker.StopAsync(); _worker.Dispose(); }
            foreach (var bus in _buses) bus.Dispose();
        }
    }

    private static CleanDocument Document(string tenant, string text) =>
        new(new ExtractedFilePackage("f1", "v1", tenant, "John Smith claim.pdf", "pdf", text, null, 0.99, 1));

    [WorkerFact]
    public async Task Queued_document_is_protected_and_is_ciphertext_at_rest()
    {
        await using var rig = new Rig();
        var sender = rig.Listen("test-sender");
        await sender.Advanced.Routing.Send("rag-clean", Document("t1", "Call +971 50 123 4567 about card 4111 1111 1111 1111."));

        var queued = (await rig.Rows()).Single(r => r.Recipient == "rag-clean");
        Assert.DoesNotContain("4111", queued.Body);
        Assert.DoesNotContain("John", queued.Body);

        rig.Listen("rag-index");
        await rig.StartWorker(Env("PRESIDIO_URL"));
        var cleaned = await rig.Cleaned.Task.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Contains("[PII:Phone:v1:", cleaned.Request.Text);
        Assert.Contains("[REDACTED:PaymentCard]", cleaned.Request.Text);
        Assert.Equal("t1/f1/v1/clean-4.0", cleaned.Request.IdempotencyKey);
    }

    [WorkerFact]
    public async Task Dependency_outage_is_retried_then_sent_to_review_without_the_text()
    {
        await using var rig = new Rig();
        var sender = rig.Listen("test-sender");
        rig.Listen("rag-review");
        await rig.StartWorker("http://127.0.0.1:9/");
        var started = DateTime.UtcNow;

        await sender.Advanced.Routing.Send("rag-clean", Document("t1", "secret text 4111 1111 1111 1111"));
        var held = await rig.Held.Task.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OutcomeHandling.DeferredForRetry, held.Handling);
        // The transport truncates a delay to whole seconds, so allow one second per deferral.
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(4), "both delays were honoured");
        Assert.DoesNotContain("4111", System.Text.Json.JsonSerializer.Serialize(held));
    }

    [WorkerFact]
    public async Task Poison_message_lands_in_the_error_queue_still_encrypted()
    {
        await using var rig = new Rig();
        var sender = rig.Listen("test-sender");
        await rig.StartWorker(Env("PRESIDIO_URL"));

        // A null package makes the handler throw on every delivery.
        await sender.Advanced.Routing.Send("rag-clean", new CleanDocument(null!));
        List<(string Recipient, string Body)> rows = [];
        for (var i = 0; i < 100 && !rows.Any(r => r.Recipient == "rag-clean-error"); i++)
        {
            await Task.Delay(200);
            rows = await rig.Rows();
        }

        var poisoned = rows.Single(r => r.Recipient == "rag-clean-error");
        Assert.DoesNotContain("package", poisoned.Body.ToLowerInvariant());
    }
}
