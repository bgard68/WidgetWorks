using Dapper;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Auth;

namespace WidgetWorks.Infrastructure.Persistence;

public sealed class TwoFactorRepository(IDbConnectionFactory factory, TimeProvider clock) : ITwoFactorRepository
{
    public async Task UpsertPendingSecretAsync(Guid userId, string secretBase32, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(
            @"insert into two_factor_secrets (user_id, secret, is_confirmed, created_at)
              values (@userId, @secret, false, @now)
              on conflict (user_id) do update set secret = excluded.secret, is_confirmed = false, created_at = excluded.created_at",
            new { userId, secret = secretBase32, now = clock.GetUtcNow() });
    }

    public async Task<TwoFactorSecret?> GetSecretAsync(Guid userId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<TwoFactorSecret>(
            "select user_id, secret, is_confirmed, created_at from two_factor_secrets where user_id = @userId",
            new { userId });
    }

    public async Task MarkConfirmedAsync(Guid userId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(
            "update two_factor_secrets set is_confirmed = true where user_id = @userId",
            new { userId });
    }

    public async Task DeleteSecretAsync(Guid userId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync("delete from two_factor_secrets where user_id = @userId", new { userId });
    }

    public async Task AddRecoveryCodesAsync(Guid userId, IReadOnlyList<string> codeHashes, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        foreach (var hash in codeHashes)
        {
            await db.ExecuteAsync(
                @"insert into recovery_codes (id, user_id, code_hash, used_at, created_at)
                  values (@id, @userId, @hash, null, @now)",
                new { id = Guid.NewGuid(), userId, hash, now });
        }
    }

    public async Task DeleteRecoveryCodesAsync(Guid userId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync("delete from recovery_codes where user_id = @userId", new { userId });
    }

    public async Task<bool> ConsumeRecoveryCodeAsync(Guid userId, string codeHash, DateTimeOffset usedAt, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var affected = await db.ExecuteAsync(
            "update recovery_codes set used_at = @usedAt where user_id = @userId and code_hash = @codeHash and used_at is null",
            new { userId, codeHash, usedAt });
        return affected > 0;
    }

    /// <summary>
    /// A spent authenticator code is kept beside the spent recovery codes, already marked used. It can
    /// never be redeemed as one: redeeming needs <c>used_at is null</c>, and a recovery hash is hex, so
    /// it never starts with this prefix. Turning two-factor off or on again clears both together.
    ///
    /// The user row is locked first because there is no unique index to lean on: two uses of one code
    /// at the same moment would otherwise both find nothing and both insert.
    /// </summary>
    public async Task<bool> TrySpendAuthenticatorCodeAsync(Guid userId, string code, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();

        await db.ExecuteAsync(new CommandDefinition(
            "select id from users where id = @userId for no key update",
            new { userId }, tx, cancellationToken: ct));

        // Codes are accepted for about ninety seconds, so an older marker guards nothing. Clearing
        // them here keeps this to a row or two per person, and lets a code that comes round again work.
        await db.ExecuteAsync(new CommandDefinition(
            "delete from recovery_codes where user_id = @userId and code_hash like 'totp:%' and used_at < @expired",
            new { userId, expired = now.AddMinutes(-5) }, tx, cancellationToken: ct));

        var spent = await db.ExecuteAsync(new CommandDefinition(
            @"insert into recovery_codes (id, user_id, code_hash, used_at, created_at)
              select @id, @userId, @marker, @now, @now
              where not exists (select 1 from recovery_codes where user_id = @userId and code_hash = @marker)",
            new { id = Guid.NewGuid(), userId, marker = "totp:" + code, now }, tx, cancellationToken: ct));

        tx.Commit();
        return spent == 1;
    }
}
