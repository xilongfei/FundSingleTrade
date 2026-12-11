using FundSingleTrade.Shell.Data;
using FundSingleTrade.Shell.Services;
using FundSingleTrade.Shell.ViewModels;
using MaterialDesignThemes.Wpf;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace FundSingleTrade.Shell;

/// <summary>主窗口负责绑定视图模型及呈现 ScottPlot 净值图表。</summary>
public partial class MainWindow : Window
{
    /// <summary>记住的关闭方式取值：退出程序 / 最小化到系统托盘。</summary>
    private const string CloseActionExit = "exit";
    private const string CloseActionTray = "tray";

    private readonly MainViewModel _viewModel;
    private FundQuote[] _visibleQuotes = [];
    private double[] _chartValues = [];

    /// <summary>初始化页面、数据绑定及图表交互事件。</summary>
    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel(
            new ConfirmationDialogService(),
            new SellDialogService(),
            new RenameCategoryDialogService(),
            new MoveFundDialogService());
        DataContext = _viewModel;
        // 显式绑定分组视图的数据源，确保左侧基金按分组显示。
        if (Resources["FundsViewSource"] is CollectionViewSource fundsView)
            fundsView.Source = _viewModel.Funds;
        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(MainViewModel.SelectedFund) or
                nameof(MainViewModel.PeriodStart) or nameof(MainViewModel.PeriodEnd) or
                nameof(MainViewModel.ThemeMode))
                DrawChart();
        };
        _viewModel.SelectedQuotes.CollectionChanged += (_, _) => DrawChart();
        QuotePlot.SizeChanged += (_, _) => DrawChart();
        QuotePlot.AddHandler(UIElement.MouseMoveEvent,
            new MouseEventHandler(QuotePlot_MouseMove), true);
        QuotePlot.MouseLeave += (_, _) => ChartHoverCard.Visibility = Visibility.Collapsed;
        Loaded += (_, _) => DrawChart();
    }

    /// <summary>右键打开基金/分组菜单前，把 ContextMenu 的数据上下文指向视图模型。</summary>
    private void FundContextMenu_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // ContextMenu 是独立可视化树，无法继承窗口 DataContext，直接由挂菜单的元素拿取其 ContextMenu 并显式绑定。
        if (sender is FrameworkElement { ContextMenu: ContextMenu menu })
            menu.DataContext = _viewModel;
    }

    /// <summary>拦截关闭请求：非真正退出时弹出三选项对话框。</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        var app = (App)Application.Current;
        if (app.AllowClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        // 已记住关闭方式时直接执行，不再弹窗；null 时保持每次询问。
        switch (UserPreferencesStore.Load().CloseAction)
        {
            case CloseActionExit:
                // 交给下一轮消息循环真正退出，避免在 Closing 中重入关闭流程。
                _ = Dispatcher.InvokeAsync(app.ExitApplication);
                break;
            case CloseActionTray:
                Hide();
                break;
            default:
                _ = ShowCloseOptionsAsync();
                break;
        }
    }

    /// <summary>弹出退出/托盘/取消三选项，按选择执行相应动作。</summary>
    private async Task ShowCloseOptionsAsync()
    {
        var app = (App)Application.Current;
        var model = new ExitDialogModel("退出基金管家", "请选择退出方式：退出程序或最小化到系统托盘。");
        var result = await DialogHost.Show(model, "RootDialog");
        switch (result as string)
        {
            case CloseActionExit:
                if (model.DontAskAgain)
                    await SaveCloseActionAsync(CloseActionExit);
                app.ExitApplication();
                break;
            case CloseActionTray:
                if (model.DontAskAgain)
                    await SaveCloseActionAsync(CloseActionTray);
                Hide();
                break;
            // 取消或其它结果：不保存、不关闭。
        }
    }

    /// <summary>把用户选择的关闭方式写入本地偏好，保存失败不影响本次关闭动作。</summary>
    private static async Task SaveCloseActionAsync(string action)
    {
        try
        {
            var preferences = UserPreferencesStore.Load();
            preferences.CloseAction = action;
            await UserPreferencesStore.SaveAsync(preferences);
        }
        catch
        {
            // 设置文件写入失败时静默忽略，避免阻塞退出或托盘操作。
        }
    }

    /// <summary>按所选日期筛选每日净值并绘制区间累计涨跌幅。</summary>
    private void DrawChart()
    {
        if (!IsLoaded)
            return;

        _visibleQuotes = _viewModel.SelectedQuotes
            .Where(q => q.QuoteDate.Date >= _viewModel.PeriodStart.Date &&
                        q.QuoteDate.Date <= _viewModel.PeriodEnd.Date)
            .GroupBy(q => q.QuoteDate.Date)
            .Select(group => group.OrderByDescending(q => q.Id).First())
            .OrderBy(q => q.QuoteDate)
            .ToArray();
        _chartValues = [];
        ChartHoverCard.Visibility = Visibility.Collapsed;
        QuotePlot.Plot.Clear();

        if (_visibleQuotes.Length == 0)
        {
            QuotePlot.Refresh();
            return;
        }

        _chartValues = CalculateCumulativeChanges(_visibleQuotes);
        var xs = _visibleQuotes.Select(q => q.QuoteDate.ToOADate()).ToArray();
        var color = ScottPlot.Color.FromHex(_chartValues[^1] >= 0 ? "#DC2626" : "#16A34A");
        var series = QuotePlot.Plot.Add.Scatter(xs, _chartValues);
        series.Color = color;
        series.LineWidth = 2;
        series.MarkerSize = 0;
        // 每条净值单独添加标记，避免 ScottPlot 大数据优化跳过部分点。
        for (var i = 0; i < xs.Length; i++)
        {
            var marker = QuotePlot.Plot.Add.Marker(xs[i], _chartValues[i]);
            marker.Shape = ScottPlot.MarkerShape.FilledCircle;
            marker.Size = 8;
            marker.Color = color;
        }

        var zeroLine = QuotePlot.Plot.Add.HorizontalLine(0);
        zeroLine.Color = ScottPlot.Color.FromHex("#98A2B3");
        zeroLine.LineWidth = 1;
        zeroLine.LinePattern = ScottPlot.LinePattern.Dashed;

        QuotePlot.Plot.Axes.DateTimeTicksBottom();
        QuotePlot.Plot.Axes.Left.Label.Text = "涨跌幅（%）";
        QuotePlot.Plot.Axes.Left.Label.FontSize = 14;
        QuotePlot.Plot.Axes.Left.Label.FontName = "微软雅黑";
        QuotePlot.Plot.Axes.Left.TickLabelStyle.FontName = "微软雅黑";
        QuotePlot.Plot.Axes.AutoScale();
        ApplyChartPalette();
        QuotePlot.Refresh();
    }

    /// <summary>计算以区间首个有效净值为基准的累计涨跌幅序列。</summary>
    private static double[] CalculateCumulativeChanges(IReadOnlyList<FundQuote> quotes)
    {
        var firstValue = quotes[0].NetValue;
        return quotes.Select(q => firstValue == 0
            ? 0
            : (double)((q.NetValue / firstValue - 1) * 100)).ToArray();
    }

    /// <summary>使 ScottPlot 画布背景与当前明暗主题保持一致。</summary>
    private void ApplyChartPalette()
    {
        var dark = _viewModel.ThemeMode == "深色" ||
                   (_viewModel.ThemeMode == "跟随系统" && ThemeManager.IsSystemDarkMode());
        var background = ScottPlot.Color.FromHex(dark ? "#1F2937" : "#FFFFFF");
        QuotePlot.Plot.FigureBackground.Color = background;
        QuotePlot.Plot.DataBackground.Color = background;
        var foreground = ScottPlot.Color.FromHex(dark ? "#D1D5DB" : "#344054");
        QuotePlot.Plot.Axes.Color(foreground);
        QuotePlot.Plot.Axes.FrameColor(foreground);
    }

    /// <summary>鼠标靠近某个净值点时显示该日涨幅和区间累计涨幅。</summary>
    private void QuotePlot_MouseMove(object sender, MouseEventArgs args)
    {
        if (_visibleQuotes.Length == 0)
        {
            ChartHoverCard.Visibility = Visibility.Collapsed;
            return;
        }

        var cursor = QuotePlot.GetPlotPixelPosition(args);
        var nearest = Enumerable.Range(0, _visibleQuotes.Length)
            .Select(i =>
            {
                var pixel = QuotePlot.Plot.GetPixel(new ScottPlot.Coordinates(
                    _visibleQuotes[i].QuoteDate.ToOADate(), _chartValues[i]));
                var dx = pixel.X - cursor.X;
                var dy = pixel.Y - cursor.Y;
                return (Index: i, Distance: Math.Sqrt(dx * dx + dy * dy));
            })
            .MinBy(point => point.Distance);
        if (nearest.Distance > 26)
        {
            ChartHoverCard.Visibility = Visibility.Collapsed;
            return;
        }

        var quote = _visibleQuotes[nearest.Index];
        var previous = _viewModel.SelectedQuotes
            .Where(q => q.QuoteDate.Date < quote.QuoteDate.Date)
            .OrderByDescending(q => q.QuoteDate)
            .FirstOrDefault();
        var dailyChange = previous is null || previous.NetValue == 0
            ? "暂无前一交易日净值"
            : $"{(quote.NetValue / previous.NetValue - 1) * 100:+0.00;-0.00;0.00}%";
        ChartHoverText.Text =
            $"{quote.QuoteDate:yyyy-MM-dd}\n当日涨幅：{dailyChange}\n区间累计涨幅：{_chartValues[nearest.Index]:+0.00;-0.00;0.00}%\n单位净值：{quote.NetValue:0.0000}";
        ChartHoverCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var cardWidth = ChartHoverCard.DesiredSize.Width;
        var cardHeight = ChartHoverCard.DesiredSize.Height;
        var pointer = args.GetPosition(ChartOverlay);
        var left = Math.Clamp(pointer.X + 14, 4,
            Math.Max(4, ChartOverlay.ActualWidth - cardWidth - 4));
        var top = Math.Clamp(pointer.Y + 14, 4,
            Math.Max(4, ChartOverlay.ActualHeight - cardHeight - 4));
        Canvas.SetLeft(ChartHoverCard, left);
        Canvas.SetTop(ChartHoverCard, top);
        ChartHoverCard.Visibility = Visibility.Visible;
    }
}
