using System.Text.RegularExpressions;

namespace WidgetWorks.Application.Idempotency;

/// <summary>What an Idempotency-Key header may look like, for every endpoint that accepts one.</summary>
internal static class IdempotencyKey
{
    /// <summary>The key was already used for different content. Permanent: a new key is needed.</summary>
    public const string ReusedCode = "idempotency_key_reused";

    public const string ReusedMessage = "This Idempotency-Key was already used for a different request.";

    /// <summary>
    /// What a key may be made of. Matched rather than escaped — see <see cref="Validate"/>. Anchored
    /// and length-bounded so the match itself cannot be the slow part of a request.
    /// </summary>
    private static readonly Regex SafeKey = new(@"\A[A-Za-z0-9._:+-]{1,200}\z", RegexOptions.CultureInvariant);

    /// <summary>The key without the whitespace around it, or null when the caller sent none.</summary>
    public static string? Normalize(string? header)
        => header?.Trim() is { Length: > 0 } key ? key : null;

    /// <summary>
    /// Why a normalized key is refused, or null when it is fine.
    ///
    /// Constrained to the characters an opaque token legitimately uses. This is a log-safety guard as
    /// much as a validation one. The key arrives in a request header, so it is caller-controlled text,
    /// and it may be written to the log — a value carrying newlines could forge whole entries and make
    /// an attacker's fiction indistinguishable from the record (CWE-117). Rejecting beats escaping:
    /// nothing legitimate needs a control character in an idempotency key, so the narrow set is free,
    /// and a caller is told rather than quietly having its key rewritten under it.
    /// </summary>
    public static string? Validate(string key, int maxLength)
    {
        if (key.Length > maxLength)
        {
            return $"Idempotency-Key must be at most {maxLength} characters.";
        }

        return SafeKey.IsMatch(key)
            ? null
            : "Idempotency-Key may contain only letters, digits, and the characters - _ . : +";
    }
}
