namespace WidgetWorks.Application.TwoFactor;

internal static class TwoFactorMessages
{
    public const string AlreadyOn =
        "Two-factor authentication is already on. Turn it off before setting it up again.";

    public const string CodeNeeded =
        "Enter a code from your authenticator app, or one of your recovery codes, to turn two-factor authentication off.";

    public const string ResetIsForOthers =
        "This reset is for other people's accounts. Turn off your own two-factor authentication with a code.";

    public const string ResetNeedsAPrivateSignIn =
        "Everyone can use the demo's administrator sign-in, so it cannot remove somebody's two-factor authentication.";
}
