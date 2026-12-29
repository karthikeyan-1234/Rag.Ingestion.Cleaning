using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Rag.Ingestion.Cleaning;
using Xunit;

namespace Rag.Ingestion.Cleaning.Tests;

/// <summary>Full DI composition against real Presidio, OPA and an OpenBao Agent (PRESIDIO_URL, OPA_URL, BAO_AGENT_URL).</summary>
public sealed class StackFactAttribute : FactAttribute
{
    public StackFactAttribute()
    {
        if (new[] { "PRESIDIO_URL", "OPA_URL", "BAO_AGENT_URL" }.Any(v => Environment.GetEnvironmentVariable(v) is null))
            Skip = "PRESIDIO_URL / OPA_URL / BAO_AGENT_URL not set";
    }
}

public sealed class PresidioFactAttribute : FactAttribute
{
    public PresidioFactAttribute() { if (Environment.GetEnvironmentVariable("PRESIDIO_URL") is null) Skip = "PRESIDIO_URL not set"; }
}

file sealed class Failing(HttpStatusCode? status) : IPrivacyDetector
{
    public string DetectorName => "failing";
    public IReadOnlyCollection<PrivacyCategory> CoveredCategories => [];
    public Task<IReadOnlyList<PrivacyFinding>> DetectAsync(string t, PrivacyPolicy p, CancellationToken c) =>
        throw new HttpRequestException("x", null, status);
}

public class PipelineTests
{
    private sealed record Golden(string Id, string Text, string[][] Expect);

