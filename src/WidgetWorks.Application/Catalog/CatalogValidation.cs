using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Catalog;

/// <summary>Shared field validation for catalog write operations.</summary>
internal static class CatalogValidation
{
    /// <summary>Low enough that a full cart of the dearest widget still fits the order's money columns.</summary>
    private const decimal MaxPrice = 1_000_000m;

    public static string? ValidateNew(string? sku, string? name, decimal price, int quantityOnHand)
    {
        if (string.IsNullOrWhiteSpace(sku))
        {
            return "SKU is required.";
        }

        var nameError = Check("SKU", sku, 50) ?? ValidateEdit(name, price);
        if (nameError is not null)
        {
            return nameError;
        }

        return quantityOnHand < 0 ? "Quantity on hand cannot be negative." : null;
    }

    public static string? ValidateEdit(string? name, decimal price)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Name is required.";
        }

        if (price > MaxPrice)
        {
            return $"Price cannot be more than {MaxPrice:0}.";
        }

        return price < 0 ? "Price cannot be negative." : null;
    }

    /// <summary>Limits on the text shown in the storefront, whose columns have none of their own.</summary>
    public static string? ValidateText(string? name, string? description, string? imageUrl)
        => Check("Name", name, 200) ?? Check("Description", description, 2000) ?? Check("Image URL", imageUrl, 2000);

    /// <summary>
    /// What to say about a widget that cannot be edited, hidden or shown. Being missing and being
    /// archived are the only two reasons, and archiving is never undone.
    /// </summary>
    public static string WhyNotEditable(Widget? widget)
        => widget is null ? "Widget not found." : "Widget is archived and can no longer be edited.";

    private static string? Check(string label, string? value, int max)
        => InputText.IsAcceptable(value?.Trim(), max)
            ? null
            : $"{label} must be at most {max} characters, with no line breaks or control characters.";
}
