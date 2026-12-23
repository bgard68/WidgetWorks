using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// The limit on a request body, on a real Kestrel port.
///
/// The in-memory server the rest of the suite uses ignores Kestrel's limits, so there this would pass
/// or fail for the wrong reason.
/// </summary>
[Collection(ApiCollection.Name)]
public class RequestBodyLimitTests(ApiFixture api)
{
    private WebApplicationFactory<Program> StartKestrel()
    {
        // Port 0 asks for any free one. Said through the setting as well, because a factory made with
        // WithWebHostBuilder does not act on the argument and would take port 5000.
        var factory = api.FactoryWith(("urls", "http://127.0.0.1:0"));
        factory.UseKestrel(0);
        factory.StartServer();
        return factory;
    }

    [Theory]
    [InlineData("/checkout")]
    [InlineData("/webhooks/payments/mock")]
    public async Task An_oversized_body_is_refused_before_any_of_it_is_sent(string path)
    {
        using var factory = StartKestrel();
        using var client = factory.CreateClient();
        var address = client.BaseAddress!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Only the headers are sent, so a 413 can only mean the body was refused unread. A server that
        // meant to read it waits for it instead, and in the end gives a different answer.
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(address.Host, address.Port, timeout.Token);
        await using var stream = tcp.GetStream();
        var headers = string.Join(
            "\r\n",
            $"POST {path} HTTP/1.1",
            $"Host: {address.Authority}",
            "Content-Type: application/json",
            "Content-Length: 20000000",
            string.Empty,
            string.Empty);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), timeout.Token);

        using var reader = new StreamReader(stream, Encoding.ASCII);
        Assert.StartsWith("HTTP/1.1 413 ", await reader.ReadLineAsync(timeout.Token));
    }

    [Fact]
    public async Task An_oversized_body_is_refused_with_a_reason_and_a_reference()
    {
        using var factory = StartKestrel();
        using var client = factory.CreateClient();

        // Only just past the limit, so the server takes the rest in and the answer can be read.
        using var body = new StringContent(new string(' ', (256 * 1024) + 1), Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/checkout", body);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"error\"", text);
        Assert.Contains("\"correlationId\"", text);
    }

    [Fact]
    public async Task The_webhook_still_answers_for_itself_and_an_order_still_goes_through()
    {
        using var factory = StartKestrel();
        using var client = factory.CreateClient();

        // Just past the webhook's own limit in characters, at three bytes each: the largest body for
        // which that limit, and not the server's, should be the one that speaks.
        using var payload = new StringContent(new string((char)0x20AC, (64 * 1024) + 1), Encoding.UTF8, "application/json");
        var webhook = await client.PostAsync("/webhooks/payments/mock", payload);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, webhook.StatusCode);
        Assert.Contains("Webhook payload is too large.", await webhook.Content.ReadAsStringAsync());

        var page = await client.GetFromJsonAsync<JsonElement>("/catalog/widgets?pageSize=1&search=Mini");
        var widgetId = page.GetProperty("items")[0].GetProperty("id").GetGuid();
        var add = await client.PostAsJsonAsync("/cart/items", new { cartId = (Guid?)null, widgetId, quantity = 1 });
        var cartId = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var order = await client.PostAsJsonAsync("/checkout", new
        {
            cartId,
            email = $"kestrel-{Guid.NewGuid():N}@widgetworks.test",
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
        Assert.Equal(HttpStatusCode.OK, order.StatusCode);
    }
}
