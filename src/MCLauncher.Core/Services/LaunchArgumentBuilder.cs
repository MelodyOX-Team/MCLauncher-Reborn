using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

public sealed class LaunchCommand
{
    public required string JavaPath { get; init; }

    public required string MainClass { get; init; }

    public required IReadOnlyList<string> JvmArguments { get; init; }

    public required IReadOnlyList<string> GameArguments { get; init; }

    public required string Classpath { get; init; }

    public required string WorkingDirectory { get; init; }

    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public GameProcessPriority Priority { get; init; } = GameProcessPriority.Normal;

    public string? WrapperCommand { get; init; }

    public IReadOnlyList<string> SensitiveValues { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ToArgumentList() =>
        JvmArguments.Concat(new[] { MainClass }).Concat(GameArguments).ToArray();

    // 仅开发期排查用，别写进日志
    public string ToDisplayString() => "java " + string.Join(' ', ToArgumentList().Select(QuoteIfNeeded));

    // 落盘日志用：访问令牌等敏感值打码，用户经常把日志拿去求助
    public string ToSafeDisplayString()
    {
        var secrets = SensitiveValues.Where(value => value.Length >= 4).ToArray();
        var redacted = new List<string>();
        var hideNext = false;

        foreach (var argument in ToArgumentList())
        {
            if (hideNext)
            {
                hideNext = false;
                redacted.Add("***");
                continue;
            }

            var separator = argument.IndexOf('=');
            if (separator > 0 && SensitiveArgumentNames.Contains(argument[..separator]))
            {
                redacted.Add(argument[..(separator + 1)] + "***");
                continue;
            }

            if (SensitiveArgumentNames.Contains(argument))
            {
                hideNext = true;
                redacted.Add(argument);
                continue;
            }

            // 旧版 JSON 把 ${auth_session} 当位置参数，没有参数名可依，只能按值替换
            var value = argument;
            foreach (var secret in secrets)
            {
                value = value.Replace(secret, "***", StringComparison.Ordinal);
            }

            redacted.Add(value);
        }

        return "java " + string.Join(' ', redacted.Select(QuoteIfNeeded));
    }

    private static readonly HashSet<string> SensitiveArgumentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "--accessToken",
        "--authSession",
        "--clientToken",
        "--session",
    };

    private static string QuoteIfNeeded(string value) =>
        value.Contains(' ') ? "\"" + value + "\"" : value;
}

// 把 classpath 里的原库路径换成启动器生成的补丁副本，原文件保持不动。
public readonly record struct LibraryReplacement(string OriginalPath, string ReplacementPath);

public sealed class LaunchContext
{
    public required GameVersionJson Version { get; init; }

    public required Account Account { get; init; }

    public required LaunchOptions Options { get; init; }

    public required string JavaPath { get; init; }

    public required string VersionId { get; init; }

    public required string GameDirectory { get; init; }

    public string? WorkingDirectory { get; init; }

    public required string AssetsRoot { get; init; }

    public required string NativesDirectory { get; init; }

    public required string LibrariesDirectory { get; init; }

    public required string ClientJarPath { get; init; }

    public string? AssetsIndexName { get; init; }

    public string? LogConfigPath { get; init; }

    public string? AuthlibInjectorJar { get; init; }

    public string? AuthlibServer { get; init; }

    public string? AuthlibPrefetchedMetadata { get; init; }

    public IReadOnlyDictionary<string, bool>? Features { get; init; }

    public IReadOnlyList<string>? ClasspathOverride { get; init; }

    // 新版主菜单不再读 versionType，改为在 classpath 最前面放一份改过 name 的 version.json
    public string? VersionTypePatchDirectory { get; init; }

    // Forge/NeoForge 新版从补丁客户端 jar 读取版本信息，需要把对应 classpath 条目换成临时副本
    public IReadOnlyList<LibraryReplacement>? LibraryReplacements { get; init; }
}

// classpath 库在前、客户端 jar 在后，加载器才能覆盖原版的同名类
public sealed class LaunchArgumentBuilder
{
    // 主菜单左下角的版本类型，用作启动器品牌（PCL / HMCL 同类做法）
    public const string BrandVersionType = "Launched by 忘却的旋律";

    private readonly ILogger _log;

    public LaunchArgumentBuilder(ILogger log)
    {
        _log = log;
    }

