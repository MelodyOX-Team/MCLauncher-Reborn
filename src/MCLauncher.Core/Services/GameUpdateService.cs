using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

public sealed class GameUpdateCheckRequest
{
    public required string GameRoot { get; init; }

    public required string InstanceId { get; init; }

    public required string InstanceDirectory { get; init; }

    public string? BaseVersionId { get; init; }

    public string? LoaderName { get; init; }

    public string? LoaderVersion { get; init; }
}

public sealed class GameBodyUpdateInfo
{
    public bool Complete { get; init; }

    public int MissingCount { get; init; }
}

public sealed class LoaderUpdateInfo
{
    public ModLoaderKind? Kind { get; init; }

    public string Name { get; init; } = "原版";

    public string? CurrentVersion { get; init; }

    public string? LatestVersion { get; init; }

    public string? UnavailableReason { get; init; }

    public bool HasUpdate => Kind is not null && !string.IsNullOrWhiteSpace(LatestVersion);
}

public sealed class GameUpdateCheckResult
{
    public required GameBodyUpdateInfo Body { get; init; }

    public required LoaderUpdateInfo Loader { get; init; }

    public required ResourceUpdateCheckResult Mods { get; init; }

    public bool ModsCheckFailed { get; init; }

    public IReadOnlyList<MissingDependencyInfo> MissingDependencies { get; init; } =
        Array.Empty<MissingDependencyInfo>();

    public bool DependenciesChecked { get; init; }

    public bool DependenciesCheckFailed { get; init; }
}

public sealed class GameUpdateService
{
    private readonly GameInstaller _installer;
    private readonly ModLoaderService _modLoaders;
    private readonly VersionRepository _repository;
    private readonly VersionManifestService _manifests;
    private readonly ResourceRepository _resources;
    private readonly ResourceUpdateService _resourceUpdates;
    private readonly ResourceDependencyService _resourceDependencies;
    private readonly ResourceDownloadService _resourceDownloads;
    private readonly ILogger _log;

    public GameUpdateService(
        GameInstaller installer,
        ModLoaderService modLoaders,
        VersionRepository repository,
        VersionManifestService manifests,
        ResourceRepository resources,
        ResourceUpdateService resourceUpdates,
        ResourceDependencyService resourceDependencies,
        ResourceDownloadService resourceDownloads,
        ILogger log)
    {
        _installer = installer;
        _modLoaders = modLoaders;
        _repository = repository;
        _manifests = manifests;
        _resources = resources;
        _resourceUpdates = resourceUpdates;
        _resourceDependencies = resourceDependencies;
        _resourceDownloads = resourceDownloads;
        _log = log;
    }

