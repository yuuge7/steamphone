using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Steamphone.Core;
using Steamphone.Services;

namespace Steamphone.ViewModels;

public partial class MappingsViewModel(AppDatabase database, AppNavigator navigator, SteamGameCatalog catalog, IDeviceServices device) : BaseViewModel
{
    private CancellationTokenSource? namesLifetime;
    public ObservableCollection<MappingRowViewModel> Mappings { get; } = [];
    public void Deactivate() { namesLifetime?.Cancel(); namesLifetime?.Dispose(); namesLifetime = null; }
    public override Task RefreshAsync() => PerformAsync(ReloadAsync);
    // Deleting a mapping can also change the notes on other rows.
    private async Task ReloadAsync()
    {
        Deactivate();
        namesLifetime = new();
        var token = namesLifetime.Token;
        var mappings = await database.GetMappingsAsync();
        var cached = await catalog.GetCachedNamesAsync(mappings.Select(x => (uint)x.SteamAppId));
        var installed = await Task.Run(() => mappings.Where(x => device.IsInstalled(x.PackageName)).Select(x => x.PackageName).ToHashSet());
        if (token.IsCancellationRequested) return;
        Mappings.Clear();
        foreach (var mapping in mappings)
        {
            var row = new MappingRowViewModel(mapping, installed.Contains(mapping.PackageName),
                MappingDraft.SharedWith(mapping.PackageName, (uint)mapping.SteamAppId, mappings));
            if (cached.TryGetValue(row.SteamAppId, out var name)) row.SteamGameName = name;
            Mappings.Add(row);
        }
        _ = SteamGameRowViewModel.LoadNamesAsync(Mappings.ToArray(), catalog, token);
    }
    [RelayCommand] private Task AddAsync() => PerformAsync(() => navigator.OpenMappingAsync());
    [RelayCommand] private Task EditAsync(MappingRowViewModel row) => PerformAsync(() => navigator.OpenMappingAsync(row.Mapping));
    [RelayCommand] private Task DeleteAsync(MappingRowViewModel row) => PerformAsync(async () =>
    {
        var mapping = row.Mapping;
        var confirm = await Shell.Current.DisplayAlertAsync(Text["Mappings_DeleteTitle"],
            Text.Format("Mappings_DeleteText", mapping.DisplayName), Text["Delete"], Text["Cancel"]);
        if (!confirm) return;
        await database.DeleteMappingAsync(mapping.PackageName);
        await ReloadAsync();
    });
}
