using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Models;

public enum RuleAction
{
    Allow,
    Disallow,
}

public sealed class OsRestriction
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("arch")]
    public string? Arch { get; set; }
}

// rules 为空就是允许（老版本 JSON 普遍没有 rules）；非空则默认禁止，按顺序求值，命中的规则覆盖。
public sealed class CompatibilityRule
{
    [JsonPropertyName("action")]
    public string? Action { get; set; }

    [JsonPropertyName("os")]
    public OsRestriction? Os { get; set; }

    [JsonPropertyName("features")]
    public Dictionary<string, bool>? Features { get; set; }

    [JsonIgnore]
    public bool IsDisallow => string.Equals(Action, "disallow", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public RuleAction RuleAction => IsDisallow ? RuleAction.Disallow : RuleAction.Allow;

    public bool Matches(
        string osName,
        string? osVersion,
        string architecture,
        IReadOnlyDictionary<string, bool>? features)
    {
        if (Os is not null)
        {
            if (!string.IsNullOrEmpty(Os.Name)
                && !Os.Name.Equals(osName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(Os.Arch)
                && !Os.Arch.Equals(architecture, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(Os.Version))
            {
                if (string.IsNullOrEmpty(osVersion))
                {
                    return false;
                }

                try
                {
                    if (!Regex.IsMatch(osVersion, Os.Version))
                    {
                        return false;
                    }
                }
                catch (ArgumentException)
                {
                    // 版本 JSON 里有写坏的正则，当不匹配处理。
                    return false;
                }
            }
        }

        if (Features is { Count: > 0 })
        {
            foreach (var (key, expected) in Features)
            {
                var actual = features is not null && features.TryGetValue(key, out var value) && value;
                if (actual != expected)
                {
                    return false;
                }
            }
        }

        return true;
    }
}

public static class RuleEvaluator
{
    public static bool AppliesToCurrentEnvironment(
        IReadOnlyList<CompatibilityRule>? rules,
        IReadOnlyDictionary<string, bool>? features = null) =>
        AppliesToEnvironment(rules, GameEnvironment.OsName, GameEnvironment.OsVersion, GameEnvironment.Architecture, features);

    public static bool AppliesToEnvironment(
        IReadOnlyList<CompatibilityRule>? rules,
        string osName,
        string? osVersion,
        string architecture,
        IReadOnlyDictionary<string, bool>? features = null)
    {
        if (rules is null || rules.Count == 0)
        {
            return true;
        }

        var action = RuleAction.Disallow;
        foreach (var rule in rules)
        {
            if (rule.Matches(osName, osVersion, architecture, features))
            {
                action = rule.RuleAction;
            }
        }

        return action == RuleAction.Allow;
    }
}
