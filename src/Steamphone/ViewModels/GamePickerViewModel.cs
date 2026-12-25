using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Steamphone.Core;
using Steamphone.Services;

namespace Steamphone.ViewModels;

public enum GameSource { Store, Library }

/// <summary>Finds a Steam game in the store or the user's library. Library contents stay in memory and are never logged.</summary>
public partial class GamePickerViewModel(SteamGameSearch store, SteamConnection steam, AppDatabase database,
    SteamGameCatalog catalog, SteamImageCache images, AppNavigator navigator) : BaseViewModel
{
    private CancellationTokenSource? search;
    private CancellationTokenSource? artwork;
    private IReadOnlyList<SteamGame>? library;
    private Task<IReadOnlyList<SteamGame>>? libraryRequest;
    private CancellationTokenSource? lifetime;
    private bool active;
    [ObservableProperty] private string searchText = "";
    [ObservableProperty] private GameSource source;
    [ObservableProperty] private bool searching;
    [ObservableProperty] private bool canRetry;
    [ObservableProperty] private string message = "";
    [ObservableProperty] private string resultSummary = "";
    public Action<SteamGame>? Picked { get; set; }
    public ObservableCollection<GameResultViewModel> Games { get; } = [];

    public void Activate()
    {
        if (active) return;
        active = true;
        lifetime = new();
        _ = SearchAsync(false);
    }
    public void Deactivate()
    {
        active = false;
        lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null;
        libraryRequest = null;
        search?.Cancel(); search?.Dispose(); search = null;
        artwork?.Cancel(); artwork?.Dispose(); artwork = null;
        Games.Clear();
        library = null;
    }
    partial void OnSearchTextChanged(string value) => _ = SearchAsync(true);
    partial void OnSourceChanged(GameSource value) => _ = SearchAsync(false);
    [RelayCommand] private void SelectSource(GameSource value) => Source = value;
    [RelayCommand] private Task RetryAsync()
    {
        if (library is { Count: 0 }) library = null; // Ask Steam again instead of repeating the empty answer.
        return SearchAsync(false);
    }

    // Typing starts a new search, but must not restart a library request that is still running.
    private Task<IReadOnlyList<SteamGame>> RequestLibraryAsync()
    {
        if (libraryRequest is null or { IsCompleted: true }) libraryRequest = steam.GetOwnedGamesAsync(lifetime!.Token);
        return libraryRequest;
    }

    private async Task SearchAsync(bool wait)
    {
        if (!active) return;
        // Every change cancels the previous search, including its wait.
        search?.Cancel(); search?.Dispose();
        search = new();
        var token = search.Token;
        var fromLibrary = Source == GameSource.Library;
        var text = SearchText.Trim();
        CanRetry = false;
        if (!fromLibrary && text.Length < SteamGameSearch.MinimumLength)
        {
            Show([], Text["Picker_Start"]);
            return;
        }
        Searching = !fromLibrary || library is null;
        if (Searching) Show([], Text["Picker_Searching"], true);
        try
        {
            // Wait until the user pauses typing. The library is searched on the phone, so it does not need this.
            if (wait && !fromLibrary) await Task.Delay(450, token);
            if (fromLibrary)
            {
                if ((await database.GetSettingsAsync()).Visibility == VisibilityMode.LocalOnly)
                {
                    if (!token.IsCancellationRequested) Show([], Text["Picker_LocalOnly"]);
                    return;
                }
                if (token.IsCancellationRequested) return;
                var owned = library ?? await RequestLibraryAsync().WaitAsync(token);
                if (token.IsCancellationRequested) return;
                library = owned;
                var matches = SteamGameSearch.Filter(owned, text);
                Show(matches, Text[owned.Count == 0 ? "Picker_LibraryEmpty" : "Picker_NoResults"]);
                CanRetry = owned.Count == 0;
            }
            else
            {
                var result = await store.SearchAsync(text, token);
                if (token.IsCancellationRequested) return;
                Show(result.Games, Text[result.Status == GameSearchStatus.Ok ? "Picker_NoResults" : $"Picker_{result.Status}"]);
                CanRetry = result.Status is GameSearchStatus.Offline or GameSearchStatus.Failed or GameSearchStatus.RateLimited;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            Show([], ex is OperationCanceledException or TimeoutException ? Text["Picker_LibraryTimeout"] : Text.Error(ex));
            CanRetry = true;
        }
        finally { if (!token.IsCancellationRequested) Searching = false; }
    }

    private void Show(IReadOnlyList<SteamGame> games, string emptyMessage, bool loading = false)
    {
        artwork?.Cancel(); artwork?.Dispose();
        artwork = new();
        Games.Clear();
        foreach (var game in games) Games.Add(new(game));
        Message = emptyMessage;
        ResultSummary = games.Count == 0 ? "" : Text.Count("Picker_Results", games.Count);
        if (!loading) Searching = false;
        _ = LoadArtworkAsync(0, 9);
    }

    public async Task LoadArtworkAsync(int first, int last)
    {
        if (!active || artwork is null || Games.Count == 0) return;
        var token = artwork.Token;
        var from = Math.Max(0, first);
        await Task.WhenAll(Games.Skip(from).Take(Math.Clamp(last - from + 1, 1, 20)).ToArray()
            .Select(x => x.LoadArtworkAsync(images, token)));
    }

    [RelayCommand] private Task PickAsync(GameResultViewModel row) => PerformAsync(async () =>
    {
        await catalog.RememberAsync(row.Game);
        Picked?.Invoke(row.Game);
        await navigator.CloseEditorAsync();
    });
}

public partial class GameResultViewModel(SteamGame game) : ObservableObject
{
    private bool requested;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArtwork))] private string? artwork;
    public SteamGame Game { get; } = game;
    public string AppIdLabel => $"AppID {Game.AppId}";
    public bool HasArtwork => Artwork is not null;

    public async Task LoadArtworkAsync(SteamImageCache images, CancellationToken token)
    {
        if (requested || token.IsCancellationRequested) return;
        requested = true;
        try
        {
            var path = await images.GetGameHeaderAsync(Game.AppId, token);
            if (!token.IsCancellationRequested) Artwork = path;
        }
        catch (OperationCanceledException) { requested = false; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException) { } // Optional detail.
    }
}
