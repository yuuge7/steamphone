using System.Net;
using System.Text.Json;

namespace Steamphone.Core;

public sealed record SteamGame(uint AppId, string Name);
public enum GameSearchStatus { Ok, LocalOnly, RateLimited, Offline, Failed }
public sealed record GameSearchResult(GameSearchStatus Status, IReadOnlyList<SteamGame> Games)
{
    public static GameSearchResult Empty(GameSearchStatus status) => new(status, []);
}

/// <summary>
/// Searches the public Steam store by name. No API key or login. Valve does not document this endpoint, so unexpected
/// answers are reported as failures. Results stay in memory, and Local mode never sends a request.
/// </summary>
public sealed class SteamGameSearch(HttpClient http, AppDatabase database, TimeProvider? clock = null)
{
    public const int MinimumLength = 2;
    public const int MaximumLength = 80;
    public const int MaximumResults = 25;
    public const int MaximumResponseLength = 256 * 1024;
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RateLimitDelay = TimeSpan.FromMinutes(1);
    private const int MaximumCachedSearches = 32;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<string, (long At, GameSearchResult Result)> cache = new(StringComparer.OrdinalIgnoreCase);
    private long? rateLimitedAt;

    public async Task<GameSearchResult> SearchAsync(string text, CancellationToken cancellation)
    {
        var term = text.Trim();
        if (term.Length < MinimumLength) return GameSearchResult.Empty(GameSearchStatus.Ok);
        if (term.Length > MaximumLength) term = term[..MaximumLength];
        if ((await database.GetSettingsAsync()).Visibility == VisibilityMode.LocalOnly)
            return GameSearchResult.Empty(GameSearchStatus.LocalOnly);
        var now = time.GetTimestamp();
        lock (cache)
        {
            if (cache.TryGetValue(term, out var saved) && time.GetElapsedTime(saved.At, now) < CacheLifetime) return saved.Result;
            if (rateLimitedAt is { } limited && time.GetElapsedTime(limited, now) < RateLimitDelay)
                return GameSearchResult.Empty(GameSearchStatus.RateLimited);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            // Read the whole response here so the client's size limit also applies without a Content-Length.
            using var response = await http.GetAsync(
                $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(term)}&l=english&cc=US", timeout.Token);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden)
            {
                lock (cache) rateLimitedAt = now;
                return GameSearchResult.Empty(GameSearchStatus.RateLimited);
            }
            if (!response.IsSuccessStatusCode) return GameSearchResult.Empty(GameSearchStatus.Failed);
            if (Parse(await response.Content.ReadAsStringAsync(timeout.Token)) is not { } games)
                return GameSearchResult.Empty(GameSearchStatus.Failed);
            var result = new GameSearchResult(GameSearchStatus.Ok, games);
            lock (cache)
            {
                if (cache.Count >= MaximumCachedSearches) cache.Remove(cache.MinBy(x => x.Value.At).Key);
                cache[term] = (now, result);
            }
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { return GameSearchResult.Empty(GameSearchStatus.Offline); }
        // Without an HTTP status, the request never reached Steam. A response over the size limit also ends here.
        catch (HttpRequestException ex)
        {
            return GameSearchResult.Empty(ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded
                ? GameSearchStatus.Failed : GameSearchStatus.Offline);
        }
        catch (IOException) { return GameSearchResult.Empty(GameSearchStatus.Offline); }
    }

    /// <summary>Returns null when the response is not a search result.</summary>
    public static IReadOnlyList<SteamGame>? Parse(string json)
    {
        if (json.Length > MaximumResponseLength) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return null;
            var games = new List<SteamGame>();
            foreach (var item in items.EnumerateArray())
            {
                if (games.Count == MaximumResults) break;
                // Bundles and packages also have IDs, but those are not AppIDs.
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "app" ||
                    !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetUInt32(out var appId) || appId == 0 ||
                    !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                    name.GetString()?.Trim() is not { Length: > 0 and <= 240 } title || games.Any(x => x.AppId == appId))
                    continue;
                games.Add(new(appId, title));
            }
            return games;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Filters an owned-games list locally.</summary>
    public static IReadOnlyList<SteamGame> Filter(IEnumerable<SteamGame> games, string text)
    {
        var term = text.Trim();
        return games.Where(x => term.Length == 0 || x.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
            x.AppId.ToString(System.Globalization.CultureInfo.InvariantCulture) == term).ToArray();
    }
}
