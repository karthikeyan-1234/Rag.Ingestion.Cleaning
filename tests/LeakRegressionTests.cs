using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rag.Ingestion.Cleaning;
using Xunit;
namespace Rag.Ingestion.Cleaning.Tests;

file sealed class Pol(PrivacyPolicy p) : IPrivacyPolicyProvider { public Task<PrivacyPolicy> GetPolicyAsync(string t, CancellationToken c) => Task.FromResult(p); }
file sealed class Narrow : IPrivacyDetector { public string DetectorName => "n"; public IReadOnlyCollection<PrivacyCategory> CoveredCategories => [.. PresidioOptions.ShippedCoverage]; public Task<IReadOnlyList<PrivacyFinding>> DetectAsync(string a, PrivacyPolicy p, CancellationToken c) => Task.FromResult<IReadOnlyList<PrivacyFinding>>([]); }
file sealed class Timeout : IPrivacyDetector { public string DetectorName => "t"; public IReadOnlyCollection<PrivacyCategory> CoveredCategories => Enum.GetValues<PrivacyCategory>(); public Task<IReadOnlyList<PrivacyFinding>> DetectAsync(string a, PrivacyPolicy p, CancellationToken c) => throw new TaskCanceledException("http timeout"); }

public class LeakRegressionTests
{
    static CompositeEnterprisePrivacyService S(PrivacyPolicy p, params IPrivacyDetector[] d) => new(new Pol(p), d, new CountingVault(),
        Options.Create(new PrivacyOptions()), NullLogger<CompositeEnterprisePrivacyService>.Instance);
    static PrivacyPolicy P(PrivacyActionMode m, bool phi = false, Dictionary<PrivacyCategory, PrivacyActionMode>? o = null) => new("t", "AE", phi, true, m, o ?? [], 0.5);
    static FakeDetector D(params PrivacyFinding[] f) => new(_ => f);
    static PrivacyFinding F(PrivacyCategory c, int s, int l, double conf) => new(c, s, l, conf, "x", "x");

    [Fact] public async Task Overlap_never_leaves_detected_text_in_clear()
    { var r = await S(P(PrivacyActionMode.Redact), D(F(PrivacyCategory.PersonName, 0, 20, .6), F(PrivacyCategory.Email, 12, 8, .9))).ProtectTextAsync("t","d","v","John Secretnm x@y.io", false);
      Assert.DoesNotContain("John", r.ProtectedText); }
    [Fact] public async Task Overlap_never_discards_a_quarantine_finding()
    { var p = P(PrivacyActionMode.Redact, o: new() { [PrivacyCategory.NationalOrTaxId] = PrivacyActionMode.QuarantineOnDetection });
      var r = await S(p, D(F(PrivacyCategory.NationalOrTaxId, 0, 10, .6), F(PrivacyCategory.Phone, 0, 10, .9))).ProtectTextAsync("t","d","v","7841990123", false);
      Assert.True(r.ShouldQuarantine, "quarantine finding was discarded"); }
    [Fact] public async Task Audit_only_values_do_not_reach_the_index_by_default()
    { var priv = S(P(PrivacyActionMode.AuditOnly), D(F(PrivacyCategory.Email, 0, 7, .9)));
      var m = new CleanupManager(priv, Options.Create(new CleanupOptions()), new TestMeterFactory(), NullLogger<CleanupManager>.Instance);
      var o = await m.CleanFileAsync(new("f","v","t","a.pdf","pdf","a@b.com hello",null,0.99,1)); Assert.DoesNotContain("a@b.com", o.TidiedText); }
    [Fact] public async Task Detector_timeout_quarantines_instead_of_throwing()
    { var r = await S(P(PrivacyActionMode.Redact), new Timeout()).ProtectTextAsync("t","d","v","abc", false); Assert.True(r.ShouldQuarantine); }
    [Fact] public async Task Phi_tenant_without_a_phi_detector_is_not_indexed()
    { var r = await S(P(PrivacyActionMode.Redact, phi: true), new Narrow()).ProtectTextAsync("t","d","v","Patient has diabetes, on metformin.", false); Assert.True(r.ShouldQuarantine, "no PHI detector, yet passed"); }
    [Fact] public void Invisible_tag_characters_are_removed()
    { Assert.Equal("ab", TextSanitizer.Sanitize("a\U000E0069\U000E0067b", System.Text.NormalizationForm.FormKC)); }
    [Fact] public void Noncharacters_do_not_crash_the_sanitizer()
    { Assert.NotNull(TextSanitizer.Sanitize("a\uFFFEb \uFFFF", System.Text.NormalizationForm.FormKC)); }
}
