using System.Globalization;

namespace WidgetWorks.Domain.Demo;

/// <summary>
/// What the app says when a visitor tries to take an exhibit away.
///
/// The demo publishes its credentials, so everyone arrives as an administrator. Nearly everything they
/// can then do is fine: place orders, edit widgets, adjust inventory, fulfil what they placed. The
/// exceptions are the irreversible ones aimed at the seeded exhibits, and this is the refusal for
/// those.
///
/// The wording matters more than it looks. "Not allowed" reads as a broken demo; saying what the row
/// is and what to do instead turns a dead end into the next thing to try — and registering an account
/// is two clicks away.
/// </summary>
public static class DemoProtection
{
    public const string OrderMessage =
        "This is one of the demo's showcase orders, so it is kept as-is for the next visitor. " +
        "Place an order yourself and you can refund or fulfil that one.";

    public const string WidgetMessage =
        "This widget is part of the demo's starting catalogue, so it is kept for the next visitor. " +
        "Add a widget yourself and you can delete that one.";

    /// <summary>The seeder stocks WW-001 up to this number. A unit test holds the two together.</summary>
    private const int SeededWidgetCount = 75;

    /// <summary>
    /// Whether the seeder stocked this widget. Told by SKU because no edit can change one, so it needs
    /// no column and already holds for a database that is running.
    /// </summary>
    public static bool IsSeededWidget(string sku)
        => sku.Length == 6
            && sku.StartsWith("WW-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(sku.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number is >= 1 and <= SeededWidgetCount;
}
