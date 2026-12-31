using Microsoft.Extensions.Logging;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Auth.Sessions;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.UnitTests.Fakes;

/// <summary>
/// Builds a real <see cref="SessionIssuer"/> over the fakes.
///
/// The real one rather than a stub, because the assertions that matter here are about the refresh
/// token actually reaching the repository — substituting the issuer would delete the behaviour the
/// tests were written to check. What the extraction removed from these tests is the *repetition* of
/// wiring it, not the wiring itself.
/// </summary>
public static class Sessions
{
    public static ISessionIssuer Over(IRefreshTokenRepository refresh, ITokenService? tokens = null)
        => new SessionIssuer(tokens ?? new StubTokenService(), refresh);
}

public sealed class InMemoryUserRepository : IUserRepository
{
    public readonly Dictionary<Guid, User> Store = new();

    /// <summary>
    /// Counts writes, so a test can assert that a path which had nothing to change issued no write.
    /// Worth having: the database this runs against bills by the minute it is awake, so a needless
    /// update on a hot path is a cost rather than merely a redundancy.
    /// </summary>
    public int UpdateCount { get; private set; }

    public Task<User?> GetByNormalizedEmailAsync(string normalizedEmail, CancellationToken ct)
        => Task.FromResult(Store.Values.FirstOrDefault(u => u.NormalizedEmail == normalizedEmail));

    public Task<User?> GetByIdAsync(Guid id, CancellationToken ct)
        => Task.FromResult(Store.TryGetValue(id, out var u) ? u : null);

    public Task<User?> GetByGoogleSubAsync(string googleSub, CancellationToken ct)
        => Task.FromResult(Store.Values.FirstOrDefault(u => u.GoogleSub == googleSub));

    /// <summary>Runs before an account is added, so a test can have another request add one first.</summary>
    public Action? BeforeAdd { get; set; }

    /// <summary>An account that the unique indexes know about and no lookup finds.</summary>
    public bool RefusesEveryAdd { get; set; }

    public Task AddAsync(User user, CancellationToken ct)
    {
        BeforeAdd?.Invoke();
        Store[user.Id] = user;
        return Task.CompletedTask;
    }

    public Task<bool> TryAddAsync(User user, CancellationToken ct)
    {
        BeforeAdd?.Invoke();
        if (RefusesEveryAdd || Store.Values.Any(u => u.NormalizedEmail == user.NormalizedEmail
            || (user.GoogleSub is not null && u.GoogleSub == user.GoogleSub)))
        {
            return Task.FromResult(false);
        }

        Store[user.Id] = user;
        return Task.FromResult(true);
    }

    public Task<FailedAccess> RecordFailedAccessAsync(
        Guid userId, int maxAttempts, DateTimeOffset lockedUntil, DateTimeOffset now, CancellationToken ct)
    {
        var user = Store[userId];
        if (user.IsLockedOut(now))
        {
            return Task.FromResult(FailedAccess.AlreadyLocked);
        }

        UpdateCount++;
        if (++user.FailedAccessCount < maxAttempts)
        {
            return Task.FromResult(FailedAccess.Counted);
        }

        user.FailedAccessCount = 0;
        user.LockedUntil = lockedUntil;
        return Task.FromResult(FailedAccess.LockedNow);
    }

    public Task<bool> TryClearFailedAccessAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        var user = Store[userId];
        if (user.IsLockedOut(now))
        {
            return Task.FromResult(false);
        }

