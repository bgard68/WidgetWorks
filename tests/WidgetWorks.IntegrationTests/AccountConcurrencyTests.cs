using Dapper;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using OtpNet;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.TwoFactor.Confirm;
using WidgetWorks.Application.TwoFactor.Enroll;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Users;
using WidgetWorks.Infrastructure.Persistence;
using WidgetWorks.Infrastructure.Security;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// The account statements under real concurrency. What makes them safe is row locks and re-checked
/// conditions, which only PostgreSQL has, so each of these runs in parallel against it.
/// </summary>
[Collection(PostgresCollection.Name)]
public class AccountConcurrencyTests(PostgresFixture db)
{
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private UserRepository Users => new(db.Connections);

    private RefreshTokenRepository RefreshTokens => new(db.Connections);

    private TwoFactorRepository TwoFactor => new(db.Connections, TimeProvider.System);

    private PasswordResetTokenRepository ResetTokens => new(db.Connections);

    private async Task<User> GivenUser(string? displayName = null, bool twoFactor = false)
    {
        var id = Guid.NewGuid();
        var user = new User
        {
            Id = id,
            Email = $"race-{id:N}@example.com",
            NormalizedEmail = $"RACE-{id:N}@EXAMPLE.COM",
            PasswordHash = "original",
            Role = UserRoles.Customer,
            SecurityStamp = Guid.NewGuid(),
            DisplayName = displayName,
            TwoFactorEnabled = twoFactor,
            CreatedAt = Now,
        };
        await Users.AddAsync(user, CancellationToken.None);
        return user;
    }

