using Dapper;
using WidgetWorks.Application.Abstractions;

namespace WidgetWorks.Infrastructure.Persistence;

/// <summary>
/// The idempotency ledger in PostgreSQL. The whole design rests on one line of SQL: an INSERT with
/// <c>on conflict do nothing</c> against the primary key. Two concurrent claims both run it, the
/// database serialises them, and exactly one reports a row inserted. That is the atomic
/// check-and-create the naive "read, then write if absent" version cannot provide.
/// </summary>
public sealed class IdempotencyStore(IDbConnectionFactory factory) : IIdempotencyStore
{
    /// <summary>
    /// Held by an attempt that has not finished, whose order id is worked out from the key.
    ///
    /// Claims made by a version from before that say "in_progress" instead. Their orders have random ids, so
    /// finding none would prove nothing: they are never taken over, and only end when they are purged.
    /// </summary>
    private const string Held = "claimed";

    /// <summary>Settled: the row holds the answer. Shared with writers that keep a key in their own transaction.</summary>
    internal const string Completed = "completed";

    /// <summary>How often a claim is tried when the row that beat it keeps vanishing.</summary>
    private const int MaxClaimAttempts = 3;

    internal const string ClaimSql =
        @"insert into idempotency_keys (scope, key, request_hash, status, created_at)
          values (@Scope, @Key, @RequestHash, @Status, @Now)
          on conflict (scope, key) do nothing";

    internal const string ReadSql =
        @"select request_hash, status, response_body, response_error, created_at
          from idempotency_keys
          where scope = @Scope and key = @Key";

    public async Task<IdempotencyRecord> TryClaimAsync(string scope, string key, string requestHash, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        ClaimRow? existing = null;
        for (var attempt = 0; existing is null; attempt++)
        {
            if (attempt == MaxClaimAttempts)
            {
                // Never Claimed without a row: a second caller could be told the same. The caller can
                // safely ask again.
                return new IdempotencyRecord(IdempotencyClaim.InFlight, null, null);
            }

            var inserted = await db.ExecuteAsync(new CommandDefinition(
                ClaimSql,
                new { Scope = scope, Key = key, RequestHash = requestHash, Status = Held, Now = now },
                cancellationToken: ct));

            if (inserted == 1)
            {
                return new IdempotencyRecord(IdempotencyClaim.Claimed, null, null);
            }

            // Null when the row that won the insert has already gone, which only a retention purge
            // between the two statements can do. The key is free again, so go round and insert it.
            existing = await db.QuerySingleOrDefaultAsync<ClaimRow>(new CommandDefinition(
                ReadSql, new { Scope = scope, Key = key }, cancellationToken: ct));
        }

        // Checked before status: a key reused for different content is a client bug whichever state
        // the original is in, and answering with the first request's response would be worse than
        // refusing.
        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return new IdempotencyRecord(IdempotencyClaim.PayloadMismatch, null, null);
        }

        return existing.Status == Completed
            ? new IdempotencyRecord(IdempotencyClaim.Replay, existing.ResponseBody, existing.ResponseError)
            : new IdempotencyRecord(
                IdempotencyClaim.InFlight, null, null, existing.Status == Held ? existing.CreatedAt : null);
    }

    public async Task<bool> TryTakeOverAsync(string scope, string key, DateTimeOffset claimedAt, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var taken = await db.ExecuteAsync(new CommandDefinition(
            @"update idempotency_keys set created_at = @Now
              where scope = @Scope and key = @Key and status = @Held and created_at = @ClaimedAt",
            new { Scope = scope, Key = key, ClaimedAt = claimedAt, Now = now, Held },
            cancellationToken: ct));
        return taken == 1;
    }

    public async Task CompleteAsync(string scope, string key, string? response, string? error, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // Guarded on the status so a late writer cannot overwrite a settled answer. In practice only
        // the claim holder gets here, which is exactly why no second writer is expected.
        await db.ExecuteAsync(new CommandDefinition(
            @"update idempotency_keys
              set status = @Completed, response_body = @Response, response_error = @Error, completed_at = @Now
              where scope = @Scope and key = @Key and status = @Held",
            new { Scope = scope, Key = key, Response = response, Error = error, Now = now, Completed, Held },
            cancellationToken: ct));
    }

    public async Task<int> PurgeExpiredAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.ExecuteAsync(new CommandDefinition(
            "delete from idempotency_keys where created_at < @Cutoff",
            new { Cutoff = cutoff },
            cancellationToken: ct));
    }

    /// <summary>CreatedAt is a DateTime because that is what Npgsql reads a timestamptz as, always in UTC.</summary>
    internal sealed record ClaimRow(string RequestHash, string Status, string? ResponseBody, string? ResponseError, DateTime CreatedAt);
}
