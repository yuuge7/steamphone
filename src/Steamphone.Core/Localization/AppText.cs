using System.Globalization;
using System.Resources;
using SteamKit2;

namespace Steamphone.Core.Localization;

public enum AppLanguage { System, Romanian, English }

/// <summary>
/// All display text in one language. English is in Strings.resx and Romanian is in Strings.ro.resx. The rest of Core
/// returns states and codes, so backups and saved values never depend on the language.
/// </summary>
public sealed class AppText
{
    private static readonly ResourceManager Resources =
        new("Steamphone.Core.Localization.Strings", typeof(AppText).Assembly);
    private static AppText current = new(false);
    private readonly bool romanian;

    private AppText(bool romanian)
    {
        this.romanian = romanian;
        Culture = CultureInfo.GetCultureInfo(romanian ? "ro-RO" : "en-GB");
    }

    public static AppText English { get; } = new(false);
    public static AppText Romanian { get; } = new(true);
    public static AppText Current => Volatile.Read(ref current);
    public CultureInfo Culture { get; }

    /// <summary>System follows the phone: Romanian phones use Romanian and all others use English.</summary>
    public static AppText For(AppLanguage choice, string? deviceLanguage) =>
        choice == AppLanguage.Romanian || (choice == AppLanguage.System &&
            string.Equals(deviceLanguage, "ro", StringComparison.OrdinalIgnoreCase)) ? Romanian : English;
    public static void Use(AppText text) => Volatile.Write(ref current, text);

    /// <summary>A missing key returns itself. A test checks every key that the app uses.</summary>
    public string this[string key] => Resources.GetString(key, Culture) ?? key;
    public string Format(string key, params object?[] values) => string.Format(Culture, this[key], values);

    /// <summary>
    /// Plural text from key_one, key_few or key_other. Romanian uses "de" (key_other) when the last two digits are
    /// 00 or 20–99, but not for zero. English has no "few" form.
    /// </summary>
    public string Count(string key, long count) => Format($"{key}_{PluralForm(count)}", count);
    public string PluralForm(long count)
    {
        if (count == 1) return "one";
        if (!romanian) return "other";
        return count == 0 || Math.Abs(count % 100) is >= 1 and <= 19 ? "few" : "other";
    }

    public string Duration(TimeSpan duration)
    {
        if (duration.TotalMinutes < 1) return Count("Seconds", Math.Max(0, (long)duration.TotalSeconds));
        var hours = (long)duration.TotalHours;
        var minutes = duration.Minutes;
        return hours == 0 ? Count("Minutes", minutes) : minutes == 0 ? Count("Hours", hours)
            : Format("Duration_HoursMinutes", Count("Hours", hours), Count("Minutes", minutes));
    }
    public string Duration(long ticks) => Duration(TimeSpan.FromTicks(ticks));

    /// <summary>A compact value for chart bars. The full text is always available next to the chart.</summary>
    public string ShortDuration(long ticks)
    {
        var duration = TimeSpan.FromTicks(ticks);
        return duration.TotalMinutes < 1 ? "<1m" : duration.TotalHours < 1 ? $"{duration.Minutes}m"
            : duration.TotalHours < 100 ? $"{(long)duration.TotalHours}:{duration.Minutes:00}" : $"{(long)duration.TotalHours}h";
    }

    public string LastSeen(DateTime? lastSeen, DateTime nowUtc)
    {
        if (lastSeen is null || lastSeen <= DateTime.UnixEpoch || lastSeen > nowUtc) return "";
        var elapsed = nowUtc - lastSeen.Value;
        return elapsed.TotalMinutes < 1 ? this["LastSeen_Now"]
            : Format("LastSeen", elapsed.TotalHours < 1 ? Count("Minutes", (long)elapsed.TotalMinutes)
                : elapsed.TotalDays < 1 ? Count("Hours", (long)elapsed.TotalHours) : Count("Days", (long)elapsed.TotalDays));
    }

    /// <summary>Steam can send a friend before their name.</summary>
    public string FriendName(string name) => name.Length == 0 ? this["Friend_Unnamed"] : name;
    public string Activity(SteamFriend friend) => friend.IsPlaying
        ? string.IsNullOrWhiteSpace(friend.GameName) ? Format("Friend_PlayingAppId", friend.AppId) : friend.GameName
        : this[friend.State switch
        {
            EPersonaState.Away => "Status_Away", EPersonaState.Busy => "Status_Busy", EPersonaState.Snooze => "Status_Snooze",
            EPersonaState.Offline or EPersonaState.Invisible => "Status_Offline", _ => "Status_Online"
        }];
    public string Device(SteamFriend friend) => friend.Device == FriendDevice.Unknown ? "" : this[$"Device_{friend.Device}"];
    public string SecondaryActivity(SteamFriend friend, DateTime nowUtc) => !friend.IsOnline ? LastSeen(friend.LastLogOffUtc, nowUtc)
        : friend.IsPlaying && friend.RichActivity.Length > 0 ? friend.RichActivity
        : string.Join(" · ", new[] { Device(friend), friend.IsJoinable ? this["Friend_Joinable"] : "" }.Where(x => x.Length > 0));

    public string Status(BaseStatus status) => this[$"Status_{status}"];
    public string Steam(SteamState state) => Format($"Steam_{state.Status}", state.Detail);
    public string Guard(GuardChallenge challenge) => Format(challenge.Prompt == GuardPrompt.ApproveOnPhone ? "Guard_ApproveOnPhone"
        : $"Guard_{challenge.Prompt}{(challenge.PreviousCodeWrong ? "Wrong" : "")}", challenge.Email);

    public string Monitoring(MonitorSnapshot snapshot) => !snapshot.Running
        ? snapshot.Fault is { } fault ? Format("Monitor_Fault", Error(fault)) : this["Monitor_Stopped"]
        : Format($"Monitor_{snapshot.Activity}", snapshot.Activity == MonitorActivity.Leaving ? snapshot.LeavingApp : snapshot.CurrentApp);

    public string MonitoringNotification(MonitorSnapshot snapshot) => string.Join(" · ", new[]
    {
        this[snapshot.Visibility switch
        {
            VisibilityMode.Invisible => snapshot.AnnounceGameWhileInvisible && !snapshot.CurrentHidden
                ? "Notify_InvisibleAnnounced" : "Notify_Invisible",
            VisibilityMode.OnlineOnly => "Notify_OnlineOnly",
            VisibilityMode.LocalOnly => "Notify_LocalOnly",
            _ => snapshot.CurrentHidden ? "Notify_GameHidden" : "Notify_Public"
        }],
        Monitoring(snapshot)
    });

    /// <summary>Never shows raw exception text, which is usually English. Unknown errors keep their type for reports.</summary>
    public string Error(Exception error) => error switch
    {
        AppException known => this[$"Error_{known.Error}"],
        LoginException login => this[$"Login_{login.Failure}"],
        OperationCanceledException => this["Error_Cancelled"],
        TimeoutException => this["Error_Timeout"],
        HttpRequestException => this["Error_Network"],
        IOException or UnauthorizedAccessException => this["Error_File"],
        _ => Format("Error_Unexpected", error.GetType().Name)
    };
}