        ClearFailures(user);
        return Task.FromResult(true);
    }

    public Task SetDisplayNameAsync(Guid userId, string? displayName, CancellationToken ct)
        => Write(userId, u => u.DisplayName = displayName);

    public async Task<bool> TryChangePasswordAsync(
        Guid userId, string passwordHash, Guid expectedStamp, Guid newStamp, DateTimeOffset now, CancellationToken ct)
    {
        if (Store[userId].SecurityStamp != expectedStamp)
        {
            return false;
        }

        await Write(userId, u => (u.PasswordHash, u.SecurityStamp) = (passwordHash, newStamp));
        return true;
    }

    public Task ResetPasswordAsync(Guid userId, string passwordHash, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => Write(userId, u =>
        {
            (u.PasswordHash, u.SecurityStamp) = (passwordHash, newStamp);
            ClearFailures(u);
        });

    public Task SecureAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => Write(userId, u =>
        {
            u.SecurityStamp = newStamp;
            ClearFailures(u);
        });

    public Task EndSessionsAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => Write(userId, u => u.SecurityStamp = newStamp);

    public async Task<bool> LinkGoogleAsync(
        Guid userId, string googleSub, string? displayName, Guid newStamp, DateTimeOffset now, CancellationToken ct)
    {
        if (Store[userId].GoogleSub is { } linked && linked != googleSub)
        {
            return false;
        }

        await Write(userId, u =>
        {
            (u.GoogleSub, u.PasswordHash, u.TwoFactorEnabled, u.SecurityStamp) = (googleSub, null, false, newStamp);
            u.DisplayName ??= displayName;
        });
        return true;
    }

    /// <summary>Runs before two-factor is turned on, so a test can secure the account in between.</summary>
    public Action? BeforeEnableTwoFactor { get; set; }

    /// <summary>Runs once two-factor is on, so a test can hang up at that point.</summary>
    public Action? AfterEnableTwoFactor { get; set; }

    /// <summary>Holds the secret and the codes, which the real statement writes in the same transaction.</summary>
    public InMemoryTwoFactorRepository? TwoFactor { get; set; }

    public async Task<bool> TryEnableTwoFactorAsync(
        Guid userId, Guid expectedStamp, Guid newStamp, string verifiedSecret, IReadOnlyList<string> recoveryCodeHashes,
        DateTimeOffset now, CancellationToken ct)
    {
        BeforeEnableTwoFactor?.Invoke();
        ct.ThrowIfCancellationRequested();
        if (Store[userId].SecurityStamp != expectedStamp
            || (TwoFactor is not null && TwoFactor.Secrets[userId].Secret != verifiedSecret))
        {
            return false;
        }

        await Write(userId, u => (u.TwoFactorEnabled, u.SecurityStamp) = (true, newStamp));
        TwoFactor?.Confirm(userId, recoveryCodeHashes);
        AfterEnableTwoFactor?.Invoke();
        return true;
    }

    public Task DisableTwoFactorAsync(Guid userId, Guid newStamp, DateTimeOffset now, CancellationToken ct)
        => Store[userId].TwoFactorEnabled
            ? Write(userId, u => (u.TwoFactorEnabled, u.SecurityStamp) = (false, newStamp))
            : Task.CompletedTask;

    private Task Write(Guid userId, Action<User> change)
    {
        UpdateCount++;
        change(Store[userId]);
        return Task.CompletedTask;
    }

    private static void ClearFailures(User user)
    {
        user.FailedAccessCount = 0;
        user.LockedUntil = null;
    }

    public Task<Guid?> GetSecurityStampAsync(Guid userId, CancellationToken ct)
        => Task.FromResult(Store.TryGetValue(userId, out var u) ? (Guid?)u.SecurityStamp : null);
}

public sealed class InMemoryPasswordResetTokenRepository : IPasswordResetTokenRepository
{
    public readonly List<PasswordResetToken> Tokens = new();

    public Task AddAsync(PasswordResetToken token, CancellationToken ct)
    {
        Tokens.Add(token);
        return Task.CompletedTask;
    }

    public Task<PasswordResetToken?> GetByHashAsync(string tokenHash, CancellationToken ct)
        => Task.FromResult(Tokens.FirstOrDefault(t => t.TokenHash == tokenHash));

    public Task<bool> MarkUsedAsync(Guid id, DateTimeOffset now, CancellationToken ct)
    {
        var token = Tokens.FirstOrDefault(t => t.Id == id && t.IsActive(now));
        if (token is not null)
        {
            token.UsedAt = now;
        }

        return Task.FromResult(token is not null);
    }

