using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace GitOrbita.Desktop;

public partial class MainWindow : Window
{
    private bool starMapAttached;

    public MainWindow()
    {
        this.InitializeComponent();

        var bridge = App.Bridge;
        if (bridge is null)
        {
            this.StatusBridge.Text = "桥接：未启动";
            this.ShowStarMapFallback("桥接未启动：星图无法加载。");
            this.OpenEnclaveButton.IsEnabled = false;
            return;
        }

        this.StatusBridge.Text = $"桥接：{new Uri(bridge.PageUrl).Port}";

        // The native WebView is created lazily: only when the star-map tab is selected.
        this.MainTabs.SelectionChanged += (_, _) => this.TryAttachStarMap();
        this.Opened += (_, _) => this.TryAttachStarMap();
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
