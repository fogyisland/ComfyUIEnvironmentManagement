using System.Collections.Generic;
using System.Linq;

namespace ComfyUI.Manager.Models;

/// <summary>v1.0.0 T51:Dialog 选 kind 子目录的展示单元。
/// Subfolder 来自 <see cref="ModelKindExtensions.ToComfyUiSubfolder"/>。
/// DisplayName = "FriendlyName (subfolder)",例如 "Stable-Diffusion (checkpoints)"。
/// Diffusers 排除 — ComfyUI 不直接对应单 subfolder。
/// Other 包含在 <see cref="BuildAll"/> 内 — Dialog 让用户选 Other 后自己改 Subfolder TextBox,默认 "other"。</summary>
public sealed class ModelKindOption
{
    public ModelKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    public string Subfolder { get; init; } = "";

    /// <summary>7 个 kind 全集 + Other(顺序稳定)— 给 Dialog RadioButton group 用。
    /// Diffusers 排除 — ComfyUI 不直接对应单 subfolder。
    /// v1.0.0.x (2026-09-22) T52 v5 task 2:追加 Other (ModelKind.Unknown) — Dialog 让用户选 Other 后
    /// 自己改 Subfolder TextBox,默认 "other"。</summary>
    public static IReadOnlyList<ModelKindOption> BuildAll() => new[]
    {
        ModelKind.Checkpoint,
        ModelKind.LORA,
        ModelKind.VAE,
        ModelKind.Controlnet,
        ModelKind.TextualInversion,
        ModelKind.Upscaler,
        ModelKind.Hypernetwork,
    }.Select(k => new ModelKindOption
    {
        Kind = k,
        Subfolder = k.ToComfyUiSubfolder(),
        DisplayName = $"{FriendlyName(k)} ({k.ToComfyUiSubfolder()})",
    })
    .Concat(new[]
    {
        new ModelKindOption { Kind = ModelKind.Unknown, DisplayName = "Other", Subfolder = "other" },
    })
    .ToList();

    private static string FriendlyName(ModelKind k) => k switch
    {
        ModelKind.Checkpoint => "Stable-Diffusion",
        ModelKind.LORA => "LoRA",
        ModelKind.VAE => "VAE",
        ModelKind.Controlnet => "ControlNet",
        ModelKind.TextualInversion => "Embedding",
        ModelKind.Upscaler => "Upscaler",
        ModelKind.Hypernetwork => "Hypernetwork",
        _ => k.ToString(),
    };
}