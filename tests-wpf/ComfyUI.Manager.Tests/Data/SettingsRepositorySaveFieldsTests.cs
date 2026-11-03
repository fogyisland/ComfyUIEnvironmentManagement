using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Models;
using Xunit;
using Xunit.Abstractions;

namespace ComfyUI.Manager.Tests.Data;

/// <summary>
/// v1.0.0.x (2026-11-03)最终评审 I-1:<c>SettingsRepository.SaveFields</c> 的语义锁死。
///
/// <para><b>背景</b>:MCP 的 <c>settings_set</c> 走「立即落盘」语义,而 Settings 页的
/// 普通字段走「未保存」语义(改完要点「保存」)。若 MCP 顺手 <c>Save</c> 整个
/// <see cref="Settings"/>,用户在别的字段上还没保存的改动会被**顺带写进磁盘**;
/// 随后点「放弃修改」(从磁盘读回)也撤不回来 ⇒ 用户的意图静默落空。
/// ⇒ I-1 把 MCP 的落盘改成<b>窄写</b>:只写本次实际改动的键。</para>
///
/// <para><b>本测试类锁三件事</b>:
/// (1) 窄写<b>不碰</b>磁盘上的其它键;
/// (2) 窄写<b>只写</b>调用方给的键(不多写、不少写)
///     —— <b>例外</b>:<c>theme_mode_migrated</c> 标记位由窄写机制<b>无条件</b>写入,
///     它是「这份文件被新代码写过」的事实,与写哪些键无关;
/// (3) 窄写<b>必须</b>同时写 <c>theme_mode_migrated</c> 标记位
///     —— 否则 MCP 窄写 <c>theme_mode = dark</c> 到老文件上,
///     下次启动的 dark→light 迁移会把用户<b>显式选的深色</b>静默翻回浅色。</para>
/// </summary>
public sealed class SettingsRepositorySaveFieldsTests : IDisposable
{
    private readonly string _dir;
    private readonly string _infPath;
    private readonly ITestOutputHelper? _output;

