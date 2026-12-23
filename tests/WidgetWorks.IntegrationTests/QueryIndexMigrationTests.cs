using Dapper;
using Npgsql;
using WidgetWorks.Infrastructure.Migrations;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>Migration 0018: the indexes exist, fit the queries they are for, and can be applied again.</summary>
[Collection(PostgresCollection.Name)]
public class QueryIndexMigrationTests(PostgresFixture db)
{
    [Theory]
    [InlineData("ix_orders_payment_reference", "(text, text)", "'Mock', 'pi_1'",
        "select id from orders where payment_provider = $1 and payment_reference = $2")]
    [InlineData("ix_orders_created_at", "(int)", "100",
        "select id from orders order by created_at desc limit $1")]
    [InlineData("ix_order_items_widget", "(uuid)", "gen_random_uuid()",
        "select count(*) from order_items where widget_id = $1")]
    [InlineData("ux_cart_items_cart_widget", "(uuid)", "gen_random_uuid()",
        "select id from cart_items where cart_id = $1 order by added_at")]
    public async Task Each_query_can_use_its_index(string index, string types, string values, string query)
    {
        await using var connection = await OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();

        // The tables here are nearly empty, where reading them whole is always cheapest, so that is
        // ruled out and what is left is whether the index fits. The generic plan is the stricter one:
        // it cannot look at the values.
        await connection.ExecuteAsync(
            "set local enable_seqscan = off; set local enable_sort = off; set local plan_cache_mode = force_generic_plan",
            transaction: tx);
        var name = "q_" + Guid.NewGuid().ToString("N");
        await connection.ExecuteAsync($"prepare {name}{types} as {query}", transaction: tx);
        var plan = await connection.QueryAsync<string>($"explain (costs off) execute {name}({values})", transaction: tx);

        Assert.Contains(index, string.Join('\n', plan));
    }

    [Fact]
    public async Task It_brings_an_older_database_up_to_date_and_can_run_twice()
    {
        await using var connection = await OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        var migrated = await IndexesAsync(connection);

        await connection.ExecuteAsync(
            @"drop index ix_orders_payment_reference, ix_orders_created_at, ix_order_items_widget;
              create index ix_cart_items_cart on cart_items (cart_id)",
            transaction: tx);
        Assert.NotEqual(migrated, await IndexesAsync(connection));

        await connection.ExecuteAsync(Script(), transaction: tx);
        await connection.ExecuteAsync(Script(), transaction: tx);

        Assert.Equal(migrated, await IndexesAsync(connection));
        Assert.DoesNotContain(migrated, i => i.Contains("ix_cart_items_cart", StringComparison.Ordinal));

        // One reference on two orders must not be able to stop the migration.
        Assert.DoesNotContain(migrated, i => i.Contains("unique index ix_orders_payment_reference", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<List<string>> IndexesAsync(NpgsqlConnection connection)
        => (await connection.QueryAsync<string>(
            "select indexdef from pg_indexes where schemaname = 'public' order by indexname")).ToList();

    private static string Script()
    {
        var assembly = typeof(MigrationRunner).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .Single(n => n.EndsWith("0018_QueryIndexes.sql", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
