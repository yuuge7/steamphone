using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Steamphone.Core;
using Steamphone.Services;

namespace Steamphone.ViewModels;

public partial class LoginViewModel : BaseViewModel
{
    private readonly SteamConnection steam;
    private readonly SteamGuardBroker guard;
    private readonly IMonitoringController monitoring;
    private readonly ICredentialStore credentials;
    private readonly AppNavigator navigator;
    private readonly IDeviceServices device;
    private GuardChallenge? challenge;
    private string? savedUsername;
    private bool hasState;
    private CancellationTokenSource? cancellation;
    [ObservableProperty] private string username = "";
    [ObservableProperty] private string password = "";
    [ObservableProperty] private string guardCode = "";
    [ObservableProperty] private string guardMessage = "";
    [ObservableProperty] private bool needsCode;
    [ObservableProperty] private bool hasGuardChallenge;
    [ObservableProperty] private bool hasSavedAccount;
    [ObservableProperty] private bool preferGuardCode;
    [ObservableProperty] private string connectionMessage = "";

    public LoginViewModel(SteamConnection steam, SteamGuardBroker guard, IMonitoringController monitoring,
        ICredentialStore credentials, AppNavigator navigator, IDeviceServices device)
    {
        this.steam = steam; this.guard = guard; this.monitoring = monitoring;
        this.credentials = credentials; this.navigator = navigator; this.device = device;
        guard.Changed += value => MainThread.BeginInvokeOnMainThread(() =>
        {
            challenge = value;
            HasGuardChallenge = value is not null;
            NeedsCode = value?.RequiresCode == true;
            GuardCode = "";
            UpdateText();
        });
        steam.Changed += _ => MainThread.BeginInvokeOnMainThread(() => { hasState = true; UpdateText(); });
    }

    private void UpdateText()
    {
        GuardMessage = challenge is null ? "" : Text.Guard(challenge);
        ConnectionMessage = hasState ? Text.Steam(steam.State) : Text["Login_Private"];
    }

    /// <summary>After a logout, the old account name must not stay in the form or on other pages.</summary>
    public void ForgetAccount()
    {
        Username = Password = GuardCode = Error = "";
        savedUsername = null;
        hasState = false;
        UpdateText();
    }

    public override async Task RefreshAsync()
    {
        UpdateText();
        var saved = await credentials.ReadAsync();
        HasSavedAccount = saved is not null;
        if (saved is null) return;
        // This also runs when the app returns to the front. Keep a name that the user is typing.
        if (Username.Length == 0 || Username == savedUsername) Username = saved.Username;
        savedUsername = saved.Username;
    }

    [RelayCommand]
    private Task LoginAsync() => PerformAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrEmpty(Password))
            throw new AppException(AppError.CredentialsRequired);
        if (!device.HasInternet) throw new LoginException(LoginFailure.NoInternet);
        cancellation = new CancellationTokenSource();
        guard.PreferCode = PreferGuardCode;
        try
        {
            await monitoring.StartAsync();
            await steam.LoginAsync(Username, Password, cancellation.Token);
            await navigator.ShowMainAsync();
        }
        // Losing the internet connection also makes monitoring cancel the login.
        catch (LoginException ex) when (!device.HasInternet && !cancellation.IsCancellationRequested &&
            ex.Failure is LoginFailure.SteamUnreachable or LoginFailure.TimedOut or LoginFailure.Cancelled)
        { throw new LoginException(LoginFailure.NoInternet, ex); }
        finally
        {
            Password = "";
            cancellation.Dispose();
            cancellation = null;
        }
    });

    [RelayCommand]
    private Task ResumeAsync() => PerformAsync(async () =>
    {
        if (await credentials.ReadAsync() is null) throw new AppException(AppError.SessionUnavailable);
        steam.RetryConnection();
        await monitoring.StartAsync();
        await navigator.ShowMainAsync();
    });

    [RelayCommand] private void SubmitGuard() { if (!string.IsNullOrWhiteSpace(GuardCode)) guard.Submit(GuardCode); }
    [RelayCommand] private void Cancel() { cancellation?.Cancel(); guard.Cancel(); }
    [RelayCommand] private Task ConfigureAsync() => PerformAsync(navigator.ShowMainAsync);
}
