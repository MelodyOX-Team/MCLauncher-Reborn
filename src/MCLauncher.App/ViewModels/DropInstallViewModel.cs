using System.IO;
using System.Windows.Input;
using MCLauncher.App.ViewModels.Mvvm;
using MCLauncher.Core.Services;
using MCLauncher.Core.Utils;

namespace MCLauncher.App.ViewModels;

public sealed class DropInstanceOption
{
    public required InstalledVersionInfo Info { get; init; }

    public required bool Isolated { get; init; }

    public string Id => Info.Id;

    public string Display => Info.Display;

    public string Subtitle => Isolated
        ? $"{Info.Subtitle} · 版本隔离"
        : $"{Info.Subtitle} · 共享游戏目录";
}

public sealed class DropInstallViewModel : ViewModelBase
{
    private readonly LauncherStack _stack;
    private readonly Action<string> _setShellStatus;
    private readonly AsyncRelayCommand _installCommand;
    private readonly RelayCommand _closeCommand;

    private bool _isOpen;
    private bool _isBusy;
    private string _title = string.Empty;
    private string _summary = string.Empty;
    private string _note = string.Empty;
    private string _statusText = string.Empty;
    private string _destinationText = string.Empty;
    private DropInstanceOption? _selectedInstance;

    public DropInstallViewModel(LauncherStack stack, Action<string> setShellStatus)
    {
        _stack = stack;
        _setShellStatus = setShellStatus;

        _installCommand = new AsyncRelayCommand(InstallAsync, () => CanInstall);
        InstallCommand = _installCommand;
        _closeCommand = new RelayCommand(Hide, () => CanClose);
        CloseCommand = _closeCommand;
    }

    public IReadOnlyList<DroppedFileInfo> Files { get; private set; } = Array.Empty<DroppedFileInfo>();

    public IReadOnlyList<DropInstanceOption> Instances { get; private set; } = Array.Empty<DropInstanceOption>();

    public bool IsOpen
    {
        get => _isOpen;
        private set => SetProperty(ref _isOpen, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseInstallState();
            }
        }
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    public string Note
    {
        get => _note;
        private set
        {
            if (SetProperty(ref _note, value))
            {
                OnPropertyChanged(nameof(HasNote));
            }
        }
    }

    public bool HasNote => !string.IsNullOrWhiteSpace(_note);

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string DestinationText
    {
        get => _destinationText;
        private set => SetProperty(ref _destinationText, value);
    }

    public DropInstanceOption? SelectedInstance
    {
        get => _selectedInstance;
        set
        {
            if (SetProperty(ref _selectedInstance, value))
            {
                UpdateDestination();
                RaiseInstallState();
            }
        }
    }

    public bool CanInstall =>
        !IsBusy
        && SelectedInstance is not null
        && Files.Any(file => file.IsInstallableResource);

    public bool HasInstallableFiles => Files.Any(file => file.IsInstallableResource);

    public string CloseButtonText => HasInstallableFiles ? "取消" : "关闭";

    public bool CanClose => !IsBusy;

    public ICommand InstallCommand { get; }

    public ICommand CloseCommand { get; }

    public void Show(IReadOnlyList<DroppedFileInfo> files, string? note)
    {
        ApplyFiles(
            files,
            note,
            preferredInstanceId: _stack.Config.Settings.SelectedInstanceId,
            preserveNote: false);
    }

    public void AddFiles(IReadOnlyList<DroppedFileInfo> files, string? note)
    {
        if (IsBusy)
        {
            return;
        }

        var merged = Files
            .Concat(files)
            .GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        ApplyFiles(merged, note, SelectedInstance?.Id, preserveNote: true);
    }

