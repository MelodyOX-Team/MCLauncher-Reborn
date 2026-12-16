using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using MCLauncher.Core.Models;
using MCLauncher.Core.Services;
using MCLauncher.Core.Tests.Support;
using MCLauncher.Core.Utils;

namespace MCLauncher.Core.Tests;

public sealed class AccountTests
{
    // 参照值按 Java UUID.nameUUIDFromBytes("OfflinePlayer:"+name) 独立算出，防止被改成普通 MD5
    [Theory]
    [InlineData("Notch", "b50ad385829d3141a2167e7d7539ba7f")]
    [InlineData("Steve", "5627dd98e6be3c21b8a8e92344183641")]
    [InlineData("Player", "a01e3843e5213998958af459800e4d11")]
    public void 离线玩家UUID符合协议(string name, string expected) =>
        Assert.Equal(expected, HashUtil.OfflinePlayerUuid(name));

    [Fact]
    public void 离线账号带上版本位与变体位()
    {
        var uuid = HashUtil.OfflinePlayerUuid("Notch");

        Assert.Equal(32, uuid.Length);
        Assert.Equal('3', uuid[12]);
        Assert.Contains(uuid[16], "89ab");
    }

    [Fact]
    public void 离线账号的默认字段()
    {
        var account = Account.CreateOffline("Player");

        Assert.Equal(AccountKind.Offline, account.Kind);
        Assert.Equal("legacy", account.UserType);
        Assert.Equal("0", account.AccessToken);
        Assert.False(account.IsMicrosoft);
        Assert.Null(account.Xuid);
    }

    [Fact]
    public void 微软账号使用msa类型()
    {
        var account = new Account { Kind = AccountKind.Microsoft, Name = "Steve" };
        Assert.Equal("msa", account.UserType);
        Assert.True(account.IsMicrosoft);
    }

    [Fact]
    public void 失效账号会被跳过且重新登录后恢复()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcl-accounts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var log = new TestLog();
            var config = new ConfigService(
                new JsonConfigStore(Path.Combine(root, "config"), log),
                log,
                includeBuiltInSecrets: false);
            config.Load();

            var service = new AccountService(config, log);
            var first = service.AddOffline("First");
            var second = service.AddOffline("Second");

            service.Select(second);
            service.SetDisabled(second, true, "令牌已失效");

            Assert.Equal(first.Uuid, service.Selected?.Uuid);

            service.SetDisabled(second, false);
            Assert.Equal(second.Uuid, service.Selected?.Uuid);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void 过期判定()
    {
        var account = new Account
        {
            Kind = AccountKind.Microsoft,
            Name = "S",
            ExpiresAt = DateTimeOffset.Now.AddMinutes(5),
        };

        Assert.False(account.IsExpired(TimeSpan.FromMinutes(1)));
        Assert.True(account.IsExpired(TimeSpan.FromMinutes(10)));
    }

    [Fact]
    public void UUID格式化()
    {
        Assert.Equal("b50ad385-829d-3141-a216-7e7d7539ba7f", HashUtil.FormatUuid("b50ad385829d3141a2167e7d7539ba7f"));
        Assert.Equal("b50ad385-829d-3141-a216-7e7d7539ba7f", HashUtil.FormatUuid("b50ad385-829d-3141-a216-7e7d7539ba7f"));
        Assert.Equal("short", HashUtil.FormatUuid("short"));
    }