    public Task InvalidateForUserAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var token in Tokens.Where(t => t.UserId == userId && t.UsedAt is null))
        {
            token.UsedAt = now;
        }

        return Task.CompletedTask;
    }
}

public sealed class FakeSecureTokenGenerator : ISecureTokenGenerator
{
    private int _n;

    public string Last { get; private set; } = string.Empty;

    public string Generate()
    {
        Last = "reset-token-" + (++_n);
        return Last;
    }

    public string Hash(string rawToken) => "hash:" + rawToken;
}

public sealed class FakeEmailSender : IEmailSender
{
    public readonly List<EmailMessage> Sent = new();

    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        Sent.Add(message);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryRefreshTokenRepository : IRefreshTokenRepository
{
    public readonly List<RefreshToken> Tokens = new();

    public Task AddAsync(RefreshToken token, CancellationToken ct)
    {
        Tokens.Add(token);
        return Task.CompletedTask;
    }

    public Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct)
        => Task.FromResult(Tokens.FirstOrDefault(t => t.TokenHash == tokenHash));

    /// <summary>Knows nothing of users, so it stores unconditionally; the stamp check is proved against PostgreSQL.</summary>
    public Task AddAsync(RefreshToken token, Guid securityStamp, CancellationToken ct) => AddAsync(token, ct);

    /// <summary>Runs before a rotation is decided, so a test can revoke the token in between.</summary>
    public Action? BeforeRotate { get; set; }

    public Task<bool> TryRotateAsync(Guid tokenId, RefreshToken replacement, CancellationToken ct)
    {
        BeforeRotate?.Invoke();
        var existing = Tokens.Single(t => t.Id == tokenId);
        if (existing.RevokedAt is not null)
        {
            return Task.FromResult(false);
        }

        existing.RevokedAt = replacement.CreatedAt;
        existing.ReplacedBy = replacement.Id;
        Tokens.Add(replacement);
        return Task.FromResult(true);
    }

    public Task<int> RevokeFamilyAsync(Guid familyId, DateTimeOffset revokedAt, CancellationToken ct)
    {
        var live = Tokens.Where(t => t.FamilyId == familyId && t.RevokedAt is null).ToList();
        live.ForEach(t => t.RevokedAt = revokedAt);
        return Task.FromResult(live.Count);
    }

    public Task RevokeAllForUserAsync(Guid userId, DateTimeOffset revokedAt, CancellationToken ct)
    {
        foreach (var t in Tokens.Where(t => t.UserId == userId && t.RevokedAt is null))
        {
            t.RevokedAt = revokedAt;
        }

        return Task.CompletedTask;
    }
}

public sealed class RecordingAuditLog : IAuditLog
{
    public readonly List<string> Actions = new();

    /// <summary>
    /// The whole entry, not just its name. An audit trail that records "a refund happened" without who
    /// or how much is not an audit trail, so the tests have to be able to assert on both.
    /// </summary>
    public readonly List<(Guid? UserId, string Action, string? Detail)> Entries = new();

    public Task WriteAsync(Guid? userId, string action, string? detail, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();   // as the real one does, whose write is lost with the caller
        Actions.Add(action);
        Entries.Add((userId, action, detail));
        return Task.CompletedTask;
    }
}

public sealed class FakePasswordHasher : IPasswordHasher
{
    public string Hash(string password) => "hash:" + password;

    public bool Verify(string password, string hash) => hash == "hash:" + password;
}

public sealed class StubTokenService : ITokenService
{
    private static readonly DateTimeOffset Far = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public AccessToken CreateAccessToken(User user) => new("access-token", Far);

    public IssuedRefreshToken CreateRefreshToken(Guid familyId) => new("refresh-raw", "refresh-hash-" + familyId, familyId, Far);