    public LaunchCommand Build(LaunchContext context)
    {
        var version = context.Version;
        var options = context.Options;
        var features = context.Features ?? BuildFeatures(options);

        var classpathEntries = context.ClasspathOverride is { Count: > 0 }
            ? context.ClasspathOverride.ToList()
            : BuildClasspathEntries(context);

        if (!string.IsNullOrWhiteSpace(context.VersionTypePatchDirectory))
        {
            classpathEntries.Insert(0, context.VersionTypePatchDirectory!);
        }

        var classpath = string.Join(Path.PathSeparator, classpathEntries);

        var variables = BuildVariables(context, classpath);

        var jvm = new List<string>();
        var maxMemory = Math.Max(64, options.MaxMemoryMb);
        // 初始堆不能大于最大堆，否则 JVM 拒绝启动
        var minMemory = Math.Min(Math.Max(16, options.MinMemoryMb), maxMemory);
        jvm.Add($"-Xmx{maxMemory}M");
        jvm.Add($"-Xms{minMemory}M");

        // Log4Shell 缓解：老版本 log4j2 升不了，只能靠这个开关；
        // 日志配置下载失败时也必须生效，不能依赖日志配置文件是否存在。
        jvm.Add("-Dlog4j2.formatMsgNoLookups=true");

        if (!string.IsNullOrWhiteSpace(context.AuthlibInjectorJar) &&
            !string.IsNullOrWhiteSpace(context.AuthlibServer))
        {
            jvm.Add($"-javaagent:{context.AuthlibInjectorJar}={context.AuthlibServer}");
            jvm.Add("-Dauthlibinjector.side=client");

            if (!string.IsNullOrWhiteSpace(context.AuthlibPrefetchedMetadata))
            {
                jvm.Add("-Dauthlibinjector.yggdrasil.prefetched=" + context.AuthlibPrefetchedMetadata);
            }
        }

        if (version.Arguments?.Jvm is { Count: > 0 } jvmFromJson)
        {
            Expand(jvm, jvmFromJson, features, "JVM");
        }
        else
        {
            AddLegacyJvmDefaults(jvm);
        }

        if (!string.IsNullOrWhiteSpace(options.ExtraJvmArgs))
        {
            jvm.AddRange(SplitArguments(options.ExtraJvmArgs!));
        }

        var game = new List<string>();
        if (version.Arguments?.Game is { Count: > 0 } gameFromJson)
        {
            Expand(game, gameFromJson, features, "游戏");
        }
        else
        {
            var legacy = string.IsNullOrWhiteSpace(version.MinecraftArguments)
                ? version.DefaultLegacyArguments
                : version.MinecraftArguments!;

            game.AddRange(SplitArguments(legacy));

            // 老版本 JSON 没有分辨率的规则化参数，只能自己补
            if (options.HasCustomResolution)
            {
                game.Add("--width");
                game.Add(options.Width.ToString());
                game.Add("--height");
                game.Add(options.Height.ToString());
            }
        }

        if (!string.IsNullOrWhiteSpace(options.ServerIp))
        {
            if (SupportsQuickPlay(options.GameVersion))
            {
                // 1.20 起 --server/--port 被 Quick Play 取代
                game.Add("--quickPlayMultiplayer");
                game.Add(Connect.DirectProtocol.FormatAddress(options.ServerIp!, options.ServerPort));
            }
            else
            {
                game.Add("--server");
                game.Add(options.ServerIp!);
                game.Add("--port");
                game.Add(options.ServerPort.ToString());
            }
        }
        else if (options.QuickPlayMode is QuickPlayMode.Singleplayer or QuickPlayMode.Realms)
        {
            AddQuickPlayArguments(game, options);
        }

        if (!string.IsNullOrWhiteSpace(options.ExtraGameArgs))
        {
            game.AddRange(SplitArguments(options.ExtraGameArgs!));
        }

        ReplaceVariables(jvm, variables);
        ReplaceVariables(game, variables);

        // 日志配置文件缺失时 ${path} 会被替换成空串，清掉因此失效的配置路径参数
        if (string.IsNullOrWhiteSpace(context.LogConfigPath))
        {
            jvm.RemoveAll(argument =>
                string.Equals(argument, "-Dlog4j.configurationFile=", StringComparison.OrdinalIgnoreCase));
        }

        // 个别精简版本 JSON 不带 --versionType，补上品牌，保证主菜单左下角有标识
        if (!game.Any(argument => string.Equals(argument, "--versionType", StringComparison.Ordinal)))
        {
            game.Add("--versionType");
            game.Add(ResolveVersionType(options));
        }

        var mainClass = version.MainClass;
        if (string.IsNullOrWhiteSpace(mainClass))
        {
            throw new InvalidDataException($"版本 {context.VersionId} 没有 mainClass，无法启动");
        }

        _log.Info($"已生成启动参数：JVM {jvm.Count} 项，游戏 {game.Count} 项，classpath {classpath.Split(Path.PathSeparator).Length} 项");

        return new LaunchCommand
        {
            JavaPath = context.JavaPath,
            MainClass = mainClass!,
            JvmArguments = jvm,
            GameArguments = game,
            Classpath = classpath,
            WorkingDirectory = context.WorkingDirectory ?? context.GameDirectory,
            Environment = options.EnvironmentVariables ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Priority = options.ProcessPriority,
            WrapperCommand = options.WrapperCommand,
            SensitiveValues = new[] { context.Account.AccessToken }
                .Where(token => !string.IsNullOrWhiteSpace(token) && token != "0")
                .Distinct(StringComparer.Ordinal)
                .ToArray(),
        };
    }

