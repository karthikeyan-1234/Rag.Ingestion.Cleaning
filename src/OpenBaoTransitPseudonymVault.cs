using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using PhoneNumbers;
using VaultSharp;
using VaultSharp.Core;
using VaultSharp.V1.SecretsEngines.Transit;

namespace Rag.Ingestion.Cleaning;

public sealed class OpenBaoOptions
{
    /// <summary>The OpenBao Agent listener next to the service; the agent logs in and attaches the token.</summary>
    [Required]
    public Uri Address { get; init; } = new("http://127.0.0.1:8100/");

    public bool AllowPlaintext { get; init; }

    public string Mount { get; init; } = "transit";

    /// <summary>One transit key per tenant: {prefix}{tenantId}. Operations creates them; this service only uses them.</summary>
    public string KeyPrefix { get; init; } = "rag-pii-";

    /// <summary>
    /// Pinned so that rotating a key does not silently change every token and break joins across the index.
    /// Raise it only together with a re-index.
    /// </summary>
    [Range(1, int.MaxValue)]
    public int KeyVersion { get; init; } = 1;

    /// <summary>Region assumed for national-format numbers, so 050... and +971 50... share a token.</summary>
    public string DefaultPhoneRegion { get; init; } = "AE";

    [Range(1, 2_000)]
    public int BatchSize { get; init; } = 500;
}

/// <summary>
/// Deterministic, one-way tokens from OpenBao Transit HMAC-SHA256, through the VaultSharp client. No raw value is
/// stored and the key never leaves OpenBao. There is deliberately no de-tokenization.
/// </summary>
public sealed partial class OpenBaoTransitPseudonymVault(IVaultClient client, IOptions<OpenBaoOptions> options) : IPseudonymVault
{
    private readonly OpenBaoOptions _o = options.Value;

    public async Task<IReadOnlyList<string>> GetOrCreateTokensAsync(
        string tenantId, IReadOnlyList<PseudonymRequest> values, CancellationToken cancellationToken)
    {
        // The tenant id becomes part of a URL path and a key name.
        if (!SafeTenant().IsMatch(tenantId))
            throw new ArgumentException("Tenant id is not usable as a transit key name.", nameof(tenantId));

        var tokens = new List<string>(values.Count);
        foreach (var chunk in values.Chunk(_o.BatchSize))
        {
            var request = new HmacRequestOptions
            {
                KeyVersion = _o.KeyVersion,
                BatchInput = [.. chunk.Select(v => new HmacSingleInput
                {
                    KeyVersion = _o.KeyVersion,
                    Base64EncodedInput = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                        $"{v.Category}\n{Canonicalize(v.Category, v.RawValue, _o.DefaultPhoneRegion)}"))
                })]
            };

            List<HmacBatchResponse>? results;
            try
            {
                // VaultSharp takes no CancellationToken; the HttpClient resilience timeouts bound the request itself.
                var secret = await client.V1.Secrets.Transit
                    .GenerateHmacAsync($"{_o.KeyPrefix}{tenantId}", request, _o.Mount)
                    .WaitAsync(cancellationToken);
                results = secret.Data?.BatchResults;
            }
            catch (VaultApiException ex) when (ex.StatusCode is 401 or 403 or 408 or 429 or >= 500)
            {
                throw new TransientDependencyException($"OpenBao is unavailable or refused the token ({ex.StatusCode}).", ex);
            }

            if (results is null || results.Count != chunk.Length)
                throw new InvalidDataException("Unexpected HMAC batch response from OpenBao.");

            foreach (var (value, result) in chunk.Zip(results))
            {
                if (result.Hmac?.Split(':') is not ["vault", var version, var mac])
                    throw new InvalidDataException("OpenBao could not compute an HMAC for a batch item.");

                // 128 bits is ample against collisions and keeps tokens short inside chunks.
                tokens.Add($"[PII:{value.Category}:{version}:{Convert.ToHexString(Convert.FromBase64String(mac).AsSpan(0, 16))}]");
            }
        }

        return tokens;
    }

    /// <summary>Formatting variants of one identifier must yield one token.</summary>
    internal static string Canonicalize(PrivacyCategory category, string raw, string region = "AE")
    {
        var v = DetectionView.Create(raw).Text.Trim();
        return category switch
        {
            PrivacyCategory.Email => v.ToLowerInvariant(),
            PrivacyCategory.Phone => E164(v, region),
            PrivacyCategory.PaymentCard or PrivacyCategory.Iban or PrivacyCategory.NationalOrTaxId =>
                Separators().Replace(v, "").ToUpperInvariant(),
            PrivacyCategory.CustomSecret => v,
            _ => Whitespace().Replace(v, " ").ToUpperInvariant()
        };

        static string E164(string number, string region)
        {
            var phones = PhoneNumberUtil.GetInstance();
            try
            {
                var parsed = phones.Parse(number, region);
                if (phones.IsValidNumber(parsed)) return phones.Format(parsed, PhoneNumberFormat.E164);
                // A country code written without "+" (971 50...) reads as a national number; try it as international.
                var international = phones.Parse("+" + Separators().Replace(number, "").TrimStart('+', '0'), region);
                if (phones.IsValidNumber(international)) return phones.Format(international, PhoneNumberFormat.E164);
            }
            catch (NumberParseException)
            {
                // fall through to the digits as written
            }

            return Separators().Replace(number, "");
        }
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_\-]{1,64}\z")]
    private static partial Regex SafeTenant();

    [GeneratedRegex(@"[\s\-().]")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
