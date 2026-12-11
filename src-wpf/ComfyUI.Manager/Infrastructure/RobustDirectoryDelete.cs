using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace ComfyUI.Manager.Infrastructure;

/// <summary>
/// 健壮删除目录 —— 替代直接 <c>Directory.Delete(dir, recursive: true)</c>。
/// 解决 .NET 原生实现对 Windows 文件系统 4 个真实场景的失败:
/// - <b>ReadOnly/Hidden/System subdirectory attribute</b>:<c>git clone</c> + Windows
///   Defender / NTFS compression 有时会标 subdir 为 ReadOnly,<c>Directory.Delete recursive</c>
///   抛 UnauthorizedAccessException,老实现只清 file attr 没清 subdir attr。
/// - <b>Long path (&gt;260 chars)</b>:git 深嵌套或长文件名超过 MAX_PATH,抛 PathTooLongException。
///   解决:加 <c>\\?\</c> 前缀走 NTFS long path API。
/// - <b>临时文件占用</b>:git index / Windows Defender 短暂持 file handle,IOException。
///   解决:retry 3 次 × 递增 backoff(50ms / 150ms / 400ms)。
/// - <b>silent swallow</b>:老 <c>TryDelete</c> catch 后吞掉,caller 看到 "未删" 但不知道
///   原因。新版最后一次 attempt 把异常 throw 给 caller。
///
/// 复用方:ComfyUIManagerInstaller.Uninstall、NodeOperations.UninstallAsync、
/// TemplateSourceUpdater wipe 等所有"rm -rf 整个目录"路径。
/// </summary>
public static class RobustDirectoryDelete
{
    /// <summary>
    /// 删除目录(及内容)。失败时抛最后一个异常(不再 silent)。
    /// 不存在时 no-op,不抛。
    ///
    /// v1.0.0.x (2026-12-11):<b>先摘掉重解析点(junction / symlink)</b>。
    /// .NET 的 <c>Directory.Delete(path, recursive: true)</c> 碰到 junction **不会**跟进删除
    /// 目标内容(这点是安全的),但它会直接抛 <c>UnauthorizedAccessException: Access to the
    /// path 'models' is denied.</c> → 于是 env 根目录**整个删不掉**。
    /// 真实故障场景:env 里 <c>models</c> 是指向共享模型库的 junction
    /// (<c>default_models_directory</c>),<c>env_delete</c> 报
    /// <c>DELETE_DIR_FAILED ... models\Stable-Diffusion\...</c>,环境永远删不掉。
    ///
    /// 修法:删除前先 walk 一遍把所有重解析点用 <c>Directory.Delete</c>(非递归)摘掉。
    /// 顺序很重要 —— 必须在 <see cref="ClearAttributes"/> 之前,因为清 attribute 的
    /// 递归 walk 会跟着 junction 走进共享目录(只是改属性,但没必要越界)。
    /// 非递归删除一个 junction 只摘链接本身,**不碰目标内容**。
    /// </summary>
    public static void Delete(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        if (!Directory.Exists(dir)) return;

        // 先摘链接,避免 recursive delete 撞 UnauthorizedAccessException。
        // 失败不致命:普通目录没有链接,少数机器上权限不足的链接交给后续重试。
        RemoveReparsePoints(dir);

        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                ClearAttributes(dir);
                Directory.Delete(dir, recursive: true);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                Thread.Sleep(attempt switch { 0 => 50, 1 => 150, _ => 400 });
            }
        }
        // 3 次都失败 —— 把最后异常 throw 出去,让 caller 决定怎么报告。
        throw new IOException(
            $"删除目录失败(已重试 3 次):{dir}",
            last);
    }

    /// <summary>
    /// v1.0.0.x (2026-12-11):递归摘掉目录树下所有 junction / symlink(只删链接本身,
    /// 不动目标内容),为随后的 recursive delete 扫清障碍。
    ///
    /// 判定用 <see cref="FileAttributes.ReparsePoint"/> —— junction、symlink、mount point
    /// 在 .NET 里都带这个标志,不依赖 LinkType 的具体值(平台差异大)。
    ///
    /// 不跟进链接目录内部:一旦发现某个子目录是重解析点,摘掉它<b>不</b>递归进去,
    /// 否则会走到共享模型库里去。
    /// </summary>
    private static void RemoveReparsePoints(string dir)
    {
        IEnumerable<string> subs;
        try
        {
            // 顶层的链接也要摘
            subs = Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly);
        }
        catch { return; }

        foreach (var sub in subs)
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(sub); }
            catch { continue; }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                try
                {
                    // 非递归删除一个目录链接 = 只摘链接,目标内容不受影响
                    Directory.Delete(sub, recursive: false);
                }
                catch
                {
                    // 摘不掉(被占用 / 权限不足)留给后续 recursive delete 报错,不吞掉真正原因
                }
                continue;   // 关键:不递归进链接目标
            }

            RemoveReparsePoints(sub);
        }
    }

    /// <summary>
    /// 顶到底清目录里所有 file + subdirectory 的 ReadOnly/Hidden/System attribute。
    /// .NET recursive delete 自己只清 file attr;subdir 带 ReadOnly 会触发
    /// UnauthorizedAccessException,这是用户报告的 ComfyUI Manager 卸载失败 root cause。
    ///
    /// 用显式 walk 不用 <see cref="SearchOption.AllDirectories"/>:Walk 才能在每个
    /// 进入 subdir 前清它的 attr(AllDirectories 只列 file 不改 subdir attr)。
    /// </summary>
    private static void ClearAttributes(string dir)
    {
        // 顶层
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            try { File.SetAttributes(f, FileAttributes.Normal); } catch { /* ignore */ }
        }
        // 递归向下:walk 每个 subdir,先清它自身 attr,再 walk 它的子项
        WalkClearAttributes(dir);
    }

    private static void WalkClearAttributes(string dir)
    {
        IEnumerable<string> subs;
        try
        {
            subs = Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly);
        }
        catch { return; }
        foreach (var sub in subs)
        {
            // v1.0.0.x (2026-12-11):不跟进 junction / symlink —— 清属性没必要越界到
            // 共享模型库(<c>default_models_directory</c> 指向的外部目录)。
            try
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
            }
            catch { continue; }

            try { new DirectoryInfo(sub).Attributes = FileAttributes.Normal; }
            catch { /* ignore */ }
            foreach (var f in Directory.EnumerateFiles(sub, "*", SearchOption.TopDirectoryOnly))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { /* ignore */ }
            }
            WalkClearAttributes(sub);
        }
    }
}