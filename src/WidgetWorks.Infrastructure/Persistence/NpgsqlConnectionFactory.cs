using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Npgsql;

namespace WidgetWorks.Infrastructure.Persistence;

public interface IDbConnectionFactory
{
    Task<IDbConnection> OpenAsync(CancellationToken ct);
}

public sealed class NpgsqlConnectionFactory(string connectionString) : IDbConnectionFactory
{
    /// <summary>
    /// Said in place of any error about a connection string that cannot be used. Npgsql's own errors
    /// quote the part they stopped at, which can include the password.
    /// </summary>
    public const string UnreadableConnectionString =
        "The connection string could not be read. It must look like " +
        "Host=...;Database=...;Username=...;Password=..., not a postgresql:// URL, " +
        "and a value containing ';' must be quoted";

    private readonly bool _readable = ConnectionFailure.IsReadable(connectionString);

    public async Task<IDbConnection> OpenAsync(CancellationToken ct)
    {
        if (!_readable)
        {
            throw new ArgumentException(UnreadableConnectionString);
        }

        try
        {
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(ct);
            return connection;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The original is left out on purpose, not even as the inner exception: it can quote any
            // connection setting, and loggers print inner exceptions too.
            throw ConnectionFailure.WithoutSettings(ex, connectionString);
        }
    }
}

/// <summary>
/// Keeps the connection string out of whatever is said about a failed connection.
///
/// The password is only recognisable while it sits under its own key. Pasted into the host, the
/// username or an option it is an ordinary value, and both Npgsql and PostgreSQL quote values back.
/// So no setting is repeated, whichever key it is under.
/// </summary>
public static partial class ConnectionFailure
{
    /// <summary>
    /// Whether Npgsql can read the string and every host in it is one. A host is checked because
    /// Npgsql accepts nearly anything there, including most of a URL, and then quotes it.
    /// </summary>
    public static bool IsReadable(string connectionString)
    {
        try
        {
            var hosts = new NpgsqlConnectionStringBuilder(connectionString).Host;
            return !string.IsNullOrWhiteSpace(hosts) && hosts.Split(',').All(host => IsHost(host.Trim()));
        }
        catch (ArgumentException)
        {
            // How the builder reports a string it cannot parse. The answer is all the caller needs,
            // and the message is what must not be passed on.
            return false;
        }
    }

    /// <summary>
    /// The same failure, with its message replaced if it repeats any part of the connection string.
    /// A PostgreSQL error keeps its type and SQLSTATE, so a refused login still reads as one.
    /// </summary>
    public static Exception WithoutSettings(Exception failure, string connectionString)
    {
        if (failure is PostgresException refused)
        {
            var text = RepeatsASetting(refused.MessageText, connectionString)
                ? $"{Meaning(refused.SqlState)} (the server's message repeats a connection setting, so it is not shown)"
                : refused.MessageText;
            return new PostgresException(text, refused.Severity, refused.InvariantSeverity, refused.SqlState);
        }

        // Npgsql follows these words with the address it resolved, which an operator needs even when
        // it is also the host setting. A host starting with '/' is a socket path instead, which is
        // repeated as typed, and a password typed there looks no different.
        var showable = failure.Message.StartsWith("Failed to connect to ", StringComparison.Ordinal)
            ? !UsesASocketPath(connectionString)
            : !RepeatsASetting(failure.Message, connectionString);
        if (showable)
        {
            return new NpgsqlException(failure.Message);
        }

        var cause = failure.GetBaseException();
        var code = cause is SocketException socket ? $" {socket.SocketErrorCode}" : string.Empty;
        return new NpgsqlException(
            $"{cause.GetType().Name}{code} (its message repeats a connection setting, so it is not shown)");
    }

    private static bool UsesASocketPath(string connectionString)
        => new NpgsqlConnectionStringBuilder(connectionString).Host!.Split(',').Any(host => host.Trim().StartsWith('/'));

    /// <summary>A host name or address with an optional port, or the path of a socket.</summary>
    private static bool IsHost(string host)
        => host.StartsWith('/') ? !host.Contains('@') : IPAddress.TryParse(host, out _) || HostAndPort().IsMatch(host);

    [GeneratedRegex(@"^(\[[0-9A-Fa-f:.]+\]|[\w.-]+)(:[0-9]{1,5})?\z")]
    private static partial Regex HostAndPort();

    /// <summary>
    /// Compared word by word, not as whole values, because PostgreSQL does not always repeat a value
    /// exactly: it cuts long names short, and turns the dashes in an option name into underscores.
    /// It errs towards hiding: a message that only happens to use the same word is replaced too.
    /// </summary>
    private static bool RepeatsASetting(string message, string connectionString)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        var words = settings.Keys.Cast<string>()
            .Select(key => settings[key])
            .OfType<string>()
            .SelectMany(Words)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Words(message).Any(words.Contains);
    }

    /// <summary>The runs of letters and digits, cut to a length that a shortened name still matches.</summary>
    private static IEnumerable<string> Words(string text)
        => LettersAndDigits().Matches(text).Select(word => word.Value.Length > 16 ? word.Value[..16] : word.Value);

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex LettersAndDigits();

    /// <summary>What an operator needs from the refusals whose message always names a setting.</summary>
    private static string Meaning(string sqlState) => sqlState switch
    {
        PostgresErrorCodes.InvalidPassword => "the server rejected the username or password",
        PostgresErrorCodes.InvalidAuthorizationSpecification => "the server does not allow this login",
        PostgresErrorCodes.InvalidCatalogName => "the database does not exist",
        _ => "the server refused",
    };
}