    public string HashRefreshToken(string rawToken) => "hash:" + rawToken;

    private readonly Dictionary<string, Guid> _challengeStamps = new();

    public string CreateChallengeToken(User user)
    {
        var challenge = "challenge-" + user.Id;
        _challengeStamps[challenge] = user.SecurityStamp;
        return challenge;
    }

    public Task<bool> IsChallengeCurrentAsync(string challengeToken, User user)
        => Task.FromResult(_challengeStamps.TryGetValue(challengeToken, out var stamp) && stamp == user.SecurityStamp);

    public Task<Guid?> ValidateChallengeTokenAsync(string challengeToken)
    {
        var raw = challengeToken.StartsWith("challenge-", StringComparison.Ordinal)
            ? challengeToken["challenge-".Length..]
            : challengeToken;
        return Task.FromResult(Guid.TryParse(raw, out var id) ? (Guid?)id : null);
    }
}

public sealed class FakeTotpService : ITotpService
{
    public string ValidCode { get; set; } = "654321";

    public TotpSecret CreateSecret(string accountName) => new("SECRETBASE32", "otpauth://totp/x");

    public bool Verify(string secretBase32, string code, DateTimeOffset now) => code == ValidCode;
}

public sealed class InMemoryTwoFactorRepository : ITwoFactorRepository
{
    public readonly Dictionary<Guid, TwoFactorSecret> Secrets = new();
    private readonly List<RecoveryRow> _codes = new();

    /// <summary>Makes two-factor already be on by the time a pending secret would be stored.</summary>
    public bool AlreadyOn { get; set; }

    public Task<bool> UpsertPendingSecretAsync(Guid userId, string secretBase32, CancellationToken ct)
    {
        if (AlreadyOn)
        {
            return Task.FromResult(false);
        }

        Secrets[userId] = new TwoFactorSecret { UserId = userId, Secret = secretBase32, IsConfirmed = false };
        return Task.FromResult(true);
    }

    public Task<TwoFactorSecret?> GetSecretAsync(Guid userId, CancellationToken ct)
        => Task.FromResult(Secrets.TryGetValue(userId, out var s) ? s : null);

    /// <summary>The part of turning two-factor on that lands in these tables.</summary>
    public void Confirm(Guid userId, IReadOnlyList<string> codeHashes)
    {
        if (Secrets.TryGetValue(userId, out var s))
        {
            s.IsConfirmed = true;
        }

        _codes.RemoveAll(c => c.UserId == userId);
        _codes.AddRange(codeHashes.Select(hash => new RecoveryRow { UserId = userId, Hash = hash }));
    }

    /// <summary>Makes the database go away at the point where the secret would be deleted.</summary>
    public bool FailOnDelete { get; set; }

    public Task DeleteSecretAsync(Guid userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FailOnDelete)
        {
            throw new TimeoutException("The database did not answer.");
        }

        Secrets.Remove(userId);
        return Task.CompletedTask;
    }

    /// <summary>For tests to plant codes. The application writes them only as two-factor goes on.</summary>
    public Task AddRecoveryCodesAsync(Guid userId, IReadOnlyList<string> codeHashes, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var hash in codeHashes)
        {
            _codes.Add(new RecoveryRow { UserId = userId, Hash = hash });
        }

        return Task.CompletedTask;
    }

    public Task DeleteRecoveryCodesAsync(Guid userId, CancellationToken ct)
    {
        _codes.RemoveAll(c => c.UserId == userId);
        return Task.CompletedTask;
    }

    private readonly HashSet<(Guid UserId, string Code)> _spent = new();

    public Task<bool> TrySpendAuthenticatorCodeAsync(Guid userId, string code, DateTimeOffset now, CancellationToken ct)
        => Task.FromResult(_spent.Add((userId, code)));

    public Task<bool> ConsumeRecoveryCodeAsync(Guid userId, string codeHash, DateTimeOffset usedAt, CancellationToken ct)
    {
        var row = _codes.FirstOrDefault(c => c.UserId == userId && c.Hash == codeHash && c.UsedAt is null);
        if (row is null)
        {
            return Task.FromResult(false);
        }

        row.UsedAt = usedAt;
        return Task.FromResult(true);
    }

    private sealed class RecoveryRow
    {
        public Guid UserId { get; set; }

        public string Hash { get; set; } = string.Empty;

        public DateTimeOffset? UsedAt { get; set; }
    }
}

