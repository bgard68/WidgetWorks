using System.Reflection;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Checkout.Reconcile;
using WidgetWorks.Domain.Orders;
using WidgetWorks.WebApi.Hosting;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// When the reconciliation worker runs a pass, and when it leaves the database asleep.
///
/// The database is billed by the minute it is awake, so a pass that finds nothing is not free. Time
/// here is a fake clock and the doorbell a stand-in that keeps time by it, so a day passes at once.
/// </summary>
public sealed class PaymentReconciliationSweeperTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly ReconciliationOptions _options = new();
    private readonly FakeOrders _orders;
    private readonly FakeFollowUps _followUps;
    private readonly FakeGateway _gateway;
    private readonly ClockedSignal _signal;
    private readonly ServiceProvider _services;
    private readonly PaymentReconciliationSweeper _sweeper;

    public PaymentReconciliationSweeperTests()
    {
        var orders = DispatchProxy.Create<IOrderRepository, FakeOrders>();
        var followUps = DispatchProxy.Create<IPaymentFollowUpRepository, FakeFollowUps>();
        var gateway = DispatchProxy.Create<IPaymentGateway, FakeGateway>();
        _orders = (FakeOrders)(object)orders;
        _followUps = (FakeFollowUps)(object)followUps;
        _gateway = (FakeGateway)(object)gateway;
        _signal = new ClockedSignal(_clock);
        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(orders)
            .AddSingleton(followUps)
            .AddSingleton(gateway)
            .AddSingleton(DispatchProxy.Create<IEmailSender, Ignores>())
            .AddSingleton(DispatchProxy.Create<IAuditLog, Ignores>())
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton(_options)
            .AddScoped<ReconcileUnconfirmedPaymentsHandler>()
            .BuildServiceProvider();
        _sweeper = new PaymentReconciliationSweeper(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _options,
            _signal,
            NullLogger<PaymentReconciliationSweeper>.Instance);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _sweeper.StopAsync(CancellationToken.None);
        _sweeper.Dispose();
        await _services.DisposeAsync();
    }

    [Fact]
    public async Task Nothing_is_read_while_nothing_has_been_signalled()
    {
        await _sweeper.StartAsync(CancellationToken.None);
        var wait = await _signal.NextWaitAsync();

        _clock.Advance(TimeSpan.FromDays(7));

        Assert.False(wait.IsCompleted, "the idle worker woke on a timer.");
        Assert.Equal(0, _orders.Passes);
    }

    [Fact]
    public async Task A_pass_that_clears_the_queue_goes_back_to_waiting_for_the_signal()
    {
        await _sweeper.StartAsync(CancellationToken.None);
        await _signal.NextWaitAsync();

        _signal.Notify();
        var wait = await _signal.NextWaitAsync();
        _clock.Advance(TimeSpan.FromDays(7));

        Assert.False(wait.IsCompleted, "the worker kept polling an empty queue.");
        Assert.Equal(1, _orders.Passes);
    }

    [Fact]
    public async Task A_fresh_unresolved_order_is_chased_every_minute()
    {
        _orders.Add(Start);
        await _sweeper.StartAsync(CancellationToken.None);
        await _signal.NextWaitAsync();

        _signal.Notify();
        await _signal.NextWaitAsync();
        _clock.Advance(TimeSpan.FromSeconds(_options.BusyIntervalSeconds));
        await _signal.NextWaitAsync();

        Assert.Equal(2, _orders.Passes);
    }

    [Fact]
    public async Task Orders_past_the_escalation_window_are_left_to_the_hourly_pass()
    {
        _orders.Add(Start.AddHours(-_options.EscalateAfterHours).AddMinutes(-1));
        _orders.Add(Start.AddDays(-2));
        await _sweeper.StartAsync(CancellationToken.None);
        await _signal.NextWaitAsync();

        _signal.Notify();
        var wait = await _signal.NextWaitAsync();
        _clock.Advance(TimeSpan.FromDays(1));

        Assert.False(wait.IsCompleted, "the worker kept polling for orders only a person can settle.");
        Assert.Equal(1, _orders.Passes);
    }

    [Fact]
    public async Task One_fresh_order_among_old_ones_keeps_the_short_cycle()
    {
        _orders.Add(Start.AddDays(-2));
        _orders.Add(Start);
        await _sweeper.StartAsync(CancellationToken.None);
        await _signal.NextWaitAsync();

        _signal.Notify();
        await _signal.NextWaitAsync();
        _clock.Advance(TimeSpan.FromSeconds(_options.BusyIntervalSeconds));
        await _signal.NextWaitAsync();

        Assert.Equal(2, _orders.Passes);
    }

    [Fact]
    public async Task A_full_batch_that_was_settled_is_followed_by_another_because_more_may_be_queued()
    {
        _options.BatchSize = 1;
        _gateway.Answer = PaymentResult.Ok("Stripe", "pi_found");
        _orders.Add(Start);
        _orders.Add(Start);
        await _sweeper.StartAsync(CancellationToken.None);
        await _signal.NextWaitAsync();

        _signal.Notify();
        await _signal.NextWaitAsync();
        _clock.Advance(TimeSpan.FromSeconds(_options.BusyIntervalSeconds));
        await _signal.NextWaitAsync();

        Assert.Equal(2, _orders.Settled);
    }

    [Fact]
    public async Task A_failed_pass_is_tried_again_but_not_straight_away()
    {
        _orders.Broken = true;
        await _sweeper.StartAsync(CancellationToken.None);
        await _signal.NextWaitAsync();

        _signal.Notify();
        var wait = await _signal.NextWaitAsync();

        _clock.Advance(TimeSpan.FromSeconds(_options.BusyIntervalSeconds));
        Assert.False(wait.IsCompleted, "a failing pass was retried on the short cycle.");
        Assert.Equal(1, _orders.Passes);

        _clock.Advance(TimeSpan.FromMinutes(_options.IdleIntervalMinutes));
        await _signal.NextWaitAsync();
        Assert.Equal(2, _orders.Passes);
    }

    [Fact]
    public async Task A_pass_that_keeps_failing_is_tried_after_five_minutes_and_then_ever_later()
    {
        _orders.Broken = true;
        await _sweeper.StartAsync(CancellationToken.None);
        await _signal.NextWaitAsync();
        _signal.Notify();

        // The database being down is what leaves a paid order unrecorded, so the first look back cannot
        // take half an hour; a database that stays down must not be knocked on every five minutes.
        foreach (var minutes in new[] { 5, 10, 20, 30, 30 })
        {
            var wait = await _signal.NextWaitAsync();
            _clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            Assert.False(wait.IsCompleted, $"tried again before {minutes} minutes were up.");
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        await _signal.NextWaitAsync();
        Assert.Equal(6, _orders.Passes);
    }

    [Fact]
    public async Task A_charge_too_recent_to_ask_about_is_looked_at_again_soon()
    {
        _followUps.StillCharging = 1;
        await _sweeper.StartAsync(CancellationToken.None);
        await _signal.NextWaitAsync();

        _signal.Notify();
        await _signal.NextWaitAsync();
        _clock.Advance(TimeSpan.FromSeconds(_options.BusyIntervalSeconds));
        await _signal.NextWaitAsync();

        // Checkout gave its signal once. Going back to sleep here would leave a paid order to the hourly pass.
        Assert.Equal(2, _orders.Passes);
    }

    /// <summary>The doorbell, timed by the fake clock, saying each time the worker starts to wait.</summary>
    private sealed class ClockedSignal(TimeProvider clock) : IReconciliationSignal
    {
        private readonly Channel<Task> _waits = Channel.CreateUnbounded<Task>();
        private volatile TaskCompletionSource? _current;

        public void Notify() => _current?.TrySetResult();

        public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var timer = clock.CreateTimer(_ => done.TrySetResult(), null, timeout, Timeout.InfiniteTimeSpan);
            await using var stopping = ct.Register(() => done.TrySetResult());
            _current = done;
            await _waits.Writer.WriteAsync(done.Task, CancellationToken.None);
            await done.Task;
        }

        /// <summary>The worker's next wait, once it has begun. By then its last pass is over.</summary>
        public async Task<Task> NextWaitAsync()
            => await _waits.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    public class FakeOrders : DispatchProxy
    {
        private readonly List<Order> _unconfirmed = [];

        public int Passes { get; private set; }

        public int Settled { get; private set; }

        public bool Broken { get; set; }

        public void Add(DateTimeOffset since) => _unconfirmed.Add(new Order
        {
            Id = Guid.NewGuid(),
            OrderNumber = $"WW-{_unconfirmed.Count}",
            Email = "jane@example.com",
            PaymentUnconfirmedAt = since,
        });

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(IOrderRepository.PickUnconfirmedToProbeAsync):
                    Passes++;
                    return Broken
                        ? throw new InvalidOperationException("the database is away")
                        : Task.FromResult<IReadOnlyList<Order>>(_unconfirmed.Take((int)args![1]!).ToList());

                case nameof(IOrderRepository.MarkPaidAsync):
                    Settled++;
                    return Task.FromResult(_unconfirmed.RemoveAll(o => o.Id == (Guid)args![0]!) == 1);

                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }

    public class FakeFollowUps : DispatchProxy
    {
        /// <summary>Orders whose charge began too recently to ask the provider about.</summary>
        public int StillCharging { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name == nameof(IPaymentFollowUpRepository.MarkInterruptedUnconfirmedAsync)
                ? Task.FromResult(new InterruptedCharges(0, StillCharging))
                : throw new NotSupportedException(targetMethod.Name);
    }

    public class FakeGateway : DispatchProxy
    {
        public PaymentResult Answer { get; set; } = PaymentResult.Indeterminate("Stripe", "no answer yet");

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Task.FromResult(Answer);
    }

    public class Ignores : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Task.CompletedTask;
    }
}
