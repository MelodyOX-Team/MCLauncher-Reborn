using System.IO;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

public sealed class ResourceUpdateCheckResult
{
    public IReadOnlyList<ResourceUpdateInfo> Updates { get; init; } = Array.Empty<ResourceUpdateInfo>();

    public int Checked { get; init; }

    public int Matched { get; init; }

    public int Unmatched => Math.Max(Checked - Matched, 0);
}

// 先用默认源匹配，没匹配到的再换另一个源；Modrinth 用 SHA-1 反查，CurseForge 用指纹
public sealed class ResourceUpdateService
{
    private const int FingerprintBatchSize = 100;

    private readonly CurseForgeService _curseForge;
    private readonly ModrinthService _modrinth;
    private readonly ILogger _log;

    public ResourceUpdateService(CurseForgeService curseForge, ModrinthService modrinth, ILogger log)
    {
        _curseForge = curseForge;
        _modrinth = modrinth;
        _log = log;
    }

    public async Task<ResourceUpdateCheckResult> CheckAsync(
        IReadOnlyList<LocalResource> resources,
        string? gameVersion,
        string? loaderName,
        ResourceSource preferredSource,
        IProgress<string>? status,
        CancellationToken ct)
    {
        var files = resources
            .Where(resource => resource.Kind is ResourceKind.Mod or ResourceKind.ResourcePack or ResourceKind.ShaderPack)
            .Where(resource => File.Exists(resource.FilePath))
            .ToList();

        if (files.Count == 0)
        {
            return new ResourceUpdateCheckResult();
        }

        var updates = new List<ResourceUpdateInfo>();
        var matchedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var sources = preferredSource == ResourceSource.Modrinth
            ? new[] { ResourceSource.Modrinth, ResourceSource.CurseForge }
            : new[] { ResourceSource.CurseForge, ResourceSource.Modrinth };

        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();

            var pending = files.Where(file => !matchedPaths.Contains(file.FilePath)).ToList();
            if (pending.Count == 0)
            {
                break;
            }

            if (source == ResourceSource.CurseForge && !_curseForge.IsConfigured)
            {
                _log.Info("未配置 CurseForge API Key，跳过 CurseForge 更新检查");
                continue;
            }

            IReadOnlyDictionary<string, ResourceUpdateInfo?> found;
            try
            {
                found = source == ResourceSource.Modrinth
                    ? await CheckModrinthAsync(pending, gameVersion, loaderName, status, ct).ConfigureAwait(false)
                    : await CheckCurseForgeAsync(pending, gameVersion, loaderName, status, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn($"{DisplayName(source)} 检查更新失败", ex);
                status?.Report($"{DisplayName(source)} 检查失败：" + ex.Message);
                continue;
            }

            foreach (var (path, update) in found)
            {
                matchedPaths.Add(path);
                if (update is not null)
                {
                    updates.Add(update);
                }
            }
        }

        _log.Info(
            $"检查更新完成：{files.Count} 个文件，匹配 {matchedPaths.Count} 个，"
            + $"可更新 {updates.Count} 个（优先 {DisplayName(preferredSource)}）");

        return new ResourceUpdateCheckResult
        {
            Updates = updates,
            Checked = files.Count,
            Matched = matchedPaths.Count,
        };
    }

    // 键存在=匹配到项目，值为 null=没有可更新版本
    private async Task<IReadOnlyDictionary<string, ResourceUpdateInfo?>> CheckModrinthAsync(
        IReadOnlyList<LocalResource> files,
        string? gameVersion,
        string? loaderName,
        IProgress<string>? status,
        CancellationToken ct)
    {
        // 同一哈希可能对应多份副本，用列表保证都参与匹配
        var hashMap = new Dictionary<string, List<LocalResource>>(StringComparer.OrdinalIgnoreCase);
        status?.Report("正在计算本地文件 SHA-1…");

        foreach (var resource in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var sha1 = await Task.Run(() => FileHash.ComputeSha1(resource.FilePath, ct), ct).ConfigureAwait(false);
                if (hashMap.TryGetValue(sha1, out var sameFiles))
                {
                    sameFiles.Add(resource);
                }
                else
                {
                    hashMap[sha1] = new List<LocalResource> { resource };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"计算文件 SHA-1 失败：{resource.FileName}", ex);
            }
        }

        var result = new Dictionary<string, ResourceUpdateInfo?>(StringComparer.OrdinalIgnoreCase);
        if (hashMap.Count == 0)
        {
            return result;
        }

        status?.Report($"正在查询 Modrinth（{hashMap.Count} 个文件）…");
        var matches = await _modrinth.MatchHashesAsync(hashMap.Keys.ToList(), ct).ConfigureAwait(false);

