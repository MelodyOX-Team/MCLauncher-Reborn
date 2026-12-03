namespace MCLauncher.Core.Tests.Support;

// xUnit 2 没有运行时跳过 API：在测试发现阶段按当前机器环境设置 Skip，
// 结果会如实标记为 skipped，而不是条件不满足时直接 return 造成的“通过但零覆盖”。
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "仅在 Windows 上运行：依赖 DPAPI/TPM 本机密钥";
        }
    }
}

internal sealed class JavaFactAttribute : FactAttribute
{
    public JavaFactAttribute()
    {
        if (JavaServiceTests.FindRealJava() is null)
        {
            Skip = "本机未检测到可用的 Java 运行时";
        }
    }
}
