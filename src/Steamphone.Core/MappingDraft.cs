namespace Steamphone.Core;

public static class MappingDraft
{
    /// <summary>Validates editor input. Editing keeps the original app, even when it is no longer installed.</summary>
    public static AppMapping Create(AppMapping? original, string? packageName, string? displayName, string appIdText,
        bool enabled, bool hideOnSteam, IEnumerable<AppMapping> existing)
    {
        packageName ??= original?.PackageName;
        displayName ??= original?.DisplayName;
        if (packageName is null || displayName is null) throw new AppException(AppError.SelectApp);
        if (!uint.TryParse(appIdText.Trim(), out var appId) || appId == 0)
            throw new AppException(AppError.InvalidAppId);
        if (packageName != original?.PackageName && existing.Any(x => x.PackageName == packageName))
            throw new AppException(AppError.MappingExists);
        // Preserve the package identity when editing; changing only the AppID starts a new statistics group.
        if (original is not null && packageName != original.PackageName)
            throw new AppException(AppError.MappingAppChanged);
        return new AppMapping { PackageName = packageName, DisplayName = displayName, SteamAppId = appId, Enabled = enabled,
            HideOnSteam = hideOnSteam };
    }

    /// <summary>Other apps that announce the same Steam game. This is allowed, but the user should know.</summary>
    public static IReadOnlyList<string> SharedWith(string? packageName, uint appId, IEnumerable<AppMapping> existing) =>
        existing.Where(x => x.SteamAppId == appId && x.PackageName != packageName).Select(x => x.DisplayName).ToArray();
}
