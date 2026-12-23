using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Controls;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.ViewModels;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private bool _applyingBooruEdit;
    private MainViewModel? _ratingModel;
    private readonly RatingPicker _toolbarRatings = new() { Name = "ToolbarRatings" };
    private readonly StackPanel _ratingSection = new() { Spacing = 6 };
    private readonly (GalleryAspectFilter Option, string Label, CheckBox Check)[] _aspectChoices =
    [
        (GalleryAspectFilter.Square, "Gallery_AspectSquare", new() { Name = "AspectSquare" }),
        (GalleryAspectFilter.Portrait, "Gallery_AspectPortrait", new() { Name = "AspectPortrait" }),
        (GalleryAspectFilter.Landscape, "Gallery_AspectLandscape", new() { Name = "AspectLandscape" })
    ];
    private readonly CheckBox _duplicateGrouping = new() { Name = "GroupDuplicates", MinHeight = 48 };
    private readonly CheckBox _popularFirst = new() { Name = "PopularFirst", MinHeight = 42, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _ratingsUnavailable = new() { TextWrapping = TextWrapping.Wrap };

    private void InitializeRatingPicker()
    {
        _toolbarRatings.SelectionChanged += OnRatingSelectionChanged;
        var text = LocalizationService.Instance;
        _ratingSection.Children.Add(new TextBlock
        {
            Text = text.Get("Booru_RatingLabel"), FontWeight = FontWeight.SemiBold
        });
        _ratingSection.Children.Add(_toolbarRatings);
        _ratingsUnavailable.Text = text.Get("Booru_RatingUnavailable");
        var aspectSection = new StackPanel { Spacing = 2 };
        aspectSection.Children.Add(new TextBlock
        {
            Text = text.Get("Gallery_Aspect"), FontWeight = FontWeight.SemiBold
        });
        foreach (var (aspect, label, check) in _aspectChoices)
        {
            check.Content = text.Get(label);
            check.MinHeight = 42;
            check.HorizontalAlignment = HorizontalAlignment.Stretch;
            check.IsCheckedChanged += (_, _) => OnAspectSelectionChanged(aspect, check.IsChecked == true);
            aspectSection.Children.Add(check);
        }

        var orderSection = new StackPanel { Spacing = 2 };
        orderSection.Children.Add(new TextBlock { Text = text.Get("Gallery_Order"), FontWeight = FontWeight.SemiBold });
        orderSection.Children.Add(_popularFirst);
        _popularFirst.IsCheckedChanged += async (_, _) =>
        {
            if (Gallery is not { } model || model.PopularFirst == (_popularFirst.IsChecked == true))
                return;
            ResetBooruScroll();
            await model.SetPopularFirstAsync(_popularFirst.IsChecked == true);
        };

        _duplicateGrouping.Content = text.Get("Copies_Group");
        _duplicateGrouping.IsCheckedChanged += (_, _) =>
        {
            if (Gallery is { } model && model.GroupDuplicates != (_duplicateGrouping.IsChecked == true))
            {
                ResetBooruScroll();
                model.SetGroupDuplicates(_duplicateGrouping.IsChecked == true);
            }
        };

        var filterContent = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new StackPanel
            {
                MinWidth = 192, MaxWidth = 245, Spacing = 12,
                // The duplicate grouping option was removed at Herys's request (13/12/2026).
                Children = { orderSection, aspectSection, _ratingSection, _ratingsUnavailable }
            }
        };
        var flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            Content = filterContent
        };
        flyout.Opening += (_, _) => filterContent.MaxHeight = Math.Max(120, Bounds.Height - 120);
        RatingButton.Flyout = flyout;
    }

    private void ObserveRatingModel(MainViewModel? model)
    {
        if (_ratingModel is not null)
            _ratingModel.PropertyChanged -= OnRatingModelChanged;
        _ratingModel = model;
        if (model is null)
            return;

        model.PropertyChanged += OnRatingModelChanged;
        SyncFilterPicker(model);
    }

    private void OnRatingModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is MainViewModel model &&
            e.PropertyName is nameof(MainViewModel.ActiveSite) or nameof(MainViewModel.AspectFilter) or nameof(MainViewModel.PopularFirst) or nameof(MainViewModel.GroupDuplicates))
            SyncFilterPicker(model);
    }

    private void SyncFilterPicker(MainViewModel model)
    {
        var site = model.ActiveSite;
        var available = ContentRatings.Available(site);
        var selected = ContentRatings.GetSelection(site);
        _toolbarRatings.SetState(available, selected, site.Engine == BooruEngine.Pixiv);
        _ratingSection.IsVisible = model.SupportsRatings;
        _ratingsUnavailable.IsVisible = !model.SupportsRatings;
        foreach (var (aspect, _, check) in _aspectChoices)
            check.IsChecked = (model.AspectFilter & aspect) != 0;
        _popularFirst.Content = LocalizationService.Instance.Get(site.Engine == BooruEngine.Pixiv ? "Gallery_PopularOnly" : "Gallery_PopularFirst");
        _popularFirst.IsChecked = model.PopularFirst;
        _duplicateGrouping.IsChecked = model.GroupDuplicates;
        RatingButton.Classes.Set("filtered", model.PopularFirst || model.GroupDuplicates || model.AspectFilter != GalleryAspectFilter.All ||
            (model.SupportsRatings && selected != available));
        RatingSummary.Text = RatingPicker.Summarize(site);
    }

    private void OnAspectSelectionChanged(GalleryAspectFilter aspect, bool enabled)
    {
        if (Gallery is not { IsFavoritesView: false } model)
            return;

        var selection = enabled ? model.AspectFilter | aspect : model.AspectFilter & ~aspect;
        if (model.AspectFilter != selection)
        {
            ResetBooruScroll();
            model.SetAspectFilter(selection);
        }
    }

    private async void OnBooruSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_applyingBooruEdit && Gallery is { IsInitializingBoorus: false } model &&
            e.AddedItems.OfType<BooruSite>().LastOrDefault() is { } site && site.Id != model.ActiveSite.Id)
            await SwitchBooruAsync(site);
    }

    private async Task SwitchBooruAsync(BooruSite site, string? query = null)
    {
        if (Gallery is not { } model)
            return;

        await SwitchTabAsync(false);
        ResetBooruScroll();
        await model.ActivateBooruAsync(site, query);
    }

    private void ResetBooruScroll()
    {
        ++_tabChange;
        _exploreAnchor = 0;
        DismissTagSuggestions();
        CancelThumbnailPrefetch();
        GalleryScroll.Offset = default;
    }

    private async void OnRatingSelectionChanged(ContentRatingFilter selection)
    {
        if (_applyingBooruEdit || Gallery is not { CanFilterRatings: true, IsFavoritesView: false } model)
            return;

        ResetBooruScroll();
        await model.SetRatingsAsync(selection);
    }

    private async void OnAddBooru(object? sender, RoutedEventArgs e) => await EditBooruAsync(null);

    private async void OnManageBooru(object? sender, RoutedEventArgs e)
    {
        if (Gallery is { CanConfigureBooru: true } model)
            await EditBooruAsync(model.ActiveSite);
    }

    // A favorite can belong to a site other than the selected one.
    private async void OnConnectPreviewSite(object? sender, RoutedEventArgs e)
    {
        if (Gallery is { CanConfigureBooru: true, SelectedPost: { } post } model &&
            model.Sites.FirstOrDefault(site => site.Id == post.SiteId) is { } site)
            await EditBooruAsync(site);
    }

    private async Task EditBooruAsync(BooruSite? original)
    {
        if (TopLevel.GetTopLevel(this) is not { } topLevel || Gallery is not { } model || _mobileBooruEditor is not null)
            return;

        var text = LocalizationService.Instance;
        var isDefault = original is not null && BooruSite.IsDefault(original.Id);
        var showCredentials = original is not null && (!string.IsNullOrEmpty(original.UserId) ||
            !string.IsNullOrEmpty(original.ApiKey) || original.Id == model.ActiveSite.Id && model.RequiresCredentials);
        var title = text.Get(original is null ? "Booru_Add" : "Booru_Settings");
        var owner = topLevel as Window;
        var screen = owner?.Screens.ScreenFromWindow(owner);
        var dialog = owner is null ? null : new Window
        {
            Title = title, Width = 470, CanResize = false,
            MaxHeight = screen is null ? 750 : Math.Clamp(screen.WorkingArea.Height / screen.Scaling - 60, 240, 750),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = ThemeVariant.Dark, Background = Brush.Parse("#20202C")
        };
        var fields = new StackPanel { Spacing = 11 };
        var content = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(22), RowSpacing = 12 };
        content.Children.Add(new ScrollViewer
        {
            Content = fields, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        if (dialog is not null)
            dialog.Content = content;
        fields.Children.Add(new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeight.SemiBold });

        var name = new TextBox { Name = "BooruNameInput", Text = original?.Name, MaxLength = 54, IsReadOnly = isDefault };
        var address = new TextBox { Name = "BooruAddressInput", Text = original?.BaseUri.AbsoluteUri,
            PlaceholderText = "exemplo.org", MaxLength = 300, IsReadOnly = isDefault };
        var kind = new ComboBox
        {
            Name = "BooruEngineInput", ItemsSource = new[] { text.Get("Booru_ApiAuto"), text.Get("Booru_Dapi"), "Danbooru" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        if (original is null)
        {
            var sources = BooruSite.Optional.Where(site => !model.Sites.Any(existing =>
                (BooruSite.KnownFor(existing.BaseUri)?.Id ?? existing.Id) == site.Id)).ToArray();
            if (sources.Length > 0)
            {
                var presets = new ComboBox
                {
                    Name = "BooruPresetInput", ItemsSource = sources, HorizontalAlignment = HorizontalAlignment.Stretch,
                    PlaceholderText = text.Get("Booru_PresetPlaceholder")
                };
                presets.SelectionChanged += (_, _) =>
                {
                    if (presets.SelectedItem is BooruSite chosen)
                        address.Text = chosen.BaseUri.Host;
                };
                AddField(fields, text.Get("Booru_CompatibleSources"), presets);
            }
        }
        AddField(fields, text.Get("Booru_Address"), address);
        AddField(fields, text.Get("Booru_NameOptional"), name);
        AutomationProperties.SetName(kind, text.Get("Booru_Engine"));
        var apiOptions = new Expander
        {
            Name = "BooruApiOptions", Content = kind, IsVisible = !isDefault,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };

        var rating = new RatingPicker { Name = "BooruRatingInput" };
        var ratingField = new StackPanel { Spacing = 4 };
        AddField(ratingField, text.Get("Booru_RatingHint"), rating);
        var nozomiNotice = new TextBlock
        {
            Name = "NozomiContentNotice", Text = text.Get("Booru_NozomiContentNotice"),
            Foreground = Brush.Parse("#F3CE83"), TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetLiveSetting(nozomiNotice, AutomationLiveSetting.Polite);
        fields.Children.Add(nozomiNotice);
        var availableRatings = ContentRatingFilter.None;
        Uri? ratingsAddress = null;
        var pixivSession = original?.PixivSessionToken;
        var detectedAddress = original?.BaseUri;
        var detection = original is null ? null : new BooruApiDetection(original.Engine, original.Id == model.ActiveSite.Id && model.RequiresCredentials);

        bool TryReadAddress(out Uri uri)
        {
            if (!BooruSite.TryParseBaseUri(address.Text ?? "", out uri))
                return false;
            if (original?.BaseUri != uri && BooruSite.KnownFor(uri) is { } preset && !BooruSite.IsDefault(preset.Id))
                uri = preset.BaseUri;
            return true;
        }

        BooruEngine? SelectedEngine()
        {
            if (TryReadAddress(out var uri) && BooruSite.KnownFor(uri) is { } preset && !BooruSite.IsDefault(preset.Id))
                return preset.Engine;
            return kind.SelectedIndex switch
            {
                1 => BooruEngine.Dapi,
                2 => BooruEngine.Danbooru,
                _ => detection?.Engine
            };
        }

        void UpdateRatings(BooruEngine? engine, Uri? uri)
        {
            if (engine is not { } known || uri is null)
            {
                ratingField.IsVisible = false;
                return;
            }
            var site = original is { } existing && existing.BaseUri == uri
                ? existing : BooruSite.KnownFor(uri) ?? new BooruSite("", uri, known);
            site = site with { Engine = known };
            if (known == BooruEngine.Pixiv)
                site = site with { PixivSessionToken = pixivSession };
            var available = ContentRatings.Available(site);
            var selected = ratingsAddress != uri || availableRatings == ContentRatingFilter.None
                ? ContentRatings.GetSelection(site)
                : rating.Selection == availableRatings ? available : rating.Selection & available;
            if (known == BooruEngine.Pixiv && pixivSession is null && selected == ContentRatingFilter.None &&
                (site.VisibleRatings == ContentRatingFilter.Explicit || rating.Selection == ContentRatingFilter.Explicit))
                selected = ContentRatingFilter.Safe;
            ratingsAddress = uri;
            availableRatings = available;
            rating.SetState(available, selected, known == BooruEngine.Pixiv);
            ratingField.IsVisible = available != ContentRatingFilter.None;
        }

        var identity = new TextBox { Name = "BooruUserInput", Text = original?.UserId, MaxLength = 100 };
        var key = new TextBox { Name = "BooruKeyInput", Text = original?.ApiKey, PasswordChar = '●', MaxLength = 300 };
        var credentials = new StackPanel { Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        var combined = new TextBox
        {
            Name = "BooruCombinedInput", PasswordChar = '●', MaxLength = 4900,
            PlaceholderText = "&api_key=…&user_id=…"
        };
        var combinedFields = new StackPanel();
        AddField(combinedFields, text.Get("Booru_CombinedCredentials"), combined);
        credentials.Children.Add(combinedFields);
        var userLabel = AddField(credentials, text.Get("Booru_UserId"), identity);
        AddField(credentials, text.Get("Booru_ApiKey"), key);
        if (!model.CanRememberBooruCredentials)
            credentials.Children.Add(new TextBlock { Text = text.Get("Booru_CredentialsSessionOnly"), TextWrapping = TextWrapping.Wrap });

        var getKey = new Button { Content = text.Get("Booru_GelbooruAccount") };
        getKey.Click += async (_, _) =>
        {
            if (!TryReadAddress(out var uri))
                return;
            var site = BooruSite.KnownFor(uri);
            if (site != BooruSite.Gelbooru && site != BooruSite.Rule34)
                return;
            try { await topLevel.Launcher.LaunchUriAsync(new Uri(site.BaseUri, "index.php?page=account&s=options")); }
            catch (Exception) { }
        };
        credentials.Children.Add(getKey);
        var authentication = new Expander
        {
            Name = "BooruAuthenticationOptions", Header = text.Get("Booru_Authentication"), Content = credentials, IsExpanded = showCredentials,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        authentication.Expanded += (_, _) => ResizeEditor();
        authentication.Collapsed += (_, _) => ResizeEditor();
        var pixivStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(pixivStatus, AutomationLiveSetting.Polite);
        var pixivLogin = new Button { Name = "PixivLoginButton", MinHeight = 44, Margin = new Thickness(0, 0, 8, 0) };
        var pixivDisconnect = new Button
        {
            Name = "PixivDisconnectButton", Content = text.Get("Pixiv_Disconnect"), MinHeight = 44
        };
        var pixivButtons = new WrapPanel { Children = { pixivLogin, pixivDisconnect } };
        var pixivAccount = new StackPanel { Spacing = 6, Children = { pixivStatus, pixivButtons } };
        var pixivSection = new StackPanel();
        AddField(pixivSection, text.Get("Pixiv_Account"), pixivAccount);
        fields.Children.Add(pixivSection);
        apiOptions.Expanded += (_, _) => ResizeEditor();
        apiOptions.Collapsed += (_, _) => ResizeEditor();
        fields.Children.Add(authentication);
        fields.Children.Add(apiOptions);
        fields.Children.Add(ratingField);

        var test = new Button { Name = "BooruTestButton", Content = text.Get("Booru_Test") };
        var status = new TextBlock { Name = "BooruEditorStatus", TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#E4C8F0") };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var credentialAddress = original?.BaseUri;
        kind.SelectionChanged += (_, _) => UpdateEngineFields();
        address.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty) return;
            status.Text = null;
            var hasAddress = TryReadAddress(out var uri);
            if (hasAddress)
                ClearPreviousCredentials(uri);
            if (detectedAddress != uri)
            {
                detectedAddress = hasAddress ? uri : null;
                detection = hasAddress && original?.BaseUri == uri
                    ? new BooruApiDetection(original.Engine, original.Id == model.ActiveSite.Id && model.RequiresCredentials) : null;
            }
            UpdateEngineFields();
        };
        UpdateEngineFields();

        void UpdateEngineFields()
        {
            var configured = SelectedEngine();
            var isGallery = configured is BooruEngine.Nozomi or BooruEngine.Hitomi or BooruEngine.Pixiv or BooruEngine.Nhentai;
            var isNhentai = configured == BooruEngine.Nhentai;
            var hasAddress = TryReadAddress(out var uri);
            var preset = hasAddress ? BooruSite.KnownFor(uri) : null;
            var isRule34 = preset == BooruSite.Rule34;
            var notice = configured switch
            {
                BooruEngine.Nozomi => "Booru_NozomiContentNotice",
                BooruEngine.Hitomi => "Booru_HitomiContentNotice",
                BooruEngine.Pixiv => "Booru_PixivNotice",
                BooruEngine.Nhentai => "Booru_NhentaiContentNotice",
                _ when isRule34 => "Booru_Rule34Notice",
                _ when preset?.VisibleRatings == ContentRatingFilter.Safe => "Booru_OptionalAdultNotice",
                _ => null
            };
            nozomiNotice.IsVisible = notice is not null;
            nozomiNotice.Text = notice is null ? null : text.Get(notice);
            apiOptions.IsVisible = !isDefault && !isGallery && preset is null;
            authentication.IsVisible = (!isGallery || isNhentai) && configured != BooruEngine.Moebooru;
            pixivSection.IsVisible = configured == BooruEngine.Pixiv;
            UpdatePixivStatus();
            if (isRule34 && string.IsNullOrWhiteSpace(key.Text))
                authentication.IsExpanded = true;
            test.IsVisible = !isGallery || isNhentai;
            userLabel.IsVisible = identity.IsVisible = !isNhentai;
            if (isNhentai)
            {
                identity.Text = null;
                combined.Text = null;
            }
            var engineLabel = configured switch
            {
                BooruEngine.Dapi => "DAPI",
                BooruEngine.Danbooru => "Danbooru",
                _ => text.Get("Booru_ApiAuto")
            };
            apiOptions.Header = text.Get("Booru_Engine") + " · " + engineLabel;
            userLabel.Text = text.Get(configured switch
            {
                BooruEngine.Dapi => "Booru_UserId",
                BooruEngine.Danbooru or BooruEngine.E621 => "Booru_Login",
                _ => "Booru_UserOrId"
            });
            AutomationProperties.SetName(identity, userLabel.Text);
            combinedFields.IsVisible = configured is null or BooruEngine.Dapi;
            getKey.IsVisible = isRule34 || preset == BooruSite.Gelbooru;
            getKey.Content = text.Get(isRule34 ? "Booru_Rule34Account" : "Booru_GelbooruAccount");
            UpdateRatings(configured, hasAddress ? uri : null);
            ResizeEditor();
        }

        void ResizeEditor()
        {
            if (dialog is not null)
            {
                var height = ratingField.IsVisible ? 570 : 430;
                if (authentication.IsVisible && authentication.IsExpanded)
                    height += 210;
                if (SelectedEngine() == BooruEngine.Pixiv)
                    height += 102;
                if (apiOptions.IsVisible && apiOptions.IsExpanded)
                    height += 56;
                dialog.Height = Math.Min(height, dialog.MaxHeight);
            }
        }

        bool ClearPreviousCredentials(Uri uri)
        {
            var addressChanged = credentialAddress is not null && credentialAddress != uri;
            credentialAddress = uri;
            if (!addressChanged || (pixivSession is null && string.IsNullOrWhiteSpace(identity.Text) && string.IsNullOrWhiteSpace(key.Text) &&
                string.IsNullOrWhiteSpace(combined.Text)))
                return false;

            pixivSession = null;
            identity.Text = null;
            key.Text = null;
            combined.Text = null;
            status.Text = text.Get("Booru_AddressChanged");
            return true;
        }

        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var remove = new Button { Name = "BooruRemoveButton", Content = text.Get("Booru_Remove"), IsVisible = original is not null && !isDefault };
        var cancel = new Button { Content = text.Get("Booru_Cancel"), IsCancel = true };
        var save = new Button { Name = "BooruSaveButton", Content = text.Get("Booru_Save"), IsDefault = true,
            Background = Brush.Parse("#76509A"), Foreground = Brushes.White };
        buttons.Children.Add(remove);
        buttons.Children.Add(test);
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        foreach (var button in buttons.Children.OfType<Button>())
        {
            button.Margin = new Thickness(3);
            button.MinHeight = 44;
        }
        var footer = new StackPanel { Spacing = 8, Children = { status, buttons } };
        Grid.SetRow(footer, 1);
        content.Children.Add(footer);

        async Task<BooruSite?> EditedSiteAsync(CancellationToken token)
        {
            if (!TryReadAddress(out var uri))
            {
                status.Text = text.Get("Booru_InvalidSite");
                return null;
            }
            var preset = BooruSite.KnownFor(uri);
            if (model.Sites.FirstOrDefault(item => item.Id != original?.Id &&
                (BooruSite.KnownFor(item.BaseUri)?.Id ?? item.Id) == (preset?.Id ?? uri.AbsoluteUri)) is { } existing)
            {
                status.Text = string.Format(text.CurrentLanguage, text.Get("Booru_Duplicate"), existing.Name);
                return null;
            }
            if (ClearPreviousCredentials(uri))
                return null;
            if (SelectedEngine() is null)
            {
                status.Text = text.Get("Booru_ApiDetecting");
                detectedAddress = uri;
                try
                {
                    detection = await model.DetectBooruApiAsync(uri, token);
                    token.ThrowIfCancellationRequested();
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    status.Text = text.Get("Booru_ApiUnavailable");
                    apiOptions.IsExpanded = true;
                    return null;
                }
                UpdateEngineFields();
            }
            if (SelectedEngine() is not { } engine)
            {
                status.Text = text.Get("Booru_ApiUnknown");
                apiOptions.IsExpanded = true;
                return null;
            }
            if (engine is BooruEngine.Nozomi or BooruEngine.Hitomi or BooruEngine.Pixiv or BooruEngine.Nhentai)
            {
                var gallery = engine switch
                {
                    BooruEngine.Hitomi => BooruSite.Hitomi,
                    BooruEngine.Pixiv => BooruSite.Pixiv,
                    BooruEngine.Nhentai => BooruSite.Nhentai,
                    _ => BooruSite.Nozomi
                };
                var galleryName = name.Text?.Trim();
                var namedGallery = string.IsNullOrEmpty(galleryName) ? gallery : gallery with { Name = galleryName };
                return engine switch
                {
                    BooruEngine.Pixiv => namedGallery with
                    {
                        PixivSessionToken = pixivSession,
                        VisibleRatings = rating.Selection == availableRatings ? null : rating.Selection
                    },
                    BooruEngine.Nhentai => namedGallery with { ApiKey = string.IsNullOrWhiteSpace(key.Text) ? null : key.Text.Trim() },
                    _ => namedGallery
                };
            }
            if (!string.IsNullOrWhiteSpace(combined.Text))
            {
                if (engine != BooruEngine.Dapi)
                {
                    status.Text = text.Get("Booru_UseSeparateCredentials");
                    combined.Text = null;
                    authentication.IsExpanded = true;
                    identity.Focus();
                    return null;
                }
                if (!DapiCredentials.TryParse(combined.Text, out var importedId, out var importedKey))
                {
                    status.Text = text.Get("Booru_InvalidCombinedCredentials");
                    combined.Focus();
                    return null;
                }
                identity.Text = importedId;
                key.Text = importedKey;
                combined.Text = null;
            }
            var userId = engine == BooruEngine.Moebooru ? null : identity.Text?.Trim();
            var apiKey = engine == BooruEngine.Moebooru ? null : key.Text?.Trim();
            if (string.IsNullOrEmpty(userId) != string.IsNullOrEmpty(apiKey))
            {
                status.Text = text.Get("Booru_BothCredentials");
                authentication.IsExpanded = true;
                return null;
            }
            var siteName = name.Text?.Trim();
            if (string.IsNullOrEmpty(siteName))
                siteName = preset?.Name ?? uri.IdnHost[..Math.Min(uri.IdnHost.Length, 54)];
            return new BooruSite(siteName, uri, engine,
                string.IsNullOrEmpty(userId) ? null : userId, string.IsNullOrEmpty(apiKey) ? null : apiKey)
            {
                VisibleRatings = rating.Selection
            };
        }

        using var lifetime = new CancellationTokenSource();
        pixivLogin.Click += async (_, _) =>
        {
            if (App.SignInToPixiv is not { } signIn || !pixivLogin.IsEnabled)
                return;
            fields.IsEnabled = save.IsEnabled = remove.IsEnabled = false;
            try
            {
                status.Text = null;
                var session = await signIn(dialog ?? topLevel);
                if (lifetime.IsCancellationRequested || !PixivSession.IsValid(session))
                    return;
                pixivStatus.Text = text.Get("Pixiv_CheckingLogin");
                if (!await model.CheckPixivSessionAsync(session!, lifetime.Token))
                {
                    status.Text = text.Get("Pixiv_LoginRequired");
                    return;
                }
                pixivSession = session;
                status.Text = text.Get("Pixiv_SaveLogin");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception) { status.Text = text.Get("Pixiv_LoginFailed"); }
            finally
            {
                fields.IsEnabled = save.IsEnabled = remove.IsEnabled = true;
                UpdateEngineFields();
            }
        };
        pixivDisconnect.Click += (_, _) =>
        {
            pixivSession = null;
            status.Text = text.Get("Pixiv_SaveLogout");
            UpdateEngineFields();
        };

        void UpdatePixivStatus()
        {
            pixivStatus.Text = text.Get(pixivSession is null ? "Pixiv_Guest" : "Pixiv_Connected");
            pixivLogin.Content = text.Get(pixivSession is null ? "Pixiv_Login" : "Pixiv_SwitchAccount");
            pixivLogin.IsVisible = App.SignInToPixiv is not null;
            pixivDisconnect.IsVisible = pixivSession is not null;
        }

        var mobileResult = new TaskCompletionSource<BooruEdit?>();
        void CloseEditor(BooruEdit? result = null)
        {
            lifetime.Cancel();
            if (dialog is not null)
                dialog.Close(result);
            else
                mobileResult.TrySetResult(result);
        }
        if (dialog is not null)
            dialog.Closed += (_, _) => lifetime.Cancel();
        remove.Click += (_, _) => CloseEditor(new BooruEdit(null, true));
        cancel.Click += (_, _) => CloseEditor();
        save.Click += async (_, _) => await RunEditorActionAsync(shouldSave: true);
        test.Click += async (_, _) => await RunEditorActionAsync(shouldSave: false);

        async Task RunEditorActionAsync(bool shouldSave)
        {
            if (!save.IsEnabled)
                return;
            fields.IsEnabled = save.IsEnabled = test.IsEnabled = remove.IsEnabled = false;
            status.Text = null;
            BooruSite? site = null;
            try
            {
                var willDetect = SelectedEngine() is null;
                site = await EditedSiteAsync(lifetime.Token);
                if (site is null)
                    return;
                if (shouldSave)
                {
                    CloseEditor(new BooruEdit(site, false));
                    return;
                }
                if (willDetect && detection is { RequiresCredentials: true } && site.ApiKey is null)
                    throw new BooruAuthenticationException();
                status.Text = text.Get("Booru_Testing");
                await model.TestBooruAsync(site, lifetime.Token);
                status.Text = text.Get("Booru_TestOk");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (BooruAuthenticationException)
            {
                authentication.IsExpanded = true;
                status.Text = string.Format(text.CurrentLanguage, text.Get("Booru_SignInRequired"), site?.Name);
            }
            catch (Exception) { status.Text = text.Get("Booru_TestFailed"); }
            finally { fields.IsEnabled = save.IsEnabled = test.IsEnabled = remove.IsEnabled = true; }
        }

        var result = dialog is not null
            ? await dialog.ShowDialog<BooruEdit?>(owner!)
            : await ShowMobileBooruEditorAsync(content, mobileResult, lifetime);
        if (result is null)
            return;
        await SwitchTabAsync(false);
        ResetBooruScroll();
        Task applying;
        _applyingBooruEdit = true;
        try
        {
            applying = result.Remove && original is not null
                ? model.RemoveBooruAsync(original.Id)
                : model.SaveBooruAsync(result.Site!, original?.Id);
        }
        finally { _applyingBooruEdit = false; }
        await applying;
    }

    private static TextBlock AddField(StackPanel fields, string label, Control control)
    {
        var title = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold };
        AutomationProperties.SetName(control, label);
        fields.Children.Add(new StackPanel { Spacing = 4, Children = { title, control } });
        return title;
    }

    private sealed record BooruEdit(BooruSite? Site, bool Remove);
}
