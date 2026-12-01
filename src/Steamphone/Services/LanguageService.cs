using Steamphone.Core.Localization;

namespace Steamphone.Services;

/// <summary>The language choice belongs to this phone, so it is not part of backups.</summary>
public static class LanguageService
{
    private const string Key = "app.language";

    public static AppLanguage Choice
    {
        get => Enum.TryParse<AppLanguage>(Preferences.Default.Get(Key, ""), out var saved) ? saved : AppLanguage.System;
        set
        {
            Preferences.Default.Set(Key, value.ToString());
            Apply();
        }
    }

    public static void Apply() => AppText.Use(AppText.For(Choice, Java.Util.Locale.Default.Language));
}

/// <summary>Reads text when a page loads. Changing the language loads new pages.</summary>
[ContentProperty(nameof(Key))]
[AcceptEmptyServiceProvider]
public sealed class TExtension : IMarkupExtension<string>
{
    public string Key { get; set; } = "";
    public string ProvideValue(IServiceProvider serviceProvider) => AppText.Current[Key];
    object IMarkupExtension.ProvideValue(IServiceProvider serviceProvider) => ProvideValue(serviceProvider);
}

/// <summary>A picker value with its translated label.</summary>
public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}
