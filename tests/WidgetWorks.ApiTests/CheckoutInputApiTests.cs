using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Npgsql;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// Hostile and malformed input at the cart, checkout, catalogue and order-lookup boundary, over HTTP.
///
/// Every case here either took the shop's stock, stored something it should not have, or came back
/// as a 500 before the check it pins existed. The answer asserted throughout is a 400 with nothing
/// changed behind it.
/// </summary>
[Collection(ApiCollection.Name)]
public class CheckoutInputApiTests(ApiFixture api)
{
    /// <summary>A widget of the test's own, so nothing here depletes stock another suite relies on.</summary>
    private async Task<Guid> GivenWidgetAsync(HttpClient staff, int onHand = 100)
    {
        var token = Guid.NewGuid().ToString("N")[..8];
        var created = await staff.PostAsJsonAsync("/admin/catalog/widgets", new
        {
            sku = $"IN-{token}",
            name = $"Zz Input Widget {token}",
            description = "Input-boundary fixture.",
            imageUrl = (string?)null,
            price = 10m,
            quantityOnHand = onHand,
        });
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private Task<HttpClient> StaffAsync() => api.SignedInAsync(ApiFixture.ManagerEmail);

    private static Task<HttpResponseMessage> AddAsync(HttpClient client, Guid? cartId, Guid widgetId, int quantity)
        => client.PostAsJsonAsync("/cart/items", new { cartId, widgetId, quantity });

    private static async Task<Guid> CartWithAsync(HttpClient client, Guid widgetId, int quantity = 1)
    {
        var response = await AddAsync(client, null, widgetId, quantity);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>A valid checkout body as a dictionary, so one field at a time can be spoiled.</summary>
    private static Dictionary<string, object?> Body(Guid cartId, string? field = null, string? value = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["cartId"] = cartId,
            ["email"] = "guest@widgetworks.test",
            ["name"] = "Jane Doe",
            ["line1"] = "1 Main St",
            ["line2"] = null,
            ["city"] = "Springfield",
            ["state"] = "CA",
            ["postalCode"] = "90001",
            ["country"] = "US",
            ["shippingMethod"] = "Standard",
            ["paymentToken"] = "tok_ok",
        };
        if (field is not null)
        {
            body[field] = value;
        }

        return body;
    }

    private async Task<int> ReservedAsync(Guid widgetId)
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync();
        return await connection.ExecuteScalarAsync<int>(
            "select quantity_reserved from widgets where id = @widgetId", new { widgetId });
    }

    [Fact]
    public async Task One_shopper_cannot_put_the_whole_stock_of_a_widget_in_a_cart()
    {
        using var staff = await StaffAsync();
        using var guest = api.Client();
        var widgetId = await GivenWidgetAsync(staff);

        var grab = await AddAsync(guest, null, widgetId, 100);
        Assert.Equal(HttpStatusCode.BadRequest, grab.StatusCode);

        var cartId = await CartWithAsync(guest, widgetId, quantity: 10);
        var raise = await guest.PutAsJsonAsync($"/cart/{cartId}/items/{widgetId}", new { quantity = 11 });
        Assert.Equal(HttpStatusCode.BadRequest, raise.StatusCode);
    }

    [Fact]
    public async Task A_cart_written_before_the_limit_existed_cannot_be_checked_out_over_it()
    {
        using var staff = await StaffAsync();
        using var guest = api.Client();
        var widgetId = await GivenWidgetAsync(staff);
        var cartId = await CartWithAsync(guest, widgetId);

        // Past the cart endpoints entirely: this is a row that was already there on the day the
        // limit shipped, or one that slipped through two adds racing each other.
        await using (var connection = new NpgsqlConnection(api.ConnectionString))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync(
                "update cart_items set quantity = 100 where cart_id = @cartId", new { cartId });
        }

        var response = await guest.PostAsJsonAsync("/checkout", Body(cartId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await ReservedAsync(widgetId));
    }

