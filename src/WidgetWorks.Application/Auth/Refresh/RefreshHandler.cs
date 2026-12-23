using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Auth.Refresh;

public sealed record RefreshCommand(string RefreshToken);

public sealed class RefreshHandler(
    IUserRepository users,
    IRefreshTokenRepository refreshTokens,
    ITokenService tokens,
    IAuditLog audit,
    TimeProvider clock)
{
    public async Task<Result<AuthResponse>> Handle(RefreshCommand command, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (string.IsNullOrWhiteSpace(command.RefreshToken))
        {
            return Result<AuthResponse>.Fail("Refresh token is required.");
        }

        var hash = tokens.HashRefreshToken(command.RefreshToken);
        var existing = await refreshTokens.GetByHashAsync(hash, ct);
        if (existing is null)
        {
            return Result<AuthResponse>.Fail("Invalid refresh token.");
        }

        // Reuse detection: a revoked/expired token presented again revokes the whole family.
        if (!existing.IsActive(now))
        {
            await EndFamilyAsync(existing, spent: existing.RevokedAt is not null, now, ct);
            return Result<AuthResponse>.Fail("Refresh token no longer valid.");
        }

        var user = await users.GetByIdAsync(existing.UserId, ct);
        if (user is null)
        {
            return Result<AuthResponse>.Fail("Invalid refresh token.");
        }

        // Rotate: revoke current and issue a new token in the same family.
        var next = tokens.CreateRefreshToken(existing.FamilyId);
        var replacement = new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = next.Hash,
            FamilyId = existing.FamilyId,
            ExpiresAt = next.ExpiresAt,
            CreatedAt = now,
        };

        if (!await refreshTokens.TryRotateAsync(existing.Id, replacement, ct))
        {
            // Spent or revoked since it was read a moment ago. That is reuse too, only closer
            // together: two holders of one token, and no way to tell which is the thief.
            await EndFamilyAsync(existing, spent: true, now, ct);
            return Result<AuthResponse>.Fail("Refresh token no longer valid.");
        }

        var access = tokens.CreateAccessToken(user);
        return Result<AuthResponse>.Success(new AuthResponse(
            access.Value,
            access.ExpiresAt,
            next.Value,
            next.ExpiresAt,
            user.Role));
    }

    /// <summary>
    /// Ends the session, and records it when it looks like theft: a spent token came back while its
    /// session was still live. Not when it merely expired, and not when nothing was left to end. That
    /// second case is every device signed out by a password change, asking once more in good faith, and
    /// also a replay repeated over and over, which must not be able to fill the log.
    /// </summary>
    private async Task EndFamilyAsync(RefreshToken presented, bool spent, DateTimeOffset now, CancellationToken ct)
    {
        var ended = await refreshTokens.RevokeFamilyAsync(presented.FamilyId, now, ct);
        if (spent && ended > 0)
        {
            await audit.WriteAsync(
                presented.UserId, "session.refresh_reuse", "a spent refresh token was used again; its session was ended", ct);
        }
    }
}
