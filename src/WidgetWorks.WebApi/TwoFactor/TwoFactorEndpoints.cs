using System.Security.Claims;
using WidgetWorks.Application.TwoFactor.Confirm;
using WidgetWorks.Application.TwoFactor.Enroll;
using WidgetWorks.Application.TwoFactor.TurnOff;
using WidgetWorks.WebApi.RateLimiting;

namespace WidgetWorks.WebApi.TwoFactor;

public sealed record ConfirmEnrollRequest(string Code);

/// <summary>One of the two, when two-factor is on.</summary>
public sealed record DisableTwoFactorRequest(string? Code, string? RecoveryCode);

public static class TwoFactorEndpoints
{
    public static void MapTwoFactorEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/2fa").RequireAuthorization().RequireRateLimiting(RateLimitPolicies.Account);

        group.MapPost("/enroll", async (ClaimsPrincipal principal, EnrollHandler handler, CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
            {
                return Results.Unauthorized();
            }

            var result = await handler.Handle(new EnrollCommand(userId), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.BadRequest(new { error = result.Error });
        });

        group.MapPost("/enroll/confirm", async (ConfirmEnrollRequest body, ClaimsPrincipal principal, ConfirmEnrollHandler handler, CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
            {
                return Results.Unauthorized();
            }

            var result = await handler.Handle(new ConfirmEnrollCommand(userId, body.Code), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.BadRequest(new { error = result.Error });
        });

        // The body may be missing, so that the handler can say what is needed and count the attempt.
        group.MapPost("/disable", async (DisableTwoFactorRequest? body, ClaimsPrincipal principal, TurnOffTwoFactorHandler handler, CancellationToken ct) =>
        {
            if (!TryGetUserId(principal, out var userId))
            {
                return Results.Unauthorized();
            }

            var result = await handler.Handle(new TurnOffTwoFactorCommand(userId, body?.Code, body?.RecoveryCode), ct);

            // Never 401 for a wrong code: the website takes that as an expired session, refreshes and
            // sends the same code again, which would count one mistake twice.
            return result.IsSuccess ? Results.NoContent() : Results.BadRequest(new { error = result.Error });
        });
    }

    private static bool TryGetUserId(ClaimsPrincipal principal, out Guid userId)
        => Guid.TryParse(principal.FindFirst("sub")?.Value, out userId);
}
