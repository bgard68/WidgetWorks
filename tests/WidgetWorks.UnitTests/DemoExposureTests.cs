using System.Reflection;
using System.Runtime.CompilerServices;
using WidgetWorks.Application.Orders;
using WidgetWorks.Domain.Demo;
using WidgetWorks.Infrastructure.Seeding;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>The two small rules that limit what the published sign-ins can see and remove.</summary>
public class DemoExposureTests
{
    [Theory]
    [InlineData("jane.doe@example.com", "j***@example.com")]
    [InlineData("a@example.com", "***@example.com")]
    [InlineData("real@person.example@evil.example", "r***@evil.example")]
    [InlineData("@example.com", "***@example.com")]
    [InlineData("\"quoted name\"@example.com", "***@example.com")]
    [InlineData("not-an-address", "***")]
    [InlineData("", "***")]
    [InlineData(null, "***")]
    public void An_address_is_cut_to_its_first_letter_and_domain(string? email, string expected)
        => Assert.Equal(expected, EmailMask.Mask(email));

    [Fact]
    public void Exactly_the_widgets_the_seeder_stocks_are_protected()
    {
        // Read from the seeder itself, so adding a widget there without protecting it fails here.
        var stocked = (Array)typeof(DbSeeder)
            .GetField("DemoWidgets", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        var seeded = stocked.Cast<ITuple>().Select(w => (string)w[0]!).ToList();

        Assert.NotEmpty(seeded);
        Assert.All(seeded, sku => Assert.True(DemoProtection.IsSeededWidget(sku), sku));

        var protectedCount = Enumerable.Range(0, 1000).Count(n => DemoProtection.IsSeededWidget($"WW-{n:000}"));
        Assert.Equal(seeded.Count, protectedCount);
    }

    [Theory]
    [InlineData("WW-000")]
    [InlineData("WW-076")]
    [InlineData("WW-1")]
    [InlineData("WW-0001")]
    [InlineData("WW-+01")]
    [InlineData("WW- 01")]
    [InlineData("XX-001")]
    [InlineData("SMOKE-1A2B3C")]
    [InlineData("")]
    public void A_widget_someone_added_is_not_protected(string sku)
        => Assert.False(DemoProtection.IsSeededWidget(sku));
}
