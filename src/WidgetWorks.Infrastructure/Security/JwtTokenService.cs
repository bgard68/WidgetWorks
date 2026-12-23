using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Infrastructure.Security;

public sealed class JwtTokenService(IOptions<JwtOptions> options, JwtKeyRing keyRing, TimeProvider clock) : ITokenService
{
    /// <summary>
    /// On every token that is not an access token. The API refuses a bearer token that carries it, so a
    /// sign-in still waiting for its second factor opens nothing.
    /// </summary>
    public const string PurposeClaim = "purpose";


    private const string TwoFactorPurpose = "2fa";
    private const string StampClaim = "stamp";

    private readonly JwtOptions _options = options.Value;

    public AccessToken CreateAccessToken(User user)
    {
        var now = clock.GetUtcNow();
        var expires = now.AddMinutes(_options.AccessTokenMinutes);

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = keyRing.SigningCredentials,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = user.Id.ToString(),
                [ClaimTypes.Role] = user.Role,
                [StampClaim] = user.SecurityStamp.ToString(),
            },
        };

        var token = new JsonWebTokenHandler().CreateToken(descriptor);
        return new AccessToken(token, expires);
    }

    public IssuedRefreshToken CreateRefreshToken(Guid familyId)
    {
        var now = clock.GetUtcNow();
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return new IssuedRefreshToken(raw, HashRefreshToken(raw), familyId, now.AddDays(_options.RefreshTokenDays));
    }

    public string HashRefreshToken(string rawToken)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken));
        return Convert.ToHexString(bytes);
    }

    public string CreateChallengeToken(User user)
    {
        var now = clock.GetUtcNow();
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _options.Issuer,
            Audience = _options.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.AddMinutes(5).UtcDateTime,
            SigningCredentials = keyRing.SigningCredentials,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = user.Id.ToString(),
                [PurposeClaim] = TwoFactorPurpose,
                [StampClaim] = user.SecurityStamp.ToString(),
            },
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public async Task<Guid?> ValidateChallengeTokenAsync(string challengeToken)
        => await ReadChallengeAsync(challengeToken) is { } claims ? GuidClaim(claims, JwtRegisteredClaimNames.Sub) : null;

    public async Task<bool> IsChallengeCurrentAsync(string challengeToken, User user)
        => await ReadChallengeAsync(challengeToken) is { } claims
            && GuidClaim(claims, JwtRegisteredClaimNames.Sub) == user.Id
            && GuidClaim(claims, StampClaim) == user.SecurityStamp;

    private static Guid? GuidClaim(IDictionary<string, object> claims, string name)
        => claims.TryGetValue(name, out var value) && Guid.TryParse(value?.ToString(), out var id) ? id : null;

    /// <summary>The claims of a challenge that is signed by us, unexpired and really a challenge; else null.</summary>
    private async Task<IDictionary<string, object>?> ReadChallengeAsync(string challengeToken)
    {
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = _options.Issuer,
            ValidAudience = _options.Audience,
            IssuerSigningKeyResolver = (_, _, kid, _) => keyRing.ResolveKeys(kid),
        };

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(challengeToken, parameters);
        if (!result.IsValid)
        {
            return null;
        }

        if (!result.Claims.TryGetValue(PurposeClaim, out var purpose) || purpose?.ToString() != TwoFactorPurpose)
        {
            return null;
        }

        return result.Claims;
    }
}
