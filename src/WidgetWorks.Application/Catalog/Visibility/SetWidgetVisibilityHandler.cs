using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Catalog.Visibility;

public sealed record SetWidgetVisibilityCommand(Guid Id, bool IsActive);

/// <summary>
/// Shows or hides a widget in the store.
///
/// Separate from editing it, because the caller only means the switch. Sent as a full edit, it carried
/// every other field as the page had loaded it and put back whatever a colleague had changed since.
/// </summary>
public sealed class SetWidgetVisibilityHandler(IWidgetRepository widgets, TimeProvider clock)
{
    public async Task<Result> Handle(SetWidgetVisibilityCommand command, CancellationToken ct)
        => await widgets.SetVisibilityAsync(command.Id, command.IsActive, clock.GetUtcNow(), ct)
            ? Result.Success()
            : Result.Fail(CatalogValidation.WhyNotEditable(await widgets.GetByIdAsync(command.Id, ct)));
}
