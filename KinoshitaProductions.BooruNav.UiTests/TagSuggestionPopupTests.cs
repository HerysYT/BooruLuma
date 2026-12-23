using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public class TagSuggestionPopupTests
{
    // The short windows leave the space that remains above a phone keyboard.
    [AvaloniaTheory]
    [InlineData(1200, 800, false)]
    [InlineData(390, 760, true)]
    [InlineData(390, 330, true)]
    public void Suggestions_open_below_the_field_and_fit_the_screen(double width, double height, bool mobile)
    {
        using var client = new NozomiClient();
        var view = new MainView { DataContext = new MainViewModel(client, LocalizationService.Instance) };
        if (mobile)
            view.Classes.Add("mobile");
        var window = new Window { Width = width, Height = height, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var search = view.FindControl<TextBox>("SearchBox").ShouldNotBeNull();
            var list = view.FindControl<ListBox>("TagSuggestions").ShouldNotBeNull();
            search.Focus();
            var tags = Enumerable.Range(0, 12).Select(index => new TagSuggestion("hatsune_miku_" + index, 100 - index)).ToArray();
            typeof(MainView).GetMethod("PresentTagSuggestions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(view, [tags]);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            view.FindControl<Popup>("TagPopup").ShouldNotBeNull().IsOpen.ShouldBeTrue();
            var fieldBottom = search.TranslatePoint(new Point(0, search.Bounds.Height), window).ShouldNotBeNull().Y;
            var listTop = list.TranslatePoint(default, window).ShouldNotBeNull().Y;
            list.Bounds.Height.ShouldBeGreaterThan(60);
            listTop.ShouldBeGreaterThanOrEqualTo(fieldBottom);
            (listTop + list.Bounds.Height).ShouldBeLessThanOrEqualTo(height);
        }
        finally
        {
            window.Close();
        }
    }
}
