using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Auth;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.TwoFactor;

/// <summary>
/// Whether somebody has just proved an account's second factor. One place because signing in with an
/// authenticator code, signing in with a recovery code and turning two-factor off must agree on all of
/// it: a locked account is refused before the code is looked at, a code works once, and a wrong one
/// counts towards the same lock as a wrong password.
///
/// Created by the handlers rather than injected: there is one implementation, and nothing replaces it.
/// </summary>
internal sealed class SecondFactorCheck(
    IUserRepository users,
    ITwoFactorRepository twoFactor,
    IAuditLog audit,
    AccountSecurityOptions security)
{
    public const string InvalidAuthenticatorCode = "Invalid authenticator code.";

    public const string InvalidRecoveryCode = "Invalid recovery code.";

    /// <summary>Checks a code from the authenticator app, and spends it when it is right.</summary>
    /// <param name="failedAction">What the audit trail calls a wrong code here.</param>
    /// <param name="error">What to tell the caller about a wrong code.</param>
    public Task<Result> AuthenticatorCodeAsync(
        ITotpService totp, User user, string? code, string failedAction, string error, DateTimeOffset now, CancellationToken ct)
        => CheckAsync(
            async () =>
            {
                var entered = code ?? string.Empty;
                var secret = await twoFactor.GetSecretAsync(user.Id, ct);
                return secret is not null
                    && secret.IsConfirmed
                    && totp.Verify(secret.Secret, entered, now)
                    && await twoFactor.TrySpendAuthenticatorCodeAsync(user.Id, entered, now, ct);
            },
            user, failedAction, error, now, ct);

    /// <summary>Checks a recovery code, and uses it up when it is right.</summary>
    /// <param name="failedAction">What the audit trail calls a wrong code here.</param>
    public Task<Result> RecoveryCodeAsync(
        IRecoveryCodes recovery, User user, string? code, string failedAction, DateTimeOffset now, CancellationToken ct)
        => CheckAsync(
            () => twoFactor.ConsumeRecoveryCodeAsync(
                user.Id, recovery.Hash((code ?? string.Empty).Trim().ToLowerInvariant()), now, ct),
            user, failedAction, InvalidRecoveryCode, now, ct);

    private async Task<Result> CheckAsync(
        Func<Task<bool>> isRight, User user, string failedAction, string error, DateTimeOffset now, CancellationToken ct)
    {
        if (user.IsLockedOut(now))
        {
            // Before the code is looked at, so a locked-out owner does not burn one of their ten.
            return await LockedAsync(user, ct);
        }

        if (!await isRight())
        {
            return Result.Fail(await FailedSignIn.RecordAsync(users, audit, security, user.Id, failedAction, error, now, ct));
        }

        // The account may have been locked while the code was being checked.
        return await users.TryClearFailedAccessAsync(user.Id, now, ct)
            ? Result.Success()
            : await LockedAsync(user, ct);
    }

    private async Task<Result> LockedAsync(User user, CancellationToken ct)
    {
        await audit.WriteAsync(user.Id, "login.locked", null, ct);
        return Result.Fail(FailedSignIn.LockedMessage);
    }
}
