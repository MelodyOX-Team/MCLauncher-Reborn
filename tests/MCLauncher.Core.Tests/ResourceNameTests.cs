using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Tests;

public sealed class ResourceNameTests
{
    [Theory]
    [InlineData("Mantle-1.20.1-1.11.128.jar", "mantle")]
    [InlineData("TinkersConstruct-1.20.1-3.7.5.jar", "tinkersconstruct")]
    [InlineData("architectury-9.2.14-forge.jar", "architectury")]
    [InlineData("FarmersDelight-1.20.1-1.2.6.jar.disabled", "farmersdelight")]
    [InlineData("sodium-fabric-0.5.8.jar", "sodium")]
    public void 文件名去掉版本与加载器后缀(string fileName, string expected)
    {
        Assert.Equal(expected, ResourceName.FromFileName(fileName));
    }

    [Theory]
    [InlineData("mantle", "mantle", true)]
    [InlineData("architecturyapi", "architectury", true)]
    [InlineData("tinkersconstruct", "tinkersconstruct", true)]
    [InlineData("mantle", "mantletweaks", false)]
    [InlineData("sodium", "sodiumextra", false)]
    public void 名称相同或包含才认为同一个模组(string left, string right, bool expected)
    {
        Assert.Equal(expected, ResourceName.LooksSame(left, right));
    }
}
