using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Checkout.PlaceOrder;
using WidgetWorks.Application.Checkout.Reconcile;
using WidgetWorks.Application.Checkout.ReleaseStale;
using WidgetWorks.Application.Idempotency;
using WidgetWorks.Domain.Orders;
using WidgetWorks.WebApi.Hosting;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// The hosted service that puts the reservation sweep on a timer.
///
/// The switch, and that one part of a pass failing does not cost the rest. The sweep's policy is proven
/// against the handler in the unit suite, and the loop itself is not covered: it is driven by a <c>PeriodicTimer</c> the
/// service constructs itself on a minimum one-minute interval. Reaching it would mean either waiting
/// a real minute or opening a seam in the production type for the benefit of a test, and neither is
/// worth it for a body whose only job is to call a handler that is already covered.
///
/// The switch is worth pinning on its own. It is what a host that should not run background work
/// sets, and a sweeper that ignored it would quietly release stock from a second instance.
/// </summary>
public class ReservationSweeperTests
{
    private sealed class CapturingLogger : ILogger<ReservationSweeper>
    {
        public readonly List<string> Messages = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    /// <summary>A real scope factory rather than a stand-in — the disabled path must not use it.</summary>
    private static IServiceScopeFactory ScopeFactory()
        => new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    [Fact]
    public async Task StartAsync_SweepDisabledByConfiguration_StopsImmediatelyAndSaysWhy()
    {
        // Arrange — the setting a host that should not run background work uses.
        var log = new CapturingLogger();
        var sweeper = new ReservationSweeper(ScopeFactory(), new ReservationOptions { Enabled = false }, new ReconciliationOptions(), log);

        // Act
        await sweeper.StartAsync(CancellationToken.None);

        // Assert — the background task runs to completion rather than parking on a timer. Awaited
        // rather than inspected because the host schedules ExecuteAsync instead of running it
        // inline, so it is still WaitingForActivation the instant StartAsync returns. A sweeper that
        // ignored the switch would sit on its timer and this would time out.
        await sweeper.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TaskStatus.RanToCompletion, sweeper.ExecuteTask.Status);

        // It records why: silently doing nothing looks identical to being broken.
        Assert.Contains(log.Messages, m => m.Contains("disabled", StringComparison.OrdinalIgnoreCase));

        await sweeper.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RunPassAsync_ReconciliationFails_StillReleasesStaleReservations()
    {
        // Arrange — reconciliation cannot even read its batch.
        var orders = DispatchProxy.Create<IOrderRepository, FailingReconciliationOrders>();
        var log = new CapturingLogger();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(orders)
            .AddSingleton(DispatchProxy.Create<IIdempotencyStore, NothingToPurge>())
            .AddSingleton(DispatchProxy.Create<IPaymentFollowUpRepository, FailingReconciliationOrders>())
            .AddSingleton(DispatchProxy.Create<IPaymentGateway, FailingReconciliationOrders>())
            .AddSingleton(DispatchProxy.Create<IEmailSender, FailingReconciliationOrders>())
            .AddSingleton(DispatchProxy.Create<IAuditLog, FailingReconciliationOrders>())
            .AddSingleton(DispatchProxy.Create<IReconciliationSignal, FailingReconciliationOrders>())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(new ReservationOptions())
            .AddSingleton(new ReconciliationOptions())
            .AddSingleton(new IdempotencyOptions())
            .AddScoped<ReleaseStaleReservationsHandler>()
            .AddScoped<PurgeIdempotencyKeysHandler>()
            .AddScoped<ReconcileUnconfirmedPaymentsHandler>()
            .BuildServiceProvider();
        var sweeper = new ReservationSweeper(
            services.GetRequiredService<IServiceScopeFactory>(), new ReservationOptions(), new ReconciliationOptions(), log);

        // Act
        await sweeper.RunPassAsync(CancellationToken.None);

        // Assert
        Assert.Contains(nameof(IOrderRepository.GetStaleAwaitingPaymentAsync), ((FailingReconciliationOrders)(object)orders).Calls);
        Assert.Contains(log.Messages, m => m.Contains("reconciliation failed", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Has nothing stale, and throws for everything else reconciliation might ask of it.</summary>
    public class FailingReconciliationOrders : DispatchProxy
    {
        public List<string> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls.Add(targetMethod!.Name);
            return targetMethod.Name == nameof(IOrderRepository.GetStaleAwaitingPaymentAsync)
                ? Task.FromResult<IReadOnlyList<Order>>([])
                : throw new InvalidOperationException("this batch cannot be read");
        }
    }

    public class NothingToPurge : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Task.FromResult(0);
    }

    [Fact]
    public async Task StartAsync_SweepEnabled_StaysRunningAndReportsItsSchedule()
    {
        // Arrange — the shipped default.
        var log = new CapturingLogger();
        var sweeper = new ReservationSweeper(
            ScopeFactory(),
            new ReservationOptions { Enabled = true, SweepIntervalMinutes = 5, ExpireAfterMinutes = 15 },
            new ReconciliationOptions(),
            log);

        // Act
        await sweeper.StartAsync(CancellationToken.None);

        // Assert — it parks on its timer instead of returning, which is what the disabled case has
        // to be different from. Asserting the wait times out proves that positively, where checking
        // IsCompleted immediately would pass even for a sweeper that was about to return.
        await Assert.ThrowsAsync<TimeoutException>(
            () => sweeper.ExecuteTask!.WaitAsync(TimeSpan.FromMilliseconds(250)));

        // The schedule it settled on is logged where an operator can check it against the config.
        // Reached only after ExecuteAsync is past the switch, so the wait above also orders this.
        var schedule = Assert.Single(log.Messages);
        Assert.Contains("00:05:00", schedule, StringComparison.Ordinal);
        Assert.Contains("15", schedule, StringComparison.Ordinal);

        await sweeper.StopAsync(CancellationToken.None);
    }
}
