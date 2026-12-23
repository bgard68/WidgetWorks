using WidgetWorks.Application.Orders;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Infrastructure.Email;

/// <summary>How a recipient or subject is written to the log by the senders that run in production.</summary>
internal static class EmailLogText
{
    private const int MaxLength = 200;

    /// <summary>The usual mask, kept to one line because the domain is still the sender's text.</summary>
    public static string Mask(string address) => OneLine(EmailMask.Mask(address));

    /// <summary>
    /// Drops everything a log reader might treat as the end of a line, so a recipient or subject
    /// cannot begin an entry of its own (CWE-117).
    /// </summary>
    public static string OneLine(string value)
        => string.Concat(value.Where(c => !InputText.IsControl(c)).Take(MaxLength));
}
