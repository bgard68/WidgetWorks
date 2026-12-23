using System.Collections.Concurrent;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Auth;
using WidgetWorks.Application.Auth.Google;
using WidgetWorks.Application.Auth.Register;
using WidgetWorks.Application.Carts;
using WidgetWorks.Application.Carts.AddItem;
using WidgetWorks.Application.Carts.Merge;
using WidgetWorks.Application.Catalog.Create;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Users;
using WidgetWorks.Infrastructure.Persistence;
using Xunit;

namespace WidgetWorks.IntegrationTests;

/// <summary>
/// Requests that each look at the same rows before any of them writes. Where all of them try to create
/// one thing, the unique index lets one in and the others get an ordinary answer rather than an error;
/// where all of them add to one cart line, every one of them counts.
///
/// The overlap is forced, not hoped for: the table is locked against writes until every request has
/// done its looking and is waiting to write.
/// </summary>
[Collection(PostgresCollection.Name)]
public class FirstWriteRaceTests(PostgresFixture db)
{
    private const string Duplicate = "Unable to register with the provided details.";

    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private WidgetRepository Widgets => new(db.Connections);

    private CartRepository Carts => new(db.Connections, TimeProvider.System);

    private UserRepository Users => new(db.Connections);

    [Fact]
    public async Task Two_first_adds_by_one_shopper_share_a_cart_and_keep_both_items()
    {
        var userId = await GivenUser();
        var first = await GivenWidget();
        var second = await GivenWidget();

        var results = await RaceAsync("carts", () => Add(userId, first.Id, 2), () => Add(userId, second.Id, 3));

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error));
        Assert.Equal(results[0].Value!.Id, results[1].Value!.Id);
        await AssertOnlyCartHolds(userId, (first.Id, 2), (second.Id, 3));
    }

    [Fact]
    public async Task A_guest_cart_merged_while_the_shopper_adds_their_first_item_loses_nothing()
    {
        var userId = await GivenUser();
        var fromGuest = await GivenWidget();
        var added = await GivenWidget();
        var guest = await Carts.CreateAsync(null, CancellationToken.None);
        await Carts.UpsertItemAsync(guest.Id, fromGuest.Id, 4, Now, CancellationToken.None);

        var results = await RaceAsync(
            "carts",
            () => new MergeCartHandler(Carts, Widgets, TimeProvider.System)
                .Handle(new MergeCartCommand(userId, guest.Id), CancellationToken.None),
            () => Add(userId, added.Id, 1));

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error));
        await AssertOnlyCartHolds(userId, (fromGuest.Id, 4), (added.Id, 1));
        Assert.Null(await Carts.GetAsync(guest.Id, CancellationToken.None));
    }

    [Theory]
    [InlineData(0, 50, 2, 3, 5)]   // a new line: both inserts reach the same row
    [InlineData(1, 50, 2, 3, 6)]
    [InlineData(1, 5, 3, 3, 5)]    // the shelf holds five, so the total is trimmed to it
    [InlineData(5, 5, 1, 1, 5)]    // already everything there is: still accepted, still five
    public async Task Two_adds_of_one_widget_both_count(int inCart, int onHand, int first, int second, int expected)
    {
        var userId = await GivenUser();
        var widget = await GivenWidget(onHand: onHand);
        await GivenCartWith(userId, widget.Id, inCart);

        var results = await RaceAsync(
            "cart_items", () => Add(userId, widget.Id, first), () => Add(userId, widget.Id, second));

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error));
        await AssertOnlyCartHolds(userId, (widget.Id, expected));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    public async Task Two_adds_that_only_pass_the_line_limit_together_get_one_refusal(int inCart)
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        await GivenCartWith(userId, widget.Id, inCart);

        var results = await RaceAsync("cart_items", () => Add(userId, widget.Id, 6), () => Add(userId, widget.Id, 6));

        // The answer the second would have had if it had come a moment later.
        Assert.Equal(1, results.Count(r => r.IsSuccess));
        Assert.Equal(CartLimits.Message, Assert.Single(results, r => r.IsFailure).Error);
        await AssertOnlyCartHolds(userId, (widget.Id, inCart + 6));
    }

    [Fact]
    public async Task An_absurd_quantity_added_to_a_line_is_trimmed_to_the_stock()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget(onHand: 5);
        await GivenCartWith(userId, widget.Id, 2);

        var result = await Add(userId, widget.Id, int.MaxValue);

        Assert.True(result.IsSuccess, result.Error);
        await AssertOnlyCartHolds(userId, (widget.Id, 5));
    }

    [Fact]
    public async Task Two_first_google_sign_ins_make_one_account_and_both_get_in()
    {
        var (identity, email, sessions, signIn) = GoogleSignIn();

        var results = await RaceAsync("users", signIn, signIn, signIn);

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error));
        var user = await Users.GetByGoogleSubAsync(identity.Subject, CancellationToken.None);
        Assert.All(sessions.IssuedTo, id => Assert.Equal(user!.Id, id));
        Assert.Equal(1, await CountAsync("select count(*) from users where normalized_email = upper(@Email)", new { identity.Email }));

        // Only the request that made the account says so.
        Assert.Single(email.Sent);
        Assert.Equal(1, await SignupsAsync(user!.Id));
    }

    [Fact]
    public async Task A_first_google_sign_in_racing_a_registration_never_leaves_the_password_usable()
    {
        for (var round = 0; round < 10; round++)
        {
            var (identity, email, _, signIn) = GoogleSignIn();
            var register = new RegisterHandler(
                Users, new PlainHasher(), email, TimeProvider.System, NullLogger<RegisterHandler>.Instance);

            var signedIn = false;
            var registered = false;
            await RaceAsync(
                "users",
                async () => signedIn = (await signIn()).IsSuccess,
                async () => registered = (await register.Handle(
                    new RegisterCommand(identity.Email, "Str0ng!Passphrase"), CancellationToken.None)).IsSuccess);

            // Whoever wins, Google proved who owns the address and the registration did not.
            Assert.True(signedIn);
            var user = await Users.GetByNormalizedEmailAsync(identity.Email.ToUpperInvariant(), CancellationToken.None);
            Assert.Equal(identity.Subject, user!.GoogleSub);
            Assert.Null(user.PasswordHash);
            Assert.Single(email.Sent);
            Assert.Equal(registered ? 0 : 1, await SignupsAsync(user.Id));
        }
    }

    [Fact]
    public async Task Creating_a_cart_for_a_shopper_who_has_one_returns_it_with_its_items()
    {
        var userId = await GivenUser();
        var widget = await GivenWidget();
        var existing = await Carts.CreateAsync(userId, CancellationToken.None);
        await Carts.UpsertItemAsync(existing.Id, widget.Id, 2, Now, CancellationToken.None);

        var again = await Carts.CreateAsync(userId, CancellationToken.None);

        Assert.Equal(existing.Id, again.Id);
        Assert.Equal(2, Assert.Single(again.Items).Quantity);
    }

    [Fact]
    public async Task Registering_one_address_several_times_at_once_makes_one_account()
    {
        var name = $"race-{Guid.NewGuid():N}@example.com";
        var email = new RecordingEmailSender();
        var handler = new RegisterHandler(
            Users, new PlainHasher(), email, TimeProvider.System, NullLogger<RegisterHandler>.Instance);
        Task<Domain.Common.Result> Register(string address)
            => handler.Handle(new RegisterCommand(address, "Str0ng!Passphrase"), CancellationToken.None);

        var results = await RaceAsync(
            "users", () => Register(name), () => Register(name.ToUpperInvariant()), () => Register(name));

        Assert.Equal(1, results.Count(r => r.IsSuccess));
        var refusals = results.Where(r => r.IsFailure).Select(r => r.Error).ToList();

        // Word for word what a later attempt is told, so losing a race says nothing new.
        Assert.Equal([Duplicate, Duplicate], refusals);
        Assert.Equal(Duplicate, (await Register(name)).Error);
        Assert.Single(email.Sent);
        Assert.Equal(1, await CountAsync("select count(*) from users where normalized_email = upper(@name)", new { name }));
    }

    [Fact]
    public async Task Creating_one_sku_several_times_at_once_makes_one_widget()
    {
        var sku = "FW-" + Guid.NewGuid().ToString("N")[..8];
        var handler = new CreateWidgetHandler(Widgets, TimeProvider.System);
        Task<Domain.Common.Result<Guid>> Create(string typed)
            => handler.Handle(new CreateWidgetCommand(typed, "Racing widget", "", null, 5m, 1), CancellationToken.None);

        var results = await RaceAsync("widgets", () => Create(sku), () => Create(sku.ToUpperInvariant()), () => Create(sku));

        var winner = Assert.Single(results, r => r.IsSuccess);
        Assert.All(results.Where(r => r.IsFailure), r => Assert.Equal("A widget with this SKU already exists.", r.Error));
        Assert.Equal(winner.Value, (await Widgets.GetBySkuAsync(sku.ToUpperInvariant(), CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task A_sku_is_found_by_the_same_rule_that_keeps_it_unique()
    {
        // A row can hold a SKU in any casing, because only the index folds it.
        var widget = await GivenWidget(sku: "Fw-mixed-" + Guid.NewGuid().ToString("N")[..8]);

        var found = await Widgets.GetBySkuAsync(widget.Sku.ToUpperInvariant(), CancellationToken.None);
        var clash = await new CreateWidgetHandler(Widgets, TimeProvider.System).Handle(
            new CreateWidgetCommand(widget.Sku, "Same SKU", "", null, 5m, 1), CancellationToken.None);

        Assert.Equal(widget.Id, found?.Id);
        Assert.Equal("A widget with this SKU already exists.", clash.Error);
    }

    /// <summary>
    /// Runs the requests with <paramref name="table"/> locked against writes but not reads, and lets go
    /// once every one of them is waiting to insert.
    /// </summary>
    private async Task<T[]> RaceAsync<T>(string table, params Func<Task<T>>[] requests)
    {
        await using var blocker = new NpgsqlConnection(db.ConnectionString);
        await blocker.OpenAsync();
        await using var held = await blocker.BeginTransactionAsync();
        await blocker.ExecuteAsync($"lock table {table} in share mode", transaction: held);   // a name from this file

        var racers = requests.Select(Task.Run).ToArray();

        await using var observer = new NpgsqlConnection(db.ConnectionString);
        await observer.OpenAsync();
        var deadline = DateTime.UtcNow + Patience;
        while (await observer.ExecuteScalarAsync<int>(
            "select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'") < racers.Length)
        {
            Assert.DoesNotContain(racers, r => r.IsCompleted);
            Assert.True(DateTime.UtcNow < deadline, "The requests never all reached the insert.");
            await Task.Delay(20);
        }

        await held.CommitAsync();
        return await Task.WhenAll(racers);
    }

    private Task<Domain.Common.Result<Application.Carts.CartView>> Add(Guid userId, Guid widgetId, int quantity)
        => new AddCartItemHandler(Carts, Widgets, TimeProvider.System)
            .Handle(new AddCartItemCommand(null, userId, widgetId, quantity), CancellationToken.None);

    private async Task AssertOnlyCartHolds(Guid userId, params (Guid WidgetId, int Quantity)[] expected)
    {
        Assert.Equal(1, await CountAsync("select count(*) from carts where user_id = @userId", new { userId }));
        var cart = await Carts.GetByUserAsync(userId, CancellationToken.None);
        Assert.Equal(
            expected.OrderBy(e => e.WidgetId),
            cart!.Items.Select(i => (i.WidgetId, i.Quantity)).OrderBy(i => i.WidgetId));
    }

    private async Task<long> CountAsync(string sql, object args)
    {
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        return await connection.ExecuteScalarAsync<long>(sql, args);
    }

    private Task<long> SignupsAsync(Guid userId)
        => CountAsync("select count(*) from audit_events where user_id = @userId and action = 'login.google_signup'", new { userId });

    /// <summary>One person's first Google sign-in, to be run as many times at once as a test likes.</summary>
    private (GoogleIdentity Identity, RecordingEmailSender Email, RecordingSessions Sessions, Func<Task<Domain.Common.Result<AuthResponse>>> SignIn) GoogleSignIn()
    {
        var id = Guid.NewGuid().ToString("N");
        var identity = new GoogleIdentity("sub-" + id, $"google-{id}@example.com", true, "Jane Doe");
        var email = new RecordingEmailSender();
        var sessions = new RecordingSessions();
        var handler = new GoogleLoginHandler(
            new TrustingValidator(identity), Users, sessions, new AuditLog(db.Connections, TimeProvider.System),
            email, TimeProvider.System, NullLogger<GoogleLoginHandler>.Instance);
        return (identity, email, sessions, () => handler.Handle(new GoogleLoginCommand("token"), CancellationToken.None));
    }

    private async Task GivenCartWith(Guid userId, Guid widgetId, int quantity)
    {
        var cart = await Carts.CreateAsync(userId, CancellationToken.None);
        if (quantity > 0)
        {
            await Carts.UpsertItemAsync(cart.Id, widgetId, quantity, Now, CancellationToken.None);
        }
    }

    private async Task<Widget> GivenWidget(string? sku = null, int onHand = 50)
    {
        var id = Guid.NewGuid();
        var widget = new Widget
        {
            Id = id,
            Sku = sku ?? $"FW-{id:N}"[..14].ToUpperInvariant(),
            Name = $"Widget {id:N}"[..16],
            Description = "First-write fixture.",
            Price = 10m,
            QuantityOnHand = onHand,
            IsActive = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        await Widgets.AddAsync(widget, CancellationToken.None);
        return widget;
    }

    private async Task<Guid> GivenUser()
    {
        var id = Guid.NewGuid();
        await Users.AddAsync(
            new User
            {
                Id = id,
                Email = $"first-{id:N}@example.com",
                NormalizedEmail = $"FIRST-{id:N}@EXAMPLE.COM",
                Role = UserRoles.Customer,
                SecurityStamp = Guid.NewGuid(),
                CreatedAt = Now,
            },
            CancellationToken.None);
        return id;
    }

    /// <summary>These tests are about the insert, so the slow hash would only slow them down.</summary>
    private sealed class PlainHasher : IPasswordHasher
    {
        public string Hash(string password) => "plain:" + password;

        public bool Verify(string password, string hash) => hash == Hash(password);
    }

    private sealed class TrustingValidator(GoogleIdentity identity) : IGoogleTokenValidator
    {
        public Task<GoogleIdentity?> ValidateAsync(string idToken, CancellationToken ct)
            => Task.FromResult<GoogleIdentity?>(identity);
    }

    private sealed class RecordingSessions : ISessionIssuer
    {
        public ConcurrentBag<Guid> IssuedTo { get; } = [];

        public Task<AuthResponse> IssueAsync(User user, DateTimeOffset now, CancellationToken ct)
        {
            IssuedTo.Add(user.Id);
            return Task.FromResult(new AuthResponse("access", now, "refresh", now, user.Role));
        }
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        public ConcurrentBag<EmailMessage> Sent { get; } = [];

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }
}
