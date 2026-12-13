using System.IO;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Network;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

public sealed class ResourceDownloadRequest
{
    public required ResourceKind Kind { get; init; }

    public required ResourceFile File { get; init; }

    public required string InstanceDirectory { get; init; }

    public string? ReplacePath { get; init; }

    public string? TargetFileName { get; init; }
}

public sealed class ResourceDownloadResult
{
    public bool Success { get; init; }

    public string? InstalledPath { get; init; }

    public string? Error { get; init; }

    public static ResourceDownloadResult Ok(string path) => new() { Success = true, InstalledPath = path };

    public static ResourceDownloadResult Fail(string error) => new() { Error = error };
}

public sealed class ResourceDownloadService
{
    private readonly HttpDownloader _downloader;
    private readonly DownloadSourceResolver _resolver;
    private readonly ILogger _log;
    private readonly Func<int> _downloadThreads;

    public ResourceDownloadService(
        HttpDownloader downloader,
        DownloadSourceResolver resolver,
        ILogger log,
        Func<int>? downloadThreads = null)
    {
        _downloader = downloader;
        _resolver = resolver;
        _log = log;
        _downloadThreads = downloadThreads ?? (() => 1);
    }

    public async Task<ResourceDownloadResult> DownloadAsync(
        ResourceDownloadRequest request,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.File.DownloadUrl))
        {
            return ResourceDownloadResult.Fail("该项目没有开放第三方下载，请到 CurseForge 网站手动下载。");
        }

        var directory = ResourceRepository.GetDirectory(request.InstanceDirectory, request.Kind);
        PathUtil.EnsureDirectory(directory);

        return request.Kind == ResourceKind.World
            ? await DownloadWorldAsync(request, directory, progress, ct).ConfigureAwait(false)
            : await DownloadFileAsync(request, directory, progress, ct).ConfigureAwait(false);
    }

    public async Task<ResourceDownloadResult> DownloadToFolderAsync(
        ResourceFile file,
        string directory,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file.DownloadUrl))
        {
            return ResourceDownloadResult.Fail("该项目没有开放第三方下载，请到资源站手动下载。");
        }

        if (!Directory.Exists(directory))
        {
            return ResourceDownloadResult.Fail("下载目录不存在。");
        }

        var fileName = Path.GetFileName(file.FileName);
        if (!PathUtil.IsValidFileName(fileName))
        {
            return ResourceDownloadResult.Fail($"文件名不合法：{file.FileName}");
        }

        var target = TryReserveUniqueTarget(directory, fileName);
        if (target is null)
        {
            return ResourceDownloadResult.Fail($"同名文件正在下载：{fileName}");
        }

        try
        {
            var result = await DownloadFileCoreAsync(file, target, target, progress, ct).ConfigureAwait(false);

            if (result.Success)
            {
                _log.Info($"已下载文件：{target}");
            }
            else
            {
                // 失败时清掉半成品，否则下次同名下载会把残缺 .part 当续传起点
                TryDeleteFile(target);
                TryDeleteFile(target + ".part");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(target);
            TryDeleteFile(target + ".part");
            throw;
        }
        finally
        {
            Release(target);
        }
    }

    private async Task<ResourceDownloadResult> DownloadFileAsync(
        ResourceDownloadRequest request,
        string directory,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
    {
        var fileName = string.IsNullOrWhiteSpace(request.TargetFileName)
            ? Path.GetFileName(request.File.FileName)
            : Path.GetFileName(request.TargetFileName.Trim());

        if (!PathUtil.IsValidFileName(fileName))
        {
            return ResourceDownloadResult.Fail($"文件名不合法：{fileName}");
        }

        string target;
        string temp;

        if (request.ReplacePath is { Length: > 0 } replacePath)
        {
            if (Directory.Exists(replacePath))
            {
                return ResourceDownloadResult.Fail("当前资源是目录形式，无法自动替换。");
            }

            var disabled = replacePath.EndsWith(ResourceRepository.DisabledSuffix, StringComparison.OrdinalIgnoreCase);
            var targetName = disabled ? fileName + ResourceRepository.DisabledSuffix : fileName;

            target = Path.Combine(directory, targetName);

            // 新版本文件名可能被另一个无关文件占用；与 TargetFileName 分支一致，先拒绝覆盖。
            if (!PathUtil.IsSamePath(target, replacePath)
                && (File.Exists(target) || Directory.Exists(target)))
            {
                return ResourceDownloadResult.Fail($"已存在同名文件：{Path.GetFileName(target)}");
            }

            if (!TryReserve(target))
            {
                return ResourceDownloadResult.Fail("该资源正在更新，请稍后再试。");
            }

            temp = target + ".download";
        }
        else if (!string.IsNullOrWhiteSpace(request.TargetFileName))
        {
            target = Path.Combine(directory, fileName);
            if (File.Exists(target)
                || Directory.Exists(target)
                || File.Exists(target + ResourceRepository.DisabledSuffix))
            {
                return ResourceDownloadResult.Fail($"已存在同名文件：{fileName}");
            }

            if (!TryReserve(target))
            {
                return ResourceDownloadResult.Fail($"同名文件正在下载：{fileName}");
            }

            temp = target;
        }
        else
        {
            var reservedTarget = TryReserveUniqueTarget(directory, fileName);
            if (reservedTarget is null)
            {
                return ResourceDownloadResult.Fail($"同名文件正在下载：{fileName}");
            }

            target = reservedTarget;
            temp = target;
        }

        try
        {
            var result = await DownloadFileCoreAsync(request.File, temp, target, progress, ct)
                .ConfigureAwait(false);

            if (!result.Success)
            {
                if (!PathUtil.IsSamePath(temp, target))
                {
                    TryDeleteFile(temp);
                }

                TryDeleteFile(temp + ".part");
                return result;
            }

            if (request.ReplacePath is { Length: > 0 } replacedPath
                && !PathUtil.IsSamePath(replacedPath, target))
            {
                if (!TryDeleteFile(replacedPath))
                {
                    // 旧文件被游戏或杀软占用时删不掉，退一步改名禁用，避免新旧版本同时被加载
                    if (!TryDisableFile(replacedPath))
                    {
                        _log.Warn($"旧资源删除失败，新旧文件会同时存在：{replacedPath}");
                        return ResourceDownloadResult.Fail(
                            $"新文件已下载，但旧文件无法删除（可能被游戏或杀毒软件占用）："
                            + $"{Path.GetFileName(replacedPath)}。请关闭游戏后手动删除旧文件，否则两个版本会同时加载。");
                    }

                    _log.Warn($"旧资源删除失败，已改为禁用：{replacedPath}");
                }
            }

            _log.Info($"已下载 {ResourceRepository.DisplayName(request.Kind)}：{fileName}");
            return result;
        }
        catch (OperationCanceledException)
        {
            // 取消时清掉半成品，免得续传把旧数据拼进来
            TryDeleteFile(temp);
            TryDeleteFile(temp + ".part");
            throw;
        }
        finally
        {
            Release(target);
        }
    }

    private async Task<ResourceDownloadResult> DownloadFileCoreAsync(
        ResourceFile file,
        string tempPath,
        string targetPath,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
    {
        var fileName = Path.GetFileName(file.FileName);

        var requests = new[]
        {
            new DownloadRequest
            {
                Name = fileName,
                Candidates = _resolver.Resolve(file.DownloadUrl!, DownloadUrlKind.ModPlatform),
                TargetPath = tempPath,
                Checker = FileChecker.Of(file.Sha1, file.FileLength),
            },
        };

        var batch = new DownloadBatch(_downloader, _log);
        var progressAdapter = progress is null
            ? null
            : new InlineProgress<DownloadBatchProgress>(value =>
                progress.Report(ToInstallProgress("下载 " + fileName, value)));

        DownloadBatchResult batchResult;
        try
        {
            batchResult = await batch
                .RunAsync(requests, Math.Max(1, _downloadThreads()), progressAdapter, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"下载资源失败：{fileName}", ex);
            return ResourceDownloadResult.Fail("下载失败：" + ex.Message);
        }

        if (!batchResult.Success)
        {
            var error = batchResult.Failures.Count > 0
                ? batchResult.Failures[0].Error
                : "没有可用的下载源";
            return ResourceDownloadResult.Fail("下载失败：" + error);
        }

        try
        {
            if (!PathUtil.IsSamePath(tempPath, targetPath))
            {
                File.Move(tempPath, targetPath, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"保存资源文件失败：{targetPath}", ex);
            return ResourceDownloadResult.Fail("文件已下载，但保存失败：" + ex.Message);
        }

        return ResourceDownloadResult.Ok(targetPath);
    }

    private async Task<ResourceDownloadResult> DownloadWorldAsync(
        ResourceDownloadRequest request,
        string savesDirectory,
        IProgress<InstallProgress>? progress,
        CancellationToken ct)
    {
        var tempZip = Path.Combine(Path.GetTempPath(), $"mclauncher-world-{Guid.NewGuid():N}.zip");

        try
        {
            var requests = new[]
            {
                new DownloadRequest
                {
                    Name = request.File.FileName,
                    Candidates = _resolver.Resolve(request.File.DownloadUrl!, DownloadUrlKind.ModPlatform),
                    TargetPath = tempZip,
                    Checker = FileChecker.Of(request.File.Sha1, request.File.FileLength),
                },
            };

            var batch = new DownloadBatch(_downloader, _log);
            var progressAdapter = progress is null
                ? null
                : new InlineProgress<DownloadBatchProgress>(value =>
                    progress.Report(ToInstallProgress("下载 " + request.File.FileName, value)));

            var batchResult = await batch
                .RunAsync(requests, Math.Max(1, _downloadThreads()), progressAdapter, ct)
                .ConfigureAwait(false);

            if (!batchResult.Success)
            {
                var error = batchResult.Failures.Count > 0
                    ? batchResult.Failures[0].Error
                    : "没有可用的下载源";
                return ResourceDownloadResult.Fail("下载失败：" + error);
            }

            progress?.Report(new InstallProgress { Stage = "解压存档", Completed = 0, Total = 1 });

            var extractDirectory = Path.Combine(Path.GetTempPath(), $"mclauncher-world-{Guid.NewGuid():N}");
            PathUtil.EnsureDirectory(extractDirectory);
            try
            {
                ArchiveUtil.ExtractZip(tempZip, extractDirectory);

                var worldRoot = FindWorldRoot(extractDirectory)
                                ?? extractDirectory;
                var baseName = PathUtil.MakeSafeFileName(
                    Path.GetFileNameWithoutExtension(request.File.FileName));
                var target = TryReserveUniqueTarget(savesDirectory, baseName);
                if (target is null)
                {
                    return ResourceDownloadResult.Fail("同名存档正在安装，请稍后再试。");
                }

                try
                {
                    MoveDirectory(worldRoot, target);
                }
                finally
                {
                    Release(target);
                }

                progress?.Report(new InstallProgress { Stage = "解压存档", Completed = 1, Total = 1 });
                _log.Info($"已下载世界存档：{request.File.FileName} → {target}");
                return ResourceDownloadResult.Ok(target);
            }
            finally
            {
                TryDeleteDirectory(extractDirectory);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warn($"下载世界存档失败：{request.File.FileName}", ex);
            return ResourceDownloadResult.Fail("下载失败：" + ex.Message);
        }
        finally
        {
            TryDeleteFile(tempZip);
            TryDeleteFile(tempZip + ".part");
        }
    }

    private static InstallProgress ToInstallProgress(string stage, DownloadBatchProgress progress) => new()
    {
        Stage = stage,
        Completed = progress.Completed + progress.Skipped,
        Total = progress.Total,
        DownloadedBytes = progress.DownloadedBytes,
        TotalBytes = progress.TotalBytes,
        Current = progress.Current,
        ActiveFiles = progress.ActiveFiles,
        BytesPerSecond = progress.BytesPerSecond,
    };

    private static string? FindWorldRoot(string directory)
    {
        if (File.Exists(Path.Combine(directory, "level.dat")))
        {
            return directory;
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (File.Exists(Path.Combine(child, "level.dat")))
            {
                return child;
            }

            foreach (var grandChild in Directory.EnumerateDirectories(child))
            {
                if (File.Exists(Path.Combine(grandChild, "level.dat")))
                {
                    return grandChild;
                }
            }
        }

        return null;
    }

    // 同一路径同一时刻只许一个任务写，否则两个任务会互相覆盖 .part
    private static readonly object TargetGate = new();
    private static readonly HashSet<string> ReservedTargets = new(StringComparer.OrdinalIgnoreCase);

    private static bool TryReserve(string target)
    {
        lock (TargetGate)
        {
            return ReservedTargets.Add(target);
        }
    }

    private static void Release(string target)
    {
        lock (TargetGate)
        {
            ReservedTargets.Remove(target);
        }
    }

    private static string? TryReserveUniqueTarget(string directory, string fileName)
    {
        var baseTarget = Path.Combine(directory, fileName);
        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);

        lock (TargetGate)
        {
            if (ReservedTargets.Contains(baseTarget))
            {
                return null;
            }

            if (!File.Exists(baseTarget) && !Directory.Exists(baseTarget))
            {
                ReservedTargets.Add(baseTarget);
                return baseTarget;
            }

            for (var index = 2; index < 1000; index++)
            {
                var candidate = Path.Combine(directory, $"{name} ({index}){extension}");
                if (!File.Exists(candidate) && !Directory.Exists(candidate)
                    && !ReservedTargets.Contains(candidate))
                {
                    ReservedTargets.Add(candidate);
                    return candidate;
                }
            }

            var fallback = Path.Combine(directory, $"{name}_{Guid.NewGuid():N}{extension}");
            ReservedTargets.Add(fallback);
            return fallback;
        }
    }

    // 跨卷时 Directory.Move 会抛，退化成复制再删
    private static void MoveDirectory(string source, string target)
    {
        var sourceRoot = Path.GetPathRoot(Path.GetFullPath(source)) ?? string.Empty;
        var targetRoot = Path.GetPathRoot(Path.GetFullPath(target)) ?? string.Empty;

        if (string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(source, target);
            return;
        }

        try
        {
            CopyDirectory(source, target);
        }
        catch
        {
            // 复制一半失败就清掉目标，别留下半残的存档
            TryDeleteDirectory(target);
            throw;
        }

        // 源目录删不掉不算安装失败，外层还会再清一次
        TryDeleteDirectory(source);
    }

    private static void CopyDirectory(string source, string target)
    {
        PathUtil.EnsureDirectory(target);

        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            PathUtil.EnsureDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            PathUtil.EnsureParentDirectory(destination);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return true;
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

    private static bool TryDisableFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return true;
            }

            var disabled = path + ResourceRepository.DisabledSuffix;
            if (File.Exists(disabled))
            {
                return false;
            }

            File.Move(path, disabled);
            return true;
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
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
