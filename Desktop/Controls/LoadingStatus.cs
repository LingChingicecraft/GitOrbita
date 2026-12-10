using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using GitOrbita.Desktop.Theme;

namespace GitOrbita.Desktop.Controls;

/// <summary>
/// Shared loading status: status text plus a delayed looping bar.
/// The bar appears only after a short delay so fast operations do not flash.
/// </summary>
public sealed class LoadingStatus : UserControl
{
    private static readonly TimeSpan ShowDelay = TimeSpan.FromMilliseconds(180);

    private readonly TextBlock textBlock;
    private readonly LoopingLoadingBar bar;
    private readonly DispatcherTimer delayTimer;
    private bool loading;

    public LoadingStatus()
    {
        this.textBlock = new TextBlock
        {
            Foreground = ThemeManager.Brush("TextMuted"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        this.bar = new LoopingLoadingBar
        {
            Width = 96,
            Height = 6,
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        this.delayTimer = new DispatcherTimer
        {
            Interval = ShowDelay,
        };
        this.delayTimer.Tick += (_, _) =>
        {
            this.delayTimer.Stop();
            if (this.loading)
            {
                this.bar.IsVisible = true;
            }
        };

        ThemeManager.Changed += (_, _) =>
        {
            this.textBlock.Foreground = ThemeManager.Brush("TextMuted");
        };

        this.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                this.textBlock,
                this.bar,
            },
        };
    }

    public string Text
    {
        get => this.textBlock.Text ?? string.Empty;
        set => this.textBlock.Text = value;
    }

    public bool IsLoading => this.loading;

    public void Begin(string message)
    {
        this.loading = true;
        this.textBlock.Text = message;
        this.bar.IsVisible = false;
        this.delayTimer.Stop();
        this.delayTimer.Start();
    }

    public void Complete(string message)
    {
        this.loading = false;
        this.delayTimer.Stop();
        this.bar.IsVisible = false;
        this.textBlock.Text = message;
    }

    public void Fail(string message) => this.Complete(message);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        this.loading = false;
        this.delayTimer.Stop();
        this.bar.IsVisible = false;
        base.OnDetachedFromVisualTree(e);
    }
}
