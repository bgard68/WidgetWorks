using Dapper;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Users;
using WidgetWorks.Infrastructure.Migrations;
using WidgetWorks.Infrastructure.Persistence;
using WidgetWorks.Infrastructure.Seeding;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// Startup behaviour: migrations and the demo seed. Both run on every boot, so the property that
/// matters is idempotence — a second start must not duplicate an account or a widget, or reset a
/// password someone changed. The demo widgets are the exception: a start puts them back.
/// </summary>
[Collection(PostgresCollection.Name)]
public class SeederAndMigrationTests(PostgresFixture db)
{
    private UserRepository Users => new(db.Connections);

    private static SeedOptions Options(string suffix) => new()
    {
        DemoAdminEmail = $"admin-{suffix}@widgetworks.test",
        DemoAdminPassword = "DemoAdmin!Change01",
        DemoCustomerEmail = $"demo-{suffix}@widgetworks.test",
        DemoCustomerPassword = "DemoUser!Change01",
        DemoManagerEmail = $"manager-{suffix}@widgetworks.test",
        DemoManagerPassword = "DemoManager!Change01",
    };

    private DbSeeder Seeder => new(db.Connections, new PlainHasher(), TimeProvider.System);

    [Fact]
    public async Task Seeding_creates_all_three_roles()
    {
        var options = Options(Guid.NewGuid().ToString("N")[..8]);

        await Seeder.SeedAsync(options, CancellationToken.None);

        var admin = await Users.GetByNormalizedEmailAsync(options.DemoAdminEmail.ToUpperInvariant(), CancellationToken.None);
        var manager = await Users.GetByNormalizedEmailAsync(options.DemoManagerEmail.ToUpperInvariant(), CancellationToken.None);
        var customer = await Users.GetByNormalizedEmailAsync(options.DemoCustomerEmail.ToUpperInvariant(), CancellationToken.None);

        Assert.Equal(UserRoles.Administrator, admin!.Role);
        Assert.Equal(UserRoles.Manager, manager!.Role);
        Assert.Equal(UserRoles.Customer, customer!.Role);
    }

    [Fact]
    public async Task Seeding_names_all_three_demo_accounts()
    {
        var options = Options(Guid.NewGuid().ToString("N")[..8]);

        await Seeder.SeedAsync(options, CancellationToken.None);

        var admin = await Users.GetByNormalizedEmailAsync(options.DemoAdminEmail.ToUpperInvariant(), CancellationToken.None);
        var manager = await Users.GetByNormalizedEmailAsync(options.DemoManagerEmail.ToUpperInvariant(), CancellationToken.None);
        var customer = await Users.GetByNormalizedEmailAsync(options.DemoCustomerEmail.ToUpperInvariant(), CancellationToken.None);

        Assert.Equal("Demo Administrator", admin!.DisplayName);
        Assert.Equal("Demo Manager", manager!.DisplayName);
        Assert.Equal("Demo Customer", customer!.DisplayName);
    }

    [Fact]
    public async Task Seeding_names_demo_accounts_that_already_existed_without_one()
    {
        // The case that actually matters. Every database already running has all three rows, and
        // the insert above is skipped for an account that exists — so without the backfill the
        // greeting would stay "Hello, there" on exactly the deployments anyone is looking at.
        var options = Options(Guid.NewGuid().ToString("N")[..8]);
        await Seeder.SeedAsync(options, CancellationToken.None);

        using (var db1 = await db.Connections.OpenAsync(CancellationToken.None))
        {
            await db1.ExecuteAsync(
                "update users set display_name = null where normalized_email = @Email",
                new { Email = options.DemoCustomerEmail.ToUpperInvariant() });
        }

        await Seeder.SeedAsync(options, CancellationToken.None);

        var customer = await Users.GetByNormalizedEmailAsync(options.DemoCustomerEmail.ToUpperInvariant(), CancellationToken.None);
        Assert.Equal("Demo Customer", customer!.DisplayName);
    }

