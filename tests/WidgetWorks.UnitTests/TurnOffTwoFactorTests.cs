using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Auth;
using WidgetWorks.Application.TwoFactor.Disable;
using WidgetWorks.Application.TwoFactor.TurnOff;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Users;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// Turning two-factor off from inside a session. Being signed in is not enough: the second factor has
/// to be proved, under the same rules as signing in with it.
/// </summary>
public class TurnOffTwoFactorTests
{
    private static readonly DateTimeOffset Now = new(2026, 4, 1, 9, 30, 0, TimeSpan.Zero);

    private const string RecoveryCode = "code-1";

    private sealed class Ctx
    {
        public FakeTimeProvider Clock { get; } = new(Now);

        public InMemoryUserRepository Users { get; } = new();

        public InMemoryTwoFactorRepository TwoFactor { get; } = new();

        public FakeTotpService Totp { get; } = new();

        public RecordingAuditLog Audit { get; } = new();

        public required User User { get; init; }

        public Guid StampBefore { get; init; }

        public DisableTwoFactorHandler Disable => new(Users, TwoFactor, Audit, Clock);

        public Task<WidgetWorks.Domain.Common.Result> TurnOffAsync(string? code = null, string? recoveryCode = null)
            => new TurnOffTwoFactorHandler(
                    Users, TwoFactor, Totp, new PlainRecoveryCodes(), Audit,
                    new AccountSecurityOptions { MaxFailedAttempts = 3, LockoutMinutes = 15 }, Disable, Clock)
                .Handle(new TurnOffTwoFactorCommand(User.Id, code, recoveryCode), CancellationToken.None);

        public void AssertStillOn()
        {
            Assert.True(User.TwoFactorEnabled);
            Assert.True(TwoFactor.Secrets.ContainsKey(User.Id));
            Assert.Equal(StampBefore, User.SecurityStamp);
            Assert.DoesNotContain("2fa.disabled", Audit.Actions);
        }

        public void AssertTurnedOff()
        {
            Assert.False(User.TwoFactorEnabled);
            Assert.Empty(TwoFactor.Secrets);
            Assert.NotEqual(StampBefore, User.SecurityStamp);
            Assert.Contains("2fa.disabled", Audit.Actions);
        }
    }

    private static async Task<Ctx> SetupAsync(bool twoFactorEnabled = true)
    {
        var stamp = Guid.NewGuid();
        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = "jane@example.com",
            NormalizedEmail = "JANE@EXAMPLE.COM",
            Role = UserRoles.Customer,
            SecurityStamp = stamp,
            TwoFactorEnabled = twoFactorEnabled,
        };
        var c = new Ctx { User = user, StampBefore = stamp };
        c.Users.Store[user.Id] = user;
        if (twoFactorEnabled)
        {
            c.TwoFactor.Secrets[user.Id] = new TwoFactorSecret { UserId = user.Id, Secret = "SECRET", IsConfirmed = true };
            await c.TwoFactor.AddRecoveryCodesAsync(
                user.Id, [new PlainRecoveryCodes().Hash(RecoveryCode)], Now, CancellationToken.None);
        }

