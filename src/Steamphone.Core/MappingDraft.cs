namespace Steamphone.Core;

public static class MappingDraft
{
    /// <summary>Validates editor input. Editing keeps the original app, even when it is no longer installed.</summary>
    public static AppMapping Create(AppMapping? original, string? packageName, string? displayName, string appIdText,
        bool enabled, IEnumerable<AppMapping> existing)
    {
        packageName ??= original?.PackageName;
        displayName ??= original?.DisplayName;
        if (packageName is null || displayName is null) throw new ArgumentException("Selectează aplicația din listă.");
        if (!uint.TryParse(appIdText.Trim(), out var appId) || appId == 0)
            throw new ArgumentException("Introdu un Steam AppID valid, mai mare decât zero.");
        if (packageName != original?.PackageName && existing.Any(x => x.PackageName == packageName))
            throw new ArgumentException("Aplicația are deja o mapare. Editeaz-o din lista Mapări.");
        // Preserve the package identity when editing; changing only the AppID starts a new statistics group.
        if (original is not null && packageName != original.PackageName)
            throw new ArgumentException("La editare păstrează aplicația selectată. Adaugă o mapare nouă pentru altă aplicație.");
        return new AppMapping { PackageName = packageName, DisplayName = displayName, SteamAppId = appId, Enabled = enabled };
    }
}
