using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>
/// Npgsql's error for a connection string it cannot read quotes the string, password included.
/// Whatever the factory throws ends up in a log, so none of that may be in it.
/// </summary>
public class NpgsqlConnectionFactoryTests
{
    private const string ProbePassword = "replace-me-locally";

    [Theory]
    // The URL form database providers hand out, which Npgsql does not accept.
    [InlineData("postgresql://probe_user:" + ProbePassword + "@db.example.test/probe?sslmode=require")]
    // An unquoted password with a semicolon in it: the rest is read as a setting name.
    [InlineData("Host=127.0.0.1;Database=probe;Username=probe_user;Password=abc;" + ProbePassword + "=1")]
    public async Task An_unreadable_connection_string_is_not_in_the_exception(string unreadable)
    {
        var factory = new NpgsqlConnectionFactory(unreadable);

        var thrown = await Assert.ThrowsAsync<ArgumentException>(() => factory.OpenAsync(CancellationToken.None));

        Assert.Equal(NpgsqlConnectionFactory.UnreadableConnectionString, thrown.Message);

        // ToString is what a logger prints, inner exceptions included.
        Assert.DoesNotContain(ProbePassword, thrown.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_refused_connection_keeps_its_own_error()
    {
        // Port 1 on loopback refuses immediately. This message is the one an operator needs.
        var factory = new NpgsqlConnectionFactory(
            $"Host=127.0.0.1;Port=1;Database=nope;Username=u;Password={Guid.NewGuid():N};Timeout=1");

        var thrown = await Assert.ThrowsAsync<Npgsql.NpgsqlException>(() => factory.OpenAsync(CancellationToken.None));

        Assert.Contains("127.0.0.1:1", thrown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/" + ProbePassword)]
    [InlineData("/~!~")] // no letters or digits to recognise it by
    public async Task A_host_that_looks_like_a_socket_path_is_not_repeated(string host)
    {
        // Npgsql takes a leading '/' for a socket path, so a password typed there parses fine.
        var factory = new NpgsqlConnectionFactory($"Host={host};Port=1;Database=nope;Username=u;Timeout=1");

        var thrown = await Assert.ThrowsAsync<Npgsql.NpgsqlException>(() => factory.OpenAsync(CancellationToken.None));

        Assert.DoesNotContain(host.Split('/')[1], thrown.ToString(), StringComparison.OrdinalIgnoreCase);

        // A real socket path that does not answer still says what kind of failure it was.
        Assert.Contains("SocketException", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_socket_path_anywhere_in_a_list_of_hosts_is_not_repeated()
    {
        var failure = new Npgsql.NpgsqlException("Failed to connect to /" + ProbePassword);

        var safe = ConnectionFailure.WithoutSettings(failure, $"Host=127.0.0.1, /{ProbePassword};Database=nope");

        Assert.DoesNotContain(ProbePassword, safe.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("db")]
    [InlineData("ep-probe-123456-pooler.us-east-2.aws.example.test")]
    [InlineData("db.example.test:5433")]
    [InlineData("first.example.test:5432, second.example.test")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]:5432")]
    [InlineData("/var/run/postgresql")]
    public void Every_ordinary_kind_of_host_is_accepted(string host)
        => Assert.True(ConnectionFailure.IsReadable($"Host={host};Database=probe"));

    [Fact]
    public void A_server_message_that_repeats_no_setting_is_kept_whole()
    {
        // The kind of refusal only the text explains: the SQLSTATE says "internal error".
        const string quota = "Your account or project has exceeded the compute time quota.";

        var safe = ConnectionFailure.WithoutSettings(
            new Npgsql.PostgresException(quota, "FATAL", "FATAL", "XX000"),
            "Host=127.0.0.1;Database=probe;Username=probe_user;Password=" + ProbePassword);

        Assert.Equal($"XX000: {quota}", safe.Message);
    }

    [Fact]
    public void A_name_the_server_cut_short_is_still_recognised()
    {
        // PostgreSQL keeps 63 bytes of a name, so a longer value comes back incomplete.
        var longName = new string('x', 30) + new string('y', 40);

        var safe = ConnectionFailure.WithoutSettings(
            new Npgsql.PostgresException($"no access for \"{longName[..63]}\"", "FATAL", "FATAL", "28000"),
            $"Host=127.0.0.1;Database=probe;Username={longName}");

        Assert.DoesNotContain("xxx", safe.Message, StringComparison.Ordinal);
        Assert.Contains("28000", safe.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_client_error_that_repeats_a_setting_keeps_only_its_kind()
    {
        // An operating system may name the host it could not find.
        var notFound = new Npgsql.NpgsqlException(
            "Name does not resolve: " + ProbePassword,
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound));

        var safe = ConnectionFailure.WithoutSettings(notFound, $"Host={ProbePassword};Database=probe");

        Assert.DoesNotContain(ProbePassword, safe.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SocketException HostNotFound", safe.Message, StringComparison.Ordinal);
    }
}
