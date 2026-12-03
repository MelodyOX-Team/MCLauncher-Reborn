using System.Collections.ObjectModel;
using MCLauncher.Core.Network;

namespace MCLauncher.App.ViewModels;

public sealed class DownloadFileRows
{
    private readonly Dictionary<string, InstallFileItem> _rows = new(StringComparer.Ordinal);

    public ObservableCollection<InstallFileItem> Items { get; } = new();

    public void Update(IReadOnlyList<DownloadFileProgress> files)
    {
        if (files.Count == 0)
        {
            Clear();
            return;
        }

        var alive = new HashSet<string>(StringComparer.Ordinal);
        // 同名文件可能来自不同目录，进度里没有完整路径，用「文件名 + 本次出现序号」作组合键，避免合并成一行。
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            occurrences.TryGetValue(file.Name, out var occurrence);
            occurrences[file.Name] = occurrence + 1;
            var key = $"{file.Name}\u0000{occurrence}";

            alive.Add(key);

            if (!_rows.TryGetValue(key, out var row))
            {
                row = new InstallFileItem(file.Name);
                _rows[key] = row;
                Items.Add(row);
            }

            row.Update(file.BytesReceived, file.TotalBytes);
        }

        foreach (var stale in _rows.Keys.Where(key => !alive.Contains(key)).ToList())
        {
            Items.Remove(_rows[stale]);
            _rows.Remove(stale);
        }
    }

    public void Clear()
    {
        _rows.Clear();
        Items.Clear();
    }
}
