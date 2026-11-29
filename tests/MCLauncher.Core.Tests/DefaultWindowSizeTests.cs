using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Tests;

public class DefaultWindowSizeTests
{
    [Theory]
    [InlineData(1280, 720, 850, 480)]
    [InlineData(1366, 768, 850, 480)]
    [InlineData(1920, 1080, 1280, 720)]
    [InlineData(2560, 1440, 1920, 1080)]
    [InlineData(2560, 1600, 1920, 1080)]
    [InlineData(3440, 1440, 1920, 1080)]
    [InlineData(3840, 2160, 2560, 1440)]
    [InlineData(7680, 4320, 3840, 2160)]
    public void 常见分辨率使用固定档位(int screenWidth, int screenHeight, int width, int height)
    {
        Assert.Equal((width, height), DefaultWindowSize.Choose(screenWidth, screenHeight));
    }

    [Fact]
    public void 小屏自动缩放到屏幕的八成左右()
    {
        var (width, height) = DefaultWindowSize.Choose(1024, 600);

        Assert.Equal(854, width);
        Assert.Equal(480, height);
        Assert.True(width <= 1024 * 0.9);
        Assert.True(height <= 600 * 0.85);
    }

    [Fact]
    public void 纵向屏不会横向超出屏幕()
    {
        var (width, height) = DefaultWindowSize.Choose(1080, 1920);

        Assert.True(width <= 1080 * 0.9);
        Assert.True(height <= 1920 * 0.85);
        Assert.True(width >= DefaultWindowSize.FallbackWidth);
    }

    [Fact]
    public void 取不到分辨率时退回854x480()
    {
        Assert.Equal((854, 480), DefaultWindowSize.Choose(0, 0));
    }
}
