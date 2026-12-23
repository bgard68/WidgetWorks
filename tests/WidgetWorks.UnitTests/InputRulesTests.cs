using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;
using WidgetWorks.Infrastructure.Pricing;
using Xunit;

namespace WidgetWorks.UnitTests;

/// <summary>The shared rules for text that arrives from outside: email, free text, states and paging.</summary>
public class InputRulesTests
{
    [Theory]
    [InlineData("jane@example.com")]
    [InlineData("jane.o'neil+orders@mail.example.co.uk")]
    [InlineData("a@b")]
    public void An_ordinary_address_is_accepted(string address) => Assert.True(EmailAddressPolicy.IsValid(address));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("jane")]
    [InlineData("@example.com")]
    [InlineData("jane@")]
    [InlineData("jane@one@example.com")]
    [InlineData("jane@example.com,joe@example.com")]
    [InlineData("jane@example.com;joe@example.com")]
    [InlineData("jane,joe@example.com")]
    [InlineData("Jane <jane@example.com>")]
    [InlineData("jane doe@example.com")]
    [InlineData("\"jane\"@example.com")]
    [InlineData("jane@example.com\r\nBcc: joe")]
    [InlineData("jane\u0000@example.com")]
    [InlineData("jane\u2028@example.com")]
    public void Anything_that_is_not_one_plain_address_is_refused(string? address)
        => Assert.False(EmailAddressPolicy.IsValid(address));

    [Fact]
    public void The_address_limit_is_the_longest_smtp_can_carry()
    {
        const string domain = "@example.com";

        Assert.True(EmailAddressPolicy.IsValid(new string('x', EmailAddressPolicy.MaxLength - domain.Length) + domain));
        Assert.False(EmailAddressPolicy.IsValid(new string('x', EmailAddressPolicy.MaxLength - domain.Length + 1) + domain));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("Zoë 東京", true)]
    [InlineData("0123456789", true)]
    [InlineData("0123456789x", false)]
    [InlineData("a\u0000b", false)]
    [InlineData("a\nb", false)]
    [InlineData("a\u007fb", false)]
    [InlineData("a\u2028b", false)]
    [InlineData("a\u2029b", false)]
    public void Free_text_is_bounded_and_has_nothing_invisible_in_it(string? value, bool acceptable)
        => Assert.Equal(acceptable, InputText.IsAcceptable(value, maxLength: 10));

    [Theory]
    [InlineData("CA", true)]
    [InlineData(" or ", true)]
    [InlineData("California", false)]
    [InlineData("ZZ", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_state_is_covered_when_it_has_a_rate_even_a_zero_one(string? state, bool covered)
        => Assert.Equal(covered, new StateSalesTaxCalculator(new StaticStateTaxRateProvider()).Covers(state));

    [Theory]
    [InlineData(-5, 20, 0)]
    [InlineData(1, 20, 0)]
    [InlineData(3, 20, 40)]
    [InlineData(int.MaxValue, 100, int.MaxValue)]
    public void The_offset_of_a_page_never_wraps(int page, int size, int offset)
        => Assert.Equal(offset, new WidgetQuery(null, ActiveOnly: true, page, size).Offset);
}
