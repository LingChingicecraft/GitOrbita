using System;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace GitOrbita.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        this.InitializeComponent();

        var bridge = App.Bridge;
        if (bridge is null)
        {
            this.StatusBridge.Text = "桥接：未启动";
            this.EnclaveUrlText.Text = "桥接：未启动";
            this.OpenEnclaveButton.IsEnabled = false;
            return;
        }

        this.StatusBridge.Text = $"桥接：{new Uri(bridge.PageUrl).Port}";
        this.EnclaveUrlText.Text = bridge.PageUrl;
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
