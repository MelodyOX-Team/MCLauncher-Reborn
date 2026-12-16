using System.IO.Compression;

namespace MCLauncher.Core.Utils;

public static class ArchiveUtil
{
    private const long MaxUncompressedBytes = 2L * 1024 * 1024 * 1024;

    private const int MaxEntryCount = 100_000;

    public static bool LooksLikeZip(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[4];
            return stream.Read(header, 0, 4) == 4
                   && header[0] == 0x50 && header[1] == 0x4B
                   && (header[2] == 0x03 || header[2] == 0x05 || header[2] == 0x07);
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static IReadOnlyList<string> ListEntries(string archivePath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        return archive.Entries.Select(e => e.FullName).ToList();
    }

    // 解 natives 必须排掉 META-INF/，覆盖签名文件会让校验失败。
    public static void ExtractZip(
        string archivePath,
        string destinationDirectory,
        IReadOnlyCollection<string>? excludePrefixes = null,
        bool overwrite = true)
    {
        PathUtil.EnsureDirectory(destinationDirectory);

        using var archive = ZipFile.OpenRead(archivePath);
        var extracted = new List<string>();
        var totalBytes = 0L;
        var actualBytes = 0L;
        var entryCount = 0;

        try
        {
            foreach (var entry in archive.Entries)
            {
                if (ShouldSkip(entry, excludePrefixes))
                {
                    continue;
                }

                GuardLimits(entry, ref entryCount, ref totalBytes);
                extracted.Add(ExtractEntry(entry, destinationDirectory, overwrite, ref actualBytes));
            }
        }
        catch
        {
            CleanupExtracted(extracted);
            throw;
        }
    }

    public static void ExtractEntries(
        string archivePath,
        string destinationDirectory,
        Func<string, bool> predicate,
        bool overwrite = true)
    {
        PathUtil.EnsureDirectory(destinationDirectory);

        using var archive = ZipFile.OpenRead(archivePath);
        var extracted = new List<string>();
        var totalBytes = 0L;
        var actualBytes = 0L;
        var entryCount = 0;

        try
        {
            foreach (var entry in archive.Entries)
            {
                if (ShouldSkipBasic(entry) || !predicate(entry.FullName))
                {
                    continue;
                }

                GuardLimits(entry, ref entryCount, ref totalBytes);
                extracted.Add(ExtractEntry(entry, destinationDirectory, overwrite, ref actualBytes));
            }
        }
        catch
        {
            CleanupExtracted(extracted);
            throw;
        }
    }

    // 安全软件可能拦住往某目录写 DLL，这类条目跳过并记下来，由调用方判断结果还能不能用。
    public static IReadOnlyList<string> ExtractZipSkippingBlocked(string archivePath, string destinationDirectory)
    {
        PathUtil.EnsureDirectory(destinationDirectory);
        var blocked = new List<string>();
        var extracted = new List<string>();
        var totalBytes = 0L;
        var actualBytes = 0L;
        var entryCount = 0;

        using var archive = ZipFile.OpenRead(archivePath);

        try
        {
            foreach (var entry in archive.Entries)
            {
                if (ShouldSkipBasic(entry))
                {
                    continue;
                }

                GuardLimits(entry, ref entryCount, ref totalBytes);

                try
                {
                    extracted.Add(ExtractEntry(entry, destinationDirectory, overwrite: true, ref actualBytes));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    blocked.Add(entry.FullName);
                }
            }
        }
        catch
        {
            CleanupExtracted(extracted);
            throw;
        }

        return blocked;
    }

    public static bool ExtractEntryTo(string archivePath, string entryName, string destinationFile, bool overwrite = true)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = archive.Entries.FirstOrDefault(e =>
            string.Equals(Normalize(e.FullName), Normalize(entryName), StringComparison.OrdinalIgnoreCase));

        if (entry is null)
        {
            return false;
        }

        PathUtil.EnsureParentDirectory(destinationFile);
        if (File.Exists(destinationFile) && !overwrite)
        {
            return true;
        }

        entry.ExtractToFile(destinationFile, overwrite);
        return true;
    }

    // 清单类条目正常只有几十 KB；压缩包可以伪造成超大长度做内存炸弹，必须设上限。
    private const long MaxStructuredEntryBytes = 32L * 1024 * 1024;

    public static string? ReadTextEntry(string archivePath, string entryName)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = FindEntry(archive, entryName);
        if (entry is null)
        {
            return null;
        }

        if (entry.Length > MaxStructuredEntryBytes)
        {
            throw new InvalidDataException($"压缩包条目过大（{entry.Length} 字节）：{entryName}");
        }

