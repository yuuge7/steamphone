using CommunityToolkit.Mvvm.ComponentModel;
using Steamphone.Core;
using Steamphone.Core.Localization;

namespace Steamphone.ViewModels;

public abstract partial class SteamGameRowViewModel : ObservableObject
{
    public abstract uint SteamAppId { get; }
    [ObservableProperty] private string steamGameName = AppText.Current["Game_Loading"];

    public static async Task LoadNamesAsync(IEnumerable<SteamGameRowViewModel> rows, SteamGameCatalog catalog, CancellationToken token)
    {
        await Task.WhenAll(rows.GroupBy(x => x.SteamAppId).Select(async group =>
        {
            try
            {
                var name = await catalog.GetNameAsync(group.Key, token);
                if (!token.IsCancellationRequested)
                    foreach (var row in group) row.SteamGameName = name ?? AppText.Current["Game_Unavailable"];
            }
            catch (OperationCanceledException) { }
            catch (Exception)
            {
                if (!token.IsCancellationRequested)
                    foreach (var row in group) row.SteamGameName = AppText.Current["Game_Unavailable"];
            }
        }));
    }
}

public sealed class MappingRowViewModel(AppMapping mapping, bool installed, IReadOnlyList<string> sharedWith) : SteamGameRowViewModel
{
    public AppMapping Mapping { get; } = mapping;
    public override uint SteamAppId => (uint)Mapping.SteamAppId;
    public string DisplayName => Mapping.DisplayName;
    public string State { get; } = string.Join(" · ", new[]
    {
        mapping.Enabled ? "" : AppText.Current["Mapping_Disabled"],
        installed ? "" : AppText.Current["Mapping_NotInstalled"],
        mapping.HideOnSteam ? AppText.Current["Mapping_HiddenLabel"] : ""
    }.Where(x => x.Length > 0));
    public bool HasState => State.Length > 0;
    public string Shared { get; } = sharedWith.Count == 0 ? "" : AppText.Current.Format("Mapping_Shared", string.Join(", ", sharedWith));
    public bool HasShared => Shared.Length > 0;
}

public sealed class GameTotalRowViewModel(GameTotal total) : SteamGameRowViewModel
{
    public override uint SteamAppId => (uint)total.SteamAppId;
    public string DisplayName => total.DisplayName;
    public string DurationLabel => AppText.Current.Duration(total.DurationTicks);
}
