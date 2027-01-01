using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using GitOrbita.Desktop.History;

namespace GitOrbita.Desktop.Controls;

// The flow graph now hands this panel summary rows whose Body and Committer
// fields are intentionally empty (they are not CommitStore hot columns). The
// panel therefore has two display paths:
//
// 1. ShowSummary: paint subject, author, timestamps, parents and refs from the
//    summary immediately, start the diff, then load the full commit in the
//    background and fill body/committer/email. A version counter and a
//    CancellationTokenSource make an older selection lose to a newer one.
// 2. ShowRow: paint a fully loaded row (used when navigation opens a commit
//    outside the current browse window). It cancels any in-flight summary load.
//
// Diff loading is independent of metadata loading. A metadata refresh must not
// restart the diff, and a diff failure must not erase the commit header. The
// metadata request reads only the selected SHA; it never asks the graph to
// materialize detail fields for other rows.
/// <summary>
/// Reusable commit detail panel: metadata, changed files and the diff viewer.
/// </summary>
public partial class CommitDetailPanel : UserControl
{
    private GraphRow? row;
    private DiffResult? diffResult;
    private CancellationTokenSource? diffCts;
    private CancellationTokenSource? metadataCts;
    private int metadataVersion;
    private string repoPath = string.Empty;
    private bool draggingDiffTop;
    private double diffPointerStartY;
    private double diffTopStart;

    public CommitDetailPanel()
    {
        this.InitializeComponent();
        this.DetailContent.SizeChanged += (_, _) => this.ClampDiffLayer();
    }

    public string? CurrentSha => this.row?.Sha;

    public void RefreshTheme()
    {
        this.DiffViewer.RefreshTheme();
    }

    public void Clear()
    {
        this.CancelMetadataLoad();
        this.row = null;
        this.diffResult?.Dispose();
        this.diffResult = null;
        this.DiffFiles.ItemsSource = null;
        this.DiffViewer.SetDocument(null, string.Empty);
        this.DetailBody.Text = "选择一条提交查看详情。";
    }

    /// <summary>
    /// Displays a full row (for example a row loaded by ShowRowAsync). This is
    /// also the path used for commits outside the currently loaded graph.
    /// </summary>
    public void ShowRow(GraphRow newRow, string repositoryPath)
    {
        this.CancelMetadataLoad();
        this.row = newRow;
        this.repoPath = repositoryPath;
        this.ApplyTexts(newRow, loadingBody: false);
        this.ClampDiffLayer();
        _ = this.LoadDiffAsync(newRow);
    }

    /// <summary>
    /// Displays a summary row from CommitGraph immediately, then loads body,
    /// committer name and author email for the selected commit. The summary
    /// path is what keeps the graph browser from materializing detail fields
    /// for every row.
    /// </summary>
    public void ShowSummary(GraphRow summary, string repositoryPath)
    {
        this.CancelMetadataLoad();
        this.row = summary;
        this.repoPath = repositoryPath;
        this.ApplyTexts(summary, loadingBody: true);
        this.ClampDiffLayer();
        _ = this.LoadDiffAsync(summary);

        var cts = new CancellationTokenSource();
        this.metadataCts = cts;
        var version = this.metadataVersion;
        _ = this.LoadMetadataAsync(summary.Sha, repositoryPath, version, cts);
    }

    /// <summary>Updates all visible detail fields from a row view.</summary>
    private void ApplyTexts(GraphRow value, bool loadingBody)
    {
        this.DetailSubject.Text = value.Subject;
        this.DetailSha.Text = value.Sha;
        this.DetailAuthor.Text =
            $"作者：{value.Author} <{value.AuthorEmail}> · {value.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

        // A summary row has no committer name by contract. Show the time now
        // and replace the placeholder after the detail read completes.
        this.DetailCommitter.Text = loadingBody && string.IsNullOrEmpty(value.Committer)
            ? $"提交者：读取中… · {value.CommitterTime.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            : $"提交者：{value.Committer} · {value.CommitterTime.ToLocalTime():yyyy-MM-dd HH:mm:ss}";

        this.DetailParents.Text = value.Parents.Length == 0
            ? "父提交：无（根提交）"
            : "父提交：" + string.Join("  ", value.Parents.Select(p => p[..7]));
        this.DetailRefs.Text = value.Refs.Length == 0
            ? "引用：无"
            : "引用：" + string.Join("  ", value.Refs);
        this.DetailBody.Text = loadingBody && string.IsNullOrWhiteSpace(value.Body)
            ? "（正在读取正文…）"
            : string.IsNullOrWhiteSpace(value.Body) ? "（无正文）" : value.Body;
    }

    /// <summary>Loads the full commit row for a summary view.</summary>
    private async Task LoadMetadataAsync(
        string sha,
        string repositoryPath,
        int version,
        CancellationTokenSource cts)
    {
        try
        {
            var full = await CommitGraphBuilder.LoadRowAsync(
                repositoryPath, sha, cts.Token);

            // A newer selection wins. Checking the version before writing
            // prevents an old commit from overwriting the new header.
            if (full is null || cts.IsCancellationRequested ||
                version != this.metadataVersion ||
                !string.Equals(this.row?.Sha, sha, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            this.row = full;
            this.ApplyTexts(full, loadingBody: false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version == this.metadataVersion && this.row is not null &&
                string.Equals(this.row.Sha, sha, StringComparison.OrdinalIgnoreCase))
            {
                this.DetailBody.Text = $"读取详情失败：{ex.GetType().Name}: {ex.Message}";
            }
        }
    }

    /// <summary>Cancels an in-flight summary metadata load and invalidates it.</summary>
    private void CancelMetadataLoad()
    {
        this.metadataVersion++;
        this.metadataCts?.Cancel();
        this.metadataCts?.Dispose();
        this.metadataCts = null;
    }

    public async Task ShowRowAsync(string repositoryPath, string sha)
    {
        var loaded = await CommitGraphBuilder.LoadRowAsync(
            repositoryPath, sha, CancellationToken.None);
        if (loaded is not null)
        {
            this.ShowRow(loaded, repositoryPath);
        }
    }

    private async Task LoadDiffAsync(GraphRow current)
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
            if (string.IsNullOrEmpty(this.repoPath))
            {
                this.DiffViewer.SetDocument(null, string.Empty);
                return;
            }

            var result = await DiffResult.BuildAsync(this.repoPath, current.Sha, cts.Token);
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
            this.DiffViewer.SetDocument(
                DiffDocument.Message($"diff 失败：{ex.GetType().Name}: {ex.Message}"), string.Empty);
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
            var document = await this.diffResult.BuildDocumentAsync(entry, CancellationToken.None);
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

    private double MinDiffTop()
    {
        var titleBottom = this.DetailTitle
            .TranslatePoint(new Point(0, this.DetailTitle.Bounds.Height), this.DetailContent)?.Y;
        return Math.Max(28, (titleBottom ?? 32) + 4);
    }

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
}
