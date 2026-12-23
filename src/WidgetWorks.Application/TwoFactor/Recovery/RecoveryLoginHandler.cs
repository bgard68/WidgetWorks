using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Auth;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.TwoFactor.Recovery;

public sealed record RecoveryLoginCommand(string ChallengeToken, string RecoveryCode);

public sealed class RecoveryLoginHandler(
    IUserRepository users,
    ISessionIssuer sessions,
    ITwoFactorRepository twoFactor,
    IRecoveryCodes recovery,
    ITokenService tokens,
    IAuditLog audit,
    AccountSecurityOptions security,
    TimeProvider clock)
{
    public async Task<Result<AuthResponse>> Handle(RecoveryLoginCommand command, CancellationToken ct)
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
        var proof = await new SecondFactorCheck(users, twoFactor, audit, security).RecoveryCodeAsync(
            recovery, user, command.RecoveryCode, "2fa.recovery_failed", now, ct);
        if (proof.IsFailure)
        {
            return Result<AuthResponse>.Fail(proof.Error!);
        }

        var response = await sessions.IssueAsync(user, now, ct);

        await audit.WriteAsync(user.Id, "2fa.recovery_success", null, ct);
        return Result<AuthResponse>.Success(response);
    }
}
