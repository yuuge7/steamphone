using System.Collections;
using System.Globalization;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using SteamKit2;
using Steamphone.Core.Localization;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed partial class LocalizationTests
{
    private static readonly ResourceManager Resources = new("Steamphone.Core.Localization.Strings", typeof(AppText).Assembly);
    private static Dictionary<string, string> Load(string culture) =>
        Resources.GetResourceSet(CultureInfo.GetCultureInfo(culture), true, false)!.Cast<DictionaryEntry>()
            .ToDictionary(x => (string)x.Key, x => (string)x.Value!);
    private static readonly Dictionary<string, string> English = Load("");
    private static readonly Dictionary<string, string> Romanian = Load("ro");

    [GeneratedRegex(@"\{\d+\}")] private static partial Regex Placeholder();
    [GeneratedRegex(@"\{l:T (\w+)\}")] private static partial Regex XamlKey();
    [GeneratedRegex(@"(?:Text|text|Current|Romanian|English)(?:\.Format\(|\.Count\(|\[)([^\]\)]*)")] private static partial Regex TextCall();
    [GeneratedRegex(@"""([A-Z]\w+)""")] private static partial Regex KeyName();

    [Fact]
    public void BothLanguagesHaveTheSameKeysAndValues()
    {
        Assert.Equal(English.Keys.Order(), Romanian.Keys.Order());
        foreach (var (key, english) in English)
        {
            Assert.False(string.IsNullOrWhiteSpace(english) || string.IsNullOrWhiteSpace(Romanian[key]), key);
            Assert.Equal(Placeholder().Matches(english).Select(x => x.Value).Order(),
                Placeholder().Matches(Romanian[key]).Select(x => x.Value).Order());
        }
    }

    [Fact]
    public void EveryKeyUsedByTheAppExists()
    {
        var used = new HashSet<string>();
        foreach (var file in Directory.EnumerateFiles(SourceDirectory(), "*.*", SearchOption.AllDirectories)
            .Where(x => Path.GetExtension(x) is ".cs" or ".xaml" && !x.Split(Path.DirectorySeparatorChar).Any(y => y is "bin" or "obj")))
        {
            var text = File.ReadAllText(file);
            used.UnionWith(XamlKey().Matches(text).Select(x => x.Groups[1].Value));
            if (Path.GetExtension(file) == ".cs")
                used.UnionWith(TextCall().Matches(text).SelectMany(x => KeyName().Matches(x.Groups[1].Value)).Select(x => x.Groups[1].Value));
        }
        // Keys that the app builds from codes.
        void AddAll<T>(string prefix) where T : struct, Enum => used.UnionWith(Enum.GetNames<T>().Select(x => prefix + x));
        AddAll<AppError>("Error_"); AddAll<LoginFailure>("Login_"); AddAll<SteamStatus>("Steam_"); AddAll<BaseStatus>("Status_");
        AddAll<MonitorActivity>("Monitor_"); AddAll<VisibilityMode>("Visibility_"); AddAll<VisibilityMode>("Mode_");
        AddAll<VisibilityMode>("Privacy_"); AddAll<GuardPrompt>("Guard_");
        AddAll<FriendGroup>("Friends_Section");
        used.UnionWith(Enum.GetNames<FriendDevice>().Where(x => x != "Unknown").Select(x => "Device_" + x));
        used.UnionWith(Enum.GetNames<GameSearchStatus>().Where(x => x != "Ok").Select(x => "Picker_" + x));
        used.UnionWith(new[] { "System", "Dark", "Light" }.Select(x => "Theme_" + x));
        foreach (var name in new[] { "Monitoring", "Reminder", "Friends" }) used.UnionWith([$"Channel_{name}", $"Channel_{name}Detail"]);
        foreach (var name in new[] { "LocalOnly", "NotConnected", "Slow", "Loading", "NoFriends", "NoMatch" })
            used.UnionWith([$"FriendsEmpty_{name}Title", $"FriendsEmpty_{name}Text"]);
        Assert.True(used.Count > 300, $"Only {used.Count} keys were found.");
        Assert.Equal([], used.Where(x => !English.ContainsKey(x) && !English.ContainsKey(x + "_other")).ToArray());
    }

    [Fact]
    public void SourceFilesContainNoUntranslatedRomanianText()
    {
        var letters = "ăâîșțĂÂÎȘȚ".ToCharArray();
        foreach (var file in Directory.EnumerateFiles(SourceDirectory(), "*.*", SearchOption.AllDirectories)
            .Where(x => Path.GetExtension(x) is ".cs" or ".xaml" && !x.Split(Path.DirectorySeparatorChar).Any(y => y is "bin" or "obj")))
            foreach (var line in File.ReadLines(file).Where(x => x.IndexOfAny(letters) >= 0))
                Assert.Contains("AppLanguage.Romanian", line); // The language's own name.
    }

    [Theory]
    [InlineData(0, "0 ore", "0 hours")]
    [InlineData(1, "1 oră", "1 hour")]
    [InlineData(2, "2 ore", "2 hours")]
    [InlineData(19, "19 ore", "19 hours")]
    [InlineData(20, "20 de ore", "20 hours")]
    [InlineData(21, "21 de ore", "21 hours")]
    [InlineData(100, "100 de ore", "100 hours")]
    [InlineData(101, "101 ore", "101 hours")]
    [InlineData(119, "119 ore", "119 hours")]
    [InlineData(120, "120 de ore", "120 hours")]
    public void CountsUseEachLanguagesPluralRules(long count, string romanian, string english)
    {
        Assert.Equal(romanian, AppText.Romanian.Count("Hours", count));
        Assert.Equal(english, AppText.English.Count("Hours", count));
    }

    [Fact]
    public void DurationsAndLastSeenUsePluralsIncludingOneDay()
    {
        var ro = AppText.Romanian;
        Assert.Equal("0 secunde", ro.Duration(TimeSpan.Zero));
        Assert.Equal("1 secundă", ro.Duration(TimeSpan.FromSeconds(1)));
        Assert.Equal("20 de minute", ro.Duration(TimeSpan.FromMinutes(20)));
        Assert.Equal("1 oră și 1 minut", ro.Duration(TimeSpan.FromMinutes(61)));
        Assert.Equal("100 de ore și 21 de minute", ro.Duration(TimeSpan.FromMinutes(6021)));
        Assert.Equal("101 ore", ro.Duration(TimeSpan.FromHours(101)));
        Assert.Equal("1 hour and 20 minutes", AppText.English.Duration(TimeSpan.FromMinutes(80)));
        var now = DateTime.UtcNow;
        Assert.EndsWith("acum 1 zi", ro.LastSeen(now.AddDays(-1), now));
        Assert.EndsWith("acum 20 de zile", ro.LastSeen(now.AddDays(-20), now));
        Assert.EndsWith("acum 1 oră", ro.LastSeen(now.AddHours(-1), now));
        Assert.Equal("Last online: 1 day ago", AppText.English.LastSeen(now.AddDays(-1), now));
    }

    [Fact]
    public void ChartLabelsStayShort()
    {
        foreach (var duration in new[] { TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(80),
            TimeSpan.FromMinutes(5999), TimeSpan.FromHours(168) })
            Assert.InRange(AppText.Romanian.ShortDuration(duration.Ticks).Length, 1, 5);
        Assert.Equal("1:20", AppText.English.ShortDuration(TimeSpan.FromMinutes(80).Ticks));
    }

    [Fact]
    public void LanguageFollowsThePhoneUnlessTheUserChooses()
    {
        Assert.Same(AppText.Romanian, AppText.For(AppLanguage.System, "ro"));
        Assert.Same(AppText.English, AppText.For(AppLanguage.System, "de"));
        Assert.Same(AppText.English, AppText.For(AppLanguage.System, null));
        Assert.Same(AppText.English, AppText.For(AppLanguage.English, "ro"));
        Assert.Same(AppText.Romanian, AppText.For(AppLanguage.Romanian, "en"));
    }

    [Fact]
    public void ErrorsNeverShowRawEnglishExceptionText()
    {
        const string raw = "Raw English exception text";
        foreach (var error in new Exception[] { new InvalidOperationException(raw), new HttpRequestException(raw), new IOException(raw),
            new TimeoutException(raw), new OperationCanceledException(raw), new LoginException(LoginFailure.WrongPassword, new(raw)),
            new AppException(AppError.BackupInvalid, new(raw)) })
        {
            Assert.DoesNotContain(raw, AppText.Romanian.Error(error));
            Assert.NotEqual(AppText.Romanian.Error(error), AppText.English.Error(error));
        }
    }

    [Fact]
    public void StatesAndNotificationsAreTranslated()
    {
        Assert.Equal("Steam a închis sesiunea: LoggedInElsewhere.", AppText.Romanian.Steam(
            new(ConnectionPhase.NeedsLogin, SteamStatus.ClosedBySteam, "account", nameof(EResult.LoggedInElsewhere))));
        Assert.Equal("Enter the code sent to m***@mail.test.", AppText.English.Guard(new(GuardPrompt.EmailCode, "m***@mail.test")));
        Assert.Contains("incorect", AppText.Romanian.Guard(new(GuardPrompt.DeviceCode, PreviousCodeWrong: true)));
        var connected = SteamState.ForSession("account", false);
        var leaving = new MonitorSnapshot(true, MonitorActivity.Leaving, LeavingApp: "Dota");
        Assert.Contains("Dota s-a închis, dar încă apare pe Steam", AppText.Romanian.MonitoringNotification(leaving, connected));
        var hidden = new MonitorSnapshot(true, MonitorActivity.Playing, "Dota", 570, true);
        Assert.Equal("This game is hidden from Steam · Tracking Dota", AppText.English.MonitoringNotification(hidden, connected));
        Assert.DoesNotContain("sent to Steam", AppText.English.MonitoringNotification(
            hidden with { Visibility = VisibilityMode.Invisible, AnnounceGameWhileInvisible = true }, connected));
        Assert.Equal("Plecat", AppText.Romanian.Status(BaseStatus.Away));
    }

    [Theory]
    [InlineData(VisibilityMode.Public)]
    [InlineData(VisibilityMode.OnlineOnly)]
    [InlineData(VisibilityMode.Invisible)]
    public void TheNotificationClaimsAPresenceOnlyWhileSteamIsConnected(VisibilityMode mode)
    {
        var playing = new MonitorSnapshot(true, MonitorActivity.Playing, "Dota", 570, Visibility: mode, AnnounceGameWhileInvisible: true);
        string Show(SteamState steam) => AppText.English.MonitoringNotification(playing, steam);
        Assert.Equal("Not connected to Steam · Tracking Dota", Show(new(ConnectionPhase.Disconnected, SteamStatus.ConnectionLost)));
        Assert.Equal("Not connected to Steam · Tracking Dota", Show(new(ConnectionPhase.Connecting, SteamStatus.Connecting)));
        Assert.Equal("Steam sign-in needed · Tracking Dota", Show(new(ConnectionPhase.NeedsLogin, SteamStatus.SignInFailed)));
        Assert.DoesNotContain("not connected", Show(SteamState.ForSession("account", false)), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Local only", AppText.English.MonitoringNotification(playing with { Visibility = VisibilityMode.LocalOnly },
            new(ConnectionPhase.Disconnected, SteamStatus.Disconnected)));
    }

    [Fact]
    public void TheNotificationCallsAGameVisibleOnlyWhenSteamAcceptsIt()
    {
        var playing = new MonitorSnapshot(true, MonitorActivity.Playing, "Dota", 570);
        string Show(MonitorSnapshot value, bool? blocked) =>
            AppText.English.MonitoringNotification(value, SteamState.ForSession("account", blocked));
        Assert.StartsWith("Game visible on Steam", Show(playing, false));
        Assert.DoesNotContain("visible", Show(playing, true));
        Assert.DoesNotContain("visible", Show(playing, null));
        Assert.Equal("Connected to Steam · Waiting for a mapped game", Show(new(true, MonitorActivity.Waiting), false));
    }

    private static string SourceDirectory([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "src"));
}
