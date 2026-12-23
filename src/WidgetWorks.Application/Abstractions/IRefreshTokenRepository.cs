using WidgetWorks.Domain.Auth;

namespace WidgetWorks.Application.Abstractions;

public interface IRefreshTokenRepository
{
    /// <summary>
    /// Stores the token of a new session, provided the account still carries
    /// <paramref name="securityStamp"/>. Stores nothing when it does not: the person signed in against
    /// an account that has been secured since, so the session is one that revocation already ended.
    /// </summary>
    Task AddAsync(RefreshToken token, Guid securityStamp, CancellationToken ct);

    Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct);

    /// <summary>
    /// Spends <paramref name="tokenId"/> and stores its replacement, as one change. False, storing
    /// nothing, when the token was already spent or revoked, so of any number of simultaneous uses
    /// exactly one succeeds.
    /// </summary>
    Task<bool> TryRotateAsync(Guid tokenId, RefreshToken replacement, CancellationToken ct);

    /// <summary>Ends a session. Returns how many live tokens that revoked: zero when it had already ended.</summary>
    Task<int> RevokeFamilyAsync(Guid familyId, DateTimeOffset revokedAt, CancellationToken ct);

    Task RevokeAllForUserAsync(Guid userId, DateTimeOffset revokedAt, CancellationToken ct);
}
