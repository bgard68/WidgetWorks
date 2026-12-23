namespace WidgetWorks.Domain.Common;

/// <summary>
/// The rule for one line of free text typed by a visitor: a bounded length and nothing invisible.
///
/// The columns behind these fields are unbounded <c>text</c>, so without a limit one request can
/// store megabytes in a street address. Control characters are refused rather than stripped:
/// PostgreSQL rejects a NUL outright, which surfaced as a 500, and a line break lets a value forge a
/// line of its own wherever it is later printed.
/// </summary>
public static class InputText
{
    /// <summary>True for a missing value too — whether a field is required is the caller's question.</summary>
    public static bool IsAcceptable(string? value, int maxLength)
        => value is null || (value.Length <= maxLength && !value.Any(IsControl));

    /// <summary>
    /// Control characters, plus the two Unicode line separators <c>char.IsControl</c> leaves out.
    /// Input holding one is refused; the log helpers drop them instead, since a log entry has to be
    /// written either way.
    /// </summary>
    public static bool IsControl(char c) => char.IsControl(c) || (int)c is 0x2028 or 0x2029;
}
