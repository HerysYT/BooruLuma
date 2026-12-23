using System;
using System.Threading.Tasks;
using Android.App;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;

namespace KinoshitaProductions.BooruNav.Android;

internal sealed class PixivLoginDialog : Dialog
{
    private static readonly Uri Pixiv = BooruSite.Pixiv.BaseUri;
    private readonly TaskCompletionSource<string?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebView _browser;
    private readonly TextView _hint;
    private readonly LocalizationService _text = LocalizationService.Instance;
    private string? _session;

    public PixivLoginDialog(Activity owner) : base(owner)
    {
        SetTitle(_text.Get("Pixiv_Login"));
        SetCanceledOnTouchOutside(false);
        var density = owner.Resources?.DisplayMetrics?.Density ?? 1f;
        var spacing = (int)(16 * density);
        _hint = new TextView(owner) { Text = _text.Get("Pixiv_LoginHint") };
        _hint.SetPadding(spacing, spacing, spacing, spacing);

        _browser = new WebView(owner);
        var settings = _browser.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.AllowFileAccess = false;
        settings.AllowContentAccess = false;
        settings.JavaScriptCanOpenWindowsAutomatically = false;
        settings.MixedContentMode = MixedContentHandling.NeverAllow;
        _browser.SetWebViewClient(new PixivWebClient());

        var controls = new LinearLayout(owner) { Orientation = Orientation.Horizontal };
        var cancel = new Button(owner) { Text = _text.Get("Booru_Cancel") };
        var connect = new Button(owner) { Text = _text.Get("Pixiv_Connect") };
        cancel.Click += (_, _) => Dismiss();
        connect.Click += (_, _) => Connect();
        controls.AddView(cancel, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
        controls.AddView(connect, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));

        var content = new LinearLayout(owner) { Orientation = Orientation.Vertical };
        content.AddView(_hint);
        content.AddView(_browser, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        content.AddView(controls);
        SetContentView(content);
        DismissEvent += (_, _) =>
        {
            _browser.StopLoading();
            content.RemoveView(_browser);
            _browser.Destroy();
            _browser.Dispose();
            // This is the app's WebView cookie store. The user's browser keeps its own session.
            CookieManager.Instance?.RemoveAllCookies(null);
            _result.TrySetResult(_session);
        };
    }

    public Task<string?> OpenAsync()
    {
        var cookies = CookieManager.Instance ?? throw new InvalidOperationException();
        cookies.SetAcceptCookie(true);
        cookies.SetAcceptThirdPartyCookies(_browser, false);
        Show();
        Window?.SetLayout(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent);
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
        cookies.RemoveAllCookies(new CookieResetCallback(() =>
        {
            if (IsShowing)
                _browser.LoadUrl(PixivSession.LoginUri.AbsoluteUri);
        }));
        return _result.Task;
    }

    private void Connect()
    {
        var loggedIn = Uri.TryCreate(_browser.Url, UriKind.Absolute, out var address) &&
            PixivSession.IsNavigationAllowed(address) && address.IdnHost == Pixiv.IdnHost;
        var session = loggedIn
            ? PixivSession.ExtractCookie(CookieManager.Instance?.GetCookie(Pixiv.AbsoluteUri))
            : null;
        if (session is null)
        {
            _hint.Text = _text.Get("Pixiv_LoginRequired");
            return;
        }

        _session = session;
        Dismiss();
    }

    private sealed class CookieResetCallback(Action onComplete) : Java.Lang.Object, IValueCallback
    {
        public void OnReceiveValue(Java.Lang.Object? value) => onComplete();
    }

    private sealed class PixivWebClient : WebViewClient
    {
        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request) =>
            request?.IsForMainFrame == true && !Allowed(request.Url?.ToString());

        public override void OnPageStarted(WebView? view, string? url, global::Android.Graphics.Bitmap? favicon)
        {
            if (!Allowed(url))
                view?.StopLoading();
        }

        private static bool Allowed(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var address) && PixivSession.IsNavigationAllowed(address);
    }
}