        return c;
    }

    [Fact]
    public async Task An_unknown_user_is_refused()
    {
        var c = await SetupAsync();
        c.Users.Store.Clear();

        Assert.Equal("User not found.", (await c.TurnOffAsync(c.Totp.ValidCode)).Error);
    }

    [Fact]
    public async Task A_current_authenticator_code_turns_it_off()
    {
        var c = await SetupAsync();

        Assert.True((await c.TurnOffAsync(c.Totp.ValidCode)).IsSuccess);

        c.AssertTurnedOff();
    }

    [Fact]
    public async Task An_interruption_never_leaves_it_on_with_no_code_that_works()
    {
        var c = await SetupAsync();
        c.TwoFactor.FailOnDelete = true;

        await Assert.ThrowsAsync<TimeoutException>(() => c.TurnOffAsync(c.Totp.ValidCode));

        Assert.False(c.User.TwoFactorEnabled);
        Assert.Contains("2fa.disabled", c.Audit.Actions);
    }

    [Fact]
    public async Task A_caller_who_hangs_up_does_not_stop_it_half_way()
    {
        var c = await SetupAsync();
        using var gone = new CancellationTokenSource();
        await gone.CancelAsync();

        Assert.True((await c.Disable.Handle(new DisableTwoFactorCommand(c.User.Id), gone.Token)).IsSuccess);

        c.AssertTurnedOff();
    }

    [Theory]
    [InlineData(RecoveryCode)]
    [InlineData("  CODE-1 ")]
    public async Task An_unused_recovery_code_turns_it_off(string entered)
    {
        var c = await SetupAsync();

        Assert.True((await c.TurnOffAsync(recoveryCode: entered)).IsSuccess);

        c.AssertTurnedOff();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task No_code_is_refused_with_what_is_needed_and_counted(string? nothing)
    {
        var c = await SetupAsync();

        var result = await c.TurnOffAsync(nothing, nothing);

        Assert.StartsWith("Enter a code from your authenticator app", result.Error);
        Assert.Equal(1, c.User.FailedAccessCount);
        Assert.Contains("2fa.disable_refused", c.Audit.Actions);
        c.AssertStillOn();
    }

    [Theory]
    [InlineData("000000", null, "Invalid authenticator code.")]
    [InlineData(null, "never-issued", "Invalid recovery code.")]
    public async Task A_wrong_code_is_refused_and_counted(string? code, string? recoveryCode, string error)
    {
        var c = await SetupAsync();

        var result = await c.TurnOffAsync(code, recoveryCode);

        Assert.Equal(error, result.Error);
        Assert.Equal(1, c.User.FailedAccessCount);
        Assert.Contains("2fa.disable_refused", c.Audit.Actions);
        c.AssertStillOn();
    }

    [Fact]
    public async Task An_authenticator_code_that_was_already_used_is_refused()
    {
        var c = await SetupAsync();
        await c.TwoFactor.TrySpendAuthenticatorCodeAsync(c.User.Id, c.Totp.ValidCode, Now, CancellationToken.None);

        Assert.Equal("Invalid authenticator code.", (await c.TurnOffAsync(c.Totp.ValidCode)).Error);

        c.AssertStillOn();
    }

    [Fact]
    public async Task A_recovery_code_that_was_already_used_is_refused()
    {
        var c = await SetupAsync();
        await c.TwoFactor.ConsumeRecoveryCodeAsync(
            c.User.Id, new PlainRecoveryCodes().Hash(RecoveryCode), Now, CancellationToken.None);

        Assert.Equal("Invalid recovery code.", (await c.TurnOffAsync(recoveryCode: RecoveryCode)).Error);

        c.AssertStillOn();
    }

    [Fact]
    public async Task Enough_wrong_codes_lock_the_account_and_a_right_one_is_then_refused_unspent()
    {
        var c = await SetupAsync();
        for (var i = 0; i < 3; i++)
        {
            await c.TurnOffAsync("000000");
        }

        Assert.True(c.User.IsLockedOut(Now));
        Assert.Contains("login.lockout", c.Audit.Actions);

        const string locked = "Account is temporarily locked. Try again later.";
        Assert.Equal(locked, (await c.TurnOffAsync(c.Totp.ValidCode)).Error);
        Assert.Equal(locked, (await c.TurnOffAsync(recoveryCode: RecoveryCode)).Error);
        c.AssertStillOn();

        // The recovery code was not used up by being refused.
        c.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.True((await c.TurnOffAsync(recoveryCode: RecoveryCode)).IsSuccess);
        c.AssertTurnedOff();
    }

    [Fact]
    public async Task A_right_code_is_refused_when_the_account_was_locked_while_it_was_being_checked()
    {
        var c = await SetupAsync();

        // The fake hands out the stored object itself, so the lock has to land during the code check.
        c.Totp.ValidCode = "654321";
        var locking = new LockingTotp(() => c.User.LockedUntil = Now.AddMinutes(15));
        var handler = new TurnOffTwoFactorHandler(
            c.Users, c.TwoFactor, locking, new PlainRecoveryCodes(), c.Audit, new AccountSecurityOptions(), c.Disable, c.Clock);

        var result = await handler.Handle(new TurnOffTwoFactorCommand(c.User.Id, "654321"), CancellationToken.None);

        Assert.Equal("Account is temporarily locked. Try again later.", result.Error);
        c.AssertStillOn();
    }

    [Fact]
    public async Task When_it_is_not_on_no_code_is_needed_and_nobody_is_signed_out()
    {
        var c = await SetupAsync(twoFactorEnabled: false);

        Assert.True((await c.TurnOffAsync()).IsSuccess);

        Assert.Equal(c.StampBefore, c.User.SecurityStamp);
        Assert.Equal(0, c.User.FailedAccessCount);
    }

    // ---- the administrator's reset -------------------------------------------------------

    [Fact]
    public async Task An_administrator_resets_somebody_elses_without_a_code_and_is_named_for_it()
    {
        var c = await SetupAsync();
        var admin = Guid.NewGuid();

        Assert.True((await c.Disable.Handle(new DisableTwoFactorCommand(c.User.Id, admin), CancellationToken.None)).IsSuccess);

        Assert.False(c.User.TwoFactorEnabled);
        var entry = Assert.Single(c.Audit.Entries);
        Assert.Equal("2fa.reset_by_admin", entry.Action);
        Assert.Contains(admin.ToString(), entry.Detail);
    }

    [Fact]
    public async Task An_administrator_cannot_use_the_reset_on_their_own_account()
    {
        var c = await SetupAsync();

        var result = await c.Disable.Handle(new DisableTwoFactorCommand(c.User.Id, c.User.Id), CancellationToken.None);

        Assert.StartsWith("This reset is for other people's accounts.", result.Error);
        c.AssertStillOn();
    }

    [Fact]
    public async Task A_sign_in_everyone_has_cannot_reset_somebody_elses()
    {
        var c = await SetupAsync();

        var result = await c.Disable.Handle(
            new DisableTwoFactorCommand(c.User.Id, Guid.NewGuid(), ActorIsPublished: true), CancellationToken.None);

        Assert.StartsWith("Everyone can use the demo's administrator sign-in", result.Error);
        c.AssertStillOn();
    }

    [Fact]
    public async Task A_sign_in_everyone_has_cannot_disturb_somebody_who_is_turning_it_on()
    {
        var c = await SetupAsync(twoFactorEnabled: false);
        c.TwoFactor.Secrets[c.User.Id] = new TwoFactorSecret { UserId = c.User.Id, Secret = "SECRET" };
        await c.TwoFactor.AddRecoveryCodesAsync(c.User.Id, ["rc:code"], Now, CancellationToken.None);

        Assert.True((await c.Disable.Handle(
            new DisableTwoFactorCommand(c.User.Id, Guid.NewGuid(), ActorIsPublished: true), CancellationToken.None)).IsSuccess);

        Assert.True(c.TwoFactor.Secrets.ContainsKey(c.User.Id));
        Assert.True(await c.TwoFactor.ConsumeRecoveryCodeAsync(c.User.Id, "rc:code", Now, CancellationToken.None));
        Assert.Equal(c.StampBefore, c.User.SecurityStamp);
        Assert.Contains("2fa.reset_by_admin", c.Audit.Actions);
    }

    private sealed class PlainRecoveryCodes : IRecoveryCodes
    {
        public IReadOnlyList<RecoveryCode> Generate(int count) => throw new NotSupportedException();

        public string Hash(string code) => "rc:" + code;
    }

    /// <summary>Accepts any code, after doing something to the account.</summary>
    private sealed class LockingTotp(Action before) : ITotpService
    {
        public TotpSecret CreateSecret(string accountName) => throw new NotSupportedException();

        public bool Verify(string secretBase32, string code, DateTimeOffset now)
        {
            before();
            return true;
        }
    }
}