    [Fact]
    public async Task The_backfill_leaves_a_name_someone_chose_alone()
    {
        // The other half: filling a blank is help, overwriting a deliberate choice is not. Without
        // the `display_name is null` guard this would reset the name on every restart.
        var options = Options(Guid.NewGuid().ToString("N")[..8]);
        await Seeder.SeedAsync(options, CancellationToken.None);

        using (var db1 = await db.Connections.OpenAsync(CancellationToken.None))
        {
            await db1.ExecuteAsync(
                "update users set display_name = 'Chosen Name' where normalized_email = @Email",
                new { Email = options.DemoManagerEmail.ToUpperInvariant() });
        }

        await Seeder.SeedAsync(options, CancellationToken.None);

        var manager = await Users.GetByNormalizedEmailAsync(options.DemoManagerEmail.ToUpperInvariant(), CancellationToken.None);
        Assert.Equal("Chosen Name", manager!.DisplayName);
    }

    [Fact]
    public async Task Every_seeded_demo_account_is_protected_not_just_the_administrator()
    {
        var options = Options(Guid.NewGuid().ToString("N")[..8]);

        await Seeder.SeedAsync(options, CancellationToken.None);

        // All three, because all three have published passwords. The manager and customer used to be
        // unprotected, which left their passwords changeable — and the seeder is insert-if-absent, so a
        // changed one would never have been restored.
        foreach (var email in new[] { options.DemoAdminEmail, options.DemoManagerEmail, options.DemoCustomerEmail })
        {
            var user = await Users.GetByNormalizedEmailAsync(email.ToUpperInvariant(), CancellationToken.None);
            Assert.True(user!.IsProtectedAdmin, $"{email} should be protected");
        }
    }

    [Fact]
    public async Task Seeding_twice_does_not_duplicate_an_account()
    {
        var options = Options(Guid.NewGuid().ToString("N")[..8]);

        await Seeder.SeedAsync(options, CancellationToken.None);
        var first = await Users.GetByNormalizedEmailAsync(options.DemoAdminEmail.ToUpperInvariant(), CancellationToken.None);

        await Seeder.SeedAsync(options, CancellationToken.None);
        var second = await Users.GetByNormalizedEmailAsync(options.DemoAdminEmail.ToUpperInvariant(), CancellationToken.None);

        // Same row, not a second one — the unique index would have thrown on a blind insert.
        Assert.Equal(first!.Id, second!.Id);
    }

    [Fact]
    public async Task A_demo_password_cannot_be_changed_at_all()
    {
        var options = Options(Guid.NewGuid().ToString("N")[..8]);
        await Seeder.SeedAsync(options, CancellationToken.None);

        var user = await Users.GetByNormalizedEmailAsync(options.DemoCustomerEmail.ToUpperInvariant(), CancellationToken.None);
        var original = user!.PasswordHash;
        user.PasswordHash = "plain:changed-by-a-visitor";

        // Stronger than the guarantee this replaced. The seeder being insert-if-absent meant it would
        // never restore a changed password, so "the seeder leaves it alone" was cold comfort — the real
        // answer is that the change never lands. Enforced by the database, so a stray UPDATE cannot do
        // it either.
        await Assert.ThrowsAnyAsync<Exception>(() => Users.UpdateAsync(user, CancellationToken.None));

        var after = await Users.GetByNormalizedEmailAsync(options.DemoCustomerEmail.ToUpperInvariant(), CancellationToken.None);
        Assert.Equal(original, after!.PasswordHash);
    }

    [Fact]
    public async Task Two_factor_cannot_be_enabled_on_a_demo_account()
    {
        var options = Options(Guid.NewGuid().ToString("N")[..8]);
        await Seeder.SeedAsync(options, CancellationToken.None);

        var user = await Users.GetByNormalizedEmailAsync(options.DemoAdminEmail.ToUpperInvariant(), CancellationToken.None);
        user!.TwoFactorEnabled = true;

        // The one action on a credentials-published demo that nothing recovers from: signing in would
        // then need a code only the enroller has, the recovery codes went only to them, and turning it
        // off needs a session nobody can get. Refused at the data layer as well as in the handler.
        await Assert.ThrowsAnyAsync<Exception>(() => Users.UpdateAsync(user, CancellationToken.None));

        Assert.False((await Users.GetByNormalizedEmailAsync(options.DemoAdminEmail.ToUpperInvariant(), CancellationToken.None))!.TwoFactorEnabled);
    }

