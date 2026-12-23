using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.Abstractions;

/// <summary>What counting one failed sign-in did to the account.</summary>
public enum FailedAccess
{
    /// <summary>Counted, and the account is still open.</summary>
    Counted,

    /// <summary>Counted, and this was the attempt that locked the account.</summary>
    LockedNow,

    /// <summary>Not counted: another attempt had already locked the account.</summary>
    AlreadyLocked,
}

/// <summary>
/// There is deliberately no "save this user" here. Every write names the columns it is about, because
/// a whole-row update writes back whatever copy the caller happened to read: a sign-in that read the
/// account before a password reset used to restore the old password, and the old security stamp with
/// it, a third of a second after the reset had reported success.
/// </summary>
public interface IUserRepository
{
    Task<User?> GetByNormalizedEmailAsync(string normalizedEmail, CancellationToken ct);

    Task<User?> GetByIdAsync(Guid id, CancellationToken ct);

    Task<User?> GetByGoogleSubAsync(string googleSub, CancellationToken ct);

    Task AddAsync(User user, CancellationToken ct);

    /// <summary>
    /// Adds the account unless its email or its Google identity is taken. False, changing nothing, when
    /// one is.
    /// </summary>
    Task<bool> TryAddAsync(User user, CancellationToken ct);

    /// <summary>
    /// Counts one failed attempt, and locks the account until <paramref name="lockedUntil"/> when it is
    /// the <paramref name="maxAttempts"/>th. One statement, so parallel failures cannot overwrite each other.
    /// </summary>
    Task<FailedAccess> RecordFailedAccessAsync(
        Guid userId, int maxAttempts, DateTimeOffset lockedUntil, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Clears the failure count for a sign-in that succeeded. False, changing nothing, when the account
    /// was locked in the meantime: the sign-in must then be refused, or a large parallel burst of
    /// guesses would get past the lock it had itself caused.
    /// </summary>
    Task<bool> TryClearFailedAccessAsync(Guid userId, DateTimeOffset now, CancellationToken ct);

    Task SetDisplayNameAsync(Guid userId, string? displayName, CancellationToken ct);

    /// <summary>
    /// Changes the password, provided the account still carries <paramref name="expectedStamp"/>, and
    /// ends every session. False when something else secured the account since it was read.
    /// </summary>
    Task<bool> TryChangePasswordAsync(
        Guid userId, string passwordHash, Guid expectedStamp, Guid newStamp, DateTimeOffset now, CancellationToken ct);

    /// <summary>Sets a password on the strength of a reset link: ends every session and lifts any lock.</summary>
    Task ResetPasswordAsync(Guid userId, string passwordHash, Guid newStamp, DateTimeOffset now, CancellationToken ct);

    /// <summary>Ends every session, access tokens included, and lifts any lock.</summary>
    Task SecureAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct);

    /// <summary>Ends every session, access tokens included. A lock stays, and so does the count towards one.</summary>
    Task EndSessionsAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Attaches a Google identity to an account that existed without it. Removes every other way in
    /// (the password, unused reset links, two-factor with its secret and recovery codes, all sessions),
    /// and fills the name in only when there is none. False, changing nothing, when the account is
    /// linked to a different Google identity.
    /// </summary>
    Task<bool> LinkGoogleAsync(
        Guid userId, string googleSub, string? displayName, Guid newStamp, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Turns two-factor on, provided the account still carries <paramref name="expectedStamp"/> and the
    /// stored secret is still <paramref name="verifiedSecret"/>, the one a code was shown for: marks it
    /// confirmed, replaces the recovery codes and ends every session, all of it or none.
    /// False, changing nothing, when something secured the account since it was read, so an enrolment
    /// started by someone who has just been locked out cannot land afterwards, and of two confirmations
    /// at once only one hands out codes. False too when enrolling again has replaced the secret.
    /// </summary>
    Task<bool> TryEnableTwoFactorAsync(
        Guid userId, Guid expectedStamp, Guid newStamp, string verifiedSecret, IReadOnlyList<string> recoveryCodeHashes,
        DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Turns two-factor off and ends every session. Changes nothing on an account where it is not on:
    /// signing people out would then only let one demo visitor sign out all the others.
    /// </summary>
    Task DisableTwoFactorAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct);

    Task<Guid?> GetSecurityStampAsync(Guid userId, CancellationToken ct);
}
