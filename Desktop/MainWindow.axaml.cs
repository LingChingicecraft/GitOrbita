using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using GitOrbita.Desktop.History;

namespace GitOrbita.Desktop;

public partial class MainWindow : Window
{
    private bool starMapAttached;
    private bool trackLoaded;
    private bool screenshotScheduled;
    private DiffResult? diffResult;
    private CancellationTokenSource? diffCts;
    private GraphRow? selectedRow;
    private bool draggingSplitter;
    private double dragStartX;
    private double dragStartWidth;
    private double detailWidth = 420;
    private bool draggingDiffTop;
    private double diffPointerStartY;
    private double diffTopStart;

    public MainWindow()
    {
        this.InitializeComponent();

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

            // The native WebView is created lazily: only when the star-map tab is selected.
            this.MainTabs.SelectionChanged += (_, _) =>
            {
                this.TryAttachStarMap();
                this.TryLoadTracks();
            };
            this.Opened += (_, _) => this.TryAttachStarMap();
        }

        this.Swimlane.RowSelected += (_, row) => this.ShowDetail(row);
        this.TrackCanvas.StationSelected += (_, station) => this.TrackSelection.Text =
            $"{station.ShortSha} · {station.Subject} · {station.Author} · {station.Time.ToLocalTime():yyyy-MM-dd HH:mm}";
        this.Opened += (_, _) => this.ClampDiffLayer();
        this.DetailBody.Text = "选择左侧一条提交查看详情。";

        var detected = App.InitialRepository ?? FindRepositoryRoot(AppContext.BaseDirectory);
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
            this.SwimlaneStatus.Text = "加载中…";
            var graph = await CommitGraphBuilder.BuildAsync(path);
            this.Swimlane.SetRows(graph.Rows, graph.MaxLanes);
            this.SwimlaneStatus.Text =
                $"{graph.Rows.Count} / {graph.TotalReachable} 条提交 · {graph.MaxLanes} 条泳道";
            this.TrackRepoPath.Text = path;
            this.trackLoaded = false;
            if (this.MainTabs.SelectedIndex == 1)
            {
                _ = this.LoadTracksAsync(path);
            }

