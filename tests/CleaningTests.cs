using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rag.Ingestion.Cleaning;
using Xunit;

namespace Rag.Ingestion.Cleaning.Tests;

internal sealed class FakeDetector(Func<string, IReadOnlyList<PrivacyFinding>>? find = null, bool fail = false) : IPrivacyDetector
{
    public string DetectorName => "fake";
    public IReadOnlyCollection<PrivacyCategory> CoveredCategories => Enum.GetValues<PrivacyCategory>();
    public Task<IReadOnlyList<PrivacyFinding>> DetectAsync(string text, PrivacyPolicy policy, CancellationToken ct) =>
        fail ? throw new HttpRequestException("presidio down") : Task.FromResult(find?.Invoke(text) ?? []);
}

internal sealed class FakePolicy(PrivacyActionMode mode, bool failClosed = false) : IPrivacyPolicyProvider
{
    public Task<PrivacyPolicy> GetPolicyAsync(string tenantId, CancellationToken ct) =>
        Task.FromResult(new PrivacyPolicy(tenantId, "AE", false, failClosed, mode, new Dictionary<PrivacyCategory, PrivacyActionMode>(), 0.5));
}

internal sealed class CountingVault : IPseudonymVault
{
    public int Calls;
    public Task<IReadOnlyList<string>> GetOrCreateTokensAsync(string tenantId, IReadOnlyList<PseudonymRequest> values, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult<IReadOnlyList<string>>(values.Select(v => $"<{v.Category}:{v.RawValue.Length}>").ToList());
    }
}

internal sealed class TestMeterFactory : IMeterFactory
{
    public Meter Create(MeterOptions options) => new(options);
    public void Dispose() { }
}

internal static class Analyzer
{
    public static string AllEntities =>
        System.Text.Json.JsonSerializer.Serialize(new PresidioOptions().EntityMap.Keys);
}

internal sealed class StubHandler(string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Method == HttpMethod.Get ? Analyzer.AllEntities : json, Encoding.UTF8, "application/json")
        });
}

public class CleaningTests
{
    private static CompositeEnterprisePrivacyService Privacy(
        IEnumerable<IPrivacyDetector> detectors, PrivacyActionMode mode, CountingVault vault, bool failClosed = false) =>
        new(new FakePolicy(mode, failClosed), detectors, vault, Options.Create(new PrivacyOptions()),
            NullLogger<CompositeEnterprisePrivacyService>.Instance);

    private static PrivacyFinding Email(int start, int len, double score = 0.9) =>
        new(PrivacyCategory.Email, start, len, score, "fake", "T");

    [Fact]
    public void Sanitizer_keeps_zwnj_and_strips_invisible_and_bidi_controls()
    {
        var input = "می\u200Cخواهم a\u200Bb\u00ADc\u202Ed";
        Assert.Equal("می\u200Cخواهم abcd", TextSanitizer.Sanitize(input, NormalizationForm.FormKC));
    }

    [Fact]
    public void Sanitizer_folds_pdf_ligatures_and_arabic_presentation_forms()
    {
        Assert.Equal("financial", TextSanitizer.Sanitize("\uFB01nancial", NormalizationForm.FormKC));
        Assert.Equal("\u0627\u0644\u0644\u0647", TextSanitizer.Sanitize("\uFDF2", NormalizationForm.FormKC));
    }

    [Fact]
    public void Sanitizer_normalizes_line_endings_and_replaces_lone_surrogates()
    {
        Assert.Equal("a\nb\nc\uFFFDd", TextSanitizer.Sanitize("a\r\nb\rc\uD800d", NormalizationForm.FormKC));
    }

    [Fact]
    public void Script_counts_route_arabic_and_english_and_ignore_digits()
    {
        Assert.Equal((6, 0), (Scripts.ArabicLetters("الهوية ٧٨٤ 12"), Scripts.LatinLetters("الهوية ٧٨٤ 12")));
        Assert.Equal((0, 6), (Scripts.ArabicLetters("Policy 42"), Scripts.LatinLetters("Policy 42")));
        Assert.Equal(1, Scripts.ArabicLetters("\u0645\u060C\u061F"));
    }

