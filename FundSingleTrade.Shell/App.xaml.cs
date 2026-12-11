using FundSingleTrade.Shell.Data;
using FundSingleTrade.Shell.Services;
using System.Drawing;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace FundSingleTrade.Shell;

/// <summary>应用入口；启动时读取用户设置并应用主题，并管理系统托盘图标。</summary>
public partial class App : Application
{
    private Forms.NotifyIcon? _notifyIcon;
    private bool _allowClose;

    /// <summary>是否允许窗口真正关闭；托盘模式下关闭按钮仅隐藏窗口。</summary>
    public bool AllowClose => _allowClose;

    /// <summary>初始化持久化主题后启动主窗口，并创建系统托盘图标。</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        // 兜底：模板渲染、绑定等发生在 UI 线程的异常，业务方法里的 try/catch 捕获不到，
        // 默认会直接结束进程；这里统一拦截并展示完整异常信息，方便定位问题。
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        // 清理上次自动更新残留的 .old 备份和临时安装包，避免占用磁盘。
        UpdateService.CleanupLeftovers();
        ThemeManager.Apply(UserPreferencesStore.Load());
        base.OnStartup(e);
        InitializeTrayIcon();
    }

    /// <summary>兜底处理未捕获的 UI 线程异常：弹出异常类型、消息和堆栈，并阻止程序直接退出。</summary>
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.ToString(), "程序发生错误", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    /// <summary>退出前释放托盘图标，避免进程结束后图标残留。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        DisposeTrayIcon();
        base.OnExit(e);
    }

    /// <summary>显示主窗口并置于前台。</summary>
    public void ShowMainWindow()
    {
        var window = MainWindow;
        if (window is null)
            return;
        window.Show();
        window.WindowState = WindowState.Normal;
        window.Activate();
    }

    /// <summary>真正退出应用：允许窗口关闭并结束进程。</summary>
    public void ExitApplication()
    {
        _allowClose = true;
        DisposeTrayIcon();
        Shutdown();
    }

    /// <summary>创建托盘图标、右键菜单及双击行为。</summary>
    private void InitializeTrayIcon()
    {
        var icon = Environment.ProcessPath is { Length: > 0 } path
            ? Icon.ExtractAssociatedIcon(path)
            : null;
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = icon ?? SystemIcons.Application,
            Text = "基金管家",
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("显示主界面", null, (_, _) => ShowMainWindow());
        menu.Items.Add("恢复关闭提示", null, (_, _) => RestoreClosePrompt());
        menu.Items.Add("退出", null, (_, _) => ExitApplication());
        _notifyIcon.ContextMenuStrip = menu;
    }

    /// <summary>清除记住的关闭方式，让下次关闭窗口时重新弹出三选项对话框。</summary>
    private static async void RestoreClosePrompt()
    {
        try
        {
            var preferences = UserPreferencesStore.Load();
            preferences.CloseAction = null;
            await UserPreferencesStore.SaveAsync(preferences);
        }
        catch
        {
            // 托盘入口失败时静默忽略，不影响其它操作。
        }
    }

    /// <summary>隐藏并释放托盘图标。</summary>
    private void DisposeTrayIcon()
    {
        if (_notifyIcon is null)
            return;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _notifyIcon = null;
    }
}
