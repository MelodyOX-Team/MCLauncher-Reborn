using System.IO;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// 已安装模组的项目 ID 和必需前置，用来判断某个前置到底装没装
public sealed class InstalledModSnapshot
{
    public HashSet<string> ModrinthProjectIds { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<int> CurseForgeProjectIds { get; } = new();

    public List<ResourceDependency> RequiredDependencies { get; } = new();

    public Dictionary<string, IReadOnlyList<ResourceDependency>> DependenciesByPath { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> ModrinthProjectIdByPath { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, int> CurseForgeProjectIdByPath { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    // 仅启用模组的项目 ID 到文件路径映射：禁用模组不算已安装，也不能用来补齐前置
    public Dictionary<string, string> EnabledModrinthPathByProjectId { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<int, string> EnabledCurseForgePathByProjectId { get; } = new();

    // 至少有一个来源的匹配请求成功完成；全失败时本地页面不要缓存「没匹配到」的结果
    public bool LookupCompleted { get; set; }

    // 本地扫到的全部模组，哈希匹配不上时按名称兜底判断前置装没装
    public IReadOnlyList<LocalResource> LocalMods { get; set; } = Array.Empty<LocalResource>();

    // 禁用的模组不会加载，不能算作已安装的前置
    public bool IsInstalled(ResourceDependency dependency) =>
        dependency.Source == ResourceSource.Modrinth
            ? dependency.ModrinthProjectId is { Length: > 0 } id && ModrinthProjectIds.Contains(id)
            : dependency.CurseForgeProjectId > 0
              && CurseForgeProjectIds.Contains(dependency.CurseForgeProjectId);

    // 取已安装且启用模组记录的自身依赖，用于沿依赖链继续展开
    public IReadOnlyList<ResourceDependency> GetInstalledDependencies(ResourceDependency dependency)
    {
        string? path = null;
        if (dependency.Source == ResourceSource.Modrinth)
        {
            if (dependency.ModrinthProjectId is { Length: > 0 } id)
            {
                EnabledModrinthPathByProjectId.TryGetValue(id, out path);
            }
        }
        else if (dependency.CurseForgeProjectId > 0)
        {
            EnabledCurseForgePathByProjectId.TryGetValue(dependency.CurseForgeProjectId, out path);
        }

        return path is not null && DependenciesByPath.TryGetValue(path, out var dependencies)
            ? dependencies
            : Array.Empty<ResourceDependency>();
    }

    public void Add(
        string filePath,
        ResourceSource source,
        string? modrinthProjectId,
        int curseForgeProjectId,
        IReadOnlyList<ResourceDependency> dependencies,
        bool enabled = true)
    {
        DependenciesByPath[filePath] = dependencies;

        if (source == ResourceSource.Modrinth)
        {
            if (!string.IsNullOrWhiteSpace(modrinthProjectId))
            {
                ModrinthProjectIdByPath[filePath] = modrinthProjectId!;

                // 禁用模组仍保留路径供本地列表取分类，但项目 ID 不计入已安装集合
                if (enabled)
                {
                    ModrinthProjectIds.Add(modrinthProjectId!);
                    EnabledModrinthPathByProjectId[modrinthProjectId!] = filePath;
                }
            }
        }
        else if (curseForgeProjectId > 0)
        {
            CurseForgeProjectIdByPath[filePath] = curseForgeProjectId;

            if (enabled)
            {
                CurseForgeProjectIds.Add(curseForgeProjectId);
                EnabledCurseForgePathByProjectId[curseForgeProjectId] = filePath;
            }
        }

        // 禁用的模组不会加载，其声明的必需前置也不能作为前置检查的种子
        if (enabled)
        {
            foreach (var dependency in dependencies)
            {
                if (dependency.Kind == ResourceDependencyKind.Required)
                {
                    RequiredDependencies.Add(dependency);
                }
            }
        }
    }
}

// 用本地 jar 的哈希反查项目，再沿着必需前置一层层补齐
public sealed class ResourceDependencyService
{
    private const int FingerprintBatchSize = 100;

    private readonly ResourceRepository _resources;
    private readonly ModrinthService _modrinth;
    private readonly CurseForgeService _curseForge;
    private readonly ILogger _log;

    public ResourceDependencyService(
        ResourceRepository resources,
        ModrinthService modrinth,
        CurseForgeService curseForge,
        ILogger log)
    {
        _resources = resources;
        _modrinth = modrinth;
        _curseForge = curseForge;
        _log = log;
    }

    public async Task<InstalledModSnapshot> InspectInstalledModsAsync(
        string instanceDirectory,
        ResourceSource preferredSource,
        CancellationToken ct)
    {
        // Scan 会逐个打开 jar 读元数据；调用方多在 UI 线程，必须挪到线程池，否则大型整合包直接卡界面。
        var mods = await Task.Run(
                () => _resources.Scan(instanceDirectory, ResourceKind.Mod)
                    .Where(mod => File.Exists(mod.FilePath))
                    .ToList(),
                ct)
            .ConfigureAwait(false);

        return await InspectInstalledModsAsync(mods, preferredSource, ct).ConfigureAwait(false);
    }

    public async Task<InstalledModSnapshot> InspectInstalledModsAsync(
        IReadOnlyList<LocalResource> mods,
        ResourceSource preferredSource,
        CancellationToken ct)
    {
        var snapshot = new InstalledModSnapshot { LocalMods = mods };
        var matchedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attempted = false;
        var failed = false;

        var sources = preferredSource == ResourceSource.Modrinth
            ? new[] { ResourceSource.Modrinth, ResourceSource.CurseForge }
            : new[] { ResourceSource.CurseForge, ResourceSource.Modrinth };

        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();

            var pending = mods
                .Where(mod => mod.Kind == ResourceKind.Mod
                              && File.Exists(mod.FilePath)
                              && !matchedPaths.Contains(mod.FilePath))
                .ToList();

            if (pending.Count == 0)
            {
                break;
            }

            if (source == ResourceSource.CurseForge && !_curseForge.IsConfigured)
            {
                continue;
            }

            attempted = true;
            try
            {
                if (source == ResourceSource.Modrinth)
                {
                    await MatchModrinthAsync(pending, snapshot, matchedPaths, ct).ConfigureAwait(false);
                }
                else
                {
                    await MatchCurseForgeAsync(pending, snapshot, matchedPaths, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed = true;
                _log.Warn($"{DisplayName(source)} 匹配已安装模组失败", ex);
            }
        }

        snapshot.LookupCompleted = attempted && !failed;
        return snapshot;
    }

    // 本地列表分类筛选用：把文件匹配到项目后，再取项目的分类
    public async Task<(
        IReadOnlyDictionary<string, LocalResourceMetadata> Metadata,
        bool LookupCompleted)> InspectProjectMetadataAsync(
        IReadOnlyList<LocalResource> mods,
        ResourceSource preferredSource,
        CancellationToken ct)
    {
        var snapshot = await InspectInstalledModsAsync(mods, preferredSource, ct).ConfigureAwait(false);
        var metadata = new Dictionary<string, LocalResourceMetadata>(StringComparer.OrdinalIgnoreCase);

        var modrinthIds = snapshot.ModrinthProjectIdByPath.Values
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var modrinthProjects = await GetModrinthProjectsAsync(modrinthIds, ct).ConfigureAwait(false);

        foreach (var (path, projectId) in snapshot.ModrinthProjectIdByPath)
        {
            if (modrinthProjects.TryGetValue(projectId, out var project))
            {
                metadata[path] = new LocalResourceMetadata
                {
                    Source = ResourceSource.Modrinth,
                    ModrinthProjectId = projectId,
                    Categories = project.Categories,
                };
            }
        }

        var curseForgeIds = snapshot.CurseForgeProjectIdByPath.Values.Distinct().ToList();
        var curseForgeProjects = await GetCurseForgeProjectsAsync(curseForgeIds, ct).ConfigureAwait(false);

        foreach (var (path, projectId) in snapshot.CurseForgeProjectIdByPath)
        {
            if (curseForgeProjects.TryGetValue(projectId, out var project))
            {
                metadata[path] = new LocalResourceMetadata
                {
                    Source = ResourceSource.CurseForge,
                    CurseForgeProjectId = projectId,
                    Categories = project.AllCategories,
                };
            }
        }

        // 项目详情没取全时不要缓存「没分类」，下次刷新再试
        var completed = snapshot.LookupCompleted
                        && snapshot.ModrinthProjectIdByPath.Values.All(modrinthProjects.ContainsKey)
                        && snapshot.CurseForgeProjectIdByPath.Values.All(curseForgeProjects.ContainsKey);

        return (metadata, completed);
    }

    public async Task<IReadOnlyList<MissingDependencyInfo>> FindMissingAsync(
        InstalledModSnapshot installed,
        IReadOnlyList<ResourceDependency> dependencies,
        string? gameVersion,
        string? loaderName,
        CancellationToken ct)
    {
        var resolved = new List<ResolvedDependency>();
        var unresolved = new List<UnresolvedDependency>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<ResourceDependency>();

        foreach (var dependency in dependencies)
        {
            if (dependency.Kind == ResourceDependencyKind.Required)
            {
                queue.Enqueue(dependency);
            }
        }

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            var dependency = queue.Dequeue();
            var key = DependencyKey(dependency);
            if (key is null || !visited.Add(key))
            {
                continue;
            }

            if (installed.IsInstalled(dependency))
            {
                // 已安装的中间前置自己也可能缺前置，继续展开它记录的必需依赖
                foreach (var child in installed.GetInstalledDependencies(dependency))
                {
                    if (child.Kind == ResourceDependencyKind.Required)
                    {
                        queue.Enqueue(child);
                    }
                }

                continue;
            }

            ResolvedDependency? item;
            try
            {
                item = dependency.Source == ResourceSource.Modrinth
                    ? await ResolveModrinthAsync(
                        dependency, gameVersion, loaderName, ct).ConfigureAwait(false)
                    : await ResolveCurseForgeAsync(
                        dependency.CurseForgeProjectId, gameVersion, loaderName, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn($"解析缺失前置失败：{key}", ex);
                unresolved.Add(new UnresolvedDependency(dependency, "解析前置信息失败，请手动安装该前置"));
                continue;
            }

            if (item is null)
            {
                // 没有适配当前版本/加载器的文件，或缺少下载地址时不能静默丢弃：
                // 少一条就会让界面显示"前置已齐全"，启动后照样崩。
                _log.Warn($"前置 {key} 没有可下载的匹配文件，已计入缺失列表");
                unresolved.Add(new UnresolvedDependency(
                    dependency,
                    BuildUnresolvedReason(gameVersion, loaderName)));
                continue;
            }

            resolved.Add(item);

            // 前置自己也可能缺前置，继续往下找
            foreach (var child in item.Dependencies)
            {
                if (child.Kind == ResourceDependencyKind.Required)
                {
                    queue.Enqueue(child);
                }
            }
        }

        if (resolved.Count == 0 && unresolved.Count == 0)
        {
            return Array.Empty<MissingDependencyInfo>();
        }

        var modrinthProjects = await GetModrinthProjectsAsync(
            resolved
                .Where(item => item.Source == ResourceSource.Modrinth
                               && item.ModrinthProjectId is { Length: > 0 })
                .Select(item => item.ModrinthProjectId!)
                .Concat(unresolved
                    .Where(entry => entry.Dependency.Source == ResourceSource.Modrinth
                                    && entry.Dependency.ModrinthProjectId is { Length: > 0 })
                    .Select(entry => entry.Dependency.ModrinthProjectId!))
                .ToList(),
            ct).ConfigureAwait(false);
        var curseForgeProjects = await GetCurseForgeProjectsAsync(
            resolved
                .Where(item => item.Source == ResourceSource.CurseForge && item.CurseForgeProjectId > 0)
                .Select(item => item.CurseForgeProjectId)
                .Concat(unresolved
                    .Where(entry => entry.Dependency.Source == ResourceSource.CurseForge
                                    && entry.Dependency.CurseForgeProjectId > 0)
                    .Select(entry => entry.Dependency.CurseForgeProjectId))
                .ToList(),
            ct).ConfigureAwait(false);

        var result = new List<MissingDependencyInfo>(resolved.Count + unresolved.Count);

        foreach (var item in resolved)
        {
            ResourceProjectSummary? project = null;
            CurseForgeProject? curseForgeProject = null;

            if (item.Source == ResourceSource.Modrinth)
            {
                if (item.ModrinthProjectId is { Length: > 0 } id)
                {
                    modrinthProjects.TryGetValue(id, out project);
                }
            }
            else
            {
                curseForgeProjects.TryGetValue(item.CurseForgeProjectId, out curseForgeProject);
            }

            var name = project?.Name
                       ?? curseForgeProject?.Name
                       ?? item.File.DisplayName
                       ?? Path.GetFileNameWithoutExtension(item.File.FileName);

            // 文件被改过、来自另一个源或镜像时，指纹/SHA-1 匹配不上，项目 ID 对不上就会误报缺失；
            // 再用项目名、slug 和本地 modId、显示名、文件名核对一遍。
            if (IsLikelyInstalled(
                    installed,
                    name,
                    project?.Slug ?? curseForgeProject?.Slug,
                    ResourceName.FromFileName(item.File.FileName)))
            {
                _log.Info($"本地已存在 {name}，不再提示安装前置");
                continue;
            }

            result.Add(new MissingDependencyInfo
            {
                Source = item.Source,
                ModrinthProjectId = item.ModrinthProjectId,
                CurseForgeProjectId = item.CurseForgeProjectId,
                Name = name,
                Summary = project?.Summary ?? curseForgeProject?.Summary,
                IconUrl = project?.IconUrl ?? curseForgeProject?.LogoUrl,
                File = item.File,
            });
        }

        // 解析不到可下载文件的必需前置同样返回，界面不能据此误判「前置已齐全」
        foreach (var entry in unresolved)
        {
            var dependency = entry.Dependency;
            ResourceProjectSummary? project = null;
            CurseForgeProject? curseForgeProject = null;

            if (dependency.Source == ResourceSource.Modrinth)
            {
                if (dependency.ModrinthProjectId is { Length: > 0 } id)
                {
                    modrinthProjects.TryGetValue(id, out project);
                }
            }
            else
            {
                curseForgeProjects.TryGetValue(dependency.CurseForgeProjectId, out curseForgeProject);
            }

            var name = project?.Name
                       ?? curseForgeProject?.Name
                       ?? dependency.Project?.Name
                       ?? (dependency.Source == ResourceSource.Modrinth
                           ? dependency.ModrinthProjectId!
                           : $"CurseForge #{dependency.CurseForgeProjectId}");

            if (IsLikelyInstalled(
                    installed,
                    name,
                    project?.Slug ?? curseForgeProject?.Slug ?? dependency.Project?.Slug))
            {
                _log.Info($"本地已存在 {name}，不再提示安装前置");
                continue;
            }

            var summary = project?.Summary ?? curseForgeProject?.Summary ?? dependency.Project?.Summary;
            result.Add(new MissingDependencyInfo
            {
                Source = dependency.Source,
                ModrinthProjectId = dependency.ModrinthProjectId,
                CurseForgeProjectId = dependency.CurseForgeProjectId,
                Name = name,
                Summary = string.IsNullOrWhiteSpace(summary) ? entry.Reason : $"{entry.Reason}（{summary}）",
                IconUrl = project?.IconUrl ?? curseForgeProject?.LogoUrl ?? dependency.Project?.IconUrl,
                // 没有可下载文件时用占位 File 兼容现有返回结构；DownloadUrl 为空时下载流程会直接给出失败提示
                File = new ResourceFile
                {
                    FileName = PathUtil.MakeSafeFileName(name) + ".jar",
                    DisplayName = name,
                    DownloadUrl = null,
                },
            });
        }

        return result;
    }

    private static string BuildUnresolvedReason(string? gameVersion, string? loaderName)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(gameVersion))
        {
            parts.Add(gameVersion!);
        }

        if (!string.IsNullOrWhiteSpace(loaderName))
        {
            parts.Add(loaderName!);
        }

        var target = string.Join(" / ", parts);
        return target.Length == 0
            ? "未找到可下载的适配文件，请手动安装该前置"
            : $"未找到适配 {target} 的可下载文件，请手动安装该前置";
    }

    private async Task MatchModrinthAsync(
        IReadOnlyList<LocalResource> files,
        InstalledModSnapshot snapshot,
        HashSet<string> matchedPaths,
        CancellationToken ct)
    {
        var hashMap = new Dictionary<string, List<LocalResource>>(StringComparer.OrdinalIgnoreCase);

        foreach (var resource in files)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var sha1 = await Task.Run(
                        () => FileHash.ComputeSha1(resource.FilePath, ct),
                        ct)
                    .ConfigureAwait(false);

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

        if (hashMap.Count == 0)
        {
            return;
        }

        var matches = await _modrinth.MatchHashesAsync(hashMap.Keys.ToList(), ct).ConfigureAwait(false);

        foreach (var (hash, version) in matches)
        {
            ct.ThrowIfCancellationRequested();

            if (!hashMap.TryGetValue(hash, out var resources))
            {
                continue;
            }

            foreach (var resource in resources)
            {
                matchedPaths.Add(resource.FilePath);
                snapshot.Add(
                    resource.FilePath,
                    ResourceSource.Modrinth,
                    version.ProjectId,
                    0,
                    ModrinthService.ToDependencies(version),
                    resource.Enabled);
            }
        }
    }

    private async Task MatchCurseForgeAsync(
        IReadOnlyList<LocalResource> files,
        InstalledModSnapshot snapshot,
        HashSet<string> matchedPaths,
        CancellationToken ct)
    {
        var fingerprintMap = new Dictionary<uint, List<LocalResource>>();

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

        if (fingerprintMap.Count == 0)
        {
            return;
        }

        var matches = new List<CurseForgeFingerprintMatch>();
        var fingerprints = fingerprintMap.Keys.ToList();

        for (var offset = 0; offset < fingerprints.Count; offset += FingerprintBatchSize)
        {
            ct.ThrowIfCancellationRequested();

            matches.AddRange(await _curseForge
                .MatchFingerprintsAsync(
                    fingerprints.Skip(offset).Take(FingerprintBatchSize).ToList(),
                    ct)
                .ConfigureAwait(false));
        }

        foreach (var match in matches)
        {
            ct.ThrowIfCancellationRequested();

            if (match.Fingerprint == 0 || !fingerprintMap.TryGetValue(match.Fingerprint, out var resources))
            {
                continue;
            }

            foreach (var resource in resources)
            {
                matchedPaths.Add(resource.FilePath);
                snapshot.Add(
                    resource.FilePath,
                    ResourceSource.CurseForge,
                    null,
                    match.ProjectId,
                    CurseForgeService.ToDependencies(match.File),
                    resource.Enabled);
            }
        }
    }

    private async Task<ResolvedDependency?> ResolveModrinthAsync(
        ResourceDependency dependency,
        string? gameVersion,
        string? loaderName,
        CancellationToken ct)
    {
        var projectId = dependency.ModrinthProjectId!;
        var pinnedVersionId = dependency.ModrinthVersionId;

        // 作者指定了具体版本就优先用它，带筛选可能把这个版本筛掉，所以先不带筛选查
        var versions = await _modrinth
            .GetVersionsAsync(
                projectId,
                ResourceKind.Mod,
                string.IsNullOrWhiteSpace(pinnedVersionId) ? gameVersion : null,
                string.IsNullOrWhiteSpace(pinnedVersionId) ? loaderName : null,
                ct)
            .ConfigureAwait(false);

        var version = string.IsNullOrWhiteSpace(pinnedVersionId)
            ? null
            : versions.FirstOrDefault(v =>
                string.Equals(v.Id, pinnedVersionId, StringComparison.OrdinalIgnoreCase));

        if (version is null && !string.IsNullOrWhiteSpace(pinnedVersionId))
        {
            // 指定的版本已经不存在时，退回按游戏版本和加载器挑
            versions = await _modrinth
                .GetVersionsAsync(projectId, ResourceKind.Mod, gameVersion, loaderName, ct)
                .ConfigureAwait(false);
        }

        version ??= ModrinthService.PickBestVersion(versions, ResourceKind.Mod, loaderName);
        if (version is null)
        {
            return null;
        }

        var file = ModrinthService.ToResourceFile(version, ResourceKind.Mod);
        if (file is null || string.IsNullOrWhiteSpace(file.DownloadUrl))
        {
            return null;
        }

        return new ResolvedDependency
        {
            Source = ResourceSource.Modrinth,
            ModrinthProjectId = projectId,
            File = file,
            Dependencies = ModrinthService.ToDependencies(version),
        };
    }

    private async Task<ResolvedDependency?> ResolveCurseForgeAsync(
        int projectId,
        string? gameVersion,
        string? loaderName,
        CancellationToken ct)
    {
        var file = await _curseForge
            .PickBestFileAsync(projectId, ResourceKind.Mod, gameVersion, loaderName, ct)
            .ConfigureAwait(false);

        if (file is null || string.IsNullOrWhiteSpace(file.DownloadUrl))
        {
            return null;
        }

        return new ResolvedDependency
        {
            Source = ResourceSource.CurseForge,
            CurseForgeProjectId = projectId,
            File = ResourceFile.FromCurseForge(file),
            Dependencies = CurseForgeService.ToDependencies(file),
        };
    }

    private async Task<IReadOnlyDictionary<string, ResourceProjectSummary>> GetModrinthProjectsAsync(
        IReadOnlyCollection<string> projectIds,
        CancellationToken ct)
    {
        var result = new Dictionary<string, ResourceProjectSummary>(StringComparer.OrdinalIgnoreCase);
        var ids = projectIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ids.Count == 0)
        {
            return result;
        }

        try
        {
            foreach (var project in await _modrinth.GetProjectsAsync(ids, ct).ConfigureAwait(false))
            {
                if (project.ModrinthId is { Length: > 0 } id)
                {
                    result[id] = project;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn("获取前置项目信息失败（Modrinth）", ex);
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<int, CurseForgeProject>> GetCurseForgeProjectsAsync(
        IReadOnlyCollection<int> projectIds,
        CancellationToken ct)
    {
        var result = new Dictionary<int, CurseForgeProject>();
        var ids = projectIds
            .Where(id => id > 0)
            .Distinct()
            .ToList();

        if (ids.Count == 0)
        {
            return result;
        }

        try
        {
            foreach (var project in await _curseForge.GetProjectsAsync(ids, ct).ConfigureAwait(false))
            {
                result[project.Id] = project;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warn("获取前置项目信息失败（CurseForge）", ex);
        }

        return result;
    }

    // 项目名、slug、待下载文件名只要和某个已启用模组的 modId/显示名/文件名对得上，就认为前置已装
    private static bool IsLikelyInstalled(
        InstalledModSnapshot installed,
        params string?[] projectNames)
    {
        if (installed.LocalMods.Count == 0)
        {
            return false;
        }

        var remote = new List<string>();
        foreach (var value in projectNames)
        {
            var key = ResourceName.Normalize(value);
            if (key.Length > 0)
            {
                remote.Add(key);
            }
        }

        if (remote.Count == 0)
        {
            return false;
        }

        foreach (var mod in installed.LocalMods)
        {
            if (mod.Kind != ResourceKind.Mod || !mod.Enabled)
            {
                continue;
            }

            foreach (var local in LocalNameKeys(mod))
            {
                foreach (var key in remote)
                {
                    if (ResourceName.LooksSame(local, key))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static IEnumerable<string> LocalNameKeys(LocalResource mod)
    {
        var modId = ResourceName.Normalize(mod.ModId);
        if (modId.Length > 0)
        {
            yield return modId;
        }

        var title = ResourceName.Normalize(mod.DisplayName);
        if (title.Length > 0)
        {
            yield return title;
        }

        var fileName = ResourceName.FromFileName(mod.FileName);
        if (fileName.Length > 0)
        {
            yield return fileName;
        }
    }

    private static string? DependencyKey(ResourceDependency dependency) => dependency.Source switch
    {
        ResourceSource.Modrinth when !string.IsNullOrWhiteSpace(dependency.ModrinthProjectId) =>
            "modrinth:" + dependency.ModrinthProjectId,
        ResourceSource.CurseForge when dependency.CurseForgeProjectId > 0 =>
            "curseforge:" + dependency.CurseForgeProjectId,
        _ => null,
    };

    private static string DisplayName(ResourceSource source) =>
        source == ResourceSource.Modrinth ? "Modrinth" : "CurseForge";

    private sealed class ResolvedDependency
    {
        public required ResourceSource Source { get; init; }

        public string? ModrinthProjectId { get; init; }

        public int CurseForgeProjectId { get; init; }

        public required ResourceFile File { get; init; }

        public required IReadOnlyList<ResourceDependency> Dependencies { get; init; }
    }

    private sealed class UnresolvedDependency
    {
        public UnresolvedDependency(ResourceDependency dependency, string reason)
        {
            Dependency = dependency;
            Reason = reason;
        }

        public ResourceDependency Dependency { get; }

        public string Reason { get; }
    }
}
