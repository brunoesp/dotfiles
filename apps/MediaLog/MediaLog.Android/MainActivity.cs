using Android.App;
using Android.Content.PM;
using Avalonia;
using Avalonia.Android;

namespace MediaLog.Android;

[Activity(
    Label = "MediaLog",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    private static global::Android.Net.Wifi.WifiManager.MulticastLock? _multicastLock;

    protected override void OnCreate(global::Android.OS.Bundle? savedInstanceState)
    {
        // Name shown to other devices for Wi-Fi sync, e.g. "Google Pixel 8".
        var model = global::Android.OS.Build.Model ?? "Android phone";
        var maker = global::Android.OS.Build.Manufacturer ?? "";
        MediaLog.App.DeviceName = model.StartsWith(maker, System.StringComparison.OrdinalIgnoreCase) || maker.Length == 0
            ? model
            : $"{char.ToUpperInvariant(maker[0])}{maker[1..]} {model}";

        // Wi-Fi sync finds other devices by UDP broadcast, which Android filters out without this lock.
        if (_multicastLock is null && GetSystemService(WifiService) is global::Android.Net.Wifi.WifiManager wifi)
        {
            _multicastLock = wifi.CreateMulticastLock("MediaLog sync");
            _multicastLock.SetReferenceCounted(false);
            _multicastLock.Acquire();
        }
        base.OnCreate(savedInstanceState);
    }
}
