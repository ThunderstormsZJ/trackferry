using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TrackFerry.CoreBridge.Models;
using TrackFerry.CoreBridge.State;
using TrackFerry.Desktop.Services;

namespace TrackFerry.Desktop.Pages;

public sealed partial class DiscoverHomePage : Page
{
    private readonly AppServices _services = AppServices.Instance;
    private IReadOnlyList<TrackItem> _allTracks = Array.Empty<TrackItem>();
    private List<TrackItem> _quickPicks = new();
    private IReadOnlyList<AlbumItem> _albums = Array.Empty<AlbumItem>();
    private IReadOnlyList<PlaylistItem> _playlists = Array.Empty<PlaylistItem>();

    public DiscoverHomePage()
    {
        InitializeComponent();
        Loaded += async (_, _) => await LoadAsync();
        Unloaded += (_, _) =>
        {
            _services.PlaybackStore.PropertyChanged -= OnPlaybackChanged;
            _services.ThemeManager.ThemeChanged -= OnThemeChanged;
            _services.CoreRepository.LibraryChanged -= OnLibraryChanged;
        };
    }

    /// <summary>后台同步拿到新曲目或歌单：原地重画三条货架，不盖加载层。</summary>
    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                _allTracks = await _services.ActiveRepository.GetLibraryTracksAsync();
                _albums = await _services.ActiveRepository.GetAlbumsAsync();
                _playlists = await _services.ActiveRepository.GetPlaylistsAsync();
                LibraryPulseText.Text = $"{_allTracks.Count} 首曲目 · {_albums.Count} 张唱片 · {_playlists.Count} 个歌单";
                SyncHeroCard();
                RenderQuickPicks(reshuffle: false);
                RenderAlbumsRail();
                RenderPlaylistsRail();
            }
            catch { }
        });
    }

    private void OnThemeChanged(object? sender, Design.ThemePreset preset)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            await RenderHomeDevicesAsync();
            RenderQuickPicks(reshuffle: false);
            RenderAlbumsRail();
            RenderPlaylistsRail();
        });
    }

    private async Task LoadAsync()
    {
        var now = DateTime.Now;
        var days = new[] { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };
        DateTagText.Text = $"{now.Month}月{now.Day}日 · {days[(int)now.DayOfWeek]}";

        using (_services.MainWindow?.BeginLoading("正在读取曲库…", _services.MainWindow?.FirstSyncHint()))
        {
            _allTracks = await _services.ActiveRepository.GetLibraryTracksAsync();
            _albums = await _services.ActiveRepository.GetAlbumsAsync();
            _playlists = await _services.ActiveRepository.GetPlaylistsAsync();
        }

        LibraryPulseText.Text = $"{_allTracks.Count} 首曲目 · {_albums.Count} 张唱片 · {_playlists.Count} 个歌单";

        _services.PlaybackStore.PropertyChanged -= OnPlaybackChanged;
        _services.PlaybackStore.PropertyChanged += OnPlaybackChanged;
        _services.ThemeManager.ThemeChanged -= OnThemeChanged;
        _services.ThemeManager.ThemeChanged += OnThemeChanged;
        _services.CoreRepository.LibraryChanged -= OnLibraryChanged;
        _services.CoreRepository.LibraryChanged += OnLibraryChanged;

        SyncHeroCard();
        await RenderHomeDevicesAsync();
        RenderQuickPicks();
        RenderAlbumsRail();
        RenderPlaylistsRail();
    }

    private void OnPlaybackChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlaybackStore.CurrentTrack) or nameof(PlaybackStore.IsPlaying) or nameof(PlaybackStore.ActiveOutputTarget))
        {
            DispatcherQueue.TryEnqueue(SyncHeroCard);
        }
    }

    private void SyncHeroCard()
    {
        var store = _services.PlaybackStore;
        var track = store.CurrentTrack ?? _allTracks.FirstOrDefault();
        if (track is null) return;

        HeroCoverImage.Source = BrandAssets.CoverFor(track.CoverUri, track.AlbumTitle ?? track.Title);
        HeroTrackTitle.Text = track.Title;
        HeroTrackMeta.Text = $"{track.ArtistName} · {track.AlbumTitle} · {track.AudioSpecLabel}";
        HeroStateLabel.Text = store.IsPlaying
            ? $"正在渡河 · {store.ActiveOutputTarget.Name}"
            : $"准备就绪 · {store.ActiveOutputTarget.Name}";
        HeroPlayIcon.Glyph = store.IsPlaying ? "\uE769" : "\uE768";
        HeroPlayText.Text = store.IsPlaying ? "暂停" : "继续播放";
    }

    private async Task RenderHomeDevicesAsync()
    {
        var p = _services.ThemeManager.CurrentPalette;
        var speakers = await _services.ApiClient.GetSpeakersAsync();
        var targets = await _services.ActiveRepository.GetOutputTargetsAsync();
        var onlineCount = speakers.Count(s => s.Presence == "online");
        DevicesSummaryText.Text = $"{onlineCount}/{speakers.Count} 台音箱在线 · 查看与推歌互不干扰";

        HomeDevicesStack.Children.Clear();
        foreach (var spk in speakers.Take(3))
        {
            var s = spk;
            var target = targets.FirstOrDefault(t => t.Id == s.DeviceId)
                ?? targets.FirstOrDefault(t => string.Equals(t.Name, s.Name, StringComparison.OrdinalIgnoreCase))
                ?? new OutputTarget(s.DeviceId, s.Name, OutputTargetKind.XiaoAiSpeaker, s.Model, s.Presence == "online", true, s.CurrentTrackTitle);
            var isOnline = s.Presence == "online";

            var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 8, 10, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            row.Children.Add(new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(9),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Child = new Image
                {
                    Source = string.IsNullOrWhiteSpace(s.CurrentTrackTitle)
                        ? BrandAssets.SourceIcon("xiaomi")
                        : BrandAssets.CoverFor(null, s.CurrentTrackTitle),
                    Stretch = Stretch.UniformToFill
                }
            });

            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
            meta.Children.Add(new TextBlock
            {
                Text = s.Name,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(p.Ink),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            meta.Children.Add(new TextBlock
            {
                Text = !string.IsNullOrWhiteSpace(s.CurrentTrackTitle)
                    ? $"{(s.IsPlaying ? "正在播：" : "暂停：")}{s.CurrentTrackTitle}"
                    : (isOnline ? $"在线 · 音量 {s.Volume}%" : "离线"),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(p.Ink3),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(meta, 1);
            row.Children.Add(meta);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

            var viewBtn = new Button
            {
                Content = "查看",
                FontSize = 11.5,
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(p.Elevated),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Foreground = new SolidColorBrush(p.Ink)
            };
            viewBtn.Click += async (_, _) =>
            {
                await _services.PlaybackStore.SelectOutputTargetAsync(target);
                _services.MainWindow?.ShowToast($"已切换到查看：{target.Name}（未推歌）");
            };
            btns.Children.Add(viewBtn);

            var pushBtn = new Button
            {
                Content = "推歌",
                FontSize = 11.5,
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(p.Stone),
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(p.Bg)
            };
            pushBtn.Click += async (_, _) =>
            {
                var cur = _services.PlaybackStore.CurrentTrack ?? _allTracks.FirstOrDefault();
                if (cur is not null)
                {
                    var ok = await _services.PlaybackStore.PushQueueToTargetAsync(target, new[] { cur }, 0);
                    _services.MainWindow?.ShowToast(ok ? $"已把《{cur.Title}》推至 {target.Name}" : $"推送至 {target.Name} 失败");
                    await RenderHomeDevicesAsync();
                }
            };
            btns.Children.Add(pushBtn);

            Grid.SetColumn(btns, 2);
            row.Children.Add(btns);

            var deviceCard = new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(p.Bg),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Child = row
            };
            deviceCard.PointerEntered += (_, _) => deviceCard.BorderBrush = new SolidColorBrush(p.Stone);
            deviceCard.PointerExited += (_, _) => deviceCard.BorderBrush = new SolidColorBrush(p.Line);
            deviceCard.Tapped += async (_, _) =>
            {
                await _services.PlaybackStore.SelectOutputTargetAsync(target);
                _services.MainWindow?.ShowToast($"已切换到查看：{target.Name}（未推歌）");
            };
            HomeDevicesStack.Children.Add(deviceCard);
        }
    }

    private void RenderQuickPicks(bool reshuffle = true)
    {
        var p = _services.ThemeManager.CurrentPalette;
        QuickPickLeftCol.Children.Clear();
        QuickPickRightCol.Children.Clear();

        if (reshuffle || _quickPicks.Count == 0)
        {
            _quickPicks = _allTracks.OrderBy(_ => Random.Shared.Next()).Take(6).ToList();
        }
        else
        {
            // 仅刷新收藏状态，不打乱当前这批
            var map = _allTracks.ToDictionary(x => x.Id);
            _quickPicks = _quickPicks.Select(x => map.TryGetValue(x.Id, out var latest) ? latest : x).ToList();
        }

        for (var i = 0; i < _quickPicks.Count; i++)
        {
            var t = _quickPicks[i];
            var idx = i;

            var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(10, 8, 10, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            grid.Children.Add(new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(9),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Child = new Image { Source = BrandAssets.CoverFor(t.CoverUri, t.AlbumTitle ?? t.Title, idx), Stretch = Stretch.UniformToFill }
            });

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            info.Children.Add(new TextBlock { Text = t.Title, FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Ink), TextTrimming = TextTrimming.CharacterEllipsis });
            info.Children.Add(new TextBlock { Text = $"{t.ArtistName} · {t.AlbumTitle}", FontSize = 11.5, Foreground = new SolidColorBrush(p.Ink2), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var dur = new TextBlock { Text = TrackItem.FormatTime(t.Duration), FontSize = 11.5, Foreground = new SolidColorBrush(p.Ink3), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dur, 2);
            grid.Children.Add(dur);

            var favBtn = new Button
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(7, 5, 7, 5),
                CornerRadius = new CornerRadius(8),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new FontIcon
                {
                    Glyph = t.IsFavorite ? "\uEB52" : "\uEB51",
                    FontSize = 13,
                    Foreground = new SolidColorBrush(t.IsFavorite ? p.Heart : p.Ink3)
                }
            };
            favBtn.Click += async (_, _) =>
            {
                await _services.ActiveRepository.ToggleFavoriteAsync(t.Id);
                _allTracks = await _services.ActiveRepository.GetLibraryTracksAsync();
                RenderQuickPicks(reshuffle: false);
            };
            Grid.SetColumn(favBtn, 3);
            grid.Children.Add(favBtn);

            // 使用 Border + 柔和边框高亮，彻底避免 WinUI 默认 Button 悬停闪白
            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(p.Elevated),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Child = grid
            };
            card.PointerEntered += (_, _) => card.BorderBrush = new SolidColorBrush(p.Stone);
            card.PointerExited += (_, _) => card.BorderBrush = new SolidColorBrush(p.Line);
            card.Tapped += async (_, _) => await _services.PlaybackStore.PlayQueueAsync(_quickPicks, idx);

            if (i < 3) QuickPickLeftCol.Children.Add(card);
            else QuickPickRightCol.Children.Add(card);
        }
    }

    private void OnShuffleQuickPicksClick(object sender, RoutedEventArgs e) => RenderQuickPicks(reshuffle: true);
    private void OnOpenStageTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => _services.MainWindow?.OpenImmersiveOverlay("split");

    private void RenderAlbumsRail()
    {
        var p = _services.ThemeManager.CurrentPalette;
        AlbumsRail.Children.Clear();
        for (var i = 0; i < _albums.Count; i++)
        {
            var album = _albums[i];
            var stack = new StackPanel { Width = 172, Spacing = 7 };
            stack.Children.Add(new Border
            {
                Width = 172,
                Height = 172,
                CornerRadius = new CornerRadius(16),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Child = new Image { Source = BrandAssets.CoverFor(album.CoverUri, album.Title, i), Stretch = Stretch.UniformToFill }
            });
            stack.Children.Add(new TextBlock { Text = album.Title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Ink), TextTrimming = TextTrimming.CharacterEllipsis });
            stack.Children.Add(new TextBlock { Text = album.ArtistName, FontSize = 12, Foreground = new SolidColorBrush(p.Ink2), TextTrimming = TextTrimming.CharacterEllipsis });

            var card = new Border
            {
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(4),
                BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(1),
                Child = stack
            };
            card.PointerEntered += (_, _) => card.BorderBrush = new SolidColorBrush(p.Line);
            card.PointerExited += (_, _) => card.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            card.Tapped += (_, _) => Frame.Navigate(typeof(AlbumDetailPage), album);
            AlbumsRail.Children.Add(card);
        }
    }

    private void RenderPlaylistsRail()
    {
        var p = _services.ThemeManager.CurrentPalette;
        PlaylistsRail.Children.Clear();
        for (var i = 0; i < _playlists.Count; i++)
        {
            var pl = _playlists[i];
            var stack = new StackPanel { Width = 172, Spacing = 7 };
            stack.Children.Add(new Border
            {
                Width = 172,
                Height = 172,
                CornerRadius = new CornerRadius(16),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Child = new Image { Source = BrandAssets.CoverFor(pl.CoverUri, pl.Name, i), Stretch = Stretch.UniformToFill }
            });
            stack.Children.Add(new TextBlock { Text = pl.Name, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Ink), TextTrimming = TextTrimming.CharacterEllipsis });
            stack.Children.Add(new TextBlock { Text = $"{pl.TrackIds.Count} 首", FontSize = 12, Foreground = new SolidColorBrush(p.Ink3) });

            var card = new Border
            {
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(4),
                BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(1),
                Child = stack
            };
            card.PointerEntered += (_, _) => card.BorderBrush = new SolidColorBrush(p.Line);
            card.PointerExited += (_, _) => card.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            card.Tapped += (_, _) => Frame.Navigate(typeof(PlaylistDetailPage), pl);
            PlaylistsRail.Children.Add(card);
        }
    }

    private async void OnPlayPicksDirectClick(object sender, RoutedEventArgs e)
    {
        if (_quickPicks.Count == 0) RenderQuickPicks(reshuffle: true);
        if (_quickPicks.Count > 0)
        {
            await _services.PlaybackStore.PlayQueueAsync(_quickPicks, 0);
            _services.MainWindow?.ShowToast($"正在播放随手翻到的 {_quickPicks.Count} 首");
        }
    }

    private void OnQuickFavoritesClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(LibraryPage), "favorites");
    private void OnQuickChartsClick(object sender, RoutedEventArgs e) => _services.MainWindow?.NavigateToSection("charts");
    private void OnQuickWallClick(object sender, RoutedEventArgs e) => _services.MainWindow?.NavigateToSection("library");
    private void OnQuickFlowClick(object sender, RoutedEventArgs e) => _services.MainWindow?.NavigateToSection("flow");
    private void OnQuickSayClick(object sender, RoutedEventArgs e) => _services.MainWindow?.NavigateToSection("say");
    private void OnQuickEqClick(object sender, RoutedEventArgs e) => _services.MainWindow?.OpenEqualizerPanel();

    private async void OnHeroPlayToggleClick(object sender, RoutedEventArgs e)
    {
        if (_services.PlaybackStore.CurrentTrack is null && _allTracks.Count > 0)
        {
            await _services.PlaybackStore.PlayQueueAsync(_allTracks, 0);
            return;
        }
        await _services.PlaybackStore.TogglePlayPauseAsync();
    }

    private void OnOpenStageClick(object sender, RoutedEventArgs e) => _services.MainWindow?.OpenImmersiveOverlay("split");

    private async void OnOpenHeroCommentsClick(object sender, RoutedEventArgs e)
    {
        var track = _services.PlaybackStore.CurrentTrack ?? _allTracks.FirstOrDefault();
        if (track is not null && _services.MainWindow is not null)
        {
            await _services.MainWindow.OpenCommentsDrawerAsync(track);
        }
    }

    private void OnOpenSpeakersClick(object sender, RoutedEventArgs e) => _services.MainWindow?.NavigateToSection("speakers");
    private void OnViewAllTracksClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(LibraryPage), "tracks");
    private void OnViewAllAlbumsClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(LibraryPage), "albums");
    private void OnViewAllPlaylistsClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(LibraryPage), "playlists");
}
