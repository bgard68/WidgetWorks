using WidgetWorks.Domain.Auth;

namespace WidgetWorks.Application.Abstractions;

public interface ITwoFactorRepository
{
    Task UpsertPendingSecretAsync(Guid userId, string secretBase32, CancellationToken ct);

    Task<TwoFactorSecret?> GetSecretAsync(Guid userId, CancellationToken ct);

    Task MarkConfirmedAsync(Guid userId, CancellationToken ct);

    Task DeleteSecretAsync(Guid userId, CancellationToken ct);

    Task AddRecoveryCodesAsync(Guid userId, IReadOnlyList<string> codeHashes, DateTimeOffset now, CancellationToken ct);

    Task DeleteRecoveryCodesAsync(Guid userId, CancellationToken ct);

    Task<bool> ConsumeRecoveryCodeAsync(Guid userId, string codeHash, DateTimeOffset usedAt, CancellationToken ct);

    /// <summary>
    /// Spends an authenticator code that has already been checked. False when it was spent before, so a
    /// code someone watched being typed is worth nothing for the rest of the minute it stays valid.
    /// </summary>
    Task<bool> TrySpendAuthenticatorCodeAsync(Guid userId, string code, DateTimeOffset now, CancellationToken ct);
}
