using System.Net;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed class SteamGameSearchTests : IAsyncLifetime
{
    private const string Found = """{"total":2,"items":[{"type":"app","name":" Dota 2 ","id":570,"tiny_image":"x"},{"type":"app","name":"Dota Underlords","id":1046930}]}""";
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("steamphone-search");
    private readonly ManualClock clock = new();
    private readonly List<string> requests = [];
    private Func<CancellationToken, Task<HttpResponseMessage>> respond = _ => Json(Found);
    private AppDatabase database = null!;
    private SteamGameSearch search = null!;

    public Task InitializeAsync()
    {
        database = new(Path.Combine(directory.FullName, "data.db3"));
        search = new(new HttpClient(new Handler(this)), database, clock);
        return Task.CompletedTask;
    }
    public async Task DisposeAsync() { await database.CloseAsync(); directory.Delete(true); }
    private static Task<HttpResponseMessage> Json(string body) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    private sealed class Handler(SteamGameSearchTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            test.requests.Add(request.RequestUri!.AbsoluteUri);
            return test.respond(cancellation);
        }
    }

    [Fact]
    public async Task FindsGamesByNameAndReusesRecentResults()
    {
        var result = await search.SearchAsync("  dota & 2 ", default);
        Assert.Equal(GameSearchStatus.Ok, result.Status);
        Assert.Equal([new SteamGame(570, "Dota 2"), new SteamGame(1046930, "Dota Underlords")], result.Games);
        Assert.Contains("term=dota%20%26%202&", Assert.Single(requests));
        await search.SearchAsync("DOTA & 2", default);
        Assert.Single(requests);
        clock.Advance(SteamGameSearch.CacheLifetime);
        await search.SearchAsync("dota & 2", default);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task LocalModeAndShortTextSendNoRequests()
    {
        Assert.Empty((await search.SearchAsync(" d ", default)).Games);
        await search.SearchAsync("dota", default);
        await database.UpdateSettingsAsync(x => x.Visibility = VisibilityMode.LocalOnly);
        requests.Clear();
        Assert.Equal(GameSearchStatus.LocalOnly, (await search.SearchAsync("portal", default)).Status);
        Assert.Equal(GameSearchStatus.LocalOnly, (await search.SearchAsync("dota", default)).Status);
        Assert.Empty(requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task RateLimitsPauseNewSearchesButKeepSavedResults(HttpStatusCode status)
    {
        await search.SearchAsync("dota", default);
        respond = _ => Task.FromResult(new HttpResponseMessage(status));
        Assert.Equal(GameSearchStatus.RateLimited, (await search.SearchAsync("portal", default)).Status);
        respond = _ => Json(Found);
        Assert.Equal(GameSearchStatus.RateLimited, (await search.SearchAsync("half-life", default)).Status);
        Assert.Equal(GameSearchStatus.Ok, (await search.SearchAsync("dota", default)).Status);
        Assert.Equal(2, requests.Count);
        clock.Advance(SteamGameSearch.RateLimitDelay);
        Assert.Equal(GameSearchStatus.Ok, (await search.SearchAsync("half-life", default)).Status);
    }

    [Fact]
    public async Task OfflineServerErrorsAndBadAnswersAreDifferentAndNotCached()
    {
        respond = _ => throw new HttpRequestException("offline");
        Assert.Equal(GameSearchStatus.Offline, (await search.SearchAsync("dota", default)).Status);
        respond = _ => throw new TaskCanceledException("timeout");
        Assert.Equal(GameSearchStatus.Offline, (await search.SearchAsync("dota", default)).Status);
        respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        Assert.Equal(GameSearchStatus.Failed, (await search.SearchAsync("dota", default)).Status);
        respond = _ => Json("<html>");
        Assert.Equal(GameSearchStatus.Failed, (await search.SearchAsync("dota", default)).Status);
        respond = _ => Json(new string(' ', SteamGameSearch.MaximumResponseLength + 1));
        Assert.Equal(GameSearchStatus.Failed, (await search.SearchAsync("dota", default)).Status);
        respond = _ => Json("""{"total":0,"items":[]}""");
        var empty = await search.SearchAsync("dota", default);
        Assert.Equal((GameSearchStatus.Ok, 0), (empty.Status, empty.Games.Count));
    }

    [Fact]
    public async Task AndroidConnectionErrorsCountAsOfflineEverywhere()
    {
        // Seen on the emulator: Android's handler throws WebException when there is no internet.
        respond = _ => throw new WebException("Unable to resolve host");
        using var http = new HttpClient(new NetworkErrorHandler(new Handler(this)));
        Assert.Equal(GameSearchStatus.Offline, (await new SteamGameSearch(http, database).SearchAsync("dota", default)).Status);
        Assert.Null(await new SteamGameCatalog(http, database).GetNameAsync(570));
        await Assert.ThrowsAsync<HttpRequestException>(() => new SteamImageCache(http, directory.FullName).GetGameHeaderAsync(570, default));
        using var cancelled = new CancellationTokenSource();
        respond = _ => { cancelled.Cancel(); throw new WebException("Canceled"); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => http.GetAsync("https://example.test/", cancelled.Token));
    }

    [Fact]
    public async Task ClientSizeLimitStopsALargeResponseWithoutAContentLength()
    {
        using var http = new HttpClient(new Handler(this)) { MaxResponseContentBufferSize = SteamGameSearch.MaximumResponseLength };
        var stream = new EndlessStream();
        respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        Assert.Equal(GameSearchStatus.Failed, (await new SteamGameSearch(http, database).SearchAsync("dota", default)).Status);
        Assert.InRange(stream.TotalRead, 1, SteamGameSearch.MaximumResponseLength * 2);
    }
    private sealed class EndlessStream : Stream
    {
        public long TotalRead;
        public override int Read(byte[] buffer, int offset, int count) { TotalRead += count; return count; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task CancelledSearchStopsAndLeavesNothingBehind()
    {
        using var cancellation = new CancellationTokenSource();
        respond = async token => { await Task.Delay(Timeout.Infinite, token); return null!; };
        var pending = search.SearchAsync("dota", cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        respond = _ => Json(Found);
        Assert.Equal(2, (await search.SearchAsync("dota", default)).Games.Count);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"items":{}}""")]
    [InlineData("not json")]
    public void UnknownFormatsAreRejected(string json) => Assert.Null(SteamGameSearch.Parse(json));

    [Fact]
    public void InvalidItemsBundlesAndDuplicatesAreSkippedAndResultsAreLimited()
    {
        var games = SteamGameSearch.Parse("""
            {"items":[1,null,{"type":"sub","name":"Bundle","id":5},{"type":"app","name":"","id":6},{"type":"app","name":"Text ID","id":"7"},
            {"type":"app","name":"Too big","id":4294967296},{"type":"app","name":"Zero","id":0},{"name":"No type","id":8},{"type":"app","id":9},
            {"type":"app","name":"Good","id":10},{"type":"app","name":"Same ID","id":10}]}
            """);
        Assert.Equal(new SteamGame(10, "Good"), Assert.Single(games!));
        var many = "{\"items\":[" + string.Join(",", Enumerable.Range(1, 100).Select(x => $"{{\"type\":\"app\",\"name\":\"G{x}\",\"id\":{x}}}")) + "]}";
        Assert.Equal(SteamGameSearch.MaximumResults, SteamGameSearch.Parse(many)!.Count);
    }

    [Fact]
    public async Task LibraryFilterFindsNamesAndAppIdsAndPickedTitlesStayAvailableOffline()
    {
        SteamGame[] games = [new(570, "Dota 2"), new(440, "Team Fortress 2")];
        Assert.Equal(2, SteamGameSearch.Filter(games, " ").Count);
        Assert.Equal(570u, Assert.Single(SteamGameSearch.Filter(games, "DOTA")).AppId);
        Assert.Equal(440u, Assert.Single(SteamGameSearch.Filter(games, "440")).AppId);
        await database.UpdateSettingsAsync(x => x.Visibility = VisibilityMode.LocalOnly);
        var catalog = new SteamGameCatalog(new HttpClient(new Handler(this)), database);
        await catalog.RememberAsync(games[1]);
        Assert.Equal("Team Fortress 2", await catalog.GetNameAsync(440));
        Assert.Empty(requests);
        Assert.DoesNotContain("Team Fortress", System.Text.Encoding.UTF8.GetString(BackupCodec.Encode(await database.ExportAsync())));
    }
}
