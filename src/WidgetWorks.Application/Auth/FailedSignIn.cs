using WidgetWorks.Application.Abstractions;

namespace WidgetWorks.Application.Auth;

/// <summary>
/// What happens when a password, an authenticator code or a recovery code is wrong. One place because
/// the three must agree: the second factor went uncounted for as long as each handler decided alone.
/// Codes reach it through <see cref="TwoFactor.SecondFactorCheck"/>, also when turning two-factor off.
/// </summary>
internal static class FailedSignIn
{
    public const string LockedMessage = "Account is temporarily locked. Try again later.";

    /// <summary>Counts and records the failure, and returns what to tell the caller.</summary>
    public static async Task<string> RecordAsync(
        IUserRepository users,
        IAuditLog audit,
        AccountSecurityOptions security,
        Guid userId,
        string auditAction,
        string error,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var outcome = await users.RecordFailedAccessAsync(
            userId, security.MaxFailedAttempts, now.AddMinutes(security.LockoutMinutes), now, ct);

        switch (outcome)
        {
            case FailedAccess.AlreadyLocked:
                // The same words a right guess gets at this point. If a wrong one read differently, a
                // burst sent past the lock would still reveal which of its guesses was right.
                await audit.WriteAsync(userId, "login.locked", null, ct);
                return LockedMessage;

            case FailedAccess.LockedNow:
                await audit.WriteAsync(userId, "login.lockout", $"locked for {security.LockoutMinutes} minutes", ct);
                return error;

            default:
                await audit.WriteAsync(userId, auditAction, null, ct);
                return error;
        }
    }
}
