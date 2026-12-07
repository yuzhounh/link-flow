using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LinkFlow;

/// <summary>Tray icon, tray menu actions and main window lifetime.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly AppPaths _paths;
    private readonly LinkFlowServer _server;
    private readonly bool _devTools;
    private readonly NotifyIcon _icon;
    private readonly TrayMenu _menu;
    private readonly ToolStripMenuItem _autostartItem;
    private MainWindow? _window;
    private bool _useBrowser;
    private bool _exiting;

    public TrayContext(AppPaths paths, LinkFlowServer server, bool devTools)
    {
        _paths = paths;
        _server = server;
        _devTools = devTools;

        _menu = new TrayMenu();
        _menu.AddItem("打开 LinkFlow", ShowMainWindow);
        _menu.AddItem("在浏览器中打开", () => WinShell.OpenUrl(_server.PcUrl));
        _menu.AddItem("复制连接地址", CopyPhoneUrl);
        _menu.AddItem("打开文件接收目录", OpenFilesFolder);
        _menu.AddItem("查看运行日志", OpenLog);
        _menu.AddSeparator();
        _autostartItem = _menu.AddItem("开机自启动", ToggleAutostart);
        _menu.AddSeparator();
        _menu.AddItem("退出", Exit);
        _menu.Opening += (_, _) => _menu.SetChecked(_autostartItem, Autostart.IsEnabled());

        _icon = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = $"LinkFlow v{AppInfo.Version} (端口: {_server.Port})",
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowMainWindow();
        };
        _icon.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) _menu.Show(); };
        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowMainWindow();
        };

        ShowMainWindow();
    }

    private Icon LoadTrayIcon()
    {
        try
        {
            if (File.Exists(_paths.IconPath)) return new Icon(_paths.IconPath, SystemInformation.SmallIconSize);
        }
        catch (Exception ex)
        {
            AppLog.Warn("LinkFlow.Tray", "Failed to load tray icon", ex);
        }
        return SystemIcons.Application;
    }

    public void ShowMainWindow()
    {
        if (_exiting) return;
        if (_useBrowser)
        {
            WinShell.OpenUrl(_server.PcUrl);
            return;
        }
        if (_window == null || _window.IsDisposed)
        {
            _window = new MainWindow(_paths, _server.PcUrl, _devTools);
            _window.WebViewUnavailable += OnWebViewUnavailable;
            _window.SessionEnding += OnSessionEnding;
        }
        _window.ShowAndActivate();
    }

    private void OnWebViewUnavailable(Exception ex)
    {
        AppLog.Error("LinkFlow.Tray", "WebView2 is unavailable; falling back to the default browser", ex);
        _useBrowser = true;
        _window?.Hide();
        ShowBalloon("未能加载 WebView2 运行时，已改用默认浏览器打开 LinkFlow。", ToolTipIcon.Warning);
        WinShell.OpenUrl(_server.PcUrl);
    }

    private void CopyPhoneUrl()
    {
        try
        {
            string url = _server.PhoneUrl;
            Clipboard.SetDataObject(url, true, 10, 50);
            ShowBalloon($"连接地址已复制到剪贴板:\n{url}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("LinkFlow.Tray", "Failed to copy phone URL", ex);
        }
    }

    private void OpenFilesFolder() =>
        WinShell.OpenFolder(Path.Combine(_paths.FilesDir, DateTime.Now.ToString("yyyy-MM")));

    private void OpenLog()
    {
        string? path = AppLog.FilePath;
        if (path != null && File.Exists(path))
        {
            WinShell.OpenUrl(path);
            return;
        }
        ShowBalloon("暂时无法打开运行日志。", ToolTipIcon.Warning);
    }

    private void ToggleAutostart()
    {
        bool enable = !Autostart.IsEnabled();
        if (Autostart.Set(enable)) ShowBalloon(enable ? "已开启开机自启动" : "已关闭开机自启动");
    }

    private void ShowBalloon(string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        try
        {
            _icon.ShowBalloonTip(2500, "LinkFlow", text, icon);
        }
        catch
        {
            // Ignore.
        }
    }

    public void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            if (_window != null && !_window.IsDisposed) _window.CloseForExit();
        }
        catch
        {
            // Ignore.
        }
        _icon.Visible = false;
        ExitThread();
    }

    private void OnSessionEnding()
    {
        if (_exiting) return;
        _exiting = true;
        _icon.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icon.Dispose();
            _menu.Dispose();
            if (_window != null && !_window.IsDisposed) _window.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LinkFlow";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) != null;
        }
        catch
        {
            return false;
        }
    }

    public static bool Set(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enable) key.SetValue(ValueName, $"\"{Application.ExecutablePath}\"");
            else key.DeleteValue(ValueName, false);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("LinkFlow.Tray", "Failed to update autostart", ex);
            return false;
        }
    }
}

/// <summary>Existing tray commands presented with the 12/6 DIP WPF menu style.</summary>
internal sealed class TrayMenu : RoundedTrayMenu
{
    public ToolStripMenuItem AddItem(string text, Action onClick)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += (_, _) => onClick();
        Items.Add(item);
        return item;
    }
    public void AddSeparator() => Items.Add(new ToolStripSeparator());
    public void SetChecked(ToolStripItem item, bool isChecked)
    {
        if (item is ToolStripMenuItem menuItem) menuItem.Checked = isChecked;
    }
}
