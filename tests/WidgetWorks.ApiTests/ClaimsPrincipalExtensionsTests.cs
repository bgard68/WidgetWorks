using System.Security.Claims;
using WidgetWorks.WebApi.Auth;
using Xunit;

namespace WidgetWorks.ApiTests;

/// <summary>Who a token says is signed in. Anything but a real id has to read as nobody.</summary>
public class ClaimsPrincipalExtensionsTests
{
    private static ClaimsPrincipal With(params Claim[] claims) => new(new ClaimsIdentity(claims));

    [Fact]
    public void The_subject_claim_is_the_user_id()
    {
        var id = Guid.NewGuid();

        Assert.Equal(id, With(new Claim("sub", id.ToString())).UserId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-an-id")]
    public void A_subject_that_is_not_an_id_is_nobody(string subject)
        => Assert.Null(With(new Claim("sub", subject)).UserId);

    [Fact]
    public void A_guest_is_nobody()
        => Assert.Null(With().UserId);
}
