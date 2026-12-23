using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using WidgetWorks.Application.Abstractions;

namespace WidgetWorks.Infrastructure.Security;

public sealed class GoogleOptions
{
    public string ClientId { get; set; } = string.Empty;

    public string JwksUri { get; set; } = "https://www.googleapis.com/oauth2/v3/certs";
}

/// <summary>
/// Validates a Google ID token against Google's published JWKS: signature, issuer
/// (accounts.google.com), audience (our client id), and lifetime. Signing keys are cached for ~1 hour.
/// Uses the already-referenced Microsoft.IdentityModel stack -- no extra dependency.
/// </summary>
public sealed class GoogleTokenValidator(
    HttpClient http,
    GoogleOptions options,
    TimeProvider clock,
    ILogger<GoogleTokenValidator> logger) : IGoogleTokenValidator
{
    private static readonly string[] ValidIssuers = ["https://accounts.google.com", "accounts.google.com"];

    private CachedKeys? _cached;

    public async Task<GoogleIdentity?> ValidateAsync(string idToken, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(idToken))
        {
            return null;
        }

        var keys = await GetKeysAsync(ct);
        if (keys is null)
        {
            return null;
        }

        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = ValidIssuers,
            ValidateAudience = true,
            ValidAudience = options.ClientId,
            ValidateLifetime = true,
            IssuerSigningKeys = keys.GetSigningKeys(),
        };

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, parameters);
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt)
        {
            return null;
        }

        if (!jwt.TryGetPayloadValue<string>("sub", out var sub) || string.IsNullOrEmpty(sub))
        {
            return null;
        }

        jwt.TryGetPayloadValue<string>("email", out var emailValue);
        if (string.IsNullOrEmpty(emailValue))
        {
            return null;
        }

        jwt.TryGetPayloadValue<bool>("email_verified", out var verified);
        jwt.TryGetPayloadValue<string>("name", out var name);

        return new GoogleIdentity(sub, emailValue, verified, name);
    }

    private async Task<JsonWebKeySet?> GetKeysAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_cached is { } cached && now - cached.FetchedAt < TimeSpan.FromHours(1))
        {
            return cached.Keys;
        }

        string problem;
        try
        {
            var keys = new JsonWebKeySet(await http.GetStringAsync(options.JwksUri, ct));
            if (keys.GetSigningKeys().Count > 0)
            {
                _cached = new CachedKeys(keys, now);
                return keys;
            }

            // Well-formed, but kept for an hour it would refuse everybody for an hour.
            problem = "no usable key in the answer";
        }
        catch (Exception ex) when (IsFailedFetch(ex, ct))
        {
            // Not rethrown: Google's keys change slowly, so the last good ones almost always still work,
            // and without any the sign-in is refused rather than answered with a 500.
            problem = ex is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : ex.GetType().Name;
        }

        // The kind of failure only. The exception's own text can quote the document that was received.
        var last = _cached;
        logger.LogWarning(
            "Could not refresh Google's signing keys ({Problem}). {Fallback}",
            problem,
            last is null ? "There are none to fall back on, so Google sign-in is refused." : "Using the last good ones.");
        return last?.Keys;
    }

    /// <summary>
    /// What fetching or reading the key document can throw: no answer or a bad status, a timeout, a
    /// character set that does not exist, and a document that is not a key set. The caller giving up is
    /// none of these, and goes through.
    /// </summary>
    private static bool IsFailedFetch(Exception ex, CancellationToken ct) => ex switch
    {
        HttpRequestException or InvalidOperationException or ArgumentException => true,
        OperationCanceledException => !ct.IsCancellationRequested,
        _ => false,
    };

    /// <summary>One value, so nobody can read new keys with an old time or the other way round.</summary>
    private sealed record CachedKeys(JsonWebKeySet Keys, DateTimeOffset FetchedAt);
}
