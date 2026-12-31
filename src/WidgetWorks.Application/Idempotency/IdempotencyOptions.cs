namespace WidgetWorks.Application.Idempotency;

/// <summary>
/// How long a key is honoured, and how long one may be. Bound from the <c>Idempotency</c>
/// configuration section.
/// </summary>
public sealed class IdempotencyOptions
{
    /// <summary>
    /// How long a key is remembered, and with it the answer a retry gets back.
    ///
    /// Past it, the same key still cannot place a second order: it is answered from the order it placed,
    /// as that is by then. A stock adjustment leaves nothing behind to answer from, so there an older key
    /// counts as a new one.
    ///
    /// A day is far longer than any client retry budget, which is the point — the cost of
    /// remembering too long is a few rows. Keys are deleted by the sweep rather than kept forever so the table stays small
    /// enough to be uninteresting.
    /// </summary>
    public int RetentionHours { get; set; } = 24;

    /// <summary>
    /// Longest key accepted. A key is an opaque client token — a GUID is 36 characters — so this is
    /// only here to stop an unbounded header becoming an unbounded row.
    /// </summary>
    public int MaxKeyLength { get; set; } = 200;

    /// <summary>
    /// How long a key may be in progress before a retry looks at what became of the first attempt,
    /// instead of being told to wait. Far longer than any checkout takes, so what it finds is normally
    /// one whose server stopped.
    /// </summary>
    public int StuckAfterMinutes { get; set; } = 5;
}
