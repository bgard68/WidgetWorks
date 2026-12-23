using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Carts;
using WidgetWorks.Application.Carts.AddItem;
using WidgetWorks.Application.Carts.Merge;
using WidgetWorks.Application.Carts.UpdateItem;
using WidgetWorks.Domain.Carts;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// How much one cart may hold. Stock was once the only limit, so one guest could take all of it;
/// here the shelf is always deep enough that only <see cref="CartLimits"/> can say no.
/// </summary>
public class CartLimitsTests
{
    private readonly InMemoryCartRepository _carts = new();
    private readonly InMemoryWidgetRepository _widgets = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    private Guid GivenWidget()
    {
        var id = Guid.NewGuid();
        _widgets.Store[id] = new Widget { Id = id, Sku = "WW-" + id.ToString("N")[..6], Name = "Gizmo", IsActive = true, Price = 5m, QuantityOnHand = 1000 };
        return id;
    }

    /// <summary>A cart holding these quantities of different widgets, written past the handlers.</summary>
    private async Task<Cart> GivenCart(Guid? userId, params int[] quantities)
    {
        var cart = await _carts.CreateAsync(userId, CancellationToken.None);
        foreach (var quantity in quantities)
        {
            await _carts.UpsertItemAsync(cart.Id, GivenWidget(), quantity, _clock.GetUtcNow(), CancellationToken.None);
        }

        return (await _carts.GetAsync(cart.Id, CancellationToken.None))!;
    }

    private async Task<string?> AddAsync(Guid cartId, Guid widgetId, int quantity)
        => (await new AddCartItemHandler(_carts, _widgets, _clock)
            .Handle(new AddCartItemCommand(cartId, null, widgetId, quantity), CancellationToken.None)).Error;

    private async Task<string?> UpdateAsync(Guid cartId, Guid widgetId, int quantity)
        => (await new UpdateCartItemHandler(_carts, _widgets, _clock)
            .Handle(new UpdateCartItemCommand(cartId, widgetId, quantity, null), CancellationToken.None)).Error;

    private async Task<List<CartItem>> ItemsAsync(Guid cartId)
        => (await _carts.GetAsync(cartId, CancellationToken.None))!.Items;

    [Fact]
    public async Task Adding_past_the_line_limit_is_refused_and_leaves_the_line_alone()
    {
        var cart = await GivenCart(null, CartLimits.MaxUnitsPerLine);
        var widgetId = cart.Items[0].WidgetId;

        Assert.Equal(CartLimits.Message, await AddAsync(cart.Id, widgetId, 1));
        Assert.Equal(CartLimits.MaxUnitsPerLine, (await ItemsAsync(cart.Id)).Single().Quantity);
    }

    [Fact]
    public async Task Adding_a_line_past_the_line_count_is_refused()
    {
        var cart = await GivenCart(null, Enumerable.Repeat(1, CartLimits.MaxLinesPerCart).ToArray());

        Assert.Equal(CartLimits.Message, await AddAsync(cart.Id, GivenWidget(), 1));

        // The lines already there still work.
        Assert.Null(await AddAsync(cart.Id, cart.Items[0].WidgetId, 1));
    }

    [Fact]
    public async Task The_cart_total_is_limited_across_lines()
    {
        var cart = await GivenCart(null, 10, 10, 10, 10, 8);
        var extra = GivenWidget();

        Assert.Equal(CartLimits.Message, await AddAsync(cart.Id, extra, 3));
        Assert.Null(await AddAsync(cart.Id, extra, 2));
        Assert.Equal(CartLimits.MaxUnitsPerCart, (await ItemsAsync(cart.Id)).Sum(i => i.Quantity));
    }

    [Fact]
    public async Task A_line_already_over_the_limit_can_be_reduced_but_not_raised()
    {
        // Carts from before the limits existed can look like this.
        var cart = await GivenCart(null, 30);
        var widgetId = cart.Items[0].WidgetId;

        Assert.Equal(CartLimits.Message, await UpdateAsync(cart.Id, widgetId, 31));
        Assert.Null(await UpdateAsync(cart.Id, widgetId, 29));
        Assert.Equal(29, (await ItemsAsync(cart.Id)).Single().Quantity);
    }

    [Fact]
    public async Task Merging_trims_to_the_limits_instead_of_failing_the_sign_in()
    {
        var userId = Guid.NewGuid();
        var mine = await GivenCart(userId, 8, 10, 10, 10);
        var guest = await GivenCart(null, 10, 10);
        var shared = mine.Items[0].WidgetId;
        await _carts.UpsertItemAsync(guest.Id, shared, int.MaxValue, _clock.GetUtcNow(), CancellationToken.None);

        var result = await new MergeCartHandler(_carts, _widgets, _clock)
            .Handle(new MergeCartCommand(userId, guest.Id), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(CartLimits.MaxUnitsPerCart, result.Value!.ItemCount);
        Assert.All(result.Value.Items, line => Assert.InRange(line.Quantity, 1, CartLimits.MaxUnitsPerLine));
    }

    [Theory]
    [InlineData(false, 10, 10, 10, 10, 10)]
    [InlineData(true, 11)]
    [InlineData(true, 10, 10, 10, 10, 10, 1)]
    [InlineData(true, int.MaxValue, int.MaxValue)]
    public async Task A_whole_cart_is_judged_by_the_same_limits(bool exceeded, params int[] quantities)
        => Assert.Equal(exceeded, CartLimits.IsExceededBy(await GivenCart(null, quantities)));

    [Fact]
    public async Task Too_many_lines_exceed_the_limits_even_at_one_unit_each()
        => Assert.True(CartLimits.IsExceededBy(
            await GivenCart(null, Enumerable.Repeat(1, CartLimits.MaxLinesPerCart + 1).ToArray())));
}