    private static string ResolveVersionType(LaunchOptions options) =>
        string.IsNullOrWhiteSpace(options.VersionType) ? BrandVersionType : options.VersionType!.Trim();

    // --server/--port 在 1.20 被 Quick Play 取代。快照 id 解析不出 release 号，
    // 但 23w14a 起（1.20 开发期）同样只支持 Quick Play，按「年 + 周」兜底。
    private static bool SupportsQuickPlay(string? gameVersion) =>
        McVersionUtil.IsAtLeast(gameVersion, 1, 20, 0)
        || (McVersionUtil.TryParseSnapshot(gameVersion, out var year, out var week)
            && (year > 23 || (year == 23 && week >= 14)));

    private void AddQuickPlayArguments(List<string> game, LaunchOptions options)
    {
        if (!SupportsQuickPlay(options.GameVersion))
        {
            _log.Warn("快速游玩（单人 / Realms）需要 Minecraft 1.20 及以上版本，已忽略该设置");
            return;
        }

        if (options.QuickPlayMode == QuickPlayMode.Singleplayer
            && !string.IsNullOrWhiteSpace(options.QuickPlayWorld))
        {
            game.Add("--quickPlaySingleplayer");
            game.Add(options.QuickPlayWorld!);
        }
        else if (options.QuickPlayMode == QuickPlayMode.Realms
                 && !string.IsNullOrWhiteSpace(options.QuickPlayRealmsId))
        {
            game.Add("--quickPlayRealms");
            game.Add(options.QuickPlayRealmsId!);
        }
    }

    // 库路径基于共享库目录：版本隔离时实例目录在 versions/<id>，libraries 仍在根目录
    public string BuildClasspath(LaunchContext context) =>
        string.Join(Path.PathSeparator, BuildClasspathEntries(context));

    private static List<string> BuildClasspathEntries(LaunchContext context)
    {
        var entries = new List<string>();

        foreach (var library in context.Version.Libraries ?? new List<Library>())
        {
            if (!library.Applies() || library.IsNativeLibrary)
            {
                continue;
            }

            var artifactPath = library.ArtifactPath();
            if (artifactPath is null)
            {
                continue;
            }

            var path = LibraryPath(context.LibrariesDirectory, artifactPath);
            if (context.LibraryReplacements is { Count: > 0 } replacements)
            {
                foreach (var replacement in replacements)
                {
                    if (string.Equals(path, replacement.OriginalPath, StringComparison.OrdinalIgnoreCase))
                    {
                        path = replacement.ReplacementPath;
                        break;
                    }
                }
            }

            entries.Add(path);
        }

        entries.Add(context.ClientJarPath);

        return entries;
    }

    public static string LibraryPath(string librariesDirectory, string artifactPath) =>
        Path.Combine(librariesDirectory, artifactPath.Replace('/', Path.DirectorySeparatorChar));

    private static Dictionary<string, bool> BuildFeatures(LaunchOptions options) => new(StringComparer.Ordinal)
    {
        ["is_demo_user"] = false,
        ["has_custom_resolution"] = options.HasCustomResolution,
        ["has_quick_plays_support"] = false,
        ["is_quick_play_singleplayer"] = false,
        ["is_quick_play_multiplayer"] = false,
        ["is_quick_play_realms"] = false,
    };

