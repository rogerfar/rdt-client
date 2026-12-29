using System.Globalization;
using System.Text.Json;

namespace RdtClient.Service.Helpers;

/// <summary>
///     Shared plumbing to read the hoster lists of the debrid providers. The provider SDKs are not used for this:
///     they drop the quota fields, turn missing values into 0 or false and put response bodies in their exceptions.
/// </summary>
public static class HosterDiscovery
{
    private const Int64 MaxResponseSize = 8 * 1024 * 1024;

    /// <summary>
    ///     Sends an authenticated GET request and returns the JSON response.
    /// </summary>
    /// <param name="httpClientFactory">Factory for the default client, which does not retry and has no cooldown.</param>
    /// <param name="apiKey">API key of the provider the URL belongs to.</param>
    /// <param name="url">Address to request.</param>
    /// <param name="getBodyError">
    ///     Returns the error the response body reports, <c>null</c> when it reports none and
    ///     <see cref="HosterDiscoveryError.Unavailable" /> for an error code it does not know.
    /// </param>
    /// <param name="cancellationToken">Bounds the duration of the request.</param>
    /// <param name="bodyRateLimitDelay">
    ///     Delay when the body reports a rate limit and the response has no Retry-After header.
    /// </param>
    public static async Task<JsonElement> GetJson(IHttpClientFactory httpClientFactory,
                                                  String apiKey,
                                                  String url,
                                                  Func<JsonElement, HosterDiscoveryError?> getBodyError,
                                                  CancellationToken cancellationToken,
                                                  TimeSpan? bodyRateLimitDelay = null)
    {
        if (String.IsNullOrWhiteSpace(apiKey))
        {
            throw new HosterDiscoveryException(HosterDiscoveryError.AuthenticationFailed);
        }

        Int32 statusCode;
        Boolean hasRetryAfter;
        TimeSpan retryAfter;
        String body;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new("Bearer", apiKey);

            var httpClient = httpClientFactory.CreateClient();
            httpClient.MaxResponseContentBufferSize = MaxResponseSize;

            using var response = await httpClient.SendAsync(request, cancellationToken);

            statusCode = (Int32)response.StatusCode;
            hasRetryAfter = response.Headers.RetryAfter != null;
            retryAfter = RateLimitHandler.GetRetryAfterDelay(response);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new HosterDiscoveryException(HosterDiscoveryError.Unavailable);
        }

        JsonElement? root = null;

        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Reported below, unless the status code already tells what is wrong.
        }

        HosterDiscoveryError? statusError = statusCode switch
        {
            >= 200 and < 300 => null,
            401 => HosterDiscoveryError.AuthenticationFailed,
            403 => HosterDiscoveryError.AccessDenied,
            429 => HosterDiscoveryError.RateLimited,
            _ => HosterDiscoveryError.Unavailable
        };

        // A known error code in the body wins over the status code: some providers report errors with HTTP 200.
        var bodyError = root is { } element ? getBodyError(element) : null;
        var error = bodyError;

        if (error == null || (error == HosterDiscoveryError.Unavailable && statusError != null))
        {
            error = statusError;
        }

        if (error == null && root == null)
        {
            error = HosterDiscoveryError.InvalidResponse;
        }

        if (error is { } failure)
        {
            TimeSpan? delay = failure switch
            {
                HosterDiscoveryError.RateLimited when !hasRetryAfter && bodyError == HosterDiscoveryError.RateLimited => bodyRateLimitDelay ?? retryAfter,
                HosterDiscoveryError.RateLimited => retryAfter,
                HosterDiscoveryError.Unavailable when hasRetryAfter => retryAfter,
                _ => null
            };

            throw new HosterDiscoveryException(failure, delay);
        }

        return root!.Value;
    }

    /// <summary>
    ///     Waits for the calls of one provider. When some failed, throws the failure that matters most: a rejected key,
    ///     then the longest rate limit, then the failure of the required call.
    /// </summary>
    public static async Task WhenAll(Task required, params Task[] optional)
    {
        Task[] calls = [required, .. optional];

        try
        {
            await Task.WhenAll(calls);
        }
        catch (Exception)
        {
            var failures = calls.Select(m => m.Exception?.InnerException).OfType<HosterDiscoveryException>().ToList();

            var failure = failures.FirstOrDefault(m => m.Error == HosterDiscoveryError.AuthenticationFailed)
                          ?? failures.Where(m => m.Error == HosterDiscoveryError.RateLimited).MaxBy(m => m.RetryAfter)
                          ?? required.Exception?.InnerException as HosterDiscoveryException;

            if (failure != null)
            {
                throw failure;
            }

            throw;
        }
    }

    /// <summary>
    ///     Awaits a call whose data is a bonus: a failure leaves the data unknown, except for a rejected key or a rate
    ///     limit, which concern the whole discovery.
    /// </summary>
    public static async Task<JsonElement?> Optional(Task<JsonElement> call)
    {
        try
        {
            return await call;
        }
        catch (HosterDiscoveryException ex) when (ex.Error is not (HosterDiscoveryError.AuthenticationFailed or HosterDiscoveryError.RateLimited))
        {
            return null;
        }
    }

    public static HosterDiscoveryException InvalidResponse()
    {
        return new(HosterDiscoveryError.InvalidResponse);
    }

    public static JsonElement? GetProperty(JsonElement element, String name)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            return value;
        }

        return null;
    }

    public static String? GetString(JsonElement element, String name)
    {
        return GetProperty(element, name) is { ValueKind: JsonValueKind.String } value && !String.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
    }

    public static Int64? GetInt64(JsonElement element, String name)
    {
        var property = GetProperty(element, name);

        var text = property?.ValueKind switch
        {
            JsonValueKind.Number => property.Value.GetRawText(),
            JsonValueKind.String => property.Value.GetString(),
            _ => null
        };

        if (Int64.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            return integer;
        }

        if (Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number is >= Int64.MinValue and < Int64.MaxValue)
        {
            return (Int64)number;
        }

        return null;
    }

    public static Boolean? GetBoolean(JsonElement element, String name)
    {
        var property = GetProperty(element, name);

        return property?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when Boolean.TryParse(property.Value.GetString(), out var value) => value,
            _ => GetInt64(element, name) switch
            {
                0 => false,
                1 => true,
                _ => null
            }
        };
    }

    public static IList<String> GetDomains(JsonElement element, String name)
    {
        return GetProperty(element, name) is { } value ? NormalizeDomains(value) : [];
    }

    public static IList<String> NormalizeDomains(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray()
                    .Where(m => m.ValueKind == JsonValueKind.String)
                    .Select(m => m.GetString()!.Trim().ToLowerInvariant())
                    .Where(m => m.Length > 0)
                    .Distinct()
                    .ToList();
    }
}
