using MCLauncher.Core.Connect;
using MCLauncher.Core.Tests.Support;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Tests;

public sealed class FrpServiceTests
{
    [Fact]
    public void 未下载或校验失败时不算就绪()
    {
        using var temp = new TempDirectory();
        using var service = new FrpService(new TestLog(), temp.Path);

        Assert.False(service.IsBinaryReady());

        var path = Path.Combine(temp.Path, "frp", "frpc.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        File.WriteAllText(path, new string('M', 2_000_000));
        Assert.False(service.IsBinaryReady());

        var bytes = new byte[2_000_000];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        File.WriteAllBytes(path, bytes);
        Assert.False(service.IsBinaryReady());
    }

    [Fact]
    public void 大小与哈希都匹配时算就绪()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "frp", "frpc.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // IsLikelyFrpc 要求 MZ 头且大于 1 MB，用注入的期望值验证正向路径。
        var bytes = new byte[2_000_000];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        File.WriteAllBytes(path, bytes);

        using var service = new FrpService(
            new TestLog(),
            temp.Path,
            expectedSha256: HashUtil.Sha256OfFile(path),
            expectedSize: bytes.Length);

        Assert.True(service.IsBinaryReady());
    }
}
