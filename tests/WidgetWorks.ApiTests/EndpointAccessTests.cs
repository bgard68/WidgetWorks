using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using WidgetWorks.Domain.Users;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// Who may call each endpoint, checked against what the running app really maps.
///
/// Program sets no fallback policy, so an endpoint somebody adds without RequireAuthorization is
/// open to the internet and nothing else says so. Here it fails until it is either given a rule or
/// written down as public with a reason. The lists are checked both ways, so an entry whose endpoint
/// has gone fails too rather than waiting to excuse the next route to take that name.
///
/// This reads the policies the endpoints carry; it sends no requests. That the pipeline enforces
/// them is what the other suites prove over HTTP.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class EndpointAccessTests(ApiFixture api)
{
    /// <summary>Every endpoint an anonymous caller may reach, and why.</summary>
    private static readonly Dictionary<string, string> Public = new()
    {
        ["GET /health"] = "Liveness, called by the platform and the keep-warm schedule.",
        ["HEAD /health"] = "Liveness, for monitors that ask for headers only.",
        ["GET /health/ready"] = "Readiness, called by probes that hold no account.",

        ["POST /auth/register"] = "Creates the account, so there is nothing to sign in with yet.",
        ["POST /auth/login"] = "This is how a caller signs in.",
        ["POST /auth/google"] = "Signs in with a Google ID token, which the handler validates.",
        ["POST /auth/2fa"] = "Second step of a sign-in; needs the challenge token from the first.",
        ["POST /auth/2fa/recovery"] = "Second step of a sign-in, using a recovery code.",
        ["POST /auth/forgot-password"] = "For someone who cannot sign in; always answers the same.",
        ["POST /auth/reset-password"] = "Needs the single-use token from the reset email.",
        ["POST /auth/refresh"] = "Needs the refresh token; the access token may have expired.",
        ["POST /auth/logout"] = "Needs the refresh token; must work after the access token expires.",

        ["GET /catalog/widgets"] = "The shop window: active widgets only.",
        ["GET /catalog/widgets/{id:guid}"] = "The shop window: active widgets only.",

        ["GET /cart/{cartId:guid}"] = "Guests have carts; the handler checks who owns the cart.",
        ["POST /cart/items"] = "Guests have carts; the handler checks who owns the cart.",
        ["PUT /cart/{cartId:guid}/items/{widgetId:guid}"] = "Guests have carts; the handler checks who owns the cart.",
        ["DELETE /cart/{cartId:guid}/items/{widgetId:guid}"] = "Guests have carts; the handler checks who owns the cart.",

        ["POST /checkout"] = "Guest checkout; the handler checks who owns the cart.",
        ["POST /checkout/quote"] = "Guest checkout needs a total before paying.",
        ["GET /checkout/shipping-methods"] = "The same published prices for everyone.",
        ["GET /checkout/tax-info"] = "The same published rates for everyone.",
        ["GET /orders/lookup"] = "Guest order tracking; needs the order number and its email.",

        ["POST /webhooks/payments/{provider}"] = "Called by the payment provider, which has no account; its parser decides what to trust.",
    };

    /// <summary>Manager or Administrator.</summary>
    private static readonly HashSet<string> Staff =
    [
        "GET /admin/catalog/widgets",
        "GET /admin/catalog/widgets/{id:guid}",
        "POST /admin/catalog/widgets",
        "PUT /admin/catalog/widgets/{id:guid}",
        "PUT /admin/catalog/widgets/{id:guid}/visibility",
        "POST /admin/catalog/widgets/{id:guid}/inventory",
        "GET /admin/orders",
        "GET /admin/orders/search",
        "GET /admin/orders/payment-exceptions",
        "GET /admin/orders/{id:guid}",
        "POST /admin/orders/{id:guid}/status",
        "POST /admin/orders/{id:guid}/refund",
    ];

    /// <summary>Administrator only: a Manager must be refused.</summary>
    private static readonly HashSet<string> AdministratorOnly =
    [
        "DELETE /admin/catalog/widgets/{id:guid}",
        "POST /admin/users/{userId:guid}/revoke-sessions",
        "POST /admin/users/{userId:guid}/reset-2fa",
    ];

    [Fact]
    public async Task Every_endpoint_has_an_access_rule_or_a_stated_reason_to_be_public()
    {
        var open = (await MappedAsync()).Where(e => !e.RequiresSignIn).Select(e => e.Route).ToHashSet();

        var unexplained = open.Except(Public.Keys).Order().ToList();
        Assert.True(
            unexplained.Count == 0,
            "Anyone can call these without signing in. Add RequireAuthorization, or list them in " +
            $"{nameof(Public)} with the reason: {string.Join(", ", unexplained)}");

        var stale = Public.Keys.Except(open).Order().ToList();
        Assert.True(
            stale.Count == 0,
            $"Listed in {nameof(Public)} but no longer mapped, or no longer public. Remove them: " +
            string.Join(", ", stale));

        Assert.All(Public, entry => Assert.False(
            string.IsNullOrWhiteSpace(entry.Value), $"{entry.Key} is listed as public without a reason."));
    }

    [Fact]
    public async Task Staff_and_administrator_endpoints_admit_exactly_the_right_roles()
    {
        var mapped = await MappedAsync();
        var expected = Staff.Select(route => Describe(route, [UserRoles.Manager, UserRoles.Administrator]))
            .Concat(AdministratorOnly.Select(route => Describe(route, [UserRoles.Administrator])))
            .ToList();

        // Anything under /admin counts even when it names no role, so a staff route protected only by
        // "signed in", which every customer is, shows up here as admitting anyone with an account.
        var actual = mapped
            .Where(e => e.Roles is not null || e.Route.Contains(" /admin", StringComparison.OrdinalIgnoreCase))
            .Select(e => Describe(e.Route, e.Roles))
            .ToList();

        // Spelled out rather than Assert.Equal, which cuts each line off before the roles.
        var unexpected = actual.Except(expected).Order().ToList();
        var missing = expected.Except(actual).Order().ToList();
        Assert.True(
            unexpected.Count == 0 && missing.Count == 0,
            $"The app has: {string.Join(", ", unexpected)}. The lists here expect: {string.Join(", ", missing)}.");
    }

    private static string Describe(string route, IEnumerable<string>? roles)
        => $"{route} -> {(roles is null ? "no role required" : string.Join(" or ", roles.Order()))}";

    /// <summary>
    /// Every endpoint in the running app, one entry per HTTP method, with the policy the
    /// authorization middleware would apply to it. Resolved the way the middleware resolves it, so
    /// AllowAnonymous wins here exactly as it does there.
    /// </summary>
    private async Task<List<Access>> MappedAsync()
    {
        var policies = api.Factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        var mapped = new List<Access>();

        foreach (var endpoint in api.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints)
        {
            var policy = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
                ? await AuthorizationPolicy.CombineAsync(
                    policies,
                    endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(),
                    endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>())
                : null;

            var roleRules = policy?.Requirements.OfType<RolesAuthorizationRequirement>().ToList() ?? [];

            // Every rule must pass, so a caller needs a role that all of them admit.
            var roles = roleRules.Count == 0
                ? null
                : roleRules.Select(r => r.AllowedRoles).Aggregate((all, next) => all.Intersect(next)).ToList();

            // A policy that never asks who the caller is does not count as protection.
            var requiresSignIn = roles is not null ||
                policy?.Requirements.OfType<DenyAnonymousAuthorizationRequirement>().Any() == true;

            var path = endpoint is RouteEndpoint route
                ? "/" + route.RoutePattern.RawText?.Trim('/')
                : endpoint.DisplayName;
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];

            mapped.AddRange((methods.Count == 0 ? ["ANY"] : methods)
                .Select(method => new Access($"{method} {path}", requiresSignIn, roles)));
        }

        return mapped;
    }

    private sealed record Access(string Route, bool RequiresSignIn, IReadOnlyList<string>? Roles);
}
