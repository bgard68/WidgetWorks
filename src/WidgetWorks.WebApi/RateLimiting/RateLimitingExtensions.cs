using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace WidgetWorks.WebApi.RateLimiting;

/// <summary>Named throttling policies, referenced by endpoints the way authorization policies are.</summary>
public static class RateLimitPolicies
{
    /// <summary>Sign-in, registration, password reset — the credential-guessing surface.</summary>
    public const string Auth = "auth";

    /// <summary>Order placement.</summary>
    public const string Checkout = "checkout";

    /// <summary>Guest order lookup.</summary>
    public const string Lookup = "lookup";

    /// <summary>The signed-in person's own profile and two-factor setup.</summary>
    public const string Account = "account";

    /// <summary>Everything else: catalogue, cart, quotes, a customer's orders and the staff pages.</summary>
    public const string Browse = "browse";

    /// <summary>Adding to a cart, which can create one.</summary>
    public const string CartAdd = "cart-add";

    /// <summary>Payment provider callbacks.</summary>
    public const string Webhook = "webhook";
}

/// <summary>
/// Marks an endpoint that hashes a password, so it also draws on the hourly budget for that work.
/// The named policy still applies: it limits bursts, this limits the day.
/// </summary>
public sealed record PasswordHashing(bool CreatesAccount = false);

public static class RateLimitingExtensions
{
    /// <summary>
    /// Registers the throttling policies.
    ///
    /// Each endpoint names the policy it draws on, and no budget covers the whole API: that would let
    /// a busy catalogue use up everybody's sign-in. The framework's "global" limiter is used only
    /// because it can sit alongside a policy, and it ignores every endpoint outside
    /// <see cref="RateLimitPolicies.Auth"/>.
    /// </summary>
    public static IServiceCollection AddWidgetWorksRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new RateLimitOptions();
        configuration.GetSection("RateLimiting").Bind(options);
        services.AddSingleton(options);

        // The framework has a forwarded-headers middleware of its own, which the host switches on with
        // ASPNETCORE_FORWARDEDHEADERS_ENABLED (Azure's .NET image does) and puts ahead of everything
        // here. It moves the proxy's X-Forwarded-For entry into RemoteIpAddress and deletes it from the
        // header, so ClientAddress, counting from the right, then reads text the caller made up. Taking
        // that one header away from it leaves a single reader, whichever way the switch is set. It
        // still handles X-Forwarded-Proto.
        services.PostConfigure<ForwardedHeadersOptions>(
            forwarded => forwarded.ForwardedHeaders &= ~ForwardedHeaders.XForwardedFor);

        services.AddRateLimiter(limiter =>
        {
            // The minute before the hour, so a request the minute refuses is not charged to the hour. The
            // framework asks this limiter before any policy, so the Auth minute has to be counted here
            // too; its policy below only gives the endpoints a name to carry.
            limiter.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(ctx => AuthMinute(ctx, options)),
                PartitionedRateLimiter.Create<HttpContext, string>(ctx => PasswordWorkPerCaller(ctx, options)));

            limiter.AddPolicy(RateLimitPolicies.Auth, _ => RateLimitPartition.GetNoLimiter(string.Empty));
            limiter.AddPolicy(RateLimitPolicies.Checkout, ctx => Partition(ctx, options, options.Checkout));
            limiter.AddPolicy(RateLimitPolicies.Lookup, ctx => Partition(ctx, options, options.Lookup));
            limiter.AddPolicy(RateLimitPolicies.Account, ctx => Partition(ctx, options, options.Account));
            limiter.AddPolicy(RateLimitPolicies.Browse, ctx => Partition(ctx, options, options.Browse));
            limiter.AddPolicy(RateLimitPolicies.CartAdd, ctx => Partition(ctx, options, options.CartAdd));

            limiter.AddPolicy(RateLimitPolicies.Webhook, ctx => Partition(ctx, options, options.Webhook));

            limiter.OnRejected = async (context, ct) => await RefuseAsync(context.HttpContext, context.Lease, ct);
        });

        services.AddSingleton<RegistrationCeiling>();

        return services;
    }

    /// <summary>Answers 429, the same way whichever budget ran out.</summary>
    public static async Task RefuseAsync(HttpContext context, RateLimitLease lease, CancellationToken ct)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;

        // Tell the caller when to come back. A well-behaved client backs off instead of
        // retrying into the wall, and an honest one that hit the limit by accident recovers
        // without a support ticket.
        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.Response.Headers.RetryAfter =
                ((int)retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        await context.Response.WriteAsJsonAsync(
            new { error = "Too many requests. Please wait a moment and try again." }, ct);
    }

    private static RateLimitPartition<string> AuthMinute(HttpContext context, RateLimitOptions options)
        => context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName == RateLimitPolicies.Auth
            ? Partition(context, options, options.Auth)
            : RateLimitPartition.GetNoLimiter(string.Empty);

    private static RateLimitPartition<string> PasswordWorkPerCaller(HttpContext context, RateLimitOptions options)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<PasswordHashing>() is not { } work)
        {
            return RateLimitPartition.GetNoLimiter(string.Empty);
        }

        // One limiter holds both budgets, so the key says which one it is counting.
        return work.CreatesAccount
            ? FixedWindow($"register {Caller(context, options)}", options.Register)
            : FixedWindow($"password {Caller(context, options)}", options.Password);
    }

    private static RateLimitPartition<string> Partition(HttpContext context, RateLimitOptions options, RateLimitBudget budget)
        => FixedWindow(Caller(context, options), budget);

    private static string Caller(HttpContext context, RateLimitOptions options)
        => ClientAddress.PartitionKey(context, options.TrustForwardedFor, options.TrustedProxyHops);

    /// <summary>
    /// Fixed rather than sliding because the budgets here are small and the extra per-partition state
    /// a sliding window keeps is not worth paying for at this size.
    /// </summary>
    private static RateLimitPartition<string> FixedWindow(string key, RateLimitBudget budget)
    {
        var (permits, window) = budget.Resolve();
        return RateLimitPartition.GetFixedWindowLimiter(
            key,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window });
    }
}
