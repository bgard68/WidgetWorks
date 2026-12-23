using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// What a stranger can do with the sign-ins the demo publishes. They stay public on purpose, so each
/// test here signs in with one and proves the damage stops: shoppers' addresses are masked, the seeded
/// catalogue cannot be removed, and no outside picture reaches the storefront.
/// </summary>
[Collection(ApiCollection.Name)]
public class PublishedLoginExposureTests(ApiFixture api)
{
    private static string FreshShopper() => $"shopper-{Guid.NewGuid():N}@example.com";

    private static async Task<Guid> SeededWidgetIdAsync(HttpClient client, string sku)
    {
        var page = await client.GetFromJsonAsync<JsonElement>($"/catalog/widgets?search={sku}");
        return page.GetProperty("items").EnumerateArray()
            .Single(w => w.GetProperty("sku").GetString() == sku)
            .GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> PlaceOrderAsync(HttpClient client, string email, string sku = "WW-020")
    {
        var widgetId = await SeededWidgetIdAsync(client, sku);
        var add = await client.PostAsJsonAsync("/cart/items", new { cartId = (Guid?)null, widgetId, quantity = 1 });
        add.EnsureSuccessStatusCode();
        var cartId = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var checkout = await client.PostAsJsonAsync("/checkout", new
        {
            cartId,
            email,
            name = "Jane Doe",
            line1 = "1 Main St",
            line2 = (string?)null,
            city = "Springfield",
            state = "CA",
            postalCode = "90001",
            country = "US",
            shippingMethod = "Standard",
            paymentToken = "tok_ok",
        });
        checkout.EnsureSuccessStatusCode();
        return await checkout.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>The body mentions the order, in masked form, and nowhere holds the address itself.</summary>
    private static async Task AssertMaskedAsync(HttpResponseMessage response, string email)
    {
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(email.Split('@')[0], body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("s***@example.com", body);
    }

    [Fact]
    public async Task Staff_order_lists_and_searches_mask_the_shoppers_address()
    {
        var email = FreshShopper();
        using var guest = api.Client();
        var number = (await PlaceOrderAsync(guest, email)).GetProperty("orderNumber").GetString();
        await PlaceOrderAsync(guest, email);   // the pair is what puts it on the duplicates list

        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);

        await AssertMaskedAsync(await manager.GetAsync("/admin/orders/?limit=200"), email);
        await AssertMaskedAsync(await manager.GetAsync($"/admin/orders/search?q={number}"), email);
        await AssertMaskedAsync(await manager.GetAsync("/admin/orders/search?q=WW-&limit=100"), email);
        await AssertMaskedAsync(await manager.GetAsync("/admin/orders/payment-exceptions"), email);

        // A customer on the phone still gets found by the address they give.
        var byEmail = await manager.GetAsync($"/admin/orders/search?q={email}");
        await AssertMaskedAsync(byEmail, email);
        Assert.Equal(2, (await byEmail.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());
    }

    [Fact]
    public async Task Staff_actions_on_an_order_answer_with_a_masked_address()
    {
        var email = FreshShopper();
        using var guest = api.Client();
        var shipped = (await PlaceOrderAsync(guest, email)).GetProperty("orderId").GetGuid();
        var refunded = (await PlaceOrderAsync(guest, email)).GetProperty("orderId").GetGuid();

        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);

        await AssertMaskedAsync(
            await manager.PostAsJsonAsync($"/admin/orders/{shipped}/status", new { status = "Shipped", trackingNumber = "T-1" }), email);
        await AssertMaskedAsync(await manager.PostAsync($"/admin/orders/{refunded}/refund", null), email);
    }

    [Theory]
    [InlineData(ApiFixture.ManagerEmail)]
    [InlineData(ApiFixture.AdminEmail)]
    public async Task Opening_one_order_as_staff_masks_the_shoppers_address(string staffEmail)
    {
        var email = FreshShopper();
        using var guest = api.Client();
        var orderId = (await PlaceOrderAsync(guest, email)).GetProperty("orderId").GetGuid();

        using var staff = await api.SignedInAsync(staffEmail);

        await AssertMaskedAsync(await staff.GetAsync($"/admin/orders/{orderId}"), email);
    }

    [Fact]
    public async Task The_shared_demo_customer_does_not_see_what_the_last_visitor_typed()
    {
        var email = FreshShopper();
        using var visitor = await api.SignedInAsync(ApiFixture.CustomerEmail);
        var orderId = (await PlaceOrderAsync(visitor, email)).GetProperty("orderId").GetGuid();

        using var nextVisitor = await api.SignedInAsync(ApiFixture.CustomerEmail);
        await AssertMaskedAsync(await nextVisitor.GetAsync("/orders"), email);
        await AssertMaskedAsync(await nextVisitor.GetAsync($"/orders/{orderId}"), email);
    }

    [Fact]
    public async Task A_demo_customer_that_predates_the_protected_flag_is_masked_too()
    {
        var typed = FreshShopper();
        var (visitor, account) = await api.FreshCustomerAsync();
        using var _visitor = visitor;
        await PlaceOrderAsync(visitor, typed);

        // The account exists first and is named as the demo customer second, so the seeder skips it
        // and it never gets the flag.
        await using var host = api.FactoryWith(("Seed:DemoCustomerEmail", account));
        using var next = host.CreateClient();
        next.DefaultRequestHeaders.Authorization = visitor.DefaultRequestHeaders.Authorization;

        await AssertMaskedAsync(await next.GetAsync("/orders"), typed);
    }

    [Fact]
    public async Task A_real_customer_still_sees_their_own_address_in_full()
    {
        var (customer, email) = await api.FreshCustomerAsync();
        using var _customer = customer;
        var orderId = (await PlaceOrderAsync(customer, email)).GetProperty("orderId").GetGuid();

        var listed = Assert.Single((await customer.GetFromJsonAsync<JsonElement>("/orders")).EnumerateArray());
        Assert.Equal(email, listed.GetProperty("email").GetString());

        var opened = await customer.GetFromJsonAsync<JsonElement>($"/orders/{orderId}");
        Assert.Equal(email, opened.GetProperty("email").GetString());
    }

    [Theory]
    [InlineData("WW-074", false)]
    [InlineData("WW-075", true)]
    public async Task The_published_administrator_cannot_remove_a_seeded_widget(string sku, bool ordered)
    {
        using var guest = api.Client();
        if (ordered)
        {
            // An order line turns a delete into an archive, which used to be permanent.
            await PlaceOrderAsync(guest, FreshShopper(), sku);
        }

        var id = await SeededWidgetIdAsync(guest, sku);
        using var admin = await api.SignedInAsync(ApiFixture.AdminEmail);

        var refused = await admin.DeleteAsync($"/admin/catalog/widgets/{id}");

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("starting catalogue", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, (await guest.GetAsync($"/catalog/widgets/{id}")).StatusCode);
    }

    [Fact]
    public async Task A_strangers_widget_cannot_take_a_seeded_widgets_place()
    {
        // A stranger's widget under a seeded SKU would stay until the next restart, and keep its stock
        // after it. The way in was to delete the never-ordered original and create another in its place.
        const string sku = "WW-073";
        using var admin = await api.SignedInAsync(ApiFixture.AdminEmail);
        var original = await SeededWidgetIdAsync(admin, sku);

        await admin.DeleteAsync($"/admin/catalog/widgets/{original}");
        foreach (var spelling in new[] { sku, " ww-073 " })
        {
            var taken = await admin.PostAsJsonAsync("/admin/catalog/widgets", new
            {
                sku = spelling,
                name = "Stranger's widget",
                description = "",
                price = 0m,
                quantityOnHand = 1,
            });
            Assert.Equal(HttpStatusCode.BadRequest, taken.StatusCode);
        }

        // Nor by editing: a SKU sent with an edit is ignored, whichever widget it is aimed at.
        var created = await admin.PostAsJsonAsync("/admin/catalog/widgets", NewWidget(null));
        var added = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        async Task<string?> SkuAfterEditAsync(Guid id, string newSku, string name, decimal price)
        {
            var edit = await admin.PutAsJsonAsync($"/admin/catalog/widgets/{id}",
                new { sku = newSku, name, description = "", price, isActive = true });
            Assert.Equal(HttpStatusCode.NoContent, edit.StatusCode);
            var widget = await admin.GetFromJsonAsync<JsonElement>($"/admin/catalog/widgets/{id}");
            return widget.GetProperty("sku").GetString();
        }

        // Keeps its name: other tests buy whichever widget sorts first, and this one has a stock of 1.
        Assert.StartsWith("API-", await SkuAfterEditAsync(added, sku, "Picture Widget", 5m));
        Assert.Equal(sku, await SkuAfterEditAsync(original, "API-MOVED", "Widget Builder Kit Slate", 114.99m));
        Assert.Equal(original, await SeededWidgetIdAsync(admin, sku));
    }

    [Fact]
    public async Task Restarting_the_app_undoes_what_a_visitor_did_to_the_demo_widgets()
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var edited = await SeededWidgetIdAsync(manager, "WW-071");
        var archived = await SeededWidgetIdAsync(manager, "WW-072");
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync();
        try
        {
            var edit = await manager.PutAsJsonAsync($"/admin/catalog/widgets/{edited}",
                new { name = "Rude Name", description = "Rude text.", imageUrl = "/products/widget.svg", price = 0m, isActive = false });
            Assert.Equal(HttpStatusCode.NoContent, edit.StatusCode);

            // Not possible through the API any more, but a database from before that may hold one.
            await connection.ExecuteAsync(
                "update widgets set is_active = false, archived_at = now() where id = @archived", new { archived });
            Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync($"/catalog/widgets/{edited}")).StatusCode);

            var log = new StartupLog();
            await using var host = api.FactoryWith()
                .WithWebHostBuilder(web => web.ConfigureLogging(logging => logging.AddProvider(log)));
            using var shopper = host.CreateClient();

            var widget = await shopper.GetFromJsonAsync<JsonElement>($"/catalog/widgets/{edited}");
            Assert.Equal("Widget Pro Kit Slate", widget.GetProperty("name").GetString());
            Assert.Equal("Bundle of assorted widgets and accessories.", widget.GetProperty("description").GetString());
            Assert.Equal(91.99m, widget.GetProperty("price").GetDecimal());
            Assert.Equal(JsonValueKind.Null, widget.GetProperty("imageUrl").ValueKind);
            Assert.Equal(archived, await SeededWidgetIdAsync(shopper, "WW-072"));

            // At least these two: other tests in this suite may have left a seeded widget changed.
            var line = Assert.Single(log.Entries, e => e.Message.Contains("demo widgets to their original", StringComparison.Ordinal));
            Assert.True(int.Parse(line.Message.Split(' ')[1], CultureInfo.InvariantCulture) >= 2, line.Message);

            // A start that finds nothing to put back says nothing.
            var quiet = new StartupLog();
            await using var again = api.FactoryWith()
                .WithWebHostBuilder(web => web.ConfigureLogging(logging => logging.AddProvider(quiet)));
            using var _again = again.CreateClient();
            Assert.DoesNotContain(quiet.Entries, e => e.Message.Contains("demo widgets", StringComparison.Ordinal));
        }
        finally
        {
            // Only matters when the restart did not do it: later tests share these rows.
            await connection.ExecuteAsync(
                @"update widgets set name = 'Widget Pro Kit Slate', description = 'Bundle of assorted widgets and accessories.',
                                     image_url = null, price = 91.99, is_active = true where id = @edited;
                  update widgets set is_active = true, archived_at = null where id = @archived;",
                new { edited, archived });
        }
    }

    [Fact]
    public async Task The_app_still_starts_when_the_demo_widgets_cannot_be_restored()
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync();
        try
        {
            // The restore is the only part of startup that updates widgets, so only it fails here.
            await connection.ExecuteAsync(
                @"update widgets set name = 'Rude Name' where sku = 'WW-070';
                  create function refuse_widget_update() returns trigger language plpgsql as
                      $$ begin raise exception 'Password=must-not-be-logged'; end $$;
                  create trigger refuse_widget_update before update on widgets
                      for each row execute function refuse_widget_update();");

            var log = new StartupLog();
            await using var host = api.FactoryWith()
                .WithWebHostBuilder(web => web.ConfigureLogging(logging => logging.AddProvider(log)));
            using var client = host.CreateClient();

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/catalog/widgets")).StatusCode);
            var error = Assert.Single(log.Entries, e => e.Message.Contains("were not restored", StringComparison.Ordinal));
            Assert.Equal(LogLevel.Error, error.Level);
            Assert.Contains("next start tries again", error.Message);
            Assert.Contains("P0001", error.Message);
            Assert.DoesNotContain(log.Entries, e => $"{e.Message}{e.Error}".Contains("must-not-be-logged", StringComparison.Ordinal));
        }
        finally
        {
            await connection.ExecuteAsync(
                @"drop trigger if exists refuse_widget_update on widgets;
                  drop function if exists refuse_widget_update();
                  update widgets set name = 'Mini Widget Turbine Mint' where sku = 'WW-070';");
        }
    }

    [Theory]
    [InlineData("https://evil.example/pixel.gif")]
    [InlineData("https://lh3.googleusercontent.com/a/stranger")]
    [InlineData("//evil.example/pixel.svg")]
    [InlineData("data:image/svg+xml,<svg/>")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/products/../admin.svg")]
    [InlineData("/products/%2e%2e/x.svg")]
    [InlineData("/products/ww-001.svg?x=1")]
    [InlineData("/products/ww-001.svg\n//evil.example/x.svg")]
    [InlineData("/products/ww-001.png")]
    [InlineData("products/ww-001.svg")]
    public async Task A_widget_image_must_be_one_of_the_stores_own_pictures(string imageUrl)
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);

        var create = await manager.PostAsJsonAsync("/admin/catalog/widgets", NewWidget(imageUrl));
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);

        var id = await SeededWidgetIdAsync(manager, "WW-001");
        var update = await manager.PutAsJsonAsync($"/admin/catalog/widgets/{id}", new
        {
            name = "Standard Widget Block Cobalt",
            description = "The dependable everyday widget.",
            imageUrl,
            price = 9.99m,
            isActive = true,
        });
        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/products/ww-001.svg")]
    [InlineData("/products/widget.svg")]
    public async Task The_stores_own_pictures_and_no_picture_are_still_accepted(string? imageUrl)
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);

        var create = await manager.PostAsJsonAsync("/admin/catalog/widgets", NewWidget(imageUrl));

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
    }

    private static object NewWidget(string? imageUrl) => new
    {
        sku = "API-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
        name = "Picture Widget",
        description = "Made by the API suite.",
        imageUrl,
        price = 5m,
        quantityOnHand = 1,
    };

    [Theory]
    [InlineData("revoke-sessions", "account.secured_by_admin")]
    [InlineData("reset-2fa", "2fa.reset_by_admin")]
    public async Task An_administrators_action_on_an_account_records_who_did_it(string route, string action)
    {
        var (victim, email) = await api.FreshCustomerAsync();
        using var _victim = victim;

        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync();
        Task<Guid> IdOf(string address) => connection.ExecuteScalarAsync<Guid>(
            "select id from users where normalized_email = @Email", new { Email = address.ToUpperInvariant() });

        var victimId = await IdOf(email);
        using var admin = await api.SignedInAsync(ApiFixture.AdminEmail);
        (await admin.PostAsync($"/admin/users/{victimId}/{route}", null)).EnsureSuccessStatusCode();

        // The newest entry about this account, whatever it is called.
        var entry = await connection.QueryFirstAsync<(string Action, string Detail)>(
            "select action, detail from audit_events where user_id = @victimId order by created_at desc limit 1", new { victimId });
        Assert.Equal(action, entry.Action);
        Assert.Contains((await IdOf(ApiFixture.AdminEmail)).ToString(), entry.Detail);
    }

    [Fact]
    public async Task Securing_your_own_account_is_not_recorded_as_an_administrators_doing()
    {
        var (customer, email) = await api.FreshCustomerAsync();
        using var _customer = customer;
        (await customer.PostAsync("/auth/secure-account", null)).EnsureSuccessStatusCode();

        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync();
        var action = await connection.QuerySingleAsync<string>(
            @"select a.action from audit_events a join users u on u.id = a.user_id
              where u.normalized_email = @Email and a.action like 'account.secured%'",
            new { Email = email.ToUpperInvariant() });

        Assert.Equal("account.secured", action);
    }
}
