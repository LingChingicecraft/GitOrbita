using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using GitOrbita.Desktop.Diagnostics;
using GitOrbita.Desktop.Worldline;
using GitOrbita.Desktop.History;
using GitOrbita.Desktop.Remote;
using GitOrbita.Desktop.Theme;

namespace GitOrbita.Desktop;

// MainWindow keeps a CommitGraph, not a parallel list of GraphRow objects. The
// graph is the view over CommitStore + GraphProjection; this window only owns
// the current graph and the selected summary row. The integration points are:
//
// - LoadRepositoryAsync: build the graph, install it in SwimlaneView, and set
//   swimlaneGraph so navigation and the track tab can reuse the same store.
// - NavigateToCommitAsync: use CommitGraph.FindRow (OID index lookup) instead
//   of linearly scanning a row list. An out-of-window SHA still opens the
//   detail panel directly, preserving the old behavior.
// - ShowDetail: the swimlane hands over a summary GraphRow; the detail panel
//   paints its header and loads body/committer on demand.
// - LoadTracksAsync: when the track tab points at the same repository as the
//   flow tab, pass the already-built store to TrackBuilder. The store is
//   immutable after load, so no copy or lock is needed across tabs; a missing
//   or different-repository store makes TrackBuilder load its own through the
//   same contract.
//
// These changes are deliberately UI-local. Domain code (CommitGraphBuilder,
// TrackBuilder, CommitStoreLoader) stays unaware of MainWindow and of which
// tab is active.
public partial class MainWindow : Window
{
    private bool starMapAttached;
    private bool trackLoaded;
    private bool screenshotScheduled;
    private GraphRow? selectedRow;
    private TrackDiagram? trackDiagram;
    private string trackSort = "name";
    private bool draggingHScroll;
    private double hScrollStartX;
    private double hScrollStartOffset;
    private readonly AppSettings settings;
    private readonly HashSet<string> probeHostsAsked = new(StringComparer.OrdinalIgnoreCase);
    private (string Path, string Remote, string Host)? pendingConsent;
    private CommitGraph? swimlaneGraph;
    private string? swimlaneRepoPath;
    private IReadOnlyList<ObservationFileInfo> observationFiles = Array.Empty<ObservationFileInfo>();
    private enum MainTab
    {
        Flow = 0,
        Track = 1,
        Diagnostics = 2,
        StarMap = 3,
        Command = 4,
        Guide = 5,
        About = 6,
        Options = 7,
    }

    private int diagTabIndex;
    private bool commandsLoaded;
    private bool commandsLoading;
    private CancellationTokenSource? commandLoadCts;
    private int commandLoadGeneration;
    private CancellationTokenSource? timeDiagCts;
    private int timeDiagGeneration;
    private CancellationTokenSource? worktreeDiagCts;
    private int worktreeDiagGeneration;
    private CancellationTokenSource? syncDiagCts;
    private int syncDiagGeneration;
    private CancellationTokenSource? evoDiagCts;
    private int evoDiagGeneration;
    private string? commandsRepoPath;
    private IReadOnlyList<CommandSuggestion> commandSuggestions = Array.Empty<CommandSuggestion>();
    private IReadOnlyList<string>? pendingCommandFocus;
    private readonly List<CommandRowBinding> commandRows = new();
    private int commandSelectionIndex = -1;
    private string commandVerdictFilter = string.Empty;
    private bool draggingSplitter;
    private double dragStartX;
    private double dragStartWidth;
    private double detailWidth = 420;
    private readonly TranslateTransform commandDetailTransform = new();
    private int commandDetailAnimationVersion;

