using Steamphone.Core;
using Steamphone.Core.Localization;

namespace Steamphone.Services;

public sealed class MonitoringWorker(AppDatabase database, PlaytimeTracker tracker, SteamConnection steam,
    IDeviceServices device, MonitorState state)
{
    private readonly SemaphoreSlim runGate = new(1, 1);

    private static void Signal(SemaphoreSlim pulse)
    {
        try { pulse.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { } // An already-dispatched device event may outlive unsubscription.
    }

    /// <summary>Android may recreate the service before an old run's cleanup ends, so runs wait for each other.</summary>
    public async Task RunAsync(Action<string> notify, CancellationToken cancellation)
    {
        try { await runGate.WaitAsync(cancellation); }
        catch (OperationCanceledException) { return; }
        try { await RunOnceAsync(notify, cancellation); }
        finally { runGate.Release(); }
    }

    private async Task RunOnceAsync(Action<string> notify, CancellationToken cancellation)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var trackingPulse = new SemaphoreSlim(0, 1);
        var reconnector = new SteamReconnector(steam,
            async () => (await database.GetSettingsAsync()).Visibility != VisibilityMode.LocalOnly && device.HasInternet,
            seconds => state.Update(x => x with { RetrySeconds = seconds }));
        void ConfigurationChanged()
        {
            Signal(trackingPulse);
            reconnector.Refresh();
        }
        // Shows a new connection state in the notification at once, even while the screen is off.
        void SteamChanged(SteamState _) => Signal(trackingPulse);
        steam.Changed += SteamChanged;
        database.ConfigurationChanged += ConfigurationChanged;
        device.EnvironmentChanged += ConfigurationChanged;
        try
        {
            var settings = await database.GetSettingsAsync();
            state.Update(x => x.Started(settings));
            steam.SetPresence(PresenceRequest.For(null, settings));
            await database.RecoverSessionsAsync();
            var tracking = TrackAsync(notify, trackingPulse, run.Token);
            var reconnecting = reconnector.RunAsync(run.Token);
            var finished = await Task.WhenAny(tracking, reconnecting);
            await run.CancelAsync();
            try { await Task.WhenAll(tracking, reconnecting); }
            catch (OperationCanceledException) when (!finished.IsFaulted) { }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { state.Update(x => x with { Fault = ex }); }
        finally
        {
            steam.Changed -= SteamChanged;
            database.ConfigurationChanged -= ConfigurationChanged;
            device.EnvironmentChanged -= ConfigurationChanged;
            try { await tracker.StopAsync(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            try { await steam.DisconnectAsync(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally { state.Update(x => x.Stopped()); }
        }
    }

    private async Task TrackAsync(Action<string> notify, SemaphoreSlim pulse, CancellationToken token)
    {
        long revision = -1;
        var settings = new AppSettings();
        var mappings = new Dictionary<string, AppMapping>(StringComparer.Ordinal);
        var exitDelay = new GameExitDelay();
        while (!token.IsCancellationRequested)
        {
            var currentRevision = database.ConfigurationRevision;
            if (currentRevision != revision)
            {
                settings = await database.GetSettingsAsync();
                mappings = (await database.GetMappingsAsync()).Where(x => x.Enabled).ToDictionary(x => x.PackageName);
                revision = currentRevision;
            }
            var hasAccess = device.HasUsageAccess;
            var interactive = device.IsInteractive;
            var package = hasAccess && interactive ? device.GetForegroundPackage() : null;
            var mapping = package is not null ? mappings.GetValueOrDefault(package) : null;
            // Playtime follows the app in front. Only Steam presence can use the exit delay.
            await tracker.ObserveAsync(mapping);
            var shown = exitDelay.Observe(mapping, hasAccess && interactive, settings, mappings);
            steam.SetPresence(PresenceRequest.For(shown.Game, settings));
            var leaving = shown.Remaining is not null &&
                steam.State is { Phase: ConnectionPhase.Connected, PlayingBlocked: false, PlayingSessionPending: false }
                ? shown.Game : null;
            state.Update(x => x with
            {
                Activity = !hasAccess ? MonitorActivity.NeedsUsageAccess : !interactive ? MonitorActivity.Locked
                    : mapping is not null ? MonitorActivity.Playing
                    : leaving is not null ? MonitorActivity.Leaving : MonitorActivity.Waiting,
                CurrentApp = mapping?.DisplayName, LeavingApp = leaving?.DisplayName,
                GameAppId = (uint)((mapping ?? leaving)?.SteamAppId ?? 0), CurrentHidden = mapping?.HideOnSteam == true,
                UsageAccess = hasAccess, Visibility = settings.Visibility,
                AnnounceGameWhileInvisible = settings.AnnounceGameWhileInvisible,
                KeepConnectionWhenLocked = settings.KeepConnectionWhenLocked
            });
            // The service skips unchanged text. It also uses these calls to renew the optional wake lock.
            notify(AppText.Current.MonitoringNotification(state.Snapshot, steam.State));
            // Android can still report a locked phone when it announces an unlock. Keep checking while the screen is on.
            var wait = TimeSpan.FromSeconds(device.IsScreenOn ? settings.PollSeconds : 30);
            if (shown.Remaining is { } remaining && remaining < wait) wait = remaining + TimeSpan.FromMilliseconds(20);
            await pulse.WaitAsync(wait, token);
        }
    }
}
