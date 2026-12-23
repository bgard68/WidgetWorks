namespace WidgetWorks.Application.Abstractions;

/// <summary>The tax applied to an order: the destination state, the rate used, and the amount.</summary>
public readonly record struct TaxLine(string StateCode, decimal Rate, decimal Amount);

/// <summary>Computes US sales tax from the destination state. A seam for a real tax engine later.</summary>
public interface ITaxCalculator
{
    /// <summary>
    /// Whether there is a rate for this state, zero included. An unknown state is taxed at zero by
    /// <see cref="Calculate"/>, so checkout asks this first or any misspelling would be tax-free.
    /// </summary>
    bool Covers(string? stateCode);

    TaxLine Calculate(string? stateCode, decimal taxableAmount);
}
