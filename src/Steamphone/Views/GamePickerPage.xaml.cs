using Steamphone.ViewModels;
namespace Steamphone.Views;
public partial class GamePickerPage : ContentPage
{
    private readonly GamePickerViewModel viewModel;
    public GamePickerPage(GamePickerViewModel viewModel) { InitializeComponent(); BindingContext = this.viewModel = viewModel; }
    protected override void OnAppearing() { base.OnAppearing(); viewModel.Activate(); }
    protected override void OnDisappearing() { viewModel.Deactivate(); base.OnDisappearing(); }
    private async void OnScrolled(object? sender, ItemsViewScrolledEventArgs args) =>
        await viewModel.LoadArtworkAsync(args.FirstVisibleItemIndex, args.LastVisibleItemIndex);
}
