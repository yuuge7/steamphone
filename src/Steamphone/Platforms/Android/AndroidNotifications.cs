using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Steamphone.Core;
using Steamphone.Core.Localization;

namespace Steamphone.Platforms.Android;

/// <summary>All of the app's notifications, with one channel for each purpose.</summary>
public static class AndroidNotifications
{
    public const int MonitoringId = 401;
    private const int RestartReminderId = 402;
    private const int FriendAlertId = 403;
    private const string MonitoringChannel = "steam_presence";
    private const string ReminderChannel = "restart_reminder";
    private const string FriendChannel = "friend_alerts";

    private static NotificationManager Manager(Context context) =>
        (NotificationManager)context.GetSystemService(Context.NotificationService)!;

    // Creating an existing channel only updates its name and description. The user's own choices stay.
    private static NotificationCompat.Builder Create(Context context, string channel, string key, NotificationImportance importance)
    {
        Manager(context).CreateNotificationChannel(new NotificationChannel(channel, AppText.Current[$"Channel_{key}"], importance)
        { Description = AppText.Current[$"Channel_{key}Detail"] });
        var builder = new NotificationCompat.Builder(context, channel);
        builder.SetSmallIcon(Resource.Drawable.presence_notification);
        return builder;
    }

    private static PendingIntent OpenApp(Context context) => PendingIntent.GetActivity(context, 0,
        new Intent(context, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop | ActivityFlags.ClearTop),
        PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;

    public static Notification Monitoring(Context context, string text)
    {
        var stop = new Intent(context, typeof(PresenceService)).SetAction(PresenceService.StopAction);
        var pendingStop = PendingIntent.GetService(context, 1, stop, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = Create(context, MonitoringChannel, "Monitoring", NotificationImportance.Low);
        builder.SetContentTitle("Steamphone");
        builder.SetContentText(text);
        builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(text));
        builder.SetContentIntent(OpenApp(context));
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetVisibility(NotificationCompat.VisibilityPrivate);
        builder.AddAction(0, AppText.Current["Notify_Stop"], pendingStop);
        return builder.Build()!;
    }

    public static void UpdateMonitoring(Context context, string text) =>
        Manager(context).Notify(MonitoringId, Monitoring(context, text));

    public static void CancelMonitoring(Context context) => Manager(context).Cancel(MonitoringId);

    public static void ShowRestartReminder(Context context)
    {
        // Tapping a notification allows its action to start a foreground service.
        var resume = PendingIntent.GetForegroundService(context, 2, new Intent(context, typeof(PresenceService)),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        using var builder = Create(context, ReminderChannel, "Reminder", NotificationImportance.Default);
        builder.SetContentTitle(AppText.Current["Reminder_Title"]);
        builder.SetContentText(AppText.Current["Reminder_Text"]);
        builder.SetContentIntent(OpenApp(context));
        builder.SetAutoCancel(true);
        builder.SetVisibility(NotificationCompat.VisibilityPrivate);
        builder.AddAction(0, AppText.Current["Reminder_Resume"], resume);
        Manager(context).Notify(RestartReminderId, builder.Build()!);
    }

    public static void CancelRestartReminder(Context context) => Manager(context).Cancel(RestartReminderId);

    public static void ShowFriendAlert(Context context, FriendAlertMessage alert)
    {
        var text = AppText.Current;
        using var generic = Create(context, FriendChannel, "Friends", NotificationImportance.Default);
        generic.SetContentTitle("Steamphone");
        generic.SetContentText(text["Alert_Hidden"]);
        using var builder = Create(context, FriendChannel, "Friends", NotificationImportance.Default);
        builder.SetContentTitle(text.FriendName(alert.FriendName));
        builder.SetContentText(alert.Game is null ? text["Alert_Playing"] : text.Format("Alert_PlayingGame", alert.Game));
        builder.SetContentIntent(OpenApp(context));
        builder.SetAutoCancel(true);
        builder.SetVisibility(alert.ShowNamesOnLockScreen ? NotificationCompat.VisibilityPublic : NotificationCompat.VisibilityPrivate);
        builder.SetPublicVersion(generic.Build());
        Manager(context).Notify(FriendTag(alert.FriendId), FriendAlertId, builder.Build()!);
    }

    public static void CancelFriendAlerts(Context context)
    {
        var manager = Manager(context);
        foreach (var item in manager.GetActiveNotifications() ?? [])
            if (item.Id == FriendAlertId) manager.Cancel(item.Tag, item.Id);
    }

    private static string FriendTag(ulong friend) => $"friend-{friend}";
}
