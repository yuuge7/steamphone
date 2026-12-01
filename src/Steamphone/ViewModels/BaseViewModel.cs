using CommunityToolkit.Mvvm.ComponentModel;
using Steamphone.Core.Localization;

namespace Steamphone.ViewModels;

public abstract partial class BaseViewModel : ObservableObject
{
    protected static AppText Text => AppText.Current;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string error = "";
    public bool HasError => !string.IsNullOrEmpty(Error);
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    protected async Task PerformAsync(Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        Error = "";
        try { await action(); }
        catch (Exception ex) { ShowError(ex); }
        finally { IsBusy = false; }
    }
    public void ShowError(Exception ex)
    {
        System.Diagnostics.Debug.WriteLine(ex);
        Error = Text.Error(ex);
    }
    public virtual Task RefreshAsync() => Task.CompletedTask;
}
