using System.Threading.RateLimiting;

namespace WidgetWorks.WebApi.RateLimiting;

/// <summary>
/// The one budget everybody shares: new accounts from all callers together.
///
/// Not part of the rate limiting middleware, because that runs before the request is read. It would
/// charge requests that are refused without hashing anything, and a few callers sending empty ones
/// could then stop everybody else from signing up. The register endpoint takes from it instead, at the
/// point where a password is about to be hashed.
/// </summary>
public sealed class RegistrationCeiling : IDisposable
{
    private readonly FixedWindowRateLimiter _limiter;

    public RegistrationCeiling(RateLimitOptions options)
    {
        var (permits, window) = options.RegisterTotal.Resolve();
        _limiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window });
    }

    public RateLimitLease Take() => _limiter.AttemptAcquire();

    public void Dispose() => _limiter.Dispose();
}
