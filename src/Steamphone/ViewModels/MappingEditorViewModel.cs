using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Steamphone.Core;
using Steamphone.Services;

namespace Steamphone.ViewModels;

public partial class MappingEditorViewModel(AppDatabase database, IDeviceServices device, AppNavigator navigator, SteamGameCatalog catalog) : BaseViewModel
{
    private CancellationTokenSource? nameLookup;
    private IReadOnlyList<InstalledApp> allApps = [];
    private IReadOnlyList<AppMapping> existing = [];
    private AppMapping? original;
    [ObservableProperty] private string searchText = "";
    [ObservableProperty] private InstalledApp? selectedApp;
    [ObservableProperty] private string steamAppId = "";
    [ObservableProperty] private string steamGameName = Text["Editor_EnterAppId"];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSharedGame))] private string sharedGame = "";
    [ObservableProperty] private bool enabled = true;
    [ObservableProperty] private bool hideOnSteam;
    [ObservableProperty] private bool showSystemApps;
    [ObservableProperty] private bool canChooseApp = true;
    [ObservableProperty] private bool hasNoApps;
    [ObservableProperty] private string selectedLabel = Text["Editor_ChooseApp"];
    public bool HasSharedGame => SharedGame.Length > 0;
    public ObservableCollection<InstalledApp> Apps { get; } = [];
    public void Deactivate() { nameLookup?.Cancel(); nameLookup?.Dispose(); nameLookup = null; }

    partial void OnSteamAppIdChanged(string value)
    {
        Error = "";
        UpdateSharedGame();
        LookUpName();
    }
    /// <summary>Also runs when the page reopens, because leaving it cancels the lookup.</summary>
    public void LookUpName()
    {
        Deactivate();
        if (!uint.TryParse(SteamAppId.Trim(), out var id) || id == 0)
        {
            SteamGameName = Text["Editor_EnterAppId"];
            return;
        }
        nameLookup = new();
        SteamGameName = Text["Game_Loading"];
        _ = ResolveNameAsync(id, nameLookup.Token);
    }
    private async Task ResolveNameAsync(uint id, CancellationToken token)
    {
        try
        {
            await Task.Delay(350, token);
            var name = await catalog.GetNameAsync(id, token);
            if (!token.IsCancellationRequested) SteamGameName = name ?? Text["Editor_GameNotFound"];
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!token.IsCancellationRequested) SteamGameName = Text["Game_Unavailable"]; }
    }
    private void UpdateSharedGame()
    {
        var others = uint.TryParse(SteamAppId.Trim(), out var id) && id > 0
            ? MappingDraft.SharedWith(SelectedApp?.PackageName ?? original?.PackageName, id, existing) : [];
        SharedGame = others.Count == 0 ? "" : Text.Format("Mapping_Shared", string.Join(", ", others));
    }

    public Task InitializeAsync(AppMapping? mapping) => PerformAsync(async () =>
    {
        original = mapping;
        existing = await database.GetMappingsAsync();
        SteamAppId = mapping?.SteamAppId.ToString() ?? "";
        Enabled = mapping?.Enabled ?? true;
        HideOnSteam = mapping?.HideOnSteam ?? false;
        allApps = await device.GetInstalledAppsAsync(CancellationToken.None);
        var selected = allApps.FirstOrDefault(x => x.PackageName == mapping?.PackageName);
        if (mapping is not null && selected is null)
        {
            CanChooseApp = false;
            SelectedLabel = Text.Format("Editor_NotInstalled", mapping.DisplayName);
            return;
        }
        ShowSystemApps = selected?.IsSystem == true;
        Filter();
        SelectedApp = selected;
    });
    partial void OnSearchTextChanged(string value) => Filter();
    partial void OnShowSystemAppsChanged(bool value) => Filter();
    partial void OnSelectedAppChanged(InstalledApp? value)
    {
        Error = "";
        SelectedLabel = value?.DisplayName ?? original?.DisplayName ?? Text["Editor_ChooseApp"];
        UpdateSharedGame();
    }
    private void Filter()
    {
        var query = SearchText.Trim();
        var visible = allApps.Where(x => (ShowSystemApps || !x.IsSystem) &&
            (x.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             x.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        // Change rows in place. Clearing the list would rebuild its header, and the search box would lose focus.
        Apps.Synchronize(visible);
        HasNoApps = CanChooseApp && visible.Length == 0;
    }
    [RelayCommand] private Task FindGameAsync() => PerformAsync(() => navigator.PickGameAsync(game => SteamAppId = game.AppId.ToString()));
    [RelayCommand] private Task SaveAsync() => PerformAsync(async () =>
    {
        await database.SaveMappingAsync(MappingDraft.Create(original, SelectedApp?.PackageName, SelectedApp?.DisplayName,
            SteamAppId, Enabled, HideOnSteam, await database.GetMappingsAsync()));
        await navigator.CloseEditorAsync();
    });
}
