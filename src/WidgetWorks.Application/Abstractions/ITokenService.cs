using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.Abstractions;

public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);

public sealed record IssuedRefreshToken(string Value, string Hash, Guid FamilyId, DateTimeOffset ExpiresAt);

public interface ITokenService
{
    AccessToken CreateAccessToken(User user);

    IssuedRefreshToken CreateRefreshToken(Guid familyId);

    string HashRefreshToken(string rawToken);

    /// <summary>Creates a short-lived, limited-scope token that only authorizes the 2FA step.</summary>
    string CreateChallengeToken(User user);

    /// <summary>Validates a 2FA challenge token; returns the user id if valid, else null.</summary>
    Task<Guid?> ValidateChallengeTokenAsync(string challengeToken);

    /// <summary>
    /// Whether a challenge is valid, is for this user, and was issued against the account as it is now.
    /// A password reset, "secure my account" or anything else that rotates the security stamp ends it,
    /// as it ends every session: the password behind the challenge may no longer be the right one.
    /// </summary>
    Task<bool> IsChallengeCurrentAsync(string challengeToken, User user);
}
