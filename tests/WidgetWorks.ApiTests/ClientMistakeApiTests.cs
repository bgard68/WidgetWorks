using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WidgetWorks.WebApi.Diagnostics;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// A request the caller got wrong: a field left out, a body that is not JSON.
///
/// A field left out used to become 0 or false, so an edit without a price made a widget free. And a
/// body that could not be read got an empty 400 in Production and a logged 500 in Development.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class ClientMistakeApiTests(ApiFixture api)
{
    /// <summary>Put in the bad requests, so a reply or a log line that repeats one is caught.</summary>
    private const string Marker = "repeated-from-the-request";

    public static TheoryData<string, string, int> UnreadableRequests => new()
    {
        { "{\"" + Marker + "\":", "application/json", 400 },
        { "{\"quantity\":\"" + Marker + "\"}", "application/json", 400 },
        { "", "application/json", 400 },
        { "null", "application/json", 400 },
        { Marker, "text/plain", 415 },
    };

    [Theory]
    [MemberData(nameof(UnreadableRequests))]
    public async Task In_production_an_unreadable_body_is_explained(string body, string contentType, int status)
    {
        var log = new StartupLog();
        await using var factory = api.Factory.WithWebHostBuilder(
            host => host.ConfigureLogging(logging => logging.AddProvider(log)));
        using var client = factory.CreateClient();

        await AssertExplainedAsync(client, "/cart/items", body, contentType, status, log);
    }

    /// <summary>
    /// A small host of its own, because the real one would read the developer's own secrets in
    /// Development. It uses the same two calls Program does.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnreadableRequests))]
    public async Task In_development_the_answer_is_the_same(string body, string contentType, int status)
    {
        var log = new StartupLog();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
            ApplicationName = typeof(ClientMistakeApiTests).Assembly.GetName().Name,
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(log);
        builder.Services.AddWidgetWorksExceptionHandler();
        await using var app = builder.Build();
        app.UseWidgetWorksExceptionHandler();
        app.MapPost("/items", (Item item) => Results.Ok(item));
        await app.StartAsync();
        using var client = app.GetTestClient();

        await AssertExplainedAsync(client, "/items", body, contentType, status, log);
    }

    private sealed record Item(int Quantity);

    private static async Task AssertExplainedAsync(
        HttpClient client, string path, string body, string contentType, int status, StartupLog log)
    {
        using var content = new StringContent(body, Encoding.UTF8, contentType);
        using var response = await client.PostAsync(path, content);

        Assert.Equal(status, (int)response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.NotEqual(string.Empty, text);
        using var answer = JsonDocument.Parse(text);
        Assert.Equal(["error", "correlationId"], answer.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.False(string.IsNullOrWhiteSpace(answer.RootElement.GetProperty("error").GetString()));
        Assert.Equal(
            response.Headers.GetValues(CorrelationId.HeaderName).Single(),
            answer.RootElement.GetProperty("correlationId").GetString());

        // Neither the request nor the framework's own message, which names our parameter types.
        Assert.DoesNotContain(Marker, text);
        Assert.DoesNotContain("parameter", text, StringComparison.OrdinalIgnoreCase);

        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Error);
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains(Marker) || e.Error?.Contains(Marker) == true);
    }

    [Fact]
    public async Task A_missing_query_value_is_explained_too()
    {
        using var client = api.Client();

        var response = await client.GetAsync("/orders/lookup?number=WW-1");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"error\"", text);
        Assert.Contains("\"correlationId\"", text);
    }

    [Theory]
    [InlineData("""{ "name": "Renamed", "description": "Edited.", "isActive": true }""")]
    [InlineData("""{ "name": "Renamed", "description": "Edited.", "price": 6.5 }""")]
    public async Task An_edit_that_leaves_out_the_price_or_the_switch_changes_nothing(string body)
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var id = await CreateWidgetAsync(manager);

        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await manager.PutAsync($"/admin/catalog/widgets/{id}", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var widget = await manager.GetFromJsonAsync<JsonElement>($"/admin/catalog/widgets/{id}");
        Assert.Equal(5m, widget.GetProperty("price").GetDecimal());
        Assert.True(widget.GetProperty("isActive").GetBoolean());
        Assert.NotEqual("Renamed", widget.GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_stock_adjustment_without_an_amount_is_refused()
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var id = await CreateWidgetAsync(manager);

        var response = await manager.PostAsJsonAsync($"/admin/catalog/widgets/{id}/inventory", new { });

        // Any other reason would be the handler's, which means the request got through as a zero.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("correlationId", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_cart_change_without_a_quantity_keeps_the_line()
    {
        using var manager = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var widgetId = await CreateWidgetAsync(manager);
        using var guest = api.Client();
        var add = await guest.PostAsJsonAsync("/cart/items", new { cartId = (Guid?)null, widgetId, quantity = 2 });
        var cartId = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var response = await guest.PutAsJsonAsync($"/cart/{cartId}/items/{widgetId}", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var cart = await guest.GetFromJsonAsync<JsonElement>($"/cart/{cartId}");
        Assert.Equal(2, Assert.Single(cart.GetProperty("items").EnumerateArray()).GetProperty("quantity").GetInt32());
    }

    /// <summary>A guest's cart id is all it takes to open that cart, so it is no more for the log than a password.</summary>
    [Theory]
    [InlineData("application/json", 400, "D")]
    [InlineData("application/json", 400, "N")]
    [InlineData("text/plain", 415, "D")]
    public async Task A_refused_cart_change_does_not_log_the_cart_id(string contentType, int status, string format)
    {
        var log = new StartupLog();
        await using var factory = api.Factory.WithWebHostBuilder(
            host => host.ConfigureLogging(logging => logging.AddProvider(log)));
        using var client = factory.CreateClient();
        var cartId = Guid.NewGuid().ToString(format);
        using var content = new StringContent("{}", Encoding.UTF8, contentType);

        var response = await client.PutAsync($"/cart/{cartId}/items/{Guid.NewGuid()}", content);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Contains(log.Entries, e => e.Message.Contains("/cart/{id}/items/{id}"));
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains(cartId));
    }

    private static async Task<Guid> CreateWidgetAsync(HttpClient manager)
    {
        var response = await manager.PostAsJsonAsync("/admin/catalog/widgets", new
        {
            sku = "API-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            // Sorts last: other suites buy whatever the shop lists first, and this has ten in stock.
            name = "Zz Widget " + Guid.NewGuid().ToString("N")[..6],
            description = "Made by the API suite.",
            imageUrl = (string?)null,
            price = 5m,
            quantityOnHand = 10,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }
}