    public async Task<GameUpdateCheckResult> CheckAsync(
        GameUpdateCheckRequest request,
        ResourceSource preferredSource,
        IProgress<string>? status,
        CancellationToken ct = default)
    {
        status?.Report("正在校验游戏本体文件…");

        var verify = await Task.Run(
                () => _installer.VerifyAsync(request.GameRoot, request.InstanceId, deep: true, ct),
                ct)
            .ConfigureAwait(false);

        var loader = await CheckLoaderAsync(request, ct).ConfigureAwait(false);

        status?.Report("正在检查已安装模组…");
        ResourceUpdateCheckResult mods;
        var modsFailed = false;
        IReadOnlyList<LocalResource> installedMods = Array.Empty<LocalResource>();

        if (string.IsNullOrWhiteSpace(request.BaseVersionId))
        {
            // 没记录原版版本时接口会返回任意版本的最新文件，宁可不推荐
            status?.Report("实例未记录游戏版本，已跳过模组更新检查");
            mods = new ResourceUpdateCheckResult();
        }
        else
        {
            try
            {
                installedMods = _resources.Scan(request.InstanceDirectory, ResourceKind.Mod);
                mods = await _resourceUpdates
                    .CheckAsync(installedMods, request.BaseVersionId, request.LoaderName, preferredSource, status, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn("检查模组更新失败", ex);
                status?.Report("模组更新检查失败：" + ex.Message);
                mods = new ResourceUpdateCheckResult();
                modsFailed = true;
            }
        }

        IReadOnlyList<MissingDependencyInfo> missingDependencies = Array.Empty<MissingDependencyInfo>();
        var dependenciesChecked = false;
        var dependenciesFailed = false;

        if (installedMods.Count > 0)
        {
            status?.Report("正在检查缺失的前置模组…");

            try
            {
                var snapshot = await _resourceDependencies
                    .InspectInstalledModsAsync(installedMods, preferredSource, ct)
                    .ConfigureAwait(false);

                missingDependencies = await _resourceDependencies
                    .FindMissingAsync(
                        snapshot,
                        snapshot.RequiredDependencies,
                        request.BaseVersionId,
                        request.LoaderName,
                        ct)
                    .ConfigureAwait(false);

                dependenciesChecked = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn("检查缺失前置失败", ex);
                status?.Report("前置检查失败：" + ex.Message);
                dependenciesFailed = true;
            }
        }

        return new GameUpdateCheckResult
        {
            Body = new GameBodyUpdateInfo
            {
                Complete = verify.Missing.Count == 0,
                MissingCount = verify.Missing.Count,
            },
            Loader = loader,
            Mods = mods,
            ModsCheckFailed = modsFailed,
            MissingDependencies = missingDependencies,
            DependenciesChecked = dependenciesChecked,
            DependenciesCheckFailed = dependenciesFailed,
        };
    }

    private async Task<LoaderUpdateInfo> CheckLoaderAsync(
        GameUpdateCheckRequest request,
        CancellationToken ct)
    {
        var parsed = ModLoaderService.ParseLoaderDescription(request.LoaderName);
        var current = request.LoaderVersion?.Trim();

        if (parsed is null)
        {
            var detected = string.IsNullOrWhiteSpace(request.LoaderName) ? "原版" : request.LoaderName!;
            return new LoaderUpdateInfo
            {
                Name = detected,
                CurrentVersion = current,
                UnavailableReason = string.Equals(detected, "原版", StringComparison.Ordinal)
                    ? null
                    : "暂不支持自动升级这种加载器",
            };
        }

        var kind = parsed.Value.Kind;
        var name = ModLoaderService.DisplayName(kind);

        if (kind is ModLoaderKind.Forge or ModLoaderKind.NeoForge
            && string.IsNullOrWhiteSpace(request.BaseVersionId))
        {
            return new LoaderUpdateInfo
            {
                Kind = kind,
                Name = name,
                CurrentVersion = current,
                UnavailableReason = "未记录游戏版本，暂时无法检查更新",
            };
        }

        try
        {
            var versions = await _modLoaders
                .ListLoaderVersionsAsync(kind, request.BaseVersionId ?? string.Empty, ct)
                .ConfigureAwait(false);

            var latest = versions.FirstOrDefault(option => option.IsLatest)?.Version
                         ?? versions.FirstOrDefault()?.Version;

            _log.Info(
                $"加载器检查：{name} {current ?? "(版本未知)"}"
                + $" / 原版 {request.BaseVersionId ?? "(未记录)"}"
                + $" / 最新 {latest ?? "(未知)"}");

            var normalizedCurrent = NormalizeLoaderVersion(current, request.BaseVersionId);
            var normalizedLatest = NormalizeLoaderVersion(latest, request.BaseVersionId);
            var hasUpdate = !string.IsNullOrWhiteSpace(normalizedCurrent)
                            && LauncherInfoService.IsNewerVersion(normalizedLatest, normalizedCurrent!);

            return new LoaderUpdateInfo
            {
                Kind = kind,
                Name = name,
                CurrentVersion = current,
                LatestVersion = hasUpdate ? latest : null,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 只有用户主动取消才中断；HTTP 超时的 TaskCanceledException 要走失败结果。
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn($"检查 {name} 更新失败", ex);
            return new LoaderUpdateInfo
            {
                Kind = kind,
                Name = name,
                CurrentVersion = current,
                UnavailableReason = "检查失败，可稍后重新检查",
            };
        }
    }

    // 旧版 Forge 的版本号可能带游戏版本前缀或后缀（如 1.12.2-14.23.5.2859、10.13.4.1614-1.7.10），
    // 按 ModLoaderService 的口径去掉后再比较，避免永远误报有更新。
    private static string? NormalizeLoaderVersion(string? version, string? gameVersion)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return version;
        }

        var text = version.Trim();
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            return text;
        }

