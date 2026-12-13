using System.Diagnostics;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Network;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// Windows 不允许覆盖正在运行的 exe，但允许给它改名，所以先改名再换位
public sealed class LauncherUpdater
{
    private const string StagedFileName = "MCLauncher-Reborn.exe";

    private readonly HttpDownloader _downloader;
    private readonly ILogger _log;
    private readonly string _configDirectory;

    public LauncherUpdater(HttpDownloader downloader, ILogger log, string launcherDirectory)
    {
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _configDirectory = LauncherPaths.EnsureConfigDirectory(
            launcherDirectory ?? throw new ArgumentNullException(nameof(launcherDirectory)), log);
    }

    public static bool CanSelfUpdate
    {
        get
        {
            var path = CurrentExecutablePath;
            return path is not null
                   && Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                   && !Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static string? CurrentExecutablePath => Environment.ProcessPath;

    public string StagedFile => Path.Combine(_configDirectory, "update", StagedFileName);

    public async Task<string?> DownloadAsync(
        LauncherUpdateAsset asset,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(asset);

        if (string.IsNullOrWhiteSpace(asset.Sha256))
        {
            // 只比大小 + MZ 头挡不住镜像 / CDN 投毒，没有 SHA-256 就不自动更新。
            _log.Warn($"更新资产 {asset.Name} 没有提供 SHA-256，已拒绝自动更新");
            return null;
        }

        var target = StagedFile;
        PathUtil.EnsureParentDirectory(target);

        var checker = new FileChecker { Size = asset.Size, Sha256 = asset.Sha256 };

        // 残留的旧包校验不过就删掉，免得续传把陈旧文件拼进来
        if (File.Exists(target) && !checker.Check(target))
        {
            _log.Info("暂存的更新文件校验不通过，已删除并重新下载");
            TryDelete(target);
            TryDelete(target + ".part");
        }

        var outcome = await _downloader
            .DownloadAsync(
                new[] { new DownloadCandidate(asset.Url, "GitHub") },
                target,
                checker,
                progress,
                ct)
            .ConfigureAwait(false);

        if (!outcome.Success)
        {
            _log.Warn($"启动器更新下载失败：{outcome.Error}");
            return null;
        }

        if (!LooksLikeExecutable(target))
        {
            _log.Warn("下载到的更新文件不是有效的 exe，已删除");
            TryDelete(target);
            return null;
        }

        _log.Info($"启动器更新已下载：{asset.Name}（{new FileInfo(target).Length} 字节）");
        return target;
    }

    public void Apply(string? targetExePath = null)
    {
        var exe = (targetExePath ?? CurrentExecutablePath)
                  ?? throw new InvalidOperationException("取不到当前启动器的可执行文件路径");

        var staged = StagedFile;
        if (!File.Exists(staged))
        {
            throw new FileNotFoundException("更新文件尚未下载完成", staged);
        }

        var backup = exe + ".old";
        TryDelete(backup);
        File.Move(exe, backup);

        try
        {
            File.Move(staged, exe);
        }
        catch
        {
            // 换位失败就把旧文件改回去，至少还能启动
            try
            {
                File.Move(backup, exe);
            }
            catch (Exception rollbackError)
            {
                _log.Error($"回滚启动器失败，请手动把 {backup} 改名回 {exe}", rollbackError);
            }

            throw;
        }

        _log.Info($"启动器已替换为更新文件：{exe}");
    }

    public static void Restart(string? exePath = null)
    {
        var exe = (exePath ?? CurrentExecutablePath)
                  ?? throw new InvalidOperationException("取不到当前启动器的可执行文件路径");

        Process.Start(new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory,
            UseShellExecute = true,
        });
    }

    public static void CleanupLeftovers(ILogger log)
    {
        var exe = CurrentExecutablePath;
        if (exe is null)
        {
            return;
        }

        var backup = exe + ".old";
        try
        {
            if (File.Exists(backup))
            {
                File.Delete(backup);
                log.Info("已清理上一次更新留下的旧版备份");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn("清理旧版备份失败（下次启动会再试）", ex);
        }
    }

    private static bool LooksLikeExecutable(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < 2)
            {
                return false;
            }

            var header = new byte[2];
            _ = stream.Read(header, 0, header.Length);
            return header[0] == (byte)'M' && header[1] == (byte)'Z';
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
