using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.Auth.PasswordReset;

public sealed record ResetPasswordCommand(string Token, string NewPassword);

/// <summary>
/// Completes a password reset: validates the single-use token, sets the new password, rotates the
/// security stamp and revokes all refresh tokens (logging every session out), and consumes the token.
/// </summary>
public sealed class ResetPasswordHandler(
    IUserRepository users,
    IPasswordResetTokenRepository tokens,
    IRefreshTokenRepository refreshTokens,
    ISecureTokenGenerator generator,
    IPasswordHasher passwordHasher,
    IAuditLog audit,
    TimeProvider clock)
{
    public async Task<Result> Handle(ResetPasswordCommand command, CancellationToken ct)
    {
        // The same policy registration applies. Reset used to be the softer of the two paths, which
        // made it the way to get a weak password onto an account.
        if (!PasswordPolicy.IsAcceptable(command.NewPassword))
        {
            return Result.Fail(PasswordPolicy.Describe(command.NewPassword));
        }

        if (string.IsNullOrWhiteSpace(command.Token))
        {
            return Result.Fail("Invalid or expired reset link.");
        }

        var now = clock.GetUtcNow();
        var record = await tokens.GetByHashAsync(generator.Hash(command.Token.Trim()), ct);
        if (record is null || !record.IsActive(now))
        {
            return Result.Fail("Invalid or expired reset link.");
        }

        var user = await users.GetByIdAsync(record.UserId, ct);
        if (user is null || user.IsProtectedAdmin)
        {
            return Result.Fail("Invalid or expired reset link.");
        }

        // Spent before the password is written, not after: two uses of one link at the same moment both
        // read it as unused above, and only one of them may go on.
        if (!await tokens.MarkUsedAsync(record.Id, now, ct))
        {
            return Result.Fail("Invalid or expired reset link.");
        }

        // The new stamp invalidates existing access tokens.
        await users.ResetPasswordAsync(user.Id, passwordHasher.Hash(command.NewPassword), Guid.NewGuid(), now, ct);

        await refreshTokens.RevokeAllForUserAsync(user.Id, now, ct);   // revoke every session
        await audit.WriteAsync(user.Id, "password.reset", null, ct);

        return Result.Success();
    }
}
