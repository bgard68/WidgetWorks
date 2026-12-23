using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace WidgetWorks.ApiTests;

[Collection(ApiCollection.Name)]
public class WebhookAndHealthApiTests(ApiFixture api)
{
    [Fact]
    public async Task Health_reports_ok_once_migrations_have_run()
    {
        using var client = api.Client();

        var body = await client.GetFromJsonAsync<JsonElement>("/health");

        Assert.Equal("ok", body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_webhook_for_an_unknown_provider_is_a_404()
    {
        using var client = api.Client();

        var response = await client.PostAsync("/webhooks/payments/braintree",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"outcome\":\"succeeded\"}")]   // missing reference
    public async Task An_unparseable_webhook_is_a_400(string payload)
    {
        using var client = api.Client();

        var response = await client.PostAsync("/webhooks/payments/mock",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    [InlineData("{\"reference\":5}")]
    [InlineData("{\"reference\":[]}")]
    [InlineData("{\"reference\":\"r\",\"outcome\":7}")]
    [InlineData("{\"reference\":\"\\ud800\"}")]     // half a surrogate pair: valid JSON, not valid text
    [InlineData("{\"reference\":\"r\\u0000\"}")]    // a NUL, which PostgreSQL refuses in text
    public async Task Valid_json_of_the_wrong_shape_is_a_400_and_not_a_500(string payload)
    {
        using var client = api.Client();

        var response = await client.PostAsync("/webhooks/payments/mock",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        // Anyone can post here, so a body that crashes the parser is an error log entry on demand.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // no Content-Length, so the size is only discovered by reading
    public async Task An_oversized_webhook_is_a_413_and_is_not_read_to_the_end(bool declaresLength)
    {
        using var client = api.Client();
        using var body = new CountingStream(new byte[8 * 1024 * 1024]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/payments/mock")
        {
            Content = new StreamContent(body),
        };
        request.Content.Headers.ContentLength = declaresLength ? body.Length : null;
        request.Headers.TransferEncodingChunked = !declaresLength;

        var response = await client.SendAsync(request);

        // Nothing has been verified at this point, so the size has to be settled before the body is
        // held in memory rather than after.
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.InRange(body.BytesRead, 0, 1024 * 1024);
    }

    [Fact]
    public async Task A_large_but_genuine_webhook_is_still_read()
    {
        using var client = api.Client();
        var payload = $"{{\"reference\":\"mock_pi_unknown\",\"outcome\":\"succeeded\",\"padding\":\"{new string('x', 60_000)}\"}}";

        var response = await client.PostAsync("/webhooks/payments/mock",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_flood_of_webhooks_is_rejected_without_using_up_the_checkout_budget()
    {
        using var factory = api.FactoryWith(
            ("RateLimiting:Webhook:PermitLimit", "2"),
            ("RateLimiting:Checkout:PermitLimit", "1"),
            ("RateLimiting:Lookup:PermitLimit", "1"));
        using var client = factory.CreateClient();

        async Task<HttpStatusCode> PostAsync() => (await client.PostAsync("/webhooks/payments/mock",
            new StringContent("{\"reference\":\"mock_pi_unknown\",\"outcome\":\"succeeded\"}", Encoding.UTF8, "application/json"))).StatusCode;

        Assert.Equal(HttpStatusCode.OK, await PostAsync());
        Assert.Equal(HttpStatusCode.OK, await PostAsync());
        Assert.Equal(HttpStatusCode.TooManyRequests, await PostAsync());

        // Settling a pay-later order must not eat into the few checkouts a shopper is allowed.
        var checkout = await client.PostAsJsonAsync("/checkout", new { });
        Assert.NotEqual(HttpStatusCode.TooManyRequests, checkout.StatusCode);

        // Nor into guest order tracking, which used to share its budget with webhooks.
        var tracking = await client.GetAsync("/orders/lookup?number=WW-1&email=guest@widgetworks.test");
        Assert.NotEqual(HttpStatusCode.TooManyRequests, tracking.StatusCode);
    }

    /// <summary>A body that reports how much of itself the server asked for.</summary>
    private sealed class CountingStream(byte[] content) : MemoryStream(content)
    {
        public long BytesRead => Position;
    }

    [Fact]
    public async Task An_async_payment_settles_through_the_webhook()
    {
        using var client = api.Client();
        var page = await client.GetFromJsonAsync<JsonElement>("/catalog/widgets?pageSize=1");
        var widgetId = page.GetProperty("items")[0].GetProperty("id").GetGuid();
        var add = await client.PostAsJsonAsync("/cart/items", new { cartId = (Guid?)null, widgetId, quantity = 1 });
        var cartId = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        // A BNPL-style token parks the order awaiting the provider's webhook.
        var checkout = await client.PostAsJsonAsync("/checkout", new
        {
            cartId,
            email = "bnpl@widgetworks.test",
            name = "Jane Doe",
            line1 = "1 Main St",
            line2 = (string?)null,
            city = "Springfield",
            state = "CA",
            postalCode = "90001",
            country = "US",
            shippingMethod = "Standard",
            paymentToken = "klarna_demo",
        });
        checkout.EnsureSuccessStatusCode();
        var parked = await checkout.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("AwaitingPayment", parked.GetProperty("status").GetString());
        var reference = parked.GetProperty("paymentReference").GetString();

        // The provider calls back; the order settles.
        var webhook = await client.PostAsync("/webhooks/payments/mock",
            new StringContent($"{{\"reference\":\"{reference}\",\"outcome\":\"succeeded\"}}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, webhook.StatusCode);
        Assert.Equal("Paid", (await webhook.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        // A replay of the same webhook is acknowledged without changing anything.
        var replay = await client.PostAsync("/webhooks/payments/mock",
            new StringContent($"{{\"reference\":\"{reference}\",\"outcome\":\"succeeded\"}}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

        // An event for a reference no order carries is acknowledged as ignored.
        var stray = await client.PostAsync("/webhooks/payments/mock",
            new StringContent("{\"reference\":\"mock_pi_unknown\",\"outcome\":\"succeeded\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, stray.StatusCode);
        Assert.Equal("ignored", (await stray.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
    }
}