    [Fact]
    public void 游戏输出编码按Java版本选择()
    {
        var modern = MCLauncher.Core.Services.GameLauncher.ResolveOutputEncoding(21);
        Assert.Equal(Encoding.UTF8.CodePage, modern.CodePage);

        // 18 是分界：18 起固定 UTF-8，17 及以下走系统 ANSI 代码页
        var boundaryModern = MCLauncher.Core.Services.GameLauncher.ResolveOutputEncoding(18);
        Assert.Equal(Encoding.UTF8.CodePage, boundaryModern.CodePage);

        var boundaryLegacy = MCLauncher.Core.Services.GameLauncher.ResolveOutputEncoding(17);
        var legacy = MCLauncher.Core.Services.GameLauncher.ResolveOutputEncoding(8);
        var ansi = TryGetAnsiEncoding();
        if (ansi is null)
        {
            // 取不到系统 ANSI 代码页时产品退回 UTF-8
            Assert.Equal(Encoding.UTF8.CodePage, legacy.CodePage);
            Assert.Equal(Encoding.UTF8.CodePage, boundaryLegacy.CodePage);
            return;
        }

        Assert.Equal(ansi.CodePage, legacy.CodePage);
        Assert.Equal(ansi.CodePage, boundaryLegacy.CodePage);

        // ANSI 代码页本身不是 UTF-8 时，旧版分支绝不能退化成 UTF-8
        if (ansi.CodePage != Encoding.UTF8.CodePage)
        {
            Assert.NotEqual(Encoding.UTF8.CodePage, legacy.CodePage);
        }
    }

    // 不同机器的 ANSI 代码页不同（中文 Windows 是 936，英文是 437，可开启 UTF-8 为 65001），只能动态取
    private static Encoding? TryGetAnsiEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    [Fact]
    public void 退出码有可读解释()
    {
        Assert.Equal("正常退出", MCLauncher.Core.Services.GameLauncher.DescribeExitCode(0));
        Assert.Contains("异常退出", MCLauncher.Core.Services.GameLauncher.DescribeExitCode(1));
        Assert.Contains("异常退出", MCLauncher.Core.Services.GameLauncher.DescribeExitCode(255));
    }

    [Fact]
    public void 账号写入独立的加密文件且settings不再包含账号列表()
    {
        WithConfig((config, log, dir) =>
        {
            var service = new AccountService(config, log);
            service.AddOffline("加密测试甲");

            var accountsPath = Path.Combine(config.ConfigDirectory, AccountStore.FileName);
            Assert.True(File.Exists(accountsPath));

            var vault = File.ReadAllText(accountsPath);
            Assert.Contains("readme", vault);
            Assert.DoesNotContain("加密测试甲", vault);

            var settings = File.ReadAllText(Path.Combine(config.ConfigDirectory, "settings.json"));
            Assert.DoesNotContain("\"accounts\"", settings);
            Assert.NotNull(config.Settings.SelectedAccountUuid);

            var reloaded = new AccountService(config, log);
            Assert.Equal("加密测试甲", Assert.Single(reloaded.Accounts).Name);
            Assert.Equal(reloaded.Accounts[0].Uuid, reloaded.Selected?.Uuid);
        });
    }

    [Fact]
    public void 删除账号文件后当前账号置空()
    {
        WithConfig((config, log, dir) =>
        {
            var service = new AccountService(config, log);
            service.AddOffline("待删除");
            Assert.NotNull(config.Settings.SelectedAccountUuid);

            File.Delete(Path.Combine(config.ConfigDirectory, AccountStore.FileName));

            var reloaded = new AccountService(config, log);
            Assert.Empty(reloaded.Accounts);
            Assert.Null(reloaded.Selected);
            Assert.Null(config.Settings.SelectedAccountUuid);
        });
    }

    [Fact]
    public void 指向不存在的账号时置空()
    {
        WithConfig((config, log, dir) =>
        {
            var service = new AccountService(config, log);
            service.AddOffline("甲");

            config.Settings.SelectedAccountUuid = "00000000000000000000000000000000";
            config.Save();

            var reloaded = new AccountService(config, log);
            Assert.Single(reloaded.Accounts);
            Assert.Null(config.Settings.SelectedAccountUuid);
        });
    }

