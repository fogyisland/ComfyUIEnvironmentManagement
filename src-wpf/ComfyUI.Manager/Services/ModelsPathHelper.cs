using System;
using System.IO;
using System.Linq;

namespace ComfyUI.Manager.Services;

/// <summary>v1.0.0.x (2026-09-22) T52 v5:Dialog preview 与 QueueService Enqueue 共用
/// 路径模板,避免用户改 subfolder 后实际下载位置跟 preview 不一致。
/// 模板:&lt;modelsDir&gt;/&lt;subfolder&gt;/&lt;fileName&gt;</summary>
public static class ModelsPathHelper
{
    public static string BuildTargetPath(string modelsDir, string subfolder, string fileName)
    {
        if (string.IsNullOrEmpty(modelsDir))
            throw new ArgumentException("modelsDir 不能为空", nameof(modelsDir));
        if (string.IsNullOrEmpty(subfolder))
            throw new ArgumentException("subfolder 不能为空", nameof(subfolder));
        if (string.IsNullOrEmpty(fileName))
            throw new ArgumentException("fileName 不能为空", nameof(fileName));
        return Path.Combine(modelsDir, subfolder, fileName);
    }

    /// <summary>3 元组文件名默认:{Sanitize(Title)}-{VersionName}.safetensors</summary>
    public static string DefaultFileName(string modelTitle, string versionName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleanTitle = new string(modelTitle.Where(c => !invalid.Contains(c)).ToArray())
            .Replace(' ', '_');
        var cleanVersion = new string(versionName.Where(c => !invalid.Contains(c)).ToArray())
            .Replace(' ', '_');
        return $"{cleanTitle}-{cleanVersion}.safetensors";
    }
}
