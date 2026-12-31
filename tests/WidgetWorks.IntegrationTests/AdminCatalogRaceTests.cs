using Dapper;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using WidgetWorks.Application.Catalog.Inventory;
using WidgetWorks.Application.Catalog.Update;
using WidgetWorks.Application.Catalog.Visibility;
using WidgetWorks.Application.Idempotency;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// Two administrators, or one impatient one, against real PostgreSQL. The overlaps are forced with a
/// lock held by the test instead of hoped for: each waits until the other side is really blocked.
/// </summary>
[Collection(PostgresCollection.Name)]
public class AdminCatalogRaceTests(PostgresFixture db)
{
    /// <summary>A year no other suite in this collection writes in, so the purge test deletes only its own keys.</summary>
    private static readonly DateTimeOffset Now = new(2016, 7, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);

    private WidgetRepository Widgets => new(db.Connections);

    private async Task<Widget> GivenWidget(int onHand = 10)
    {
        var widget = new Widget
        {
            Id = Guid.NewGuid(),
            Sku = "AC-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            Name = "Widget " + Guid.NewGuid().ToString("N")[..6],
            Description = "Admin fixture.",
            ImageUrl = "/images/widget.svg",
            Price = 10m,
            QuantityOnHand = onHand,
            IsActive = true,
            CreatedAt = Now.AddDays(-1),
            UpdatedAt = Now.AddDays(-1),
        };
        await Widgets.AddAsync(widget, CancellationToken.None);
        return widget;
    }

    private async Task<Widget> StoredAsync(Guid id) => (await Widgets.GetByIdAsync(id, CancellationToken.None))!;

    private Task<InventoryAdjustmentResult> AdjustAsync(string key, Guid id, int delta)
        => new IdempotentInventoryAdjustment(
                new AdjustInventoryHandler(Widgets, _clock), Widgets, new IdempotencyOptions(), _clock)
            .Handle(key, new AdjustInventoryCommand(id, delta), CancellationToken.None);

    private async Task<int> KeysAsync(Guid widgetId)
    {
        using var connection = await db.Connections.OpenAsync(CancellationToken.None);
        return await connection.ExecuteScalarAsync<int>(
            "select count(*) from idempotency_keys where scope = @Scope", new { Scope = $"stock:{widgetId:N}" });
    }