    private void Expand(
        List<string> target,
        IReadOnlyList<ArgumentEntry> entries,
        IReadOnlyDictionary<string, bool> features,
        string kind)
    {
        foreach (var entry in entries)
        {
            if (!entry.Applies(features))
            {
                continue;
            }

            foreach (var value in entry.Values)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    target.Add(value);
                }
            }
        }
    }

    private static void AddLegacyJvmDefaults(List<string> jvm)
    {
        if (GameEnvironment.IsWindows)
        {
            jvm.Add("-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump");

            if (Environment.OSVersion.Version.Major >= 10)
            {
                jvm.Add("-Dos.name=Windows 10");
                jvm.Add("-Dos.version=10.0");
            }
        }
        else if (GameEnvironment.IsMacOs)
        {
            jvm.Add("-XstartOnFirstThread");
        }

        jvm.Add("-Djava.library.path=${natives_directory}");
        jvm.Add("-cp");
        jvm.Add("${classpath}");
    }

    private Dictionary<string, string> BuildVariables(LaunchContext context, string classpath)
    {
        var account = context.Account;
        var options = context.Options;

        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["${auth_player_name}"] = account.Name,
            ["${auth_uuid}"] = account.Uuid,
            ["${auth_access_token}"] = account.AccessToken,
            ["${auth_session}"] = account.AccessToken,
            ["${user_type}"] = account.UserType,
            ["${user_properties}"] = "{}",
            // 离线账号给空串，别留字面量占位符
            ["${auth_xuid}"] = account.Xuid ?? string.Empty,
            ["${clientid}"] = account.ClientId ?? string.Empty,
            ["${version_name}"] = context.VersionId,
            ["${version_type}"] = ResolveVersionType(options),
            ["${game_directory}"] = context.GameDirectory,
            ["${assets_root}"] = context.AssetsRoot,
            ["${game_assets}"] = context.AssetsRoot,
            ["${assets_index_name}"] = context.AssetsIndexName ?? context.Version.Assets ?? "legacy",
            ["${natives_directory}"] = context.NativesDirectory,
            ["${library_directory}"] = context.LibrariesDirectory,
            ["${libraries_directory}"] = context.LibrariesDirectory,
            ["${classpath_separator}"] = Path.PathSeparator.ToString(),
            ["${classpath}"] = classpath,
            ["${primary_jar}"] = context.ClientJarPath,
            ["${launcher_name}"] = options.LauncherName,
            ["${launcher_version}"] = options.LauncherVersion,
            ["${resolution_width}"] = options.Width.ToString(),
            ["${resolution_height}"] = options.Height.ToString(),
            ["${quickPlayPath}"] = string.Empty,
            ["${quickPlaySingleplayer}"] = string.Empty,
            ["${quickPlayMultiplayer}"] = string.Empty,
            ["${quickPlayRealms}"] = string.Empty,
        };

        if (!string.IsNullOrWhiteSpace(context.LogConfigPath))
        {
            variables["${path}"] = context.LogConfigPath!;
        }

        return variables;
    }

    private void ReplaceVariables(List<string> arguments, Dictionary<string, string> variables)
    {
        var unresolved = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < arguments.Count; i++)
        {
            var value = arguments[i];
            if (value.IndexOf("${", StringComparison.Ordinal) < 0)
            {
                continue;
            }

            foreach (var (key, replacement) in variables)
            {
                if (value.Contains(key, StringComparison.Ordinal))
                {
                    value = value.Replace(key, replacement, StringComparison.Ordinal);
                }
            }

            var start = value.IndexOf("${", StringComparison.Ordinal);
            while (start >= 0)
            {
                var end = value.IndexOf('}', start);
                if (end < 0)
                {
                    break;
                }

                var token = value[start..(end + 1)];
                unresolved.Add(token);
                value = value.Replace(token, string.Empty, StringComparison.Ordinal);
                start = value.IndexOf("${", StringComparison.Ordinal);
            }

            arguments[i] = value;
        }

        if (unresolved.Count > 0)
        {
            _log.Warn($"以下变量在变量表中不存在，已按空串处理：{string.Join("，", unresolved)}");
        }
    }

    public static List<string> SplitArguments(string arguments)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return result;
        }

        var buffer = new System.Text.StringBuilder();
        var inQuotes = false;

        foreach (var ch in arguments)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(ch))
            {
                if (buffer.Length > 0)
                {
                    result.Add(buffer.ToString());
                    buffer.Clear();
                }

                continue;
            }

            buffer.Append(ch);
        }

        if (buffer.Length > 0)
        {
            result.Add(buffer.ToString());
        }

        return result;
    }
}
