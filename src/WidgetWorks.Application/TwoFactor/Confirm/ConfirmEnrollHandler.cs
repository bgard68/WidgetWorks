using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.TwoFactor.Confirm;

public sealed record ConfirmEnrollCommand(Guid UserId, string Code);

public sealed record ConfirmEnrollResult(IReadOnlyList<string> RecoveryCodes);

public sealed class ConfirmEnrollHandler(
    IUserRepository users,
    ITwoFactorRepository twoFactor,
    ITotpService totp,
    IRecoveryCodes recovery,
    IAuditLog audit,
    TimeProvider clock)
{
    public async Task<Result<ConfirmEnrollResult>> Handle(ConfirmEnrollCommand command, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(command.UserId, ct);
        if (user is null)
        {
            return Result<ConfirmEnrollResult>.Fail("User not found.");
        }

        if (user.TwoFactorEnabled)
        {
            // Nothing is pending, so this would only hand out ten fresh recovery codes, to anyone
            // with a borrowed session who guesses a code here, where guesses are not counted.
            return Result<ConfirmEnrollResult>.Fail(TwoFactorMessages.AlreadyOn);
        }

        var secret = await twoFactor.GetSecretAsync(user.Id, ct);
        if (secret is null)
        {
            return Result<ConfirmEnrollResult>.Fail("No pending 2FA enrollment. Start enrollment first.");
        }

        var now = clock.GetUtcNow();
        if (!totp.Verify(secret.Secret, command.Code ?? string.Empty, now))
        {
            return Result<ConfirmEnrollResult>.Fail("Invalid authenticator code.");
        }

        var codes = recovery.Generate(10);

        // Every session ends, this one included, because none of them has proved the second factor. The
        // caller is not handed a new one: all it has shown is an access token, and turning a stolen
        // fifteen minutes into a fresh fourteen-day session is not something this may do.
        // Conditional on the account being as it was read, so an enrolment overtaken by the owner
        // securing the account does not leave a stranger's authenticator on it.
        //
        // The caller's token still counts here, unlike when turning two-factor off. This is one
        // transaction, so hanging up undoes all of it, and that is the better end: finishing would leave
        // two-factor on with recovery codes that nobody was there to read.
        var hashes = codes.Select(c => c.Hash).ToList();
        if (!await users.TryEnableTwoFactorAsync(user.Id, user.SecurityStamp, Guid.NewGuid(), secret.Secret, hashes, now, ct))
        {
            return Result<ConfirmEnrollResult>.Fail("Your account changed while this was being saved. Sign in again.");
        }

        // Two-factor is on from here, so the trail has to say so whether or not the caller is still there.
        await audit.WriteAsync(user.Id, "2fa.enabled", null, CancellationToken.None);

        return Result<ConfirmEnrollResult>.Success(new ConfirmEnrollResult(codes.Select(c => c.Plain).ToList()));
    }
}
