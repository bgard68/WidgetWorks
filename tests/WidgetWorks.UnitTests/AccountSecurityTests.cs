using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Auth;
using WidgetWorks.Application.Auth.Login;
using WidgetWorks.Application.Security.SecureAccount;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Users;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

public class AccountSecurityTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Account_locks_after_max_failed_attempts_then_unlocks_after_window()
    {
        var clock = new FakeTimeProvider(Start);
        var users = new InMemoryUserRepository();
        var refresh = new InMemoryRefreshTokenRepository();
        var hasher = new FakePasswordHasher();
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = "a@b.com",
            NormalizedEmail = "A@B.COM",
            PasswordHash = hasher.Hash("correct-horse"),
            SecurityStamp = Guid.NewGuid(),
        };
        users.Store[user.Id] = user;

        var options = new AccountSecurityOptions { MaxFailedAttempts = 3, LockoutMinutes = 15 };
        var handler = new LoginHandler(users, Sessions.Over(refresh), hasher, new StubTokenService(), new RecordingAuditLog(), options, clock);

        for (var i = 0; i < 3; i++)
        {
            var bad = await handler.Handle(new LoginCommand("a@b.com", "wrong"), CancellationToken.None);
            Assert.True(bad.IsFailure);
        }

        // Locked: even the correct password is refused now.
        var locked = await handler.Handle(new LoginCommand("a@b.com", "correct-horse"), CancellationToken.None);
        Assert.True(locked.IsFailure);
        Assert.True(user.IsLockedOut(clock.GetUtcNow()));

        // Advance past the lockout window -> login succeeds.
        clock.Advance(TimeSpan.FromMinutes(15));
        var ok = await handler.Handle(new LoginCommand("a@b.com", "correct-horse"), CancellationToken.None);
        Assert.True(ok.IsSuccess);
    }

    [Theory]
    [InlineData("nobody@b.com")]        // no account
    [InlineData("google-only@b.com")]   // an account with no password
    [InlineData("a@b.com")]             // an account with one
    public async Task A_refused_sign_in_costs_one_slow_hash_whatever_the_address(string email)
    {
        var users = new InMemoryUserRepository();
        foreach (var (address, hash) in new[] { ("a@b.com", "hash:correct-horse"), ("google-only@b.com", null) })
        {
            var user = new User { Id = Guid.NewGuid(), Email = address, NormalizedEmail = address.ToUpperInvariant(), PasswordHash = hash };
            users.Store[user.Id] = user;
        }

        var hasher = new CountingPasswordHasher();
        var handler = new LoginHandler(
            users, Sessions.Over(new InMemoryRefreshTokenRepository()), hasher, new StubTokenService(),
            new RecordingAuditLog(), new AccountSecurityOptions(), new FakeTimeProvider(Start));

        var result = await handler.Handle(new LoginCommand(email, "wrong"), CancellationToken.None);

        // Asserted as work done rather than time taken, which a busy machine would make a coin toss.
        // The hash is nearly all of the time, so skipping it is what told addresses apart.
        Assert.Equal("Invalid email or password.", result.Error);
        Assert.Equal(1, hasher.Calls);
    }

    private sealed class CountingPasswordHasher : IPasswordHasher
    {
        private readonly FakePasswordHasher _inner = new();

        public int Calls { get; private set; }

        public string Hash(string password)
        {
            Calls++;
            return _inner.Hash(password);
        }

        public bool Verify(string password, string hash)
        {
            Calls++;
            return _inner.Verify(password, hash);
        }
    }

    [Fact]
    public async Task SecureAccount_rotates_stamp_and_revokes_all_refresh_tokens()
    {
        var clock = new FakeTimeProvider(Start);
        var users = new InMemoryUserRepository();
        var refresh = new InMemoryRefreshTokenRepository();
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = "a@b.com",
            NormalizedEmail = "A@B.COM",
            SecurityStamp = Guid.NewGuid(),
        };
        users.Store[user.Id] = user;
        var originalStamp = user.SecurityStamp;

        refresh.Tokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            TokenHash = "h1",
            FamilyId = Guid.NewGuid(),
            ExpiresAt = clock.GetUtcNow().AddDays(1),
            CreatedAt = clock.GetUtcNow(),
        });

        var handler = new SecureAccountHandler(users, refresh, new RecordingAuditLog(), clock);
        var result = await handler.Handle(new SecureAccountCommand(user.Id), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.NotEqual(originalStamp, users.Store[user.Id].SecurityStamp);   // stamp rotated -> access tokens invalid
        Assert.All(refresh.Tokens, t => Assert.NotNull(t.RevokedAt));          // every refresh token revoked
    }

    [Fact]
    public async Task SecureAccount_for_an_unknown_user_fails()
    {
        var handler = new SecureAccountHandler(
            new InMemoryUserRepository(), new InMemoryRefreshTokenRepository(), new RecordingAuditLog(), new FakeTimeProvider(Start));

        var result = await handler.Handle(new SecureAccountCommand(Guid.NewGuid()), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal("User not found.", result.Error);
    }
}