    public SettingsRepositorySaveFieldsTests(ITestOutputHelper? output = null)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "settings-savefields-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _infPath = Path.Combine(_dir, "settings.inf");
    }

    /// <summary>
    /// 清理本用例创建的临时目录。
    ///
    /// <para>⚠️ <b>为什么这里允许「忽略」的 catch</b>:删除临时目录失败
    /// (文件被占用 / 权限不足)只意味着<b>垃圾留在 temp 里</b>,
    /// 绝不该让一个断言已经通过的用例变成失败 —— 那会让测试结果
    /// 依赖机器状态而非代码行为。</para>
    ///
    /// <para>⚠️ 但<b>不静默</b>:失败会写进 xUnit 的测试输出
    /// (构造函数注入的 <see cref="ITestOutputHelper"/>,与本仓库其它测试一致),
    /// 排障时能看到「哪次用例的临时目录没清掉」,
    /// 而不是像裸 <c>catch {}</c> 那样完全不留痕迹。</para>
    /// </summary>
    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            // 清理失败不影响本用例的断言结果 —— 但要留下痕迹。
            var message = $"[警告] 临时目录未能删除(不影响断言): {_dir} —— {ex.Message}";
            if (_output is not null)
            {
                _output.WriteLine(message);
            }
            else
            {
                Console.WriteLine(message);
            }
        }
    }

    /// <summary>读磁盘上的键值对(用 <c>=</c> 切分,与 InfParser 的键切分规则一致)。</summary>
    private Dictionary<string, string> ReadDiskKeys()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(_infPath))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#")) continue;
            var sep = trimmed.IndexOfAny(new[] { '=', ':' });
            if (sep <= 0) continue;
            result[trimmed.Substring(0, sep).Trim()] = trimmed.Substring(sep + 1).Trim();
        }
        return result;
    }

    [Fact]
    public void SaveFields_OnlyTouchesTheListedKeys_OtherFieldsStayByteIdentical()
    {
        File.WriteAllText(_infPath,
            "# 用户手写的注释必须保留\n"
            + "theme_mode = light\n"
            + "language = zh_CN\n"
            + "max_concurrent_downloads = 2\n"
            + "some_unknown_key = keep-me\n");

        var repo = new SettingsRepository(_infPath);
        repo.SaveFields(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["theme_mode"] = "dark",
        });

        var disk = ReadDiskKeys();

        // 被请求的键确实改了。
        Assert.Equal("dark", disk["theme_mode"]);

        // 🔴 别的键**一个都不许变** —— 这是 I-1 的全部意义。
        Assert.Equal("zh_CN", disk["language"]);
        Assert.Equal("2", disk["max_concurrent_downloads"]);
        Assert.Equal("keep-me", disk["some_unknown_key"]);

        // 注释也必须逐行保留(窄写是「原地改写行」,不是「读成对象再序列化」)。
        Assert.Contains("# 用户手写的注释必须保留", File.ReadAllText(_infPath), StringComparison.Ordinal);
    }

    [Fact]
    public void SaveFields_WritesTheMigrationMarker_SoExplicitDarkIsNotFlippedBackToLight()
    {
        // 老文件:没有 theme_mode_migrated 标记位。
        File.WriteAllText(_infPath,
            "theme_mode = light\n"
            + "language = zh_CN\n");

        var repo = new SettingsRepository(_infPath);

        // 模拟 MCP 的 settings_set:把 theme_mode 窄写成 dark。
        repo.SaveFields(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["theme_mode"] = "dark",
        });

        var disk = ReadDiskKeys();
        Assert.Equal("dark", disk["theme_mode"]);

        // 🔴 标记位必须被写上 —— 「这份文件被新代码写过」是写盘的事实,与写哪些键无关。
        Assert.True(disk.ContainsKey("theme_mode_migrated"), "窄写必须写 theme_mode_migrated 标记位");
        Assert.Equal("True", disk["theme_mode_migrated"]);

        // ⇒ 下次启动不会再把用户显式选的 dark 翻回 light。
        var reloaded = new SettingsRepository(_infPath).Load();
        Assert.Equal("dark", reloaded.ThemeMode);
        Assert.True(reloaded.ThemeModeMigrated);
    }

    [Fact]
    public void SaveFields_AlwaysWritesTheMigrationMarkerAsTrue()
    {
        // 文件里已经有标记位 = False。
        // ⚠️ False 这个状态**代码从不主动写入**(Save 置 true、迁移也置 true),
        //    只有用户手写 .inf 才可能产生。
        File.WriteAllText(_infPath,
            "theme_mode = light\n"
            + "theme_mode_migrated = False\n");

        new SettingsRepository(_infPath).SaveFields(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["theme_mode"] = "dark",
        });

        var disk = ReadDiskKeys();
        Assert.Equal("dark", disk["theme_mode"]);

        // 🔴 窄写**无条件**把标记位置为 True —— 窄写这件事本身就证明
        //    「新代码写过这份文件」⇒ 尊重用户当前的显式选择(不再迁移)。
        //    ⚠️ 这里刻意断言「覆盖 False」而不是「保留 False」——
        //    「保留 false」在读侧(NewCodeMigrated 非 null ⇒ 不迁移)效果相同,
        //    但会让「false」这个从未被代码写入的状态长期含混不清。
        Assert.Equal("True", disk["theme_mode_migrated"]);
    }

    [Fact]
    public void SaveFields_IgnoresACallerSuppliedMigrationMarkerValue()
    {
        // 调用方试图指定标记位的值 ⇒ 无条件覆盖为 True。
        new SettingsRepository(_infPath).SaveFields(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["theme_mode"] = "dark",
            ["theme_mode_migrated"] = "False",
        });

        var disk = ReadDiskKeys();
        Assert.Equal("True", disk["theme_mode_migrated"]);
    }

    [Fact]
    public void SaveFields_WhenFileDoesNotExist_CreatesItWithTheGivenKeysPlusTheMarker()
    {
        var repo = new SettingsRepository(_infPath);

        repo.SaveFields(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["theme_mode"] = "dark",
            ["max_concurrent_downloads"] = "5",
        });

        Assert.True(File.Exists(_infPath));

        var disk = ReadDiskKeys();
        Assert.Equal("dark", disk["theme_mode"]);
        Assert.Equal("5", disk["max_concurrent_downloads"]);
        Assert.Equal("True", disk["theme_mode_migrated"]);
    }

    [Fact]
    public void SaveFields_UpdatesEveryOccurrenceOfADuplicatedKey_LastWinsSemantics()
    {
        // InfParser 是 last-wins ⇒ 重复键必须**全部**改成同一个值,
        // 否则窄写「报告成功」但解析时取到最后一行没改到的旧值。
        File.WriteAllText(_infPath,
            "theme_mode = light\n"
            + "theme_mode = light\n");

        new SettingsRepository(_infPath).SaveFields(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["theme_mode"] = "dark",
        });

        var darkLines = File.ReadAllLines(_infPath)
            .Where(l => l.TrimStart().StartsWith("theme_mode =", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.Equal(2, darkLines.Count);
        Assert.All(darkLines, l => Assert.Equal("theme_mode = dark", l.Trim()));
    }

    [Fact]
    public void SaveFields_EmptyOrNullUpdate_IsANoOp()
    {
        File.WriteAllText(_infPath, "theme_mode = light\n");
        var before = File.ReadAllText(_infPath);

        var repo = new SettingsRepository(_infPath);
        repo.SaveFields(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        repo.SaveFields(null!);

        // 🔴 空写盘**不许**创建标记位 —— 那等于「什么都没改却声称这份文件被新代码写过」。
        Assert.Equal(before, File.ReadAllText(_infPath));
    }
}
