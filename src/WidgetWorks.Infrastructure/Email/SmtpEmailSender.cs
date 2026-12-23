using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Net.Sockets;
using System.Text;
using WidgetWorks.Application.Abstractions;

namespace WidgetWorks.Infrastructure.Email;

/// <summary>
/// Real SMTP delivery via System.Net.Mail. Works against any SMTP host (SendGrid, Mailgun, Postmark,
/// or a local Mailpit/MailHog catcher). Host/credentials come only from configuration /
/// user-secrets and are never committed. See ADR-023 for the production upgrade path (MailKit).
/// </summary>
public sealed class SmtpEmailSender(EmailOptions options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        using var mail = BuildMailMessage(options, message);

        using var client = new SmtpClient(options.Host, options.Port)
        {
            EnableSsl = options.UseStartTls,
            Credentials = string.IsNullOrWhiteSpace(options.Username)
                ? CredentialCache.DefaultNetworkCredentials
                : new NetworkCredential(options.Username, options.Password),
        };

        try
        {
            await client.SendMailAsync(mail, ct);
        }
        catch (SmtpException ex)
        {
            var reason = LogFailure(message, ex);

            // Replaced rather than rethrown, and without the original inside: its text repeats the
            // server's reply, which usually quotes the recipient, and every caller hands what it
            // catches to a logger that prints the whole chain. The type and status code are kept.
            throw new SmtpException(ex.StatusCode, $"The email could not be sent: {reason}.");
        }
        catch (Exception ex)
        {
            // Not from the mail server (a cancellation, a missing host), so there is no reply in it.
            LogFailure(message, ex);
            throw;
        }
    }

    /// <summary>
    /// Callers treat a notification failure as non-fatal and swallow it, so without this line a
    /// misconfigured host is completely invisible: no email and no trace of why.
    /// </summary>
    private static string LogFailure(EmailMessage message, Exception ex)
    {
        var reason = Reason(ex);
        Console.WriteLine(
            $"[email] FAILED to send \"{EmailLogText.OneLine(message.Subject)}\" " +
            $"to {EmailLogText.Mask(message.To)}: {reason}");
        return reason;
    }

    /// <summary>
    /// The exception types and their codes, outermost first, and never their text. For example
    /// "SmtpException GeneralFailure (-1), caused by SocketException ConnectionRefused".
    /// </summary>
    private static string Reason(Exception ex)
    {
        var code = ex switch
        {
            SmtpException smtp => $" {smtp.StatusCode} ({(int)smtp.StatusCode})",
            SocketException socket => $" {socket.SocketErrorCode}",
            _ => string.Empty,
        };

        var cause = ex.InnerException is { } inner ? $", caused by {Reason(inner)}" : string.Empty;
        return $"{ex.GetType().Name}{code}{cause}";
    }

    /// <summary>
    /// Builds the MIME message. Separated from delivery so its shape can be asserted without an SMTP
    /// server — this is where the bugs actually were: an HTML part that rendered blank, and headers
    /// that mangled non-ASCII subjects.
    /// </summary>
    public static MailMessage BuildMailMessage(EmailOptions options, EmailMessage message)
    {
        var mail = new MailMessage
        {
            From = new MailAddress(options.FromAddress, options.FromName),
            Subject = message.Subject,
            SubjectEncoding = Encoding.UTF8,

            // The plain-text version IS the body, and the HTML version rides alongside as the
            // preferred alternative — the canonical multipart/alternative shape. Leaving Body
            // empty and adding BOTH text and HTML as alternate views produced a message whose
            // HTML part mail clients rendered as blank.
            Body = message.TextBody,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = false,
        };

        mail.To.Add(message.To);
        mail.AlternateViews.Add(
            AlternateView.CreateAlternateViewFromString(message.HtmlBody, Encoding.UTF8, MediaTypeNames.Text.Html));

        return mail;
    }
}
