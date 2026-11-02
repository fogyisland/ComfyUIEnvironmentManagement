using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using ComfyUI.Manager.Services;

namespace ComfyUI.Manager.Mcp.Tools.Adapters;

/// <summary>
/// v1.0.0.x (2026-11-02) T9:<see cref="BulkUpdateOrchestrator"/> ⇒ <see cref="IBulkUpdater"/>
/// 的<b>薄适配器</b>(Ruling 17 / 88 / 89)。
///
/// <para><b>生产类一行不改</b> —— <c>BulkUpdateOrchestrator</c> 是
/// <c>public sealed class</c> 且 <c>StartAsync</c> 非 <c>virtual</c> ⇒ 替身不了;
/// 本类只做一件事:<b>把 DTO 形状的 job 列表转成服务层的元组列表</b>并转调。</para>
///
/// <para><b>🔴 字符串 → 枚举的映射在这里做</b>(Ruling 89):
/// 对外契约是 <c>targetKind</c> 字段上的<b>小写字符串</b>(comfyui / node …),
/// 服务层要的是
/// <see cref="BulkUpdateTargetKind"/> 枚举 ⇒ 转换点<b>只此一处</b>,
/// 避免每个 tool 各写一份映射表。</para>
/// </summary>
public sealed class BulkUpdateAdapter : IBulkUpdater
{
    private readonly BulkUpdateOrchestrator _orchestrator;

    /// <summary>构造适配器。</summary>
    /// <param name="orchestrator">真实的批量更新编排器(T12 用<b>同一个实例</b>注入)。</param>
    public BulkUpdateAdapter(BulkUpdateOrchestrator orchestrator)
        => _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));

    /// <inheritdoc />
    public Task<BulkUpdateSummary> StartAsync(
        IReadOnlyList<BulkUpdateJob> jobs,
        CancellationToken ct = default,
        IProgress<string>? log = null)
    {
        if (jobs is null)
        {
            throw new ArgumentNullException(nameof(jobs));
        }

        var serviceJobs = jobs
            .Select(job => (
                EnvId: job.EnvId,
                TargetKind: ParseTargetKind(job.TargetKind),
                NodeId: job.NodeId))
            .ToList();

        return _orchestrator.StartAsync(serviceJobs, ct, log);
    }

    /// <summary>
    /// 把对外的小写字符串映射成 <see cref="BulkUpdateTargetKind"/>。
    /// </summary>
    /// <param name="targetKind">
    /// <c>comfyui</c> / <c>comfyui_manager</c> / <c>node</c>(大小写不敏感)。
    /// </param>
    /// <returns>对应的枚举值。</returns>
    /// <exception cref="ArgumentException">取值不在允许列表里。</exception>
    internal static BulkUpdateTargetKind ParseTargetKind(string? targetKind)
    {
        var kind = (targetKind ?? string.Empty).Trim().ToLowerInvariant();
        return kind switch
        {
            "comfyui" => BulkUpdateTargetKind.ComfyUi,
            "comfyui_manager" => BulkUpdateTargetKind.ComfyUiManager,
            "node" => BulkUpdateTargetKind.Node,
            _ => throw new ArgumentException(
                $"target_kind 取值非法 —— 只允许 comfyui / comfyui_manager / node,当前值:'{targetKind}'",
                nameof(targetKind)),
        };
    }
}
