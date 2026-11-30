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
    private AppMapping? original;
    [ObservableProperty] private string searchText = "";
    [ObservableProperty] private InstalledApp? selectedApp;
    [ObservableProperty] private string steamAppId = "";
    [ObservableProperty] private string steamGameName = "Introdu ID-ul pentru a vedea jocul Steam.";
    [ObservableProperty] private bool enabled = true;
    [ObservableProperty] private bool showSystemApps;
    [ObservableProperty] private bool canChooseApp = true;
    [ObservableProperty] private string selectedLabel = "Selectează o aplicație din listă";
    public ObservableCollection<InstalledApp> Apps { get; } = [];
    public void Deactivate() { nameLookup?.Cancel(); nameLookup?.Dispose(); nameLookup = null; }

    partial void OnSteamAppIdChanged(string value)
    {
        Error = "";
        Deactivate();
        if (!uint.TryParse(value.Trim(), out var id) || id == 0)
        {
            SteamGameName = "Introdu ID-ul pentru a vedea jocul Steam.";
            return;
        }
        nameLookup = new();
        SteamGameName = "Se încarcă numele jocului…";
        _ = ResolveNameAsync(id, nameLookup.Token);
    }
    private async Task ResolveNameAsync(uint id, CancellationToken token)
    {
        try
        {
            await Task.Delay(350, token);
            var name = await catalog.GetNameAsync(id, token);
            if (!token.IsCancellationRequested) SteamGameName = name ?? "Joc negăsit. Verifică ID-ul sau conexiunea.";
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!token.IsCancellationRequested) SteamGameName = "Numele jocului nu este disponibil."; }
    }

    public Task InitializeAsync(AppMapping? mapping) => PerformAsync(async () =>
    {
        original = mapping;
        SteamAppId = mapping?.SteamAppId.ToString() ?? "";
        Enabled = mapping?.Enabled ?? true;
        allApps = await device.GetInstalledAppsAsync(CancellationToken.None);
        var selected = allApps.FirstOrDefault(x => x.PackageName == mapping?.PackageName);
        if (mapping is not null && selected is null)
        {
            CanChooseApp = false;
            SelectedLabel = $"{mapping.DisplayName} · neinstalată";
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
        SelectedLabel = value?.DisplayName ?? original?.DisplayName ?? "Selectează o aplicație din listă";
    }
    private void Filter()
    {
        var query = SearchText.Trim();
        Apps.Clear();
        foreach (var app in allApps.Where(x => (ShowSystemApps || !x.IsSystem) &&
                     (x.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) || x.PackageName.Contains(query, StringComparison.OrdinalIgnoreCase))))
            Apps.Add(app);
    }
    [RelayCommand] private Task SaveAsync() => PerformAsync(async () =>
    {
        await database.SaveMappingAsync(MappingDraft.Create(original, SelectedApp?.PackageName, SelectedApp?.DisplayName,
            SteamAppId, Enabled, await database.GetMappingsAsync()));
        await navigator.CloseEditorAsync();
    });
}
