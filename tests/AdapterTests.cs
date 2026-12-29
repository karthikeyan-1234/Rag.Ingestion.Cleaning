using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rag.Ingestion.Cleaning;
using VaultSharp;
using VaultSharp.Core;
using VaultSharp.V1.AuthMethods.Token;
using Xunit;

namespace Rag.Ingestion.Cleaning.Tests;

/// <summary>Needs a real OpenBao Agent listener (BAO_AGENT_URL; see deploy/openbao).</summary>
public sealed class OpenBaoFactAttribute : FactAttribute
{
    public OpenBaoFactAttribute() { if (Environment.GetEnvironmentVariable("BAO_AGENT_URL") is null) Skip = "BAO_AGENT_URL not set"; }
}

/// <summary>Needs a real OPA serving deploy/opa/policy (OPA_URL).</summary>
public sealed class OpaFactAttribute : FactAttribute
{
    public OpaFactAttribute() { if (Environment.GetEnvironmentVariable("OPA_URL") is null) Skip = "OPA_URL not set"; }
}

internal sealed class Canned(HttpStatusCode status, string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
}

public class AdapterTests
{
    private static OpaPrivacyPolicyProvider Opa(HttpClient http) => new(http, Options.Create(new OpaOptions()));

    private static OpaPrivacyPolicyProvider Opa(string body) =>
        Opa(new HttpClient(new Canned(HttpStatusCode.OK, body)) { BaseAddress = new Uri("http://127.0.0.1:1/") });

    private const string Valid =
        """{"jurisdiction":"AE","isPhiRegulated":false,"failClosedOnDetectorError":true,"defaultMode":"Redact","minimumConfidence":0.4""";

    private static OpenBaoTransitPseudonymVault Vault(string address, HttpMessageHandler? handler = null, int keyVersion = 1, int batch = 500)
    {
        var settings = new VaultClientSettings(address, new TokenAuthMethodInfo("provided-by-openbao-agent"));
        if (handler is not null) settings.MyHttpClientProviderFunc = _ => new HttpClient(handler);
        return new OpenBaoTransitPseudonymVault(new VaultClient(settings),
            Options.Create(new OpenBaoOptions { KeyVersion = keyVersion, BatchSize = batch }));
    }

    private static PseudonymRequest Mail(string value) => new(PrivacyCategory.Email, value);

