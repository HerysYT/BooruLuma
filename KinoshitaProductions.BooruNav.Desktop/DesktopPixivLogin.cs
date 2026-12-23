using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using Microsoft.Web.WebView2.Core;

namespace KinoshitaProductions.BooruNav.Desktop;

internal sealed class DesktopPixivLogin : NativeControlHost
{
    private CoreWebView2Controller? _controller;
    private bool _closed;
    private readonly Action<string> _status;
    private readonly Action<bool> _ready;

    private DesktopPixivLogin(Action<string> status, Action<bool> ready)
    {
        _status = status;
        _ready = ready;
    }

    public static async Task<string?> ShowAsync(TopLevel owner)
    {
        if (owner is not Window window || !OperatingSystem.IsWindows())
            return null;
        var text = LocalizationService.Instance;
        var status = new TextBlock { Text = text.Get("Pixiv_LoginHint"), TextWrapping = TextWrapping.Wrap };
        var connect = new Button { Content = text.Get("Pixiv_Connect"), IsEnabled = false, MinHeight = 44 };
        var cancel = new Button { Content = text.Get("Booru_Cancel"), MinHeight = 44 };
        var browser = new DesktopPixivLogin(message => status.Text = message, ready => connect.IsEnabled = ready);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, connect }
        };
        var footer = new StackPanel { Spacing = 8, Margin = new Thickness(12), Children = { status, buttons } };
        var content = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        Grid.SetRow(footer, 1);
        content.Children.Add(browser);
        content.Children.Add(footer);
        var dialog = new Window
        {
            Title = text.Get("Pixiv_Login"), Width = 720, Height = 780, MinWidth = 360, MinHeight = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content,
            MaxHeight = window.Screens.ScreenFromWindow(window)?.WorkingArea.Height / window.RenderScaling ?? 900
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => browser.CloseBrowser();
        connect.Click += async (_, _) =>
        {
            connect.IsEnabled = false;
            try
            {
                var session = await browser.ReadSessionAsync();
                if (browser._closed) return;
                if (session is null)
                    status.Text = text.Get("Pixiv_LoginRequired");
                else
                    dialog.Close(session);
            }
            catch (Exception)
            {
                if (!browser._closed) status.Text = text.Get("Pixiv_LoginFailed");
            }
            finally
            {
                if (!browser._closed) connect.IsEnabled = browser._controller is not null;
            }
        };
        try { return await dialog.ShowDialog<string?>(window); }
        finally { browser.CloseBrowser(); }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var native = base.CreateNativeControlCore(parent);
        _ = InitializeAsync(native.Handle);
        return native;
    }

    private async Task InitializeAsync(IntPtr handle)
    {
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "PixivLogin"));
            if (_closed) return;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "Login" + Guid.NewGuid().ToString("N");
            options.IsInPrivateModeEnabled = true;
            var controller = await environment.CreateCoreWebView2ControllerAsync(handle, options);
            if (_closed)
            {
                controller.Close();
                return;
            }
            _controller = controller;
            var web = controller.CoreWebView2;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = false;
            web.Profile.IsPasswordAutosaveEnabled = false;
            web.Profile.IsGeneralAutofillEnabled = false;
            web.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var address) || !PixivSession.IsNavigationAllowed(address))
                    args.Cancel = true;
            };
            web.NavigationCompleted += (_, args) =>
            {
                if (!_closed && !args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    _status(LocalizationService.Instance.Get("Pixiv_LoginFailed"));
            };
            web.NewWindowRequested += (_, args) => args.Handled = true;
            web.DownloadStarting += (_, args) => args.Cancel = true;
            web.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            web.ServerCertificateErrorDetected += (_, args) => args.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            web.ProcessFailed += (_, _) =>
            {
                if (_closed) return;
                _ready(false);
                _status(LocalizationService.Instance.Get("Pixiv_LoginFailed"));
            };
            UpdateBounds();
            controller.IsVisible = true;
            web.Navigate(PixivSession.LoginUri.AbsoluteUri);
            _ready(true);
        }
        catch (Exception)
        {
            if (!_closed)
            {
                _ready(false);
                _status(LocalizationService.Instance.Get("Pixiv_WebViewUnavailable"));
            }
        }
    }

    private async Task<string?> ReadSessionAsync()
    {
        var web = _controller?.CoreWebView2;
        if (web is null) return null;
        var cookies = await web.CookieManager.GetCookiesAsync(BooruSite.Pixiv.BaseUri.AbsoluteUri);
        if (_closed) return null;
        var cookie = cookies.FirstOrDefault(item => item.Name == PixivSession.CookieName && item.IsSecure &&
            item.Domain.TrimStart('.') is "pixiv.net" or "www.pixiv.net");
        return cookie is null ? null : PixivSession.ExtractCookie(cookie.Name + "=" + cookie.Value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty) UpdateBounds();
    }

    private void UpdateBounds()
    {
        if (_controller is null || _closed) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        _controller.Bounds = new System.Drawing.Rectangle(0, 0,
            Math.Max(1, (int)Math.Round(Bounds.Width * scale)), Math.Max(1, (int)Math.Round(Bounds.Height * scale)));
        _controller.NotifyParentWindowPositionChanged();
    }

    private void CloseBrowser()
    {
        if (_closed) return;
        _closed = true;
        _controller?.Close();
        _controller = null;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        CloseBrowser();
        base.DestroyNativeControlCore(control);
    }
}
