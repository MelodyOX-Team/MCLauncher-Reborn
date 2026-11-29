using MCLauncher.Core.Connect;
using MCLauncher.Core.Tests.Support;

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
}
