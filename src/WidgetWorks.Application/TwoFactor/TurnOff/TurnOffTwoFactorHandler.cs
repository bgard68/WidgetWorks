using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Auth;
using WidgetWorks.Application.TwoFactor.Disable;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.TwoFactor.TurnOff;

/// <summary>One of the two codes is needed when two-factor is on. Neither is when it is off.</summary>
public sealed record TurnOffTwoFactorCommand(Guid UserId, string? Code = null, string? RecoveryCode = null);

/// <summary>
/// Turns two-factor off for the person whose account it is, once they have proved they still hold it.
///
/// Being signed in is not that proof: a borrowed laptop is signed in too. Without the code, a session
/// was enough to remove the one thing that protects the account when a password or a session leaks.
///
/// Someone who has lost both their authenticator and their recovery codes cannot pass this. An
/// administrator resets it for them, through <see cref="DisableTwoFactorHandler"/> directly.
/// </summary>
public sealed class TurnOffTwoFactorHandler(
    IUserRepository users,
    ITwoFactorRepository twoFactor,
    ITotpService totp,
    IRecoveryCodes recovery,
    IAuditLog audit,
    AccountSecurityOptions security,
    DisableTwoFactorHandler disable,
    TimeProvider clock)
{
    private const string RefusedAction = "2fa.disable_refused";

    public async Task<Result> Handle(TurnOffTwoFactorCommand command, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(command.UserId, ct);
        if (user is null)
        {
            return Result.Fail("User not found.");
        }

        // Nothing to prove when it is off: this only clears an enrolment that was never finished.
        if (user.TwoFactorEnabled)
        {
            var check = new SecondFactorCheck(users, twoFactor, audit, security);
            var now = clock.GetUtcNow();

            // No code at all is a wrong authenticator code with a more useful message.
            var proof = string.IsNullOrWhiteSpace(command.Code) && !string.IsNullOrWhiteSpace(command.RecoveryCode)
                ? await check.RecoveryCodeAsync(recovery, user, command.RecoveryCode, RefusedAction, now, ct)
                : await check.AuthenticatorCodeAsync(
                    totp, user, command.Code, RefusedAction,
                    string.IsNullOrWhiteSpace(command.Code)
                        ? TwoFactorMessages.CodeNeeded
                        : SecondFactorCheck.InvalidAuthenticatorCode,
                    now, ct);
            if (proof.IsFailure)
            {
                return proof;
            }
        }

        return await disable.Handle(new DisableTwoFactorCommand(user.Id), ct);
    }
}
