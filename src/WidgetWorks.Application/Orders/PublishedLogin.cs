using WidgetWorks.Application.Abstractions;

namespace WidgetWorks.Application.Orders;

/// <summary>
/// Whether many strangers share a sign-in, so that "your own orders" are really everyone's.
/// </summary>
public static class PublishedLogin
{
    /// <summary>
    /// The seeder sets the protected flag only on accounts it creates, so an account that was already
    /// there may not carry it. The configured demo addresses cover that case.
    /// </summary>
    public static async Task<bool> IsPublishedAsync(
        Guid userId, IUserRepository users, IReadOnlyCollection<string?> demoEmails, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(userId, ct);

        return user is null
            || user.IsProtectedAdmin
            || demoEmails.Contains(user.Email, StringComparer.OrdinalIgnoreCase);
    }
}
