using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// Hiding a widget and adjusting its stock over HTTP: who may, what a retry is told, and that a key
/// from a request header is checked before anything is done with it.
/// </summary>
[Collection(ApiCollection.Name)]
public class AdminCatalogApiTests(ApiFixture api)
{
    private static async Task<Guid> CreateWidgetAsync(HttpClient staff)
    {
        var response = await staff.PostAsJsonAsync("/admin/catalog/widgets", new
        {
            sku = "ADM-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            name = "Admin Widget",
            description = "Made by the API suite.",
            imageUrl = (string?)null,
            price = 10m,
            quantityOnHand = 10,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static Task<JsonElement> WidgetAsync(HttpClient staff, Guid id)
        => staff.GetFromJsonAsync<JsonElement>($"/admin/catalog/widgets/{id}");

    private static async Task<HttpResponseMessage> AdjustAsync(HttpClient client, Guid id, int delta, params string[] keys)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/admin/catalog/widgets/{id}/inventory")
        {
            Content = JsonContent.Create(new { quantityOnHandDelta = delta }),
        };
        Assert.True(request.Headers.TryAddWithoutValidation("Idempotency-Key", keys));
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Only_staff_may_hide_a_widget()
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var id = await CreateWidgetAsync(manager);
        var path = $"/admin/catalog/widgets/{id}/visibility";
        var hide = new { isActive = false };

        using var anonymous = api.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync(path, hide)).StatusCode);

        using var customer = await api.SignedInAsync(ApiFixture.CustomerEmail);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.PutAsJsonAsync(path, hide)).StatusCode);
        Assert.True((await WidgetAsync(manager, id)).GetProperty("isActive").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await manager.PutAsJsonAsync(path, hide)).StatusCode);
        Assert.False((await WidgetAsync(manager, id)).GetProperty("isActive").GetBoolean());

        using var admin = await api.SignedInAsync(ApiFixture.AdminEmail);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync(path, new { isActive = true })).StatusCode);
        Assert.True((await WidgetAsync(manager, id)).GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public async Task Hiding_a_widget_takes_it_out_of_the_store_and_leaves_its_details_alone()
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var id = await CreateWidgetAsync(manager);
        await manager.PutAsJsonAsync($"/admin/catalog/widgets/{id}", new
        {
            name = "Repriced",
            description = "Edited.",
            imageUrl = (string?)null,
            price = 15m,
            isActive = true,
        });

        // Anything else in the body is ignored, including the price an old page would have sent.
        var hide = await manager.PutAsJsonAsync(
            $"/admin/catalog/widgets/{id}/visibility", new { isActive = false, price = 10m, name = "Admin Widget" });

        Assert.Equal(HttpStatusCode.NoContent, hide.StatusCode);
        var widget = await WidgetAsync(manager, id);
        Assert.Equal(15m, widget.GetProperty("price").GetDecimal());
        Assert.Equal("Repriced", widget.GetProperty("name").GetString());

        using var shopper = api.Client();
        Assert.Equal(HttpStatusCode.NotFound, (await shopper.GetAsync($"/catalog/widgets/{id}")).StatusCode);
    }

    [Fact]
    public async Task Hiding_needs_the_switch_and_a_widget_that_exists()
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var id = await CreateWidgetAsync(manager);

        // Read as false, a missing switch would hide the widget.
        var empty = await manager.PutAsJsonAsync($"/admin/catalog/widgets/{id}/visibility", new { });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.True((await WidgetAsync(manager, id)).GetProperty("isActive").GetBoolean());

        var unknown = await manager.PutAsJsonAsync($"/admin/catalog/widgets/{Guid.NewGuid()}/visibility", new { isActive = true });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("Widget not found.", await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_repeated_adjustment_is_answered_again_and_applied_once()
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var id = await CreateWidgetAsync(manager);
        var key = Guid.NewGuid().ToString();

        var first = await AdjustAsync(manager, id, 10, key);
        var retry = await AdjustAsync(manager, id, 10, key);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.False(first.Headers.Contains("Idempotent-Replay"));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("true", Assert.Single(retry.Headers.GetValues("Idempotent-Replay")));
        Assert.Equal(await first.Content.ReadAsStringAsync(), await retry.Content.ReadAsStringAsync());
        Assert.Equal(20, (await WidgetAsync(manager, id)).GetProperty("quantityAvailable").GetInt32());
    }

    [Fact]
    public async Task A_key_reused_for_another_amount_is_a_409_with_the_code_checkout_uses()
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var id = await CreateWidgetAsync(manager);
        var key = Guid.NewGuid().ToString();
        await AdjustAsync(manager, id, 10, key);

        var reused = await AdjustAsync(manager, id, -10, key);

        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        var body = await reused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("idempotency_key_reused", body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        Assert.Equal(20, (await WidgetAsync(manager, id)).GetProperty("quantityAvailable").GetInt32());
    }

    public static TheoryData<string[]> HostileKeys() => new(
        [new string('k', 201)],
        [new string('k', 5000)],
        ["key with a space"],
        ["key<script>alert(1)</script>"],
        ["'; drop table widgets; --"],
        ["key%0d%0aforged"],
        ["one", "two"]);

    [Theory]
    [MemberData(nameof(HostileKeys))]
    public async Task A_hostile_or_oversized_key_is_a_400_and_moves_nothing(string[] keys)
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var id = await CreateWidgetAsync(manager);

        var response = await AdjustAsync(manager, id, 10, keys);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("Idempotency-Key", body);
        Assert.DoesNotContain(keys[0], body);
        Assert.Equal(10, (await WidgetAsync(manager, id)).GetProperty("quantityAvailable").GetInt32());
    }
}
