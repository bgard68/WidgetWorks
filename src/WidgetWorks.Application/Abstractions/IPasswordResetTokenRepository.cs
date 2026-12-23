using WidgetWorks.Domain.Auth;

namespace WidgetWorks.Application.Abstractions;

public interface IPasswordResetTokenRepository
{
    Task AddAsync(PasswordResetToken token, CancellationToken ct);

    Task<PasswordResetToken?> GetByHashAsync(string tokenHash, CancellationToken ct);

    /// <summary>
    /// Spends a reset link. False, changing nothing, when it was already used, cancelled or expired, so
    /// of any number of simultaneous uses exactly one succeeds.
    /// </summary>
    Task<bool> MarkUsedAsync(Guid id, DateTimeOffset now, CancellationToken ct);

    Task InvalidateForUserAsync(Guid userId, DateTimeOffset now, CancellationToken ct);
}
