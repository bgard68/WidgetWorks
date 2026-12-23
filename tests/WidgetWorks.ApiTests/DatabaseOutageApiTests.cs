using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using WidgetWorks.Infrastructure.Persistence;
using WidgetWorks.WebApi.Diagnostics;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// What the API says when its database is gone.
///
/// This is the one failure the app is built to survive rather than exit on — startup deliberately
/// does not throw, so the process stays up and the probes carry the bad news instead. That makes the
/// outage responses a real contract: a platform probe decides whether to route traffic here from
/// them, and an operator diagnoses from them.
///
/// It is also the moment a service is most likely to leak. The connection failure underneath these
/// responses knows the host, the database name and the username, and every endpoint below is
/// anonymous — so each test asserts both what the caller is told and what they are not.
/// </summary>
[Collection(OfflineApiCollection.Name)]
public sealed class DatabaseOutageApiTests(OfflineApiFixture offline)
{
    private HttpClient Client => offline.Client;

    [Fact]
    public async Task Liveness_MigrationFailedAtStartup_Reports503WithoutTheConnectionString()
    {
        // Act — the probe the provisioning script watches on first boot.
        var response = await Client.GetAsync("/health");
        var body = await response.Content.ReadAsStringAsync();

        // Assert — the process is up, so it can answer; the answer is that it is not healthy.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal("unhealthy", json.GetProperty("status").GetString());
        Assert.Equal("database migration failed", json.GetProperty("reason").GetString());

        // How a deploy tells "the new build is up but unhealthy" from Azure's own 503.
        Assert.Equal(BuildIdTests.RunningBuild, json.GetProperty("build").GetString());

        // The detail field exists to make this diagnosable, which is exactly why it must not carry
        // the credentials out to an anonymous caller.
        Assert.DoesNotContain(OfflineApiFixture.ProbeRole, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Password", body, StringComparison.OrdinalIgnoreCase);

        // Nor where the database is. The type name says what kind of failure it was; the message,
        // which names the host and port, is for the log.
        Assert.Equal(nameof(NpgsqlException), json.GetProperty("detail").GetString());
        Assert.DoesNotContain(OfflineApiFixture.ProbeHost, body, StringComparison.Ordinal);
        Assert.DoesNotContain(OfflineApiFixture.ProbeDatabase, body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Startup_MigrationFailed_LogsTheFullReasonForTheOperator()
    {
        // The other half of keeping the reason out of /health: it has to be somewhere.
        var entry = Assert.Single(offline.Log.Entries, e => e.Level == LogLevel.Critical).Message;

        Assert.Contains($"Failed to connect to {OfflineApiFixture.ProbeHost}:1", entry, StringComparison.Ordinal);

        // The type is what /health shows, so an operator can match the two.
        Assert.Contains(nameof(NpgsqlException), entry, StringComparison.Ordinal);
        Assert.DoesNotContain(OfflineApiFixture.ProbePassword, entry, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Readiness_DatabaseUnreachable_Reports503WithTheExceptionTypeAndNothingElse()
    {
        // Act — the probe the platform routes traffic on.
        var response = await Client.GetAsync("/health/ready");
        var body = await response.Content.ReadAsStringAsync();

        // Assert — a 503 is what stops traffic arriving at an instance that cannot serve it.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal("not ready", json.GetProperty("status").GetString());
        Assert.Equal("unreachable", json.GetProperty("database").GetString());

        // The type name is enough to tell a refused connection from a timeout or an auth failure.
        // The message is not, because it names the host and the user.
        Assert.EndsWith("Exception", json.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(OfflineApiFixture.ProbeRole, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OfflineApiFixture.ProbeDatabase, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OfflineApiFixture.ProbeHost, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnhandledException_AnonymousCatalogRequest_Returns500WithAMatchingCorrelationIdAndNoDetail()
    {
        // Act — two storefront endpoints that fail for different reasons underneath: a listing
        // query and a single-row lookup.
        var response = await Client.GetAsync("/catalog/widgets");
        var body = await response.Content.ReadAsStringAsync();
        var otherBody = await (await Client.GetAsync($"/catalog/widgets/{Guid.Empty}")).Content.ReadAsStringAsync();

        // Assert — a generic 500 whose only specific content is the reference the caller can quote.
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        var json = JsonDocument.Parse(body).RootElement;
        var otherJson = JsonDocument.Parse(otherBody).RootElement;

        // Asserted as an invariant across two different failures rather than against the copy
        // itself: the message must not vary with the exception, which is the property that stops it
        // describing the fault. Pinning the sentence would fail on a wording change instead.
        Assert.Equal(otherJson.GetProperty("error").GetString(), json.GetProperty("error").GetString());

        // The id in the body and the id on the header have to be the same value, or a customer
        // quoting one of them cannot be matched to the log line carrying the other.
        var header = Assert.Single(response.Headers.GetValues(CorrelationId.HeaderName));
        Assert.Equal(header, json.GetProperty("correlationId").GetString());
        Assert.NotEmpty(header);

        // ...and the two failures must still be distinguishable to us, so the ids differ.
        Assert.NotEqual(otherJson.GetProperty("correlationId").GetString(), json.GetProperty("correlationId").GetString());

        // An exception message here would name the host, the database and the driver.
        Assert.DoesNotContain("Npgsql", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OfflineApiFixture.ProbeRole, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OfflineApiFixture.ProbeHost, body, StringComparison.Ordinal);
        Assert.DoesNotContain("stack", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnhandledException_CallerSuppliesACorrelationId_EchoesTheirIdBackOnTheFailure()
    {
        // Arrange — a caller correlating a request across their own logs and ours.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/catalog/widgets");
        request.Headers.Add(CorrelationId.HeaderName, "outage-trace-42");

        // Act
        var response = await Client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        // Assert — the failure path keeps their id rather than minting a new one, so the id they
        // already logged is the id our log line carries.
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("outage-trace-42", json.GetProperty("correlationId").GetString());
        Assert.Equal("outage-trace-42", Assert.Single(response.Headers.GetValues(CorrelationId.HeaderName)));
    }
}

/// <summary>
/// A failed migration's message repeats text from outside the process: whatever answered on the
/// database's port. A line break in it must not start a second log entry.
///
/// Outside the shared collection so its own startup backoff runs alongside the other suites.
/// </summary>
public sealed class DatabaseOutageLogTests
{
    [Fact]
    public async Task Startup_LineBreakInTheFailureMessage_CannotForgeALogEntry()
    {
        // Arrange — a server that refuses every login with a line break in its reason.
        using var server = new RefusingDatabase("refused\r\nfatal: forged entry");
        var log = new StartupLog();
        await using var factory = OfflineApiFixture.CreateFactory(
            $"Host=127.0.0.1;Port={server.Port};Database=nope;Username=nobody;Timeout=5;" +
            "SSL Mode=Disable;GSS Encryption Mode=Disable",
            log);

        // Act — creating the client boots the host, which attempts the migration.
        using var client = factory.CreateClient();

        // Assert — both the retry warnings and the final entry, each still carrying the text itself.
        var entries = log.Entries
            .Where(e => e.Message.Contains("forged entry", StringComparison.Ordinal))
            .ToList();
        Assert.Contains(entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(entries, e => e.Level == LogLevel.Critical);
        Assert.All(entries, e => Assert.DoesNotContain(e.Message, char.IsControl));
    }

    /// <summary>
    /// Speaks just enough of PostgreSQL's protocol to refuse a login: whatever arrives first is
    /// answered with one ErrorResponse. A real server cannot be made to say arbitrary text.
    /// </summary>
    private sealed class RefusingDatabase : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly byte[] _refusal;

        public RefusingDatabase(string reason)
        {
            // Each field is a one-letter code and a zero-terminated value; one more zero ends the list.
            var fields = Encoding.UTF8.GetBytes($"SFATAL\0VFATAL\0CXX000\0M{reason}\0\0");
            var length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, fields.Length + length.Length);
            _refusal = [(byte)'E', .. length, .. fields];

            _listener.Start();
            _ = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Dispose() => _listener.Dispose();

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    _ = await stream.ReadAsync(new byte[1024]);
                    await stream.WriteAsync(_refusal);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                // Dispose stops the listener, which ends a pending accept this way. If it happened
                // earlier instead, the refusal never arrives and the test's assertions fail.
            }
        }
    }
}

/// <summary>
/// The API booted with a connection string that Npgsql cannot read. Its own exception quotes the
/// string back, password included, and every failed request logs the exception it hit.
/// </summary>
public sealed class UnreadableConnectionStringTests
{
    [Fact]
    public async Task FailedRequests_ConnectionStringIsAUrl_NeverLogThePassword()
    {
        // Arrange — the URL form database providers hand out.
        const string pastedUrl =
            "postgresql://probe_user:" + OfflineApiFixture.ProbePassword + "@db.example.test/probe?sslmode=require";
        var log = new StartupLog();
        await using var factory = OfflineApiFixture.CreateFactory(pastedUrl, log);
        using var client = factory.CreateClient();

        // Act — the two paths that log a failed connection: the probe, and the exception handler.
        var ready = await client.GetAsync("/health/ready");
        var catalog = await client.GetAsync("/catalog/widgets");

        // Assert — the type still reaches the probe's caller.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, catalog.StatusCode);
        var body = await ready.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(nameof(ArgumentException), body.GetProperty("reason").GetString());

        // Both failures were logged with what to fix...
        var failures = log.Entries.Where(e => e.Error is not null).ToList();
        Assert.Contains(failures, e => e.Message.StartsWith("Readiness check failed", StringComparison.Ordinal));
        Assert.Contains(failures, e => e.Message.Contains("/catalog/widgets", StringComparison.Ordinal));
        Assert.All(failures, e => Assert.Contains(
            NpgsqlConnectionFactory.UnreadableConnectionString, e.Error, StringComparison.Ordinal));

        // ...and nothing logged since the process started repeats the password.
        Assert.All(log.Entries, e => Assert.DoesNotContain(
            OfflineApiFixture.ProbePassword, e.Message + e.Error, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// The password is only recognisable as one while it sits under its own key. These are the mistakes
/// that put it somewhere else, each checked against everything the process says: the log, the
/// console that libraries write to directly, and the responses.
/// </summary>
[Collection(ConsoleCaptureCollection.Name)]
public sealed class MisplacedPasswordTests
{
    private const string Password = OfflineApiFixture.ProbePassword;

    [Theory]
    [InlineData("a URL", "postgresql://probe_user:" + Password + "@db.example.test/probe?sslmode=require")]
    [InlineData("a URL in the host", "Host=postgresql://probe_user:" + Password + "@db.example.test/probe;Database=probe")]
    [InlineData("the rest of a URL in the host", "Host=//probe_user:" + Password + "@db.example.test/probe;Database=probe")]
    [InlineData("the middle of a URL in the host", "Host=probe_user:" + Password + "@127.0.0.1;Database=probe")]
    [InlineData("in the host's port", "Host=probe_user:" + Password + ";Database=probe")]
    [InlineData("an unquoted semicolon", "Host=127.0.0.1;Database=probe;Username=probe_user;Password=abc;" + Password + "=1")]
    [InlineData("in the port", "Host=127.0.0.1;Database=probe;Port=" + Password)]
    [InlineData("as an unknown key", "Host=127.0.0.1;Database=probe;" + Password + "=1")]
    public async Task Startup_And_FailedRequests_NeverRepeatThePassword(string mistake, string connectionString)
    {
        var log = new StartupLog();
        using var console = new ConsoleCapture();
        await using var factory = OfflineApiFixture.CreateFactory(connectionString, log);
        using var client = factory.CreateClient();

        var responses = new List<string>();
        foreach (var path in new[] { "/health", "/health/ready", "/catalog/widgets" })
        {
            var response = await client.GetAsync(path);
            Assert.False(response.IsSuccessStatusCode, $"{path} succeeded with {mistake}");
            responses.Add(response.Headers + await response.Content.ReadAsStringAsync());
        }

        Assert.All(responses, r => Assert.DoesNotContain(Password, r, StringComparison.OrdinalIgnoreCase));
        Assert.All(log.Entries, e => Assert.DoesNotContain(
            Password, e.Message + e.Error, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Password, console.Text, StringComparison.OrdinalIgnoreCase);

        // Silence would pass the checks above, so the operator must still have been told.
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Critical
            && e.Message.Contains(NpgsqlConnectionFactory.UnreadableConnectionString, StringComparison.Ordinal));
    }
}

/// <summary>Holds what is written to the console, which is process-wide, until disposed.</summary>
public sealed class ConsoleCapture : IDisposable
{
    private readonly TextWriter _original = Console.Out;
    private readonly StringWriter _captured = new();

    public ConsoleCapture() => Console.SetOut(_captured);

    public string Text => _captured.ToString();

    public void Dispose() => Console.SetOut(_original);
}

/// <summary>Runs alone, because the console it captures is shared by every test in the process.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleCaptureCollection
{
    public const string Name = "console-capture";
}

/// <summary>
/// Records what the app logged, so a test can read what an operator would. <c>Error</c> is the whole
/// exception as a logger prints it: type, message, inner exceptions and stack.
/// </summary>
public sealed class StartupLog : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message, string? Error)> _entries = new();

    public IReadOnlyCollection<(LogLevel Level, string Message, string? Error)> Entries => _entries;

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
        => _entries.Enqueue((logLevel, formatter(state, exception), exception?.ToString()));

    public void Dispose()
    {
        // Nothing to release; the interface requires it.
    }
}

/// <summary>
/// The API booted against a database that is not there.
///
/// Its own fixture rather than a variant of <see cref="ApiFixture"/> because startup retries the
/// migration with exponential backoff before conceding, which costs roughly fifteen seconds. xUnit
/// builds a fresh test-class instance per test, so paying that per test would have made one small
/// suite the slowest thing in the run; a collection fixture pays it once and xUnit disposes it.
/// </summary>
public sealed class OfflineApiFixture : IAsyncLifetime
{
    /// <summary>The host this instance is pointed at.</summary>
    public const string ProbeHost = "127.0.0.1";

    /// <summary>The database name it will fail to reach.</summary>
    public const string ProbeDatabase = "ww_outage_probe";

    /// <summary>The role it will fail to connect as.</summary>
    public const string ProbeRole = "outage_probe_user";

    /// <summary>The password it will never get to send.</summary>
    public const string ProbePassword = "replace-me-locally";

    /// <summary>
    /// Port 1 refuses immediately rather than hanging, so the outage is instant. The values
    /// above are deliberately distinctive and named rather than inlined: they are what the leak
    /// assertions search for, and a test quoting them reads as an assertion about this host instead
    /// of a magic string that has to be kept in step with a connection string defined elsewhere.
    /// </summary>
    private const string UnreachableDatabase =
        $"Host={ProbeHost};Port=1;Database={ProbeDatabase};Username={ProbeRole};" +
        $"Password={ProbePassword};Timeout=1;Command Timeout=1";

    // Same 'test-signing-key' prefix ApiFixture uses, which keeps the throwaway value out of the
    // gitleaks gate. Startup binds JwtOptions, so the host will not boot without one.
    private const string SigningKey = "test-signing-key-outage-suite-0123456789abcdef";

    private WebApplicationFactory<Program> _factory = null!;

    public HttpClient Client { get; private set; } = null!;

    public StartupLog Log { get; } = new();

    public static WebApplicationFactory<Program> CreateFactory(string connectionString, StartupLog log)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment(Environments.Production);
            host.UseSetting("ConnectionStrings:WidgetWorks", connectionString);
            host.UseSetting("Jwt:SigningKey", SigningKey);
            host.ConfigureLogging(logging => logging.AddProvider(log));
        });

    public Task InitializeAsync()
    {
        _factory = CreateFactory(UnreachableDatabase, Log);

        Client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        await _factory.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class OfflineApiCollection : ICollectionFixture<OfflineApiFixture>
{
    public const string Name = "offline-api";
}
