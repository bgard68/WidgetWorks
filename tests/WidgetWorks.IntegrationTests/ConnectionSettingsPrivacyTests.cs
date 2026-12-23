using Npgsql;
using WidgetWorks.Infrastructure.Migrations;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// A real server's half of keeping connection settings out of the log. Here the connection string is
/// well formed, so it reaches PostgreSQL, whose error then quotes the setting it did not like.
/// </summary>
[Collection(PostgresCollection.Name)]
public class ConnectionSettingsPrivacyTests(PostgresFixture db)
{
    private const string Misplaced = "replace-me-canary";

    // What to look for: PostgreSQL turns the dashes in an option name into underscores.
    private const string Telltale = "canary";

    private string With(Action<NpgsqlConnectionStringBuilder> change)
    {
        var builder = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        change(builder);
        return builder.ConnectionString;
    }

    [Theory]
    [InlineData("Username", "probe_user:" + Misplaced, "28P01")]
    [InlineData("Database", Misplaced, "3D000")]
    [InlineData("Options", "-c " + Misplaced + "=1", "42704")]
    [InlineData("Timezone", Misplaced, "22023")]
    public async Task A_refused_login_keeps_its_code_and_drops_the_setting(string key, string value, string sqlState)
    {
        var factory = new NpgsqlConnectionFactory(With(b => b[key] = value));

        var thrown = await Assert.ThrowsAsync<PostgresException>(() => factory.OpenAsync(CancellationToken.None));

        // ToString is what a logger prints, inner exceptions included.
        Assert.DoesNotContain(Telltale, thrown.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(sqlState, thrown.SqlState);
        Assert.Contains(sqlState, thrown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Username", "probe_user:" + Misplaced, "28P01")]
    [InlineData("Options", "-c " + Misplaced + "=1", "42704")]
    public void A_failed_migration_says_the_code_and_not_the_setting(string key, string value, string sqlState)
    {
        var said = Capture(log =>
        {
            var outcome = MigrationRunner.TryRun(
                With(b => b[key] = value), maxAttempts: 2, firstDelay: TimeSpan.FromMilliseconds(1), log: log);

            Assert.False(outcome.Successful);
            Assert.Equal(nameof(PostgresException), outcome.ErrorType);
            Assert.Contains(sqlState, outcome.Error, StringComparison.Ordinal);
            log(outcome.Error!);
        });

        Assert.DoesNotContain(Telltale, said, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_successful_migration_reports_progress_and_no_connection_settings()
    {
        var said = Capture(log => Assert.True(MigrationRunner.TryRun(db.ConnectionString, log: log).Successful));

        // DbUp prints the connection string by default, masking only the Password key.
        Assert.DoesNotContain("Host=", said, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Username=", said, StringComparison.OrdinalIgnoreCase);

        // What it is doing is still worth having.
        Assert.Contains("Beginning database upgrade", said, StringComparison.Ordinal);
    }

    /// <summary>Everything written to the console or to the log callback while <paramref name="act"/> ran.</summary>
    private static string Capture(Action<Action<string>> act)
    {
        // Safe to swap: every class in this project shares one collection, so nothing runs beside it.
        var original = Console.Out;
        using var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            act(captured.WriteLine);
        }
        finally
        {
            Console.SetOut(original);
        }

        return captured.ToString();
    }
}
