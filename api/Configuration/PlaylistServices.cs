using System.Net.Http.Headers;
using System.Text;
using Api.Services;

namespace Api.Configuration;

/// <summary>Playlist download, cache and processing services.</summary>
public static class PlaylistServices
{
  public const string FetcherClient = "fetcher";

  public static IServiceCollection AddStrimPlaylistServices(this IServiceCollection services, IConfiguration configuration)
  {
    // Large playlists are spooled to private disk files; only metadata stays in memory.
    services.Configure<PlaylistCacheOptions>(configuration.GetSection(PlaylistCacheOptions.SectionName));
    // The cache's failure logs can name private filesystem paths and carry filesystem exceptions. The category filter
    // keeps them out of the default log; the redacting logger keeps the paths and the exception object out of every
    // provider's log as well, because a provider-specific rule outranks the filter.
    services.AddLogging(logging => logging.AddFilter("Api.Services.PlaylistFileCache", LogLevel.Error));
    services.AddSingleton<ILogger<PlaylistFileCache>>(provider =>
      new PathRedactingCacheLogger(provider.GetRequiredService<ILoggerFactory>().CreateLogger<PlaylistFileCache>()));
    services.AddSingleton<PlaylistFileCache>();
    services.AddSingleton<PlaylistSourceFetcher>();
    services.AddSingleton<PlaylistJobGate>();
    services.AddSingleton<PlaylistPipeline>();
    services.AddHostedService<PlaylistCacheCleanupService>();
    services.AddHostedService<PlaylistRefreshService>();

    var headerTimeout = TimeSpan.FromSeconds(Math.Max(
      1,
      configuration.GetValue<int?>($"{PlaylistCacheOptions.SectionName}:HeaderTimeoutSeconds") ?? 15));

    services.AddHttpClient(FetcherClient, client =>
      {
        // With ResponseHeadersRead this bounds DNS/connect/header stalls; PlaylistSourceFetcher owns
        // the longer, cancellable body-read timeout for legitimately large downloads.
        client.Timeout = headerTimeout;
        // Some IPTV providers answer 403 to the default .NET user agent.
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
          "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/x-mpegurl"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.8));
      })
      // The default HttpClient logging writes the full request URL, which carries the provider's
      // username and password; PlaylistSourceFetcher logs the host only.
      .RemoveAllLoggers()
      .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
      {
        // Redirects are followed by PlaylistSourceFetcher so each target is validated.
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = (context, cancellationToken) =>
          SecurityHelpers.ConnectToPublicAddressAsync(context.DnsEndPoint, cancellationToken),
      });

    return services;
  }
}

/// <summary>
/// Wraps the playlist cache's logger so no provider is handed a private filesystem path or a raw filesystem exception,
/// even a provider whose own rule outranks the category filter. The message and the exception's type stay, so a full
/// disk or a permission problem remains diagnosable.
/// </summary>
internal sealed class PathRedactingCacheLogger(ILogger inner) : ILogger<PlaylistFileCache>
{
  public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
    inner.BeginScope(new RedactedScope(Redact(
      state is Exception exception ? exception.GetType().Name : state.ToString() ?? string.Empty)));

  public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

  public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
  {
    var message = Redact(formatter(state, exception));
    if (exception is not null) message += $" ({exception.GetType().Name})";
    inner.Log(logLevel, eventId, new Redacted(message), null, static (text, _) => text.Message);
  }

  /// <summary>Replaces every word that holds a path separator, and so every address, with a neutral word.</summary>
  private static string Redact(string message)
  {
    var text = new StringBuilder(message.Length);
    for (var i = 0; i < message.Length; i++)
    {
      if (message[i] is not ('/' or '\\'))
      {
        text.Append(message[i]);
        continue;
      }

      var end = i;
      while (end < message.Length && !char.IsWhiteSpace(message[end]) && message[end] is not (',' or ';' or ')' or ']')) end++;
      text.Append("[path]");
      i = end - 1;
    }

    return text.ToString();
  }

  private readonly record struct Redacted(string Message);

  private sealed class RedactedScope(string message)
  {
    public override string ToString() => message;
  }
}
