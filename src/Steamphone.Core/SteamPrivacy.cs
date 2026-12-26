using SteamKit2;
using SteamKit2.WebUI.Internal;

namespace Steamphone.Core;

/// <summary>Steam's own "Mark as Private" setting for the signed-in account.</summary>
internal sealed class SteamPrivacy(SteamUnifiedMessages services) : ISteamPrivacy
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    public async Task<HashSet<uint>> GetPrivateGamesAsync(CancellationToken cancellation)
    {
        var response = await services.CreateService<AccountPrivateApps>().GetPrivateAppList(new())
            .ToTask().WaitAsync(Limit, cancellation);
        if (response.Result != EResult.OK) throw new SteamLogonException(response.Result);
        return response.Body.private_apps?.appids.Select(x => (uint)x).ToHashSet() ?? [];
    }
    public async Task SetPrivateAsync(uint appId, bool isPrivate, CancellationToken cancellation)
    {
        var request = new CAccountPrivateApps_ToggleAppPrivacy_Request { @private = isPrivate };
        request.appids.Add(checked((int)appId));
        var response = await services.CreateService<AccountPrivateApps>().ToggleAppPrivacy(request)
            .ToTask().WaitAsync(Limit, cancellation);
        if (response.Result != EResult.OK) throw new SteamLogonException(response.Result);
    }
}
