using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Models;

namespace MCLauncher.App.ViewModels;

public sealed class DownloadFilterOption : ViewModelBase
{
    private readonly Action _onChanged;
    private bool _isSelected;

    public DownloadFilterOption(
        string label,
        IReadOnlyList<string> facets,
        Action onChanged,
        int curseForgeCategoryId = 0,
        int curseForgeLoaderType = 0)
    {
        Label = label;
        Facets = facets;
        CurseForgeCategoryId = curseForgeCategoryId;
        CurseForgeLoaderType = curseForgeLoaderType;
        _onChanged = onChanged;
    }

    public string Label { get; }

    public IReadOnlyList<string> Facets { get; }

    public int CurseForgeCategoryId { get; }

    public int CurseForgeLoaderType { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onChanged();
            }
        }
    }
}

public sealed class DownloadFilterSection
{
    public required string Header { get; init; }

    public ObservableCollection<DownloadFilterOption> Options { get; } = new();
}

public sealed class MissingDependencyRow : ViewModelBase
{
    private readonly Action _onSelectionChanged;
    private bool _isSelected = true;

    public MissingDependencyRow(MissingDependencyInfo dependency, Action onSelectionChanged)
    {
        Dependency = dependency;
        _onSelectionChanged = onSelectionChanged;
    }

    public MissingDependencyInfo Dependency { get; }

    public string Name => Dependency.Name;

    public string SourceText => Dependency.Source == ResourceSource.Modrinth ? "Modrinth" : "CurseForge";

    public string DetailText => string.IsNullOrWhiteSpace(Dependency.Summary)
        ? $"{SourceText} · {Dependency.File.FileName}"
        : $"{SourceText} · {Dependency.Summary}";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _onSelectionChanged();
            }
        }
    }
}

public sealed class DownloadSourceOption
{
    public required ResourceSource Source { get; init; }

    public required string Label { get; init; }

    public override string ToString() => Label;
}

public sealed class DownloadSortOption
{
    public required string Label { get; init; }

    public CurseForgeSort CurseForgeSort { get; init; }

    public string ModrinthIndex { get; init; } = "relevance";

    public override string ToString() => Label;
}

public sealed class DownloadProjectRow : ViewModelBase
{
    private ImageSource? _icon;
    private string _name = string.Empty;

    public required string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public required string Summary { get; init; }

    public required string DownloadText { get; init; }

    public IReadOnlyList<string> Categories { get; init; } = Array.Empty<string>();

    public string? Author { get; init; }

    public string? IconUrl { get; init; }

    public int CurseForgeId { get; init; }

    public string? ModrinthId { get; init; }

    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);

    public string AuthorText => "作者：" + Author;

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
            {
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    public bool HasIcon => Icon is not null;

    public static DownloadProjectRow FromCurseForge(CurseForgeProject project) => new()
    {
        Name = project.Name,
        Summary = project.Summary,
        DownloadText = project.DownloadCount == 0 ? string.Empty : project.DownloadText + " 次下载",
        Categories = project.Categories,
        Author = project.Author,
        IconUrl = project.LogoUrl,
        CurseForgeId = project.Id,
    };

    public static DownloadProjectRow FromModrinth(ModrinthProject project) => new()
    {
        Name = project.Name,
        Summary = project.Summary,
        DownloadText = project.DownloadCount == 0 ? string.Empty : project.DownloadText + " 次下载",
        Categories = project.Categories,
        Author = project.Author,
        IconUrl = project.IconUrl,
        ModrinthId = project.Id,
    };
}

public sealed class DownloadVersionRow
{
    public required ResourceVersionInfo Version { get; init; }

    public string Name => string.IsNullOrWhiteSpace(Version.Name) ? Version.File.FileName : Version.Name;

    public string DateText => Version.PublishedAt.ToLocalTime().ToString("yyyy年MM月dd日 HH:mm");

    public string TypeText => Version.VersionType.Trim().ToLowerInvariant() switch
    {
        "beta" => "测试版本",
        "alpha" => "预览版本",
        _ => "稳定版本",
    };

    public string LoaderText => string.Join("  ", Version.Loaders.Select(FormatLoader));

    public bool HasLoaderText => Version.Loaders.Count > 0;

    public bool IsStable => Version.IsRelease;

    private static string FormatLoader(string name) => name.Trim().ToLowerInvariant() switch
    {
        "fabric" => "Fabric",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        "quilt" => "Quilt",
        "liteloader" => "LiteLoader",
        "rift" => "Rift",
        _ => name,
    };
}

public sealed class DownloadVersionGroup : ViewModelBase
{
    private bool _isExpanded;

    public required string Header { get; init; }

    public required string CountText { get; init; }

    public required IReadOnlyList<DownloadVersionRow> Versions { get; init; }

    public required ICommand ToggleCommand { get; init; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ChevronGlyph));
            }
        }
    }

    public string ChevronGlyph => IsExpanded ? "\uE70D" : "\uE76C";
}

public sealed class DownloadDependencyRow : ViewModelBase
{
    private ImageSource? _icon;

    public required ResourceDependency Dependency { get; init; }

    public string Name => Dependency.Project?.Name ?? FallbackName;

    public string Summary => string.IsNullOrWhiteSpace(Dependency.Project?.Summary)
        ? "未能获取项目信息，可直接到资源站查找"
        : Dependency.Project!.Summary;

    public IReadOnlyList<string> Categories => Dependency.Project?.Categories ?? Array.Empty<string>();

    public string? IconUrl => Dependency.Project?.IconUrl;

    public string FallbackName => Dependency.ModrinthProjectId is { Length: > 0 } id
        ? "项目 " + id
        : "项目 #" + Dependency.CurseForgeProjectId;

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
            {
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    public bool HasIcon => Icon is not null;
}
