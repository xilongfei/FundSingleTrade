using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace FundSingleTrade.Shell.Services;

/// <summary>GitHub Releases 最新版本信息；ExeDownloadUrl 为空表示该 release 未附带 exe 附件，Size 为附件字节数（取不到时为 null）。</summary>
public sealed record ReleaseInfo(Version Version, string TagName, string? ExeDownloadUrl, string HtmlUrl, long? Size);

/// <summary>下载进度快照；Percent 为 0~100 的百分比，Bytes 为已下载字节，Total 为总字节（未知时为 0）。</summary>
public readonly record struct DownloadProgress(double Percent, long Bytes, long Total, bool TotalKnown);

/// <summary>下载更新时显示的进度弹窗模型；Percent 为 0~100 的下载百分比。</summary>
public sealed partial class UpdateProgressDialogModel : ObservableObject
{
    public string Title { get; init; } = "正在下载更新";
    public string Message { get; init; } = "正在下载新版本，请稍候…";
    [ObservableProperty] private double percent;
    /// <summary>总大小未知时使用不确定进度条。</summary>
    [ObservableProperty] private bool isIndeterminate;
    /// <summary>进度明细，如「已下载 12.3 MB」。</summary>
    [ObservableProperty] private string detail = "";

    /// <summary>用户点击取消时触发；由视图模型注入取消动作（取消 CancellationTokenSource）。</summary>
    public Action? CancelRequested { get; set; }

    [RelayCommand]
    private void Cancel() => CancelRequested?.Invoke();
}