    [Fact]
    public async Task Long_text_is_cut_into_overlapping_windows_that_cover_every_character()
    {
        var bodies = new List<string>();
        var http = new HttpClient(new RecordingHandler(bodies)) { BaseAddress = new Uri("http://presidio/") };
        var detector = new PresidioAnalyzerDetector(http,
            Options.Create(new PresidioOptions { WindowChars = 500, WindowOverlapChars = 40, MaxConcurrency = 1 }),
            NullLogger<PresidioAnalyzerDetector>.Instance);
        var text = string.Join(' ', Enumerable.Range(0, 400).Select(i => $"word{i:D4}"));

        await detector.DetectAsync(text, await new FakePolicy(PrivacyActionMode.Redact).GetPolicyAsync("t", default), default);

        var sent = bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("text").GetString()!).ToList();
        Assert.True(sent.Count >= 7);
        Assert.True(sent.All(w => w.Length <= 580 && text.Contains(w)));
        Assert.True(Enumerable.Range(0, 400).All(i => sent.Any(w => w.Contains($"word{i:D4}"))));
    }

    [Fact]
    public async Task Mixed_script_text_is_analyzed_in_both_languages()
    {
        var seen = new List<string>();
        var http = new HttpClient(new RecordingHandler(seen)) { BaseAddress = new Uri("http://presidio/") };
        var detector = new PresidioAnalyzerDetector(http, Options.Create(new PresidioOptions()), NullLogger<PresidioAnalyzerDetector>.Instance);

        await detector.DetectAsync("اسم المؤمن عليه John Smith",
            await new FakePolicy(PrivacyActionMode.Redact).GetPolicyAsync("t", default), default);

        Assert.Equal(2, seen.Count);
        Assert.Contains("\"language\":\"en\"", seen[1]);
    }

    [Fact]
    public async Task Policy_decision_maps_to_the_domain_type()
    {
        var p = await Opa($$$"""{"decision_id":"x","result":{{{Valid}}},"categoryOverrides":{"PaymentCard":"QuarantineOnDetection"},"requiredCategories":["Address"]}}""")
            .GetPolicyAsync("t", default);

        Assert.Equal(PrivacyActionMode.QuarantineOnDetection, p.CategoryOverrides[PrivacyCategory.PaymentCard]);
        Assert.Contains(PrivacyCategory.Address, p.RequiredCategories!);
    }

    [Theory]
    [InlineData(",\"categoryOverides\":{}}")]
    [InlineData(",\"categoryOverrides\":{\"PaymentCards\":\"Redact\"}}")]
    [InlineData(",\"requiredCategories\":[\"PersonNames\"]}")]
    [InlineData(",\"requiredCategories\":[3]}")]
    public async Task Policy_typos_are_rejected(string tail) =>
        await Assert.ThrowsAsync<JsonException>(() => Opa($"{{\"result\":{Valid}{tail}}}").GetPolicyAsync("t", default));

    [Fact]
    public async Task Policy_with_missing_fields_or_no_decision_is_rejected()
    {
        await Assert.ThrowsAsync<JsonException>(() => Opa("""{"result":{"jurisdiction":"AE"}}""").GetPolicyAsync("t", default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Opa("{}").GetPolicyAsync("t", default));
    }

    [Fact]
    public async Task Policy_threshold_that_would_drop_phone_matches_is_refused() =>
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Opa($"{{\"result\":{Valid.Replace("0.4", "0.5")}}}}}").GetPolicyAsync("t", default));

    [Theory]
    [InlineData("http://presidio-analyzer:3000/", false, false)]
    [InlineData("http://presidio-analyzer:3000/", true, true)]
    [InlineData("http://127.0.0.1:3000/", false, true)]
    [InlineData("https://presidio-analyzer:3000/", false, true)]
    public void Plaintext_off_host_is_refused_unless_declared(string uri, bool allow, bool ok) =>
        Assert.Equal(ok, TransportSecurity.IsAcceptable(new Uri(uri), allow));

    [Theory]
    [InlineData(403)]
    [InlineData(503)]
    public async Task Vault_refusals_and_outages_are_recoverable(int status)
    {
        var vault = Vault("http://127.0.0.1:1", new Canned((HttpStatusCode)status, """{"errors":["no"]}"""));
        await Assert.ThrowsAsync<TransientDependencyException>(() => vault.GetOrCreateTokensAsync("t", [Mail("a@b.c")], default));
    }

    [Fact]
    public void Nothing_that_carries_text_prints_it()
    {
        var package = new ExtractedFilePackage("f", "v", "t", "John.pdf", "pdf", "secret 4111", "{John}", null, 1);
        var printed = string.Join(' ',
            new Rag.Ingestion.Worker.CleanDocument(package),
            new Rag.Ingestion.Worker.DocumentCleaned(new IndexingRequest("k", "t", "f", "v", "secret 4111", "en",
                ChunkProfile.Faq, RagHandoff.DefaultBudgets[ChunkProfile.Faq])),
            new PseudonymRequest(PrivacyCategory.PaymentCard, "secret 4111"));

        Assert.DoesNotContain("4111", printed);
        Assert.DoesNotContain("John", printed);
    }

    [Fact]
    public void Formatting_variants_share_one_canonical_value() => Assert.Equal(
        OpenBaoTransitPseudonymVault.Canonicalize(PrivacyCategory.Phone, "+971 50-123 4567"),
        OpenBaoTransitPseudonymVault.Canonicalize(PrivacyCategory.Phone, "00971501234567"));

    [Theory]
    [InlineData("0501234567")]
    [InlineData("+971501234567")]
    [InlineData("+971 (0)50 123 4567")]
    [InlineData("00971-50-123-4567")]
    [InlineData("(971) 50.123.4567")]
    public void Every_way_of_writing_a_number_gives_one_canonical_value(string raw) =>
        Assert.Equal("+971501234567", OpenBaoTransitPseudonymVault.Canonicalize(PrivacyCategory.Phone, raw));

    [OpenBaoFact]
    public async Task OpenBao_tokens_are_deterministic_tenant_scoped_and_batched()
    {
        var url = Environment.GetEnvironmentVariable("BAO_AGENT_URL")!;
        var vault = Vault(url, batch: 2);

        var t1 = await vault.GetOrCreateTokensAsync("t1", [Mail("A@b.com"), Mail("a@b.com"), Mail("c@d.com")], default);
        var t2 = await vault.GetOrCreateTokensAsync("t2", [Mail("a@b.com")], default);

        Assert.Equal(t1[0], t1[1]);
        Assert.NotEqual(t1[0], t1[2]);
        Assert.NotEqual(t1[0], t2[0]);
        Assert.Contains("[PII:Email:v1:", t1[0]);
        await Assert.ThrowsAsync<VaultApiException>(() => vault.GetOrCreateTokensAsync("no-such-tenant", [Mail("a@b.com")], default));
        await Assert.ThrowsAsync<ArgumentException>(() => vault.GetOrCreateTokensAsync("../sys", [Mail("a@b.com")], default));
    }

    [OpaFact]
    public async Task Real_opa_serves_known_tenants_and_nothing_for_unknown_ones()
    {
        var opa = Opa(new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("OPA_URL")!) });

        var p = await opa.GetPolicyAsync("t1", default);

        Assert.Equal(PrivacyActionMode.Pseudonymize, p.CategoryOverrides[PrivacyCategory.Phone]);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => opa.GetPolicyAsync("nobody", default));
    }
}

internal sealed class RecordingHandler(List<string> bodies) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method == HttpMethod.Get)
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(Analyzer.AllEntities, System.Text.Encoding.UTF8, "application/json")
            };
        var body = await request.Content!.ReadAsStringAsync(ct);
        lock (bodies) bodies.Add(body);
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json")
        };
    }
}
