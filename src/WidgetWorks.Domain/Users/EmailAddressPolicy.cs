using System.Diagnostics.CodeAnalysis;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Domain.Users;

/// <summary>
/// What counts as an email address, in one place for checkout, order lookup and registration.
///
/// Deliberately not a full RFC parser. What matters is that the value names exactly one mailbox and
/// cannot carry anything else: the mail client splits a comma-separated value into several
/// recipients, and a line break lets an address write lines of its own into the log.
/// </summary>
public static class EmailAddressPolicy
{
    /// <summary>The longest address SMTP can carry (RFC 5321, erratum 1690).</summary>
    public const int MaxLength = 254;

    public const string InvalidMessage = "A valid email is required.";

    /// <summary>Characters that separate, group or quote addresses, so never part of a plain one.</summary>
    private const string Structural = ",;:<>()[]\\\"";

    /// <summary>Checks an address as it will be stored, so callers trim first.</summary>
    public static bool IsValid([NotNullWhen(true)] string? address)
    {
        if (string.IsNullOrEmpty(address) || address.Length > MaxLength)
        {
            return false;
        }

        var at = address.IndexOf('@');
        return at > 0
            && at < address.Length - 1
            && address.IndexOf('@', at + 1) < 0
            && !address.Any(c => InputText.IsControl(c) || char.IsWhiteSpace(c) || Structural.Contains(c));
    }
}