        var baseVersion = gameVersion.Trim();
        var prefix = baseVersion + "-";
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[prefix.Length..];
        }

        var suffix = "-" + baseVersion;
        if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^suffix.Length];
        }

        return text;
    }

    public Task<InstallReport> RepairBodyAsync(
        GameUpdateCheckRequest request,
        InstallOptions options,
        IProgress<InstallProgress>? progress,
        CancellationToken ct = default) =>
        _installer.EnsureCompleteAsync(request.GameRoot, request.InstanceId, options, progress, ct);

    public async Task UpgradeLoaderAsync(
        GameUpdateCheckRequest request,
        ModLoaderKind kind,
        string targetVersion,
        InstallOptions options,
        IProgress<InstallProgress>? progress,
        CancellationToken ct = default)
    {
        var baseVersionId = request.BaseVersionId
                            ?? throw new InvalidOperationException("实例缺少原版版本信息，无法升级加载器。");

        // 实例名与原版版本相同（原地安装过加载器）时，本地同名 JSON 已合并了旧加载器，
        // 不能再当作原版基底，直接从版本清单获取原版 JSON。
        var baseVersion = string.Equals(baseVersionId, request.InstanceId, StringComparison.OrdinalIgnoreCase)
            ? null
            : _repository.TryLoad(request.GameRoot, baseVersionId);
        if (baseVersion is { InheritsFrom: not null })
        {
            baseVersion = null;
        }

        if (baseVersion is null)
        {
            progress?.Report(new InstallProgress
            {
                Stage = $"正在获取原版 {baseVersionId} 的版本信息",
                Completed = 0,
                Total = 1,
            });

            var entry = await _manifests.FindAsync(baseVersionId, ct).ConfigureAwait(false)
                        ?? throw new InvalidOperationException(
                            $"版本清单里找不到原版 {baseVersionId}，无法升级加载器。");

            baseVersion = await _manifests.GetVersionJsonAsync(entry, ct).ConfigureAwait(false);
            baseVersion.Id = baseVersionId;
            baseVersion.InheritsFrom = null;
        }

        var display = ModLoaderService.DisplayName(kind);

        progress?.Report(new InstallProgress
        {
            Stage = $"正在准备 {display} {targetVersion}",
            Completed = 0,
            Total = 1,
        });

        var loaderVersion = kind is ModLoaderKind.Fabric or ModLoaderKind.Quilt
            ? await _modLoaders
                .GetFabricLikeProfileAsync(kind, baseVersionId, targetVersion, ct)
                .ConfigureAwait(false)
            : await _modLoaders
                .GetForgeLikeVersionAsync(
                    kind, request.GameRoot, baseVersionId, targetVersion,
                    baseVersion, clientJarPath: null, options, progress, ct)
                .ConfigureAwait(false);

        var merged = VersionResolver.Merge(baseVersion, loaderVersion);
        merged.Id = request.InstanceId;
        merged.InheritsFrom = null;
        merged.Jar = request.InstanceId;

        // 与 InstallInstanceAsync 保持一致：记录真实的 Minecraft 版本，
        // 避免自定义命名或旧版 Forge 实例原地升级后丢失 ClientVersion。
        if (string.IsNullOrWhiteSpace(merged.ClientVersion))
        {
            var existingClientVersion = _repository
                .TryLoad(request.GameRoot, request.InstanceId)?.ClientVersion;
            merged.ClientVersion = !string.IsNullOrWhiteSpace(existingClientVersion)
                ? existingClientVersion
                : !string.IsNullOrWhiteSpace(baseVersion.ClientVersion)
                    ? baseVersion.ClientVersion
                    : baseVersionId;
        }

        // 先备份版本 JSON，依赖没补齐时要还原，否则留下指向半装加载器的配置
        var versionJsonPath = VersionRepository.VersionJsonPath(request.GameRoot, request.InstanceId);
        var backupJson = File.Exists(versionJsonPath)
            ? await File.ReadAllTextAsync(versionJsonPath, ct).ConfigureAwait(false)
            : null;

        _repository.Save(request.GameRoot, merged);

        try
        {
            var report = await _installer
                .EnsureCompleteAsync(request.GameRoot, request.InstanceId, options, progress, ct)
                .ConfigureAwait(false);

            if (!report.Success)
            {
                throw new InvalidOperationException(
                    $"加载器已写入，但依赖文件下载失败（{report.Failed} 个）");
            }
        }
        catch
        {
            RestoreInstanceVersionJson(versionJsonPath, backupJson);
            throw;
        }

        _log.Info($"实例 {request.InstanceId} 的加载器已原地升级到 {display} {targetVersion}");
    }

    private void RestoreInstanceVersionJson(string path, string? backupJson)
    {
        try
        {
            if (backupJson is null)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            else
            {
                PathUtil.EnsureParentDirectory(path);
                File.WriteAllText(path, backupJson);
            }

            _log.Warn($"加载器升级失败，已恢复实例版本 JSON：{path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Error($"恢复实例版本 JSON 失败，请手动还原：{path}", ex);
        }
    }

    public async Task<int> UpgradeModsAsync(
        string instanceDirectory,
        IReadOnlyList<ResourceUpdateInfo> updates,
        IProgress<InstallProgress>? progress,
        CancellationToken ct = default)
    {
        var succeeded = 0;

        foreach (var update in updates)
        {
            var result = await _resourceDownloads.DownloadAsync(
                new ResourceDownloadRequest
                {
                    Kind = ResourceKind.Mod,
                    File = update.File,
                    InstanceDirectory = instanceDirectory,
                    ReplacePath = update.Resource.FilePath,
                },
                progress,
                ct).ConfigureAwait(false);

            if (result.Success)
            {
                succeeded++;
            }
            else
            {
                _log.Warn($"更新模组 {update.Resource.FileName} 失败：{result.Error}");
            }
        }

        return succeeded;
    }

    public async Task<IReadOnlyList<MissingDependencyInfo>> InstallMissingDependenciesAsync(
        string instanceDirectory,
        IReadOnlyList<MissingDependencyInfo> dependencies,
        IProgress<InstallProgress>? progress,
        CancellationToken ct = default)
    {
        var failed = new List<MissingDependencyInfo>();

        foreach (var dependency in dependencies)
        {
            // 本地已有同一模组（版本号不同）时直接替换，否则会下载成「名字 (2).jar」留下两个版本
            var replacePath = FindExistingMod(instanceDirectory, dependency.File.FileName);

            var result = await _resourceDownloads.DownloadAsync(
                new ResourceDownloadRequest
                {
                    Kind = ResourceKind.Mod,
                    File = dependency.File,
                    InstanceDirectory = instanceDirectory,
                    ReplacePath = replacePath,
                },
                progress,
                ct).ConfigureAwait(false);

            if (!result.Success)
            {
                failed.Add(dependency);
                _log.Warn($"安装前置模组 {dependency.Name} 失败：{result.Error}");
            }
            else if (replacePath is not null)
            {
                _log.Info($"前置模组 {dependency.Name} 本地已有旧版本，已替换：{Path.GetFileName(replacePath)}");
            }
        }

        return failed;
    }

    // 按文件名主干（去掉版本号和加载器后缀）找同目录下已启用的同名模组；
    // 已禁用的旧版本不参与替换，否则新文件会被一起禁用，前置还是缺。
    private string? FindExistingMod(string instanceDirectory, string newFileName)
    {
        var key = ResourceName.FromFileName(newFileName);
        if (key.Length == 0)
        {
            return null;
        }

        var directory = ResourceRepository.GetDirectory(instanceDirectory, ResourceKind.Mod);
        if (!Directory.Exists(directory))
        {
            return null;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.jar"))
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(ResourceRepository.DisabledSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(ResourceName.FromFileName(name), key, StringComparison.Ordinal))
                {
                    return path;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录读不了就退回普通安装
            _log.Warn($"扫描实例模组目录失败：{directory}", ex);
        }

        return null;
    }
}
