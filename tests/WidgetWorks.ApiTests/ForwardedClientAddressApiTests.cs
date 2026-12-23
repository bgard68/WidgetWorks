using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WidgetWorks.WebApi.RateLimiting;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// Who a request is attributed to once it has been through the real pipeline, behind a proxy.
///
/// <see cref="ClientAddressTests"/> covers the header arithmetic on its own, and passed all along
/// while throttling could be bypassed: with <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED=true</c>, which
/// Azure's .NET image sets, the framework adds its own forwarded-headers middleware at the very
/// front. It takes the proxy's entry off the header, and counting from the right then lands on text
/// the caller made up. So every test here runs with that variable on and off, and must not be able
/// to tell the difference.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class ForwardedClientAddressApiTests(ApiFixture fixture)
{
    private const string Proxy = "169.254.130.1";
    private const string ClientA = "198.51.100.9";
    private const string ClientB = "203.0.113.7";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_that_rotates_a_forged_header_is_still_throttled(bool frameworkMiddleware)
    {
        using var factory = BehindProxy(frameworkMiddleware);
        using var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            // What arrives when a caller sends "9.9.9.<i>" and the proxy appends the real address.
            statuses.Add(await SignInAsync(client, $"9.9.9.{i}, {ClientA}"));
        }

        Assert.Equal(
            [HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests],
            statuses);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_clients_behind_the_proxy_have_separate_budgets(bool frameworkMiddleware)
    {
        using var factory = BehindProxy(frameworkMiddleware);
        using var client = factory.CreateClient();

        // Both send the same forged text, so only the proxy's own entry can tell them apart.
        await SpendBudgetAsync(client, $"9.9.9.9, {ClientA}");

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, $"9.9.9.9, {ClientB}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_cannot_spend_a_chosen_persons_budget(bool frameworkMiddleware)
    {
        using var factory = BehindProxy(frameworkMiddleware);
        using var client = factory.CreateClient();

        // The attacker claims to be the victim. If the claim is believed, the victim is locked out
        // of signing in for as long as the attacker cares to keep it up.
        await SpendBudgetAsync(client, $"{ClientA}, {ClientB}");

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, ClientA));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_port_the_proxy_writes_does_not_make_a_new_caller(bool frameworkMiddleware)
    {
        using var factory = BehindProxy(frameworkMiddleware);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, $"9.9.9.1, {ClientA}:51514"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, $"9.9.9.2, {ClientA}:60122"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await SignInAsync(client, $"9.9.9.3, {ClientA}:60123"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IPv6_clients_are_throttled_and_kept_apart(bool frameworkMiddleware)
    {
        using var factory = BehindProxy(frameworkMiddleware);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, "9.9.9.1, [2001:db8:0:1::7]:51514"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, "9.9.9.2, 2001:db8:0:1::7"));

        // Same network, another address: one subscriber is handed a whole /64 and can pick a new
        // address from it for every request, so it counts as the same caller.
        Assert.Equal(HttpStatusCode.TooManyRequests, await SignInAsync(client, "9.9.9.3, 2001:db8:0:1:ffff::1"));

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, "9.9.9.3, [2001:db8:0:2::7]:51514"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_second_trusted_hop_is_counted_the_same_way(bool frameworkMiddleware)
    {
        using var factory = BehindProxy(frameworkMiddleware, ("RateLimiting:TrustedProxyHops", "2"));
        using var client = factory.CreateClient();

        // caller's text, then the client as the CDN saw it, then the CDN as the front end saw it.
        await SpendBudgetAsync(client, $"9.9.9.1, {ClientA}, 192.0.2.10");

        Assert.Equal(HttpStatusCode.TooManyRequests, await SignInAsync(client, $"9.9.9.2, {ClientA}, 192.0.2.11"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, $"9.9.9.2, {ClientB}, 192.0.2.11"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_untrusted_header_does_not_choose_the_budget(bool frameworkMiddleware)
    {
        using var factory = BehindProxy(frameworkMiddleware, ("RateLimiting:TrustForwardedFor", "false"));
        using var client = factory.CreateClient();

        // No proxy vouches for the header, so whatever it says the connection is the caller.
        await SpendBudgetAsync(client, "9.9.9.1");

        Assert.Equal(HttpStatusCode.TooManyRequests, await SignInAsync(client, "9.9.9.2"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_proxy_warnings_describe_the_settings_and_not_the_framework(bool frameworkMiddleware)
    {
        // Correctly configured: silence. With the middleware taking the only entry away, this used to
        // report that no proxy was in front.
        var quiet = new CapturedWarnings();
        using (var factory = BehindProxy(frameworkMiddleware, quiet))
        using (var client = factory.CreateClient())
        {
            await SignInAsync(client, ClientA);
        }

        Assert.Empty(quiet.Messages);

        var untrusted = new CapturedWarnings();
        using (var factory = BehindProxy(frameworkMiddleware, untrusted, ("RateLimiting:TrustForwardedFor", "false")))
        using (var client = factory.CreateClient())
        {
            await SignInAsync(client, ClientA);
        }

        Assert.Contains("one throttling partition", Assert.Single(untrusted.Messages), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_switch_these_tests_flip_really_is_the_frameworks_own(bool frameworkMiddleware)
    {
        using var factory = BehindProxy(frameworkMiddleware);

        // Without this the "on" half could pass because the setting never reached the framework.
        // The scheme stays the middleware's job; only the client address is taken back from it.
        var options = factory.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        Assert.Equal(frameworkMiddleware, options.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedProto));
    }

    private WebApplicationFactory<Program> BehindProxy(bool frameworkMiddleware, params (string Key, string Value)[] overrides)
        => BehindProxy(frameworkMiddleware, new CapturedWarnings(), overrides);

    /// <summary>
    /// The real Program as Azure runs it: header trusted, one hop, and the connection coming from the
    /// proxy. <c>ForwardedHeaders_Enabled</c> is the configuration key that
    /// <c>ASPNETCORE_FORWARDEDHEADERS_ENABLED</c> becomes.
    /// </summary>
    private WebApplicationFactory<Program> BehindProxy(
        bool frameworkMiddleware,
        CapturedWarnings warnings,
        params (string Key, string Value)[] overrides)
        => fixture.FactoryWith(
            [
                ("ForwardedHeaders_Enabled", frameworkMiddleware ? "true" : "false"),
                ("RateLimiting:TrustForwardedFor", "true"),
                ("RateLimiting:Auth:PermitLimit", "2"),
                .. overrides,
            ])
            .WithWebHostBuilder(host => host.ConfigureTestServices(services =>
            {
                // First, so the connection address is in place before the framework's own filter runs.
                services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter>(new ConnectionFromProxy()));
                services.AddSingleton<ILogger<ProxyConfigurationCheck>>(warnings);
            }));

    private static async Task SpendBudgetAsync(HttpClient client, string forwardedFor)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, forwardedFor));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(client, forwardedFor));
        Assert.Equal(HttpStatusCode.TooManyRequests, await SignInAsync(client, forwardedFor));
    }

    private static async Task<HttpStatusCode> SignInAsync(HttpClient client, string forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = JsonContent.Create(new { email = "nobody@widgetworks.test", password = "WrongPassword!1" }),
        };
        request.Headers.Add("X-Forwarded-For", forwardedFor);

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>The test server has no connection address; behind a proxy it is always the proxy's.</summary>
    private sealed class ConnectionFromProxy : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(Proxy);
                await following(context);
            });
            next(app);
        };
    }

    private sealed class CapturedWarnings : ILogger<ProxyConfigurationCheck>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
