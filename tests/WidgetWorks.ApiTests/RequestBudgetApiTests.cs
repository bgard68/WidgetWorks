using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// The budgets that protect the free tier rather than an account: password hashing is the most
/// expensive thing a stranger can ask for, and the host is stopped for the day once its 60 CPU
/// minutes are gone. Each test names its caller through a trusted forwarded header, so "somebody
/// else" is a real second caller.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class RequestBudgetApiTests(ApiFixture fixture)
{
    private const string Alice = "198.51.100.9";
    private const string Bob = "203.0.113.7";

    [Fact]
    public async Task Registration_has_a_smaller_budget_of_its_own()
    {
        using var factory = HostWith(("RateLimiting:Register:PermitLimit", "2"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync(client, Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync(client, Alice)).StatusCode);

        using var refused = await RegisterAsync(client, Alice);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromHours(1));

        // Someone else can still sign up, and Alice can still sign in.
        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync(client, Bob)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, Alice)).StatusCode);
    }

    [Fact]
    public async Task Registrations_from_many_callers_share_a_ceiling_that_leaves_sign_in_alone()
    {
        using var factory = HostWith(("RateLimiting:RegisterTotal:PermitLimit", "2"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync(client, "192.0.2.1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync(client, "192.0.2.2")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await RegisterAsync(client, "192.0.2.3")).StatusCode);

        // The reason the ceiling covers registration only: whoever fills it must not be able to
        // lock every customer out of their account.
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, "192.0.2.3")).StatusCode);
    }

    [Fact]
    public async Task A_caller_over_its_own_registration_budget_does_not_use_up_everybody_elses()
    {
        using var factory = HostWith(
            ("RateLimiting:Register:PermitLimit", "1"),
            ("RateLimiting:RegisterTotal:PermitLimit", "2"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync(client, Alice)).StatusCode);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, (await RegisterAsync(client, Alice)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync(client, Bob)).StatusCode);
    }

    [Fact]
    public async Task Correct_passwords_are_limited_too_because_each_one_costs_a_hash()
    {
        // Lockout only counts wrong passwords, so somebody signing in to their own account over and
        // over is stopped by nothing else.
        using var factory = HostWith(("RateLimiting:Password:PermitLimit", "2"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SignInAsync(client, Alice)).StatusCode);

        // The other two places that hash a password draw on the same budget.
        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            (await SendAsync(client, HttpMethod.Post, "/auth/reset-password", Alice, new { token = "x", newPassword = ApiFixture.Password })).StatusCode);
        Assert.Equal(
            HttpStatusCode.TooManyRequests,
            (await SendAsync(client, HttpMethod.Post, "/account/password", Alice, new { currentPassword = "x", newPassword = "y" })).StatusCode);

        // Keeping a session alive hashes nothing, so it carries on. And nobody else is affected.
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await SendAsync(client, HttpMethod.Post, "/auth/refresh", Alice, new { refreshToken = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, Bob)).StatusCode);
    }

    [Fact]
    public async Task The_profile_is_throttled_without_spending_the_sign_in_budget()
    {
        using var factory = HostWith(("RateLimiting:Account:PermitLimit", "2"));
        using var client = factory.CreateClient();
        var token = await AccessTokenAsync(client);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/account/profile", Alice, token: token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, "/account/profile", Alice, new { displayName = "Alice" }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, HttpMethod.Get, "/account/profile", Alice, token: token)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, HttpMethod.Put, "/account/profile", Alice, new { displayName = "Alice" }, token)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(client, Alice)).StatusCode);
    }

    [Fact]
    public async Task Changing_a_password_keeps_the_stricter_sign_in_budget()
    {
        // The account area has a looser budget of its own, which must not replace this one.
        using var factory = HostWith(("RateLimiting:Auth:PermitLimit", "1"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Post, "/account/password", Alice, new { currentPassword = "x", newPassword = "y" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, HttpMethod.Post, "/account/password", Alice, new { currentPassword = "x", newPassword = "y" })).StatusCode);
    }

    [Fact]
    public async Task Securing_an_account_is_throttled_like_the_rest_of_auth()
    {
        using var factory = HostWith(("RateLimiting:Auth:PermitLimit", "1"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Post, "/auth/secure-account", Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, HttpMethod.Post, "/auth/secure-account", Alice)).StatusCode);
    }

    [Fact]
    public async Task Browsing_is_limited_per_caller()
    {
        using var factory = HostWith(("RateLimiting:Browse:PermitLimit", "2"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/catalog/widgets?pageSize=1", Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, $"/catalog/widgets/{Guid.NewGuid()}", Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, HttpMethod.Get, "/catalog/widgets?pageSize=1", Alice)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/catalog/widgets?pageSize=1", Bob)).StatusCode);
    }

    [Fact]
    public async Task Creating_carts_is_limited_without_stopping_the_shopper_using_theirs()
    {
        using var factory = HostWith(("RateLimiting:CartAdd:PermitLimit", "2"));
        using var client = factory.CreateClient();
        var page = await (await SendAsync(client, HttpMethod.Get, "/catalog/widgets?pageSize=1", Alice)).Content.ReadFromJsonAsync<JsonElement>();
        var add = new { cartId = (Guid?)null, widgetId = page.GetProperty("items")[0].GetProperty("id").GetGuid(), quantity = 1 };

        using var first = await SendAsync(client, HttpMethod.Post, "/cart/items", Alice, add);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, "/cart/items", Alice, add)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, HttpMethod.Post, "/cart/items", Alice, add)).StatusCode);

        var cartId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"/cart/{cartId}", Alice)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, "/cart/items", Bob, add)).StatusCode);
    }

    [Fact]
    public async Task Registrations_that_never_hash_a_password_leave_the_shared_ceiling_alone()
    {
        using var factory = HostWith(("RateLimiting:RegisterTotal:PermitLimit", "1"));
        using var client = factory.CreateClient();

        // Refused by the cheap checks: nothing sent, a weak password, a name too long, an address taken.
        object[] refusals =
        [
            new { },
            new { email = "weak@widgetworks.test", password = "short" },
            new { email = "long@widgetworks.test", password = ApiFixture.Password, displayName = new string('a', 500) },
            new { email = ApiFixture.CustomerEmail, password = ApiFixture.Password },
        ];
        foreach (var refusal in refusals)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, HttpMethod.Post, "/auth/register", Alice, refusal)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await RegisterAsync(client, Bob)).StatusCode);

        using var full = await RegisterAsync(client, "192.0.2.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, full.StatusCode);
        Assert.InRange(full.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromHours(1));
        Assert.Contains("Too many requests", await full.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Password", "/auth/login")]
    [InlineData("Register", "/auth/register")]
    public async Task A_request_over_the_minute_budget_does_not_use_up_the_hourly_one(string hourly, string path)
    {
        using var factory = HostWith(("RateLimiting:Auth:PermitLimit", "1"), ($"RateLimiting:{hourly}:PermitLimit", "3"));
        using var client = factory.CreateClient();

        await SendAsync(client, HttpMethod.Post, path, Alice, new { });

        // Every refusal has to be the minute's. One that says "come back in an hour" means the
        // refusals before it were charged to the hour.
        for (var i = 0; i < 5; i++)
        {
            using var refused = await SendAsync(client, HttpMethod.Post, path, Alice, new { });
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        }
    }

    [Fact]
    public async Task Routes_outside_the_catalogue_are_limited_per_caller_too()
    {
        using var factory = HostWith(("RateLimiting:Browse:PermitLimit", "1"), ("RateLimiting:Account:PermitLimit", "1"));
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();

        (HttpMethod Method, string Path)[] routes =
        [
            (HttpMethod.Post, "/checkout/quote"),
            (HttpMethod.Get, "/checkout/shipping-methods"),
            (HttpMethod.Get, "/checkout/tax-info"),
            (HttpMethod.Get, "/orders"),
            (HttpMethod.Get, $"/orders/{id}"),
            (HttpMethod.Post, "/2fa/enroll"),
            (HttpMethod.Post, "/2fa/enroll/confirm"),
            (HttpMethod.Post, "/2fa/disable"),
            (HttpMethod.Get, "/admin/orders"),
            (HttpMethod.Get, "/admin/catalog/widgets"),
            (HttpMethod.Post, $"/admin/users/{id}/reset-2fa"),
            (HttpMethod.Post, $"/admin/users/{id}/revoke-sessions"),
        ];

        // A caller of its own for each route, because routes that share a budget share the count.
        for (var i = 0; i < routes.Length; i++)
        {
            var (method, path) = routes[i];
            var body = method == HttpMethod.Post ? new { } : null;

            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await SendAsync(client, method, path, $"192.0.2.{i + 1}", body)).StatusCode);
            Assert.Equal((path, HttpStatusCode.TooManyRequests), (path, (await SendAsync(client, method, path, $"192.0.2.{i + 1}", body)).StatusCode));
        }
    }

    [Fact]
    public void Only_the_health_checks_have_no_limit()
    {
        // So that a route added later cannot be forgotten.
        var unlimited = fixture.Factory.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>() is null)
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .Distinct()
            .Order(StringComparer.Ordinal);

        Assert.Equal(["/health", "/health/ready"], unlimited);
    }

    private WebApplicationFactory<Program> HostWith(params (string Key, string Value)[] overrides)
        => fixture.FactoryWith([("RateLimiting:TrustForwardedFor", "true"), .. overrides]);

    private static Task<HttpResponseMessage> RegisterAsync(HttpClient client, string caller)
        => SendAsync(client, HttpMethod.Post, "/auth/register", caller, new { email = $"r-{Guid.NewGuid():N}@widgetworks.test", password = ApiFixture.Password });

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string caller)
        => SendAsync(client, HttpMethod.Post, "/auth/login", caller, new { email = ApiFixture.CustomerEmail, password = ApiFixture.Password });

    private static async Task<string> AccessTokenAsync(HttpClient client)
    {
        using var response = await SignInAsync(client, Bob);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string caller, object? body = null, string? token = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Forwarded-For", caller);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request);
    }
}
