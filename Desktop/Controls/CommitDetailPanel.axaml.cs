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

/// <summary>
/// Reusable commit detail panel: metadata, changed files and the diff viewer.
/// </summary>
public partial class CommitDetailPanel : UserControl
{
    private GraphRow? row;
    private DiffResult? diffResult;
    private CancellationTokenSource? diffCts;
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
        this.row = null;
        this.diffResult?.Dispose();
        this.diffResult = null;
        this.DiffFiles.ItemsSource = null;
        this.DiffViewer.SetDocument(null, string.Empty);
        this.DetailBody.Text = "选择一条提交查看详情。";
    }

    public void ShowRow(GraphRow newRow, string repositoryPath)
    {
        this.row = newRow;
        this.repoPath = repositoryPath;

        this.DetailSubject.Text = newRow.Subject;
        this.DetailSha.Text = newRow.Sha;
        this.DetailAuthor.Text =
            $"作者：{newRow.Author} <{newRow.AuthorEmail}> · {newRow.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        this.DetailCommitter.Text =
            $"提交者：{newRow.Committer} · {newRow.CommitterTime.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        this.DetailParents.Text = newRow.Parents.Length == 0
            ? "父提交：无（根提交）"
            : "父提交：" + string.Join("  ", newRow.Parents.Select(p => p[..7]));
        this.DetailRefs.Text = newRow.Refs.Length == 0
            ? "引用：无"
            : "引用：" + string.Join("  ", newRow.Refs);
        this.DetailBody.Text = string.IsNullOrWhiteSpace(newRow.Body) ? "（无正文）" : newRow.Body;

        this.ClampDiffLayer();
        _ = this.LoadDiffAsync(newRow);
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
