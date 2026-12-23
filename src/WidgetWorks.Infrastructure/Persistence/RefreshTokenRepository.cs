using System.Data;
using Dapper;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Auth;

namespace WidgetWorks.Infrastructure.Persistence;

/// <summary>
/// Adding a token and revoking tokens both take the lock on the user's row first, and only then touch
/// this table. That is what makes "revoke everything" mean it: a token being added at that moment is
/// either already visible to the revocation, or waits for it and then finds it has nothing to stand on.
/// One lock order throughout, so the two cannot deadlock either.
/// </summary>
public sealed class RefreshTokenRepository(IDbConnectionFactory factory) : IRefreshTokenRepository
{
    private const string Columns =
        "id, user_id, token_hash, family_id, replaced_by, expires_at, revoked_at, created_at";

    private const string InsertSql =
        @"insert into refresh_tokens (id, user_id, token_hash, family_id, replaced_by, expires_at, revoked_at, created_at)
          values (@Id, @UserId, @TokenHash, @FamilyId, @ReplacedBy, @ExpiresAt, @RevokedAt, @CreatedAt)";

    /// <summary>
    /// Stores a token with no questions asked. Not on <see cref="IRefreshTokenRepository"/>: a session
    /// is stored through the overload that checks the security stamp. Kept for tests to plant rows.
    /// </summary>
    public async Task AddAsync(RefreshToken token, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(InsertSql, token);
    }

    public async Task AddAsync(RefreshToken token, Guid securityStamp, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // The lock clause is not decoration. Without it this reads the stamp as it was when the
        // statement began, and would store a token during the very transaction that is revoking them.
        // With it, it waits for that transaction and then checks the stamp again on the new row.
        await db.ExecuteAsync(
            @"insert into refresh_tokens (id, user_id, token_hash, family_id, expires_at, created_at)
              select @Id, u.id, @TokenHash, @FamilyId, @ExpiresAt, @CreatedAt
              from users u
              where u.id = @UserId and u.security_stamp = @securityStamp
              for no key update of u",
            new { token.Id, token.UserId, token.TokenHash, token.FamilyId, token.ExpiresAt, token.CreatedAt, securityStamp });
    }

    public async Task<bool> TryRotateAsync(Guid tokenId, RefreshToken replacement, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();

        await LockUserAsync(db, tx, replacement.UserId, ct);

        var spent = await db.ExecuteAsync(new CommandDefinition(
            "update refresh_tokens set revoked_at = @Now, replaced_by = @ReplacedBy where id = @TokenId and revoked_at is null",
            new { TokenId = tokenId, ReplacedBy = replacement.Id, Now = replacement.CreatedAt },
            tx, cancellationToken: ct));
        if (spent == 1)
        {
            await db.ExecuteAsync(new CommandDefinition(InsertSql, replacement, tx, cancellationToken: ct));
        }

        tx.Commit();
        return spent == 1;
    }

    public async Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<RefreshToken>(
            $"select {Columns} from refresh_tokens where token_hash = @tokenHash",
            new { tokenHash });
    }

    /// <summary>
    /// Writes a token's revocation from the caller's copy. Not on <see cref="IRefreshTokenRepository"/>,
    /// because it does not check that the token is still unspent; <see cref="TryRotateAsync"/> does.
    /// Kept for tests to put a row into a given state.
    /// </summary>
    public async Task UpdateAsync(RefreshToken token, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(
            "update refresh_tokens set replaced_by = @ReplacedBy, revoked_at = @RevokedAt where id = @Id",
            token);
    }

    public async Task<int> RevokeFamilyAsync(Guid familyId, DateTimeOffset revokedAt, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();

        await db.ExecuteAsync(new CommandDefinition(
            @"select u.id from users u
              where u.id in (select t.user_id from refresh_tokens t where t.family_id = @familyId)
              for no key update of u",
            new { familyId }, tx, cancellationToken: ct));
        var revoked = await db.ExecuteAsync(new CommandDefinition(
            "update refresh_tokens set revoked_at = @revokedAt where family_id = @familyId and revoked_at is null",
            new { familyId, revokedAt }, tx, cancellationToken: ct));

        tx.Commit();
        return revoked;
    }

    public async Task RevokeAllForUserAsync(Guid userId, DateTimeOffset revokedAt, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();

        await LockUserAsync(db, tx, userId, ct);
        await db.ExecuteAsync(new CommandDefinition(
            "update refresh_tokens set revoked_at = @revokedAt where user_id = @userId and revoked_at is null",
            new { userId, revokedAt }, tx, cancellationToken: ct));

        tx.Commit();
    }

    /// <summary>
    /// "No key" because that is the strongest lock an ordinary update of the row takes. It conflicts
    /// with those and with itself, but not with an unrelated insert that merely references the user.
    /// </summary>
    private static Task LockUserAsync(IDbConnection db, IDbTransaction tx, Guid userId, CancellationToken ct)
        => db.ExecuteAsync(new CommandDefinition(
            "select id from users where id = @userId for no key update",
            new { userId }, tx, cancellationToken: ct));
}
