using System.Diagnostics;
using System.Text.RegularExpressions;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// 探测跑 java -XshowSettings:properties -version，属性表打在 stderr 上；个别 JRE 不认这个选项，退回 -version
public sealed partial class JavaService
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    private const int ScanDepth = 4;

    private const int ScanDirectoryLimit = 512;

    private readonly ILogger _log;
    private readonly string? _managedRuntimeRoot;
    private IReadOnlyList<JavaInfo>? _cache;

    public JavaService(ILogger log, string? managedRuntimeRoot = null)
    {
        _log = log;
        _managedRuntimeRoot = managedRuntimeRoot;
    }

    [GeneratedRegex(@"java\.version\s*=\s*(\S+)")]
    private static partial Regex VersionPropertyPattern();

    [GeneratedRegex(@"java\.home\s*=\s*(.+)")]
    private static partial Regex HomePropertyPattern();

    [GeneratedRegex(@"java\.vendor\s*=\s*(.+)")]
    private static partial Regex VendorPropertyPattern();

    [GeneratedRegex(@"os\.arch\s*=\s*(\S+)")]
    private static partial Regex ArchPropertyPattern();

    [GeneratedRegex(@"sun\.arch\.data\.model\s*=\s*(\S+)")]
    private static partial Regex ArchModelPattern();

    [GeneratedRegex(@"java\.version\.date\s*=\s*(\S+)")]
    private static partial Regex VersionDatePattern();

    [GeneratedRegex("version \"([^\"]+)\"")]
    private static partial Regex VersionQuotedPattern();

    public IReadOnlyList<string> EnumerateCandidates()
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var executable = GameEnvironment.IsWindows ? "java.exe" : "java";

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            AddIfExists(results, System.IO.Path.Combine(javaHome!, "bin", executable));
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var segment in pathVariable.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            AddIfExists(results, System.IO.Path.Combine(segment.Trim(), executable));
        }

        foreach (var root in EnumerateInstallRoots())
        {
            CollectJavaUnder(results, root, executable);
        }

        foreach (var root in EnumerateManagedRuntimeRoots())
        {
            CollectJavaUnder(results, root, executable);
        }

        return results.ToList();
    }

    public JavaInfo? Probe(string javaPath, CancellationToken ct = default)
    {
        if (!File.Exists(javaPath))
        {
            return null;
        }

        string stderr;
        string stdout;
        var exitCode = RunJava(javaPath, new[] { "-XshowSettings:properties", "-version" }, out stdout, out stderr, ct);

        var combined = stderr + Environment.NewLine + stdout;
        var info = ParseProperties(javaPath, combined);

        if (info is null)
        {
            exitCode = RunJava(javaPath, new[] { "-version" }, out stdout, out stderr, ct);
            combined = stderr + Environment.NewLine + stdout;
            info = ParseProperties(javaPath, combined, allowFallbackVersion: true);
        }

        if (info is null)
        {
            _log.Warn($"Java 探测失败（exit={exitCode}）：{javaPath}");
            return null;
        }

        if (!info.Is64Bit)
        {
            // 32 位一律不返回，上层当没有 Java 处理
            _log.Warn($"已忽略 32 位 Java：{javaPath}（{info.RawVersion}）");
            return null;
        }

        return info;
    }

    public IReadOnlyList<JavaInfo> Detect(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _cache is not null)
        {
            return _cache;
        }

        var candidates = EnumerateCandidates();
        _log.Info($"开始探测 Java，候选路径 {candidates.Count} 个");

        var found = new List<JavaInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in candidates)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var info = Probe(candidate, ct);
            if (info is null)
            {
                continue;
            }

            var key = PathUtil.Normalize(info.Path);
            if (seen.Add(key))
            {
                found.Add(info);
            }
        }

        found.Sort((a, b) => b.SortKey.CompareTo(a.SortKey));

        // 取消时结果可能不完整，写进缓存会让后续误判「没有可用 Java」并重复下载 JDK。
        if (!ct.IsCancellationRequested)
        {
            _cache = found;
        }

        _log.Info(found.Count == 0
            ? "没有发现可用的 Java 运行时"
            : $"发现 {found.Count} 个可用 Java：{string.Join("，", found.Select(j => $"Java {j.MajorVersion}"))}");

        return found;
    }

    // 只往上找版本；Java 8 必须精确匹配，否则会拿 17 去跑 1.12 的 Forge
    public JavaInfo? SelectBest(int requiredMajor, IReadOnlyList<JavaInfo>? candidates = null)
    {
        var pool = candidates ?? Detect();
        if (pool.Count == 0)
        {
            return null;
        }

        var exact = pool.Where(j => j.MajorVersion == requiredMajor)
            .OrderByDescending(j => j.SortKey)
            .FirstOrDefault();
        if (exact is not null)
        {
            return exact;
        }

        var newer = pool.Where(j => j.MajorVersion > requiredMajor)
            .OrderBy(j => j.MajorVersion)
            .ThenByDescending(j => j.PatchVersion)
            .FirstOrDefault();

        return requiredMajor == JavaVersionRequirement.DefaultMajorVersion ? null : newer;
    }

    public void Invalidate() => _cache = null;

    public static (int Major, int Minor, int Patch, int Build) NormalizeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return (0, 0, 0, 0);
        }

        var parts = version!.Split('.', '_', '-', '+');
        var numbers = new List<int>(4);
        foreach (var part in parts)
        {
            if (int.TryParse(part, out var value))
            {
                numbers.Add(value);
            }
        }

        if (numbers.Count == 0)
        {
            return (0, 0, 0, 0);
        }

        if (numbers[0] == 1 && numbers.Count >= 2)
        {
            numbers.RemoveAt(0);
        }

        return (
            numbers[0],
            numbers.Count > 1 ? numbers[1] : 0,
            numbers.Count > 2 ? numbers[2] : 0,
            numbers.Count > 3 ? numbers[3] : 0);
    }

    private JavaInfo? ParseProperties(string javaPath, string output, bool allowFallbackVersion = true)
    {
        var version = Match(VersionPropertyPattern(), output);

        if (version is null && allowFallbackVersion)
        {
            version = Match(VersionQuotedPattern(), output);
        }

        if (version is null)
        {
            return null;
        }

        var archModel = Match(ArchModelPattern(), output);
        var arch = Match(ArchPropertyPattern(), output);

        var is64Bit = archModel == "64"
                      || arch is "amd64" or "x86_64" or "aarch64" or "arm64" or "ppc64le" or "s390x";

        var (major, minor, patch, build) = NormalizeVersion(version);

        return new JavaInfo
        {
            Path = javaPath,
            RawVersion = version,
            MajorVersion = major,
            MinorVersion = minor,
            PatchVersion = patch,
            BuildVersion = build,
            Vendor = Match(VendorPropertyPattern(), output),
            JavaHome = Match(HomePropertyPattern(), output),
            Architecture = arch,
            Is64Bit = is64Bit,
            VersionDate = Match(VersionDatePattern(), output),
        };
    }

    private int RunJava(string javaPath, IReadOnlyList<string> arguments, out string stdout, out string stderr, CancellationToken ct)
    {
        stdout = string.Empty;
        stderr = string.Empty;

        try
        {
            var startInfo = new ProcessStartInfo(javaPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };

            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return -1;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);

            if (!process.WaitForExit((int)ProbeTimeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }

                _log.Warn($"Java 探测超时（{ProbeTimeout.TotalSeconds:0} 秒）：{javaPath}");
                return -1;
            }

            stdout = SafeGet(stdoutTask);
            stderr = SafeGet(stderrTask);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            return -1;
        }
        catch (Exception ex)
        {
            _log.Warn($"无法执行 Java：{javaPath}", ex);
            return -1;
        }
    }

    private static string SafeGet(Task<string> task)
    {
        try
        {
            return task.Wait(TimeSpan.FromSeconds(2)) ? task.Result : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? Match(Regex pattern, string text)
    {
        var match = pattern.Match(text);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static void AddIfExists(HashSet<string> results, string path)
    {
        try
        {
            if (File.Exists(path))
            {
                results.Add(System.IO.Path.GetFullPath(path));
            }
        }
        catch (ArgumentException)
        {
        }
    }

    private static void CollectJavaUnder(HashSet<string> results, string root, string executable)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        var visited = 0;
        try
        {
            foreach (var directory in EnumerateDirectoriesSafe(root, ScanDepth))
            {
                if (++visited > ScanDirectoryLimit)
                {
                    break;
                }

                AddIfExists(results, System.IO.Path.Combine(directory, "bin", executable));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // WindowsApps 之类的系统目录读不了，跳过
        }
    }

    private static IEnumerable<string> EnumerateDirectoriesSafe(string root, int maxDepth)
    {
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 0));

        while (queue.Count > 0)
        {
            var (path, depth) = queue.Dequeue();
            yield return path;

            if (depth >= maxDepth)
            {
                continue;
            }

            IReadOnlyList<string> children;
            try
            {
                children = Directory.GetDirectories(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                queue.Enqueue((child, depth + 1));
            }
        }
    }

    private static IEnumerable<string> EnumerateInstallRoots()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var vendors = new[]
        {
            "Java",
            "Eclipse Adoptium",
            "Eclipse Foundation",
            "Microsoft",
            "Zulu",
            "BellSoft",
            "Amazon Corretto",
            "AdoptOpenJDK",
            "Semeru",
            "SapMachine",
            "JetBrains",
            "Liberica",
        };

        foreach (var basePath in new[] { programFiles, programFilesX86 })
        {
            if (string.IsNullOrEmpty(basePath))
            {
                continue;
            }

            foreach (var vendor in vendors)
            {
                yield return System.IO.Path.Combine(basePath, vendor);
            }
        }

        if (!string.IsNullOrEmpty(localAppData))
        {
            yield return System.IO.Path.Combine(localAppData, "Programs", "Eclipse Adoptium");
            yield return System.IO.Path.Combine(localAppData, "Programs", "Microsoft");
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            // IntelliJ / Gradle 下载的 JDK 都在这
            yield return System.IO.Path.Combine(profile, ".jdks");
            yield return System.IO.Path.Combine(profile, ".gradle", "jdks");
            yield return System.IO.Path.Combine(profile, ".sdkman", "candidates", "java");
        }
    }

    private IEnumerable<string> EnumerateManagedRuntimeRoots()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            yield break;
        }

        // 微软商店版官方启动器下载的运行时
        var packages = System.IO.Path.Combine(localAppData, "Packages");
        if (Directory.Exists(packages))
        {
            foreach (var package in EnumerateDirectoriesSafe(packages, 0).Skip(1))
            {
                if (System.IO.Path.GetFileName(package).StartsWith("Microsoft.4297127D64EC6", StringComparison.OrdinalIgnoreCase))
                {
                    yield return System.IO.Path.Combine(package, "LocalCache", "Local", "runtime");
                }
            }
        }

        yield return _managedRuntimeRoot ?? System.IO.Path.Combine(ConfigRoot(localAppData), "java");
    }

    private static string ConfigRoot(string localAppData) => System.IO.Path.Combine(localAppData, "MCLauncher-Reborn");
}
