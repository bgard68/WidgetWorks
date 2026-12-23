using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.TwoFactor.Disable;

/// <summary>
/// <paramref name="ActorId"/> is the administrator resetting it for a customer who lost their
/// authenticator, and the trail records both. Null when the account holder turned their own off.
/// <paramref name="ActorIsPublished"/> says that the administrator is a sign-in the demo publishes.
/// </summary>
public sealed record DisableTwoFactorCommand(Guid UserId, Guid? ActorId = null, bool ActorIsPublished = false);

/// <summary>
/// Removes an account's second factor. It asks for no code, so it is not what a signed-in person's own
/// request may reach: that goes through <see cref="TurnOff.TurnOffTwoFactorHandler"/>, which checks one
/// and then calls this.
/// </summary>
public sealed class DisableTwoFactorHandler(
    IUserRepository users,
    ITwoFactorRepository twoFactor,
    IAuditLog audit,
    TimeProvider clock)
{
    public async Task<Result> Handle(DisableTwoFactorCommand command, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(command.UserId, ct);
        if (user is null)
        {
            return Result.Fail("User not found.");
        }

        if (command.ActorId == user.Id && user.TwoFactorEnabled)
        {
            // The reset is for somebody else. Pointed at yourself it would be a way round the code.
            return Result.Fail(TwoFactorMessages.ResetIsForOthers);
        }

        if (command.ActorIsPublished)
        {
            if (user.TwoFactorEnabled)
            {
                return Result.Fail(TwoFactorMessages.ResetNeedsAPrivateSignIn);
            }

            // Already off, so there is nothing to do. Doing it anyway could take away the codes of
            // someone who is turning two-factor on at this moment.
            await audit.WriteAsync(user.Id, "2fa.reset_by_admin", $"already off; asked by {command.ActorId}", ct);
            return Result.Success();
        }

        // From here on the caller hanging up no longer counts, and the switch goes first. Interrupted the
        // other way round, two-factor would still be on with no code left that could pass it. What may be
        // left behind this way does nothing while two-factor is off, and setting it up again replaces it.
        ct = CancellationToken.None;
        await users.DisableTwoFactorAsync(user.Id, Guid.NewGuid(), clock.GetUtcNow(), ct);

        // Named differently when it was not the account holder, because "an administrator cleared
        // this customer's second factor" is the entry someone will come looking for, and it must not
        // be indistinguishable from the customer doing it themselves.
        var byAdmin = command.ActorId is { } actor && actor != user.Id;
        await audit.WriteAsync(
            user.Id,
            byAdmin ? "2fa.reset_by_admin" : "2fa.disabled",
            byAdmin ? $"reset by {command.ActorId}" : null,
            ct);

        await twoFactor.DeleteSecretAsync(user.Id, ct);
        await twoFactor.DeleteRecoveryCodesAsync(user.Id, ct);

        return Result.Success();
    }
}