    [Fact]
    public void 旧版settings里的账号迁移到accounts()
    {
        WithConfig((config, log, dir) =>
        {
            var legacy = Account.CreateOffline("旧账号");
            config.Settings.LegacyAccounts = new List<Account> { legacy };
            config.Settings.SelectedAccountUuid = legacy.Uuid;
            config.Save();

            var reloaded = new AccountService(config, log);

            Assert.Equal("旧账号", Assert.Single(reloaded.Accounts).Name);
            Assert.Equal(legacy.Uuid, reloaded.Selected?.Uuid);
            Assert.True(File.Exists(Path.Combine(config.ConfigDirectory, AccountStore.FileName)));
            Assert.DoesNotContain(
                "\"accounts\"",
                File.ReadAllText(Path.Combine(config.ConfigDirectory, "settings.json")));
        });
    }

    [Fact]
    public void 销毁本机凭据后账号文件删除且当前账号置空()
    {
        WithConfig((config, log, dir) =>
        {
            var service = new AccountService(config, log);
            service.AddOffline("销毁测试");

            Assert.True(service.PurgeAllAccounts(releaseMachineKey: false));
            Assert.False(File.Exists(Path.Combine(config.ConfigDirectory, AccountStore.FileName)));
            Assert.Empty(service.Accounts);
            Assert.Null(config.Settings.SelectedAccountUuid);

            var reloaded = new AccountService(config, log);
            Assert.Empty(reloaded.Accounts);
            Assert.Null(reloaded.Selected);
        });
    }

    [Fact]
    public void 无法解密的账号文件改名保留且不清空指向()
    {
        WithConfig((config, log, dir) =>
        {
            var path = Path.Combine(config.ConfigDirectory, AccountStore.FileName);
            config.Settings.SelectedAccountUuid = "d958d2314b274db180f07c59a04ec611";
            config.Save();

            File.WriteAllText(
                path,
                "{\"version\":1,\"protector\":\"bogus\","
                + "\"machineKey\":\"MCLauncherReborn-Accounts-v1\",\"outer\":\"AAAA\",\"payload\":\"AAAA\"}");

            var service = new AccountService(config, log);

            Assert.Empty(service.Accounts);
            Assert.False(File.Exists(path));
            Assert.Single(Directory.GetFiles(config.ConfigDirectory, "accounts-unreadable-*.json"));
            Assert.Equal("d958d2314b274db180f07c59a04ec611", config.Settings.SelectedAccountUuid);

            service.AddOffline("重新添加");
            Assert.True(File.Exists(path));
            Assert.Equal("重新添加", Assert.Single(new AccountService(config, log).Accounts).Name);
        });
    }

