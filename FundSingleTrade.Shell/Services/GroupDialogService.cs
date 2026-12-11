using CommunityToolkit.Mvvm.ComponentModel;
using MaterialDesignThemes.Wpf;

namespace FundSingleTrade.Shell.Services;

/// <summary>重命名分组对话框中输入的新分组名。</summary>
public sealed partial class RenameCategoryDialogModel : ObservableObject
{
    /// <summary>新分组名，初始为当前分组名。</summary>
    [ObservableProperty] private string name;

    /// <summary>以当前分组名初始化输入框。</summary>
    public RenameCategoryDialogModel(string currentName)
    {
        name = currentName;
    }
}

/// <summary>向视图模型提供分组重命名输入对话框。</summary>
public interface IRenameCategoryDialogService
{
    /// <summary>显示重命名输入框，用户取消时返回 null。</summary>
    Task<RenameCategoryDialogModel?> ShowAsync(string currentName);
}

/// <summary>通过 Material Design DialogHost 显示分组重命名对话框。</summary>
public sealed class RenameCategoryDialogService : IRenameCategoryDialogService
{
    /// <summary>显示重命名输入框，取消返回 null。</summary>
    public async Task<RenameCategoryDialogModel?> ShowAsync(string currentName)
    {
        var result = await DialogHost.Show(new RenameCategoryDialogModel(currentName), "RootDialog");
        return result as RenameCategoryDialogModel;
    }
}

/// <summary>移动基金对话框中可选的目标分组。</summary>
public sealed partial class MoveFundDialogModel : ObservableObject
{
    /// <summary>可选目标分组列表（含“未分组”），使用具体 List 以保证 ListBox 选择同步可靠。</summary>
    public List<string> Options { get; }

    /// <summary>当前选中的目标分组。</summary>
    [ObservableProperty] private string? selectedOption;

    /// <summary>以选项列表和当前分组初始化对话框。</summary>
    public MoveFundDialogModel(List<string> options, string? current)
    {
        Options = options;
        selectedOption = current;
    }
}

/// <summary>向视图模型提供基金移动对话框。</summary>
public interface IMoveFundDialogService
{
    /// <summary>显示目标分组选择框，用户取消时返回 null。</summary>
    Task<MoveFundDialogModel?> ShowAsync(List<string> options, string? current);
}

/// <summary>通过 Material Design DialogHost 显示基金移动对话框。</summary>
public sealed class MoveFundDialogService : IMoveFundDialogService
{
    /// <summary>显示目标分组选择框，取消返回 null。</summary>
    public async Task<MoveFundDialogModel?> ShowAsync(List<string> options, string? current)
    {
        var result = await DialogHost.Show(new MoveFundDialogModel(options, current), "RootDialog");
        return result as MoveFundDialogModel;
    }
}
