using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Catalog.Inventory;
using WidgetWorks.Application.Catalog.Update;
using WidgetWorks.Application.Catalog.Visibility;
using WidgetWorks.Application.Idempotency;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.UnitTests.Fakes;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// What an administrator is told when a change is sent twice, or when the widget moved on while they
/// were looking at it. That the database keeps these promises is proved in the integration suite.
/// </summary>
public class AdminCatalogTests
{
    private const string Key = "7f1c9b2e-5f2a-4d3b-8a21-9c0e4b6d8f10";

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly InMemoryWidgetRepository _widgets = new();

    private Widget GivenWidget(int onHand = 10, int reserved = 0, DateTimeOffset? archivedAt = null)
    {
        var widget = new Widget
        {
            Id = Guid.NewGuid(),
            Sku = "WW-9",
            Name = "Gizmo",
            Price = 10m,
            IsActive = archivedAt is null,
            QuantityOnHand = onHand,
            QuantityReserved = reserved,
            ArchivedAt = archivedAt,
        };
        _widgets.Store[widget.Id] = widget;
        return widget;
    }

    private Task<InventoryAdjustmentResult> AdjustAsync(string? key, Guid id, int delta, int maxKeyLength = 200)
    {
        var clock = new FakeTimeProvider(Now);
        return new IdempotentInventoryAdjustment(
                new AdjustInventoryHandler(_widgets, clock), _widgets, new IdempotencyOptions { MaxKeyLength = maxKeyLength }, clock)
            .Handle(key, new AdjustInventoryCommand(id, delta), CancellationToken.None);
    }