    [Fact]
    public async Task The_demo_accounts_orders_are_marked_as_exhibits()
    {
        var options = Options(Guid.NewGuid().ToString("N")[..8]);
        await Seeder.SeedAsync(options, CancellationToken.None);

        using var conn = await db.Connections.OpenAsync(CancellationToken.None);

        // Showcase orders are not seeded at all; they were placed through the app, so they are found by
        // belonging to a demo account. Idempotent and run on every boot, which is what retro-fits the
        // flag onto a database that already holds them.
        var email = options.DemoCustomerEmail;
        var orderId = Guid.NewGuid();
        await conn.ExecuteAsync(
            @"insert into orders (id, order_number, email, ship_name, ship_line1, ship_city, ship_state,
                                  ship_postal_code, subtotal, shipping_method, shipping, tax_state, tax_rate,
                                  tax, total, status, created_at, updated_at)
              values (@Id, @Number, @Email, 'Demo', '1 Main St', 'Springfield', 'CA', '90001',
                      10, 'Standard', 0, 'CA', 0, 0, 10, 'Paid', now(), now())",
            new { Id = orderId, Number = "WW-EX-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), Email = email });

        await Seeder.SeedAsync(options, CancellationToken.None);

        Assert.True(await conn.ExecuteScalarAsync<bool>(
            "select is_protected from orders where id = @Id", new { Id = orderId }));
    }

    [Fact]
    public async Task An_account_with_no_configured_password_is_skipped_rather_than_created_open()
    {
        var options = Options(Guid.NewGuid().ToString("N")[..8]);
        options.DemoManagerPassword = string.Empty;

        await Seeder.SeedAsync(options, CancellationToken.None);

        Assert.Null(await Users.GetByNormalizedEmailAsync(options.DemoManagerEmail.ToUpperInvariant(), CancellationToken.None));
    }

    [Fact]
    public async Task Seeding_stocks_the_demo_catalog_and_repeats_safely()
    {
        var widgets = new WidgetRepository(db.Connections);
        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);

        var standard = await widgets.GetBySkuAsync("WW-001", CancellationToken.None);
        Assert.Equal("Standard Widget Block Cobalt", standard!.Name);
        Assert.Equal(9.99m, standard.Price);

        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);

