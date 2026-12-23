using WidgetWorks.Application.Abstractions;

namespace WidgetWorks.Infrastructure.Email;

/// <summary>
/// What the Dev provider becomes outside Development. Nothing is delivered, and the log records only
/// that a message was sent: its subject and a masked recipient. Never the body, because a
/// password-reset email carries a link that signs in as the customer to anyone who can read the log.
/// </summary>
public sealed class RedactedEmailSender : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        Console.WriteLine(
            $"[email] Not delivered (no mail server) | To: {EmailLogText.Mask(message.To)} | " +
            $"Subject: {EmailLogText.OneLine(message.Subject)}");
        return Task.CompletedTask;
    }
}
