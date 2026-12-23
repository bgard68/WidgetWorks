using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.TwoFactor.Enroll;

public sealed record EnrollCommand(Guid UserId);

public sealed record EnrollResult(string SecretBase32, string OtpAuthUri);

public sealed class EnrollHandler(
    IUserRepository users,
    ITwoFactorRepository twoFactor,
    ITotpService totp)
{
    public async Task<Result<EnrollResult>> Handle(EnrollCommand command, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(command.UserId, ct);
        if (user is null)
        {
            return Result<EnrollResult>.Fail("User not found.");
        }

        // Refused before a secret is minted, so nothing half-enrolled is left behind.
        if (user.IsProtectedAdmin)
        {
            return Result<EnrollResult>.Fail(
                "Two-factor authentication cannot be enabled on a shared demo account. " +
                "Register your own account to try it.");
        }

        // There is one secret per account, so starting again overwrites it: the owner's authenticator
        // would stop working at once, on the word of whoever holds a session.
        if (user.TwoFactorEnabled)
        {
            return Result<EnrollResult>.Fail(TwoFactorMessages.AlreadyOn);
        }

        var secret = totp.CreateSecret(user.Email);
        if (!await twoFactor.UpsertPendingSecretAsync(user.Id, secret.SecretBase32, ct))
        {
            // It went on between the check above and the write.
            return Result<EnrollResult>.Fail(TwoFactorMessages.AlreadyOn);
        }

        return Result<EnrollResult>.Success(new EnrollResult(secret.SecretBase32, secret.OtpAuthUri));
    }
}