    public MainWindow()
    {
        this.InitializeComponent();
        this.GuideClosureLimitText.Text = this.GuideClosureLimitText.Text?.Replace(
            "50000",
            SharedLimits.DescribeCheckupWindow());
        this.CommandDetailSurface.RenderTransform = this.commandDetailTransform;
        this.commandDetailTransform.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.XProperty,
                Duration = TimeSpan.FromMilliseconds(220),
                Easing = new CubicEaseOut(),
            },
        };
        this.settings = SettingsStore.Load();
        this.UpdateSuppressedHostsText();
        this.RefreshObservationsUi();
        this.CommandDepthBox.SelectedIndex = Math.Clamp(this.settings.CommandDepth, 1, 4) - 1;
        this.DiagRepoPath.Text = this.settings.DiagnosticRepo ?? string.Empty;
        this.DiagRemoteBox.Text = string.IsNullOrWhiteSpace(this.settings.DiagnosticRemote)
            ? "origin"
            : this.settings.DiagnosticRemote;
        this.ThemeBox.SelectedIndex = Math.Max(
            0,
            ThemeManager.All.Select((theme, index) => (theme, index))
                .FirstOrDefault(item => string.Equals(item.theme.Key, this.settings.Theme, StringComparison.Ordinal))
                .index);
        this.RequestedThemeVariant = ThemeManager.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        ThemeManager.Changed += (_, _) =>
        {
            this.RequestedThemeVariant = ThemeManager.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
            this.Swimlane.InvalidateVisual();
            this.TrackCanvas.InvalidateVisual();
            this.SwimlaneDetail.RefreshTheme();
            this.TrackDetail.RefreshTheme();
            if (this.commandsLoaded)
            {
                this.RebuildCommandEntries();
            }

            this.BuildCatalogRows(this.CommandCatalogSearch.Text ?? string.Empty);
            this.RefreshObservationsUi();
            this.ReloadStarMap();
            this.SwimlaneDetail.RefreshTheme();
            this.TrackDetail.RefreshTheme();
            if (this.commandsLoaded)
            {
                this.RebuildCommandEntries();
            }

            this.BuildCatalogRows(this.CommandCatalogSearch.Text ?? string.Empty);
            this.RefreshObservationsUi();
            this.ReloadStarMap();
        };
        this.BuildCatalogRows(string.Empty);

        var bridge = App.Bridge;
        if (bridge is null)
        {
            this.StatusBridge.Text = "桥接：未启动";
            this.ShowStarMapFallback("桥接未启动：星图无法加载。");
            this.OpenEnclaveButton.IsEnabled = false;
        }
        else
        {
            this.StatusBridge.Text = $"桥接：{new Uri(bridge.PageUrl).Port}";

            bridge.NavigationRequested += (repositoryPath, sha) =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => _ = this.NavigateToCommitAsync(repositoryPath, sha));
            };

            // The native WebView is created lazily: only when the star-map tab is selected.
            this.MainTabs.SelectionChanged += (_, _) =>
            {
                this.WarmCurrentTab();
                this.TryAttachStarMap();
                this.TryLoadTracks();
                this.TryLoadCommands();
            };
            this.Opened += (_, _) =>
            {
                this.TryAttachStarMap();
                this.TryLoadCommands();
            };
        }

        this.CommandTab.PointerEntered += (_, _) => this.WarmCommandTab();
        this.StarMapTab.PointerEntered += (_, _) => this.WarmStarMapTab();
        this.Swimlane.RowSelected += (_, row) => this.ShowDetail(row);
        this.TrackScroll.ScrollChanged += (_, _) => this.UpdateHScroll();
        this.TrackScroll.SizeChanged += (_, _) => this.UpdateHScroll();
        this.TrackHScroll.SizeChanged += (_, _) => this.UpdateHScroll();
        this.KeyDown += this.OnWindowKeyDown;
        this.StarMapView.NavigationCompleted += (_, _) => this.CompleteStarMapLoading();

        this.TrackCanvas.StationSelected += async (_, station) =>
        {
            this.TrackSelection.Text =
                $"{station.ShortSha} · {station.Subject} · {station.Author} · {station.Time.ToLocalTime():yyyy-MM-dd HH:mm}";

            var trackColumn = this.TrackContent.ColumnDefinitions[2];
            if (this.TrackDetail.IsVisible && this.TrackDetail.CurrentSha == station.Sha)
            {
                this.TrackDetail.IsVisible = false;
                trackColumn.Width = new GridLength(0);
                return;
            }

            this.TrackDetail.IsVisible = true;
            trackColumn.Width = new GridLength(420);
            var path = this.TrackRepoPath.Text?.Trim();
            if (!string.IsNullOrEmpty(path))
            {
                await this.TrackDetail.ShowRowAsync(path, station.Sha);
            }
        };
        this.SwimlaneDetail.Clear();

        var detected = App.InitialRepository;
        if (string.IsNullOrEmpty(detected) &&
            !string.IsNullOrEmpty(this.settings.SwimlaneRepo) &&
            Directory.Exists(this.settings.SwimlaneRepo))
        {
            detected = this.settings.SwimlaneRepo;
        }

        detected ??= FindRepositoryRoot(AppContext.BaseDirectory);

        if (!string.IsNullOrEmpty(detected))
        {
            this.DiagRepoPath.Text = detected;
            this.DiagRepoPath.Text = detected;
            this.DiagRepoPath.Text = detected;
            this.DiagRepoPath.Text = detected;
            this.StarRepoPath.Text = detected;
        }

        if (!string.IsNullOrEmpty(this.settings.TrackRepo) &&
            Directory.Exists(this.settings.TrackRepo))
        {
            this.TrackRepoPath.Text = this.settings.TrackRepo;
        }

        if (detected is not null)
        {
            this.RepoPathBox.Text = detected;
            _ = this.LoadRepositoryAsync(detected);
        }
        else
        {
            _ = this.MaybeScreenshotAsync();
        }
    }

    private static string? FindRepositoryRoot(string start)
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private async void OnOpenRepoClick(object? sender, RoutedEventArgs e)
    {
        var folders = await this.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 Git 仓库目录",
            AllowMultiple = false,
        });

        if (folders.Count == 0)
        {
            return;
        }

        var path = folders[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            this.SwimlaneStatus.Text = "无法获取所选目录的本地路径";
            return;
        }

        this.RepoPathBox.Text = path;
        await this.LoadRepositoryAsync(path);
    }

    private async void OnRepoPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        var path = this.RepoPathBox.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.SwimlaneStatus.Text = "路径不存在：" + path;
            return;
        }

        await this.LoadRepositoryAsync(path);
    }

    private async Task LoadRepositoryAsync(string path)
    {
        try
        {
            this.SwimlaneStatus.Begin("正在读取流式图…");
            var graph = await Task.Run(() => CommitGraphBuilder.BuildAsync(path));
            PrewarmService.BeginRepository(path);
            this.Swimlane.SetGraph(graph);
            this.swimlaneGraph = graph;
            this.swimlaneRepoPath = path;
            if (App.Bridge is not null)
            {
                App.Bridge.RepositoryPath = path;
            }

            this.commandsLoaded = false;
            this.commandSuggestions = Array.Empty<CommandSuggestion>();
            this.SwimlaneStatus.Complete(
                $"{graph.Count} / {graph.TotalReachable} 条提交 · {graph.MaxLanes} 条泳道");
            this.settings.SwimlaneRepo = path;
            SettingsStore.Save(this.settings);
            if (string.IsNullOrEmpty(this.DiagRepoPath.Text))
            {
                this.DiagRepoPath.Text = path;
            }

            if (string.IsNullOrEmpty(this.StarRepoPath.Text))
            {
                this.StarRepoPath.Text = path;
            }

            this.TryLoadTracks();

            if (string.IsNullOrEmpty(this.TrackRepoPath.Text))
            {
                this.TrackRepoPath.Text = path;
                this.trackLoaded = false;
                if (this.MainTabs.SelectedIndex == (int)MainTab.Track)
                {
                    _ = this.LoadTracksAsync(path);
                }
            }

            if (graph.Count > 0)
            {
                this.Swimlane.SelectIndex(0);
                this.ShowDetail(graph.GetRow(0));
            }
            else
            {
                this.SwimlaneDetail.Clear();
            }
        }
        catch (Exception ex)
        {
            this.SwimlaneStatus.Fail($"加载失败：{ex.GetType().Name}: {ex.Message}");
        }

        await this.MaybeScreenshotAsync();
    }

    private void WarmCurrentTab()
    {
        switch ((MainTab)this.MainTabs.SelectedIndex)
        {
            case MainTab.Command:
                this.WarmCommandTab();
                break;
            case MainTab.StarMap:
                this.WarmStarMapTab();
                break;
        }
    }

    private void WarmCommandTab()
    {
        var path = this.swimlaneRepoPath;
        if (!string.IsNullOrEmpty(path))
        {
            PrewarmService.WarmForCommand(path);
        }
    }

    private void WarmStarMapTab()
    {
        var path = this.swimlaneRepoPath;
        if (!string.IsNullOrEmpty(path))
        {
            PrewarmService.WarmForStarMap(path);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        PrewarmService.Cancel();
        base.OnClosed(e);
    }
    private void ShowDetail(GraphRow row)
    {
        this.selectedRow = row;

        if (this.ContentGrid.ColumnDefinitions[2].Width.Value < 1)
        {
            this.SwimlaneStatus.Text = $"已选中 {row.ShortSha}，点右上角“详情”查看";
            return;
        }

        this.SwimlaneDetail.ShowSummary(row, this.RepoPathBox.Text?.Trim() ?? string.Empty);
    }

    private async void OnOpenTrackRepoClick(object? sender, RoutedEventArgs e)
    {
        var folders = await this.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 Git 仓库目录",
            AllowMultiple = false,
        });

        if (folders.Count == 0)
        {
            return;
        }

        var path = folders[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            this.TrackStatus.Text = "无法获取所选目录的本地路径";
            return;
        }

        this.TrackRepoPath.Text = path;
        await this.LoadTracksAsync(path);
    }

    private async void OnTrackPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        var path = this.TrackRepoPath.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.TrackStatus.Text = "路径不存在：" + path;
            return;
        }

        await this.LoadTracksAsync(path);
    }

    private void TryLoadTracks()
    {
        if (this.trackLoaded || this.MainTabs.SelectedIndex != (int)MainTab.Track)
        {
            return;
        }

        var path = this.TrackRepoPath.Text?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            path = this.RepoPathBox.Text?.Trim();
        }

        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.TrackStatus.Text = "请选择仓库";
            return;
        }

        this.TrackRepoPath.Text = path;
        this.trackLoaded = true;
        _ = this.LoadTracksAsync(path);
    }

    private async Task LoadTracksAsync(string path)
    {
        try
        {
            this.TrackStatus.Begin("正在读取轨道图…");
            var trackStore = string.Equals(
                this.swimlaneRepoPath, path, StringComparison.OrdinalIgnoreCase)
                ? this.swimlaneGraph?.Store
                : null;
            var diagram = await Task.Run(() => TrackBuilder.BuildAsync(path, trackStore, CancellationToken.None));
            this.trackDiagram = diagram;
            this.TrackCanvas.SetDiagram(diagram);
            this.TrackRepoPath.Text = path;
            this.settings.TrackRepo = path;
            SettingsStore.Save(this.settings);
            if (this.SortByName.IsChecked != true && this.SortByTime.IsChecked != true)
            {
                this.SortByName.IsChecked = true;
            }

            this.ApplyTrackView();

            this.trackLoaded = true;
        }
        catch (Exception ex)
        {
            this.TrackStatus.Fail($"加载失败：{ex.GetType().Name}: {ex.Message}");
            this.trackLoaded = false;
        }
    }

    private void OnSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        this.draggingSplitter = true;
        this.dragStartX = e.GetPosition(this).X;
        this.dragStartWidth = this.ContentGrid.ColumnDefinitions[2].Width.Value;
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnSplitterMoved(object? sender, PointerEventArgs e)
    {
        if (!this.draggingSplitter)
        {
            return;
        }

        var delta = e.GetPosition(this).X - this.dragStartX;
        var width = Math.Clamp(
            this.dragStartWidth - delta,
            240,
            Math.Max(260, this.Bounds.Width - 320));
        this.ContentGrid.ColumnDefinitions[2].Width = new GridLength(width);
    }

    private void OnSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!this.draggingSplitter)
        {
            return;
        }

        this.draggingSplitter = false;
        this.detailWidth = this.ContentGrid.ColumnDefinitions[2].Width.Value;
        e.Pointer.Capture(null);
    }

    private void OnToggleDetailClick(object? sender, RoutedEventArgs e)
    {
        var column = this.ContentGrid.ColumnDefinitions[2];
        if (column.Width.Value >= 1)
        {
            this.detailWidth = column.Width.Value;
            column.Width = new GridLength(0);
            this.Splitter.IsVisible = false;
            this.SwimlaneDetail.IsVisible = false;
            return;
        }

        this.SwimlaneDetail.IsVisible = true;
        column.Width = new GridLength(this.detailWidth <= 0 ? 420 : this.detailWidth);
        this.Splitter.IsVisible = true;

        if (this.selectedRow is { } row)
        {
            this.SwimlaneDetail.ShowSummary(row, this.RepoPathBox.Text?.Trim() ?? string.Empty);
        }
    }

    private void OnTrackFilterChanged(object? sender, RoutedEventArgs e) => this.ApplyTrackView();

    private void OnTrackFilterTextChanged(object? sender, TextChangedEventArgs e) => this.ApplyTrackView();

    private void OnTrackSortChanged(object? sender, RoutedEventArgs e)
    {
        this.trackSort = ReferenceEquals(sender, this.SortByTime) ? "time" : "name";
        this.SortByName.IsChecked = this.trackSort == "name";
        this.SortByTime.IsChecked = this.trackSort == "time";
        this.ApplyTrackView();
    }

    private void ApplyTrackView()
    {
        if (this.trackDiagram is null)
        {
            return;
        }

        IEnumerable<TrackInfo> query = this.trackDiagram.Tracks;

        var showLocal = this.FilterLocal.IsChecked == true;
        var showRemote = this.FilterRemote.IsChecked == true;
        if (showLocal != showRemote)
        {
            query = query.Where(t => showLocal ? !t.IsRemote : t.IsRemote);
        }

        if (this.FilterMerged.IsChecked == true)
        {
            query = query.Where(t => !t.IsMerged);
        }

        var search = this.TrackFilterBox.Text?.Trim();
        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(t => t.Name.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var ordered = this.trackSort == "time"
            ? query.OrderByDescending(t => t.TipTime ?? DateTimeOffset.MinValue)
                .ThenBy(t => t.Name, StringComparer.Ordinal)
            : query.OrderBy(t => t.Name, StringComparer.Ordinal);

        var order = ordered.Select(t => t.Index).ToList();
        this.TrackCanvas.SetTrackOrder(order);
        this.TrackStatus.Complete(
            $"{order.Count} / {this.trackDiagram.Tracks.Count} 条轨道 · {this.trackDiagram.Stations.Count} 个站点 · 横向滚动查看");
        Avalonia.Threading.Dispatcher.UIThread.Post(this.UpdateHScroll);
    }

    private void UpdateHScroll()
    {
        var barWidth = this.TrackHScroll.Bounds.Width;
        var extent = this.TrackScroll.Extent.Width;
        var viewport = this.TrackScroll.Viewport.Width;

        if (barWidth <= 0 || viewport <= 0 || extent <= viewport + 1)
        {
            this.TrackHThumb.IsVisible = false;
            return;
        }

        this.TrackHThumb.IsVisible = true;
        var track = Math.Max(0, barWidth - 8);
        var thumbWidth = Math.Max(28, track * (viewport / extent));
        this.TrackHThumb.Width = thumbWidth;

        var maxThumbX = Math.Max(0, track - thumbWidth);
        var maxOffset = extent - viewport;
        var thumbX = maxOffset <= 0 ? 0 : (this.TrackScroll.Offset.X / maxOffset) * maxThumbX;
        Canvas.SetLeft(this.TrackHThumb, 4 + thumbX);
    }

    private void OnHScrollThumbPressed(object? sender, PointerPressedEventArgs e)
    {
        this.draggingHScroll = true;
        this.hScrollStartX = e.GetPosition(this.TrackHScroll).X;
        this.hScrollStartOffset = this.TrackScroll.Offset.X;
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnHScrollThumbMoved(object? sender, PointerEventArgs e)
    {
        if (!this.draggingHScroll)
        {
            return;
        }

        var extent = this.TrackScroll.Extent.Width;
        var viewport = this.TrackScroll.Viewport.Width;
        var maxOffset = Math.Max(0, extent - viewport);
        var maxThumbX = Math.Max(0, this.TrackHScroll.Bounds.Width - 8 - this.TrackHThumb.Width);
        if (maxOffset <= 0 || maxThumbX <= 0)
        {
            return;
        }

        var dx = e.GetPosition(this.TrackHScroll).X - this.hScrollStartX;
        var offset = this.hScrollStartOffset + (dx / maxThumbX * maxOffset);
        this.TrackScroll.Offset = new Vector(
            Math.Clamp(offset, 0, maxOffset), this.TrackScroll.Offset.Y);
    }

    private void OnHScrollThumbReleased(object? sender, PointerReleasedEventArgs e)
    {
        this.draggingHScroll = false;
        e.Pointer.Capture(null);
    }

    private void OnHScrollPressed(object? sender, PointerPressedEventArgs e)
    {
        var extent = this.TrackScroll.Extent.Width;
        var viewport = this.TrackScroll.Viewport.Width;
        var maxOffset = Math.Max(0, extent - viewport);
        var maxThumbX = Math.Max(0, this.TrackHScroll.Bounds.Width - 8 - this.TrackHThumb.Width);
        if (maxOffset <= 0 || maxThumbX <= 0)
        {
            return;
        }

        var thumbCenter = e.GetPosition(this.TrackHScroll).X - 4 - (this.TrackHThumb.Width / 2);
        var ratio = Math.Clamp(thumbCenter / maxThumbX, 0, 1);
        this.TrackScroll.Offset = new Vector(ratio * maxOffset, this.TrackScroll.Offset.Y);
    }



    private void OnDiagTabClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string tag || !int.TryParse(tag, out var index))
        {
            return;
        }

        this.SelectDiagTab(index);
    }

    private void SelectDiagTab(int index)
    {
        if (index is < 0 or > 3)
        {
            return;
        }

        this.diagTabIndex = index;
        this.WorktreeDiagPanel.IsVisible = index == 0;
        this.TimeDiagPanel.IsVisible = index == 1;
        this.SyncDiagPanel.IsVisible = index == 2;
        this.EvoDiagPanel.IsVisible = index == 3;

        this.ApplyDiagTabStyle(this.DiagTabWork, this.DiagLabelWork, index == 0);
        this.ApplyDiagTabStyle(this.DiagTabTime, this.DiagLabelTime, index == 1);
        this.ApplyDiagTabStyle(this.DiagTabSync, this.DiagLabelSync, index == 2);
        this.ApplyDiagTabStyle(this.DiagTabEvo, this.DiagLabelEvo, index == 3);
    }

    private void ApplyDiagTabStyle(Button button, TextBlock label, bool active)
    {
        button.Background = active ? ThemeManager.Brush("Accent") : Brushes.Transparent;
        button.Foreground = ThemeManager.Brush(active ? "TextPrimary" : "TextMuted");
        button.BorderBrush = ThemeManager.Brush(active ? "BorderStrong" : "Border");
        label.Foreground = ThemeManager.Brush(active ? "TextPrimary" : "TextMuted");
    }

    private void SetDiagDot(int index, string token)
    {
        var dot = index switch
        {
            0 => this.DiagDotWork,
            1 => this.DiagDotTime,
            2 => this.DiagDotSync,
            _ => this.DiagDotEvo,
        };
        dot.Fill = ThemeManager.Brush(token);
    }

    private void SetDiagResultDot(int index, DiagnosticResult result)
    {
        var color = result.Applicability switch
        {
            DiagnosticApplicability.Error => "BadgeError",
            DiagnosticApplicability.NotApplicable => "TextSubtle",
            DiagnosticApplicability.Unknown => "TextSubtle",
            _ when result.Warnings > 0 => "BadgeRewrite",
            _ => "BadgeAdvance",
        };
        this.SetDiagDot(index, color);
    }

    private async void OnRunSelectedDiagnosticClick(object? sender, RoutedEventArgs e)
    {
        this.CommitDiagTarget();
        switch (this.diagTabIndex)
        {
            case 0:
                await this.RunWorktreeDiagnosticAsync();
                break;
            case 1:
                await this.RunTimeDiagnosticAsync();
                break;
            case 2:
                await this.RunSyncDiagnosticAsync();
                break;
            case 3:
                await this.RunEvolutionDiagnosticAsync();
                break;
        }
    }

    private async void OnOpenDiagRepoClick(object? sender, RoutedEventArgs e)
    {
        var folders = await this.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 Git 仓库目录",
            AllowMultiple = false,
        });

        if (folders.Count == 0)
        {
            return;
        }

        var path = folders[0].TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            this.DiagRepoPath.Text = path;
            this.CommitDiagTarget();
        }
    }

    private void OnDiagRepoPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            this.CommitDiagTarget();
        }
    }

    private void OnDiagRepoPathLostFocus(object? sender, RoutedEventArgs e) =>
        this.CommitDiagTarget();

    private void OnDiagRemoteLostFocus(object? sender, RoutedEventArgs e) =>
        this.CommitDiagTarget();

    private void CommitDiagTarget()
    {
        var path = this.DiagRepoPath.Text?.Trim() ?? string.Empty;
        var remote = this.DiagRemoteBox.Text?.Trim() ?? "origin";
        var changed =
            !string.Equals(path, this.settings.DiagnosticRepo, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(remote, this.settings.DiagnosticRemote, StringComparison.Ordinal);

        this.settings.DiagnosticRepo = path;
        this.settings.DiagnosticRemote = remote;
        SettingsStore.Save(this.settings);

        if (changed)
        {
            this.InvalidateDiagnostics();
        }
    }

    private void InvalidateDiagnostics()
    {
        this.timeDiagCts?.Cancel();
        this.worktreeDiagCts?.Cancel();
        this.syncDiagCts?.Cancel();
        this.evoDiagCts?.Cancel();
        this.timeDiagGeneration++;
        this.worktreeDiagGeneration++;
        this.syncDiagGeneration++;
        this.evoDiagGeneration++;

        this.WorktreeDiagStatus.Text = "未诊断";
        this.TimeDiagStatus.Text = "未诊断";
        this.SyncDiagStatus.Text = "未诊断";
        this.EvoDiagStatus.Text = "未诊断";
        this.WorktreeDiagFindings.ItemsSource = null;
        this.TimeDiagFindings.ItemsSource = null;
        this.SyncDiagFindings.ItemsSource = null;
        this.EvoDiagFindings.ItemsSource = null;
        this.SyncConsentBanner.IsVisible = false;
    }

    private async Task RunTimeDiagnosticAsync()
    {
        var path = this.DiagRepoPath.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.TimeDiagStatus.Text = "路径不存在：" + path;
            return;
        }

        this.timeDiagCts?.Cancel();
        this.timeDiagCts?.Dispose();
        var cts = new CancellationTokenSource();
        this.timeDiagCts = cts;
        var generation = ++this.timeDiagGeneration;
        this.RunDiagButton.IsEnabled = false;
        this.TimeDiagStatus.Begin("正在诊断提交时间…");
        this.SetDiagDot(1, "AccentBright");
        this.TimeDiagFindings.ItemsSource = null;

        try
        {
            var result = await Task.Run(
                () => TimeHygieneDiagnostic.RunAsync(path, cts.Token),
                cts.Token);
            if (cts.IsCancellationRequested || generation != this.timeDiagGeneration)
            {
                return;
            }

            this.ShowTimeDiagnostic(result);
        }
        catch (OperationCanceledException)
        {
            // Newer diagnostic owns the status.
        }
        catch (Exception ex)
        {
            if (generation != this.timeDiagGeneration)
            {
                return;
            }

            this.TimeDiagStatus.Fail($"诊断失败：{ex.GetType().Name}: {ex.Message}");
            this.SetDiagDot(1, "BadgeError");
        }
        finally
        {
            if (generation == this.timeDiagGeneration)
            {
                this.RunDiagButton.IsEnabled = true;
            }
        }
    }

    private void ShowTimeDiagnostic(DiagnosticResult result)
    {
        var summary = $"适用性：{result.ApplicabilityText}";
        if (!string.IsNullOrEmpty(result.ApplicabilityReason))
        {
            summary += $"（{result.ApplicabilityReason}）";
        }

        summary +=
            $" · {result.ScopeDescription} · 发现 {result.Findings.Count} 项（警告 {result.Warnings} / 提示 {result.Infos}）";
        this.TimeDiagStatus.Complete(summary);
        this.SetDiagResultDot(1, result);

        this.TimeDiagFindings.ItemsSource = result.Findings
            .Select(f => new FindingItem(f, this.DiagRepoPath.Text?.Trim() ?? string.Empty))
            .ToList();
    }




    private async Task RunWorktreeDiagnosticAsync()
    {
        var path = this.DiagRepoPath.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.WorktreeDiagStatus.Text = "路径不存在：" + path;
            return;
        }

        this.worktreeDiagCts?.Cancel();
        this.worktreeDiagCts?.Dispose();
        var cts = new CancellationTokenSource();
        this.worktreeDiagCts = cts;
        var generation = ++this.worktreeDiagGeneration;
        this.RunDiagButton.IsEnabled = false;
        this.WorktreeDiagStatus.Begin("正在诊断工作区…");
        this.SetDiagDot(0, "AccentBright");
        this.WorktreeDiagFindings.ItemsSource = null;

        try
        {
            var result = await Task.Run(
                () => WorkingTreeDiagnostic.RunAsync(path, cts.Token),
                cts.Token);
            if (cts.IsCancellationRequested || generation != this.worktreeDiagGeneration)
            {
                return;
            }

            this.ShowWorktreeDiagnostic(result);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (generation != this.worktreeDiagGeneration)
            {
                return;
            }

            this.WorktreeDiagStatus.Fail($"诊断失败：{ex.GetType().Name}: {ex.Message}");
            this.SetDiagDot(0, "BadgeError");
        }
        finally
        {
            if (generation == this.worktreeDiagGeneration)
            {
                this.RunDiagButton.IsEnabled = true;
            }
        }
    }

    private void ShowWorktreeDiagnostic(DiagnosticResult result)
    {
        var summary = $"适用性：{result.ApplicabilityText}";
        if (!string.IsNullOrEmpty(result.ApplicabilityReason))
        {
            summary += $"（{result.ApplicabilityReason}）";
        }

        summary +=
            $" · {result.ScopeDescription} · 发现 {result.Findings.Count} 项（警告 {result.Warnings} / 提示 {result.Infos}）";
        this.WorktreeDiagStatus.Complete(summary);
        this.SetDiagResultDot(0, result);

        this.WorktreeDiagFindings.ItemsSource = result.Findings
            .Select(f => new FindingItem(f, this.DiagRepoPath.Text?.Trim() ?? string.Empty))
            .ToList();
    }



    private async Task RunSyncDiagnosticAsync(
        string? pathOverride = null,
        string? remoteOverride = null,
        bool allowCredential = false)
    {
        var path = pathOverride ?? this.DiagRepoPath.Text?.Trim();
        var remote = remoteOverride ?? this.DiagRemoteBox.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.SyncDiagStatus.Text = "路径不存在：" + path;
            return;
        }

        if (string.IsNullOrEmpty(remote))
        {
            this.SyncDiagStatus.Text = "请填写远端名（例如 origin）";
            return;
        }

        this.syncDiagCts?.Cancel();
        this.syncDiagCts?.Dispose();
        var cts = new CancellationTokenSource();
        this.syncDiagCts = cts;
        var generation = ++this.syncDiagGeneration;
        this.RunDiagButton.IsEnabled = false;
        this.SyncDiagStatus.Begin("正在探测远端…");
        this.SetDiagDot(2, "AccentBright");
        this.SyncDiagFindings.ItemsSource = null;

        try
        {
            var outcome = await Task.Run(
                () => SyncDiagnostic.RunAsync(
                    path, remote, allowCredential, cts.Token),
                cts.Token);
            if (cts.IsCancellationRequested || generation != this.syncDiagGeneration)
            {
                return;
            }

            this.ShowSyncDiagnostic(outcome.Result, path, remote, outcome.Probe, allowCredential);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (generation != this.syncDiagGeneration)
            {
                return;
            }

            this.SyncDiagStatus.Fail($"诊断失败：{ex.GetType().Name}: {ex.Message}");
            this.SetDiagDot(2, "BadgeError");
        }
        finally
        {
            if (generation == this.syncDiagGeneration)
            {
                this.RunDiagButton.IsEnabled = true;
            }
        }
    }

    private void ShowSyncDiagnostic(
        DiagnosticResult result,
        string path,
        string remote,
        RemoteProbeResult probe,
        bool usedCredential)
    {
        var summary = usedCredential ? "已使用系统凭据重试 · " : string.Empty;
        summary += $"适用性：{result.ApplicabilityText}";
        if (!string.IsNullOrEmpty(result.ApplicabilityReason))
        {
            summary += $"（{result.ApplicabilityReason}）";
        }

        summary +=
            $" · {result.ScopeDescription} · 发现 {result.Findings.Count} 项（警告 {result.Warnings} / 提示 {result.Infos}）";
        this.SyncDiagStatus.Complete(summary);
        this.SetDiagResultDot(2, result);

        this.SyncDiagFindings.ItemsSource = result.Findings
            .Select(f => new FindingItem(f, this.DiagRepoPath.Text?.Trim() ?? string.Empty))
            .ToList();

        this.SyncConsentBanner.IsVisible = false;

        if (probe.Succeeded ||
            probe.Failure is not (RemoteProbeFailure.Unauthenticated or RemoteProbeFailure.NotFoundOrPrivate))
        {
            return;
        }

        var host = TryGetRemoteHost(probe.RemoteUrl) ?? remote;
        if (this.settings.SuppressedProbeHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            this.SyncDiagStatus.Text += $"（已按设置不再询问 {host}）";
            return;
        }

        if (!this.probeHostsAsked.Add(host))
        {
            this.SyncDiagStatus.Text += "（本次会话已询问过该主机）";
            return;
        }

        this.pendingConsent = (path, remote, host);
        this.SyncConsentText.Text = probe.Failure == RemoteProbeFailure.Unauthenticated
            ? $"无法匿名读取 {host}。该远端需要认证，可改用系统凭据重试。"
            : $"无法匿名读取 {host}：可能不存在，也可能是私有仓库（服务器不区分存在性）。";
        this.SyncConsentBanner.IsVisible = true;
    }

    private async void OnSyncConsentRetry(object? sender, RoutedEventArgs e)
    {
        if (this.pendingConsent is not { } pending)
        {
            return;
        }

        this.SyncConsentBanner.IsVisible = false;
        this.SyncDiagStatus.Text = "已按你的选择使用系统凭据重试…";
        await this.RunSyncDiagnosticAsync(pending.Path, pending.Remote, allowCredential: true);
    }

    private void OnSyncConsentLocalOnly(object? sender, RoutedEventArgs e)
    {
        this.SyncConsentBanner.IsVisible = false;
        this.SyncDiagStatus.Text = "仅使用本地数据；远端状态未确认。";
    }

    private void OnSyncConsentSuppress(object? sender, RoutedEventArgs e)
    {
        if (this.pendingConsent is not { } pending)
        {
            return;
        }

        if (!this.settings.SuppressedProbeHosts.Contains(pending.Host, StringComparer.OrdinalIgnoreCase))
        {
            this.settings.SuppressedProbeHosts.Add(pending.Host);
            SettingsStore.Save(this.settings);
        }

        this.UpdateSuppressedHostsText();
        this.SyncConsentBanner.IsVisible = false;
        this.SyncDiagStatus.Text = $"已记住：不再询问 {pending.Host}。可在“选项”撤销。";
        this.pendingConsent = null;
    }

    private void RefreshObservationsUi()
    {
        this.observationFiles = ObservationStore.ListAll();
        this.ObservationList.ItemsSource = this.observationFiles
            .Select(o => o.Display)
            .ToList();

        var total = this.observationFiles.Sum(o => o.Count);
        this.ObservationsSummaryText.Text = this.observationFiles.Count == 0
            ? "（无）"
            : $"{this.observationFiles.Count} 个（仓库, 远端）· 共 {total} 条观测";
    }

    private void OnClearSelectedObservation(object? sender, RoutedEventArgs e)
    {
        var index = this.ObservationList.SelectedIndex;
        if (index < 0 || index >= this.observationFiles.Count)
        {
            return;
        }

        ObservationStore.DeleteFile(this.observationFiles[index].FilePath);
        this.RefreshObservationsUi();
    }

    private void OnClearAllObservations(object? sender, RoutedEventArgs e)
    {
        ObservationStore.ClearAll();
        this.RefreshObservationsUi();
    }

    private void OnOpenObservationsFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var directory = ObservationStore.ObservationDirectory;
            Directory.CreateDirectory(directory);
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true,
            };
            startInfo.ArgumentList.Add(directory);
            Process.Start(startInfo);
        }
        catch
        {
        }
    }

    private void OnClearSuppressedHosts(object? sender, RoutedEventArgs e)
    {
        this.settings.SuppressedProbeHosts.Clear();
        SettingsStore.Save(this.settings);
        this.UpdateSuppressedHostsText();
    }

    private void UpdateSuppressedHostsText()
    {
        this.SuppressedHostsText.Text = this.settings.SuppressedProbeHosts.Count == 0
            ? "（无）"
            : string.Join("、", this.settings.SuppressedProbeHosts);
    }

    private static string? TryGetRemoteHost(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return null;
        }

        if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri) &&
            !string.IsNullOrEmpty(uri.Host))
        {
            return uri.Host.ToLowerInvariant();
        }

        var colon = remoteUrl.IndexOf(':');
        if (colon <= 0)
        {
            return null;
        }

        var authority = remoteUrl[..colon];
        var at = authority.LastIndexOf('@');
        var host = at >= 0 ? authority[(at + 1)..] : authority;
        return string.IsNullOrEmpty(host) ? null : host.ToLowerInvariant();
    }



    private async Task RunEvolutionDiagnosticAsync()
    {
        var path = this.DiagRepoPath.Text?.Trim();
        var remote = this.DiagRemoteBox.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.EvoDiagStatus.Text = "路径不存在：" + path;
            return;
        }

        if (string.IsNullOrEmpty(remote))
        {
            this.EvoDiagStatus.Text = "请填写远端名（例如 origin）";
            return;
        }

        this.evoDiagCts?.Cancel();
        this.evoDiagCts?.Dispose();
        var cts = new CancellationTokenSource();
        this.evoDiagCts = cts;
        var generation = ++this.evoDiagGeneration;
        this.RunDiagButton.IsEnabled = false;
        this.EvoDiagStatus.Begin("正在探测并比较历史…");
        this.SetDiagDot(3, "AccentBright");
        this.EvoDiagFindings.ItemsSource = null;

        try
        {
            var result = await Task.Run(
                () => EvolutionDiagnostic.RunAsync(path, remote, cts.Token),
                cts.Token);
            if (cts.IsCancellationRequested || generation != this.evoDiagGeneration)
            {
                return;
            }

            this.ShowEvolutionDiagnostic(result);
            this.RefreshObservationsUi();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (generation != this.evoDiagGeneration)
            {
                return;
            }

            this.EvoDiagStatus.Fail($"诊断失败：{ex.GetType().Name}: {ex.Message}");
            this.SetDiagDot(3, "BadgeError");
        }
        finally
        {
            if (generation == this.evoDiagGeneration)
            {
                this.RunDiagButton.IsEnabled = true;
            }
        }
    }

    private void ShowEvolutionDiagnostic(DiagnosticResult result)
    {
        var summary = $"适用性：{result.ApplicabilityText}";
        if (!string.IsNullOrEmpty(result.ApplicabilityReason))
        {
            summary += $"（{result.ApplicabilityReason}）";
        }

        summary +=
            $" · {result.ScopeDescription} · 发现 {result.Findings.Count} 项（警告 {result.Warnings} / 提示 {result.Infos}）";
        this.EvoDiagStatus.Complete(summary);
        this.SetDiagResultDot(3, result);

        this.EvoDiagFindings.ItemsSource = result.Findings
            .Select(f => new FindingItem(f, this.DiagRepoPath.Text?.Trim() ?? string.Empty))
            .ToList();
    }

    private void OnFindingCommandClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not FindingItem item || !item.HasCommands)
        {
            return;
        }

        this.pendingCommandFocus = item.CommandIds;
        this.MainTabs.SelectedIndex = (int)MainTab.Command;
        if (this.commandsLoaded)
        {
            this.RebuildCommandEntries();
        }
        else
        {
            this.TryLoadCommands();
        }
    }
    private async void OnJumpCommitClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not FindingItem item ||
            string.IsNullOrEmpty(item.Finding.CommitSha))
        {
            return;
        }

        await this.NavigateToCommitAsync(item.RepositoryPath, item.Finding.CommitSha);
    }

    private void OnJumpFileClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not FindingItem item ||
            string.IsNullOrEmpty(item.Finding.Path))
        {
            return;
        }

        var fullPath = Path.Combine(
            item.RepositoryPath,
            item.Finding.Path.Replace('/', Path.DirectorySeparatorChar));

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = true,
            };

            if (File.Exists(fullPath))
            {
                startInfo.ArgumentList.Add("/select," + fullPath);
            }
            else if (Directory.Exists(Path.GetDirectoryName(fullPath)))
            {
                startInfo.ArgumentList.Add(Path.GetDirectoryName(fullPath)!);
            }
            else
            {
                return;
            }

            Process.Start(startInfo);
        }
        catch
        {
            // 打开资源管理器失败时保持静默，不制造额外异常。
        }
    }
    private async Task NavigateToCommitAsync(string repositoryPath, string sha)
    {
        this.MainTabs.SelectedIndex = (int)MainTab.Flow;

        if (!string.Equals(this.swimlaneRepoPath, repositoryPath, StringComparison.OrdinalIgnoreCase))
        {
            this.RepoPathBox.Text = repositoryPath;
            await this.LoadRepositoryAsync(repositoryPath);
        }

        var graph = this.swimlaneGraph;
        var index = graph?.FindRow(sha) ?? -1;

        this.EnsureSwimlaneDetail();

        if (index >= 0 && graph is not null)
        {
            this.Swimlane.SelectIndex(index);
            this.ShowDetail(graph.GetRow(index));
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => this.Swimlane.ScrollToIndex(index),
                Avalonia.Threading.DispatcherPriority.Background);
            return;
        }

        await this.SwimlaneDetail.ShowRowAsync(repositoryPath, sha);
        this.SwimlaneStatus.Text =
            $"提交 {sha[..Math.Min(7, sha.Length)]} 不在当前 {graph?.Count ?? 0} 条范围内，已直接打开详情。";
    }

    private void EnsureSwimlaneDetail()
    {
        var column = this.ContentGrid.ColumnDefinitions[2];
        if (column.Width.Value >= 1)
        {
            return;
        }

        this.SwimlaneDetail.IsVisible = true;
        column.Width = new GridLength(this.detailWidth <= 0 ? 420 : this.detailWidth);
        this.Splitter.IsVisible = true;
    }

    private async Task MaybeScreenshotAsync()
    {
        if (string.IsNullOrEmpty(App.ScreenshotPath) || this.screenshotScheduled)
        {
            return;
        }

        this.screenshotScheduled = true;
        await Task.Delay(900);

        try
        {
            var width = Math.Max(1, (int)this.ClientSize.Width);
            var height = Math.Max(1, (int)this.ClientSize.Height);
            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            bitmap.Render(this);
            using (var stream = File.Create(App.ScreenshotPath))
            {
                bitmap.Save(stream, new PngBitmapEncoderOptions());
            }
            Console.WriteLine($"SCREENSHOT {App.ScreenshotPath} {width}x{height}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"SCREENSHOT FAIL {ex.GetType().Name}: {ex.Message}");
        }

        this.Close();
        Environment.Exit(0);
    }

    private void TryAttachStarMap()
    {
        if (this.starMapAttached || this.MainTabs.SelectedIndex != (int)MainTab.StarMap)
        {
            return;
        }

        var pageUrl = App.Bridge?.PageUrl;
        if (string.IsNullOrEmpty(pageUrl))
        {
            return;
        }

        this.BeginStarMapLoading();

        this.starMapAttached = true;

        try
        {
            var starMapUrl = this.StarMapUrlWithTheme(pageUrl)
                + "&r=" + DateTimeOffset.Now.ToUnixTimeMilliseconds();
            this.StarMapView.Source = new Uri(starMapUrl);
        }
        catch (Exception ex)
        {
            this.starMapAttached = false;
            this.ShowStarMapFallback($"WebView 初始化失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ShowStarMapFallback(string message)
    {
        this.StarMapView.IsVisible = false;
        this.StarMapFallbackText.Text = message;
        this.StarMapFallback.IsVisible = true;
        this.StarMapStatus.Fail(message);
        this.StarMapLoadingHost.IsVisible = false;
    }

    private void BeginStarMapLoading()
    {
        this.StarMapLoadingHost.IsVisible = true;
        this.StarMapStatus.Begin("正在加载星图…");
    }

    private void CompleteStarMapLoading()
    {
        if (!this.StarMapStatus.IsLoading)
        {
            return;
        }

        this.StarMapStatus.Complete("星图已加载");
        this.StarMapLoadingHost.IsVisible = false;
    }


    private async void TryLoadCommands()
    {
        if (this.MainTabs.SelectedIndex != (int)MainTab.Command)
        {
            return;
        }

        if (this.commandsLoaded)
        {
            this.CommandStatus.Complete(this.CommandStatus.Text);
            if (this.pendingCommandFocus is not null)
            {
                this.RebuildCommandEntries();
            }

            return;
        }

        if (this.commandsLoading)
        {
            return;
        }

        var path = this.CommandRepoPathBox.Text?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            path = this.RepoPathBox.Text?.Trim();
        }

        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.CommandStatus.Complete(this.CommandStatus.Text);
            this.CommandStatus.Text = "请先打开仓库";
            return;
        }

        this.CommandRepoPathBox.Text = path;
        this.commandsRepoPath = path;

        if (Math.Clamp(this.settings.CommandDepth, 1, 4) == 4)
        {
            this.commandsLoaded = true;
            this.CommandStatus.Complete(this.CommandStatus.Text);
            this.RebuildCommandEntries();
            return;
        }

        this.CancelCommandLoad();
        var cts = new CancellationTokenSource();
        this.commandLoadCts = cts;
        var generation = ++this.commandLoadGeneration;

        this.commandsLoading = true;
        this.CommandStatus.Begin("正在分类…");

        try
        {
            var suggestions = await Task.Run(
                () => CommandClassifier.SuggestAsync(path, cts.Token),
                cts.Token);
            if (cts.IsCancellationRequested || generation != this.commandLoadGeneration)
            {
                return;
            }

            this.commandSuggestions = suggestions;
            this.commandsLoaded = true;
            this.RebuildCommandEntries();
        }
        catch (OperationCanceledException)
        {
            // A newer path/tab owns the spinner and status now.
        }
        catch (Exception ex)
        {
            if (generation != this.commandLoadGeneration)
            {
                return;
            }

            this.commandsLoaded = false;
            this.commandSuggestions = Array.Empty<CommandSuggestion>();
            this.RebuildCommandEntries();
            this.CommandStatus.Fail("分类失败：" + ex.Message);
        }
        finally
        {
            if (generation == this.commandLoadGeneration)
            {
                this.commandsLoading = false;
                this.CommandStatus.Complete(this.CommandStatus.Text);
            }
        }
    }

    private void CancelCommandLoad()
    {
        this.commandLoadCts?.Cancel();
        this.commandLoadCts?.Dispose();
        this.commandLoadCts = null;
    }
    private void OnCommandRepoPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        this.CommitCommandRepoPath();
    }

    private void OnCommandRepoPathLostFocus(object? sender, RoutedEventArgs e) =>
        this.CommitCommandRepoPath();

    private void CommitCommandRepoPath()
    {
        var path = this.CommandRepoPathBox.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.CommandStatus.Text = "仓库路径不存在，仍使用原仓库。";
            return;
        }

        if (string.Equals(path, this.commandsRepoPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        this.CancelCommandLoad();
        this.commandsRepoPath = path;
        this.commandsLoaded = false;
        this.commandsLoading = false;
        this.commandSuggestions = Array.Empty<CommandSuggestion>();
        this.pendingCommandFocus = null;
        this.CommandRows.Children.Clear();
        this.commandRows.Clear();
        this.commandSelectionIndex = -1;
        this.CommandStatus.Text = "正在切换命令仓库…";
        this.TryLoadCommands();
    }

    private void OnOpenCommandRepoClick(object? sender, RoutedEventArgs e)
    {
        var path = this.CommandRepoPathBox.Text?.Trim();
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.CommandStatus.Text = "仓库路径不存在，无法打开。";
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{path}\"",
            UseShellExecute = true,
        });
    }

    private void OnThemeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (this.ThemeBox.SelectedIndex < 0 || this.ThemeBox.SelectedIndex >= ThemeManager.All.Count)
        {
            return;
        }

        var palette = ThemeManager.All[this.ThemeBox.SelectedIndex];
        ThemeManager.Apply(palette.Key);
        this.RequestedThemeVariant = ThemeManager.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;
        this.settings.Theme = palette.Key;
        SettingsStore.Save(this.settings);
    }
    private void OnCommandDepthChanged(object? sender, SelectionChangedEventArgs e)
    {
        var depth = this.CommandDepthBox.SelectedIndex + 1;
        if (depth is < 1 or > 4)
        {
            return;
        }

        this.settings.CommandDepth = depth;
        SettingsStore.Save(this.settings);
        this.RebuildCommandEntries();
    }

    private static readonly (string Value, string Description)[] CommitTypes =
    [
        ("feat", "新功能"),
        ("fix", "修复缺陷"),
        ("style", "格式/空白，不改逻辑"),
        ("docs", "文档"),
        ("refactor", "重构，不改行为"),
        ("test", "测试"),
        ("chore", "杂务/构建"),
        ("perf", "性能"),
    ];

    private void RebuildCommandEntries()
    {
        var depth = Math.Clamp(this.settings.CommandDepth, 1, 4);
        this.CommandDepthText.Text = depth switch
        {
            1 => "执行深度：1 级 · 复制并打开终端",
            2 => "执行深度：2 级 · 只复制命令",
            3 => "执行深度：3 级 · 只显示命令",
            _ => "执行深度：4 级 · 不显示命令",
        };

        this.CommandDrawerHint.Text = depth == 4
            ? "4 级：常用命令已关闭，仅保留只读命令大全。"
            : "";
        this.CommandRows.IsVisible = depth != 4;
        this.CommandCatalogButton.IsVisible = depth != 4;
        this.CommandFilterPanel.IsVisible = depth != 4;

        if (depth == 4)
        {
            this.CommandDrawer.IsVisible = true;
            this.CommandDrawerClose.IsVisible = false;
        }
        else
        {
            this.CommandDrawerClose.IsVisible = true;
        }

        var visible = this.FilteredCommandSuggestions();
        this.CommandDetailPanel.IsVisible = false;
        this.CommandRows.Children.Clear();
        this.commandRows.Clear();
        this.commandSelectionIndex = -1;
        this.UpdateCommandFilterStyles();

        if (depth != 4)
        {
            foreach (var suggestion in visible)
            {
                var binding = this.BuildCommandRow(suggestion, depth);
                this.commandRows.Add(binding);
                this.CommandRows.Children.Add(binding.View);
            }

        }

        this.pendingCommandFocus = null;
        this.CommandStatus.Complete(depth == 4
            ? "命令显示已关闭（4 级）。"
            : this.commandSuggestions.Count == 0
                ? ""
                : visible.Count == 0
                    ? "没有匹配的命令；调整筛选或搜索词。"
                    : visible.Count == this.commandSuggestions.Count
                        ? $"共 {visible.Count} 条建议；↑↓ 选择 · Enter 复制 · Ctrl+Enter 打开终端。"
                        : $"显示 {visible.Count}/{this.commandSuggestions.Count} 条；↑↓ 选择 · Enter 复制 · Ctrl+Enter 打开终端。");
    }

    private static string BadgeTextFor(string verdict) => verdict switch
    {
        "Advance" => "推进",
        "Rewrite" => "改写",
        "Erase" => "擦除",
        _ => verdict,
    };

    private static IBrush BadgeBrushFor(string verdict) => verdict switch
    {
        "Advance" => ThemeManager.Brush("BadgeAdvance"),
        "Rewrite" => ThemeManager.Brush("BadgeRewrite"),
        "Erase" => ThemeManager.Brush("BadgeErase"),
        _ => ThemeManager.Brush("TextMuted"),
    };
    private CommandRowBinding BuildCommandRow(CommandSuggestion suggestion, int depth)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            Margin = new Thickness(0),
            MinHeight = 40,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var badge = new Border
        {
            Background = BadgeBrushFor(suggestion.Verdict),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock
            {
                Text = BadgeTextFor(suggestion.Verdict),
                Foreground = ThemeManager.Brush("BadgeText"),
                FontSize = 11,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
            },
        };
        grid.Children.Add(badge);

        var commandPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(commandPanel, 1);

        var values = new Dictionary<string, Func<string>>(StringComparer.Ordinal);
        var template = suggestion.Definition.Template;
        var cursor = 0;

        foreach (Match match in Regex.Matches(template, @"\{(\w+)\}"))
        {
            if (match.Index > cursor)
            {
                commandPanel.Children.Add(this.Token(template[cursor..match.Index]));
            }

            var parameterId = match.Groups[1].Value;
            var parameter = suggestion.Definition.Parameters.First(item => item.Id == parameterId);
            this.AddParameterControl(commandPanel, parameter, suggestion, values);
            cursor = match.Index + match.Length;
        }

        if (cursor < template.Length)
        {
            commandPanel.Children.Add(this.Token(template[cursor..]));
        }

        grid.Children.Add(commandPanel);

        var descriptionBlock = new TextBlock
        {
            Text = suggestion.Description,
            Foreground = ThemeManager.Brush("TextMuted"),
            FontSize = 11,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            MaxWidth = 220,
            Margin = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(descriptionBlock, 2);
        grid.Children.Add(descriptionBlock);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(actions, 3);

        var copy = new Button
        {
            Content = "复制",
            IsEnabled = depth <= 2,
            Background = ThemeManager.Brush("Accent"),
            Foreground = ThemeManager.Brush("TextPrimary"),
            BorderBrush = ThemeManager.Brush("BorderStrong"),
            Padding = new Thickness(10, 3),
            Height = 28,
            FontSize = 11,
        };
        ToolTip.SetTip(copy, depth == 3 ? "3 级只显示命令" : "复制完整命令");

        var terminal = new Button
        {
            Content = "打开终端",
            IsEnabled = depth == 1,
            Background = ThemeManager.Brush("Accent"),
            Foreground = ThemeManager.Brush("TextPrimary"),
            BorderBrush = ThemeManager.Brush("BorderStrong"),
            Padding = new Thickness(10, 3),
            Height = 28,
            FontSize = 11,
        };
        ToolTip.SetTip(terminal, depth == 1 ? "在仓库目录打开 cmd" : "当前执行深度不打开终端");

        async Task CopyAsync() => await this.RunCommandActionAsync(
            suggestion, () => this.ComposeCommand(suggestion, values), false, copy);
        async Task TerminalAsync() => await this.RunCommandActionAsync(
            suggestion, () => this.ComposeCommand(suggestion, values), true, terminal);

        copy.Click += async (_, _) => await CopyAsync();
        terminal.Click += async (_, _) => await TerminalAsync();

        var detail = new Button
        {
            Content = "详情",
            Background = ThemeManager.Brush("Accent"),
            Foreground = ThemeManager.Brush("TextPrimary"),
            BorderBrush = ThemeManager.Brush("BorderStrong"),
            Padding = new Thickness(10, 3),
            Height = 28,
            FontSize = 11,
        };
        ToolTip.SetTip(detail, "查看判定原因、证据和模型边界");
        detail.Click += (_, _) => this.ShowCommandDetail(suggestion);

        actions.Children.Add(copy);
        actions.Children.Add(terminal);
        actions.Children.Add(detail);
        grid.Children.Add(actions);

        var rowBorder = new Border
        {
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 6, 0, 6),
            MinHeight = 48,
            Child = grid,
        };

        if (this.pendingCommandFocus?.Contains(suggestion.Definition.Id) == true)
        {
            rowBorder.Background = ThemeManager.Brush("SurfaceRow");
        }

        ToolTip.SetTip(grid, $"{suggestion.Description}\n{suggestion.Detail}\n原因：{suggestion.Cause}\n证据：{suggestion.Witness}" + (suggestion.ModelComplete ? string.Empty : "\n模型：内容闭包截断"));
        return new CommandRowBinding
        {
            View = rowBorder,
            CopyButton = copy,
            TerminalButton = terminal,
            CopyAsync = CopyAsync,
            TerminalAsync = TerminalAsync,
            IsFocusHighlighted = this.pendingCommandFocus?.Contains(suggestion.Definition.Id) == true,
            Suggestion = suggestion,
        };
    }

    private void AddParameterControl(
        StackPanel panel,
        CommandParameter parameter,
        CommandSuggestion suggestion,
        IDictionary<string, Func<string>> values)
    {
        Func<string> read;

        switch (parameter.Kind)
        {
            case CommandParameterKind.Select:
            {
                var combo = new ComboBox { Width = 110, Height = 28 };
                foreach (var option in parameter.Options)
                {
                    var item = new ComboBoxItem { Content = option.Value };
                    if (!string.IsNullOrEmpty(option.Description))
                    {
                        ToolTip.SetTip(item, option.Description);
                    }

                    combo.Items.Add(item);
                }

                if (combo.ItemCount > 0)
                {
                    combo.SelectedIndex = 0;
                }

                panel.Children.Add(combo);
                read = () => (combo.SelectedItem as ComboBoxItem)?.Content as string ?? string.Empty;
                break;
            }

            case CommandParameterKind.Branch:
            case CommandParameterKind.Remote:
            case CommandParameterKind.RemoteBranch:
            case CommandParameterKind.Tag:
            {
                var combo = new ComboBox { Width = 170, Height = 28 };
                foreach (var branch in suggestion.Options ?? Array.Empty<string>())
                {
                    combo.Items.Add(new ComboBoxItem { Content = branch });
                }

                if (combo.ItemCount > 0)
                {
                    combo.SelectedIndex = 0;
                }

                panel.Children.Add(combo);
                read = () => (combo.SelectedItem as ComboBoxItem)?.Content as string ?? string.Empty;
                break;
            }

            case CommandParameterKind.Path:
            {
                var pathBox = new TextBox
                {
                    Width = 170,
                    Height = 28,
                    PlaceholderText = parameter.Placeholder,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                panel.Children.Add(pathBox);

                var pathOptions = new ComboBox { Width = 150, Height = 28 };
                foreach (var path in suggestion.Options ?? Array.Empty<string>())
                {
                    pathOptions.Items.Add(new ComboBoxItem { Content = path });
                }

                if (pathOptions.ItemCount > 0)
                {
                    pathOptions.SelectedIndex = 0;
                }

                pathOptions.SelectionChanged += (_, _) =>
                {
                    if ((pathOptions.SelectedItem as ComboBoxItem)?.Content is string selected)
                    {
                        pathBox.Text = selected;
                    }
                };
                ToolTip.SetTip(pathOptions, "从当前工作区路径中选择");
                panel.Children.Add(pathOptions);

                var browse = new Button
                {
                    Content = "选择…",
                    Background = ThemeManager.Brush("Accent"),
                    Foreground = ThemeManager.Brush("TextPrimary"),
                    BorderBrush = ThemeManager.Brush("BorderStrong"),
                    Padding = new Thickness(8, 2),
                    Height = 28,
                    FontSize = 11,
                };
                browse.Click += async (_, _) =>
                {
                    var files = await this.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                    {
                        AllowMultiple = false,
                        Title = "选择要操作的文件",
                    });
                    if (files.Count == 0)
                    {
                        return;
                    }

                    var local = files[0].TryGetLocalPath();
                    if (!string.IsNullOrEmpty(local) && !string.IsNullOrEmpty(this.commandsRepoPath))
                    {
                        pathBox.Text = Path.GetRelativePath(this.commandsRepoPath, local).Replace('\\', '/');
                    }
                };
                panel.Children.Add(browse);

                var browseDirectory = new Button
                {
                    Content = "目录…",
                    Background = ThemeManager.Brush("Accent"),
                    Foreground = ThemeManager.Brush("TextPrimary"),
                    BorderBrush = ThemeManager.Brush("BorderStrong"),
                    Padding = new Thickness(8, 2),
                    Height = 28,
                    FontSize = 11,
                };
                browseDirectory.Click += async (_, _) =>
                {
                    var folders = await this.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    {
                        AllowMultiple = false,
                        Title = "选择要操作的目录",
                    });
                    if (folders.Count == 0)
                    {
                        return;
                    }

                    var local = folders[0].TryGetLocalPath();
                    if (!string.IsNullOrEmpty(local) && !string.IsNullOrEmpty(this.commandsRepoPath))
                    {
                        pathBox.Text = Path.GetRelativePath(this.commandsRepoPath, local).Replace('\\', '/');
                    }
                };
                panel.Children.Add(browseDirectory);
                read = () => pathBox.Text ?? string.Empty;
                break;
            }

            default:
            {
                var textBox = new TextBox
                {
                    Width = 150,
                    Height = 28,
                    PlaceholderText = parameter.Placeholder,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                panel.Children.Add(textBox);
                read = () => textBox.Text ?? string.Empty;
                break;
            }
        }

        values[parameter.Id] = read;

        if (parameter.Prefix.Length == 0 && parameter.Suffix.Length == 0)
        {
            return;
        }

        // Optional wrappers: reinsert prefix/suffix and hide them when empty.
        var prefix = parameter.Prefix.Length == 0 ? null : this.Token(parameter.Prefix);
        var suffix = parameter.Suffix.Length == 0 ? null : this.Token(parameter.Suffix);
        if (prefix is not null)
        {
            prefix.IsVisible = false;
            panel.Children.Insert(panel.Children.Count - 1, prefix);
        }

        if (suffix is not null)
        {
            suffix.IsVisible = false;
            panel.Children.Add(suffix);
        }

        void Sync()
        {
            var hasValue = read().Trim().Length > 0;
            if (prefix is not null)
            {
                prefix.IsVisible = hasValue;
            }

            if (suffix is not null)
            {
                suffix.IsVisible = hasValue;
            }
        }

        var editable = panel.Children.OfType<TextBox>().LastOrDefault();
        if (editable is not null)
        {
            editable.TextChanged += (_, _) => Sync();
        }

        Sync();
    }

    private TextBlock Token(string text) =>
        new()
        {
            Text = text,
            Foreground = ThemeManager.Brush("TextPrimary"),
            FontFamily = new FontFamily("Consolas, Cascadia Mono"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };

    private string? ComposeCommand(
        CommandSuggestion suggestion,
        IReadOnlyDictionary<string, Func<string>> values)
    {
        var command = suggestion.Definition.Template;

        foreach (var parameter in suggestion.Definition.Parameters)
        {
            var value = values[parameter.Id]().Trim();

            if (parameter.Required && value.Length == 0)
            {
                this.CommandStatus.Text = $"{parameter.Label}不能为空。";
                return null;
            }

            if (value.Length > 0 &&
                parameter.Pattern.Length > 0 &&
                !Regex.IsMatch(value, parameter.Pattern))
            {
                this.CommandStatus.Text = parameter.PatternError;
                return null;
            }

            if (value.Length == 0)
            {
                if (parameter.Kind == CommandParameterKind.Path)
                {
                    value = ".";
                }
                else
                {
                    command = command.Replace("{" + parameter.Id + "}", string.Empty);
                    continue;
                }
            }

            if (parameter.EscapeQuotes)
            {
                value = value.Replace("\"", "\\\"");
            }

            if (parameter.Kind == CommandParameterKind.Path && value.Any(char.IsWhiteSpace))
            {
                value = "\"" + value.Replace("\"", "\\\"") + "\"";
            }

            var replacement = parameter.Prefix + value + parameter.Suffix;
            command = command.Replace("{" + parameter.Id + "}", replacement);
        }

        return command;
    }
    private async Task RunCommandActionAsync(
        CommandSuggestion suggestion,
        Func<string?> commandFactory,
        bool openTerminal,
        Button button)
    {
        if (!button.IsEnabled)
        {
            return;
        }

        var delay = suggestion.Verdict switch
        {
            "Erase" => 5,
            "Rewrite" => 3,
            _ => 0,
        };

        var original = button.Content;
        if (delay > 0)
        {
            button.IsEnabled = false;
            for (var remaining = delay; remaining > 0; remaining--)
            {
                button.Content = $"等待 {remaining}s";
                await Task.Delay(1000);
            }

            button.Content = original;
            button.IsEnabled = true;
        }

        var command = commandFactory();
        if (string.IsNullOrEmpty(command))
        {
            return;
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(command);
        }

        if (openTerminal && !string.IsNullOrEmpty(this.commandsRepoPath))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/k cd /d \"{this.commandsRepoPath}\"",
                UseShellExecute = true,
            });
        }

        this.CommandStatus.Text = openTerminal
            ? $"已复制并打开终端：{command}"
            : $"已复制：{command}";
    }
    private void ApplyCommandSelection()
    {
        for (var i = 0; i < this.commandRows.Count; i++)
        {
            if (this.commandRows[i].View is not Border border)
            {
                continue;
            }

            if (i == this.commandSelectionIndex)
            {
                border.Background = ThemeManager.Brush("SurfaceSelection");
            }
            else if (this.commandRows[i].IsFocusHighlighted)
            {
                border.Background = ThemeManager.Brush("SurfaceRow");
            }
            else
            {
                border.Background = null;
            }
        }
    }

    private void MoveCommandSelection(int delta)
    {
        if (this.commandRows.Count == 0)
        {
            return;
        }

        var next = this.commandSelectionIndex < 0
            ? 0
            : Math.Clamp(this.commandSelectionIndex + delta, 0, this.commandRows.Count - 1);
        this.commandSelectionIndex = next;
        this.ApplyCommandSelection();
        this.commandRows[next].View.BringIntoView();
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (this.MainTabs.SelectedIndex != (int)MainTab.Command)
        {
            return;
        }

        if (e.Key == Key.F &&
            e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            if (Math.Clamp(this.settings.CommandDepth, 1, 4) < 4)
            {
                this.CommandDrawer.IsVisible = true;
                this.CommandDrawerClose.IsVisible = true;
            }

            this.CommandCatalogSearch.Focus();
            return;
        }

        if (e.Key == Key.Escape &&
            this.CommandDrawer.IsVisible &&
            Math.Clamp(this.settings.CommandDepth, 1, 4) < 4)
        {
            e.Handled = true;
            this.CommandDrawer.IsVisible = false;
            return;
        }

        if (this.CommandDrawer.IsVisible ||
            Math.Clamp(this.settings.CommandDepth, 1, 4) == 4)
        {
            return;
        }

        var focused = this.FocusManager?.GetFocusedElement();
        if (focused is TextBox or ComboBox)
        {
            return;
        }

        if (e.Key == Key.Up)
        {
            e.Handled = true;
            this.MoveCommandSelection(-1);
            return;
        }

        if (e.Key == Key.Down)
        {
            e.Handled = true;
            this.MoveCommandSelection(1);
            return;
        }

        if (e.Key == Key.Enter &&
            this.commandSelectionIndex >= 0 &&
            this.commandSelectionIndex < this.commandRows.Count)
        {
            e.Handled = true;
            var row = this.commandRows[this.commandSelectionIndex];
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                if (row.TerminalButton.IsEnabled)
                {
                    await row.TerminalAsync();
                }
                else
                {
                    this.CommandStatus.Text = "当前执行深度不打开终端。";
                }
            }
            else if (row.CopyButton.IsEnabled)
            {
                await row.CopyAsync();
            }
            else
            {
                this.CommandStatus.Text = "当前执行深度不复制命令。";
            }
        }
    }

    private static bool FuzzyMatch(string text, string query)
    {
        var lowerText = text.ToLowerInvariant();
        var lowerQuery = query.ToLowerInvariant();
        var index = 0;
        foreach (var ch in lowerQuery)
        {
            index = lowerText.IndexOf(ch, index);
            if (index < 0)
            {
                return false;
            }

            index++;
        }

        return true;
    }
    private IReadOnlyList<CommandSuggestion> FilteredCommandSuggestions()
    {
        var query = this.CommandSearchBox.Text?.Trim() ?? string.Empty;
        return this.commandSuggestions
            .Where(suggestion =>
                (this.commandVerdictFilter.Length == 0 ||
                 string.Equals(suggestion.Verdict, this.commandVerdictFilter, StringComparison.Ordinal)) &&
                (query.Length == 0 ||
                 FuzzyMatch(suggestion.CommandText, query) ||
                 FuzzyMatch(suggestion.Description, query) ||
                 FuzzyMatch(suggestion.Definition.Category, query) ||
                 FuzzyMatch(suggestion.Definition.Id, query) ||
                 FuzzyMatch(BadgeTextFor(suggestion.Verdict), query)))
            .ToList();
    }

    private void OnCommandSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (this.commandsLoaded)
        {
            this.RebuildCommandEntries();
        }
    }

    private void OnCommandVerdictFilterClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string verdict)
        {
            return;
        }

        this.commandVerdictFilter = verdict;
        if (this.commandsLoaded)
        {
            this.RebuildCommandEntries();
        }
    }

    private void UpdateCommandFilterStyles()
    {
        var buttons = new (Button Button, string Verdict, string Color)[]
        {
            (this.CommandFilterAll, string.Empty, "TextPrimary"),
            (this.CommandFilterAdvance, "Advance", "BadgeAdvance"),
            (this.CommandFilterRewrite, "Rewrite", "BadgeRewrite"),
            (this.CommandFilterErase, "Erase", "BadgeErase"),
        };

        foreach (var (button, verdict, color) in buttons)
        {
            var active = string.Equals(this.commandVerdictFilter, verdict, StringComparison.Ordinal);
            button.Background = active
                ? ThemeManager.Brush("SurfaceSelection")
                : new SolidColorBrush(Colors.Transparent);
            button.Foreground = ThemeManager.Brush(active ? color : "TextSubtle");
            button.BorderBrush = ThemeManager.Brush(active ? color : "Border");
            button.FontWeight = active
                ? Avalonia.Media.FontWeight.SemiBold
                : Avalonia.Media.FontWeight.Normal;
        }
    }
    private void SelectCommandRow(int index)
    {
        if (index < 0 || index >= this.commandRows.Count)
        {
            return;
        }

        this.commandSelectionIndex = index;
        this.ApplyCommandSelection();
        this.ShowCommandDetail(this.commandRows[index].Suggestion);
    }

    private void ShowCommandDetail(CommandSuggestion suggestion)
    {
        this.commandDetailAnimationVersion++;
        if (!this.CommandDetailPanel.IsVisible)
        {
            // Position while hidden and with transitions off, then show and
            // animate from the right edge to zero. This avoids the initial
            // 0 -> +width animation being visible and looking reversed.
            var transitions = this.commandDetailTransform.Transitions;
            this.commandDetailTransform.Transitions = null;
            this.commandDetailTransform.X = this.CommandDetailOffset();
            this.CommandDetailPanel.IsVisible = true;
            this.commandDetailTransform.Transitions = transitions;
        }

        if (this.commandDetailTransform.X != 0)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (this.CommandDetailPanel.IsVisible)
                {
                    this.commandDetailTransform.X = 0;
                }
            }, Avalonia.Threading.DispatcherPriority.Render);
        }

        this.CommandDetailTitle.Text = suggestion.CommandText;
        this.CommandDetailBadgeText.Text = BadgeTextFor(suggestion.Verdict);
        this.CommandDetailBadge.Background = BadgeBrushFor(suggestion.Verdict);
        this.CommandDetailDescription.Text = suggestion.Description;
        this.CommandDetailCause.Text = CauseLabel(suggestion.Cause);
        this.CommandDetailWitness.Text = suggestion.Witness;
        this.CommandDetailDelta.Text = suggestion.Detail;
        var boundary = CommandBoundary(suggestion.Definition);
        if (!suggestion.ModelComplete)
        {
            boundary += "\n内容闭包已截断：只覆盖有限提交，内容擦除判定可能不完整。";
        }

        this.CommandDetailBoundary.Text = boundary;
    }

    private async void OnCloseCommandDetail(object? sender, RoutedEventArgs e) =>
        await this.CloseCommandDetailAsync();

    private async Task CloseCommandDetailAsync()
    {
        if (!this.CommandDetailPanel.IsVisible)
        {
            return;
        }

        var version = ++this.commandDetailAnimationVersion;
        this.commandDetailTransform.X = this.CommandDetailOffset();
        await Task.Delay(230);
        if (version != this.commandDetailAnimationVersion || !this.CommandDetailPanel.IsVisible)
        {
            return;
        }

        this.CommandDetailPanel.IsVisible = false;
        this.commandDetailTransform.X = 0;
    }

    private double CommandDetailOffset()
    {
        var width = this.CommandDetailSurface.Bounds.Width;
        if (width <= 0)
        {
            width = this.CommandDetailPanel.Bounds.Width / 2;
        }

        return width > 0 ? width : 480;
    }

    private static string CauseLabel(string cause) => cause switch
    {
        "WorktreeContentLost" => "工作区内容丢失",
        "IndexContentLost" => "索引内容丢失",
        "StashContentLost" => "stash 内容丢失",
        "HoldingsLost" => "持有集缩小",
        "RefGuaranteeChanged" => "引用保证变化",
        "IndexGuaranteeLost" => "索引保证丢失",
        "GuaranteeLost" => "保证集缩小",
        "WorldExtended" => "世界线扩展",
        "NoWorldChange" => "世界线无变化",
        _ => cause,
    };

    private static string CommandBoundary(CommandDefinition definition) => definition.Kind switch
    {
        CommandKind.Fetch => "fetch 只补远端引用/对象 tip，真实远端对象图未建模。",
        CommandKind.PullMerge => "pull 以本地远端跟踪引用推演合并，不联网。",
        CommandKind.StashDrop or CommandKind.StashPop or CommandKind.StashApply =>
            "stash 内容来自 tree delta，树细节仍是近似。",
        CommandKind.MovePath => "mv 按路径 token 迁移判定，内容仍可恢复。",
        CommandKind.PushForce => "远端真实状态未建模，只看本地远端跟踪引用。",
        CommandKind.RemovePath or CommandKind.RestorePath => "路径级内容按 path@hash token 推演。",
        CommandKind.AddPath or CommandKind.UnstagePath => "索引内容按 path@hash token 推演，blob 细节不展开。",
        _ => $"最小世界线模型：G=引用可达+全历史 tree/blob+工作区+索引，Rec=对象库+工作区+索引；reflog/ORIG_HEAD 不计入 G，体检窗口（闭包）最多覆盖 {SharedLimits.DescribeCheckupWindow()} 个提交。",
    };
    private void OnCommandCatalogSearchChanged(object? sender, TextChangedEventArgs e) =>
        this.BuildCatalogRows(this.CommandCatalogSearch.Text ?? string.Empty);

    private void BuildCatalogRows(string filter)
    {
        this.CommandCatalogRows.Children.Clear();

        var query = filter.Trim();
        var entries = CommandCatalog.All
            .Where(definition =>
                query.Length == 0 ||
                FuzzyMatch(definition.Command, query) ||
                FuzzyMatch(definition.Description, query) ||
                FuzzyMatch(definition.Category, query))
            .GroupBy(definition => definition.Category)
            .OrderBy(group => group.Min(definition => definition.UsageRank))
            .ToArray();

        if (entries.Length == 0)
        {
            this.CommandCatalogRows.Children.Add(new TextBlock
            {
                Text = "没有匹配的命令。",
                Foreground = ThemeManager.Brush("TextSubtle"),
                FontSize = 12,
            });
            return;
        }

        foreach (var group in entries)
        {
            this.CommandCatalogRows.Children.Add(new TextBlock
            {
                Text = group.Key,
                Foreground = ThemeManager.Brush("AccentSoft"),
                FontSize = 11,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
                Margin = new Thickness(0, 10, 0, 2),
            });

            foreach (var definition in group.OrderBy(definition => definition.UsageRank))
            {
                this.CommandCatalogRows.Children.Add(this.BuildCatalogRow(definition));
            }
        }
    }

    private Control BuildCatalogRow(CommandDefinition definition)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(0, 5),
        };

        var badge = new Border
        {
            Background = definition.BadgeBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock
            {
                Text = definition.Badge,
                Foreground = ThemeManager.Brush("BadgeText"),
                FontSize = 11,
                FontWeight = Avalonia.Media.FontWeight.SemiBold,
            },
        };
        grid.Children.Add(badge);

        var text = new StackPanel { Spacing = 2 };
        Grid.SetColumn(text, 1);
        text.Children.Add(new TextBlock
        {
            Text = definition.Command,
            Foreground = ThemeManager.Brush("TextPrimary"),
            FontFamily = new FontFamily("Consolas, Cascadia Mono"),
            FontSize = 12,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });
        text.Children.Add(new TextBlock
        {
            Text = definition.Description,
            Foreground = ThemeManager.Brush("TextMuted"),
            FontSize = 11,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });
        grid.Children.Add(text);

        var category = new TextBlock
        {
            Text = definition.Category,
            Foreground = ThemeManager.Brush("TextSubtle"),
            FontSize = 10,
            Margin = new Thickness(12, 0, 0, 0),
        };
        Grid.SetColumn(category, 2);
        grid.Children.Add(category);

        return grid;
    }
    private void OnCommandCatalogClick(object? sender, RoutedEventArgs e)
    {
        if (Math.Clamp(this.settings.CommandDepth, 1, 4) == 4)
        {
            return;
        }

        this.CommandDrawer.IsVisible = !this.CommandDrawer.IsVisible;
        if (this.CommandDrawer.IsVisible)
        {
            this.CommandDrawerClose.IsVisible = true;
        }
    }

    private void OnCommandDrawerClose(object? sender, RoutedEventArgs e)
    {
        if (Math.Clamp(this.settings.CommandDepth, 1, 4) == 4)
        {
            return;
        }

        this.CommandDrawer.IsVisible = false;
    }

    private void OnOpenGuideDetail(object? sender, RoutedEventArgs e)
    {
        this.GuideMainPanel.IsVisible = false;
        this.GuideDetailPanel.IsVisible = true;
    }

    private void OnCloseGuideDetail(object? sender, RoutedEventArgs e)
    {
        this.GuideDetailPanel.IsVisible = false;
        this.GuideMainPanel.IsVisible = true;
    }

    private async void OnCheckUpdatesClick(object? sender, RoutedEventArgs e)
    {
        this.UpdateStatusText.Begin("正在检查更新…");
        await Task.Delay(600);
        this.UpdateStatusText.Complete("当前为开发版，尚未配置更新源。");
    }
    private void OnOpenCommandDepthOptions(object? sender, RoutedEventArgs e)
    {
        this.MainTabs.SelectedIndex = (int)MainTab.Options;
    }
    private async void OnOpenStarRepoClick(object? sender, RoutedEventArgs e)
    {
        var folders = await this.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 Git 仓库目录",
            AllowMultiple = false,
        });

        if (folders.Count == 0)
        {
            return;
        }

        var path = folders[0].TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            this.ApplyStarRepository(path);
        }
    }

    private void OnStarRepoPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        this.ApplyStarRepository(this.StarRepoPath.Text?.Trim());
    }

    private void ApplyStarRepository(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
        {
            this.StarMapFallbackText.Text = "路径不存在：" + path;
            this.StarMapFallback.IsVisible = true;
            return;
        }

        this.StarMapFallback.IsVisible = false;
        this.StarRepoPath.Text = path;
        if (App.Bridge is not null)
        {
            App.Bridge.RepositoryPath = path;
        }

        this.ReloadStarMap();
    }

    private string StarMapUrlWithTheme(string pageUrl)
    {
        var separator = pageUrl.Contains('?') ? "&" : "?";
        return pageUrl + separator + "theme=" + Uri.EscapeDataString(ThemeManager.Current.Key);
    }
    private void ReloadStarMap()
    {
        var pageUrl = App.Bridge?.PageUrl;
        if (!this.starMapAttached || string.IsNullOrEmpty(pageUrl))
        {
            return;
        }

        this.BeginStarMapLoading();

        // 换仓库后重新加载页面，WebSocket 会重新连接并拉取新图。
        // StarMapUrlWithTheme always adds the theme query, so the cache-bust uses &.
        this.StarMapView.Source = new Uri(
            this.StarMapUrlWithTheme(pageUrl) + "&r=" + DateTimeOffset.Now.ToUnixTimeMilliseconds());
    }

    private void OnOpenEnclaveClick(object? sender, RoutedEventArgs e)
    {
        var url = App.Bridge?.PageUrl;
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(this.StarMapUrlWithTheme(url)) { UseShellExecute = true });
    }
    private sealed class CommandRowBinding
    {
        public required Control View { get; init; }

        public required Button CopyButton { get; init; }

        public required Button TerminalButton { get; init; }

        public required Func<Task> CopyAsync { get; init; }

        public required Func<Task> TerminalAsync { get; init; }

        public bool IsFocusHighlighted { get; init; }

        public required CommandSuggestion Suggestion { get; init; }
    }
}