    [Fact]
    public void Utf16Offsets_converts_code_points_to_utf16_units()
    {
        var text = "\U0001F600 John";            // emoji = 1 code point, 2 UTF-16 units
        var map = Utf16Offsets.Build(text);
        Assert.Equal(3, Utf16Offsets.ToUtf16(map, 2));
        Assert.Equal(7, Utf16Offsets.ToUtf16(map, 6));
        Assert.Null(Utf16Offsets.Build("plain ascii"));
    }

    [Fact]
    public void Overlap_merge_covers_the_union_and_keeps_the_strictest_action()
    {
        var national = new PrivacyFinding(PrivacyCategory.NationalOrTaxId, 0, 10, 0.5, "fake", "T");
        var merged = CompositeEnterprisePrivacyService.MergeOverlaps(
            [national, Email(5, 10, 0.9), Email(30, 4)],
            f => f.Category == PrivacyCategory.NationalOrTaxId ? PrivacyActionMode.QuarantineOnDetection : PrivacyActionMode.AuditOnly);

        Assert.Equal(2, merged.Count);
        Assert.Equal((0, 15), (merged[0].Finding.StartIndex, merged[0].Finding.Length));
        Assert.Equal(PrivacyActionMode.QuarantineOnDetection, merged[0].Mode);
    }

    [Fact]
    public void Detection_view_folds_digits_drops_joiners_and_maps_spans_back()
    {
        var source = "id \u0667\u0668\u0664\u200C-\u0661\u0669 end";
        var view = DetectionView.Create(source);

        Assert.Equal("id 784-19 end", view.Text);
        var (start, length) = view.ToSource(3, 6);
        Assert.Equal("\u0667\u0668\u0664\u200C-\u0661\u0669", source.Substring(start, length));
    }

    [Fact]
    public async Task Detector_maps_offsets_and_ignores_unmapped_entities()
    {
        const string json = """
            [{"entity_type":"PERSON","start":2,"end":6,"score":0.85},
             {"entity_type":"LOCATION","start":7,"end":9,"score":0.9}]
            """;
        var http = new HttpClient(new StubHandler(json)) { BaseAddress = new Uri("http://presidio/") };
        var detector = new PresidioAnalyzerDetector(http, Options.Create(new PresidioOptions()), NullLogger<PresidioAnalyzerDetector>.Instance);
        var text = "\U0001F600 John ab";
        var policy = await new FakePolicy(PrivacyActionMode.Redact).GetPolicyAsync("t", default);

        var findings = await detector.DetectAsync(text, policy, default);

        var f = Assert.Single(findings);
        Assert.Equal(PrivacyCategory.PersonName, f.Category);
        Assert.Equal("John", text.Substring(f.StartIndex, f.Length));
    }

    [Fact]
    public async Task Quarantine_policy_short_circuits_before_any_vault_call()
    {
        var vault = new CountingVault();
        var svc = Privacy([new FakeDetector(_ => [Email(0, 5)])], PrivacyActionMode.QuarantineOnDetection, vault);

        var r = await svc.ProtectTextAsync("t", "d", "v1", "a@b.c hello", false);

        Assert.True(r.ShouldQuarantine);
        Assert.Equal(string.Empty, r.ProtectedText);
        Assert.Equal(0, vault.Calls);
    }

    [Fact]
    public async Task Egress_upgrades_audit_only_to_redact_for_every_category()
    {
        var detector = new FakeDetector(_ => [Email(0, 7)]);
        var audit = await Privacy([detector], PrivacyActionMode.AuditOnly, new CountingVault()).ProtectTextAsync("t", "d", "v", "a@b.com x", false);
        var egress = await Privacy([detector], PrivacyActionMode.AuditOnly, new CountingVault()).ProtectTextAsync("t", "d", "v", "a@b.com x", true);

        Assert.Equal("a@b.com x", audit.ProtectedText);
        Assert.Equal("[REDACTED:Email] x", egress.ProtectedText);
    }

