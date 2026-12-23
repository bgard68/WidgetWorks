namespace WidgetWorks.Application.Orders;

/// <summary>
/// Shortens an address to j***@example.com: enough for staff to recognise the one a caller has just
/// given them, not enough to write to. The staff sign-ins are published, so whatever a staff response
/// holds, a stranger can read. The email log uses the same mask. Split at the last '@', so in an
/// address with several everything before the domain stays hidden.
/// </summary>
public static class EmailMask
{
    public static string Mask(string? email)
    {
        var at = email?.LastIndexOf('@') ?? -1;
        if (at < 0)
        {
            // Not an address, so there is no part of it known to be safe to show.
            return "***";
        }

        // Always three stars, so the length is not given away either. A one-letter name would be shown
        // whole by its first letter, so it gets none.
        var first = at > 1 && char.IsLetterOrDigit(email![0]) ? email[..1] : string.Empty;
        return $"{first}***{email![at..]}";
    }
}