    private static RefreshToken TokenFor(Guid userId, Guid? familyId = null) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        TokenHash = Guid.NewGuid().ToString("N"),
        FamilyId = familyId ?? Guid.NewGuid(),
        ExpiresAt = Now.AddDays(14),
        CreatedAt = Now,
    };

    private static Task<T[]> InParallel<T>(int count, Func<int, Task<T>> action)
        => Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() => action(i))));

    private async Task<bool> IsStoredAndActive(RefreshToken token)
        => await RefreshTokens.GetByHashAsync(token.TokenHash, CancellationToken.None) is { RevokedAt: null };

    [Fact]
    public async Task Every_parallel_failure_is_counted()
    {
        var user = await GivenUser();

        await InParallel(20, _ => Users.RecordFailedAccessAsync(user.Id, 100, Now.AddMinutes(15), Now, CancellationToken.None));

        Assert.Equal(20, (await Users.GetByIdAsync(user.Id, CancellationToken.None))!.FailedAccessCount);
    }

    [Fact]
    public async Task Exactly_one_parallel_failure_locks_the_account_and_the_rest_are_told_it_is_locked()
    {
        var user = await GivenUser();

        var outcomes = await InParallel(20, _ =>
            Users.RecordFailedAccessAsync(user.Id, 5, Now.AddMinutes(15), Now, CancellationToken.None));

        Assert.Equal(4, outcomes.Count(o => o == FailedAccess.Counted));
        Assert.Equal(1, outcomes.Count(o => o == FailedAccess.LockedNow));
        Assert.Equal(15, outcomes.Count(o => o == FailedAccess.AlreadyLocked));

        // A success that comes in now must not lift it, and one after it runs out must.
        Assert.False(await Users.TryClearFailedAccessAsync(user.Id, Now.AddMinutes(14), CancellationToken.None));
        Assert.True((await Users.GetByIdAsync(user.Id, CancellationToken.None))!.IsLockedOut(Now));
        Assert.True(await Users.TryClearFailedAccessAsync(user.Id, Now.AddMinutes(15), CancellationToken.None));
        Assert.Null((await Users.GetByIdAsync(user.Id, CancellationToken.None))!.LockedUntil);
    }

    [Fact]
    public async Task A_password_change_against_an_account_secured_since_changes_nothing()
    {
        var user = await GivenUser();
        var session = TokenFor(user.Id);
        await Users.SecureAsync(user.Id, Guid.NewGuid(), Now, CancellationToken.None);
        await RefreshTokens.AddAsync(session, CancellationToken.None);

        Assert.False(await Users.TryChangePasswordAsync(
            user.Id, "thief", user.SecurityStamp, Guid.NewGuid(), Now, CancellationToken.None));

        Assert.Equal("original", (await Users.GetByIdAsync(user.Id, CancellationToken.None))!.PasswordHash);
        Assert.True(await IsStoredAndActive(session));   // not signed out by a change that did not happen
    }

    public static TheoryData<string> WaysToEndEverySession() => ["change", "reset", "secure", "end", "google", "2fa on", "2fa off"];

    [Theory]
    [MemberData(nameof(WaysToEndEverySession))]
    public async Task No_session_survives_securing_an_account_however_the_two_overlap(string how)
    {
        for (var round = 0; round < 25; round++)
        {
            var user = await GivenUser(twoFactor: how == "2fa off");
            await TwoFactor.UpsertPendingSecretAsync(user.Id, "PENDING", CancellationToken.None);   // for "2fa on"
            var stolen = TokenFor(user.Id);
            await RefreshTokens.AddAsync(stolen, user.SecurityStamp, CancellationToken.None);
            var rotated = TokenFor(user.Id, stolen.FamilyId);
            var freshSignIn = TokenFor(user.Id);
            var stamp = Guid.NewGuid();

            // Together: the thief refreshes, the thief signs in on the strength of the account as it
            // was a moment ago, and the owner locks everyone out. Any order may win.
            await Task.WhenAll(
                Task.Run(() => RefreshTokens.TryRotateAsync(stolen.Id, rotated, CancellationToken.None)),
                Task.Run(() => RefreshTokens.AddAsync(freshSignIn, user.SecurityStamp, CancellationToken.None)),
                Task.Run(() => how switch
                {
                    "change" => Users.TryChangePasswordAsync(user.Id, "new", user.SecurityStamp, stamp, Now, CancellationToken.None),
                    "reset" => Users.ResetPasswordAsync(user.Id, "new", stamp, Now, CancellationToken.None),
                    "2fa on" => Users.TryEnableTwoFactorAsync(user.Id, user.SecurityStamp, stamp, "PENDING", ["rc:one"], Now, CancellationToken.None),
                    "2fa off" => Users.DisableTwoFactorAsync(user.Id, stamp, Now, CancellationToken.None),
                    "secure" => Users.SecureAsync(user.Id, stamp, Now, CancellationToken.None),
                    "end" => Users.EndSessionsAsync(user.Id, stamp, Now, CancellationToken.None),
                    _ => Users.LinkGoogleAsync(user.Id, $"sub-{user.Id:N}", null, stamp, Now, CancellationToken.None),
                }));

            Assert.False(await IsStoredAndActive(stolen));
            Assert.False(await IsStoredAndActive(rotated));
            Assert.False(await IsStoredAndActive(freshSignIn));
            Assert.Equal(stamp, await Users.GetSecurityStampAsync(user.Id, CancellationToken.None));
        }
    }

    [Fact]
    public async Task One_refresh_token_rotates_once_however_many_use_it_at_once()
    {
        var user = await GivenUser();
        var original = TokenFor(user.Id);
        await RefreshTokens.AddAsync(original, user.SecurityStamp, CancellationToken.None);
        var replacements = Enumerable.Range(0, 10).Select(_ => TokenFor(user.Id, original.FamilyId)).ToList();

        var won = await InParallel(10, i => RefreshTokens.TryRotateAsync(original.Id, replacements[i], CancellationToken.None));

        Assert.Equal(1, won.Count(w => w));
        var winner = replacements[Array.IndexOf(won, true)];
        Assert.Equal(winner.Id, (await RefreshTokens.GetByHashAsync(original.TokenHash, CancellationToken.None))!.ReplacedBy);
        foreach (var replacement in replacements)
        {
            Assert.Equal(replacement == winner, await IsStoredAndActive(replacement));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revoking_catches_a_token_that_is_being_rotated_at_that_moment(bool wholeUser)
    {
        for (var round = 0; round < 25; round++)
        {
            var user = await GivenUser();
            var original = TokenFor(user.Id);
            await RefreshTokens.AddAsync(original, user.SecurityStamp, CancellationToken.None);
            var replacement = TokenFor(user.Id, original.FamilyId);

            await Task.WhenAll(
                Task.Run(() => RefreshTokens.TryRotateAsync(original.Id, replacement, CancellationToken.None)),
                Task.Run(() => wholeUser
                    ? RefreshTokens.RevokeAllForUserAsync(user.Id, Now, CancellationToken.None)
                    : RefreshTokens.RevokeFamilyAsync(original.FamilyId, Now, CancellationToken.None)));

            Assert.False(await IsStoredAndActive(replacement));
        }
    }

    [Fact]
    public async Task A_reset_link_is_spent_once_however_many_use_it_at_once_and_never_after_it_expires()
    {
        var user = await GivenUser();
        var link = new PasswordResetToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = Now.AddMinutes(30),
            CreatedAt = Now,
        };
        await ResetTokens.AddAsync(link, CancellationToken.None);

        Assert.False(await ResetTokens.MarkUsedAsync(link.Id, Now.AddMinutes(30), CancellationToken.None));
        var spent = await InParallel(10, _ => ResetTokens.MarkUsedAsync(link.Id, Now, CancellationToken.None));

        Assert.Equal(1, spent.Count(s => s));
    }

    [Fact]
    public async Task Two_google_accounts_arriving_together_link_only_one()
    {
        var user = await GivenUser();

        var linked = await InParallel(6, i => Users.LinkGoogleAsync(
            user.Id, $"sub-{i}-{user.Id:N}", null, Guid.NewGuid(), Now, CancellationToken.None));

        var winner = Assert.Single(Enumerable.Range(0, 6), i => linked[i]);
        Assert.Equal($"sub-{winner}-{user.Id:N}", (await Users.GetByIdAsync(user.Id, CancellationToken.None))!.GoogleSub);
    }

    [Theory]
    [InlineData(null, "From Google")]
    [InlineData("Jay", "Jay")]
    public async Task Linking_google_names_only_someone_who_has_no_name(string? before, string after)
    {
        var user = await GivenUser(before);

        await Users.LinkGoogleAsync(user.Id, $"sub-{user.Id:N}", "From Google", Guid.NewGuid(), Now, CancellationToken.None);

        var stored = await Users.GetByIdAsync(user.Id, CancellationToken.None);
        Assert.Equal(after, stored!.DisplayName);
        Assert.Null(stored.PasswordHash);
    }

    /// <summary>
    /// The real check, held until both confirmations have read the account, so that neither can finish
    /// before the other has begun. <paramref name="headStart"/> is how long this one then lets the other
    /// run ahead.
    /// </summary>
    private sealed class MeetingTotp(Barrier bothHaveRead, TimeSpan headStart) : ITotpService
    {
        private readonly TotpService _real = new();

        public TotpSecret CreateSecret(string accountName) => _real.CreateSecret(accountName);

        public bool Verify(string secretBase32, string code, DateTimeOffset now)
        {
            Assert.True(bothHaveRead.SignalAndWait(TimeSpan.FromSeconds(30)), "The other confirmation never arrived.");
            Thread.Sleep(headStart);
            return _real.Verify(secretBase32, code, now);
        }
    }

    [Fact]
    public async Task Every_recovery_code_handed_out_works_when_two_confirmations_arrive_together()
    {
        var clock = new FakeTimeProvider(Now);
        for (var round = 0; round < 25; round++)
        {
            var user = await GivenUser();
            var secret = new TotpService().CreateSecret(user.Email).SecretBase32;
            await TwoFactor.UpsertPendingSecretAsync(user.Id, secret, CancellationToken.None);
            var code = new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp(Now.UtcDateTime);
            using var bothHaveRead = new Barrier(2);

            // Every other round the second one writes only once the first has finished, which is when it
            // would throw away codes that are already on somebody's screen.
            var headStart = TimeSpan.FromMilliseconds(round % 2 == 0 ? 50 : 0);

            var results = await InParallel(2, i => new ConfirmEnrollHandler(
                    Users, TwoFactor, new MeetingTotp(bothHaveRead, i * headStart), new RecoveryCodeService(),
                    new AuditLog(db.Connections, clock), clock)
                .Handle(new ConfirmEnrollCommand(user.Id, code), CancellationToken.None));

            var winner = Assert.Single(results, r => r.IsSuccess);
            var loser = Assert.Single(results, r => !r.IsSuccess);
            Assert.Equal("Your account changed while this was being saved. Sign in again.", loser.Error);

            foreach (var plain in winner.Value!.RecoveryCodes)
            {
                Assert.True(
                    await TwoFactor.ConsumeRecoveryCodeAsync(
                        user.Id, new RecoveryCodeService().Hash(plain), Now, CancellationToken.None),
                    "A recovery code that was handed out does not work.");
            }

            Assert.Equal(10, winner.Value.RecoveryCodes.Count);
            Assert.Equal(10, await StoredRecoveryCodes(user.Id));   // the loser left none of its own behind
            Assert.True((await Users.GetByIdAsync(user.Id, CancellationToken.None))!.TwoFactorEnabled);
            Assert.True((await TwoFactor.GetSecretAsync(user.Id, CancellationToken.None))!.IsConfirmed);
        }
    }

    [Theory]
    [InlineData("overtaken")]
    [InlineData("interrupted")]
    public async Task Turning_two_factor_on_changes_everything_or_nothing(string how)
    {
        var user = await GivenUser();
        var session = TokenFor(user.Id);
        await TwoFactor.UpsertPendingSecretAsync(user.Id, "PENDING", CancellationToken.None);
        await Users.TryEnableTwoFactorAsync(user.Id, user.SecurityStamp, user.SecurityStamp, "PENDING", ["rc:earlier"], Now, CancellationToken.None);
        await Users.DisableTwoFactorAsync(user.Id, user.SecurityStamp, Now, CancellationToken.None);
        await TwoFactor.UpsertPendingSecretAsync(user.Id, "PENDING", CancellationToken.None);
        await RefreshTokens.AddAsync(session, CancellationToken.None);

        if (how == "overtaken")
        {
            Assert.False(await Users.TryEnableTwoFactorAsync(
                user.Id, Guid.NewGuid(), Guid.NewGuid(), "PENDING", ["rc:new"], Now, CancellationToken.None));
        }
        else
        {
            // The column refuses a null, so this fails at the very last statement, after all the others ran.
            await Assert.ThrowsAsync<PostgresException>(() => Users.TryEnableTwoFactorAsync(
                user.Id, user.SecurityStamp, Guid.NewGuid(), "PENDING", ["rc:new", null!], Now, CancellationToken.None));
        }

        var stored = await Users.GetByIdAsync(user.Id, CancellationToken.None);
        Assert.False(stored!.TwoFactorEnabled);
        Assert.Equal(user.SecurityStamp, stored.SecurityStamp);
        Assert.False((await TwoFactor.GetSecretAsync(user.Id, CancellationToken.None))!.IsConfirmed);
        Assert.True(await IsStoredAndActive(session));
        Assert.Equal(1, await StoredRecoveryCodes(user.Id));
        Assert.True(await TwoFactor.ConsumeRecoveryCodeAsync(user.Id, "rc:earlier", Now, CancellationToken.None));
    }

    [Fact]
    public async Task A_secret_replaced_while_its_code_was_being_confirmed_is_not_confirmed()
    {
        var clock = new FakeTimeProvider(Now);
        var user = await GivenUser();
        var verified = new TotpService().CreateSecret(user.Email).SecretBase32;
        await TwoFactor.UpsertPendingSecretAsync(user.Id, verified, CancellationToken.None);
        var code = new Totp(Base32Encoding.ToBytes(verified)).ComputeTotp(Now.UtcDateTime);

        // An enrolment in progress: it has the user row, only locked and not changed, so nothing about
        // that row tells the waiting confirmation that something happened.
        await using var enrolling = new NpgsqlConnection(db.ConnectionString);
        await enrolling.OpenAsync();
        await using var held = await enrolling.BeginTransactionAsync();
        await enrolling.ExecuteAsync("select id from users where id = @Id for no key update", new { user.Id }, held);

        var confirming = Task.Run(() => new ConfirmEnrollHandler(
                Users, TwoFactor, new TotpService(), new RecoveryCodeService(), new AuditLog(db.Connections, clock), clock)
            .Handle(new ConfirmEnrollCommand(user.Id, code), CancellationToken.None));
        await WaitUntilBlockedByAsync(enrolling, confirming);

        var replacement = new TotpService().CreateSecret(user.Email).SecretBase32;
        await enrolling.ExecuteAsync(
            "update two_factor_secrets set secret = @replacement where user_id = @Id", new { user.Id, replacement }, held);
        await held.CommitAsync();

        var result = await confirming;
        Assert.False(result.IsSuccess, "Two-factor went on with a secret nobody had shown a code for.");
        Assert.Equal("Your account changed while this was being saved. Sign in again.", result.Error);

        var stored = await Users.GetByIdAsync(user.Id, CancellationToken.None);
        Assert.False(stored!.TwoFactorEnabled);
        Assert.Equal(user.SecurityStamp, stored.SecurityStamp);
        Assert.Equal(0, await StoredRecoveryCodes(user.Id));
        var secret = await TwoFactor.GetSecretAsync(user.Id, CancellationToken.None);
        Assert.False(secret!.IsConfirmed);
        Assert.True(secret.Secret == replacement, "The enrolment that came first lost its secret.");
    }

    [Fact]
    public async Task Enrolling_again_cannot_replace_a_secret_that_is_being_confirmed()
    {
        var user = await GivenUser();
        var verified = new TotpService().CreateSecret(user.Email).SecretBase32;
        await TwoFactor.UpsertPendingSecretAsync(user.Id, verified, CancellationToken.None);

        // A confirmation that has turned two-factor on and not committed yet, so the enrolment still
        // reads it as off.
        await using var confirming = new NpgsqlConnection(db.ConnectionString);
        await confirming.OpenAsync();
        await using var held = await confirming.BeginTransactionAsync();
        await confirming.ExecuteAsync("update users set two_factor_enabled = true where id = @Id", new { user.Id }, held);

        var enrolling = Task.Run(() => new EnrollHandler(Users, TwoFactor, new TotpService())
            .Handle(new EnrollCommand(user.Id), CancellationToken.None));
        await WaitUntilBlockedByAsync(confirming, enrolling);

        await confirming.ExecuteAsync("update two_factor_secrets set is_confirmed = true where user_id = @Id", new { user.Id }, held);
        await held.CommitAsync();

        var result = await enrolling;
        Assert.False(result.IsSuccess, "The secret was replaced on an account that has two-factor on.");
        Assert.Equal("Two-factor authentication is already on. Turn it off before setting it up again.", result.Error);
        var secret = await TwoFactor.GetSecretAsync(user.Id, CancellationToken.None);
        Assert.True(secret!.IsConfirmed);
        Assert.True(secret.Secret == verified, "The confirmed secret was replaced.");
    }

    /// <summary>
    /// Returns once something waits for a lock <paramref name="holder"/> has, or <paramref name="waiter"/>
    /// has finished without needing it, which the assertions after it then judge.
    /// </summary>
    private async Task WaitUntilBlockedByAsync(NpgsqlConnection holder, Task waiter)
    {
        await using var observer = new NpgsqlConnection(db.ConnectionString);
        for (var attempt = 0; attempt < 600 && !waiter.IsCompleted; attempt++)
        {
            if (await observer.ExecuteScalarAsync<bool>(
                "select exists (select 1 from pg_stat_activity where @holder = any(pg_blocking_pids(pid)))",
                new { holder = holder.ProcessID }))
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.True(waiter.IsCompleted, "It neither finished nor waited for the held row.");
    }

    private async Task<int> StoredRecoveryCodes(Guid userId)
    {
        using var connection = await db.Connections.OpenAsync(CancellationToken.None);
        return await connection.ExecuteScalarAsync<int>(
            "select count(*)::int from recovery_codes where user_id = @userId", new { userId });
    }

    [Fact]
    public async Task An_authenticator_code_is_spent_once_and_never_doubles_as_a_recovery_code()
    {
        var user = await GivenUser();
        var other = await GivenUser();

        var spent = await InParallel(10, _ => TwoFactor.TrySpendAuthenticatorCodeAsync(user.Id, "123456", Now, CancellationToken.None));

        Assert.Equal(1, spent.Count(s => s));
        Assert.False(await TwoFactor.ConsumeRecoveryCodeAsync(user.Id, "totp:123456", Now, CancellationToken.None));

        // Someone else's identical code is their own, and the same digits work again once the
        // ninety seconds they were valid for are well past.
        Assert.True(await TwoFactor.TrySpendAuthenticatorCodeAsync(other.Id, "123456", Now, CancellationToken.None));
        Assert.True(await TwoFactor.TrySpendAuthenticatorCodeAsync(user.Id, "123456", Now.AddMinutes(6), CancellationToken.None));
    }
}