    private void ApplyFiles(
        IReadOnlyList<DroppedFileInfo> files,
        string? note,
        string? preferredInstanceId,
        bool preserveNote)
    {
        if (!string.IsNullOrWhiteSpace(note) || !preserveNote)
        {
            Note = note ?? string.Empty;
        }

        SetFiles(files);

        if (HasInstallableFiles)
        {
            Instances = _stack.GetInstalledVersions()
                .Select(version => new DropInstanceOption
                {
                    Info = version,
                    Isolated = _stack.IsIsolated(version.Id),
                })
                .ToList();
            OnPropertyChanged(nameof(Instances));

            SelectedInstance = Instances.FirstOrDefault(instance =>
                                  string.Equals(instance.Id, preferredInstanceId, StringComparison.OrdinalIgnoreCase))
                              ?? Instances.FirstOrDefault();

            StatusText = Instances.Count == 0
                ? "还没有可用实例，请先到「实例列表」安装游戏。"
                : string.Empty;
        }
        else
        {
            Instances = Array.Empty<DropInstanceOption>();
            OnPropertyChanged(nameof(Instances));
            SelectedInstance = null;
            StatusText = "请拖入模组、资源包、光影包、整合包或存档文件夹。";
        }

        IsOpen = true;
        UpdateDestination();
        RaiseInstallState();
    }

    private void SetFiles(IReadOnlyList<DroppedFileInfo> files)
    {
        Files = files;
        OnPropertyChanged(nameof(Files));
        OnPropertyChanged(nameof(HasInstallableFiles));
        OnPropertyChanged(nameof(CloseButtonText));

        Title = files.Count switch
        {
            0 => "没有可安装的文件",
            1 => files[0].FileName,
            _ => $"{files.Count} 个文件",
        };
        Summary = files.Count == 0
            ? "没有可安装的资源文件。"
            : files
                .GroupBy(file => file.KindText)
                .Select(group => $"{group.Key} ×{group.Count()}")
                .Aggregate((left, right) => $"{left}、{right}");
    }

    public void Hide()
    {
        if (IsBusy)
        {
            return;
        }

        IsOpen = false;
        StatusText = string.Empty;
    }

    private async Task InstallAsync()
    {
        var target = SelectedInstance;
        if (target is null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        var succeeded = 0;
        var failed = new List<string>();
        var succeededPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var instanceDirectory = _stack.GetInstanceDirectory(target.Id, target.Isolated);

            foreach (var file in Files.Where(file => file.IsInstallableResource))
            {
                if (file.ResourceKind is not { } kind)
                {
                    continue;
                }

                var imported = await Task.Run(() => _stack.Resources.Import(instanceDirectory, kind, file.Path));
                if (imported)
                {
                    succeeded++;
                    succeededPaths.Add(file.Path);
                }
                else
                {
                    failed.Add(file.FileName);
                }
            }
        }
        catch (Exception ex)
        {
            _stack.Log.Error("拖放安装失败", ex);
            failed.Add(ex.Message);
        }

        IsBusy = false;

        if (failed.Count > 0)
        {
            // 部分失败：已成功的文件从待处理集合移除，重试时只处理失败项，避免重复导入。
            if (succeededPaths.Count > 0)
            {
                SetFiles(Files.Where(file => !succeededPaths.Contains(file.Path)).ToList());
                RaiseInstallState();
            }

            StatusText = $"已安装 {succeeded} 个，失败 {failed.Count} 个：{string.Join("；", failed.Take(3))}";
            return;
        }

        var destination = DescribeDestination(target);
        StatusText = $"已安装 {succeeded} 个文件到 {destination}";
        _setShellStatus(StatusText);
        _stack.RaiseChanged();
        IsOpen = false;
    }

    private void UpdateDestination()
    {
        DestinationText = SelectedInstance is null
            ? string.Empty
            : $"安装位置：{DescribeDestination(SelectedInstance)}";
    }

    private string DescribeDestination(DropInstanceOption instance)
    {
        var directory = _stack.GetInstanceDirectory(instance.Id, instance.Isolated);
        var root = _stack.GameRoot;

        var relative = PathUtil.IsSamePath(directory, root)
            ? ".minecraft"
            : Path.GetRelativePath(root, directory);

        var kinds = Files
            .Where(file => file.IsInstallableResource && file.ResourceKind is not null)
            .Select(file => ResourceRepository.DirectoryName(file.ResourceKind!.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var folders = kinds.Count > 0 ? string.Join("、", kinds) : "资源目录";
        var mode = instance.Isolated ? "版本隔离" : "共享目录";
        return $"{relative}\\{folders}（{mode}）";
    }

    private void RaiseInstallState()
    {
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanClose));
        _installCommand.RaiseCanExecuteChanged();
        _closeCommand.RaiseCanExecuteChanged();
    }
}
