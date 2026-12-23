using System.Reflection;
using DbUp;
using DbUp.Engine.Output;
using Npgsql;
using WidgetWorks.Infrastructure.Persistence;

namespace WidgetWorks.Infrastructure.Migrations;

/// <summary>Result of a migration attempt — success, or why it failed and after how many tries.</summary>
/// <param name="Successful">Whether every migration is applied.</param>
/// <param name="Error">
/// Why it failed, for the log only: it can name the address that did not answer. It never repeats
/// another connection setting.
/// </param>
/// <param name="ErrorType">The exception's type name, which is safe to show an anonymous caller.</param>
/// <param name="Attempts">How many tries it took.</param>
public sealed record MigrationOutcome(bool Successful, string? Error, string? ErrorType, int Attempts)
{
    public static MigrationOutcome Ok(int attempts) => new(true, null, null, attempts);
}

public static class MigrationRunner
{
    /// <summary>
    /// Creates the database if needed and applies all embedded SQL migrations in order.
    /// Throws on failure — use this where failing fast is wanted (tests, local development).
    /// </summary>
    public static void Run(string connectionString)
    {
        var outcome = TryRun(connectionString, maxAttempts: 1);
        if (!outcome.Successful)
        {
            throw new InvalidOperationException($"Database migration failed. {outcome.Error}");
        }
    }

    /// <summary>
    /// Applies migrations, retrying with exponential backoff, and reports the outcome instead of
    /// throwing.
    ///
    /// Two problems this solves. A serverless database (Neon, or Azure SQL serverless) suspends
    /// when idle and takes seconds to wake, so the first attempt after a quiet period can fail
    /// against a perfectly healthy database — retrying absorbs that. And a genuinely bad
    /// connection string used to throw out of startup, which exits the process; a host then
    /// restarts it, it fails again, and the loop quietly consumes an entire day of a free tier's
    /// CPU allowance. Returning the failure lets the caller start anyway and report unhealthy,
    /// which costs nothing and is far easier to diagnose than a restart loop.
    /// </summary>
    public static MigrationOutcome TryRun(
        string connectionString,
        int maxAttempts = 4,
        TimeSpan? firstDelay = null,
        Action<string>? log = null)
    {
        var delay = firstDelay ?? TimeSpan.FromSeconds(2);
        var write = log ?? Console.WriteLine;
        string? lastError = null;
        string? lastErrorType = null;

        // Not retried: waiting does not make a malformed string readable.
        if (!ConnectionFailure.IsReadable(connectionString))
        {
            return new MigrationOutcome(
                false, NpgsqlConnectionFactory.UnreadableConnectionString, nameof(ArgumentException), Attempts: 1);
        }

        // DbUp looks for the database through a pool of its own that it never closes, which left one
        // connection open for every start. Without a pool, the connection closes when DbUp is done.
        var unpooled = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

        for (var attempt = 1; attempt <= Math.Max(1, maxAttempts); attempt++)
        {
            try
            {
                // Silent, because by default it prints the connection string.
                EnsureDatabase.For.PostgresqlDatabase(unpooled, new NoOpUpgradeLog());

                var upgrader = DeployChanges.To
                    .PostgresqlDatabase(connectionString)
                    .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly())
                    .LogTo(new ProgressLog())
                    .Build();

                var result = upgrader.PerformUpgrade();
                if (result.Successful)
                {
                    return MigrationOutcome.Ok(attempt);
                }

                var script = result.ErrorScript is null ? string.Empty : $"{result.ErrorScript.Name}: ";
                lastError = script + ConnectionFailure.WithoutSettings(result.Error, connectionString).Message;
                lastErrorType = result.Error.GetType().Name;
            }
            catch (Exception ex)
            {
                lastError = ConnectionFailure.WithoutSettings(ex, connectionString).Message;
                lastErrorType = ex.GetType().Name;
            }

            if (attempt < maxAttempts)
            {
                write($"[migrations] attempt {attempt}/{maxAttempts} failed: {lastError}. " +
                      $"Retrying in {delay.TotalSeconds:0}s (the database may be waking).");
                Thread.Sleep(delay);
                delay = TimeSpan.FromTicks(delay.Ticks * 2);
            }
        }

        return new MigrationOutcome(false, lastError, lastErrorType, Math.Max(1, maxAttempts));
    }

    /// <summary>
    /// Passes on which script is running and nothing else. DbUp's errors are whole exceptions, which
    /// can quote a connection setting; the outcome reports the failure instead, with the script's name.
    /// </summary>
    private sealed class ProgressLog : IUpgradeLog
    {
        public void LogInformation(string format, params object[] args)
            => Console.WriteLine("[migrations] " + (args.Length == 0 ? format : string.Format(format, args)));

        public void LogTrace(string format, params object[] args) { }

        public void LogDebug(string format, params object[] args) { }

        public void LogWarning(string format, params object[] args) { }

        public void LogError(string format, params object[] args) { }

        public void LogError(Exception ex, string format, params object[] args) { }
    }
}
