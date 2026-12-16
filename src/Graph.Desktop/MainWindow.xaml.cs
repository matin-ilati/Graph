using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace Graph.Desktop;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private GraphBridge? _bridge;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var dark = 1;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Graph",
            "WebView2");

        var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
        await WebView.EnsureCoreWebView2Async(env);

        WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        WebView.CoreWebView2.Settings.IsStatusBarEnabled = false;

        var wwwroot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
        WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "graph.local",
            wwwroot,
            CoreWebView2HostResourceAccessKind.Allow);

        _bridge = new GraphBridge(WebView, this);
        WebView.CoreWebView2.WebMessageReceived += (_, args) =>
        {
            _ = _bridge.HandleWebMessageAsync(args.WebMessageAsJson);
        };

        await _bridge.InitializeAsync();
        WebView.CoreWebView2.Navigate("https://graph.local/index.html");
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_bridge is null || !_bridge.CurrentSettings.PushToTalkEnabled)
            return;

        if (e.Key.ToString().Equals(_bridge.CurrentSettings.PushToTalkKey, StringComparison.OrdinalIgnoreCase))
            _bridge.SetPushToTalkPressed(true);
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_bridge is null || !_bridge.CurrentSettings.PushToTalkEnabled)
            return;

        if (e.Key.ToString().Equals(_bridge.CurrentSettings.PushToTalkKey, StringComparison.OrdinalIgnoreCase))
            _bridge.SetPushToTalkPressed(false);
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_bridge is not null)
        {
            await _bridge.DisposeAsync();
            _bridge = null;
        }
    }
}
