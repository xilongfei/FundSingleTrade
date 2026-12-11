using MaterialDesignThemes.Wpf;

namespace FundSingleTrade.Shell.Services;

/// <summary>确认弹窗中显示的标题和说明。</summary>
public sealed record ConfirmationDialogModel(string Title, string Message);

/// <summary>纯通知弹窗中显示的标题和说明。</summary>
public sealed record InfoDialogModel(string Title, string Message);

/// <summary>窗口关闭时弹出的三选项（退出程序/最小化到托盘/取消）对话框模型。</summary>
public sealed record ExitDialogModel(string Title, string Message)
{
    /// <summary>是否勾选了“不再提示”，下次关闭窗口直接按本次选择执行。</summary>
    public bool DontAskAgain { get; set; }
}

/// <summary>通过 Material Design DialogHost 显示主题化的确认弹窗。</summary>
public sealed class ConfirmationDialogService : IConfirmationDialogService
{
    /// <summary>显示确认/取消弹窗，只有明确确认才返回 true。</summary>
    public async Task<bool> ConfirmAsync(string title, string message)
    {
        var result = await DialogHost.Show(new ConfirmationDialogModel(title, message), "RootDialog");
        return result is true || result is string value && bool.TryParse(value, out var confirmed) && confirmed;
    }

    /// <summary>显示只有“确定”按钮的纯通知弹窗。</summary>
    public async Task ShowInfoAsync(string title, string message)
    {
        await DialogHost.Show(new InfoDialogModel(title, message), "RootDialog");
    }
}

/// <summary>向视图模型提供异步确认操作。</summary>
public interface IConfirmationDialogService
{
    Task<bool> ConfirmAsync(string title, string message);
    /// <summary>显示纯通知弹窗（单“确定”按钮）。</summary>
    Task ShowInfoAsync(string title, string message);
}
