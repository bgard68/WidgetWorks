using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using WidgetWorks.Application.Abstractions;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>
/// A shopper whose connection drops while the card is being charged.
///
/// Closing a tab cancels the request, and that cancellation used to reach every step after the order
/// had been saved. The order then stayed Pending with its stock held: no sweep looked at Pending, no
/// screen listed it as a problem and staff could not cancel it. Driven over HTTP against a real
/// database because the cancellation only exists there.
/// </summary>
[Collection(ApiCollection.Name)]
public class CheckoutDisconnectApiTests(ApiFixture api)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_dropped_during_the_charge_still_settles_the_order(bool withKey)
    {
        // Arrange - a gateway that holds the charge open until the client has gone.
        var gateway = new HeldGateway();
        using var factory = api.Factory.WithWebHostBuilder(host => host.ConfigureTestServices(
            services => services.AddSingleton<IPaymentGateway>(gateway)));
        using var client = factory.CreateClient();

        var page = await client.GetFromJsonAsync<JsonElement>("/catalog/widgets?pageSize=1&search=Mini");
        var widgetId = page.GetProperty("items")[0].GetProperty("id").GetGuid();
        var add = await client.PostAsJsonAsync("/cart/items", new { cartId = (Guid?)null, widgetId, quantity = 1 });
        var cartId = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var email = $"dropped-{Guid.NewGuid():N}@widgetworks.test";
        var key = withKey ? Guid.NewGuid().ToString() : null;

        // Act - the shopper leaves mid-charge, and the provider answers afterwards.
        using var tab = new CancellationTokenSource();
        var checkout = client.SendAsync(Request(cartId, email, key), tab.Token);
        await gateway.Charging.WaitAsync(TimeSpan.FromSeconds(15));
        await tab.CancelAsync();

        // The in-memory server ends an aborted call only when the application does. Half a second is
        // for a checkout that still listens to the dropped connection to give up, which is the fault
        // this test is about; one that does not is still waiting for the provider.
        await Task.WhenAny(checkout, Task.Delay(500));
        gateway.Release();
        await Task.WhenAny(checkout, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.True(checkout.IsCompleted);

        // Assert - the server carried on to a settled order.
        Assert.Equal("Paid", await SettledStatusAsync(email));

        if (withKey)
        {
            // And the shopper who comes back under the same key learns which order that was, instead
            // of being told for a day that the first attempt is still running.
            Assert.Equal(HttpStatusCode.OK, await ReplayStatusAsync(client, cartId, email, key));
        }
    }

    private static HttpRequestMessage Request(Guid cartId, string email, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/checkout")
        {
            Content = JsonContent.Create(new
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
            }),
        };

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return request;
    }

    /// <summary>The order's status once it leaves Pending, or Pending if it never does.</summary>
    private async Task<string?> SettledStatusAsync(string email)
    {
        await using var connection = new NpgsqlConnection(api.ConnectionString);
        await connection.OpenAsync();

        string? status = null;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            status = await connection.ExecuteScalarAsync<string?>(
                "select status from orders where email = @email", new { email });
            if (status is not (null or "Pending"))
            {
                return status;
            }

            await Task.Delay(100);
        }

        return status;
    }

    /// <summary>The same request again, waiting out the moment between settling and recording the reply.</summary>
    private static async Task<HttpStatusCode> ReplayStatusAsync(HttpClient client, Guid cartId, string email, string? key)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var response = await client.SendAsync(Request(cartId, email, key));
            if (response.StatusCode != HttpStatusCode.Conflict || attempt == 30)
            {
                return response.StatusCode;
            }

            await Task.Delay(100);
        }
    }

    /// <summary>Holds a charge open until released, honouring cancellation the way a real HTTP call does.</summary>
    private sealed class HeldGateway : IPaymentGateway
    {
        private readonly TaskCompletionSource _charging = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Charging => _charging.Task;

        public string Name => "Held";

        public void Release() => _released.TrySetResult();

        public async Task<PaymentResult> ChargeAsync(PaymentRequest request, CancellationToken ct)
        {
            _charging.TrySetResult();
            await _released.Task.WaitAsync(ct);
            return PaymentResult.Ok(Name, "held_" + Guid.NewGuid().ToString("N"));
        }

        public Task<PaymentResult> ProbeAsync(string orderNumber, CancellationToken ct)
            => Task.FromResult(PaymentResult.Indeterminate(Name, "not probed"));

        public Task<PaymentResult> RefundAsync(string reference, decimal amount, string idempotencyKey, CancellationToken ct)
            => Task.FromResult(PaymentResult.Declined(Name, "not refundable"));
    }
}
