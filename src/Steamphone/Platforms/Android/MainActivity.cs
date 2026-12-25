using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Content;
using Android.Service.QuickSettings;
using Steamphone.Core;
using Steamphone.Services;

namespace Steamphone;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation |
    ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
// Long-pressing the Quick Settings tile opens the app.
[IntentFilter([TileService.ActionQsTilePreferences], Categories = [Intent.CategoryDefault])]
public class MainActivity : MauiAppCompatActivity
{
    private const int BackupRequest = 17041;
    // Android can recreate this activity while the file picker is open, and then the new one receives the result.
    private static TaskCompletionSource<global::Android.Net.Uri?>? pendingDocument;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // Android recreates the activity when the phone's language changes.
        LanguageService.Apply();
        base.OnCreate(savedInstanceState);
        if (Microsoft.Maui.Controls.Application.Current is { } app) app.RequestedThemeChanged += OnThemeChanged;
        ApplySystemBars();
    }

    private void OnThemeChanged(object? sender, Microsoft.Maui.Controls.AppThemeChangedEventArgs args) => ApplySystemBars();
    private void ApplySystemBars()
    {
        if (Window is not { } window) return;
        var controller = AndroidX.Core.View.WindowCompat.GetInsetsController(window, window.DecorView);
        if (controller is null) return;
        var light = Microsoft.Maui.Controls.Application.Current?.RequestedTheme != Microsoft.Maui.ApplicationModel.AppTheme.Dark;
        controller.AppearanceLightStatusBars = light;
        controller.AppearanceLightNavigationBars = light;
    }

    protected override void OnDestroy()
    {
        if (Microsoft.Maui.Controls.Application.Current is { } app) app.RequestedThemeChanged -= OnThemeChanged;
        if (IsFinishing) CompleteDocument(null); // No activity is left to receive a result.
        base.OnDestroy();
    }

    public Task<global::Android.Net.Uri?> ChooseBackupDocumentAsync(Intent intent)
    {
        if (pendingDocument is not null) throw new AppException(AppError.FilePickerOpen);
        var completion = new TaskCompletionSource<global::Android.Net.Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingDocument = completion;
        try
        {
#pragma warning disable CS0618 // MAUI's MainActivity owns this request code and forwards all other results to base.
            StartActivityForResult(intent, BackupRequest);
#pragma warning restore CS0618
        }
        catch { pendingDocument = null; throw; }
        return completion.Task;
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == BackupRequest) CompleteDocument(resultCode == Result.Ok ? data?.Data : null);
    }

    private static void CompleteDocument(global::Android.Net.Uri? document)
    {
        var completion = pendingDocument;
        pendingDocument = null;
        completion?.TrySetResult(document);
    }
}
