using System.IO;
using System.Text;
using MCLauncher.Core.Abstractions;
using MCLauncher.Core.Models;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Services;

// servers.dat 是未压缩 NBT：根 compound 里只有一个 servers 列表
public sealed class ServerListService
{
    public const string FileName = "servers.dat";

    private readonly ILogger _log;

    public ServerListService(ILogger log)
    {
        _log = log;
    }

    public static string GetPath(string instanceDirectory) => Path.Combine(instanceDirectory, FileName);

    public IReadOnlyList<MinecraftServerEntry> Load(string instanceDirectory)
    {
        var path = GetPath(instanceDirectory);
        if (!File.Exists(path))
        {
            return Array.Empty<MinecraftServerEntry>();
        }

        var servers = LoadBigEndian(path);

        // 旧版写成了小端，游戏读不了；读出来立刻转回大端
        if (servers.Count == 0 && IsLegacyLittleEndian(path))
        {
            servers = LoadLegacyLittleEndian(path);
            if (servers.Count > 0)
            {
                if (Save(instanceDirectory, servers))
                {
                    _log.Info(
                        $"检测到旧版小端 servers.dat，已转换 {servers.Count} 条为标准格式：{path}");
                }
                else
                {
                    _log.Warn(
                        $"检测到旧版小端 servers.dat，已读取 {servers.Count} 条，但转换写入失败：{path}");
                }
            }
        }

        return servers;
    }

    private IReadOnlyList<MinecraftServerEntry> LoadBigEndian(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);

            if (reader.ReadByte() != NbtReader.TagCompound)
            {
                return Array.Empty<MinecraftServerEntry>();
            }

            _ = NbtReader.ReadString(reader);

            while (true)
            {
                var type = reader.ReadByte();
                if (type == NbtReader.TagEnd)
                {
                    return Array.Empty<MinecraftServerEntry>();
                }

                var name = NbtReader.ReadString(reader);
                if (type == NbtReader.TagList && name == "servers")
                {
                    return ReadServers(reader);
                }

                if (!NbtReader.Skip(reader, type))
                {
                    return Array.Empty<MinecraftServerEntry>();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
        {
            _log.Warn($"读取服务器列表失败：{path}", ex);
            return Array.Empty<MinecraftServerEntry>();
        }
    }

    private static bool HasReadableServersList(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);

            if (reader.ReadByte() != NbtReader.TagCompound)
            {
                return false;
            }

            _ = NbtReader.ReadString(reader);

            while (true)
            {
                var type = reader.ReadByte();
                if (type == NbtReader.TagEnd)
                {
                    return false;
                }

                var name = NbtReader.ReadString(reader);
                if (type == NbtReader.TagList && name == "servers")
                {
                    return true;
                }

                if (!NbtReader.Skip(reader, type))
                {
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool IsLegacyLittleEndian(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var header = new byte[13];
            if (stream.Read(header, 0, header.Length) != header.Length)
            {
                return false;
            }

            return header[0] == NbtReader.TagCompound
                   && header[1] == 0
                   && header[2] == 0
                   && header[3] == NbtReader.TagList
                   && header[4] == 7
                   && header[5] == 0
                   && Encoding.ASCII.GetString(header, 6, 7) == "servers";
        }
        catch (IOException)
        {
            return false;
        }
    }

    private IReadOnlyList<MinecraftServerEntry> LoadLegacyLittleEndian(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);

            if (reader.ReadByte() != NbtReader.TagCompound)
            {
                return Array.Empty<MinecraftServerEntry>();
            }

            _ = ReadLegacyString(reader);

            var type = reader.ReadByte();
            var name = ReadLegacyString(reader);
            if (type != NbtReader.TagList || name != "servers")
            {
                return Array.Empty<MinecraftServerEntry>();
            }

            var elementType = reader.ReadByte();
            var count = reader.ReadInt32();
            if (elementType != NbtReader.TagCompound || count <= 0 || count > 4096)
            {
                return Array.Empty<MinecraftServerEntry>();
            }

            var servers = new List<MinecraftServerEntry>(count);
            for (var i = 0; i < count; i++)
            {
                if (!TryReadLegacyServer(reader, out var server))
                {
                    break;
                }

                servers.Add(server!);
            }

            return servers;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
        {
            _log.Warn($"读取旧版服务器列表失败：{path}", ex);
            return Array.Empty<MinecraftServerEntry>();
        }
    }

    private static bool TryReadLegacyServer(BinaryReader reader, out MinecraftServerEntry? server)
    {
        server = new MinecraftServerEntry();

        while (true)
        {
            var type = reader.ReadByte();
            if (type == NbtReader.TagEnd)
            {
                return true;
            }

            var name = ReadLegacyString(reader);

            if (type == NbtReader.TagString)
            {
                var value = ReadLegacyString(reader);
                switch (name)
                {
                    case "name":
                        server.Name = value;
                        break;
                    case "ip":
                        server.Address = value;
                        break;
                    case "icon":
                        server.IconBase64 = value;
                        break;
                }

                continue;
            }

            if (type == NbtReader.TagByte)
            {
                var value = reader.ReadByte();
                if (name == "acceptTextures")
                {
                    server.ResourcePolicy = value switch
                    {
                        1 => ServerResourcePackPolicy.Always,
                        2 => ServerResourcePackPolicy.Never,
                        _ => ServerResourcePackPolicy.Ask,
                    };
                }

                continue;
            }

            return false;
        }
    }

    private static string ReadLegacyString(BinaryReader reader)
    {
        var length = reader.ReadUInt16();
        if (length == 0)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(reader.ReadBytes(length));
    }

    public bool Save(string instanceDirectory, IReadOnlyList<MinecraftServerEntry> servers)
    {
        var path = GetPath(instanceDirectory);
        var temp = path + ".tmp";

        try
        {
            // 读不懂的现有文件别覆盖，否则原数据就没了（旧版小端仍允许转换）
            if (File.Exists(path)
                && new FileInfo(path).Length > 0
                && !HasReadableServersList(path)
                && !IsLegacyLittleEndian(path))
            {
                _log.Warn($"现有 servers.dat 无法解析，为避免覆盖原始内容已取消写入：{path}");
                return false;
            }

            Directory.CreateDirectory(instanceDirectory);

            using (var stream = File.Create(temp))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(NbtReader.TagCompound);
                WriteString(writer, string.Empty);

                writer.Write(NbtReader.TagList);
                WriteString(writer, "servers");
                writer.Write(NbtReader.TagCompound);
                WriteInt32(writer, servers.Count);

                foreach (var server in servers)
                {
                    writer.Write(NbtReader.TagString);
                    WriteString(writer, "name");
                    WriteString(writer, server.Name.Trim());

                    writer.Write(NbtReader.TagString);
                    WriteString(writer, "ip");
                    WriteString(writer, server.Address.Trim());

                    if (!string.IsNullOrWhiteSpace(server.IconBase64))
                    {
                        writer.Write(NbtReader.TagString);
                        WriteString(writer, "icon");
                        WriteString(writer, server.IconBase64!);
                    }

                    // acceptTextures 的 1/2 映射还没在实机确认过，先沿用现有编码
                    if (server.ResourcePolicy != ServerResourcePackPolicy.Ask)
                    {
                        writer.Write(NbtReader.TagByte);
                        WriteString(writer, "acceptTextures");
                        writer.Write((byte)server.ResourcePolicy);
                    }

                    writer.Write(NbtReader.TagEnd);
                }

                writer.Write(NbtReader.TagEnd);
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"写入服务器列表失败：{path}", ex);
            TryDelete(temp);
            return false;
        }
    }