        using var stream = entry.Open();
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        var builder = new System.Text.StringBuilder();
        var buffer = new char[8192];
        long total = 0;

        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxStructuredEntryBytes)
            {
                throw new InvalidDataException($"压缩包条目解压后过大：{entryName}");
            }

            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }

    public static byte[]? ReadBytesEntry(string archivePath, string entryName)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = FindEntry(archive, entryName);
        if (entry is null)
        {
            return null;
        }

        if (entry.Length > MaxStructuredEntryBytes)
        {
            throw new InvalidDataException($"压缩包条目过大（{entry.Length} 字节）：{entryName}");
        }

        using var stream = entry.Open();
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        long total = 0;

        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxStructuredEntryBytes)
            {
                throw new InvalidDataException($"压缩包条目解压后过大：{entryName}");
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    public static string? FindEntryName(string archivePath, string fileName)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        return archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name))
            .Select(e => e.FullName)
            .FirstOrDefault(name => Path.GetFileName(name).Equals(fileName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool ContainsFileName(string archivePath, string fileName)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        return archive.Entries.Any(e => e.Name.Equals(fileName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool ContainsSuffix(string archivePath, string suffix)
    {
        var normalized = Normalize(suffix);
        using var archive = ZipFile.OpenRead(archivePath);
        return archive.Entries.Any(e => Normalize(e.FullName).EndsWith(normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string entryName)
    {
        var normalized = Normalize(entryName);
        return archive.Entries.FirstOrDefault(e =>
            string.Equals(Normalize(e.FullName), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldSkip(ZipArchiveEntry entry, IReadOnlyCollection<string>? excludePrefixes)
    {
        if (ShouldSkipBasic(entry))
        {
            return true;
        }

        if (excludePrefixes is null || excludePrefixes.Count == 0)
        {
            return false;
        }

        var name = Normalize(entry.FullName);
        return excludePrefixes.Any(prefix => name.StartsWith(Normalize(prefix), StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldSkipBasic(ZipArchiveEntry entry) =>
        string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/');

    private static string ExtractEntry(
        ZipArchiveEntry entry,
        string destinationDirectory,
        bool overwrite,
        ref long actualBytes)
    {
        var target = Path.GetFullPath(Path.Combine(destinationDirectory, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));

        // 防目录穿越：../ 不能写到目标目录外面。
        if (!PathUtil.IsParentOf(destinationDirectory, target))
        {
            throw new InvalidDataException($"压缩包条目试图越出目标目录：{entry.FullName}");
        }

        PathUtil.EnsureParentDirectory(target);

        // overwrite=false 时目标已存在属于预期失败，不能把用户原有文件当成自己的半成品删掉。
        var existedBefore = File.Exists(target);

        // 安全软件可能在文件刚落地时独占扫描，等一会儿再试。
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                CopyEntryToFile(entry, target, overwrite, ref actualBytes);
                return target;
            }
            catch (Exception ex) when (attempt < 3 && (ex is IOException or UnauthorizedAccessException)
                                       && (overwrite || !existedBefore))
            {
                // 重试前先删掉写了一半的文件，否则下一次还会撞上占用。
                TryDeleteFile(target);
                System.Threading.Thread.Sleep(TimeSpan.FromMilliseconds(150 * attempt));
            }
            catch
            {
                // 半成品不会被登记进调用方的清理列表，失败时必须在这里删掉。
                if (overwrite || !existedBefore)
                {
                    TryDeleteFile(target);
                }

                throw;
            }
        }
    }

    // 供整合包导入等自定义解压流程复用：按实际写出字节再校验一次上限。
    internal static void CopyEntryToFile(
        ZipArchiveEntry entry,
        string target,
        bool overwrite,
        ref long actualBytes,
        ICollection<string>? cleanupOnFailure = null)
    {
        using var source = entry.Open();
        using var destination = new FileStream(
            target,
            overwrite ? FileMode.Create : FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920);

        // 条目已成功打开且目标文件已创建，失败时才需要登记进清理列表；
        // entry.Open() 失败时目标文件尚未被触碰，不能误删既有同名文件。
        cleanupOnFailure?.Add(target);

        var buffer = new byte[81920];
        var written = 0L;

        while (true)
        {
            var read = source.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            written += read;

            // 中央目录声明的 Length 可以伪造，必须按实际写出字节再判一次。
            if (actualBytes + written > MaxUncompressedBytes)
            {
                throw new InvalidDataException(
                    $"压缩包实际解压后超过大小上限（{MaxUncompressedBytes} 字节）：{entry.FullName}");
            }

            destination.Write(buffer, 0, read);
        }

        actualBytes += written;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void GuardLimits(ZipArchiveEntry entry, ref int entryCount, ref long totalBytes)
    {
        entryCount++;
        totalBytes += entry.Length;

        if (entryCount > MaxEntryCount)
        {
            throw new InvalidDataException($"压缩包条目数超过上限（{MaxEntryCount}）：{entry.FullName}");
        }

        if (totalBytes > MaxUncompressedBytes)
        {
            throw new InvalidDataException($"压缩包解压后超过大小上限（{MaxUncompressedBytes} 字节）：{entry.FullName}");
        }
    }

    internal static void CleanupExtracted(IEnumerable<string> files)
    {
        foreach (var path in files)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}
