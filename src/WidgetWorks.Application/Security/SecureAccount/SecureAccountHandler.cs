using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Security.SecureAccount;

/// <summary>
/// <paramref name="ActorId"/> is whoever asked: a different id from <paramref name="UserId"/> when an
/// administrator signs someone else out, as in <c>DisableTwoFactorCommand</c>.
/// </summary>
public sealed record SecureAccountCommand(Guid UserId, Guid? ActorId = null);

/// <summary>
/// Compromise response: rotates the user's security stamp (instantly invalidating every
/// outstanding access token via the OnTokenValidated check) and revokes all refresh tokens.
/// </summary>
public sealed class SecureAccountHandler(
    IUserRepository users,
    IRefreshTokenRepository refreshTokens,
    IAuditLog audit,
    TimeProvider clock)
{
    public async Task<Result> Handle(SecureAccountCommand command, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(command.UserId, ct);
        if (user is null)
        {
            return Result.Fail("User not found.");
        }

        var now = clock.GetUtcNow();
        await users.SecureAsync(user.Id, Guid.NewGuid(), now, ct);   // rotate -> every existing access token fails validation

        await refreshTokens.RevokeAllForUserAsync(user.Id, now, ct);   // kill every refresh session

        // Named differently when it was not the account holder, the way a 2FA reset is.
        const string done = "security stamp rotated; refresh tokens revoked";
        var byAdmin = command.ActorId is { } actor && actor != user.Id;
        await audit.WriteAsync(
            user.Id,
            byAdmin ? "account.secured_by_admin" : "account.secured",
            byAdmin ? $"{done} by {command.ActorId}" : done,
            ct);
        return Result.Success();
    }
}