    public static TheoryData<string, string> RefusedFields()
    {
        var long300 = new string('x', 300);
        var nul = "a" + (char)0 + "b";
        var lineBreak = "a" + (char)13 + (char)10 + "FORGED";

        return new TheoryData<string, string>
        {
            { "email", "victim-one@widgetworks.test,victim-two@widgetworks.test" },
            { "email", "guest@widgetworks.test" + (char)13 + (char)10 + "FORGED" },
            { "email", "one@two@widgetworks.test" },
            { "email", "@" },
            { "email", new string('x', 250) + "@widgetworks.test" },
            { "name", long300 },
            { "name", nul },
            { "name", lineBreak },
            { "line1", long300 },
            { "line1", nul },
            { "line2", long300 },
            { "line2", nul },
            { "city", long300 },
            { "city", nul },
            { "postalCode", long300 },
            { "postalCode", nul },
            { "country", long300 },
            { "country", nul },
            { "shippingMethod", long300 },
            { "paymentToken", long300 },
            { "state", "California" },
            { "state", "ZZ" },
            { "state", nul },
        };
    }

    [Theory]
    [MemberData(nameof(RefusedFields))]
    public async Task A_checkout_field_that_does_not_fit_is_a_400_and_places_nothing(string field, string value)
    {
        using var staff = await StaffAsync();
        using var guest = api.Client();
        var widgetId = await GivenWidgetAsync(staff);
        var cartId = await CartWithAsync(guest, widgetId);

        var response = await guest.PostAsJsonAsync("/checkout", Body(cartId, field, value));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await ReservedAsync(widgetId));
    }

    [Fact]
    public async Task A_state_with_no_sales_tax_still_checks_out()
    {
        using var staff = await StaffAsync();
        using var guest = api.Client();
        var cartId = await CartWithAsync(guest, await GivenWidgetAsync(staff));

        // Oregon genuinely charges none. Refusing unknown states must not become refusing a zero rate.
        var response = await guest.PostAsJsonAsync("/checkout", Body(cartId, "state", "or"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Only_a_demo_account_itself_can_order_under_its_address()
    {
        // The seeder marks every order with a demo address as a showcase order, which staff can then
        // neither cancel nor refund. Typing that address must not be enough to earn it.
        using var staff = await StaffAsync();
        using var guest = api.Client();
        using var demo = await api.SignedInAsync(ApiFixture.CustomerEmail);
        var widgetId = await GivenWidgetAsync(staff);
        var typed = $" {ApiFixture.CustomerEmail.ToUpperInvariant()} ";

        var refused = await guest.PostAsJsonAsync("/checkout", Body(await CartWithAsync(guest, widgetId), "email", typed));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(0, await ReservedAsync(widgetId));

        var add = await AddAsync(demo, null, widgetId, 1);
        var cartId = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var accepted = await demo.PostAsJsonAsync("/checkout", Body(cartId, "email", ApiFixture.CustomerEmail));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Fact]
    public async Task A_quote_does_not_reveal_a_signed_in_customers_cart()
    {
        using var staff = await StaffAsync();
        var (customer, _) = await api.FreshCustomerAsync();
        using var _customer = customer;
        using var stranger = api.Client();
        var cartId = await CartWithAsync(customer, await GivenWidgetAsync(staff));
        var body = new { cartId, stateCode = "CA", shippingMethod = "Standard" };

        Assert.Equal(HttpStatusCode.OK, (await customer.PostAsJsonAsync("/checkout/quote", body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await stranger.PostAsJsonAsync("/checkout/quote", body)).StatusCode);
    }

    [Theory]
    [InlineData("hidden")]
    [InlineData("archived")]
    public async Task A_widget_withdrawn_from_sale_cannot_be_bought_from_a_cart_that_already_holds_it(string how)
    {
        using var admin = await api.SignedInAsync(ApiFixture.AdminEmail);
        using var guest = api.Client();
        var widgetId = await GivenWidgetAsync(admin);

        if (how == "archived")
        {
            // An order line is what makes the delete below archive the widget rather than remove it.
            var earlier = await CartWithAsync(guest, widgetId);
            (await guest.PostAsJsonAsync("/checkout", Body(earlier))).EnsureSuccessStatusCode();
        }

        var cartId = await CartWithAsync(guest, widgetId, quantity: 2);
        var reservedBefore = await ReservedAsync(widgetId);

        var withdrawn = how == "archived"
            ? await admin.DeleteAsync($"/admin/catalog/widgets/{widgetId}")
            : await admin.PutAsJsonAsync(
                $"/admin/catalog/widgets/{widgetId}",
                new { name = $"Zz Hidden {widgetId:N}", description = "", imageUrl = (string?)null, price = 10m, isActive = false });
        withdrawn.EnsureSuccessStatusCode();

        var response = await guest.PostAsJsonAsync("/checkout", Body(cartId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(reservedBefore, await ReservedAsync(widgetId));

        // The cart says which line is the problem, or the shopper has no way to fix it.
        var cart = await guest.GetFromJsonAsync<JsonElement>($"/cart/{cartId}");
        Assert.Equal(0, cart.GetProperty("items")[0].GetProperty("quantityAvailable").GetInt32());
    }

    [Theory]
    [InlineData("/catalog/widgets?page=2147483647&pageSize=100")]
    [InlineData("/catalog/widgets?page=200000000")]
    public async Task A_page_far_past_the_end_is_empty_rather_than_an_error(string path)
    {
        using var client = api.Client();

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, page.GetProperty("items").GetArrayLength());
    }

    [Theory]
    [InlineData("/catalog/widgets?search=a%00b")]
    [InlineData("/catalog/widgets?category=a%00b")]
    [InlineData("/orders/lookup?number=a%00b&email=guest@widgetworks.test")]
    [InlineData("/orders/lookup?number=WW-1&email=a%00b@widgetworks.test")]
    [InlineData("/orders/lookup?number=WW-1&email=one@widgetworks.test,two@widgetworks.test")]
    public async Task Query_text_the_database_cannot_hold_is_a_400(string path)
    {
        using var client = api.Client();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Over_long_query_text_is_a_400()
    {
        using var client = api.Client();
        var text = new string('x', 300);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/catalog/widgets?search={text}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/catalog/widgets?category={text}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/orders/lookup?number={text}&email=a@b.test")).StatusCode);
    }

    [Theory]
    [InlineData("/admin/orders/search?q=a%00b")]
    [InlineData("/admin/catalog/widgets?search=a%00b")]
    public async Task Staff_searches_refuse_text_the_database_cannot_hold(string path)
    {
        using var staff = await StaffAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await staff.GetAsync(path)).StatusCode);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("description")]
    [InlineData("imageUrl")]
    [InlineData("sku")]
    public async Task Widget_text_is_bounded_and_free_of_control_characters(string field)
    {
        using var staff = await StaffAsync();

        foreach (var value in new[] { new string('x', 5000), "a" + (char)0 + "b" })
        {
            var body = new Dictionary<string, object?>
            {
                ["sku"] = $"IN-{Guid.NewGuid().ToString("N")[..8]}",
                ["name"] = $"Zz {Guid.NewGuid():N}",
                ["description"] = "",
                ["imageUrl"] = null,
                ["price"] = 10m,
                ["quantityOnHand"] = 1,
                [field] = value,
            };

            var response = await staff.PostAsJsonAsync("/admin/catalog/widgets", body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task An_address_the_database_cannot_hold_is_just_an_unknown_one()
    {
        using var client = api.Client();
        var email = "a" + (char)0 + "b@widgetworks.test";

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/auth/login", new { email, password = ApiFixture.Password })).StatusCode);

        // The same answer as for any address, so it says nothing about which ones have an account.
        var unknown = await client.PostAsJsonAsync("/auth/forgot-password", new { email = "nobody@widgetworks.test" });
        Assert.Equal(unknown.StatusCode, (await client.PostAsJsonAsync("/auth/forgot-password", new { email })).StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData('\n')]
    public async Task A_name_with_something_invisible_in_it_is_refused(int code)
    {
        var displayName = "Jane" + (char)code + "Doe";
        using var visitor = api.Client();
        var (customer, _) = await api.FreshCustomerAsync();
        using var _customer = customer;

        var registered = await visitor.PostAsJsonAsync("/auth/register",
            new { email = $"name-{Guid.NewGuid():N}@widgetworks.test", password = ApiFixture.Password, displayName });

        Assert.Equal(HttpStatusCode.BadRequest, registered.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await customer.PutAsJsonAsync("/account/profile", new { displayName })).StatusCode);
    }

    [Fact]
    public async Task A_price_too_large_to_store_is_refused()
    {
        using var staff = await StaffAsync();

        var response = await staff.PostAsJsonAsync("/admin/catalog/widgets", new
        {
            sku = $"IN-{Guid.NewGuid().ToString("N")[..8]}",
            name = $"Zz {Guid.NewGuid():N}",
            description = "",
            imageUrl = (string?)null,
            price = 99_999_999_999m,
            quantityOnHand = 1,
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("victim-one@widgetworks.test,victim-two@widgetworks.test")]
    [InlineData("x@widgetworks.test\r\nFORGED")]
    public async Task Registration_takes_one_plain_address_only(string email)
    {
        using var client = api.Client();

        var response = await client.PostAsJsonAsync("/auth/register", new { email, password = ApiFixture.Password });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