        foreach (var (hash, current) in matches)
        {
            ct.ThrowIfCancellationRequested();

            if (!hashMap.TryGetValue(hash, out var resources))
            {
                continue;
            }

            foreach (var resource in resources)
            {
                ct.ThrowIfCancellationRequested();
                result[resource.FilePath] = null;

                if (string.IsNullOrWhiteSpace(current.ProjectId))
                {
                    continue;
                }

                IReadOnlyList<ModrinthVersion> versions;
                try
                {
                    versions = await _modrinth
                        .GetVersionsAsync(current.ProjectId, resource.Kind, gameVersion, loaderName, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.Warn($"查询 Modrinth 项目版本失败：{current.ProjectId}", ex);
                    continue;
                }

                var latest = ModrinthService.PickBestVersion(versions, resource.Kind, loaderName);
                if (latest is null
                    || latest.Id == current.Id
                    || latest.PublishedAt <= current.PublishedAt)
                {
                    continue;
                }

                var file = ModrinthService.ToResourceFile(latest, resource.Kind);
                if (file is null || string.IsNullOrWhiteSpace(file.DownloadUrl))
                {
                    continue;
                }

                result[resource.FilePath] = new ResourceUpdateInfo
                {
                    Resource = resource,
                    Source = ResourceSource.Modrinth,
                    File = file,
                    CurrentVersionText = resource.Version ?? CurrentVersionText(current),
                };
            }
        }

        return result;
    }

    private static string CurrentVersionText(ModrinthVersion version) =>
        string.IsNullOrWhiteSpace(version.Name) ? version.VersionNumber : version.Name;

    private async Task<IReadOnlyDictionary<string, ResourceUpdateInfo?>> CheckCurseForgeAsync(
        IReadOnlyList<LocalResource> files,
        string? gameVersion,
        string? loaderName,
        IProgress<string>? status,
        CancellationToken ct)
    {
        var fingerprintMap = new Dictionary<uint, List<LocalResource>>();
        status?.Report("正在计算本地文件指纹…");

        foreach (var resource in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var fingerprint = await Task.Run(
                        () => MurmurHash2.ComputeFileFingerprint(resource.FilePath),
                        ct)
                    .ConfigureAwait(false);

                if (fingerprintMap.TryGetValue(fingerprint, out var sameFiles))
                {
                    sameFiles.Add(resource);
                }
                else
                {
                    fingerprintMap[fingerprint] = new List<LocalResource> { resource };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"计算文件指纹失败：{resource.FileName}", ex);
            }
        }

        var result = new Dictionary<string, ResourceUpdateInfo?>(StringComparer.OrdinalIgnoreCase);
        if (fingerprintMap.Count == 0)
        {
            return result;
        }

        status?.Report($"正在查询 CurseForge（{fingerprintMap.Count} 个文件）…");

        var matches = new List<CurseForgeFingerprintMatch>();
        var fingerprints = fingerprintMap.Keys.ToList();

        for (var offset = 0; offset < fingerprints.Count; offset += FingerprintBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = fingerprints.Skip(offset).Take(FingerprintBatchSize).ToList();
            matches.AddRange(await _curseForge.MatchFingerprintsAsync(batch, ct).ConfigureAwait(false));
        }

        foreach (var match in matches)
        {
            ct.ThrowIfCancellationRequested();

            if (!fingerprintMap.TryGetValue(match.Fingerprint, out var resources))
            {
                continue;
            }

            foreach (var resource in resources)
            {
                result[resource.FilePath] = null;
            }

            IReadOnlyList<CurseForgeFile> filesForVersion;
            try
            {
                filesForVersion = await _curseForge
                    .GetFilesAsync(match.ProjectId, gameVersion, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                _log.Warn($"查询 CurseForge 项目文件失败：{match.ProjectId}", ex);
                continue;
            }

            foreach (var resource in resources)
            {
                ct.ThrowIfCancellationRequested();

                // 兜底的 LatestFiles 可能混有其它大版本的文件，必须按 gameVersion 过滤；版本未知时不要兜底。
                var latest = CurseForgeService.PickBestFile(filesForVersion, resource.Kind, loaderName)
                             ?? (string.IsNullOrWhiteSpace(gameVersion)
                                 ? null
                                 : CurseForgeService.PickBestFile(
                                     match.LatestFiles
                                         .Where(file => file.GameVersions.Any(version =>
                                             string.Equals(version, gameVersion, StringComparison.OrdinalIgnoreCase)))
                                         .ToList(),
                                     resource.Kind,
                                     loaderName));

                if (latest is null
                    || latest.Id == match.File.Id
                    || latest.FileDate < match.File.FileDate
                    || string.IsNullOrWhiteSpace(latest.DownloadUrl))
                {
                    continue;
                }

                result[resource.FilePath] = new ResourceUpdateInfo
                {
                    Resource = resource,
                    Source = ResourceSource.CurseForge,
                    File = ResourceFile.FromCurseForge(latest),
                    CurrentVersionText = resource.Version ?? match.File.DisplayName,
                };
            }
        }

        return result;
    }

    private static string DisplayName(ResourceSource source) =>
        source == ResourceSource.Modrinth ? "Modrinth" : "CurseForge";
}
