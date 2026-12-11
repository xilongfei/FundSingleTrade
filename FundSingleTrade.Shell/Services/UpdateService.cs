using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace FundSingleTrade.Shell.Services;

/// <summary>GitHub Releases 最新版本信息；ExeDownloadUrl 为空表示该 release 未附带 exe 附件。</summary>
public sealed record ReleaseInfo(Version Version, string TagName, string? ExeDownloadUrl, string HtmlUrl);

/// <summary>检查 GitHub 最新 release、下载 exe，并通过 PowerShell 脚本替换当前程序后重启。</summary>
public sealed class UpdateService
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/xilongfei/FundSingleTrade/releases/latest";
    private const string ReleasesPageUrl = "https://github.com/xilongfei/FundSingleTrade/releases";
    private const string UpdateFolderName = "FundSingleTrade_Update";

    /// <summary>查询 release 的客户端，超时 15 秒，避免网络异常时长时间无响应。</summary>
    private static readonly HttpClient ApiClient = CreateApiClient();

    /// <summary>下载 exe 的客户端；安装包可能较大，单独放宽超时。</summary>
    private static readonly HttpClient DownloadClient = CreateDownloadClient();

    /// <summary>更新脚本与临时安装包的存放目录。</summary>
    public static string UpdateDirectory => Path.Combine(Path.GetTempPath(), UpdateFolderName);

    /// <summary>请求 GitHub API 并解析最新 release；网络或解析异常统一返回 null。</summary>
    public async Task<ReleaseInfo?> GetLatestReleaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await ApiClient.GetAsync(LatestReleaseUrl, cancellationToken);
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
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = GetString(asset, "name");
                    if (name is null || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    exeDownloadUrl = GetString(asset, "browser_download_url");
                    if (!string.IsNullOrWhiteSpace(exeDownloadUrl))
                        break;
                }
            }

            return new ReleaseInfo(version, tagName, string.IsNullOrWhiteSpace(exeDownloadUrl) ? null : exeDownloadUrl, htmlUrl);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or InvalidOperationException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    /// <summary>把指定 URL 的安装包下载到 destPath，目录不存在时自动创建。</summary>
    public async Task DownloadFileAsync(string url, string destPath, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        using var response = await DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        await source.CopyToAsync(target, cancellationToken);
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
}
