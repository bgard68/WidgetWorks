using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Auth.Logout;

public sealed record LogoutCommand(string RefreshToken);

public sealed class LogoutHandler(
    IRefreshTokenRepository refreshTokens,
    ITokenService tokens,
    TimeProvider clock)
{
    public async Task<Result> Handle(LogoutCommand command, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command.RefreshToken))
        {
            return Result.Success();
        }

        var hash = tokens.HashRefreshToken(command.RefreshToken);
        var existing = await refreshTokens.GetByHashAsync(hash, ct);
        if (existing is not null)
        {
            // The family, not just this token. If it was rotated already, by another tab or by someone
            // holding a copy, the session lives on in its successor, and that is what has to end.
            await refreshTokens.RevokeFamilyAsync(existing.FamilyId, clock.GetUtcNow(), ct);
        }

        return Result.Success();
    }
}
