using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FundSingleTrade.Shell.Data;
using FundSingleTrade.Shell.Services;
using MaterialDesignThemes.Wpf;
using Microsoft.EntityFrameworkCore;

namespace FundSingleTrade.Shell.ViewModels;

/// <summary>主题强调色候选项。</summary>
public sealed record AccentChoice(string Name, string Hex);

/// <summary>显示单只基金及其所选日期区间的涨跌幅。</summary>
public partial class FundListItem : ObservableObject
{
    [ObservableProperty] private Fund fund = null!;
    [ObservableProperty] private decimal? periodChange;
    [ObservableProperty] private DateTime periodStart;
    [ObservableProperty] private DateTime periodEnd;
    public string DisplayName => $"{Fund.Name}  ({Fund.Code})";
    /// <summary>分组名称；未分组时显示“未分组”。</summary>
    public string GroupName => Fund.Category?.Name ?? "未分组";
    public string ChangeText => PeriodChange is null ? "暂无区间数据" : $"{PeriodChange:+0.00;-0.00;0.00}%";
    public Brush ChangeBrush => Application.Current?.Resources[
        PeriodChange is < 0 ? "NegativeChangeBrush" : "PositiveChangeBrush"] as Brush
        ?? (PeriodChange is < 0 ? Brushes.ForestGreen : Brushes.Firebrick);
    public string PeriodText => $"{PeriodStart:MM-dd} 至 {PeriodEnd:MM-dd}";
    partial void OnPeriodChangeChanged(decimal? value)
    {
        OnPropertyChanged(nameof(ChangeText));
        OnPropertyChanged(nameof(ChangeBrush));
    }
    public void RefreshAppearance() => OnPropertyChanged(nameof(ChangeBrush));
    partial void OnPeriodStartChanged(DateTime value) => OnPropertyChanged(nameof(PeriodText));
    partial void OnPeriodEndChanged(DateTime value) => OnPropertyChanged(nameof(PeriodText));
}

/// <summary>将交易本金、估值日净值和持有收益组织为表格行。</summary>
public sealed class TradeSummary
{
    public int TradeId { get; init; }
    public DateTime TradeDate { get; init; }
    public decimal Amount { get; init; }
    public decimal? UnitPrice { get; init; }
    public decimal? LatestReturnPercent { get; init; }
    public decimal? LatestProfit { get; init; }
    public DateTime? ValuationDate { get; init; }
    public bool IsSold { get; init; }
    public DateTime? SellDate { get; init; }
    public decimal? SellAmount { get; init; }
    /// <summary>卖出手续费（默认 0，仅展示，不计入单笔收益）。</summary>
    public decimal? SellFee { get; init; }
    /// <summary>份额：持有行显示买入份额，归档行显示卖出份额。</summary>
    public decimal? Shares { get; init; }
    /// <summary>份额文本。</summary>
    public string SharesText => Shares?.ToString("N2") ?? "—";
    public string ReturnText => LatestReturnPercent is null ? "缺少买入净值/最新净值" : $"{LatestReturnPercent:+0.00;-0.00;0.00}%";
    public string ProfitText => LatestProfit is null ? "—" : $"{LatestProfit:+#,##0.00;-#,##0.00;0.00}";
    public string ValuationText => ValuationDate?.ToString("yyyy-MM-dd") ?? "—";
    /// <summary>卖出日期文本。</summary>
    public string SellDateText => SellDate?.ToString("yyyy-MM-dd") ?? "—";
    /// <summary>卖出总金额文本；有手续费时在金额后追加显示。</summary>
    public string SellAmountText => SellAmount is null
        ? "—"
        : SellFee is > 0
            ? $"{SellAmount.Value:N2}（手续费 {SellFee.Value:N2}）"
            : SellAmount.Value.ToString("N2");
    /// <summary>单笔卖出收益（不含手续费）。</summary>
    public decimal? SoldProfit => SellAmount is null ? null : SellAmount - Amount;
    /// <summary>单笔卖出收益文本。</summary>
    public string SoldProfitText => SoldProfit is null ? "—" : $"{SoldProfit:+#,##0.00;-#,##0.00;0.00}";
    /// <summary>卖出收益着色画刷（正红负绿）。</summary>
    public Brush SoldProfitBrush => Application.Current?.Resources[
        SoldProfit is < 0 ? "NegativeChangeBrush" : "PositiveChangeBrush"] as Brush
        ?? (SoldProfit is < 0 ? Brushes.ForestGreen : Brushes.Firebrick);
}

/// <summary>主窗口视图模型，管理基金、交易、图表区间和用户偏好。</summary>
public partial class MainViewModel : ObservableObject
{
    private readonly FundDataService _dataService = new();
    private readonly UpdateService _updateService = new();
    private readonly IConfirmationDialogService _confirmationDialogService;
    private readonly ISellDialogService _sellDialogService;
    private readonly IRenameCategoryDialogService _renameCategoryDialogService;
    private readonly IMoveFundDialogService _moveFundDialogService;
    private readonly UserPreferences _preferences;
    private readonly SemaphoreSlim _preferencesSaveLock = new(1, 1);
    private bool _isReloadingFunds;
    private bool _suppressSelectionSync;
    private bool _suppressPeriodRangeSync;
    private bool _updatePromptShown;
    private readonly HashSet<(int FundId, DateTime Start, DateTime End, DateTime SyncDate)> _completedHistoricalSyncs = [];
    private decimal _globalHoldingAmount;
    private decimal _globalHoldingProfit;
    private decimal _globalSoldProfit;