/// <summary>
/// Captures what a handler logged, so a swallowed failure can be asserted to
/// have left a trace. The handlers deliberately do not fail an order, an
/// account or a transition when a notification errors; the log is the only
/// thing that distinguishes that from nothing having happened.
/// </summary>
public sealed class RecordingLogger<T> : ILogger<T>
{
    public readonly List<(LogLevel Level, string Message, Exception? Error)> Entries = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
        => Entries.Add((logLevel, formatter(state, exception), exception));
}

/// <summary>
/// The idempotency ledger in a dictionary, with the real one's contract: the claim is atomic, so
/// exactly one concurrent caller is told it owns the key.
///
/// The locking here is not decoration. These tests fire concurrent claims on purpose, and a fake
/// that checked then inserted without holding a lock would pass them by being broken in the same
/// way the code under test must not be.
/// </summary>
public sealed class InMemoryIdempotencyStore : IIdempotencyStore
{
    private readonly Lock _gate = new();

    public readonly Dictionary<string, Row> Rows = new();

    public int Claims { get; private set; }

    public sealed record Row(string RequestHash, string Status, string? Response, string? Error, DateTimeOffset CreatedAt);

    public Task<IdempotencyRecord> TryClaimAsync(string scope, string key, string requestHash, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            Claims++;
            var id = Id(scope, key);

            if (!Rows.TryGetValue(id, out var existing))
            {
                Rows[id] = new Row(requestHash, "in_progress", null, null, now);
                return Task.FromResult(new IdempotencyRecord(IdempotencyClaim.Claimed, null, null));
            }

            if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            {
                return Task.FromResult(new IdempotencyRecord(IdempotencyClaim.PayloadMismatch, null, null));
            }

            return Task.FromResult(existing.Status == "completed"
                ? new IdempotencyRecord(IdempotencyClaim.Replay, existing.Response, existing.Error)
                : new IdempotencyRecord(IdempotencyClaim.InFlight, null, null, existing.CreatedAt));
        }
    }

    public Task<bool> TryTakeOverAsync(string scope, string key, DateTimeOffset claimedAt, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var id = Id(scope, key);
            if (!Rows.TryGetValue(id, out var existing) || existing.Status != "in_progress" || existing.CreatedAt != claimedAt)
            {
                return Task.FromResult(false);
            }

            Rows[id] = existing with { CreatedAt = now };
            return Task.FromResult(true);
        }
    }

    public Task CompleteAsync(string scope, string key, string? response, string? error, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var id = Id(scope, key);
            if (Rows.TryGetValue(id, out var existing) && existing.Status == "in_progress")
            {
                Rows[id] = existing with { Status = "completed", Response = response, Error = error };
            }

            return Task.CompletedTask;
        }
    }

    public Task<int> PurgeExpiredAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        lock (_gate)
        {
            var gone = Rows.Where(r => r.Value.CreatedAt < cutoff).Select(r => r.Key).ToList();
            foreach (var id in gone)
            {
                Rows.Remove(id);
            }

            return Task.FromResult(gone.Count);
        }
    }

    private static string Id(string scope, string key) => scope + "|" + key;
}

/// <summary>
/// Records the nudges checkout sends the reconciler, so a test can assert that an unconfirmed charge
/// does not quietly wait for the next sweep.
/// </summary>
public sealed class FakeReconciliationSignal : IReconciliationSignal
{
    public int Notifications { get; private set; }

    public void Notify() => Notifications++;

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => Task.CompletedTask;
}