    /// <summary>Returns once this many sessions in this database are waiting for a lock.</summary>
    private async Task WaitUntilBlockedAsync(int sessions)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        for (var attempt = 0; attempt < 300; attempt++)
        {
            if (await connection.ExecuteScalarAsync<int>(
                "select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'") >= sessions)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"{sessions} session(s) never waited for the held row.");
    }

    // ---- hide and show ----------------------------------------------------------------------

    [Fact]
    public async Task Hiding_a_widget_keeps_the_price_a_colleague_just_set()
    {
        var widget = await GivenWidget();

        // B sets the price to 15 while A still has the page open with 10 on it, and then A hides it.
        await new UpdateWidgetHandler(Widgets, _clock).Handle(
            new UpdateWidgetCommand(widget.Id, "Renamed", "Reworded.", null, 15m, true), CancellationToken.None);
        var before = await StoredAsync(widget.Id);
        _clock.Advance(TimeSpan.FromMinutes(1));

        var result = await new SetWidgetVisibilityHandler(Widgets, _clock).Handle(
            new SetWidgetVisibilityCommand(widget.Id, false), CancellationToken.None);

        Assert.True(result.IsSuccess);
        var after = await StoredAsync(widget.Id);
        Assert.Equal(15m, after.Price);

        // Every property, so a column added later is covered without anyone adding it here.
        var changed = typeof(Widget).GetProperties()
            .Where(p => !Equals(p.GetValue(before), p.GetValue(after)))
            .Select(p => p.Name);
        Assert.Equal([nameof(Widget.IsActive), nameof(Widget.UpdatedAt)], changed.Order());
        Assert.False(after.IsActive);
        Assert.Equal(_clock.GetUtcNow(), after.UpdatedAt);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("show")]
    public async Task A_change_that_loses_to_an_archive_leaves_the_widget_archived_and_hidden(string change)
    {
        var widget = await GivenWidget();

        // Someone is archiving the widget, and has not committed when the change arrives.
        await using var other = new NpgsqlConnection(db.ConnectionString);
        await other.OpenAsync();
        await using var archive = await other.BeginTransactionAsync();
        await other.ExecuteAsync(
            "update widgets set is_active = false, archived_at = @Now where id = @Id", new { widget.Id, Now }, archive);

        var changing = change == "edit"
            ? new UpdateWidgetHandler(Widgets, _clock).Handle(
                new UpdateWidgetCommand(widget.Id, "Edited too late", "", null, 99m, true), CancellationToken.None)
            : new SetWidgetVisibilityHandler(Widgets, _clock).Handle(
                new SetWidgetVisibilityCommand(widget.Id, true), CancellationToken.None);
        await WaitUntilBlockedAsync(sessions: 1);
        await archive.CommitAsync();

        Assert.Equal("Widget is archived and can no longer be edited.", (await changing).Error);
        var stored = await StoredAsync(widget.Id);
        Assert.True(stored.IsArchived);
        Assert.False(stored.IsActive);
        Assert.Equal(widget.Name, stored.Name);
        Assert.Equal(10m, stored.Price);
    }

    // ---- stock adjustments sent twice -------------------------------------------------------

    [Fact]
    public async Task Overlapping_copies_of_one_adjustment_move_the_stock_once_and_agree()
    {
        var widget = await GivenWidget(onHand: 10);

        // The widget's row is held, so the first copy stops halfway: its key written, its stock not. The
        // others then have to wait for it. Each has read nothing yet, so without the key all would count.
        await using var other = new NpgsqlConnection(db.ConnectionString);
        await other.OpenAsync();
        await using var hold = await other.BeginTransactionAsync();
        await other.ExecuteAsync("select 1 from widgets where id = @Id for update", new { widget.Id }, hold);

        var copies = Enumerable.Range(0, 4).Select(_ => Task.Run(() => AdjustAsync("one-click", widget.Id, 10))).ToList();
        await WaitUntilBlockedAsync(sessions: 4);
        await hold.RollbackAsync();
        var answers = await Task.WhenAll(copies);

        Assert.All(answers, a => Assert.Equal(20, a.Available.Value));
        Assert.Equal(3, answers.Count(a => a.Replayed));
        Assert.Equal(20, (await StoredAsync(widget.Id)).QuantityOnHand);
        Assert.Equal(1, await KeysAsync(widget.Id));
    }

    [Fact]
    public async Task A_copy_waiting_on_a_refused_adjustment_is_decided_afresh()
    {
        var widget = await GivenWidget(onHand: 10);

        // Someone else takes the stock both copies were about to take. The first is refused and lets go
        // of the key, so the second must neither hang nor replay something that never happened.
        await using var other = new NpgsqlConnection(db.ConnectionString);
        await other.OpenAsync();
        await using var taken = await other.BeginTransactionAsync();
        await other.ExecuteAsync("update widgets set quantity_on_hand = 5 where id = @Id", new { widget.Id }, taken);

        var copies = Enumerable.Range(0, 2).Select(_ => Task.Run(() => AdjustAsync("too-much", widget.Id, -10))).ToList();
        await WaitUntilBlockedAsync(sessions: 2);
        await taken.CommitAsync();
        var answers = await Task.WhenAll(copies);

        Assert.All(answers, a => Assert.Equal("On-hand quantity cannot go negative.", a.Available.Error));
        Assert.All(answers, a => Assert.False(a.Replayed));
        Assert.Equal(5, (await StoredAsync(widget.Id)).QuantityOnHand);
        Assert.Equal(0, await KeysAsync(widget.Id));
    }

    [Fact]
    public async Task A_retry_is_answered_with_the_stock_as_it_was_then()
    {
        var widget = await GivenWidget(onHand: 10);

        var first = await AdjustAsync("lost-answer", widget.Id, -10);
        await AdjustAsync("someone-else", widget.Id, 3);
        var retry = await AdjustAsync("lost-answer", widget.Id, -10);

        Assert.Equal((0, false), (first.Available.Value, first.Replayed));
        Assert.Equal((0, true), (retry.Available.Value, retry.Replayed));
        Assert.Equal(3, (await StoredAsync(widget.Id)).QuantityOnHand);
    }

    [Fact]
    public async Task The_same_key_with_another_amount_is_refused_and_changes_nothing()
    {
        var widget = await GivenWidget(onHand: 10);
        await AdjustAsync("reused", widget.Id, 10);

        var reused = await AdjustAsync("reused", widget.Id, -10);

        Assert.Equal("idempotency_key_reused", reused.ConflictCode);
        Assert.Equal(20, (await StoredAsync(widget.Id)).QuantityOnHand);

        // And the key still answers for the request it belongs to.
        Assert.True((await AdjustAsync("reused", widget.Id, 10)).Replayed);
    }

    [Fact]
    public async Task A_refused_adjustment_frees_its_key()
    {
        var widget = await GivenWidget(onHand: 5);

        Assert.Equal("On-hand quantity cannot go negative.", (await AdjustAsync("again", widget.Id, -10)).Available.Error);
        Assert.Equal(0, await KeysAsync(widget.Id));

        // The same request works once there is stock, instead of repeating the refusal.
        Assert.NotNull(await Widgets.AdjustStockAsync(widget.Id, 10, Now, CancellationToken.None));
        var second = await AdjustAsync("again", widget.Id, -10);

        Assert.Equal((5, false), (second.Available.Value, second.Replayed));
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public async Task An_amount_the_column_cannot_hold_is_refused_not_an_error(int delta)
    {
        var widget = await GivenWidget(onHand: 10);

        Assert.True((await AdjustAsync("huge", widget.Id, delta)).Available.IsFailure);
        Assert.Null(await Widgets.AdjustStockAsync(widget.Id, delta, Now, CancellationToken.None));
        Assert.Equal(10, (await StoredAsync(widget.Id)).QuantityOnHand);
    }

    [Fact]
    public async Task Stock_keys_are_forgotten_by_the_same_purge_as_checkout_keys()
    {
        var widget = await GivenWidget();
        await AdjustAsync("old", widget.Id, 1);
        _clock.Advance(TimeSpan.FromHours(48));
        await AdjustAsync("fresh", widget.Id, 1);

        await new IdempotencyStore(db.Connections).PurgeExpiredAsync(Now.AddHours(24), CancellationToken.None);

        using var connection = await db.Connections.OpenAsync(CancellationToken.None);
        Assert.Equal("fresh", Assert.Single(await connection.QueryAsync<string>(
            "select key from idempotency_keys where scope = @Scope", new { Scope = $"stock:{widget.Id:N}" })));
    }
}