/// <summary>检查 GitHub 最新 release、下载 exe，并通过 PowerShell 脚本替换当前程序后重启。</summary>
public sealed class UpdateService
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/xilongfei/FundSingleTrade/releases/latest";
    private const string ReleasesPageUrl = "https://github.com/xilongfei/FundSingleTrade/releases";
    private const string UpdateFolderName = "FundSingleTrade_Update";

    /// <summary>
    /// gh-proxy 加速前缀：国内直连 GitHub 下载大安装包很慢，请求时把原始地址整体拼在后面。
    /// 以后换代理只需改这一处，格式须为「https://代理域名/」。
    /// </summary>
    private const string GitHubProxyPrefix = "https://gh-proxy.com/";

    /// <summary>查询 release 的客户端，超时 15 秒，避免网络异常时长时间无响应。</summary>
    private static readonly HttpClient ApiClient = CreateApiClient();

    /// <summary>下载 exe 的客户端；安装包可能较大，单独放宽超时。</summary>
    private static readonly HttpClient DownloadClient = CreateDownloadClient();

    /// <summary>更新脚本与临时安装包的存放目录。</summary>
    public static string UpdateDirectory => Path.Combine(Path.GetTempPath(), UpdateFolderName);

    /// <summary>请求 GitHub API 并解析最新 release；API 优先走代理，失败再回退直连；全部失败返回 null。</summary>
    public async Task<ReleaseInfo?> GetLatestReleaseAsync(CancellationToken cancellationToken)
    {
        // 代理可用性已实测：https://gh-proxy.com/https://api.github.com/... 能返回合法 JSON。
        string[] candidateUrls = [GitHubProxyPrefix + LatestReleaseUrl, LatestReleaseUrl];
        foreach (var url in candidateUrls)
        {
            try
            {
                var release = await TryGetLatestReleaseAsync(url, cancellationToken);
                if (release is not null)
                    return release;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                           or InvalidOperationException or NotSupportedException or IOException)
            {
                // 代理不可用或返回了异常内容时，继续尝试下一个地址。
            }
        }

        return null;
    }

    /// <summary>请求指定地址并解析 release 结构；HTTP 失败或缺少必要字段时返回 null。</summary>
    private static async Task<ReleaseInfo?> TryGetLatestReleaseAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await ApiClient.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;

        var tagName = GetString(root, "tag_name");
        if (string.IsNullOrWhiteSpace(tagName))
            return null;
        var version = ParseVersion(tagName);
        // 版本号无法解析时视为无效 release，避免误提示更新。
        if (version is null)
            return null;

        var htmlUrl = GetString(root, "html_url") ?? ReleasesPageUrl;

        string? exeDownloadUrl = null;
        long? exeSize = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = GetString(asset, "name");
                if (name is null || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    continue;
                var downloadUrl = GetString(asset, "browser_download_url");
                if (string.IsNullOrWhiteSpace(downloadUrl))
                    continue;
                exeDownloadUrl = downloadUrl;
                // GitHub 的 size 为附件字节数，作为下载总大小的兜底。
                exeSize = TryGetInt64(asset, "size");
                break;
            }
        }

        return new ReleaseInfo(version, tagName, string.IsNullOrWhiteSpace(exeDownloadUrl) ? null : exeDownloadUrl, htmlUrl, exeSize);
    }

    /// <summary>
    /// 把指定 URL 的安装包下载到 destPath，目录不存在时自动创建。
    /// GitHub 链接优先走 gh-proxy 代理，代理失败再回退直连。
    /// 总大小优先取 Content-Length，缺失时回退到 expectedTotal（release 附件 size）；
    /// 两者都没有时仍按已下载字节回报进度，TotalKnown 为 false。
    /// </summary>
    public async Task DownloadFileAsync(string url, string destPath, long? expectedTotal, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        // 候选地址：代理优先，失败后回退 GitHub 直连。
        var candidateUrls = new List<string>(2);
        var proxiedUrl = ToProxiedUrl(url);
        if (proxiedUrl is not null)
            candidateUrls.Add(proxiedUrl);
        candidateUrls.Add(url);

        Exception? lastError = null;
        foreach (var candidateUrl in candidateUrls)
        {
            try
            {
                await DownloadOnceAsync(candidateUrl, destPath, expectedTotal, progress, cancellationToken);
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                // 代理超时、连接失败或返回网页错误页时，换下一个地址重试。
                if (cancellationToken.IsCancellationRequested)
                    throw;
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException("没有可用的下载地址。");
    }

    /// <summary>从单个地址下载安装包；FileMode.Create 保证每次尝试都覆盖上次的半包文件。</summary>
    private static async Task DownloadOnceAsync(string url, string destPath, long? expectedTotal, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // ConfigureAwait(false)：续体不回到 UI 线程，避免读写在界面线程上排队。
        using var response = await DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        // 代理偶尔会以 200 返回 HTML 错误页，这里拦住并交给上层回退，避免把网页当安装包写盘。
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not null && mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException($"下载地址返回了网页而不是安装包（{mediaType}），已回退直连。");

        // GitHub 的下载链接会 302 跳转到 CDN，最终响应可能是分块传输而没有 Content-Length。
        var total = response.Content.Headers.ContentLength ?? expectedTotal;
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

        // 分块读取并写盘；按「百分比增长 0.5% 或间隔 200ms」节流上报，避免上千次刷新顶住界面。
        var buffer = new byte[81920];
        long copied = 0;
        var lastPercent = double.NegativeInfinity;
        var lastReportAt = Stopwatch.StartNew();
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copied += read;
            var percent = total is > 0 ? Math.Min(100, copied * 100.0 / total.Value) : 0;
            if (percent - lastPercent < 0.5 && lastReportAt.ElapsedMilliseconds < 200)
                continue;
            lastPercent = ReportProgress(progress, copied, total);
            lastReportAt.Restart();
        }

        // 收尾补报一次，保证已知总大小时进度准确停在 100%。
        if (copied > 0)
            ReportProgress(progress, copied, total);
    }

    /// <summary>回报一次下载进度，返回本次百分比（总大小未知时为 0）。</summary>
    private static double ReportProgress(IProgress<DownloadProgress>? progress, long copied, long? total)
    {
        if (total is > 0)
        {
            var percent = Math.Min(100, copied * 100.0 / total.Value);
            progress?.Report(new DownloadProgress(percent, copied, total.Value, true));
            return percent;
        }

        progress?.Report(new DownloadProgress(0, copied, 0, false));
        return 0;
    }

    /// <summary>把 GitHub 地址转成代理地址；非 github.com 链接（如已带签名参数的 CDN 地址）返回 null，不做代理。</summary>
    private static string? ToProxiedUrl(string originalUrl)
    {
        return originalUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
            ? GitHubProxyPrefix + originalUrl
            : null;
    }

    /// <summary>启动独立的 PowerShell 更新脚本，替换当前 exe 后重启，并立即关闭当前程序。</summary>
    public void ApplyUpdateAndRestart(string downloadedExePath)
    {
        var currentExePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExePath))
            throw new InvalidOperationException("无法确定当前程序路径，无法自动更新。");
        if (!File.Exists(downloadedExePath))
            throw new FileNotFoundException("更新包不存在，请重新下载。", downloadedExePath);

        var updateDirectory = UpdateDirectory;
        Directory.CreateDirectory(updateDirectory);
        // 统一把安装包复制到临时目录，避免源文件位于被杀毒软件占用的下载目录。
        var stagedExePath = Path.Combine(updateDirectory, "基金管理.new.exe");
        if (!string.Equals(downloadedExePath, stagedExePath, StringComparison.OrdinalIgnoreCase))
            File.Copy(downloadedExePath, stagedExePath, true);

        var scriptPath = Path.Combine(updateDirectory, "update.ps1");
        File.WriteAllText(scriptPath, BuildUpdateScript(stagedExePath, currentExePath), new UTF8Encoding(true));

        Process.Start(new ProcessStartInfo("powershell",
            $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });
        // 走 App 的退出流程，避免托盘关闭逻辑再次弹出“退出/最小化”对话框。
        if (Application.Current is App app)
            app.ExitApplication();
        else
            Application.Current?.Shutdown();
    }

    /// <summary>清理上次更新残留的 .old 备份和临时目录；删不掉时静默跳过。</summary>
    public static void CleanupLeftovers()
    {
        try
        {
            var currentExePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(currentExePath))
            {
                var backupPath = currentExePath + ".old";
                if (File.Exists(backupPath))
                    File.Delete(backupPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        try
        {
            var updateDirectory = UpdateDirectory;
            if (Directory.Exists(updateDirectory))
                Directory.Delete(updateDirectory, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    /// <summary>解析 tag_name 为版本号：去掉前导 v/V，仅保留数字与点，解析失败返回 null。</summary>
    private static Version? ParseVersion(string tagName)
    {
        var normalized = new string(tagName.Trim().TrimStart('v', 'V')
            .Where(character => char.IsDigit(character) || character == '.').ToArray());
        return Version.TryParse(normalized, out var version) ? version : null;
    }

    /// <summary>生成替换 exe 的 PowerShell 脚本；路径用单引号包裹并转义内部单引号。</summary>
    private static string BuildUpdateScript(string sourceExePath, string targetExePath)
    {
        var source = Quote(sourceExePath);
        var target = Quote(targetExePath);
        var backup = Quote(targetExePath + ".old");
        return $$"""
            Start-Sleep -Seconds 2
            Copy-Item -Force {{target}} {{backup}} -ErrorAction SilentlyContinue
            $copied = $false
            $attempts = 0
            while (-not $copied -and $attempts -lt 120) {
                try {
                    Copy-Item -Force {{source}} {{target}} -ErrorAction Stop
                    $copied = $true
                } catch {
                    $attempts++
                    Start-Sleep -Seconds 1
                }
            }
            if ($copied) {
                Start-Process -FilePath {{target}}
            }
            Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
            """;
    }

    /// <summary>PowerShell 单引号字符串转义：内部单引号写成两个单引号。</summary>
    private static string Quote(string path) => "'" + path.Replace("'", "''") + "'";

    /// <summary>创建带 User-Agent 的 API 客户端；GitHub API 缺少 UA 会直接拒绝请求。</summary>
    private static HttpClient CreateApiClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FundSingleTrade");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>创建下载客户端，超时放宽到 5 分钟以适配较大的安装包。</summary>
    private static HttpClient CreateDownloadClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FundSingleTrade");
        return client;
    }

    /// <summary>安全读取指定 JSON 字符串属性。</summary>
    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    /// <summary>安全读取指定 JSON 整数属性；缺失或非数字时返回 null。</summary>
    private static long? TryGetInt64(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.Number &&
               property.TryGetInt64(out var value)
            ? value
            : null;
    }
}