    private static IReadOnlyList<MinecraftServerEntry> ReadServers(BinaryReader reader)
    {
        var elementType = reader.ReadByte();
        var count = NbtReader.ReadInt32BigEndian(reader);

        // 计数来自损坏文件，先拦掉离谱的值再分配内存
        if (count <= 0 || count > 4096)
        {
            return Array.Empty<MinecraftServerEntry>();
        }

        var servers = new List<MinecraftServerEntry>(count);

        for (var i = 0; i < count; i++)
        {
            if (elementType != NbtReader.TagCompound || !TryReadServer(reader, out var server))
            {
                break;
            }

            servers.Add(server!);
        }

        return servers;
    }

    private static bool TryReadServer(BinaryReader reader, out MinecraftServerEntry? server)
    {
        server = new MinecraftServerEntry();

        while (true)
        {
            var type = reader.ReadByte();
            if (type == NbtReader.TagEnd)
            {
                return true;
            }

            var name = NbtReader.ReadString(reader);

            if (type == NbtReader.TagString)
            {
                var value = NbtReader.ReadString(reader);
                switch (name)
                {
                    case "name":
                        server.Name = value;
                        break;
                    case "ip":
                        server.Address = value;
                        break;
                    case "icon":
                        server.IconBase64 = value;
                        break;
                }

                continue;
            }

            if (type == NbtReader.TagByte)
            {
                var value = reader.ReadByte();
                if (name == "acceptTextures")
                {
                    server.ResourcePolicy = value switch
                    {
                        1 => ServerResourcePackPolicy.Always,
                        2 => ServerResourcePackPolicy.Never,
                        _ => ServerResourcePackPolicy.Ask,
                    };
                }

                continue;
            }

            if (!NbtReader.Skip(reader, type))
            {
                return false;
            }
        }
    }

    // NBT 的字符串长度和列表计数都是大端，不能直接用 BinaryWriter
    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);

        if (bytes.Length > ushort.MaxValue)
        {
            bytes = bytes[..ushort.MaxValue];
        }

        writer.Write((byte)(bytes.Length >> 8));
        writer.Write((byte)bytes.Length);
        writer.Write(bytes);
    }

    private static void WriteInt32(BinaryWriter writer, int value)
    {
        writer.Write((byte)(value >> 24));
        writer.Write((byte)(value >> 16));
        writer.Write((byte)(value >> 8));
        writer.Write((byte)value);
    }

    private void TryDelete(string path)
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
            _log.Warn($"清理临时服务器列表失败：{path}", ex);
        }
    }
}
