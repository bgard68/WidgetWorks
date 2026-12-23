using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Notifications;
using WidgetWorks.Infrastructure;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// What the default email sender leaves in the log.
///
/// The hosted demo runs without a mail server, so whatever this sender prints is kept wherever the
/// host keeps its logs. It used to print whole messages, which put working password-reset links and
/// customers' addresses there. Local development still needs the full text, because that is how
/// someone without a mail server follows a reset link.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class EmailLogTests(ApiFixture api)
{
    private const string ResetLink = "https://shop.test/reset-password?token=live-reset-token";

    [Fact]
    public async Task A_production_password_reset_leaves_neither_the_link_nor_the_address_in_the_log()
    {
        var (client, email) = await api.FreshCustomerAsync();   // the shared host runs as Production

        var log = await CaptureAsync(async () =>
        {
            var response = await client.PostAsJsonAsync("/auth/forgot-password", new { email });
            response.EnsureSuccessStatusCode();
        });

        // Proves the message was sent at all, so the two absences below mean something.
        Assert.Contains("Reset your WidgetWorks password", log);
        Assert.Contains("c***@widgetworks.test", log);
        Assert.DoesNotContain("token=", log);
        Assert.DoesNotContain(email, log, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData(null)]   // no environment registered at all: unknown has to mean "withhold"
    public async Task Outside_development_only_the_subject_and_a_masked_recipient_are_logged(string? environment)
    {
        var log = await SendAsync(environment, AccountEmailTemplates.PasswordReset("jane@example.com", ResetLink));

        Assert.Contains("Reset your WidgetWorks password", log);
        Assert.Contains("j***@example.com", log);
        Assert.DoesNotContain("live-reset-token", log);
        Assert.DoesNotContain("jane@example.com", log);
    }

    [Fact]
    public async Task In_development_the_reset_link_is_readable_in_the_log()
    {
        var log = await SendAsync("Development", AccountEmailTemplates.PasswordReset("jane@example.com", ResetLink));

        Assert.Contains("jane@example.com", log);
        Assert.Contains(ResetLink, log);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\u0085")]   // next line
    [InlineData("\u2028")]   // line separator
    [InlineData("\u2029")]   // paragraph separator
    public async Task An_address_or_subject_cannot_start_a_log_line_of_its_own(string lineBreak)
    {
        var log = await SendAsync("Production", new EmailMessage(
            $"jane@example.com{lineBreak}FORGED-ADDRESS",
            $"Your order{lineBreak}FORGED-SUBJECT",
            "<p>hi</p>",
            "hi"));

        // Both stay on the sender's own line, wherever a reader of the log would break one.
        var forged = log
            .Split(['\r', '\n', '\u0085', '\u2028', '\u2029'])
            .Where(line => line.Contains("FORGED", StringComparison.Ordinal));
        Assert.StartsWith("[email]", Assert.Single(forged));
    }

    [Theory]
    [InlineData("j@example.com", "***@example.com")]              // one letter: showing it shows it all
    [InlineData("not-an-address", "***")]
    [InlineData("jane@example.com@other.test", "j***@other.test")]  // refused today; an older row may hold one
    public async Task A_recipient_is_masked_whatever_its_shape(string address, string masked)
    {
        var log = await SendAsync("Production", new EmailMessage(address, "Your order", "<p>hi</p>", "hi"));

        Assert.Contains($"To: {masked} |", log);
        Assert.DoesNotContain($"To: {address}", log);
    }

    /// <summary>
    /// Sends through whichever sender the real registration picks for the environment. A container
    /// rather than a second host, because a Development host would read the developer's own
    /// user-secrets, and those can point it at their real local database.
    /// </summary>
    private static async Task<string> SendAsync(string? environment, EmailMessage message)
    {
        var services = new ServiceCollection();
        if (environment is not null)
        {
            services.AddSingleton<IHostEnvironment>(new FakeEnvironment { EnvironmentName = environment });
        }

        services.AddInfrastructure(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();
        var sender = provider.GetRequiredService<IEmailSender>();

        return await CaptureAsync(() => sender.SendAsync(message, CancellationToken.None));
    }

    private static async Task<string> CaptureAsync(Func<Task> act)
    {
        var original = Console.Out;
        var log = new StringWriter();
        Console.SetOut(log);
        try
        {
            await act();
        }
        finally
        {
            Console.SetOut(original);
        }

        return log.ToString();
    }

    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = string.Empty;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = string.Empty;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
