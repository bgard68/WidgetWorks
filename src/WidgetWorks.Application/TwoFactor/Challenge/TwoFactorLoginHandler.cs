using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Auth;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.TwoFactor.Challenge;

public sealed record TwoFactorLoginCommand(string ChallengeToken, string Code);

public sealed class TwoFactorLoginHandler(
    IUserRepository users,
    ISessionIssuer sessions,
    ITwoFactorRepository twoFactor,
    ITotpService totp,
    ITokenService tokens,
    IAuditLog audit,
    AccountSecurityOptions security,
    TimeProvider clock)
{
    public async Task<Result<AuthResponse>> Handle(TwoFactorLoginCommand command, CancellationToken ct)
    {
        var userId = await tokens.ValidateChallengeTokenAsync(command.ChallengeToken);
        if (userId is null)
        {
            return Result<AuthResponse>.Fail("Invalid or expired challenge.");
        }

        var user = await users.GetByIdAsync(userId.Value, ct);
        if (user is null || !user.TwoFactorEnabled)
        {
            return Result<AuthResponse>.Fail("Invalid challenge.");
        }

        if (!await tokens.IsChallengeCurrentAsync(command.ChallengeToken, user))
        {
            // The password was right when this was issued, and the account has been secured since.
            return Result<AuthResponse>.Fail("Invalid or expired challenge.");
        }

        var now = clock.GetUtcNow();
        var proof = await new SecondFactorCheck(users, twoFactor, audit, security).AuthenticatorCodeAsync(
            totp, user, command.Code, "2fa.failed", SecondFactorCheck.InvalidAuthenticatorCode, now, ct);
        if (proof.IsFailure)
        {
            return Result<AuthResponse>.Fail(proof.Error!);
        }

        var response = await sessions.IssueAsync(user, now, ct);
        await audit.WriteAsync(user.Id, "2fa.success", null, ct);
        return Result<AuthResponse>.Success(response);
    }
}
