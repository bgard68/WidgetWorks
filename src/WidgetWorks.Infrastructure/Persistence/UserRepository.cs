using Dapper;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Infrastructure.Persistence;

public sealed class UserRepository(IDbConnectionFactory factory) : IUserRepository
{
    private const string Columns =
        "id, email, normalized_email, password_hash, role, security_stamp, is_protected_admin, two_factor_enabled, display_name, google_sub, failed_access_count, locked_until, created_at";

    public async Task<User?> GetByNormalizedEmailAsync(string normalizedEmail, CancellationToken ct)
    {
        // PostgreSQL rejects a NUL outright, which turned a sign-in into a 500. No account can have such
        // an address, so the answer is the one for any other unknown address.
        if (!InputText.IsAcceptable(normalizedEmail, int.MaxValue))
        {
            return null;
        }

        using var db = await factory.OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<User>(new CommandDefinition(
            $"select {Columns} from users where normalized_email = @normalizedEmail",
            new { normalizedEmail }, cancellationToken: ct));
    }

    public async Task<User?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<User>(new CommandDefinition(
            $"select {Columns} from users where id = @id",
            new { id }, cancellationToken: ct));
    }

    public async Task<User?> GetByGoogleSubAsync(string googleSub, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<User>(new CommandDefinition(
            $"select {Columns} from users where google_sub = @googleSub",
            new { googleSub }, cancellationToken: ct));
    }

    // display_name belongs here as much as in the update. Leaving it out does not fail —
    // Dapper simply ignores the property and the column defaults to null — so a caller that
    // sets a name on a brand-new user gets no error and no name. That is how the Google
    // profile name went missing.
    private const string InsertSql =
        @"insert into users (id, email, normalized_email, password_hash, role, security_stamp, is_protected_admin, two_factor_enabled, display_name, google_sub, failed_access_count, locked_until, created_at)
          values (@Id, @Email, @NormalizedEmail, @PasswordHash, @Role, @SecurityStamp, @IsProtectedAdmin, @TwoFactorEnabled, @DisplayName, @GoogleSub, @FailedAccessCount, @LockedUntil, @CreatedAt)";

    public async Task AddAsync(User user, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(InsertSql, user);
    }

    public async Task<bool> TryAddAsync(User user, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // Names no index, because two of them mean the account exists: the email and the Google identity.
        // Naming only one would leave two simultaneous Google sign-ins able to fail on the other.
        return await db.ExecuteAsync(InsertSql + " on conflict do nothing", user) == 1;
    }

    /// <summary>
    /// Writes the whole row. Deliberately not on <see cref="IUserRepository"/>, so no handler can reach
    /// it: written from a copy read earlier, it undoes whatever changed in between. It stays on the
    /// class for the tests that put a row into an arbitrary state, or that prove the demo-protection
    /// trigger refuses a stray update.
    /// </summary>
    public async Task UpdateAsync(User user, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(
            @"update users set email = @Email, normalized_email = @NormalizedEmail, password_hash = @PasswordHash, role = @Role, security_stamp = @SecurityStamp, two_factor_enabled = @TwoFactorEnabled, display_name = @DisplayName, google_sub = @GoogleSub, failed_access_count = @FailedAccessCount, locked_until = @LockedUntil where id = @Id",
            user);
    }

    public async Task<FailedAccess> RecordFailedAccessAsync(
        Guid userId, int maxAttempts, DateTimeOffset lockedUntil, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // Every right-hand side reads the row as it is under the update's own lock, so twenty parallel
        // failures count as twenty. The count goes back to zero when the lock is set, which is what
        // makes a returned zero mean "this one locked it".
        var count = await db.QuerySingleOrDefaultAsync<int?>(
            @"update users
              set failed_access_count = case when failed_access_count + 1 >= @maxAttempts then 0 else failed_access_count + 1 end,
                  locked_until = case when failed_access_count + 1 >= @maxAttempts then @lockedUntil else locked_until end
              where id = @userId and (locked_until is null or locked_until <= @now)
              returning failed_access_count",
            new { userId, maxAttempts, lockedUntil, now });

        return count switch
        {
            null => FailedAccess.AlreadyLocked,
            0 => FailedAccess.LockedNow,
            _ => FailedAccess.Counted,
        };
    }

    public async Task<bool> TryClearFailedAccessAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var affected = await db.ExecuteAsync(
            @"update users set failed_access_count = 0, locked_until = null
              where id = @userId and (locked_until is null or locked_until <= @now)",
            new { userId, now });
        return affected == 1;
    }

    public async Task SetDisplayNameAsync(Guid userId, string? displayName, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(
            "update users set display_name = @displayName where id = @userId",
            new { userId, displayName });
    }

    public Task<bool> TryChangePasswordAsync(
        Guid userId, string passwordHash, Guid expectedStamp, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => UpdateAndEndSessionsAsync(
            @"update users set password_hash = @passwordHash, security_stamp = @newStamp
              where id = @userId and security_stamp = @expectedStamp",
            new { userId, passwordHash, expectedStamp, newStamp },
            userId, now, ct);

    public Task ResetPasswordAsync(Guid userId, string passwordHash, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => UpdateAndEndSessionsAsync(
            @"update users set password_hash = @passwordHash, security_stamp = @newStamp,
                               failed_access_count = 0, locked_until = null
              where id = @userId",
            new { userId, passwordHash, newStamp },
            userId, now, ct);

    public Task SecureAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => UpdateAndEndSessionsAsync(
            @"update users set security_stamp = @newStamp, failed_access_count = 0, locked_until = null
              where id = @userId",
            new { userId, newStamp },
            userId, now, ct);

    public Task EndSessionsAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => UpdateAndEndSessionsAsync(
            "update users set security_stamp = @newStamp where id = @userId",
            new { userId, newStamp },
            userId, now, ct);

    public Task<bool> LinkGoogleAsync(
        Guid userId, string googleSub, string? displayName, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => UpdateAndEndSessionsAsync(
            @"update users set google_sub = @googleSub, password_hash = null, two_factor_enabled = false,
                               security_stamp = @newStamp, display_name = coalesce(display_name, @displayName)
              where id = @userId and (google_sub is null or google_sub = @googleSub)",
            new { userId, googleSub, displayName, newStamp, now },
            userId, now, ct,
            "update password_reset_tokens set used_at = @now where user_id = @userId and used_at is null",
            "delete from two_factor_secrets where user_id = @userId",
            "delete from recovery_codes where user_id = @userId");

    public Task<bool> TryEnableTwoFactorAsync(
        Guid userId, Guid expectedStamp, Guid newStamp, string verifiedSecret, IReadOnlyList<string> recoveryCodeHashes,
        DateTimeOffset now, CancellationToken ct)
        => UpdateAndEndSessionsAsync(
            [
                @"update users set two_factor_enabled = true, security_stamp = @newStamp
                  where id = @userId and security_stamp = @expectedStamp",

                // A statement of its own, because it has to see what an enrolment wrote while the one
                // above waited for it. A condition up there would still be looking at the old secret.
                @"update two_factor_secrets set is_confirmed = true
                  where user_id = @userId and secret = @verifiedSecret",
            ],
            new { userId, expectedStamp, newStamp, verifiedSecret, codeHashes = recoveryCodeHashes.ToArray(), now },
            userId, now, ct,
            "delete from recovery_codes where user_id = @userId",
            @"insert into recovery_codes (id, user_id, code_hash, created_at)
              select gen_random_uuid(), @userId, code_hash, @now
              from unnest(@codeHashes::text[]) as code_hash");

    public Task DisableTwoFactorAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => UpdateAndEndSessionsAsync(
            @"update users set two_factor_enabled = false, security_stamp = @newStamp
              where id = @userId and two_factor_enabled",
            new { userId, newStamp },
            userId, now, ct);

    private Task<bool> UpdateAndEndSessionsAsync(
        string updateSql, object args, Guid userId, DateTimeOffset now, CancellationToken ct, params string[] alsoForUser)
        => UpdateAndEndSessionsAsync([updateSql], args, userId, now, ct, alsoForUser);

    /// <summary>
    /// Runs an update that rotates the security stamp and revokes the refresh tokens with it, as one
    /// change. As two, a refresh landing between them would be handed an access token carrying the NEW
    /// stamp, which the revocation that follows cannot touch.
    ///
    /// The update comes first because it takes the lock on the user row, and every statement that adds
    /// a refresh token (<see cref="RefreshTokenRepository"/>) waits for that same lock.
    ///
    /// Each of <paramref name="updates"/>, the user row first, has to change its one row. When one does
    /// not, nothing is changed at all and the answer is false.
    ///
    /// <paramref name="alsoForUser"/> are further statements that belong to the same change, whatever
    /// they find. They take their parameters from the same <paramref name="args"/>.
    /// </summary>
    private async Task<bool> UpdateAndEndSessionsAsync(
        string[] updates, object args, Guid userId, DateTimeOffset now, CancellationToken ct, params string[] alsoForUser)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();

        foreach (var sql in updates)
        {
            if (await db.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct)) != 1)
            {
                tx.Rollback();
                return false;
            }
        }

        await db.ExecuteAsync(new CommandDefinition(
            "update refresh_tokens set revoked_at = @now where user_id = @userId and revoked_at is null",
            new { userId, now }, tx, cancellationToken: ct));

        foreach (var sql in alsoForUser)
        {
            await db.ExecuteAsync(new CommandDefinition(sql, args, tx, cancellationToken: ct));
        }

        tx.Commit();
        return true;
    }

    public async Task<Guid?> GetSecurityStampAsync(Guid userId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "select security_stamp from users where id = @userId",
            new { userId }, cancellationToken: ct));
    }
}
