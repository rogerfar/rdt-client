using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace RdtClient.Service.Helpers;

/// <summary>
///     The link patterns a debrid provider publishes, loaded on first use and kept for a few hours. A list that cannot be
///     loaded never fails a download: the previous patterns stay in use, or no link matches.
/// </summary>
public class LinkPatternCache(TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private List<Regex> _patterns = [];
    private DateTimeOffset _reloadAt = DateTimeOffset.MinValue;

    /// <summary>
    ///     Whether the link matches the list. Null when there is no list, because it could not be loaded or was empty.
    /// </summary>
    public async Task<Boolean?> IsMatch(String link, Func<Task<IEnumerable<String>>> load, ILogger logger)
    {
        var patterns = await GetPatterns(load, logger);

        return patterns.Count == 0 ? null : patterns.Any(pattern => Matches(pattern, link));
    }

    internal void Reset()
    {
        _patterns = [];
        _reloadAt = DateTimeOffset.MinValue;
    }

    private async Task<List<Regex>> GetPatterns(Func<Task<IEnumerable<String>>> load, ILogger logger)
    {
        await _lock.WaitAsync();

        try
        {
            if (_time.GetUtcNow() < _reloadAt)
            {
                return _patterns;
            }

            var lifetime = RetryDelay;

            try
            {
                var patterns = Compile(await load(), logger);

                if (patterns.Count > 0)
                {
                    _patterns = patterns;
                    lifetime = Lifetime;
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not load the supported link patterns: {Error}", ex.Message);
            }

            _reloadAt = _time.GetUtcNow().Add(lifetime);

            return _patterns;
        }
        finally
        {
            _lock.Release();
        }
    }

    private static List<Regex> Compile(IEnumerable<String> sources, ILogger logger)
    {
        var patterns = new List<Regex>();

        foreach (var source in sources.Where(m => !String.IsNullOrWhiteSpace(m)))
        {
            try
            {
                // AllDebrid publishes "\_", an escape .NET rejects.
                patterns.Add(new(source.Replace(@"\_", "_"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout));
            }
            catch (ArgumentException ex)
            {
                logger.LogDebug(ex, "Skipped an unsupported link pattern: {Pattern}", source);
            }
        }

        return patterns;
    }

    private static Boolean Matches(Regex pattern, String link)
    {
        try
        {
            return pattern.IsMatch(link);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