        // Still one row per SKU after a second run. The search has to name a whole
        // product including its finish: each department seeds five shapes in three
        // finishes, so any shorter term matches several of them.
        Assert.Equal(1, await widgets.CountAsync(new WidgetQuery("Standard Widget Block Cobalt", true, 1, 50), CancellationToken.None));
    }

    [Fact]
    public void Migrations_are_journaled_so_a_second_run_is_a_no_op()
    {
        // The fixture already migrated this database; running again must succeed without
        // reapplying anything, which is what makes restart-on-crash safe.
        MigrationRunner.Run(db.ConnectionString);

        var outcome = MigrationRunner.TryRun(db.ConnectionString);
        Assert.True(outcome.Successful);
    }

    [Fact]
    public async Task Migrating_leaves_no_connection_open_on_the_admin_database()
    {
        // Named, so that connections of other tests are not counted.
        var name = "ww-leak-" + Guid.NewGuid().ToString("N")[..12];
        var named = new Npgsql.NpgsqlConnectionStringBuilder(db.ConnectionString) { ApplicationName = name }.ConnectionString;

        MigrationRunner.Run(named);
        MigrationRunner.Run(named);

        // The server takes a moment to notice that a connection was closed.
        using var conn = await db.Connections.OpenAsync(CancellationToken.None);
        var open = -1;
        for (var i = 0; i < 40 && open != 0; i++)
        {
            await Task.Delay(50);
            open = await conn.ExecuteScalarAsync<int>(
                "select count(*) from pg_stat_activity where application_name = @name and datname <> current_database()",
                new { name });
        }

        Assert.Equal(0, open);
    }

    [Fact]
    public void An_unreachable_database_is_reported_rather_than_thrown_at_startup()
    {
        var unreachable = "Host=localhost;Port=59999;Database=nope;Username=nobody;Password=nobody;Timeout=1";

        var outcome = MigrationRunner.TryRun(unreachable, maxAttempts: 2, firstDelay: TimeSpan.FromMilliseconds(1));

        // The behaviour that stops a free-tier container restart-looping and burning quota.
        Assert.False(outcome.Successful);
        Assert.NotNull(outcome.Error);
        Assert.Equal(2, outcome.Attempts);
    }

    [Fact]
    public async Task A_failing_script_is_reported_rather_than_thrown()
    {
        // A reachable server whose first migration cannot apply: DbUp reports the script error in
        // its result instead of throwing, and TryRun must surface that the same way it surfaces a
        // connection failure. Poisoning `users` with a view survives `create table if not exists`
        // (views share the relation namespace) but fails the index creation that follows.
        var poisoned = "ww_poison_" + Guid.NewGuid().ToString("N")[..12];
        var admin = new Npgsql.NpgsqlConnectionStringBuilder(db.ConnectionString) { Database = "postgres" }.ConnectionString;
        await using var connection = new Npgsql.NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using (var create = new Npgsql.NpgsqlCommand($"create database \"{poisoned}\"", connection))
        {
            await create.ExecuteNonQueryAsync();
        }

        var poisonedCs = new Npgsql.NpgsqlConnectionStringBuilder(db.ConnectionString) { Database = poisoned }.ConnectionString;
        try
        {
            await using (var target = new Npgsql.NpgsqlConnection(poisonedCs))
            {
                await target.OpenAsync();
                await using var poison = new Npgsql.NpgsqlCommand("create view users as select 'x' as normalized_email", target);
                await poison.ExecuteNonQueryAsync();
            }

            var outcome = MigrationRunner.TryRun(poisonedCs, maxAttempts: 1);

            Assert.False(outcome.Successful);
            Assert.NotNull(outcome.Error);
            Assert.Equal(nameof(Npgsql.PostgresException), outcome.ErrorType);

            // Which script and what the server said about it: nothing else reports either.
            Assert.Matches(@"\.sql: [0-9A-Z]{5}: .*users", outcome.Error);
            Assert.Equal(1, outcome.Attempts);
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            await using var drop = new Npgsql.NpgsqlCommand($"drop database if exists \"{poisoned}\" with (force)", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Realignment_migration_corrects_a_row_the_seeder_will_not_touch()
    {
        var widgets = new WidgetRepository(db.Connections);
        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);

        // Rewind WW-002 to what a database seeded before the rename still holds. The SKU was
        // reassigned to a different product, so name, description and price are all wrong --
        // and the seeder will never correct it, because the SKU exists.
        using (var conn = await db.Connections.OpenAsync(CancellationToken.None))
        {
            await conn.ExecuteAsync(
                @"update widgets
                     set name = 'Deluxe Widget',
                         description = 'Premium finish with a reinforced housing.',
                         price = 24.99
                   where upper(sku) = 'WW-002'");
        }

        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);
        var stillStale = await widgets.GetBySkuAsync("WW-002", CancellationToken.None);
        Assert.Equal("Deluxe Widget", stillStale!.Name);

        using (var conn = await db.Connections.OpenAsync(CancellationToken.None))
        {
            await conn.ExecuteAsync(RealignmentScript());
        }

        var fixedRow = await widgets.GetBySkuAsync("WW-002", CancellationToken.None);
        Assert.Equal("Standard Widget Rotary Cobalt", fixedRow!.Name);
        Assert.Equal("Dial-adjustable everyday widget.", fixedRow.Description);
        Assert.Equal(11.49m, fixedRow.Price);
    }

    [Fact]
    public async Task Realignment_migration_leaves_stock_alone_and_repeats_safely()
    {
        var widgets = new WidgetRepository(db.Connections);
        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);

        // Stock is operational -- it moves with orders and reservations, and forcing it back to a
        // seed figure could put quantity_on_hand below quantity_reserved and fail the check
        // constraint. The realignment corrects catalogue text and price only.
        using (var conn = await db.Connections.OpenAsync(CancellationToken.None))
        {
            await conn.ExecuteAsync("update widgets set quantity_on_hand = 7 where upper(sku) = 'WW-016'");
            await conn.ExecuteAsync(RealignmentScript());
            await conn.ExecuteAsync(RealignmentScript());
        }

        var widget = await widgets.GetBySkuAsync("WW-016", CancellationToken.None);
        Assert.Equal("Mini Widget Block Jade", widget!.Name);
        Assert.Equal(7, widget.QuantityOnHand);
    }

    [Theory]
    [InlineData("edited", "name = 'Rude Name', description = 'Rude text.', image_url = '/products/widget.svg'")]
    [InlineData("re-priced", "price = 0")]
    [InlineData("name only", "name = 'Rude Name'")]
    [InlineData("description only", "description = 'Rude text.'")]
    [InlineData("picture only", "image_url = '/products/widget.svg'")]
    [InlineData("archive mark only", "archived_at = now()")]
    [InlineData("hidden", "is_active = false")]
    [InlineData("archived", "is_active = false, archived_at = now()")]
    [InlineData("SKU taken over", "id = gen_random_uuid(), sku = 'ww-003', name = 'Stranger''s widget', description = '', price = 1, quantity_on_hand = 1")]
    public async Task Restoring_puts_a_demo_widget_back(string what, string damage)
    {
        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);
        await Seeder.RestoreDemoWidgetsAsync(CancellationToken.None);

        using var conn = await db.Connections.OpenAsync(CancellationToken.None);
        var before = await SnapshotAsync(conn, "WW-003");
        try
        {
            await conn.ExecuteAsync(
                $"update widgets set updated_at = '2020-01-01Z', {damage} where upper(sku) = 'WW-003'");

            var restored = await Seeder.RestoreDemoWidgetsAsync(CancellationToken.None);

            Assert.True(restored == 1, $"{what}: {restored} rows restored");
            var after = await SnapshotAsync(conn, "WW-003");
            Assert.Equal("Standard Widget Valve Cobalt", after.Name);
            Assert.Equal("Inline everyday widget with twin ports.", after.Description);
            Assert.Equal(12.99m, after.Price);
            Assert.Null(after.ImageUrl);
            Assert.True(after.IsActive);
            Assert.Null(after.ArchivedAt);
            Assert.True(after.UpdatedAt > DateTimeOffset.UtcNow.AddMinutes(-5), $"{what}: updated_at was not set");
        }
        finally
        {
            await PutBackAsync(conn, "WW-003", before);
        }
    }

    [Fact]
    public async Task Restoring_leaves_stock_reservations_and_a_visitors_own_widget_alone()
    {
        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);
        await Seeder.RestoreDemoWidgetsAsync(CancellationToken.None);

        using var conn = await db.Connections.OpenAsync(CancellationToken.None);
        var before = await SnapshotAsync(conn, "WW-004");
        var visitors = "VIS-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        try
        {
            // Hidden and archived as well, so every column the restore writes would show here.
            await conn.ExecuteAsync(
                @"insert into widgets (id, sku, name, description, image_url, price, is_active, quantity_on_hand,
                                       quantity_reserved, created_at, updated_at, archived_at)
                  values (gen_random_uuid(), @Sku, 'Visitor''s widget', 'Mine.', '/products/widget.svg', 3, false, 9, 2,
                          '2020-01-01Z', '2020-01-01Z', '2020-01-01Z')",
                new { Sku = visitors });
            var visitorsBefore = await SnapshotAsync(conn, visitors);

            await conn.ExecuteAsync(
                "update widgets set name = 'Rude Name', quantity_on_hand = 7, quantity_reserved = 5 where sku = 'WW-004'");

            Assert.Equal(1, await Seeder.RestoreDemoWidgetsAsync(CancellationToken.None));

            var restored = await SnapshotAsync(conn, "WW-004");
            Assert.Equal("Standard Widget Hub Cobalt", restored.Name);
            Assert.Equal((7, 5), (restored.QuantityOnHand, restored.QuantityReserved));
            Assert.Equal(visitorsBefore, await SnapshotAsync(conn, visitors));
        }
        finally
        {
            await conn.ExecuteAsync("delete from widgets where sku = @Sku", new { Sku = visitors });
            await PutBackAsync(conn, "WW-004", before);
        }
    }

    [Fact]
    public async Task Restoring_a_catalog_that_is_already_right_writes_nothing()
    {
        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);

        using var conn = await db.Connections.OpenAsync(CancellationToken.None);
        var before = await SnapshotAsync(conn, "WW-005");
        try
        {
            await conn.ExecuteAsync("update widgets set price = 0 where sku = 'WW-005'");
            Assert.True(await Seeder.RestoreDemoWidgetsAsync(CancellationToken.None) >= 1);

            // xmin changes with every write to a row, even one that stores the same values.
            const string versions = "select sku, updated_at, xmin::text from widgets order by sku";
            var first = (await conn.QueryAsync<(string, DateTime, string)>(versions)).ToList();

            Assert.Equal(0, await Seeder.RestoreDemoWidgetsAsync(CancellationToken.None));

            Assert.Equal(first, (await conn.QueryAsync<(string, DateTime, string)>(versions)).ToList());
        }
        finally
        {
            await PutBackAsync(conn, "WW-005", before);
        }
    }

    [Fact]
    public async Task A_demo_widget_whose_sku_is_in_another_case_does_not_stop_the_seeding()
    {
        await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);

        using var conn = await db.Connections.OpenAsync(CancellationToken.None);
        var before = await SnapshotAsync(conn, "WW-003");
        try
        {
            await conn.ExecuteAsync("update widgets set sku = 'ww-003' where upper(sku) = 'WW-003'");

            await Seeder.SeedAsync(Options(Guid.NewGuid().ToString("N")[..8]), CancellationToken.None);

            // Still the same single row: the snapshot throws if there are two.
            Assert.Equal(before with { Sku = "ww-003" }, await SnapshotAsync(conn, "WW-003"));
        }
        finally
        {
            await PutBackAsync(conn, "WW-003", before);
        }
    }

    private sealed record WidgetRow(
        Guid Id, string Sku, string Name, string Description, string? ImageUrl, decimal Price, bool IsActive,
        int QuantityOnHand, int QuantityReserved, DateTime UpdatedAt, DateTime? ArchivedAt);

    private static Task<WidgetRow> SnapshotAsync(System.Data.IDbConnection conn, string sku)
        => conn.QuerySingleAsync<WidgetRow>(
            @"select id, sku, name, description, image_url, price, is_active, quantity_on_hand, quantity_reserved,
                     updated_at, archived_at
              from widgets where upper(sku) = @sku",
            new { sku });

    /// <summary>The database is shared, so each of these tests leaves its widget as it found it.</summary>
    private static Task PutBackAsync(System.Data.IDbConnection conn, string sku, WidgetRow row)
        => conn.ExecuteAsync(
            @"update widgets
                 set id = @Id, sku = @Sku, name = @Name, description = @Description, image_url = @ImageUrl,
                     price = @Price, is_active = @IsActive, quantity_on_hand = @QuantityOnHand,
                     quantity_reserved = @QuantityReserved, updated_at = @UpdatedAt, archived_at = @ArchivedAt
               where upper(sku) = @Upper",
            new
            {
                row.Id,
                row.Sku,
                row.Name,
                row.Description,
                row.ImageUrl,
                row.Price,
                row.IsActive,
                row.QuantityOnHand,
                row.QuantityReserved,
                row.UpdatedAt,
                row.ArchivedAt,
                Upper = sku,
            });

    /// <summary>
    /// The realignment SQL, read from the same embedded resource DbUp deploys, so the test
    /// exercises the script that actually ships rather than a copy of it.
    /// </summary>
    private static string RealignmentScript()
    {
        var assembly = typeof(MigrationRunner).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .Single(n => n.EndsWith("0012_RealignDemoCatalog.sql", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Deterministic stand-in: the seeder only needs *a* hasher, not a slow one.</summary>
    private sealed class PlainHasher : IPasswordHasher
    {
        public string Hash(string password) => "plain:" + password;

        public bool Verify(string password, string hash) => hash == "plain:" + password;
    }
}
