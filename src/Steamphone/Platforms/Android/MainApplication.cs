using Android.App;
using Android.Runtime;
using Steamphone.Services;

namespace Steamphone;

[Application]
public class MainApplication(nint handle, JniHandleOwnership ownership) : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp()
    {
        LanguageService.Apply();
        return MauiProgram.CreateMauiApp();
    }
}
