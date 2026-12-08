using WoodenHousesAPI.Services;

namespace WoodenHousesAPI.Tests.Unit;

public class EmailAddressesTests
{
    [Fact]
    public void Split_HandlesCommasSemicolonsAndBlanks() =>
        EmailAddresses.Split(" a@x.com, b@y.co.ke ;; Eric <c@z.com>, ")
            .Should().Equal("a@x.com", "b@y.co.ke", "Eric <c@z.com>");

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Split_Empty_IsEmpty(string? value) => EmailAddresses.Split(value).Should().BeEmpty();

    [Theory]
    [InlineData("ericabuto@gmail.com")]
    [InlineData("info@woodenhouseskenya.com")]
    [InlineData("Eric Abuto <ericabuto@gmail.com>")]
    public void IsValid_Accepts(string v) => EmailAddresses.IsValid(v).Should().BeTrue();

    [Theory]
    [InlineData("test")]      // what broke the send in production
    [InlineData("test@")]
    [InlineData("@gmail.com")]
    [InlineData("user@localhost")]
    [InlineData("Name <test>")]
    public void IsValid_Rejects(string v) => EmailAddresses.IsValid(v).Should().BeFalse();

    [Fact]
    public void Invalid_ListsOnlyTheBadEntries() =>
        EmailAddresses.Invalid("good@x.com, test").Should().Equal("test");
}
