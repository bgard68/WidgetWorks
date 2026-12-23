using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.Auth.Login;

public sealed record LoginCommand(string Email, string Password);

public sealed class LoginHandler(
    IUserRepository users,
    ISessionIssuer sessions,
    IPasswordHasher hasher,
    ITokenService tokens,
    IAuditLog audit,
    AccountSecurityOptions security,
    TimeProvider clock)
{
    public async Task<Result<LoginResult>> Handle(LoginCommand command, CancellationToken ct)
    {
        var normalized = (command.Email ?? string.Empty).Trim().ToUpperInvariant();
        var user = await users.GetByNormalizedEmailAsync(normalized, ct);
        var now = clock.GetUtcNow();

        if (user is not null && user.IsLockedOut(now))
        {
            await audit.WriteAsync(user.Id, "login.locked", null, ct);
            return Result<LoginResult>.Fail(FailedSignIn.LockedMessage);
        }

        // A password left out of the request is a wrong password, not an error. The hasher throws on
        // null, and only for an address that has an account, which told a stranger which ones do.
        var password = command.Password ?? string.Empty;
        if (user?.PasswordHash is null)
        {
            // Nothing to check against, so do the same slow work for nothing. Answering in
            // milliseconds here and a third of a second below gave the same thing away.
            _ = hasher.Hash(password);
        }

        if (user is null || user.PasswordHash is null || !hasher.Verify(password, user.PasswordHash))
        {
            const string invalid = "Invalid email or password.";
            return Result<LoginResult>.Fail(user is null
                ? invalid
                : await FailedSignIn.RecordAsync(users, audit, security, user.Id, "login.failed", invalid, now, ct));
        }

        if (user.TwoFactorEnabled)
        {
            // The failure count stays as it is until the second factor is right as well. Clearing it
            // here would let someone who has the password guess codes for ever, four at a time.
            var current = await users.GetByIdAsync(user.Id, ct);
            if (current is null || current.IsLockedOut(now))
            {
                return await RefuseLockedAsync(user.Id, ct);
            }

            var challenge = tokens.CreateChallengeToken(user);
            await audit.WriteAsync(user.Id, "login.2fa_challenge", null, ct);
            return Result<LoginResult>.Success(new LoginResult(true, challenge, null));
        }

        // The account may have been locked while the password was being checked.
        if (!await users.TryClearFailedAccessAsync(user.Id, now, ct))
        {
            return await RefuseLockedAsync(user.Id, ct);
        }

        var response = await sessions.IssueAsync(user, now, ct);
        await audit.WriteAsync(user.Id, "login.success", null, ct);
        return Result<LoginResult>.Success(new LoginResult(false, null, response));
    }

    private async Task<Result<LoginResult>> RefuseLockedAsync(Guid userId, CancellationToken ct)
    {
        await audit.WriteAsync(userId, "login.locked", null, ct);
        return Result<LoginResult>.Fail(FailedSignIn.LockedMessage);
    }
}
