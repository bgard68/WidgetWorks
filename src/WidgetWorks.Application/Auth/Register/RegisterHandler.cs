using Microsoft.Extensions.Logging;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Notifications;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.Auth.Register;

/// <summary>
/// <paramref name="DisplayName"/> is optional and defaults to null, which keeps every existing
/// caller — and the posted JSON of anyone who does not send it — compiling and working unchanged.
/// </summary>
public sealed record RegisterCommand(string Email, string Password, string? DisplayName = null);

public sealed class RegisterHandler(
    IUserRepository users,
    IPasswordHasher hasher,
    IEmailSender email,
    TimeProvider clock,
    ILogger<RegisterHandler> logger)
{
    private const string UnableToRegister = "Unable to register with the provided details.";

    /// <param name="mayHash">
    /// Asked once, after every cheaper check has passed and just before the slow password hash, so a
    /// shared limit on that work is only spent on requests that really cause it. Null means no limit.
    /// </param>
    public async Task<Result> Handle(RegisterCommand command, CancellationToken ct, Func<bool>? mayHash = null)
    {
        var emailAddress = (command.Email ?? string.Empty).Trim();
        if (!EmailAddressPolicy.IsValid(emailAddress))
        {
            return Result.Fail(EmailAddressPolicy.InvalidMessage);
        }

        // One policy, shared with password reset, so neither path can be the soft way in.
        if (!PasswordPolicy.IsAcceptable(command.Password))
        {
            return Result.Fail(PasswordPolicy.Describe(command.Password));
        }

        // Checked before the duplicate-email test, so a name that is too long is reported as the
        // specific thing it is. After it, the deliberately vague "unable to register" would win and
        // a fixable mistake would read as a rejected account.
        var displayName = DisplayNamePolicy.Normalize(command.DisplayName);
        if (DisplayNamePolicy.Problem(displayName) is { } problem)
        {
            return Result.Fail(problem);
        }

        var normalized = emailAddress.ToUpperInvariant();
        if (await users.GetByNormalizedEmailAsync(normalized, ct) is not null)
        {
            // Non-enumerating: deliberately generic.
            return Result.Fail(UnableToRegister);
        }

        if (mayHash is not null && !mayHash())
        {
            return Result.Fail("Too many new accounts right now. Please try again later.");
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            Email = emailAddress,
            NormalizedEmail = normalized,
            PasswordHash = hasher.Hash(command.Password),
            Role = UserRoles.Customer,
            SecurityStamp = Guid.NewGuid(),
            DisplayName = displayName,
            CreatedAt = clock.GetUtcNow(),
        };

        if (!await users.TryAddAsync(user, ct))
        {
            // Another request registered this address since the check above, so it gets the same answer.
            return Result.Fail(UnableToRegister);
        }

        try
        {
            await email.SendAsync(AccountEmailTemplates.Welcome(user.Email), ct);
        }
        catch (Exception ex)
        {
            // Never fail registration on a notification error - the account exists
            // either way. Logged so a mail outage does not look like nothing happened.
            logger.LogWarning(
                ex,
                "Welcome email failed for new user {UserId}; the account stands.",
                user.Id);
        }

        return Result.Success();
    }
}
