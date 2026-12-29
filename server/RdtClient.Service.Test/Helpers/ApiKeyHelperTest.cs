using Microsoft.AspNetCore.Http;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

public class ApiKeyHelperTest
{
    private const String Key = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData(null, "")]
    [InlineData(null, Key)]
    [InlineData("", "")]
    [InlineData("", Key)]
    [InlineData("   ", "   ")]
    public void IsValid_NoConfiguredKey_ReturnsFalse(String? configured, String presented)
    {
        Assert.False(ApiKeyHelper.IsValid(configured, presented));
    }

    [Theory]
    [InlineData("X-Api-Key", Key)]
    [InlineData("Authorization", "Bearer " + Key)]
    [InlineData("Authorization", "bearer " + Key)]
    [InlineData("Authorization", "BEARER " + Key)]
    public void HasValidHeader_ValidKey_ReturnsTrue(String header, String value)
    {
        var request = new DefaultHttpContext().Request;
        request.Headers[header] = value;

        Assert.True(ApiKeyHelper.HasValidHeader(request, Key));
    }

    [Theory]
    [InlineData("X-Api-Key", "wrong")]
    [InlineData("Authorization", "Bearer wrong")]
    [InlineData("Authorization", "Basic " + Key)]
    [InlineData("Authorization", Key)]
    public void HasValidHeader_WrongKeyOrScheme_ReturnsFalse(String header, String value)
    {
        var request = new DefaultHttpContext().Request;
        request.Headers[header] = value;

        Assert.False(ApiKeyHelper.HasValidHeader(request, Key));
    }

    [Fact]
    public void HasValidHeader_KeyInQueryString_ReturnsFalse()
    {
        var request = new DefaultHttpContext().Request;
        request.QueryString = new($"?apikey={Key}");

        Assert.False(ApiKeyHelper.HasValidHeader(request, Key));
    }

    [Fact]
    public void Generate_Returns32LowercaseHexCharactersThatDiffer()
    {
        var first = ApiKeyHelper.Generate();
        var second = ApiKeyHelper.Generate();

        Assert.Matches("^[0-9a-f]{32}$", first);
        Assert.NotEqual(first, second);
    }
}
