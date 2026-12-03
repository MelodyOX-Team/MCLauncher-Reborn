using System.IO.Compression;

namespace MCLauncher.Core.Utils;

// level.dat 是 gzip 压缩的 NBT。这里只要 LevelName 和 Version/Name，其余标签流式跳过。
public static class NbtReader
{
    // 损坏或恶意的存档能嵌套上万层，递归不设限会 StackOverflowException（进程直接死）。
    internal const int MaxDepth = 512;

    private static readonly byte[] GzipMagic = { 0x1F, 0x8B };

    public static bool TryReadLevelDat(string levelDatPath, out string? levelName, out string? versionName)
    {
        levelName = null;
        versionName = null;

        if (!File.Exists(levelDatPath))
        {
            return false;
        }

        try
        {
            using var file = File.OpenRead(levelDatPath);
            using var buffered = new BufferedStream(file);

            Stream stream = buffered;
            GZipStream? gzip = null;

            var header = new byte[2];
            if (buffered.Read(header, 0, 2) == 2
                && header[0] == GzipMagic[0] && header[1] == GzipMagic[1])
            {
                buffered.Seek(0, SeekOrigin.Begin);
                gzip = new GZipStream(buffered, CompressionMode.Decompress);
                stream = gzip;
            }
            else
            {
                buffered.Seek(0, SeekOrigin.Begin);
            }

            try
            {
                var reader = new BinaryReader(stream, System.Text.Encoding.UTF8);

                var rootType = reader.ReadByte();
                if (rootType != TagCompound)
                {
                    return false;
                }

                _ = ReadString(reader);
                if (!ReadCompound(reader, string.Empty, ref levelName, ref versionName, depth: 0))
                {
                    return false;
                }

                return levelName is not null || versionName is not null;
            }
            finally
            {
                gzip?.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    internal const byte TagEnd = 0;
    internal const byte TagByte = 1;
    internal const byte TagShort = 2;
    internal const byte TagInt = 3;
    internal const byte TagLong = 4;
    internal const byte TagFloat = 5;
    internal const byte TagDouble = 6;
    internal const byte TagByteArray = 7;
    internal const byte TagString = 8;
    internal const byte TagList = 9;
    internal const byte TagCompound = 10;
    internal const byte TagIntArray = 11;
    internal const byte TagLongArray = 12;

    private static bool ReadCompound(
        BinaryReader reader,
        string prefix,
        ref string? levelName,
        ref string? versionName,
        int depth)
    {
        while (true)
        {
            var type = reader.ReadByte();
            if (type == TagEnd)
            {
                return true;
            }

            var name = ReadString(reader);
            var path = prefix.Length == 0 ? name : $"{prefix}/{name}";

            if (type == TagString && (path is "Data/LevelName" or "LevelName"))
            {
                levelName = ReadString(reader);
                continue;
            }

            if (type == TagCompound)
            {
                if (depth >= MaxDepth)
                {
                    return false;
                }

                if (!ReadCompound(reader, path, ref levelName, ref versionName, depth + 1))
                {
                    return false;
                }

                continue;
            }

            if (type == TagString && (path is "Data/Version/Name" or "Version/Name"))
            {
                versionName = ReadString(reader);
                continue;
            }

            if (!Skip(reader, type))
            {
                return false;
            }
        }
    }

    internal static bool Skip(BinaryReader reader, byte type, int depth = 0)
    {
        switch (type)
        {
            case TagByte:
                reader.ReadByte();
                return true;

            case TagShort:
                DiscardBytes(reader, 2);
                return true;

            case TagInt:
            case TagFloat:
                DiscardBytes(reader, 4);
                return true;

            case TagLong:
            case TagDouble:
                DiscardBytes(reader, 8);
                return true;

            case TagByteArray:
                {
                    var length = ReadInt32BigEndian(reader);
                    if (length < 0)
                    {
                        return false;
                    }

                    DiscardBytes(reader, length);
                    return true;
                }

            case TagString:
                SeekString(reader);
                return true;

            case TagList:
                {
                    if (depth >= MaxDepth)
                    {
                        return false;
                    }

                    var elementType = reader.ReadByte();
                    var length = ReadInt32BigEndian(reader);
                    if (length < 0)
                    {
                        return false;
                    }

                    for (var i = 0; i < length; i++)
                    {
                        if (elementType == TagEnd)
                        {
                            break;
                        }

                        if (!Skip(reader, elementType, depth + 1))
                        {
                            return false;
                        }
                    }

                    return true;
                }

            case TagCompound:
                return SkipCompound(reader, depth);

            case TagIntArray:
                {
                    var length = ReadInt32BigEndian(reader);
                    if (length < 0)
                    {
                        return false;
                    }

                    DiscardBytes(reader, length * 4L);
                    return true;
                }

            case TagLongArray:
                {
                    var length = ReadInt32BigEndian(reader);
                    if (length < 0)
                    {
                        return false;
                    }

                    DiscardBytes(reader, length * 8L);
                    return true;
                }

            default:
                return false;
        }
    }

    private static bool SkipCompound(BinaryReader reader, int depth)
    {
        if (depth >= MaxDepth)
        {
            return false;
        }

        while (true)
        {
            var type = reader.ReadByte();
            if (type == TagEnd)
            {
                return true;
            }

            SeekString(reader); // 标签名
            if (!Skip(reader, type, depth + 1))
            {
                return false;
            }
        }
    }

    internal static string ReadString(BinaryReader reader)
    {
        var length = ReadUInt16BigEndian(reader);
        if (length == 0)
        {
            return string.Empty;
        }

        var bytes = reader.ReadBytes(length);
        return ReadModifiedUtf8(bytes);
    }

    // Java 的 DataInputStream.readUTF 用的是 modified UTF-8：NUL 写成 C0 80，
    // 增补字符（emoji 等）按代理对拆成两个 3 字节序列。标准 UTF-8 解码会得到乱码。
    private static string ReadModifiedUtf8(byte[] bytes)
    {
        var builder = new System.Text.StringBuilder(bytes.Length);
        var index = 0;

        while (index < bytes.Length)
        {
            var first = bytes[index++] & 0xFF;
            if (first < 0x80)
            {
                builder.Append((char)first);
            }
            else if ((first & 0xE0) == 0xC0 && index < bytes.Length)
            {
                var second = bytes[index++] & 0x3F;
                builder.Append((char)(((first & 0x1F) << 6) | second));
            }
            else if ((first & 0xF0) == 0xE0 && index + 1 < bytes.Length)
            {
                var second = bytes[index++] & 0x3F;
                var third = bytes[index++] & 0x3F;
                builder.Append((char)(((first & 0x0F) << 12) | (second << 6) | third));
            }
            else
            {
                // 非法序列用替换字符兜底，别让整个 NBT 读取失败
                builder.Append('\uFFFD');
            }
        }

        return builder.ToString();
    }

    private static void SeekString(BinaryReader reader)
    {
        var length = ReadUInt16BigEndian(reader);
        DiscardBytes(reader, length);
    }

    // GZipStream 不支持 Seek，只能分块读出来丢掉；读不动说明数据截断了。
    private static void DiscardBytes(BinaryReader reader, long count)
    {
        if (count <= 0)
        {
            return;
        }

        var buffer = new byte[Math.Min(count, 81920)];
        while (count > 0)
        {
            var read = reader.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
            if (read <= 0)
            {
                throw new EndOfStreamException();
            }

            count -= read;
        }
    }

    // NBT 的多字节整数全是大端，不能直接用 BinaryReader 的小端读取。
    internal static ushort ReadUInt16BigEndian(BinaryReader reader)
    {
        var high = reader.ReadByte();
        var low = reader.ReadByte();
        return (ushort)((high << 8) | low);
    }

    internal static int ReadInt32BigEndian(BinaryReader reader)
    {
        var b0 = reader.ReadByte();
        var b1 = reader.ReadByte();
        var b2 = reader.ReadByte();
        var b3 = reader.ReadByte();
        return (b0 << 24) | (b1 << 16) | (b2 << 8) | b3;
    }
}