    /// <summary>当前程序版本，与 csproj 中的 AssemblyVersion 保持一致。</summary>
    private static readonly Version CurrentVersion =
        Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0, 0);

    /// <summary>状态栏显示的当前版本，例如 v1.0.0.0。</summary>
    public string CurrentVersionText => $"v{CurrentVersion}";

    /// <summary>是否已过当日 15:00 交易截止。</summary>
    private static bool IsPastTradeCutoff => DateTime.Now.Hour >= 15;

    /// <summary>已过 15:00 时提醒文字使用的醒目画刷。</summary>
    private static readonly SolidColorBrush WarningBrush = new(Color.FromRgb(0xEA, 0x58, 0x0C));

    public ObservableCollection<FundListItem> Funds { get; } = new();
    public ObservableCollection<FundQuote> SelectedQuotes { get; } = new();
    public ObservableCollection<TradeSummary> SelectedTrades { get; } = new();
    public ObservableCollection<TradeSummary> ArchivedTrades { get; } = new();
    public ObservableCollection<string> CategoryNames { get; } = new();
    public IReadOnlyList<string> ThemeModes { get; } = ["跟随系统", "浅色", "深色"];
    public IReadOnlyList<AccentChoice> AccentChoices { get; } =
    [
        new("蓝色", "#2563EB"),
        new("靛蓝", "#4F46E5"),
        new("紫色", "#7C3AED"),
        new("青色", "#0891B2"),
        new("绿色", "#16A34A"),
        new("橙色", "#EA580C"),
        new("玫红", "#DB2777")
    ];

    [ObservableProperty] private FundListItem? selectedFund;
    [ObservableProperty] private DateTime periodStart = DateTime.Today.AddMonths(-1);
    [ObservableProperty] private DateTime periodEnd = DateTime.Today.AddDays(-1);
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string statusMessage = "准备就绪";
    [ObservableProperty] private string newFundCode = string.Empty;
    [ObservableProperty] private string newFundCategory = string.Empty;
    [ObservableProperty] private DateTime newTradeDate = IsPastTradeCutoff ? DateTime.Today.AddDays(1) : DateTime.Today;
    [ObservableProperty] private decimal newTradeAmount;
    [ObservableProperty] private string themeMode;
    [ObservableProperty] private string accentColor;

    /// <summary>交易日期附近的截止提醒文字。</summary>
    public string TradeDateHint => IsPastTradeCutoff
        ? "已过 15:00，默认顺延至下一交易日"
        : "15:00 前买入计入当日净值";

    /// <summary>交易日期提醒文字的画刷；过截止后高亮显示。</summary>
    public Brush TradeDateHintBrush => IsPastTradeCutoff
        ? WarningBrush
        : (Application.Current?.Resources["SecondaryText"] as Brush) ?? Brushes.Gray;

    public string ValuationDateText => SelectedQuotes.Where(x => x.QuoteDate.Date <= DateTime.Today.AddDays(-1))
        .OrderByDescending(x => x.QuoteDate).Select(x => x.QuoteDate.ToString("yyyy-MM-dd")).FirstOrDefault() ?? "暂无净值";

    /// <summary>全部基金的持有金额合计文本。</summary>
    public string GlobalHoldingAmountText => _globalHoldingAmount.ToString("N2");

    /// <summary>全部基金的持有盈亏合计文本（正数带加号，负数带减号）。</summary>
    public string GlobalHoldingProfitText => $"{_globalHoldingProfit:+#,##0.00;-#,##0.00;0.00}";

    /// <summary>全部基金持有盈亏合计的着色画刷（正红负绿）。</summary>
    public Brush GlobalHoldingProfitBrush => Application.Current?.Resources[
        _globalHoldingProfit < 0 ? "NegativeChangeBrush" : "PositiveChangeBrush"] as Brush
        ?? (_globalHoldingProfit < 0 ? Brushes.ForestGreen : Brushes.Firebrick);

    /// <summary>全部基金的已卖出收益合计文本。</summary>
    public string GlobalSoldProfitText => $"{_globalSoldProfit:+#,##0.00;-#,##0.00;0.00}";

    /// <summary>全部基金已卖出收益合计的着色画刷（正红负绿）。</summary>
    public Brush GlobalSoldProfitBrush => Application.Current?.Resources[
        _globalSoldProfit < 0 ? "NegativeChangeBrush" : "PositiveChangeBrush"] as Brush
        ?? (_globalSoldProfit < 0 ? Brushes.ForestGreen : Brushes.Firebrick);

    /// <summary>当前选中基金的持有金额合计文本。</summary>
    public string SelectedHoldingAmountText => SelectedTrades.Sum(x => x.Amount).ToString("N2");

    /// <summary>当前选中基金的持有盈亏合计文本；缺少净值的交易按 0 计。</summary>
    public string SelectedHoldingProfitText =>
        $"{SelectedTrades.Sum(x => x.LatestProfit ?? 0m):+#,##0.00;-#,##0.00;0.00}";

    /// <summary>当前选中基金持有盈亏合计的着色画刷（正红负绿）。</summary>
    public Brush SelectedHoldingProfitBrush => Application.Current?.Resources[
        SelectedTrades.Sum(x => x.LatestProfit ?? 0m) < 0 ? "NegativeChangeBrush" : "PositiveChangeBrush"] as Brush
        ?? (SelectedTrades.Sum(x => x.LatestProfit ?? 0m) < 0 ? Brushes.ForestGreen : Brushes.Firebrick);

    /// <summary>当前选中基金的已卖出收益合计文本。</summary>
    public string SelectedSoldProfitText =>
        $"{ArchivedTrades.Sum(x => x.SoldProfit ?? 0m):+#,##0.00;-#,##0.00;0.00}";

    /// <summary>当前选中基金已卖出收益合计的着色画刷（正红负绿）。</summary>
    public Brush SelectedSoldProfitBrush => Application.Current?.Resources[
        ArchivedTrades.Sum(x => x.SoldProfit ?? 0m) < 0 ? "NegativeChangeBrush" : "PositiveChangeBrush"] as Brush
        ?? (ArchivedTrades.Sum(x => x.SoldProfit ?? 0m) < 0 ? Brushes.ForestGreen : Brushes.Firebrick);

    /// <summary>按持有/已卖出两类交易累计单只基金的三项统计值。</summary>
    private static (decimal HoldingAmount, decimal HoldingProfit, decimal SoldProfit) ComputeFundMetrics(Fund fund)
    {
        var latest = fund.Quotes.Where(x => x.QuoteDate.Date <= DateTime.Today)
            .OrderByDescending(x => x.QuoteDate).FirstOrDefault();
        decimal holdingAmount = 0m, holdingProfit = 0m, soldProfit = 0m;
        foreach (var trade in fund.Trades)
        {
            // 已卖出交易只累计单笔收益（卖出金额 − 投入金额）。
            if (trade.IsSold)
            {
                if (trade.SellAmount is decimal sell)
                    soldProfit += sell - trade.Amount;
                continue;
            }
            holdingAmount += trade.Amount;
            if (latest is null) continue;
            var purchasePrice = trade.UnitPrice ?? fund.Quotes
                .Where(x => x.QuoteDate.Date <= trade.TradeDate.Date && x.QuoteDate.Date >= trade.TradeDate.Date.AddDays(-15))
                .OrderByDescending(x => x.QuoteDate)
                .Select(x => (decimal?)x.NetValue).FirstOrDefault();
            if (purchasePrice is not > 0) continue;
            if (trade.TradeDate.Date == latest.QuoteDate.Date) continue; // 同日无持有收益
            var shares = trade.Shares ?? (trade.Amount / purchasePrice.Value);
            holdingProfit += shares * latest.NetValue - trade.Amount;
        }
        return (holdingAmount, holdingProfit, soldProfit);
    }

    /// <summary>重新汇总所有基金的三项统计值，并通知界面上对应的文本与画刷。</summary>
    private void RecomputeGlobalSummary()
    {
        decimal holdingAmount = 0m, holdingProfit = 0m, soldProfit = 0m;
        foreach (var item in Funds)
        {
            var metrics = ComputeFundMetrics(item.Fund);
            holdingAmount += metrics.HoldingAmount;
            holdingProfit += metrics.HoldingProfit;
            soldProfit += metrics.SoldProfit;
        }
        _globalHoldingAmount = holdingAmount;
        _globalHoldingProfit = holdingProfit;
        _globalSoldProfit = soldProfit;
        OnPropertyChanged(nameof(GlobalHoldingAmountText));
        OnPropertyChanged(nameof(GlobalHoldingProfitText));
        OnPropertyChanged(nameof(GlobalHoldingProfitBrush));
        OnPropertyChanged(nameof(GlobalSoldProfitText));
        OnPropertyChanged(nameof(GlobalSoldProfitBrush));
    }

    public MainViewModel(
        IConfirmationDialogService confirmationDialogService,
        ISellDialogService sellDialogService,
        IRenameCategoryDialogService renameCategoryDialogService,
        IMoveFundDialogService moveFundDialogService)
    {
        _confirmationDialogService = confirmationDialogService;
        _sellDialogService = sellDialogService;
        _renameCategoryDialogService = renameCategoryDialogService;
        _moveFundDialogService = moveFundDialogService;
        // 启动时读回与数据库同目录的主题记忆，首次运行则采用默认值。
        _preferences = UserPreferencesStore.Load();
        themeMode = _preferences.ThemeMode;
        accentColor = _preferences.AccentColor;
        SelectedQuotes.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ValuationDateText));
        _ = InitializeAsync();
        // 后台静默检查更新，延迟执行且不阻塞主界面初始化。
        _ = CheckUpdateOnStartupAsync();
    }

    /// <summary>主题选择变化时立即更新界面并保存偏好。</summary>
    partial void OnThemeModeChanged(string value)
    {
        ApplyAppearance();
        foreach (var fund in Funds)
            fund.RefreshAppearance();
    }

    /// <summary>强调色选择变化时立即更新界面并保存偏好。</summary>
    partial void OnAccentColorChanged(string value) => ApplyAppearance();

    /// <summary>立即应用当前外观设置，并串行保存到本地。</summary>
    private void ApplyAppearance()
    {
        _preferences.ThemeMode = ThemeMode;
        _preferences.AccentColor = AccentColor;
        ThemeManager.Apply(_preferences);
        _ = SaveAppearancePreferencesAsync();
    }

    /// <summary>串行保存偏好，避免快速切换时多个文件写入互相覆盖。</summary>
    private async Task SaveAppearancePreferencesAsync()
    {
        await _preferencesSaveLock.WaitAsync();
        try
        {
            await UserPreferencesStore.SaveAsync(_preferences);
            StatusMessage = "界面外观偏好已保存。";
        }
        catch (IOException ex)
        {
            StatusMessage = $"界面外观已应用，但设置文件保存失败：{ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            StatusMessage = $"界面外观已应用，但没有权限保存设置：{ex.Message}";
        }
        finally
        {
            _preferencesSaveLock.Release();
        }
    }

    /// <summary>切换基金时同步更新图表净值和交易汇总。</summary>
    partial void OnSelectedFundChanged(FundListItem? value)
    {
        SelectedQuotes.Clear();
        SelectedTrades.Clear();
        ArchivedTrades.Clear();
        OnPropertyChanged(nameof(ValuationDateText));
        if (value is null) return;
        _suppressPeriodRangeSync = true;
        try
        {
            PeriodStart = value.PeriodStart;
            PeriodEnd = value.PeriodEnd;
        }
        finally
        {
            _suppressPeriodRangeSync = false;
        }
        foreach (var quote in value.Fund.Quotes.OrderBy(x => x.QuoteDate))
            SelectedQuotes.Add(quote);
        UpdateTradeSummaries(value.Fund);
        if (!_isReloadingFunds && !_suppressSelectionSync)
            _ = EnsureSelectedFundCurrentAsync(value);
    }

    /// <summary>启动时只检查并同步当前选中的基金，不批量请求其他基金。</summary>
    private async Task InitializeAsync()
    {
        await LoadAsync();
        if (SelectedFund is not null)
            await EnsureSelectedFundCurrentAsync(SelectedFund);
    }

    /// <summary>在系统浏览器中打开项目的 GitHub 开源主页。</summary>
    [RelayCommand]
    private void OpenGitHub()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/xilongfei/FundSingleTrade")
            {
                UseShellExecute = true
            });
            StatusMessage = "已在浏览器中打开 GitHub 主页。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开 GitHub 失败：{ex.Message}";
        }
    }

    /// <summary>手动检查更新：提示最新版本，并在确认后下载替换当前 exe。</summary>
    [RelayCommand]
    private async Task CheckUpdateAsync()
    {
        try
        {
            StatusMessage = "正在检查更新…";
            using var checkTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var latest = await _updateService.GetLatestReleaseAsync(checkTimeout.Token);
            if (latest is null)
            {
                StatusMessage = "检查更新失败，请检查网络后重试。";
                return;
            }
            if (latest.Version.CompareTo(CurrentVersion) <= 0)
            {
                StatusMessage = $"已是最新版本（{CurrentVersionText}）。";
                return;
            }
            if (string.IsNullOrWhiteSpace(latest.ExeDownloadUrl))
            {
                StatusMessage = $"发现新版本 v{latest.Version}，但该 release 没有 exe 附件。";
                var openPage = await _confirmationDialogService.ConfirmAsync(
                    "发现新版本",
                    $"发现新版本 v{latest.Version}，但该 release 没有 exe 附件，请到 GitHub 手动下载。\n是否现在打开下载页面？");
                if (openPage)
                    OpenUrl(latest.HtmlUrl);
                return;
            }

            var confirmed = await _confirmationDialogService.ConfirmAsync(
                "发现新版本",
                $"发现新版本 v{latest.Version}，是否立即下载并更新？更新会重启程序。");
            if (!confirmed)
            {
                StatusMessage = $"已取消更新（当前 {CurrentVersionText}）。";
                return;
            }
            await DownloadAndApplyAsync(latest);
        }
        catch (Exception ex)
        {
            StatusMessage = $"检查更新失败：{ex.Message}";
        }
    }

    /// <summary>启动后延迟执行的静默检查；仅在有严格更新且带 exe 附件时询问一次。</summary>
    private async Task CheckUpdateOnStartupAsync()
    {
        // 延迟几秒，避开主界面加载和数据同步的高峰。
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (_updatePromptShown)
            return;
        try
        {
            using var checkTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var latest = await _updateService.GetLatestReleaseAsync(checkTimeout.Token);
            if (latest is null ||
                latest.Version.CompareTo(CurrentVersion) <= 0 ||
                string.IsNullOrWhiteSpace(latest.ExeDownloadUrl))
                return;

            _updatePromptShown = true;
            var confirmed = await _confirmationDialogService.ConfirmAsync(
                "发现新版本",
                $"发现新版本 v{latest.Version}，是否现在更新？更新会重启程序。");
            if (!confirmed)
                return;
            await DownloadAndApplyAsync(latest);
        }
        catch (Exception)
        {
            // 启动检查失败静默忽略，不打扰用户。
        }
    }

    /// <summary>下载新版本 exe 并交给更新脚本替换重启；失败时只更新状态栏。</summary>
    private async Task DownloadAndApplyAsync(ReleaseInfo latest)
    {
        try
        {
            var currentExeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "基金管理");
            var downloadPath = Path.Combine(UpdateService.UpdateDirectory, $"{currentExeName}.new.exe");
            if (!await DownloadUpdateWithProgressAsync(latest.ExeDownloadUrl!, downloadPath, latest.Size))
                return;
            StatusMessage = "下载完成，正在重启并安装更新…";
            _updateService.ApplyUpdateAndRestart(downloadPath);
        }
        catch (Exception ex)
        {
            StatusMessage = $"下载更新失败：{ex.Message}";
        }
    }

    /// <summary>下载更新并弹出进度弹窗；下载失败或用户取消返回 false，不继续替换重启。</summary>
    private async Task<bool> DownloadUpdateWithProgressAsync(string url, string destPath, long? expectedTotal)
    {
        var model = new UpdateProgressDialogModel();
        // 5 分钟总超时同时兼作取消源：弹窗按钮和超时都会取消这次下载。
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        model.CancelRequested = () => cts.Cancel();   // 在弹窗显示前注入，保证按钮可立即取消
        _ = DialogHost.Show(model, "RootDialog");   // 不 await，下载期间持续显示
        try
        {
            // Progress<T> 在 UI 线程创建，回调会自动回到 UI 线程，保证进度条刷新。
            var progress = new Progress<DownloadProgress>(p =>
            {
                model.IsIndeterminate = !p.TotalKnown;
                if (p.TotalKnown)
                {
                    model.Percent = p.Percent;
                    model.Detail = $"{p.Percent:0.0}%　{p.Bytes / 1048576.0:0.0} MB / {p.Total / 1048576.0:0.0} MB";
                    StatusMessage = $"正在下载更新… {p.Percent:0}%";
                }
                else
                {
                    model.Detail = $"已下载 {p.Bytes / 1048576.0:0.0} MB";
                    StatusMessage = $"正在下载更新… 已下载 {p.Bytes / 1048576.0:0.0} MB";
                }
            });
            // 下载放到线程池执行，避免续体和读写占用 UI 线程导致进度条卡顿。
            await Task.Run(() => _updateService.DownloadFileAsync(url, destPath, expectedTotal, progress, cts.Token), cts.Token);
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            StatusMessage = "已取消下载。";
            return false;
        }
        catch (Exception ex)
        {
            StatusMessage = $"下载更新失败：{ex.Message}";
            return false;
        }
        finally
        {
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (DialogHost.IsDialogOpen("RootDialog"))
                    DialogHost.Close("RootDialog", null);
            });
        }
    }

    /// <summary>用系统默认浏览器打开指定网址。</summary>
    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"打开下载页面失败：{ex.Message}";
        }
    }

    /// <summary>验证基金代码并创建记录，随后自动同步基金名称和行情。</summary>
    [RelayCommand]
    private async Task AddFundAsync()
    {
        var code = NewFundCode.Trim();
        if (code.Length != 6 || !code.All(char.IsDigit))
        {
            StatusMessage = "请输入 6 位基金代码。";
            return;
        }
        await using var db = new FundDbContext();
        var existing = await db.Funds.Include(x => x.Category).FirstOrDefaultAsync(x => x.Code == code);
        if (existing is not null)
        {
            var existingGroupName = existing.Category?.Name ?? "未分组";
            await _confirmationDialogService.ShowInfoAsync(
                "无法添加基金",
                $"该基金代码 {code} 已存在于分组「{existingGroupName}」中，不能重复添加。");
            return;
        }
        // 按名称（忽略大小写）复用已有分组，没有则新建。
        var categoryName = NewFundCategory.Trim();
        FundCategory? category = null;
        if (categoryName.Length > 0)
        {
            var categories = await db.Categories.ToListAsync();
            category = categories.FirstOrDefault(x =>
                string.Equals(x.Name, categoryName, StringComparison.OrdinalIgnoreCase));
            if (category is null)
            {
                category = new FundCategory { Name = categoryName };
                db.Categories.Add(category);
                await db.SaveChangesAsync();
            }
        }
        var fund = new Fund
        {
            Code = code,
            Name = code,
            CategoryId = category?.Id
        };
        db.Funds.Add(fund);
        await db.SaveChangesAsync();
        NewFundCode = string.Empty;
        NewFundCategory = string.Empty;
        await LoadAsync();
        _suppressSelectionSync = true;
        try
        {
            SelectedFund = Funds.FirstOrDefault(x => x.Fund.Id == fund.Id);
        }
        finally
        {
            _suppressSelectionSync = false;
        }
        if (SelectedFund is not null)
            await SyncFundAsync(SelectedFund);
    }

    /// <summary>仅当净值落后于昨天且今天尚未同步时自动更新当前基金。</summary>
    private async Task EnsureSelectedFundCurrentAsync(FundListItem fund)
    {
        if (IsBusy)
            return;

        var targetDate = DateTime.Today.AddDays(-1);
        var quoteDates = fund.Fund.Quotes
            .Select(quote => quote.QuoteDate.Date)
            .ToArray();
        var latestQuoteDate = quoteDates
            .Where(date => date <= targetDate)
            .Select(date => (DateTime?)date)
            .Max();
        var oldestQuoteDate = quoteDates.DefaultIfEmpty(DateTime.MaxValue).Min();
        var rangeNeedsHistoricalData = quoteDates.Length == 0 ||
                                       fund.PeriodStart.Date < oldestQuoteDate ||
                                       fund.PeriodEnd.Date < oldestQuoteDate;
        var needsLatestData = latestQuoteDate < targetDate;
        var syncKey = (fund.Fund.Id, fund.PeriodStart.Date, fund.PeriodEnd.Date, DateTime.Today);

        if (!rangeNeedsHistoricalData &&
            (!needsLatestData || fund.Fund.LastSyncedAt?.Date == DateTime.Today))
            return;

        if (rangeNeedsHistoricalData && _completedHistoricalSyncs.Contains(syncKey))
            return;

        if (await SyncFundAsync(fund) && rangeNeedsHistoricalData)
            _completedHistoricalSyncs.Add(syncKey);
    }

    /// <summary>同步指定基金截至昨天的净值，不触发其他基金的数据请求。</summary>
    private async Task<bool> SyncFundAsync(FundListItem selectedFund)
    {
        var selectedId = selectedFund.Fund.Id;
        var targetDate = DateTime.Today.AddDays(-1);
        IsBusy = true;
        try
        {
            var fundName = await _dataService.GetFundNameAsync(selectedFund.Fund.Code, CancellationToken.None);
            // 多取区间开始日前的净值，便于计算区间首日涨幅和非交易日边界。
            var fetchStart = selectedFund.PeriodStart.Date.AddDays(-15);
            var earliestTrade = selectedFund.Fund.Trades.Select(x => x.TradeDate.Date).DefaultIfEmpty(fetchStart).Min();
            fetchStart = earliestTrade < fetchStart ? earliestTrade.AddDays(-15) : fetchStart;
            var remote = await _dataService.GetQuotesAsync(selectedFund.Fund.Code, fetchStart, targetDate, CancellationToken.None);
            await using var db = new FundDbContext();
            var fund = await db.Funds.Include(x => x.Quotes).Include(x => x.Trades)
                .SingleAsync(x => x.Id == selectedId);
            if (!string.IsNullOrWhiteSpace(fundName))
                fund.Name = fundName;
            foreach (var item in remote)
            {
                var quote = fund.Quotes.FirstOrDefault(x => x.QuoteDate == item.Date);
                if (quote is null)
                    fund.Quotes.Add(new FundQuote { QuoteDate = item.Date, NetValue = item.NetValue, AccumulatedValue = item.AccumulatedValue });
                else
                {
                    quote.NetValue = item.NetValue;
                    quote.AccumulatedValue = item.AccumulatedValue;
                }
            }
            fund.LastSyncedAt = DateTime.Now;
            await db.SaveChangesAsync();
            await LoadAsync();
            OnPropertyChanged(nameof(ValuationDateText));
            StatusMessage = $"已同步“{fund.Name}”的名称和 {remote.Count} 条净值记录。";
            return true;
        }
        catch (Exception ex)
        {
            StatusMessage = $"更新失败：{ex.Message}";
            return false;
        }
        finally { IsBusy = false; }
    }

    /// <summary>二次确认后删除指定基金及其关联交易、净值数据。</summary>
    [RelayCommand]
    private async Task DeleteFundAsync(FundListItem? fund)
    {
        if (fund is null)
        {
            StatusMessage = "请选择要删除的基金。";
            return;
        }
        var confirmed = await _confirmationDialogService.ConfirmAsync(
            "确认删除基金",
            $"确定删除“{fund.Fund.Name}（{fund.Fund.Code}）”及其所有净值和交易记录吗？此操作无法撤销。");
        if (!confirmed)
            return;

        try
        {
            await using var db = new FundDbContext();
            var record = await db.Funds.Include(x => x.Quotes).Include(x => x.Trades)
                .SingleOrDefaultAsync(x => x.Id == fund.Fund.Id);
            if (record is null)
            {
                StatusMessage = "该基金已不存在，请刷新后重试。";
                return;
            }
            // 显式级联删除净值和交易，避免依赖数据库外键行为。
            db.Quotes.RemoveRange(record.Quotes);
            db.Trades.RemoveRange(record.Trades);
            db.Funds.Remove(record);
            await db.SaveChangesAsync();
            await LoadAsync();
            StatusMessage = $"已删除基金“{fund.Fund.Name}”及其相关记录。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"删除失败：{ex.Message}";
        }
    }

    /// <summary>根据交易日期净值计算份额并保存单笔买入记录。</summary>
    [RelayCommand]
    private async Task AddTradeAsync()
    {
        if (SelectedFund is null || NewTradeAmount <= 0)
        {
            StatusMessage = "请选择基金并输入大于 0 的交易金额。";
            return;
        }
        // 已过 15:00 却仍把日期改回今天时，给出轻量确认。
        if (IsPastTradeCutoff && NewTradeDate.Date == DateTime.Today)
        {
            var confirmed = await _confirmationDialogService.ConfirmAsync(
                "交易日期提示",
                $"确定仍按 {DateTime.Today:yyyy-MM-dd} 记录吗？当前已过 15:00，该笔交易将计入下一交易日净值。");
            if (!confirmed)
                return;
        }
        var selectedId = SelectedFund.Fund.Id;
        var selectedFund = SelectedFund.Fund;
        decimal? unitPrice = selectedFund.Quotes
            .Where(x => x.QuoteDate.Date <= NewTradeDate.Date &&
                        x.QuoteDate.Date >= NewTradeDate.Date.AddDays(-15))
            .OrderByDescending(x => x.QuoteDate)
            .Select(x => (decimal?)x.NetValue)
            .FirstOrDefault();
        if (unitPrice is null)
        {
            var earliestQuoteDate = NewTradeDate.Date.AddDays(-15);
            try
            {
                var purchaseQuotes = await _dataService.GetQuotesAsync(
                    selectedFund.Code, earliestQuoteDate, NewTradeDate.Date, CancellationToken.None);
                unitPrice = purchaseQuotes.OrderByDescending(x => x.Date)
                    .Select(x => (decimal?)x.NetValue).FirstOrDefault();
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or
                                       System.Text.Json.JsonException or TaskCanceledException)
            {
                StatusMessage = $"获取交易日净值失败：{ex.Message}";
                return;
            }
        }
        if (unitPrice is null or <= 0)
        {
            StatusMessage = "无法取得交易日净值，请先检查交易日期或同步基金净值。";
            return;
        }
        var trade = new Trade
        {
            FundId = selectedId,
            TradeDate = NewTradeDate.Date,
            Amount = NewTradeAmount,
            UnitPrice = unitPrice,
            Shares = NewTradeAmount / unitPrice.Value
        };
        await using var db = new FundDbContext();
        db.Trades.Add(trade);
        await db.SaveChangesAsync();
        NewTradeAmount = 0;
        selectedFund.Trades.Add(trade);
        if (SelectedFund?.Fund.Id == selectedId)
            UpdateTradeSummaries(selectedFund);
        // 买入不重载列表，需手动刷新全部基金合计。
        RecomputeGlobalSummary();
        StatusMessage = "交易记录已保存。";
    }

    /// <summary>删除选中的单笔交易并刷新基金详情。</summary>
    [RelayCommand]
    private async Task DeleteTradeAsync(TradeSummary? trade)
    {
        if (trade is null || SelectedFund is null)
        {
            StatusMessage = "请选择要删除的交易记录。";
            return;
        }

        var confirmed = await _confirmationDialogService.ConfirmAsync(
            "确认删除交易",
            $"确定删除 {trade.TradeDate:yyyy-MM-dd} 的交易记录（金额 {trade.Amount:N2}）吗？");
        if (!confirmed)
            return;

        var fundId = SelectedFund.Fund.Id;
        await using var db = new FundDbContext();
        var record = await db.Trades.SingleOrDefaultAsync(x => x.Id == trade.TradeId && x.FundId == fundId);
        if (record is null)
        {
            StatusMessage = "该交易记录已不存在，请刷新后重试。";
            return;
        }

        db.Trades.Remove(record);
        await db.SaveChangesAsync();
        await LoadAsync();
        SelectedFund = Funds.FirstOrDefault(x => x.Fund.Id == fundId);
        StatusMessage = "交易记录已删除。";
    }

    /// <summary>弹出卖出输入框，按卖出份额结算并归档；部分卖出时拆分为剩余持有与已卖出两笔。</summary>
    [RelayCommand]
    private async Task SellTradeAsync(TradeSummary? trade)
    {
        if (trade is null || SelectedFund is null)
        {
            StatusMessage = "请选择要卖出的交易记录。";
            return;
        }

        var fundId = SelectedFund.Fund.Id;
        try
        {
            await using var db = new FundDbContext();
            // 先取回记录以取得买入份额，再据此限定卖出份额上限。
            var record = await db.Trades.SingleOrDefaultAsync(x => x.Id == trade.TradeId && x.FundId == fundId);
            if (record is null)
            {
                StatusMessage = "该交易记录已不存在，请刷新后重试。";
                return;
            }
            var boughtShares = record.Shares ?? (record.UnitPrice is > 0 ? record.Amount / record.UnitPrice.Value : 0);
            if (boughtShares <= 0 || record.IsSold)
            {
                StatusMessage = "该交易无法卖出。";
                return;
            }

            var model = await _sellDialogService.ShowAsync(boughtShares);
            if (model is null)
            {
                StatusMessage = "已取消卖出。";
                return;
            }
            if (model.SellDate.Date >= DateTime.Today)
            {
                StatusMessage = "卖出日期只能选择昨天及以前。";
                return;
            }
            var sellShares = model.SellShares;
            if (sellShares <= 0)
            {
                StatusMessage = "卖出份额必须大于 0。";
                return;
            }
            if (sellShares > boughtShares)
                sellShares = boughtShares;
            var sellFee = model.SellFee < 0 ? 0 : model.SellFee;

            // 用本地已同步净值，取不晚于卖出日期的最近一条计算卖出金额。
            var sellNav = SelectedFund.Fund.Quotes
                .Where(q => q.QuoteDate.Date <= model.SellDate.Date)
                .OrderByDescending(q => q.QuoteDate)
                .Select(q => (decimal?)q.NetValue).FirstOrDefault();
            if (sellNav is null or <= 0)
            {
                StatusMessage = "缺少卖出日净值，请先同步净值或更换卖出日期。";
                return;
            }

            var sellProceeds = Math.Round(sellShares * sellNav.Value, 2);
            var shares = record.Shares ?? boughtShares;
            var amount = record.Amount;

            if (sellShares >= shares)
            {
                // 整笔卖出：原记录直接归档。
                record.IsSold = true;
                record.SellDate = model.SellDate.Date;
                record.SellAmount = sellProceeds;
                record.SellFee = sellFee;
            }
            else
            {
                // 部分卖出：原记录保留剩余份额与剩余成本，已卖出成本单独归档。
                var costBasis = Math.Round(amount * (sellShares / shares), 2);
                record.Shares = shares - sellShares;
                record.Amount = amount - costBasis;
                db.Trades.Add(new Trade
                {
                    FundId = record.FundId,
                    TradeDate = record.TradeDate,
                    Amount = costBasis,
                    UnitPrice = record.UnitPrice,
                    Shares = sellShares,
                    Note = "部分卖出",
                    IsSold = true,
                    SellDate = model.SellDate.Date,
                    SellAmount = sellProceeds,
                    SellFee = sellFee
                });
            }

            await db.SaveChangesAsync();
            await LoadAsync();
            SelectedFund = Funds.FirstOrDefault(x => x.Fund.Id == fundId);
            StatusMessage = "卖出成功。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"卖出失败：{ex.Message}";
        }
    }

    /// <summary>重命名已有分组，校验非空且不与其它分组重名。</summary>
    [RelayCommand]
    private async Task EditCategoryAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == "未分组")
        {
            StatusMessage = "该分组不可重命名。";
            return;
        }
        var model = await _renameCategoryDialogService.ShowAsync(name);
        if (model is null)
            return;
        var newName = model.Name.Trim();
        if (newName.Length == 0)
        {
            StatusMessage = "分组名不能为空。";
            return;
        }
        if (string.Equals(newName, name, StringComparison.OrdinalIgnoreCase))
            return;

        await using var db = new FundDbContext();
        var categories = await db.Categories.ToListAsync();
        var category = categories.FirstOrDefault(x =>
            string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (category is null)
        {
            StatusMessage = "该分组已不存在，请刷新后重试。";
            return;
        }
        var duplicate = categories.Any(x =>
            string.Equals(x.Name, newName, StringComparison.OrdinalIgnoreCase) && x.Id != category.Id);
        if (duplicate)
        {
            StatusMessage = $"已存在名为“{newName}”的分组，不能重名。";
            return;
        }
        category.Name = newName;
        await db.SaveChangesAsync();
        await LoadAsync();
        StatusMessage = $"分组已重命名为“{newName}”。";
    }

    /// <summary>确认后删除分组，组内基金自动移入“未分组”。</summary>
    [RelayCommand]
    private async Task DeleteCategoryAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == "未分组")
        {
            StatusMessage = "该分组不可删除。";
            return;
        }
        var confirmed = await _confirmationDialogService.ConfirmAsync(
            "确认删除分组",
            $"确定删除分组“{name}”吗？删除分组后组内基金将移入「未分组」。");
        if (!confirmed)
            return;

        await using var db = new FundDbContext();
        var categories = await db.Categories.ToListAsync();
        var category = categories.FirstOrDefault(x =>
            string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (category is null)
        {
            StatusMessage = "该分组已不存在，请刷新后重试。";
            return;
        }
        db.Categories.Remove(category);
        await db.SaveChangesAsync();
        await LoadAsync();
        StatusMessage = $"已删除分组“{name}”，组内基金已移入「未分组」。";
    }

    /// <summary>弹出目标分组选择框，将基金移动到其它分组。</summary>
    [RelayCommand]
    private async Task MoveFundAsync(FundListItem? fund)
    {
        if (fund is null)
        {
            StatusMessage = "请选择要移动的基金。";
            return;
        }
        var options = new List<string> { "未分组" };
        options.AddRange(CategoryNames);
        var model = await _moveFundDialogService.ShowAsync(options, fund.GroupName);
        if (model is null)
        {
            StatusMessage = "已取消移动基金。";
            return;
        }
        if (string.IsNullOrEmpty(model.SelectedOption))
        {
            StatusMessage = "请选择目标分组。";
            return;
        }
        var targetName = model.SelectedOption;
        if (string.Equals(targetName, fund.GroupName, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = $"该基金已在分组「{targetName}」中。";
            return;
        }

        try
        {
            await using var db = new FundDbContext();
            var target = await db.Funds.SingleAsync(x => x.Id == fund.Fund.Id);
            int? targetId = null;
            if (targetName != "未分组")
            {
                var categories = await db.Categories.ToListAsync();
                var category = categories.FirstOrDefault(x =>
                    string.Equals(x.Name, targetName, StringComparison.OrdinalIgnoreCase));
                if (category is null)
                {
                    StatusMessage = $"分组“{targetName}”已不存在，请刷新后重试。";
                    return;
                }
                targetId = category.Id;
            }
            target.CategoryId = targetId;
            await db.SaveChangesAsync();
            await LoadAsync();
            StatusMessage = $"已将“{target.Name}”移动到分组「{targetName}」。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"移动失败：{ex.Message}";
        }
    }

    /// <summary>从本地数据库载入基金、分类关联、净值和交易记录。</summary>
    [RelayCommand]
    private async Task LoadAsync()
    {
        var previousRanges = Funds.ToDictionary(
            item => item.Fund.Id,
            item => (item.PeriodStart, item.PeriodEnd));
        var selectedFundId = SelectedFund?.Fund.Id;
        _isReloadingFunds = true;
        try
        {
            await using var db = new FundDbContext();
            await db.Database.EnsureCreatedAsync();
            await UpgradeDatabaseSchemaAsync(db);
            var funds = await db.Funds.Include(x => x.Quotes).Include(x => x.Trades).Include(x => x.Category)
                .OrderBy(x => x.Name).ToListAsync();
            var categories = await db.Categories.OrderBy(x => x.Name).ToListAsync();
            SelectedFund = null;
            Funds.Clear();
            CategoryNames.Clear();
            foreach (var category in categories)
                CategoryNames.Add(category.Name);
            foreach (var fund in funds)
            {
                var range = previousRanges.TryGetValue(fund.Id, out var previousRange)
                    ? previousRange
                    : (DateTime.Today.AddMonths(-1), DateTime.Today.AddDays(-1));
                var item = new FundListItem
                {
                    Fund = fund,
                    PeriodStart = range.Item1,
                    PeriodEnd = range.Item2
                };
                item.PeriodChange = CalculateChange(fund.Quotes, item.PeriodStart, item.PeriodEnd);
                Funds.Add(item);
            }
            SelectedFund = Funds.FirstOrDefault(item => item.Fund.Id == selectedFundId)
                           ?? Funds.FirstOrDefault();
        }
        finally
        {
            _isReloadingFunds = false;
        }
        // 载入完成后按当前全部基金重新汇总。
        RecomputeGlobalSummary();
    }

    /// <summary>仅更新当前基金的起始日期和区间涨幅，并补齐缺失的历史行情。</summary>
    partial void OnPeriodStartChanged(DateTime value) => OnSelectedPeriodChanged();
    /// <summary>仅更新当前基金的结束日期和区间涨幅，并补齐缺失的历史行情。</summary>
    partial void OnPeriodEndChanged(DateTime value) => OnSelectedPeriodChanged();

    private void OnSelectedPeriodChanged()
    {
        RecalculateSelectedFundChange();
        if (!_suppressPeriodRangeSync && SelectedFund is not null)
            _ = EnsureSelectedFundCurrentAsync(SelectedFund);
    }

    private void RecalculateSelectedFundChange()
    {
        if (SelectedFund is null)
            return;

        SelectedFund.PeriodStart = PeriodStart;
        SelectedFund.PeriodEnd = PeriodEnd;
        SelectedFund.PeriodChange = CalculateChange(
            SelectedFund.Fund.Quotes, SelectedFund.PeriodStart, SelectedFund.PeriodEnd);
    }

    private void UpdateTradeSummaries(Fund fund)
    {
        // 使用最近已同步的净值估算每笔买入的当前收益，不将估算当作正式结算净值。
        SelectedTrades.Clear();
        ArchivedTrades.Clear();
        var latest = fund.Quotes.Where(x => x.QuoteDate.Date <= DateTime.Today)
            .OrderByDescending(x => x.QuoteDate).FirstOrDefault();
        foreach (var trade in fund.Trades.OrderByDescending(x => x.TradeDate))
        {
            // 已卖出的交易进入归档列表，展示卖出日期、金额与单笔收益。
            if (trade.IsSold)
            {
                ArchivedTrades.Add(new TradeSummary
                {
                    TradeId = trade.Id,
                    TradeDate = trade.TradeDate,
                    Amount = trade.Amount,
                    UnitPrice = trade.UnitPrice,
                    IsSold = true,
                    SellDate = trade.SellDate,
                    SellAmount = trade.SellAmount,
                    SellFee = trade.SellFee,
                    Shares = trade.Shares
                });
                continue;
            }

            var purchasePrice = trade.UnitPrice ?? fund.Quotes
                .Where(x => x.QuoteDate.Date <= trade.TradeDate.Date &&
                            x.QuoteDate.Date >= trade.TradeDate.Date.AddDays(-15))
                .OrderByDescending(x => x.QuoteDate)
                .Select(x => (decimal?)x.NetValue)
                .FirstOrDefault();
            var shares = trade.Shares ?? (purchasePrice is > 0 ? trade.Amount / purchasePrice.Value : 0);
            decimal? change = null;
            decimal? profit = null;
            if (purchasePrice is > 0 && latest is not null)
            {
                if (trade.TradeDate.Date == latest.QuoteDate.Date)
                {
                    // 买入日与估值日相同，尚无持有收益。
                    change = 0;
                    profit = 0;
                }
                else
                {
                    change = (latest.NetValue / purchasePrice.Value - 1) * 100;
                    profit = shares * latest.NetValue - trade.Amount;
                }
            }
            SelectedTrades.Add(new TradeSummary
            {
                TradeId = trade.Id,
                TradeDate = trade.TradeDate,
                Amount = trade.Amount,
                UnitPrice = purchasePrice,
                LatestReturnPercent = change,
                LatestProfit = profit,
                ValuationDate = latest?.QuoteDate,
                Shares = trade.Shares
            });
        }
        // 两个集合重建完成后刷新单只基金的三项汇总。
        OnPropertyChanged(nameof(SelectedHoldingAmountText));
        OnPropertyChanged(nameof(SelectedHoldingProfitText));
        OnPropertyChanged(nameof(SelectedHoldingProfitBrush));
        OnPropertyChanged(nameof(SelectedSoldProfitText));
        OnPropertyChanged(nameof(SelectedSoldProfitBrush));
    }

    private static decimal? CalculateChange(IEnumerable<FundQuote> quotes, DateTime start, DateTime end)
    {
        var range = quotes.Where(x => x.QuoteDate.Date >= start.Date && x.QuoteDate.Date <= end.Date)
            .OrderBy(x => x.QuoteDate).ToList();
        if (range.Count < 2 || range[0].NetValue == 0) return null;
        return (range[^1].NetValue / range[0].NetValue - 1) * 100;
    }

    /// <summary>对已存在的数据库做幂等的列级升级，补齐卖出相关字段。</summary>
    private static async Task UpgradeDatabaseSchemaAsync(FundDbContext db)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
            await connection.OpenAsync();
        try
        {
            var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var checkCommand = connection.CreateCommand())
            {
                checkCommand.CommandText = "PRAGMA table_info('Trades');";
                await using var reader = await checkCommand.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    existingColumns.Add(reader.GetString(1));
            }

            if (!existingColumns.Contains("IsSold"))
                await ExecuteSchemaChangeAsync(connection, "ALTER TABLE Trades ADD COLUMN IsSold INTEGER NOT NULL DEFAULT 0;");
            if (!existingColumns.Contains("SellDate"))
                await ExecuteSchemaChangeAsync(connection, "ALTER TABLE Trades ADD COLUMN SellDate TEXT NULL;");
            if (!existingColumns.Contains("SellAmount"))
                await ExecuteSchemaChangeAsync(connection, "ALTER TABLE Trades ADD COLUMN SellAmount TEXT NULL;");
            if (!existingColumns.Contains("SellFee"))
                await ExecuteSchemaChangeAsync(connection, "ALTER TABLE Trades ADD COLUMN SellFee TEXT NOT NULL DEFAULT '0';");
        }
        finally
        {
            if (connection.State == ConnectionState.Open)
                await connection.CloseAsync();
        }
    }

    /// <summary>执行一条无结果集的 SQLite 语句。</summary>
    private static async Task ExecuteSchemaChangeAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
