using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Rag.Ingestion.Cleaning;
using Xunit;

namespace Rag.Ingestion.Cleaning.Tests;

file sealed class Supports(string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.Method == HttpMethod.Get ? json : "[]", System.Text.Encoding.UTF8, "application/json")
        });
}

file sealed class Slow : IPrivacyDetector
{
    public string DetectorName => "slow";
    public IReadOnlyCollection<PrivacyCategory> CoveredCategories => [];
    public Task<IReadOnlyList<PrivacyFinding>> DetectAsync(string t, PrivacyPolicy p, CancellationToken c) =>
        throw new RegexMatchTimeoutException();
}

public class CoverageTests
{
    [Fact]
    public async Task Analyzer_without_a_recognizer_for_a_covered_category_is_refused()
    {
        var http = new HttpClient(new Supports("[\"PERSON\"]")) { BaseAddress = new Uri("http://presidio/") };
        var detector = new PresidioAnalyzerDetector(http, Options.Create(new PresidioOptions()), NullLogger<PresidioAnalyzerDetector>.Instance);
        var policy = await new FakePolicy(PrivacyActionMode.Redact).GetPolicyAsync("t", default);

        await Assert.ThrowsAsync<TransientDependencyException>(() => detector.DetectAsync("abc", policy, default));
    }

    [Fact]
    public async Task Regex_timeout_goes_to_review_instead_of_retrying_forever()
    {
        var svc = new CompositeEnterprisePrivacyService(new FakePolicy(PrivacyActionMode.Redact), [new Slow()], new CountingVault(),
            Options.Create(new PrivacyOptions()), NullLogger<CompositeEnterprisePrivacyService>.Instance);

        var r = await svc.ProtectTextAsync("t", "d", "v", "text", false);

        Assert.True(r.ShouldQuarantine);
        Assert.False(r.Retryable);
    }
}
