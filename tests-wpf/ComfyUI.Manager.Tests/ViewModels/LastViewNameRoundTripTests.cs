using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ComfyUI.Manager.ViewModels;
using Xunit;

namespace ComfyUI.Manager.Tests.ViewModels;

/// <summary>
/// v1.0.0.x (2026-12-05):把「当前页面 → 持久化名」与「持久化名 → 恢复命令」
/// 两张表的**键集合**锁死。之前 ResolveCurrentViewName 只映射 5 个页面,
/// 其余 6 个返回类名(如 "TemplateManagementView"),而恢复端 switch 期望
/// "Templates" → 这些页面重启后永远恢复不了(静默回落 Dashboard)。
///
/// 用反射读 MainViewModel.ResolveCurrentViewName 的 switch 字符串字面量,
/// 与 MainWindow.RestoreLastView 的 case 标签比对 —— 两边新增/删除页面时
/// 这个测试会立刻失败,而不是让 bug 在线上慢慢出现。
/// </summary>
public sealed class LastViewNameRoundTripTests
{
    /// <summary>从 IL 里提取方法体中的字符串字面量(WPF 项目不涉及混淆,足够稳)。</summary>
    private static HashSet<string> ExtractStringLiterals(Type type, string methodName)
    {
        var method = type.GetMethod(methodName,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{type.Name}.{methodName} not found");

        var il = method.GetMethodBody()?.GetILAsByteArray()
            ?? throw new InvalidOperationException($"{type.Name}.{methodName} has no IL body");

        var result = new HashSet<string>(StringComparer.Ordinal);
        // 遍历 IL,找 ldstr (0x72) 后跟 4 字节 metadata token,再解析 UserString 堆。
        for (var i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] != 0x72) continue; // ldstr
            var token = BitConverter.ToInt32(il, i + 1);
            try
            {
                var literal = method.Module.ResolveString(token);
                result.Add(literal);
            }
            catch
            {
                // 不是 string token(误命中立即数)→ 忽略
            }
        }
        return result;
    }

    [Fact]
    public void ResolveCurrentViewName_And_RestoreLastView_UseSameKeys()
    {
        var produced = ExtractStringLiterals(typeof(MainViewModel), "ResolveCurrentViewName")
            // switch 的匹配模式本身是 "xxxView" 类名,持久化名是右侧产出的短名 ——
            // 只保留不以 View 结尾的(排除匹配模式,留下产出值)。
            .Where(s => s.Length > 0 && char.IsUpper(s[0]) && !s.EndsWith("View", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        var restored = ExtractStringLiterals(typeof(ComfyUI.Manager.MainWindow), "RestoreLastView")
            .Where(s => s.Length > 0 && char.IsUpper(s[0]) && !s.EndsWith("View", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        // 恢复端多出来的应该是持久化名(全部);产出端必须覆盖同样的集合。
        var missingInProduced = restored.Except(produced).OrderBy(x => x).ToList();
        Assert.True(missingInProduced.Count == 0,
            "以下持久化名能在 RestoreLastView 匹配,但 ResolveCurrentViewName 永远不会产出 " +
            "(该页面重启后恢复不了): " + string.Join(", ", missingInProduced));

        // 反向:产出端不应该有恢复端不认的名字(会静默忽略)。
        var missingInRestored = produced.Except(restored).OrderBy(x => x).ToList();
        Assert.True(missingInRestored.Count == 0,
            "以下名字由 ResolveCurrentViewName 产出,但 RestoreLastView 没有对应分支 " +
            "(保存后再启动会回落 Dashboard): " + string.Join(", ", missingInRestored));
    }

    [Fact]
    public void ResolveCurrentViewName_CoversAllSidebarSections()
    {
        // 侧栏 11 个入口对应的持久化名必须都在产出集合里。
        var produced = ExtractStringLiterals(typeof(MainViewModel), "ResolveCurrentViewName");
        var expected = new[]
        {
            "Dashboard", "Environments", "Nodelist", "Workflows", "Models",
            "Templates", "Downloads", "LocalNodes", "BulkUpdate", "Settings", "SystemStatus",
        };
        var missing = expected.Where(e => !produced.Contains(e)).ToList();
        Assert.True(missing.Count == 0,
            "ResolveCurrentViewName 缺少这些页面的映射: " + string.Join(", ", missing));
    }
}
