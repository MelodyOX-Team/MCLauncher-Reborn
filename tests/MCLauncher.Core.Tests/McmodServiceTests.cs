using System.Text;
using MCLauncher.Core.Services;

namespace MCLauncher.Core.Tests;

public sealed class McmodServiceTests
{
    private const string SampleHtml = """
        <div class="search-result-list">
        <div class="result-item"><div class="head"><div class="class-category"><ul><li><a class="c_23" href="//www.mcmod.cn/class/category/23-1.html" target="_blank"></a></li></ul></div><a target="_blank" href="https://www.mcmod.cn/class/294.html">[LB] <em>幸运</em><em>方块</em> (Lucky Block)</a></div><div class="body">摘要</div></div>
        <div class="result-item"><div class="head"><a target="_blank" href="https://www.mcmod.cn/class/12345.html">预制建筑附属 (Prefab Custom Addon)</a></div></div>
        <div class="result-item"><div class="head"><a target="_blank" href="https://www.mcmod.cn/class/32912.html">[WSB] 战法平衡 (Weapon &amp; Spell Balance)</a></div></div>
        <div class="result-item"><div class="head"><a target="_blank" href="https://www.mcmod.cn/class/999.html">只有中文名（中文括号）</a></div></div>
        <div class="result-item"><div class="head"><a target="_blank" href="https://www.mcmod.cn/modpack/456.html">[包] 测试整合包 (Test Modpack)</a></div></div>
        <div class="result-item"><div class="head"><a target="_blank" href="https://www.mcmod.cn/class/294.html">[LB] 幸运方块 (Lucky Block)</a></div></div>
        </div>
        """;

    [Fact]
    public void 解析搜索结果中的中文名英文名与缩写()
    {
        var items = McmodService.ParseSearchResults(SampleHtml);

        Assert.Equal(5, items.Count);

        var luckyBlock = items[0];
        Assert.Equal(294, luckyBlock.Id);
        Assert.Equal("class", luckyBlock.Kind);
        Assert.Equal("[LB] 幸运方块 (Lucky Block)", luckyBlock.Title);
        Assert.Equal("幸运方块", luckyBlock.ChineseName);
        Assert.Equal("Lucky Block", luckyBlock.EnglishName);
        Assert.Equal("LB", luckyBlock.Abbreviation);
        Assert.Equal("https://www.mcmod.cn/class/294.html", luckyBlock.Url);

        var prefab = items[1];
        Assert.Equal("预制建筑附属", prefab.ChineseName);
        Assert.Equal("Prefab Custom Addon", prefab.EnglishName);
        Assert.Equal(string.Empty, prefab.Abbreviation);

        var balance = items[2];
        Assert.Equal("战法平衡", balance.ChineseName);
        Assert.Equal("Weapon & Spell Balance", balance.EnglishName);
        Assert.Equal("WSB", balance.Abbreviation);

        var chineseOnly = items[3];
        Assert.Equal(string.Empty, chineseOnly.EnglishName);
        Assert.Equal("只有中文名（中文括号）", chineseOnly.ChineseName);

        var modpack = items[4];
        Assert.Equal("modpack", modpack.Kind);
        Assert.Equal(456, modpack.Id);
    }

    [Fact]
    public void 解析结果时去重并忽略无编号链接()
    {
        const string html = """
            <div class="result-item"><a href="https://www.mcmod.cn/class/abc.html">忽略</a></div>
            <div class="result-item"><a href="https://www.mcmod.cn/class/1.html">项目一 (Project One)</a></div>
            <div class="result-item"><a href="https://www.mcmod.cn/class/1.html">项目一 (Project One)</a></div>
            """;

        var items = McmodService.ParseSearchResults(html);

        Assert.Single(items);
        Assert.Equal("Project One", items[0].EnglishName);
    }

    [Theory]
    [InlineData("幸运方块", true)]
    [InlineData("Luck block", false)]
    [InlineData("幸运Block", true)]
    [InlineData("", false)]
    public void 判断关键词是否包含中文(string text, bool expected)
    {
        Assert.Equal(expected, McmodService.ContainsChinese(text));
    }

    [Fact]
    public void 解析项目页中的CurseForge和Modrinth链接()
    {
        var html = $"""
            <a href="//link.mcmod.cn/target/{EncodeTarget("https://www.curseforge.com/minecraft/mc-mods/lucky-block")}">CurseForge</a>
            <a href="//link.mcmod.cn/target/{EncodeTarget("https://modrinth.com/mod/lucky-block")}">Modrinth</a>
            """;

        var links = McmodService.ParseProjectLinks(html);

        Assert.Equal("lucky-block", links.CurseForgeSlug);
        Assert.Equal("lucky-block", links.ModrinthSlug);
        Assert.True(links.HasAnySlug);
    }

    [Fact]
    public void 项目页没有外部链接时返回空()
    {
        var links = McmodService.ParseProjectLinks("<html><body>没有链接</body></html>");

        Assert.Null(links.CurseForgeSlug);
        Assert.Null(links.ModrinthSlug);
        Assert.False(links.HasAnySlug);
    }

    private static string EncodeTarget(string url) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(url))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
}