    [Fact]
    public void TPM不可用时不隔离账号文件且不清空指向()
    {
        WithConfig((config, log, dir) =>
        {
            var path = Path.Combine(config.ConfigDirectory, AccountStore.FileName);
            config.Settings.SelectedAccountUuid = "d958d2314b274db180f07c59a04ec611";
            config.Save();

            File.WriteAllText(
                path,
                "{\"version\":1,\"protector\":\"tpm2\","
                + "\"machineKey\":\"MCLauncherReborn-Accounts-v1\",\"outer\":\"AAAA\",\"payload\":\"AAAA\"}");

            var service = new AccountService(config, log);

            // TPM 打不开/解不开属于「暂不可用」：原文件必须原样留下，下次启动还能重试。
            Assert.Empty(service.Accounts);
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(config.ConfigDirectory, "accounts-unreadable-*.json"));
            Assert.Equal("d958d2314b274db180f07c59a04ec611", config.Settings.SelectedAccountUuid);
        });
    }

    [Fact]
    public void 账号文件只有一条本机密钥通道没有备用旁路()
    {
        WithConfig((config, log, dir) =>
        {
            var service = new AccountService(config, log);
            service.AddOffline("单通道账号");

            var path = Path.Combine(config.ConfigDirectory, AccountStore.FileName);
            var vault = File.ReadAllText(path);

            Assert.DoesNotContain("machineKeyFallback", vault);
            Assert.DoesNotContain("outerFallback", vault);
            Assert.Contains("\"protector\"", vault);

            Assert.Equal("单通道账号", Assert.Single(new AccountService(config, log).Accounts).Name);
        });
    }

    // 旧版在 TPM 模式额外写过一份 DPAPI 备份；按旧格式造一份文件，验证能读取、会迁移并清掉旧字段
    [WindowsFact]
    public void 旧版带DPAPI备份旁路的账号文件会被读取并按新格式重写()
    {
        WithConfig((config, log, dir) =>
        {
            var account = Account.CreateOffline("旧版备份账号");
            var vault = CreateLegacyVault(account);

            Directory.CreateDirectory(config.ConfigDirectory);
            var path = Path.Combine(config.ConfigDirectory, AccountStore.FileName);
            File.WriteAllText(path, JsonUtil.Serialize(vault));

            config.Settings.SelectedAccountUuid = account.Uuid;
            config.Save();

            var service = new AccountService(config, log);

            // 主通道（tpm2）不可用时应回落到 DPAPI 备份通道，账号仍能读出来
            Assert.Equal("旧版备份账号", Assert.Single(service.Accounts).Name);
            Assert.Equal(account.Uuid, service.Selected?.Uuid);
            Assert.True(log.Contains("DPAPI 备份旁路"), "应记录旧版备份通道迁移日志");

            // 迁移后立即按单通道格式重写，旧字段消失
            var rewritten = File.ReadAllText(path);
            Assert.DoesNotContain("machineKeyFallback", rewritten);
            Assert.DoesNotContain("outerFallback", rewritten);
            Assert.Contains("\"protector\"", rewritten);

            // 重写后的文件仍能正常读取
            Assert.Equal("旧版备份账号", Assert.Single(new AccountService(config, log).Accounts).Name);
        });
    }

    private static readonly Assembly CoreAssembly = typeof(AccountStore).Assembly;

    // 按旧版格式构造 vault：主通道给不可用的 TPM 数据，备用通道是真实的 DPAPI 封装
    private static object CreateLegacyVault(Account account)
    {
        var dataKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            var accountsJson = JsonUtil.Serialize(new List<Account> { account });
            var payload = (byte[])InvokeInternal(
                "MCLauncher.Core.Security.AesGcmBox",
                "Wrap",
                dataKey,
                Encoding.UTF8.GetBytes(accountsJson))!;

            var inner = (byte[])InvokeInternal("MCLauncher.Core.Security.LauncherKey", "Wrap", dataKey)!;

            // 旧版备用通道固定用 DPAPI 保护，不能跟随当前环境优先选 TPM
            var sealedBlob = InvokeInternal("MCLauncher.Core.Security.MachineKey", "WrapWithDpapi", inner);
            var blobType = sealedBlob.GetType();
            var keyBlob = (string)blobType.GetProperty("KeyBlob")!.GetValue(sealedBlob)!;
            var wrapped = (byte[])blobType.GetProperty("Wrapped")!.GetValue(sealedBlob)!;

            return new
            {
                readme = AccountStore.ReadmeText,
                version = 1,
                protector = "tpm2",
                machineKey = "不可用的旧 TPM 密钥",
                outer = Convert.ToBase64String(new byte[] { 1, 2, 3 }),
                payload = Convert.ToBase64String(payload),
                machineKeyFallback = keyBlob,
                outerFallback = Convert.ToBase64String(wrapped),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    // 这些安全类型是 internal，测试不引用生产代码内部实现，只在测试里借反射复用其封装逻辑
    private static object InvokeInternal(string typeName, string methodName, params object?[] args)
    {
        var type = CoreAssembly.GetType(typeName, throwOnError: true)!;
        var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(typeName, methodName);
        return method.Invoke(null, args)!;
    }

    private static void WithConfig(Action<ConfigService, TestLog, string> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "mcl-accounts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var log = new TestLog();
            var config = new ConfigService(
                new JsonConfigStore(Path.Combine(root, "config"), log),
                log,
                includeBuiltInSecrets: false);
            config.Load();
            body(config, log, root);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