    /// <summary>Structured identifiers only; person names depend on the deployed NER model and are not scored here.</summary>
    [PresidioFact]
    public async Task Golden_corpus_identifiers_are_fully_covered_by_the_real_analyzer()
    {
        // The highest threshold a tenant may set.
        var policy = (await new FakePolicy(PrivacyActionMode.Redact).GetPolicyAsync("t", default)) with
            { MinimumConfidence = OpaPrivacyPolicyProvider.MaxMinimumConfidence };
        using var http = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("PRESIDIO_URL")!) };
        var detector = new PresidioAnalyzerDetector(http, Microsoft.Extensions.Options.Options.Create(new PresidioOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PresidioAnalyzerDetector>.Instance);
        var failures = new List<string>();

        foreach (var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "golden", "pii.jsonl")))
        {
            var g = JsonSerializer.Deserialize<Golden>(line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var found = (await detector.DetectAsync(g.Text, policy, default))
                .Where(f => f.Category != PrivacyCategory.PersonName).ToList();
            var missed = g.Expect.Any(e =>
            {
                var at = g.Text.IndexOf(e[1], StringComparison.Ordinal);
                return Enumerable.Range(at, e[1].Length).Where(i => char.IsLetterOrDigit(g.Text[i]))
                    .Any(i => !found.Any(f => i >= f.StartIndex && i < f.StartIndex + f.Length));
            });
            if (missed || g.Expect.Length == 0 && found.Count > 0) failures.Add(g.Id);
        }

        Assert.Equal("", string.Join(",", failures));
    }

    [Theory]
    [InlineData(503, true)]
    [InlineData(400, false)]
    public async Task Only_transient_failures_are_retryable(int status, bool retryable)
    {
        var svc = new CompositeEnterprisePrivacyService(new FakePolicy(PrivacyActionMode.Redact), [new Failing((HttpStatusCode)status)],
            new CountingVault(),
            Microsoft.Extensions.Options.Options.Create(new PrivacyOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CompositeEnterprisePrivacyService>.Instance);

        var r = await svc.ProtectTextAsync("t", "d", "v", "text", false);

        Assert.True(r.ShouldQuarantine);
        Assert.Equal(retryable, r.Retryable);
    }

    [Fact]
    public void Budget_hints_follow_section_length_and_stay_ordered()
    {
        static string Doc(int chars) => string.Join("\n\n", Enumerable.Repeat(new string('a', chars), 4));

        var (small, _) = RagHandoff.Suggest(ChunkProfile.Policy, Doc(200));
        var (large, basis) = RagHandoff.Suggest(ChunkProfile.Policy, Doc(9000));
        Assert.Equal((256, 10), (small.ChunkTokens, small.KContext));
        Assert.Equal((768, 5), (large.ChunkTokens, large.KContext));
        Assert.True(basis.StartsWith("measured:Policy;sections=4", StringComparison.Ordinal));
        Assert.Equal("default:Narrative", RagHandoff.Suggest(ChunkProfile.Narrative, "One short letter.").Basis);
        Assert.True(RagHandoff.DefaultBudgets.Values.All(b => b.KRetrieve >= b.KRerank && b.KRerank >= b.KContext));
    }

    [Fact]
    public void Handoff_chooses_profile_by_structure_not_language_and_rejects_unready_documents()
    {
        var pkg = new ExtractedFilePackage("f", "v", "t", "a.pdf", "pdf", "", null, null, 1);
        Assert.Equal(ChunkProfile.Policy, RagHandoff.Classify("1.1 Cover\n1.2 Limits\n1.3 Claims", pkg));
        Assert.Equal(ChunkProfile.Policy, RagHandoff.Classify("المادة 1\nالمادة 2\nالمادة 3", pkg));
        Assert.Equal(ChunkProfile.Narrative, RagHandoff.Classify("An ordinary English letter.", pkg));

        var held = new CleanupOutcome(OutcomeHandling.DeferredForRetry, null, new DocumentProfile(null, new Dictionary<string, int>(), 0, null, 0),
            null, "p", null, new Dictionary<PrivacyCategory, int>(), [], []);
        Assert.Throws<InvalidOperationException>(() => RagHandoff.Create(held, pkg));
    }

    [Fact]
    public async Task Host_start_fails_fast_when_the_vault_is_not_registered()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging().AddCleanupStage(config).AddOpaPrivacyPolicies(config);
        var check = services.BuildServiceProvider().GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .Single(h => h.GetType().Name == "RequiredServicesCheck");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(default));
        Assert.Contains("IPseudonymVault", ex.Message);
    }

    [StackFact]
    public async Task Real_stack_protects_a_bilingual_document()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cleanup:Presidio:AnalyzerBaseUri"] = Environment.GetEnvironmentVariable("PRESIDIO_URL"),
            ["Cleanup:OpenBao:Address"] = Environment.GetEnvironmentVariable("BAO_AGENT_URL"),
            ["Cleanup:Opa:Address"] = Environment.GetEnvironmentVariable("OPA_URL")
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging().AddCleanupStage(config).AddOpaPrivacyPolicies(config).AddOpenBaoPseudonymVault(config);
        var manager = services.BuildServiceProvider().GetRequiredService<ICleanupManager>();
        const string text = "The insured John Smith can be reached on +971 50 123 4567. Card 4111 1111 1111 1111.\n\n" +
                            "رقم الهوية ٧٨٤-١٩٩٠-١٢٣٤٥٦٧-١ والبريد a@b.com \U0001F600 هاتف0501234567\n\n" +
                            "Deploy key AKIAQ3EGWN5XJ7RT2KPL and ghp_" + "x7Kd9QmLp2Vn8RtY4bHj6WcZ1sFg3AeU5oIk end.";

        var o = await manager.CleanFileAsync(new ExtractedFilePackage("f", "v", "t1", "p.pdf", "pdf", text, null, 0.99, 1));

        Assert.Equal(OutcomeHandling.ReadyForIndexing, o.Handling);
        foreach (var secret in new[] { "John Smith", "123 4567", "4111", "١٩٩٠", "a@b.com", "0501234567", "AKIAQ3EG", "x7Kd9QmL" })
            Assert.DoesNotContain(secret, o.TidiedText);
        Assert.Contains("\U0001F600", o.TidiedText);
        Assert.Contains("[PII:Phone:v1:", o.TidiedText);
        Assert.Contains("[REDACTED:PaymentCard]", o.TidiedText); // t1 has no card override: default Redact
    }

    [StackFact]
    public async Task Real_analyzer_passes_the_coverage_health_check()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cleanup:Presidio:AnalyzerBaseUri"] = Environment.GetEnvironmentVariable("PRESIDIO_URL")
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging().AddCleanupStage(config);

        var report = await services.BuildServiceProvider()
            .GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>().CheckHealthAsync();

        Assert.Equal("Healthy:", $"{report.Status}:{report.Entries["presidio-coverage"].Description}");
    }
}
