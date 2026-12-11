using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using TrackFerry.CoreBridge.Data;
using TrackFerry.CoreBridge.Models;
using TrackFerry.Desktop.Services;

namespace TrackFerry.Desktop.Pages;

public sealed partial class LibraryPage : Page
{
    private readonly AppServices _services = AppServices.Instance;
    private string _mode = "wall";
    private IReadOnlyList<TrackItem> _wallFavTracks = Array.Empty<TrackItem>();
    private IReadOnlyList<TrackItem> _wallAllTracks = Array.Empty<TrackItem>();
    private IReadOnlyList<AlbumItem> _wallAlbums = Array.Empty<AlbumItem>();
    private List<TrackItem> _wallRandomPicks = new();
    private readonly ObservableCollection<AlbumItem> _pagedAlbums = new();
    private readonly ObservableCollection<ArtistItem> _pagedArtists = new();
    private JsonElement? _albumCursor;
    private JsonElement? _artistCursor;
    private int _albumRequest;
    private int _artistRequest;
    private bool _albumsLoading;
    private bool _artistsLoading;

    public LibraryPage()
    {
        InitializeComponent();
        TrackTable.CommentsRequested += OnCommentsRequested;
        FeaturedAlbumWall.AlbumClicked += (_, album) => Frame.Navigate(typeof(AlbumDetailPage), album);
        Loaded += (_, _) =>
        {
            _services.ThemeManager.ThemeChanged -= OnThemeChanged;
            _services.ThemeManager.ThemeChanged += OnThemeChanged;
            _services.CoreRepository.LibraryChanged -= OnLibraryChanged;
            _services.CoreRepository.LibraryChanged += OnLibraryChanged;
        };
        Unloaded += (_, _) =>
        {
            _services.ThemeManager.ThemeChanged -= OnThemeChanged;
            _services.CoreRepository.LibraryChanged -= OnLibraryChanged;
        };
    }

