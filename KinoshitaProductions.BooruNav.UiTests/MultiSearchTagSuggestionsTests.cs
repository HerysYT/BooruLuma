using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;

namespace KinoshitaProductions.BooruNav.UiTests;

public sealed class MultiSearchTagSuggestionsTests
{
    [AvaloniaFact]
    public async Task Completing_tag_suggestion_only_replaces_active_part_and_preserves_other_parts()
    {
        using var tagHandler = new TagHandler();
        using var tagHttp = new HttpClient(tagHandler, disposeHandler: false);
        var tagClient = new BooruTagClient(tagHttp);
        // Pre-populate cache so suggestions open immediately without waiting on network debounce.
        await tagClient.SuggestAsync(BooruSite.Safebooru, "cham", CancellationToken.None);
        await tagClient.SuggestAsync(BooruSite.Safebooru, "land", CancellationToken.None);

        using var nozomi = new NozomiClient();
        var model = new MainViewModel(nozomi, LocalizationService.Instance,
            remote: new RemoteBooruClient(tagHttp), tags: tagClient);
        var view = new MainView { DataContext = model, TagClient = tagClient };
        var window = new Window { Width = 900, Height = 620, Content = view };
        window.Show();
        try
        {
            var search = view.FindControl<TextBox>("SearchBox").ShouldNotBeNull();
            var popup = view.FindControl<Popup>("TagPopup").ShouldNotBeNull();
            Dispatcher.UIThread.RunJobs();
            search.Focus().ShouldBeTrue();

            // Completing second part after comma preserves the first part.
            search.Text = "cham22, cham";
            search.CaretIndex = search.Text.Length;
            Dispatcher.UIThread.RunJobs();
            await WaitForAsync(() => popup.IsOpen);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            search.Text.ShouldBe("cham22, chamchami ");
            model.Query.ShouldBe("cham22, chamchami ");
            popup.IsOpen.ShouldBeFalse();

            // Completing first part before comma preserves the comma and second part.
            search.Text = "land, cham22";
            search.CaretIndex = 4;
            Dispatcher.UIThread.RunJobs();
            await WaitForAsync(() => popup.IsOpen);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            search.Text.ShouldBe("landscape, cham22");
            search.CaretIndex.ShouldBe(9);
            popup.IsOpen.ShouldBeFalse();

            // Completing second part after spaced pipe preserves the pipe and first part.
            search.Text = "cham22 | land";
            search.CaretIndex = search.Text.Length;
            Dispatcher.UIThread.RunJobs();
            await WaitForAsync(() => popup.IsOpen);
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            search.Text.ShouldBe("cham22 | landscape ");
            popup.IsOpen.ShouldBeFalse();
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15, timeout.Token);
        }
    }

    private sealed class TagHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var typed = Uri.UnescapeDataString(request.RequestUri!.Query.Split("q=")[1]);
            var all = new[] { ("chamchami", 420), ("landscape", 10039), ("landing", 293) };
            var json = "[" + string.Join(',', all.Where(tag => tag.Item1.StartsWith(typed, StringComparison.Ordinal))
                .Select(tag => $$"""{"label":"{{tag.Item1}} ({{tag.Item2}})","value":"{{tag.Item1}}"}""")) + "]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
