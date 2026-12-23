using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public sealed class PopularAndRelatedTests
{
    [AvaloniaTheory]
    [InlineData(320)]
    [InlineData(1100)]
    public async Task Popular_first_and_related_tags_reach_the_search(int width)
    {
        using var transport = new Transport();
        using var http = new HttpClient(transport);
        using var nozomi = new NozomiClient();
        var model = new MainViewModel(nozomi, LocalizationService.Instance, remote: new RemoteBooruClient(http), tags: new BooruTagClient(http));
        await model.SearchAsync();
        var view = new MainView { DataContext = model };
        view.Classes.Set("mobile", width < 600);
        var window = new Window { Width = width, Height = 700, Content = view };
        window.Show();
        try
        {
            var filter = view.FindControl<Button>("RatingButton").ShouldNotBeNull();
            var popular = ((Control)filter.Flyout.ShouldBeOfType<Flyout>().Content!).GetLogicalDescendants().OfType<CheckBox>()
                .Single(check => check.Name == "PopularFirst");
            popular.IsChecked = true;
            await Until(() => transport.Searches.Count == 2 && !model.IsLoading);
            transport.Searches[^1].ShouldContain("sort:score");
            filter.Classes.ShouldContain("filtered");

            model.ShowPreview(model.Rows[0].Tiles[0].Post);
            Dispatcher.UIThread.RunJobs();
            Click(view.FindControl<Button>("PostTagsButton")!);
            var panel = view.FindControl<Control>("RelatedTagsPanel").ShouldNotBeNull();
            panel.IsEffectivelyVisible.ShouldBeFalse();
            Click(Chip("PreviewTags", "ganyu"));
            await Until(() => panel.IsEffectivelyVisible);
            window.UpdateLayout();
            var related = Chip("RelatedTags", "goat_horns");
            var corner = related.TranslatePoint(new Point(related.Bounds.Width, related.Bounds.Height), window).ShouldNotBeNull();
            corner.X.ShouldBeLessThanOrEqualTo(width);
            corner.Y.ShouldBeLessThanOrEqualTo(700);
            view.FindControl<ScrollViewer>("PreviewTagScroll")!.Bounds.Height.ShouldBeGreaterThan(80);
            // "landscape" is already on the post.
            view.FindControl<ItemsControl>("RelatedTags")!.Items.Count.ShouldBe(1);

            Click(related);
            related.DataContext.ShouldBeOfType<PostTagViewModel>().Mode.ShouldBe(PostTagFilterMode.Include);
            Click(view.FindControl<Button>("ApplyPostTagsButton")!);
            await Until(() => transport.Searches.Count == 3 && !model.IsLoading);
            model.Query.ShouldBe("ganyu goat_horns");
            panel.IsVisible.ShouldBeFalse();

            Button Chip(string list, string name) => view.FindControl<ItemsControl>(list)!.GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is PostTagViewModel tag && tag.Name == name);
        }
        finally { window.Close(); }
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Until(Func<bool> done)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!done())
        {
            await Task.Delay(10, deadline.Token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class Transport : HttpMessageHandler
    {
        public List<string> Searches { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
            string body;
            if (path.Contains("related_tag", StringComparison.Ordinal))
                body = """{"related_tags":[{"tag":{"name":"landscape","category":0},"cosine_similarity":0.9},{"tag":{"name":"goat_horns","category":0},"cosine_similarity":0.4}]}""";
            else if (path.Contains("s=post", StringComparison.Ordinal))
            {
                Searches.Add(path);
                body = """[{"id":1,"file_url":"/1.jpg","tags":"ganyu landscape","width":4,"height":3}]""";
            }
            else
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