    /// <summary>后台同步拿到新东西：原地换数据，不再盖加载层，不打断正在看的人。</summary>
    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                switch (_mode)
                {
                    case "wall": await RenderWallFrontAsync(); break;
                    case "albums": await LoadAlbumsPageAsync(reset: true); break;
                    case "artists": await LoadArtistsPageAsync(reset: true); break;
                    case "playlists": PlaylistsGridView.ItemsSource = await _services.ActiveRepository.GetPlaylistsAsync(); break;
                    case "tracks": await BindLibraryTracksAsync(); break;
                }
            }
            catch { }
        });
    }

    private void OnThemeChanged(object? sender, Design.ThemePreset preset)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            SyncSubTabButtons(_mode);
            if (_mode == "wall") await RenderWallFrontAsync();
        });
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var param = e.Parameter as string;
        _mode = string.IsNullOrWhiteSpace(param) || param == "library" ? "wall" : param;
        await LoadModeAsync(_mode);
    }

    private void SyncSubTabButtons(string mode)
    {
        var p = _services.ThemeManager.CurrentPalette;
        void StyleTab(Button btn, bool active)
        {
            btn.Foreground = new SolidColorBrush(active ? p.Ink : p.Ink3);
            btn.FontWeight = active ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
            btn.BorderBrush = new SolidColorBrush(active ? p.Stone : Microsoft.UI.Colors.Transparent);
            btn.BorderThickness = new Thickness(0, 0, 0, 2);
        }

        StyleTab(TabWallBtn, mode == "wall");
        StyleTab(TabAllBtn, mode == "tracks");
        StyleTab(TabAlbumsBtn, mode == "albums");
        StyleTab(TabArtistsBtn, mode == "artists");
        StyleTab(TabPlaylistsBtn, mode == "playlists");
        StyleTab(TabFavoritesBtn, mode == "favorites");
        StyleTab(TabMissingBtn, mode == "missing");
    }

    private async Task LoadModeAsync(string mode)
    {
        _mode = mode;
        SyncSubTabButtons(mode);

        LoadingRing.IsActive = true;
        LoadingPanel.Visibility = Visibility.Visible;
        var hint = _services.MainWindow?.FirstSyncHint();
        LoadingHintText.Text = hint ?? string.Empty;
        LoadingHintText.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;

        WallFrontScroll.Visibility = Visibility.Collapsed;
        TrackTable.Visibility = Visibility.Collapsed;
        AlbumsGridView.Visibility = Visibility.Collapsed;
        ArtistsGridView.Visibility = Visibility.Collapsed;
        PlaylistsGridView.Visibility = Visibility.Collapsed;
        MissingScrollView.Visibility = Visibility.Collapsed;

        try
        {
            switch (mode)
            {
                case "wall":
                    PageHeading.Text = "曲库";
                    PageSubHeading.Text = "悬停唱片墙定格浏览，点击直达专辑；汇总本地与全曲库货架";
                    await RenderWallFrontAsync();
                    WallFrontScroll.Visibility = Visibility.Visible;
                    break;

                case "favorites":
                    PageHeading.Text = "我的收藏";
                    PageSubHeading.Text = "汇总本地收藏与启用曲库的收藏，跨库自动去重";
                    var favs = await _services.ActiveRepository.GetFavoriteTracksAsync();
                    TrackTable.BindTracks(favs);
                    TrackTable.Visibility = Visibility.Visible;
                    break;

                case "albums":
                    PageHeading.Text = "专辑";
                    PageSubHeading.Text = "高解析母带与无损专辑视图";
                    await LoadAlbumsPageAsync(reset: true);
                    AlbumsGridView.Visibility = Visibility.Visible;
                    break;

                case "artists":
                    PageHeading.Text = "歌手";
                    PageSubHeading.Text = "音乐人与乐团档案";
                    await LoadArtistsPageAsync(reset: true);
                    ArtistsGridView.Visibility = Visibility.Visible;
                    break;

                case "playlists":
                    PageHeading.Text = "歌单";
                    PageSubHeading.Text = "支持跨端共享进度与随机排除";
                    PlaylistsGridView.ItemsSource = await _services.ActiveRepository.GetPlaylistsAsync();
                    PlaylistsGridView.Visibility = Visibility.Visible;
                    break;

                case "missing":
                    PageHeading.Text = "缺歌清单";
                    PageSubHeading.Text = "记录小爱点歌或本机检索未命中的曲目，可一键经 Subsonic 转存到曲库";
                    await RenderMissingTracksAsync();
                    MissingScrollView.Visibility = Visibility.Visible;
                    break;

                default:
                    PageHeading.Text = "全部曲库";
                    PageSubHeading.Text = "点击列头排序 · 支持多选、右键菜单与直接渡往音箱";
                    await BindLibraryTracksAsync();
                    TrackTable.Visibility = Visibility.Visible;
                    break;
            }
        }
        finally
        {
            LoadingRing.IsActive = false;
            LoadingPanel.Visibility = Visibility.Collapsed;
        }
    }

    private async Task BindLibraryTracksAsync()
    {
        if (_services.ActiveRepository is CoreMusicRepository core)
            await TrackTable.BindPagedTracksAsync(core);
        else
            TrackTable.BindTracks(await _services.ActiveRepository.GetLibraryTracksAsync());
    }

    private async Task RenderWallFrontAsync()
    {
        var p = _services.ThemeManager.CurrentPalette;
        var repository = _services.ActiveRepository;
        var preview = repository is CoreMusicRepository core ? await core.GetLibraryPreviewAsync() :
            (await repository.GetLibraryTracksAsync(), 0, await repository.GetAlbumsAsync(), 0, await repository.GetArtistsAsync());
        var (allTracks, _, albums, _, artists) = preview;
        var favs = await _services.ActiveRepository.GetFavoriteTracksAsync();
        var playlists = await _services.ActiveRepository.GetPlaylistsAsync();

        _wallAlbums = albums;
        _wallAllTracks = allTracks;
        _wallFavTracks = favs;
        FeaturedAlbumWall.SetAlbums(albums, shuffle: false);
        RenderWallRandomPicks();

        WallFavCountText.Text = favs.Count.ToString();
        WallFavPreviewLeft.Children.Clear();
        WallFavPreviewRight.Children.Clear();
        var previewTracks = favs.Count > 0 ? favs.Take(6).ToList() : allTracks.Take(6).ToList();
        for (var i = 0; i < previewTracks.Count; i++)
        {
            var card = BuildDesktopTrackCard(previewTracks[i], previewTracks, i, i);
            if (i < 3) WallFavPreviewLeft.Children.Add(card);
            else WallFavPreviewRight.Children.Add(card);
        }

        WallPlaylistCountText.Text = playlists.Count.ToString();
        WallPlaylistsRail.Children.Clear();
        for (var i = 0; i < playlists.Count; i++)
        {
            var pl = playlists[i];
            var card = new StackPanel { Width = 156, Spacing = 6 };
            card.Children.Add(new Border
            {
                Width = 156,
                Height = 156,
                CornerRadius = new CornerRadius(14),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Child = new Image { Source = BrandAssets.CoverFor(pl.CoverUri, pl.Name, i), Stretch = Stretch.UniformToFill }
            });
            card.Children.Add(new TextBlock { Text = pl.Name, FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Ink), TextTrimming = TextTrimming.CharacterEllipsis });
            card.Children.Add(new TextBlock { Text = $"{pl.DisplayTrackCount} 首", FontSize = 11.5, Foreground = new SolidColorBrush(p.Ink3) });

            var btn = new Button
            {
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = card
            };
            btn.Click += (_, _) => Frame.Navigate(typeof(PlaylistDetailPage), pl);
            WallPlaylistsRail.Children.Add(btn);
        }

        WallArtistsRail.Children.Clear();
        for (var i = 0; i < artists.Count; i++)
        {
            var art = artists[i];
            var card = new StackPanel { Width = 116, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center };
            card.Children.Add(new Border
            {
                Width = 104,
                Height = 104,
                CornerRadius = new CornerRadius(52),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Image { Source = BrandAssets.CoverFor(art.AvatarUri, art.Name, i + 2), Stretch = Stretch.UniformToFill }
            });
            card.Children.Add(new TextBlock { Text = art.Name, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Ink), HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });

            var btn = new Button
            {
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = card
            };
            btn.Click += (_, _) => Frame.Navigate(typeof(ArtistDetailPage), art);
            WallArtistsRail.Children.Add(btn);
        }
    }

    private void RenderWallRandomPicks()
    {
        _wallRandomPicks = _wallAllTracks.OrderBy(_ => Random.Shared.Next()).Take(6).ToList();
        WallRandomPicksLeft.Children.Clear();
        WallRandomPicksRight.Children.Clear();

        for (var i = 0; i < _wallRandomPicks.Count; i++)
        {
            var card = BuildDesktopTrackCard(_wallRandomPicks[i], _wallRandomPicks, i, i + 3);
            if (i < 3) WallRandomPicksLeft.Children.Add(card);
            else WallRandomPicksRight.Children.Add(card);
        }
    }

    private Border BuildDesktopTrackCard(TrackItem t, IReadOnlyList<TrackItem> list, int idx, int coverSeed)
    {
        var p = _services.ThemeManager.CurrentPalette;
        var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 9, 12, 9) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        grid.Children.Add(new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(10),
            BorderBrush = new SolidColorBrush(p.Line),
            BorderThickness = new Thickness(1),
            Child = new Image { Source = BrandAssets.CoverFor(t.CoverUri, t.AlbumTitle ?? t.Title, coverSeed), Stretch = Stretch.UniformToFill }
        });

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        info.Children.Add(new TextBlock { Text = t.Title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Ink), TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock { Text = $"{t.ArtistName} · {t.AlbumTitle}", FontSize = 12, Foreground = new SolidColorBrush(p.Ink2), TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var rightMeta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 2 };
        rightMeta.Children.Add(new TextBlock { Text = TrackItem.FormatTime(t.Duration), FontSize = 12, Foreground = new SolidColorBrush(p.Ink2), HorizontalAlignment = HorizontalAlignment.Right });
        rightMeta.Children.Add(new TextBlock { Text = t.AudioSpecLabel, FontSize = 10.5, Foreground = new SolidColorBrush(p.Ink3), HorizontalAlignment = HorizontalAlignment.Right });
        Grid.SetColumn(rightMeta, 2);
        grid.Children.Add(rightMeta);

        var card = new Border
        {
            CornerRadius = new CornerRadius(13),
            Background = new SolidColorBrush(p.Elevated),
            BorderBrush = new SolidColorBrush(p.Line),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        card.PointerEntered += (_, _) => card.BorderBrush = new SolidColorBrush(p.Stone);
        card.PointerExited += (_, _) => card.BorderBrush = new SolidColorBrush(p.Line);
        card.Tapped += async (_, _) => await _services.PlaybackStore.PlayQueueAsync(list, idx);
        return card;
    }

    private void OnWallRedrawClick(object sender, RoutedEventArgs e)
    {
        FeaturedAlbumWall.SetAlbums(_wallAlbums, shuffle: true);
        RenderWallRandomPicks();
    }

    private void OnWallRedrawPicksClick(object sender, RoutedEventArgs e) => RenderWallRandomPicks();

    private async void OnWallPlayRandomPicksClick(object sender, RoutedEventArgs e)
    {
        if (_wallRandomPicks.Count > 0)
        {
            await _services.PlaybackStore.PlayQueueAsync(_wallRandomPicks, 0);
        }
    }

    private void OnWallCreatePlaylistClick(object sender, RoutedEventArgs e)
        => _services.MainWindow?.OpenNewPlaylistSheet("local");

    private async void OnWallPlayFavsClick(object sender, RoutedEventArgs e)
    {
        if (_wallFavTracks.Count > 0)
        {
            await _services.PlaybackStore.PlayQueueAsync(_wallFavTracks, 0);
        }
    }

    private async void OnWallJumpTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            await LoadModeAsync(tag);
        }
    }

    private async Task RenderMissingTracksAsync()
    {
        var items = await _services.ApiClient.GetMissingTracksAsync();
        MissingListStack.Children.Clear();
        var palette = _services.ThemeManager.CurrentPalette;

        if (items.Count == 0)
        {
            MissingListStack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(18),
                Background = (Brush)Application.Current.Resources["TfPanelBrush"],
                BorderBrush = (Brush)Application.Current.Resources["TfLineBrush"],
                BorderThickness = new Thickness(1),
                Padding = new Thickness(20),
                Child = new TextBlock { Text = "当前没有缺歌记录，你的曲库非常完整。", Foreground = new SolidColorBrush(palette.Ink2) }
            });
            return;
        }

        foreach (var item in items)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(18),
                Background = (Brush)Application.Current.Resources["TfPanelBrush"],
                BorderBrush = (Brush)Application.Current.Resources["TfLineBrush"],
                BorderThickness = new Thickness(1),
                Padding = new Thickness(18, 12, 18, 12)
            };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel { Spacing = 3 };
            info.Children.Add(new TextBlock { Text = $"{item.Title} — {item.Artist}", FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            info.Children.Add(new TextBlock { Text = $"由 {item.RequestedBy} 点过 {item.RequestCount} 次 · {item.Reason}", FontSize = 12, Foreground = new SolidColorBrush(palette.Ink2) });

            var acquireBtn = new Button
            {
                Content = "转存到曲库",
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 6, 14, 6),
                VerticalAlignment = VerticalAlignment.Center
            };
            acquireBtn.Click += async (_, _) =>
            {
                var res = await _services.ApiClient.AcquireTrackToLibraryAsync(item.Title, item.Artist);
                PageSubHeading.Text = res.Message;
                await RenderMissingTracksAsync();
            };
            Grid.SetColumn(acquireBtn, 1);

            grid.Children.Add(info);
            grid.Children.Add(acquireBtn);
            card.Child = grid;
            MissingListStack.Children.Add(card);
        }
    }

    private async void OnSubTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is string tag)
        {
            await LoadModeAsync(tag);
        }
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e) => TrackTable.SetFilter(LocalFilterBox.Text);

    private async void OnPlayAllClick(object sender, RoutedEventArgs e)
    {
        if (_mode != "favorites" && _services.ActiveRepository is CoreMusicRepository core)
        {
            await _services.PlaybackStore.PlayLibraryAsync(core);
            return;
        }
        var tracks = _mode == "favorites"
            ? await _services.ActiveRepository.GetFavoriteTracksAsync()
            : await _services.ActiveRepository.GetLibraryTracksAsync();
        if (tracks.Count > 0)
        {
            await _services.PlaybackStore.PlayQueueAsync(tracks, 0);
        }
    }

    private void OnAlbumGridContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not AlbumItem album) return;
        if (_mode == "albums" && _albumCursor is not null && args.ItemIndex >= _pagedAlbums.Count - 12)
            _ = LoadAlbumsPageAsync(reset: false);
        if (args.ItemContainer?.ContentTemplateRoot is DependencyObject root)
        {
            var img = FindDescendant<Image>(root, "LibAlbumCover");
            if (img is not null) img.Source = BrandAssets.CoverFor(album.CoverUri, album.Title, args.ItemIndex);
        }
    }

    private void OnArtistGridContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not ArtistItem artist) return;
        if (_mode == "artists" && _artistCursor is not null && args.ItemIndex >= _pagedArtists.Count - 12)
            _ = LoadArtistsPageAsync(reset: false);
        if (args.ItemContainer?.ContentTemplateRoot is DependencyObject root)
        {
            var img = FindDescendant<Image>(root, "LibArtistAvatar");
            if (img is not null) img.Source = BrandAssets.CoverFor(artist.AvatarUri, artist.Name, args.ItemIndex);
        }
    }

    private async Task LoadAlbumsPageAsync(bool reset)
    {
        if (_services.ActiveRepository is not CoreMusicRepository core)
        {
            _albumCursor = null;
            AlbumsGridView.ItemsSource = await _services.ActiveRepository.GetAlbumsAsync();
            return;
        }
        if (!reset && (_albumsLoading || _albumCursor is null)) return;
        var request = ++_albumRequest;
        _albumsLoading = true;
        try
        {
            var page = await core.GetAlbumsPageAsync(reset ? null : _albumCursor, 60);
            if (request != _albumRequest || _mode != "albums") return;
            if (page.Reset)
            {
                await LoadAlbumsPageAsync(reset: true);
                return;
            }
            if (reset) _pagedAlbums.Clear();
            _albumCursor = page.Next;
            AlbumsGridView.ItemsSource = _pagedAlbums;
            foreach (var row in page.Rows) _pagedAlbums.Add(row);
        }
        catch (IOException) { }
        finally { if (request == _albumRequest) _albumsLoading = false; }
    }

    private async Task LoadArtistsPageAsync(bool reset)
    {
        if (_services.ActiveRepository is not CoreMusicRepository core)
        {
            _artistCursor = null;
            ArtistsGridView.ItemsSource = await _services.ActiveRepository.GetArtistsAsync();
            return;
        }
        if (!reset && (_artistsLoading || _artistCursor is null)) return;
        var request = ++_artistRequest;
        _artistsLoading = true;
        try
        {
            var page = await core.GetArtistsPageAsync(reset ? null : _artistCursor, 60);
            if (request != _artistRequest || _mode != "artists") return;
            if (page.Reset)
            {
                await LoadArtistsPageAsync(reset: true);
                return;
            }
            if (reset) _pagedArtists.Clear();
            _artistCursor = page.Next;
            ArtistsGridView.ItemsSource = _pagedArtists;
            foreach (var row in page.Rows) _pagedArtists.Add(row);
        }
        catch (IOException) { }
        finally { if (request == _artistRequest) _artistsLoading = false; }
    }

    private void OnPlaylistGridContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not PlaylistItem pl) return;
        if (args.ItemContainer?.ContentTemplateRoot is DependencyObject root)
        {
            var img = FindDescendant<Image>(root, "LibPlaylistCover");
            if (img is not null) img.Source = BrandAssets.CoverFor(pl.CoverUri, pl.Name, args.ItemIndex + 4);
        }
    }

    private static T? FindDescendant<T>(DependencyObject parent, string name) where T : FrameworkElement
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T fe && fe.Name == name) return fe;
            var found = FindDescendant<T>(child, name);
            if (found is not null) return found;
        }
        return null;
    }

    private void OnAlbumClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AlbumItem album) Frame.Navigate(typeof(AlbumDetailPage), album);
    }

    private void OnArtistClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ArtistItem artist) Frame.Navigate(typeof(ArtistDetailPage), artist);
    }

    private void OnPlaylistClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PlaylistItem playlist) Frame.Navigate(typeof(PlaylistDetailPage), playlist);
    }

    private async void OnCommentsRequested(object? sender, TrackItem track)
    {
        if (_services.MainWindow is not null)
        {
            await _services.MainWindow.OpenCommentsDrawerAsync(track);
        }
    }
}
