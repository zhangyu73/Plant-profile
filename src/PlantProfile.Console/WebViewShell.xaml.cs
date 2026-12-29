using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace PlantProfile.Console;

public partial class WebViewShell : Window
{
    private readonly string _target;

    /// <summary>
    /// 打开 WebView2 (Chromium 内核) 窗口加载指定 HTML。
    /// target 可为本地 HTML 文件绝对路径、file:/// URI 或 https:// URL。
    /// 为空时默认加载随包输出的 edge-console-prototype.html。
    /// </summary>
    public WebViewShell(string? target = null)
    {
        InitializeComponent();
        _target = ResolveTarget(target);
    }

    private static string ResolveTarget(string? target)
    {
        if (!string.IsNullOrWhiteSpace(target))
        {
            // 已经是 URL 形式直接用
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                return target;
            }
            // 本地文件路径转 file:/// URI
            var full = Path.GetFullPath(target);
            return new Uri(full).AbsoluteUri;
        }

        // 默认加载随包输出的设计原型
        var defaultPath = Path.Combine(AppContext.BaseDirectory, "Content", "edge-console-prototype.html");
        return File.Exists(defaultPath) ? new Uri(defaultPath).AbsoluteUri : "about:blank";
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        // 初始化 WebView2 内核(使用固定用户数据目录,避免与其它实例冲突)
        var env = await CoreWebView2Environment.CreateAsync(
            browserExecutableFolder: null,
            userDataFolder: Path.Combine(AppContext.BaseDirectory, "WebView2Data"));
        await WebView.EnsureCoreWebView2Async(env);

        // 内核就绪后导航
        WebView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
        WebView.CoreWebView2.SourceChanged += (_, _) => UpdateNavButtons();
        WebView.CoreWebView2.HistoryChanged += (_, _) => UpdateNavButtons();

        // 允许打开开发者工具、禁用浏览器缩放抖动
        WebView.CoreWebView2.Settings.AreDevToolsEnabled = true;
        WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;

        WebView.CoreWebView2.Navigate(_target);
        KernelTag.Text = $"Chromium · WebView2 · {WebView.CoreWebView2.Environment.BrowserVersionString}";
        UpdateNavButtons();
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        UpdateNavButtons();
        if (!e.IsSuccess)
        {
            Title = $"边缘采集控制台 - 导航失败 ({e.WebErrorStatus})";
        }
    }

    private void UpdateNavButtons()
    {
        if (WebView.CoreWebView2 is null) return;
        BtnBack.IsEnabled = WebView.CoreWebView2.CanGoBack;
        BtnForward.IsEnabled = WebView.CoreWebView2.CanGoForward;
        Title = $"边缘采集控制台 (WebView2) - {WebView.CoreWebView2.Source}";
    }

    private void BtnBackClick(object sender, RoutedEventArgs e) => WebView.CoreWebView2?.GoBack();
    private void BtnForwardClick(object sender, RoutedEventArgs e) => WebView.CoreWebView2?.GoForward();
    private void BtnReloadClick(object sender, RoutedEventArgs e) => WebView.CoreWebView2?.Reload();

    private void BtnDevToolsClick(object sender, RoutedEventArgs e)
    {
        WebView.CoreWebView2?.OpenDevToolsWindow();
    }
}
