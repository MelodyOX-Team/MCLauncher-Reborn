namespace MCLauncher.Core.Models;

public sealed class CrashCause
{
    public required string Title { get; init; }

    public required string Advice { get; init; }
}

public sealed class CrashReport
{
    public required int ExitCode { get; init; }

    public required string Title { get; init; }

    public string? ReportPath { get; init; }

    public string? Description { get; init; }

    public required string LogText { get; init; }

    public required IReadOnlyList<CrashCause> Causes { get; init; }

    public bool HasCrashReport => !string.IsNullOrWhiteSpace(ReportPath);
}

public sealed class CrashAnalysisRequest
{
    public required string GameDirectory { get; init; }

    public required int ExitCode { get; init; }

    public DateTime LaunchedAt { get; init; }

    public string? StandardOutput { get; init; }

    public string? InstanceName { get; init; }
}