    [Fact]
    public async Task Detector_failure_fails_closed_even_when_policy_allows_open()
    {
        var r = await Privacy([new FakeDetector(fail: true)], PrivacyActionMode.Redact, new CountingVault(), failClosed: false)
            .ProtectTextAsync("t", "d", "v", "text", false);

        Assert.True(r.ShouldQuarantine);
        Assert.Equal("detector_failure_fail_closed", r.FailureReason);
    }

    [Fact]
    public async Task Missing_detectors_quarantine_instead_of_passing_text_through()
    {
        var r = await Privacy([], PrivacyActionMode.Redact, new CountingVault()).ProtectTextAsync("t", "d", "v", "text", false);
        Assert.True(r.ShouldQuarantine);
        Assert.Equal("no_privacy_detectors_registered", r.FailureReason);
    }

    [Fact]
    public async Task Pseudonymization_calls_vault_once_per_distinct_value()
    {
        var vault = new CountingVault();
        var text = "a@b.com and a@b.com";
        var detector = new FakeDetector(_ => [Email(0, 7), Email(12, 7)]);

        var r = await Privacy([detector], PrivacyActionMode.Pseudonymize, vault).ProtectTextAsync("t", "d", "v", text, false);

        Assert.Equal(1, vault.Calls);
        Assert.Equal("<Email:7> and <Email:7>", r.ProtectedText);
    }

    [Fact]
    public void Quality_gate_flags_garbled_text_and_low_ocr()
    {
        var o = new CleanupOptions();
        Assert.True(TextQualityGate.Evaluate("abc \uE001\uE002\uE003 def", null, o).ShouldQuarantine);
        Assert.True(TextQualityGate.Evaluate("clean text", 0.70, o).ShouldQuarantine);
        var warn = TextQualityGate.Evaluate("clean text", 0.80, o);
        Assert.False(warn.ShouldQuarantine);
        Assert.Equal("low_ocr_confidence:0.80", warn.Notes[0]);
    }

    [Fact]
    public async Task Manager_end_to_end_profiles_language_and_counts_findings()
    {
        var vault = new CountingVault();
        var privacy = Privacy([new FakeDetector(t => [Email(t.IndexOf("a@b.com", StringComparison.Ordinal), 7)])], PrivacyActionMode.Redact, vault);
        var manager = new CleanupManager(privacy, Options.Create(new CleanupOptions()), new TestMeterFactory(), NullLogger<CleanupManager>.Instance);
        var pkg = new ExtractedFilePackage("f1", "v1", "tenant", "p.pdf", "pdf",
            "هذه وثيقة تأمين صحي. اتصل بنا على a@b.com للمزيد من المعلومات.", null, 0.95, 1);

        var o = await manager.CleanFileAsync(pkg);

        Assert.Equal(OutcomeHandling.ReadyForIndexing, o.Handling);
        Assert.Equal("ar", o.Profile.PrimaryLanguage);
        Assert.Equal(1, o.PrivacyFindingCount);
        Assert.True(o.TidiedText!.Contains("[REDACTED:Email]"));
        Assert.Equal(64, o.ContentSha256!.Length);
    }

    [Fact]
    public async Task Manager_blocks_oversized_documents_before_doing_any_work()
    {
        var manager = new CleanupManager(Privacy([new FakeDetector()], PrivacyActionMode.Redact, new CountingVault()),
            Options.Create(new CleanupOptions { MaxDocumentChars = 1_000 }), new TestMeterFactory(), NullLogger<CleanupManager>.Instance);

        var o = await manager.CleanFileAsync(new ExtractedFilePackage("f", "v", "t", "x.pdf", "pdf", new string('a', 1_001), null, null, 1));

        Assert.Equal(OutcomeHandling.BlockedByPolicy, o.Handling);
        Assert.Null(o.ContentSha256);
    }
}
