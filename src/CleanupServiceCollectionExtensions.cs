using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using VaultSharp;
using VaultSharp.V1.AuthMethods.Token;

namespace Rag.Ingestion.Cleaning;

public static class CleanupServiceCollectionExtensions
{
    /// <summary>
    /// Registers the clean stage. The caller must also register <see cref="IPrivacyPolicyProvider"/> and
    /// <see cref="IPseudonymVault"/> (e.g. an HMAC tokenizer backed by Vault/OpenBao Transit).
    /// Add the "Rag.Ingestion.CleanStage" meter and activity source to your OpenTelemetry setup.
    /// </summary>
    public static IServiceCollection AddCleanupStage(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMetrics();
        services.AddHostedService<RequiredServicesCheck>();

        services.AddOptions<CleanupOptions>().Bind(configuration.GetSection("Cleanup")).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<PresidioOptions>().Bind(configuration.GetSection("Cleanup:Presidio")).ValidateDataAnnotations()
            .Validate(o => TransportSecurity.IsAcceptable(o.AnalyzerBaseUri, o.AllowPlaintext), TransportSecurity.Message)
            .ValidateOnStart();
        services.AddOptions<PrivacyOptions>().Bind(configuration.GetSection("Cleanup:Privacy")).ValidateDataAnnotations().ValidateOnStart();

        services.TryAddSingleton<PresidioCoverage>();
        services.AddHttpClient(PresidioCoverageHealthCheck.ClientName, (sp, client) =>
        {
            client.BaseAddress = sp.GetRequiredService<IOptions<PresidioOptions>>().Value.AnalyzerBaseUri;
            client.Timeout = TimeSpan.FromSeconds(10);
        });
        services.AddHealthChecks().AddCheck<PresidioCoverageHealthCheck>("presidio-coverage", tags: ["ready"]);
        // Typed HttpClient => transient detector; the services that consume it are therefore transient too.
        services.AddHttpClient<IPrivacyDetector, PresidioAnalyzerDetector>((sp, client) =>
                client.BaseAddress = sp.GetRequiredService<IOptions<PresidioOptions>>().Value.AnalyzerBaseUri)
            .AddStandardResilienceHandler(o =>
            {
                o.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);       // NER on CPU can be slow for 8k-char segments
                o.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(100);
                o.Retry.MaxRetryAttempts = 2;                               // /analyze is idempotent
                o.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60); // must be >= 2x attempt timeout
            });

        services.AddTransient<IEnterprisePrivacyService, CompositeEnterprisePrivacyService>();
        services.AddTransient<ICleanupManager, CleanupManager>();
        return services;
    }

    /// <summary>Tenant policies from Open Policy Agent, configured by the "Cleanup:Opa" section.</summary>
    public static IServiceCollection AddOpaPrivacyPolicies(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OpaOptions>().Bind(configuration.GetSection("Cleanup:Opa")).ValidateDataAnnotations()
            .Validate(o => TransportSecurity.IsAcceptable(o.Address, o.AllowPlaintext), TransportSecurity.Message)
            .ValidateOnStart();
        services.AddHttpClient<IPrivacyPolicyProvider, OpaPrivacyPolicyProvider>((sp, client) =>
                client.BaseAddress = sp.GetRequiredService<IOptions<OpaOptions>>().Value.Address)
            .AddStandardResilienceHandler(o => o.Retry.MaxRetryAttempts = 2);
        return services;
    }

    /// <summary>
    /// Pseudonym tokens from OpenBao Transit ("Cleanup:OpenBao" section), reached through an OpenBao Agent configured
    /// with use_auto_auth_token = "force", so this process holds no OpenBao credential.
    /// </summary>
    public static IServiceCollection AddOpenBaoPseudonymVault(this IServiceCollection services, IConfiguration configuration)
    {
        const string client = "openbao";
        services.AddOptions<OpenBaoOptions>().Bind(configuration.GetSection("Cleanup:OpenBao")).ValidateDataAnnotations()
            .Validate(o => TransportSecurity.IsAcceptable(o.Address, o.AllowPlaintext), TransportSecurity.Message)
            .ValidateOnStart();
        services.AddHttpClient(client).AddStandardResilienceHandler(o => o.Retry.MaxRetryAttempts = 2);
        services.TryAddSingleton<IVaultClient>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            // VaultSharp insists on an auth method; the agent replaces whatever token is sent.
            return new VaultClient(new VaultClientSettings(
                sp.GetRequiredService<IOptions<OpenBaoOptions>>().Value.Address.ToString().TrimEnd('/'),
                new TokenAuthMethodInfo("provided-by-openbao-agent"))
            {
                MyHttpClientProviderFunc = _ => factory.CreateClient(client)
            });
        });
        services.AddSingleton<IPseudonymVault, OpenBaoTransitPseudonymVault>();
        services.AddHealthChecks().AddCheck<OpenBaoHealthCheck>("openbao", tags: ["ready"]);
        return services;
    }
}