    private Task<WidgetWorks.Domain.Common.Result> SetVisibilityAsync(Guid id, bool isActive)
        => new SetWidgetVisibilityHandler(_widgets, new FakeTimeProvider(Now))
            .Handle(new SetWidgetVisibilityCommand(id, isActive), CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Visibility_changes_the_switch_and_stamps_the_time(bool isActive)
    {
        var widget = GivenWidget();
        widget.IsActive = !isActive;

        var result = await SetVisibilityAsync(widget.Id, isActive);

        Assert.True(result.IsSuccess);
        Assert.Equal(isActive, widget.IsActive);
        Assert.Equal(Now, widget.UpdatedAt);
        Assert.Equal(10m, widget.Price);
    }

    [Fact]
    public async Task Visibility_of_an_unknown_or_archived_widget_is_refused_with_the_reason()
    {
        var archived = GivenWidget(archivedAt: Now);

        Assert.Equal("Widget not found.", (await SetVisibilityAsync(Guid.NewGuid(), true)).Error);
        Assert.Equal("Widget is archived and can no longer be edited.", (await SetVisibilityAsync(archived.Id, true)).Error);
        Assert.False(archived.IsActive);
    }

    [Theory]
    [InlineData(true, "Widget is archived and can no longer be edited.")]
    [InlineData(false, "Widget not found.")]
    public async Task An_edit_overtaken_by_an_archive_or_a_delete_is_refused(bool archived, string expected)
    {
        var widget = GivenWidget();
        _widgets.BeforeUpdate = () =>
        {
            if (archived)
            {
                widget.ArchivedAt = Now;
            }
            else
            {
                _widgets.Store.Remove(widget.Id);
            }
        };

        var result = await new UpdateWidgetHandler(_widgets, new FakeTimeProvider(Now))
            .Handle(new UpdateWidgetCommand(widget.Id, "New", "", null, 1m, true), CancellationToken.None);

        Assert.Equal(expected, result.Error);
    }

    [Fact]
    public async Task A_retry_with_the_same_key_gets_the_first_answer_and_moves_nothing()
    {
        // Emptying the shelf is the case that matters: checked against today's stock, the retry of a
        // change that worked would be told there is too little left.
        var widget = GivenWidget(onHand: 10);

        var first = await AdjustAsync(Key, widget.Id, -10);
        var retry = await AdjustAsync($"  {Key} ", widget.Id, -10);

        Assert.Equal((0, false), (first.Available.Value, first.Replayed));
        Assert.Equal((0, true), (retry.Available.Value, retry.Replayed));
        Assert.True(retry.Available.IsSuccess);
        Assert.Equal(0, widget.QuantityOnHand);
    }

    [Fact]
    public async Task The_same_key_with_another_amount_is_a_conflict()
    {
        var widget = GivenWidget(onHand: 10);
        await AdjustAsync(Key, widget.Id, 10);

        var reused = await AdjustAsync(Key, widget.Id, -10);

        Assert.True(reused.Available.IsFailure);
        Assert.Equal("idempotency_key_reused", reused.ConflictCode);
        Assert.False(reused.Replayed);
        Assert.Equal(20, widget.QuantityOnHand);
    }

    [Fact]
    public async Task The_same_key_for_another_widget_is_another_request()
    {
        var one = GivenWidget(onHand: 1);
        var two = GivenWidget(onHand: 2);

        Assert.Equal(6, (await AdjustAsync(Key, one.Id, 5)).Available.Value);
        Assert.Equal(7, (await AdjustAsync(Key, two.Id, 5)).Available.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Without_a_key_every_adjustment_counts(string? key)
    {
        var widget = GivenWidget(onHand: 10);

        await AdjustAsync(key, widget.Id, 10);
        var second = await AdjustAsync(key, widget.Id, 10);

        Assert.Equal(30, second.Available.Value);
        Assert.False(second.Replayed);
        Assert.Empty(_widgets.StockKeys);
    }

    [Theory]
    [InlineData(-11, 0, false, "On-hand quantity cannot go negative.")]
    [InlineData(-5, 6, false, "On-hand cannot drop below the reserved quantity.")]
    [InlineData(5, 0, true, "Widget is archived and can no longer be restocked.")]
    public async Task A_refusal_names_the_same_reason_with_or_without_a_key(int delta, int reserved, bool archived, string expected)
    {
        var widget = GivenWidget(onHand: 10, reserved, archived ? Now : null);

        Assert.Equal(expected, (await AdjustAsync(null, widget.Id, delta)).Available.Error);
        Assert.Equal(expected, (await AdjustAsync(Key, widget.Id, delta)).Available.Error);
        Assert.Equal(10, widget.QuantityOnHand);
        Assert.Empty(_widgets.StockKeys);
    }

    [Fact]
    public async Task An_unknown_widget_is_named_as_the_reason_with_a_key_too()
        => Assert.Equal("Widget not found.", (await AdjustAsync(Key, Guid.NewGuid(), 5)).Available.Error);

    [Theory]
    [InlineData("key\nPOST /admin 200 OK")]   // a forged log line
    [InlineData("key\rreturn")]
    [InlineData("key\u2028line")]
    [InlineData("key with a space")]
    [InlineData("key<script>")]
    [InlineData("one,two")]                   // the header sent twice
    public async Task A_hostile_key_is_refused_before_anything_happens(string key)
    {
        var widget = GivenWidget(onHand: 10);

        var result = await AdjustAsync(key, widget.Id, 5);

        Assert.Contains("may contain only", result.Available.Error);
        Assert.DoesNotContain(key, result.Available.Error);
        Assert.Null(result.ConflictCode);
        Assert.Equal(10, widget.QuantityOnHand);
        Assert.Empty(_widgets.StockKeys);
    }

    [Fact]
    public async Task The_longest_key_is_accepted_and_one_longer_is_not()
    {
        var widget = GivenWidget(onHand: 10);

        Assert.True((await AdjustAsync(new string('k', 64), widget.Id, 1, maxKeyLength: 64)).Available.IsSuccess);
        Assert.Contains(
            "at most 64 characters",
            (await AdjustAsync(new string('k', 65), widget.Id, 1, maxKeyLength: 64)).Available.Error);
        Assert.Equal(11, widget.QuantityOnHand);
    }
}