            if (graph.Rows.Count > 0)
            {
                this.Swimlane.SelectIndex(0);
                this.ShowDetail(graph.Rows[0]);
            }
            else
            {
                this.DetailBody.Text = "该仓库没有可显示的提交。";
            }
        }
        catch (Exception ex)
        {
            this.SwimlaneStatus.Text = $"加载失败：{ex.GetType().Name}: {ex.Message}";
        }

        await this.MaybeScreenshotAsync();
    }

    private void ShowDetail(GraphRow row)
    {
        this.DetailSubject.Text = row.Subject;
        this.DetailSha.Text = row.Sha;
        this.DetailAuthor.Text =
            $"作者：{row.Author} <{row.AuthorEmail}> · {row.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        this.DetailCommitter.Text =
            $"提交者：{row.Committer} · {row.CommitterTime.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        this.DetailParents.Text = row.Parents.Length == 0
            ? "父提交：无（根提交）"
            : "父提交：" + string.Join("  ", row.Parents.Select(p => p[..7]));
        this.DetailRefs.Text = row.Refs.Length == 0
            ? "引用：无"
            : "引用：" + string.Join("  ", row.Refs);
        this.DetailBody.Text = string.IsNullOrWhiteSpace(row.Body) ? "（无正文）" : row.Body;
        this.selectedRow = row;

        if (this.ContentGrid.ColumnDefinitions[2].Width.Value < 1)
        {
            this.SwimlaneStatus.Text = $"已选中 {row.ShortSha}，点右上角“详情”查看";
            return;
        }

        _ = this.LoadDiffAsync(row);
    }

    private async Task LoadDiffAsync(GraphRow row)
    {
        this.diffCts?.Cancel();
        this.diffCts?.Dispose();
        var cts = new CancellationTokenSource();
        this.diffCts = cts;

        this.diffResult?.Dispose();
        this.diffResult = null;
        this.DiffFiles.ItemsSource = null;
        this.DiffViewer.SetDocument(DiffDocument.Message("计算 diff…"), string.Empty);

        try
        {
            var path = this.RepoPathBox.Text?.Trim();
            if (string.IsNullOrEmpty(path))
            {
                this.DiffViewer.SetDocument(null, string.Empty);
                return;
            }

            var result = await DiffResult.BuildAsync(path, row.Sha, cts.Token);
            if (cts.IsCancellationRequested)
            {
                result.Dispose();
                return;
            }

            this.diffResult = result;
            this.DiffFiles.ItemsSource = result.Entries.Select(e => e.Display).ToList();
            if (result.Entries.Count > 0)
            {
                this.DiffFiles.SelectedIndex = 0;
            }
            else
            {
                this.DiffViewer.SetDocument(DiffDocument.Message("（无文件变更）"), string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            this.DiffViewer.SetDocument(DiffDocument.Message($"diff 失败：{ex.GetType().Name}: {ex.Message}"), string.Empty);
        }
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
        if (this.trackLoaded || this.MainTabs.SelectedIndex != 1)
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
            this.TrackStatus.Text = "加载中…";
            var diagram = await TrackBuilder.BuildAsync(path, CancellationToken.None);
            this.TrackCanvas.SetDiagram(diagram);
            this.TrackStatus.Text = $"{diagram.Tracks.Count} 条轨道 · {diagram.Stations.Count} 个站点 · 横向滚动查看";

            // Latest commits live on the right; start there so branch tips are visible.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var maxOffset = Math.Max(0, diagram.Width - this.TrackScroll.Viewport.Width);
                this.TrackScroll.Offset = new Vector(maxOffset, 0);
            });
            this.trackLoaded = true;
        }
        catch (Exception ex)
        {
            this.TrackStatus.Text = $"加载失败：{ex.GetType().Name}: {ex.Message}";
            this.trackLoaded = false;
        }
    }

    private void OnDiffTopPressed(object? sender, PointerPressedEventArgs e)
    {
        this.draggingDiffTop = true;
        this.diffPointerStartY = e.GetPosition(this.DetailContent).Y;
        this.diffTopStart = this.DiffLayer.Margin.Top;
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnDiffTopMoved(object? sender, PointerEventArgs e)
    {
        if (!this.draggingDiffTop)
        {
            return;
        }

        var y = e.GetPosition(this.DetailContent).Y;
        var top = Math.Clamp(
            this.diffTopStart + (y - this.diffPointerStartY),
            this.MinDiffTop(),
            this.MaxDiffTop());
        this.DiffLayer.Margin = new Thickness(0, top, 0, 0);
    }

    private void OnDiffTopReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!this.draggingDiffTop)
        {
            return;
        }

        this.draggingDiffTop = false;
        e.Pointer.Capture(null);
    }

    // The diff layer may slide up over the metadata but never above the "提交详情" title.
    private double MinDiffTop()
    {
        var titleBottom = this.DetailTitle
            .TranslatePoint(new Point(0, this.DetailTitle.Bounds.Height), this.DetailContent)?.Y;
        return Math.Max(28, (titleBottom ?? 32) + 4);
    }

    // Keep at least the handle, toolbar and two code lines visible.
    private double MaxDiffTop()
    {
        var height = this.DetailContent.Bounds.Height;
        return Math.Max(this.MinDiffTop(), height - 95);
    }

    private void ClampDiffLayer()
    {
        var top = Math.Clamp(this.DiffLayer.Margin.Top, this.MinDiffTop(), this.MaxDiffTop());
        this.DiffLayer.Margin = new Thickness(0, top, 0, 0);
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
            this.DetailPanel.IsVisible = false;
            return;
        }

        this.DetailPanel.IsVisible = true;
        column.Width = new GridLength(this.detailWidth <= 0 ? 420 : this.detailWidth);
        this.Splitter.IsVisible = true;
        this.ClampDiffLayer();

        if (this.selectedRow is { } row)
        {
            _ = this.LoadDiffAsync(row);
        }
    }

    private async void OnDiffFileSelected(object? sender, SelectionChangedEventArgs e)
    {
        var index = this.DiffFiles.SelectedIndex;
        if (this.diffResult is null || index < 0 || index >= this.diffResult.Entries.Count)
        {
            return;
        }

        var entry = this.diffResult.Entries[index];
        this.DiffViewer.SetDocument(DiffDocument.Message("计算中…"), entry.Path);
        try
        {
            var document = await DiffBuilder.BuildDocumentAsync(entry, CancellationToken.None);
            this.DiffViewer.SetDocument(document, entry.Path);
        }
        catch (Exception ex)
        {
            this.DiffViewer.SetDocument(
                DiffDocument.Message($"diff 失败：{ex.GetType().Name}: {ex.Message}"), entry.Path);
        }
    }

    private async void OnCopyDiffClick(object? sender, RoutedEventArgs e)
    {
        var text = this.DiffViewer.GetPlainText();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
        }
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
        if (this.starMapAttached || this.MainTabs.SelectedIndex != 6)
        {
            return;
        }

        var pageUrl = App.Bridge?.PageUrl;
        if (string.IsNullOrEmpty(pageUrl))
        {
            return;
        }

        this.starMapAttached = true;

        try
        {
            this.StarMapView.Source = new Uri(pageUrl);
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
    }

    private void OnDiagnoseClick(object? sender, RoutedEventArgs e)
    {
        this.StatusDiag.Text = "诊断：占位（未实现）";
    }

    private void OnOpenEnclaveClick(object? sender, RoutedEventArgs e)
    {
        var url = App.Bridge?.PageUrl;
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }
}
