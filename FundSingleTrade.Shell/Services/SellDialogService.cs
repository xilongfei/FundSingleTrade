using CommunityToolkit.Mvvm.ComponentModel;
using MaterialDesignThemes.Wpf;

namespace FundSingleTrade.Shell.Services;

/// <summary>卖出交易对话框中输入的卖出日期、份额和手续费。</summary>
public sealed partial class SellDialogModel : ObservableObject
{
    /// <summary>该笔交易的买入份额，用于显示与校验卖出上限。</summary>
    public decimal BoughtShares { get; }

    /// <summary>买入份额的文本形式，供只读展示。</summary>
    public string BoughtSharesText => BoughtShares.ToString("0.####");

    /// <summary>可选卖出日期上限：昨天（今天净值还没更新）。</summary>
    public DateTime? MaxSellDate { get; } = DateTime.Today.AddDays(-1);

    /// <summary>卖出日期，默认昨天。</summary>
    [ObservableProperty] private DateTime sellDate;

    /// <summary>卖出份额，默认全部买入份额。</summary>
    [ObservableProperty] private decimal sellShares;

    /// <summary>卖出手续费，默认 0。</summary>
    [ObservableProperty] private decimal sellFee;

    public SellDialogModel(decimal boughtShares)
    {
        BoughtShares = boughtShares;
        sellShares = boughtShares;
        sellDate = DateTime.Today.AddDays(-1);
    }
}

/// <summary>向视图模型提供卖出交易输入对话框。</summary>
public interface ISellDialogService
{
    /// <summary>显示卖出输入框，用户取消时返回 null。</summary>
    Task<SellDialogModel?> ShowAsync(decimal boughtShares);
}

/// <summary>通过 Material Design DialogHost 显示卖出交易输入对话框。</summary>
public sealed class SellDialogService : ISellDialogService
{
    /// <summary>显示卖出份额/日期/手续费输入框，取消返回 null。</summary>
    public async Task<SellDialogModel?> ShowAsync(decimal boughtShares)
    {
        var result = await DialogHost.Show(new SellDialogModel(boughtShares), "RootDialog");
        return result as SellDialogModel;
    }
}
