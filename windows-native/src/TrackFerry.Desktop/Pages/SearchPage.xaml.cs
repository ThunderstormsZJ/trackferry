using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using TrackFerry.CoreBridge.Data;
using TrackFerry.CoreBridge.Models;
using TrackFerry.Desktop.Services;
using Windows.System;

namespace TrackFerry.Desktop.Pages;

public sealed partial class SearchPage : Page
{
    private readonly AppServices _services = AppServices.Instance;
    private CancellationTokenSource? _search;

    public SearchPage()
    {
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var query = e.Parameter as string ?? string.Empty;
        SearchInputBox.Text = query;
        await ExecuteSearchAsync(query);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _search?.Cancel();
        base.OnNavigatedFrom(e);
    }

    private async Task ExecuteSearchAsync(string query)
    {
        _search?.Cancel();
        using var request = new CancellationTokenSource();
        _search = request;
        var repository = _services.ActiveRepository;
        bool IsCurrent() => !request.IsCancellationRequested && ReferenceEquals(repository, _services.ActiveRepository);
        var normalized = query.Trim();
        BindLocal([]);
        BindRemaining([], [], []);
        try
        {
            if (normalized.Length == 0) return;
            if (repository is CoreMusicRepository { IsSandboxMode: false } core)
            {
                var remote = core.SearchServerAsync(normalized, request.Token);
                var local = await core.SearchLocalLibraryAsync(normalized, request.Token);
                if (IsCurrent()) BindLocal(local);
                var result = await remote;
                if (!IsCurrent()) return;
                var merged = CoreMusicRepository.MergeSearchTracks(local, result.LocalTracks);
                if (!local.SequenceEqual(merged)) BindLocal(merged);
                BindRemaining(result.OnlineTracks, result.Albums, result.Artists);
            }
            else
            {
                var result = await repository.SearchAsync(normalized, request.Token);
                if (!IsCurrent()) return;
                BindLocal(result.LocalTracks);
                BindRemaining(result.OnlineTracks, result.Albums, result.Artists);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_search, request)) _search = null;
        }
    }

    private void BindLocal(IReadOnlyList<TrackItem> tracks)
    {
        LocalPivotItem.Header = $"本地曲库 ({tracks.Count})";
        LocalResultsTable.BindTracks(tracks);
    }

    private void BindRemaining(IReadOnlyList<TrackItem> tracks, IReadOnlyList<AlbumItem> albums, IReadOnlyList<ArtistItem> artists)
    {
        OnlinePivotItem.Header = $"在线聚合 ({tracks.Count})";
        AlbumsPivotItem.Header = $"专辑 ({albums.Count})";
        ArtistsPivotItem.Header = $"歌手 ({artists.Count})";
        OnlineResultsTable.BindTracks(tracks);
        RenderAlbums(albums);
        RenderArtists(artists);
    }

    private void RenderAlbums(IReadOnlyList<TrackFerry.CoreBridge.Models.AlbumItem> albums)
    {
        var p = _services.ThemeManager.CurrentPalette;
        AlbumResultsPanel.Children.Clear();
        if (albums.Count == 0)
        {
            AlbumResultsPanel.Children.Add(new TextBlock { Text = "未找到匹配的专辑。", FontSize = 13, Foreground = new SolidColorBrush(p.Ink3), Margin = new Thickness(4, 12, 0, 0) });
            return;
        }
        for (var i = 0; i < albums.Count; i++)
        {
            var alb = albums[i];
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new Border
            {
                Width = 48,
                Height = 48,
                CornerRadius = new CornerRadius(10),
                Child = new Image { Source = BrandAssets.CoverFor(alb.CoverUri, alb.Title, i), Stretch = Stretch.UniformToFill }
            });
            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            meta.Children.Add(new TextBlock { Text = alb.Title, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Ink) });
            meta.Children.Add(new TextBlock { Text = $"{alb.ArtistName} · {alb.TrackIds.Count} 首", FontSize = 12, Foreground = new SolidColorBrush(p.Ink3) });
            Grid.SetColumn(meta, 1);
            row.Children.Add(meta);
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8, 12, 8),
                Background = new SolidColorBrush(p.Elevated),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Content = row
            };
            btn.Click += (_, _) => Frame.Navigate(typeof(AlbumDetailPage), alb);
            AlbumResultsPanel.Children.Add(btn);
        }
    }

    private void RenderArtists(IReadOnlyList<TrackFerry.CoreBridge.Models.ArtistItem> artists)
    {
        var p = _services.ThemeManager.CurrentPalette;
        ArtistResultsPanel.Children.Clear();
        if (artists.Count == 0)
        {
            ArtistResultsPanel.Children.Add(new TextBlock { Text = "未找到匹配的歌手。", FontSize = 13, Foreground = new SolidColorBrush(p.Ink3), Margin = new Thickness(4, 12, 0, 0) });
            return;
        }
        for (var i = 0; i < artists.Count; i++)
        {
            var art = artists[i];
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(22),
                Child = new Image { Source = BrandAssets.CoverFor(art.AvatarUri, art.Name, i), Stretch = Stretch.UniformToFill }
            });
            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            meta.Children.Add(new TextBlock { Text = art.Name, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(p.Ink) });
            meta.Children.Add(new TextBlock { Text = $"{art.AlbumIds.Count} 张专辑 · {art.TopTrackIds.Count} 首曲目", FontSize = 12, Foreground = new SolidColorBrush(p.Ink3) });
            Grid.SetColumn(meta, 1);
            row.Children.Add(meta);
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 8, 12, 8),
                Background = new SolidColorBrush(p.Elevated),
                BorderBrush = new SolidColorBrush(p.Line),
                BorderThickness = new Thickness(1),
                Content = row
            };
            btn.Click += (_, _) => Frame.Navigate(typeof(ArtistDetailPage), art);
            ArtistResultsPanel.Children.Add(btn);
        }
    }

    private async void OnSearchClick(object sender, RoutedEventArgs e)
    {
        await ExecuteSearchAsync(SearchInputBox.Text);
    }

    private async void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            await ExecuteSearchAsync(SearchInputBox.Text);
        }
    }
}
