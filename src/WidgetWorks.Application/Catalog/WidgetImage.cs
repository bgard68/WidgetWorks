using System.Text.RegularExpressions;

namespace WidgetWorks.Application.Catalog;

/// <summary>
/// Which pictures a widget may use: the ones that ship with the store (web/public/products) and
/// nothing else. Whoever edits a widget chooses what every visitor's browser loads, and the Manager
/// sign-in is published. The endpoints apply it; the handlers themselves accept any address.
/// </summary>
public static class WidgetImage
{
    public const string Error = "Image must be one of the store's own pictures, such as /products/widget.svg.";

    /// <summary>
    /// Blank is allowed: the storefront then picks the picture from the SKU. Trimmed here because the
    /// handlers trim before storing. \z rather than $, which would let a trailing line break through.
    /// </summary>
    public static bool IsAllowed(string? imageUrl)
        => string.IsNullOrWhiteSpace(imageUrl)
            || Regex.IsMatch(imageUrl.Trim(), @"\A/products/[a-z0-9-]{1,64}\.svg\z");
}
