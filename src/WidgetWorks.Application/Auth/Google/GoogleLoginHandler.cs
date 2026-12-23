using Microsoft.Extensions.Logging;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Notifications;
using WidgetWorks.Domain.Auth;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.Auth.Google;

public sealed record GoogleLoginCommand(string IdToken);

/// <summary>
/// Signs a user in with a Google ID token: validates it, then finds by google_sub, links Google to an
/// existing email, or provisions a new Customer (no password) -- and issues our access + refresh tokens.
/// </summary>
public sealed class GoogleLoginHandler(
    IGoogleTokenValidator google,
    IUserRepository users,
    ISessionIssuer sessions,
    IAuditLog audit,
    IEmailSender email,
    TimeProvider clock,
    ILogger<GoogleLoginHandler> logger)
{
    public async Task<Result<AuthResponse>> Handle(GoogleLoginCommand command, CancellationToken ct)
    {
        var identity = await google.ValidateAsync(command.IdToken ?? string.Empty, ct);
        if (identity is null)
        {
            return Result<AuthResponse>.Fail("Google sign-in failed.");
        }

        if (!identity.EmailVerified)
        {
            return Result<AuthResponse>.Fail("Your Google email address is not verified.");
        }

        return await SignInAsync(identity, startedAgain: false, ct);
    }

    private async Task<Result<AuthResponse>> SignInAsync(GoogleIdentity identity, bool startedAgain, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var user = await users.GetByGoogleSubAsync(identity.Subject, ct);
        if (user is null)
        {
            var normalized = identity.Email.Trim().ToUpperInvariant();
            user = await users.GetByNormalizedEmailAsync(normalized, ct);
            if (user is not null)
            {
                if (user.IsProtectedAdmin)
                {
                    // Its password is what every visitor signs in with, so linking must not remove it.
                    return Result<AuthResponse>.Fail("This is a shared demo account. Sign in with its password.");
                }

                if (user.IsLockedOut(now))
                {
                    // Before the link rather than after it, so a refused sign-in changes nothing.
                    return Result<AuthResponse>.Fail(FailedSignIn.LockedMessage);
                }

                // Google has proved who owns this address. Registration never did, so whoever set the
                // password on it may have been a stranger waiting for the real owner to arrive. The
                // password, any unused reset link and every session go, and two-factor with them: a stranger's authenticator
                // left behind would lock the owner out of any password they chose later. An owner who
                // did set these up signs in with Google from here, can choose a password again through
                // the reset link, and then has to turn two-factor on again.
                //
                // The name is filled in only when there is not one already. Linking Google to an
                // account someone has been using must not overwrite the name they chose with the one on
                // their Google profile — but an account that never had one has nothing to lose.
                var stamp = Guid.NewGuid();
                if (!await users.LinkGoogleAsync(
                    user.Id, identity.Subject, DisplayNamePolicy.FromProvider(identity.Name), stamp, now, ct))
                {
                    // Linked already, to a different Google account that carries the same address, so the
                    // address has changed hands. Which of the two is the owner is not ours to guess, and
                    // clearing the account for the newcomer would be guessing.
                    return Result<AuthResponse>.Fail(
                        "This email is linked to a different Google account. Sign in with that one, or use \"Forgot password\".");
                }

                user.SecurityStamp = stamp;   // the session issued below belongs to the account as it is now
                await audit.WriteAsync(user.Id, "login.google_linked", "password and two-factor removed; other sessions signed out", ct);
            }
            else
            {
                user = new User
                {
                    Id = Guid.NewGuid(),
                    Email = identity.Email.Trim(),
                    NormalizedEmail = normalized,
                    PasswordHash = null,
                    Role = UserRoles.Customer,
                    SecurityStamp = Guid.NewGuid(),

                    // Google already told us who this is, and it is the only path here that learns
                    // a real name without asking for one. Dropping it meant every account created
                    // this way was greeted as "there" forever, with no form in sight to fix it.
                    DisplayName = DisplayNamePolicy.FromProvider(identity.Name),

                    GoogleSub = identity.Subject,
                    CreatedAt = now,
                };
                if (!await users.TryAddAsync(user, ct))
                {
                    // Another request made this account since the lookups above. It may be a password
                    // registration by a stranger, or one that must not be linked at all, so start again
                    // and let it go through every check an account found at the start does. Only once:
                    // if the account that is in the way cannot be found, asking again will not find it.
                    return startedAgain
                        ? Result<AuthResponse>.Fail("Google sign-in failed. Please try again.")
                        : await SignInAsync(identity, startedAgain: true, ct);
                }

                await audit.WriteAsync(user.Id, "login.google_signup", null, ct);
                try
                {
                    await email.SendAsync(AccountEmailTemplates.Welcome(user.Email), ct);
                }
                catch (Exception ex)
                {
                    // Best-effort: a dead mail server must not cost someone their first
                    // sign-in. Logged so the outage is visible rather than silent.
                    logger.LogWarning(
                        ex,
                        "Welcome email failed for new Google user {UserId}; the account stands.",
                        user.Id);
                }
            }
        }
        else if (user.DisplayName is null && DisplayNamePolicy.FromProvider(identity.Name) is { } supplied)
        {
            // A Google account that already existed. Both branches above only run the first time we
            // see someone — a returning user is found by google_sub and skips them entirely — so
            // without this, every account that signed in with Google before names were captured
            // would be greeted as "there" forever. There is no form to fix it on either: a
            // Google-only account has no password section, and the name is not something the
            // profile page asks for twice.
            //
            // Guarded on both the name being absent and the provider actually supplying one, so a
            // returning sign-in issues no write at all in the ordinary case. That matters more than
            // it looks: this runs on every Google login, against a database that bills by the
            // minute it is awake.
            await users.SetDisplayNameAsync(user.Id, supplied, ct);
        }

        if (user.IsLockedOut(now))
        {
            return Result<AuthResponse>.Fail(FailedSignIn.LockedMessage);
        }

        var response = await sessions.IssueAsync(user, now, ct);

        await audit.WriteAsync(user.Id, "login.google_success", null, ct);
        return Result<AuthResponse>.Success(response);
    }
}
