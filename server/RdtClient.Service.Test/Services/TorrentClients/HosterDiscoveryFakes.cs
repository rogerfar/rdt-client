using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Moq;
using RdtClient.Data.Enums;
using RdtClient.Service.Helpers;
using RdtClient.Service.Services;
using RdtClient.Service.Services.DebridClients;

namespace RdtClient.Service.Test.Services.TorrentClients;

internal sealed record RecordedRequest(HttpMethod Method, String Url, String? Authorization);

/// <summary>
///     Answers provider requests from a delegate and records them. Every client it creates is new, as with the real factory.
/// </summary>
internal sealed class FakeProvider : HttpMessageHandler, IHttpClientFactory
{
    private readonly List<RecordedRequest> _requests = [];

    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        (_, _) => Task.FromResult(Json("{}", HttpStatusCode.InternalServerError));

    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public HttpClient CreateClient(String name)
    {
        return new(this, false);
    }

    /// <summary>
    ///     Answers by the end of the request path; other paths answer 404.
    /// </summary>
    public void RespondByPath(params (String Path, String Body)[] responses)
    {
        Respond = (request, _) =>
        {
            var match = responses.FirstOrDefault(m => request.RequestUri!.AbsolutePath.EndsWith(m.Path, StringComparison.Ordinal));

            return Task.FromResult(match.Path == null ? Json("{}", HttpStatusCode.NotFound) : Json(match.Body));
        };
    }

    public static HttpResponseMessage Json(String body, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_requests)
        {
            _requests.Add(new(request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
        }

        return Respond(request, cancellationToken);
    }
}

internal sealed class ListLogger<T>(List<String> messages) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull
    {
        return null;
    }

    public Boolean IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel)
    {
        return true;
    }

    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel,
                            EventId eventId,
                            TState state,
                            Exception? exception,
                            Func<TState, Exception?, String> formatter)
    {
        lock (messages)
        {
            messages.Add($"{logLevel}: {formatter(state, exception)} {exception}");
        }
    }
}

internal static class ProviderClients
{
    public static Torrents CreateTorrents(ISettings settings,
                                          FakeProvider provider,
                                          IRateLimitCoordinator? coordinator = null,
                                          List<String>? logs = null)
    {
        logs ??= [];
        coordinator ??= new RateLimitCoordinator();

        var filter = Mock.Of<IDownloadableFileFilter>();

        return new(new ListLogger<Torrents>(logs),
                   null!,
                   null!,
                   null!,
                   null!,
                   null!,
                   new(new ListLogger<AllDebridDebridClient>(logs), Mock.Of<IAllDebridNetClientFactory>(), filter, provider),
                   new(new ListLogger<PremiumizeDebridClient>(logs), provider, filter, settings, Mock.Of<IPremiumizeProgressTracker>()),
                   new(new ListLogger<RealDebridDebridClient>(logs), provider, filter, settings, coordinator),
                   new(new ListLogger<DebridLinkClient>(logs), provider, filter, settings),
                   new(new ListLogger<TorBoxDebridClient>(logs), provider, filter, coordinator, settings),
                   new(new ListLogger<HighwayDebridClient>(logs), provider, filter, settings),
                   settings,
                   new TorrentRunnerState());
    }

    public static IDebridClient Create(Provider provider,
                                       FakeProvider fake,
                                       TestSettings settings,
                                       IRateLimitCoordinator? coordinator = null)
    {
        settings.Current.Provider.Provider = provider;

        return CreateTorrents(settings, fake, coordinator).DebridClient;
    }

    public static TestSettings Settings(Provider provider, String apiKey = "test-api-key")
    {
        var settings = new TestSettings();
        settings.Current.Provider.Provider = provider;
        settings.Current.Provider.ApiKey = apiKey;

        return settings;
    }
}
