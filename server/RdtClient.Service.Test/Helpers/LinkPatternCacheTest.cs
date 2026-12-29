using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

public class LinkPatternCacheTest
{
    private readonly ILogger _logger = Mock.Of<ILogger>();
    private readonly FakeTime _time = new();
    private readonly LinkPatternCache _cache;
    private Int32 _loads;

    public LinkPatternCacheTest()
    {
        _cache = new(_time);
    }

    private Task<Boolean?> IsMatch(String link, params String[] patterns)
    {
        return _cache.IsMatch(link,
                              () =>
                              {
                                  _loads++;

                                  return Task.FromResult<IEnumerable<String>>(patterns);
                              },
                              _logger);
    }

    private Task<Boolean?> IsMatchWhenLoadFails(String link)
    {
        return _cache.IsMatch(link,
                              () =>
                              {
                                  _loads++;

                                  throw new HttpRequestException("offline");
                              },
                              _logger);
    }

    [Fact]
    public async Task IsMatch_IgnoresCase()
    {
        Assert.True(await IsMatch("https://Example.COM/p/abc", "example\\.com/p/"));
        Assert.False(await IsMatch("https://other.test/p/abc", "example\\.com/p/"));
    }

    [Fact]
    public async Task IsMatch_AcceptsTheEscapedUnderscore()
    {
        Assert.True(await IsMatch("https://example.com/a_b", @"example\.com/a\_b"));
    }

    [Fact]
    public async Task IsMatch_SkipsAnInvalidPattern()
    {
        Assert.True(await IsMatch("https://example.com/p", "(unclosed", "example\\.com"));
    }

    [Fact]
    public async Task IsMatch_LoadsOnce()
    {
        await IsMatch("https://example.com", "example\\.com");
        await IsMatch("https://example.com", "example\\.com");

        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task IsMatch_FailedLoad_MatchesNothingAndWaitsBeforeRetrying()
    {
        Assert.Null(await IsMatchWhenLoadFails("https://example.com"));
        Assert.Null(await IsMatchWhenLoadFails("https://example.com"));
        Assert.Equal(1, _loads);

        _time.Now += TimeSpan.FromMinutes(2);

        Assert.True(await IsMatch("https://example.com", "example\\.com"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsMatch_FailedOrEmptyReload_KeepsThePreviousPatterns(Boolean fails)
    {
        await IsMatch("https://example.com", "example\\.com");

        _time.Now += TimeSpan.FromHours(7);

        var match = fails ? await IsMatchWhenLoadFails("https://example.com") : await IsMatch("https://example.com");

        Assert.True(match);
        Assert.Equal(2, _loads);
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            return Now;
        }
    }
}
