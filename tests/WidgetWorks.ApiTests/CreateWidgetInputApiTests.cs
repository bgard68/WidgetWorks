using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>A new widget's price and stock are said, never assumed.</summary>
[Collection(ApiCollection.Name)]
public class CreateWidgetInputApiTests(ApiFixture api)
{
    [Theory]
    [InlineData("price")]
    [InlineData("quantityOnHand")]
    public async Task Leaving_out_a_number_is_refused_rather_than_read_as_zero(string missing)
    {
        using var staff = await api.SignedInAsync(ApiFixture.ManagerEmail);
        var name = $"Zz {Guid.NewGuid():N}";
        var body = new Dictionary<string, object?>
        {
            ["sku"] = $"RQ-{Guid.NewGuid().ToString("N")[..8]}",
            ["name"] = name,
            ["description"] = "",
            ["price"] = 0m,
            ["quantityOnHand"] = 0,
        };
        var value = body[missing];
        body.Remove(missing);

        var refused = await staff.PostAsJsonAsync("/admin/catalog/widgets", body);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var listed = await staff.GetFromJsonAsync<JsonElement>($"/admin/catalog/widgets?search={name}");
        Assert.DoesNotContain(name, listed.GetRawText());

        // Zero is still a fine thing to say.
        body[missing] = value;
        Assert.Equal(HttpStatusCode.Created, (await staff.PostAsJsonAsync("/admin/catalog/widgets", body)).StatusCode);
    }
}
