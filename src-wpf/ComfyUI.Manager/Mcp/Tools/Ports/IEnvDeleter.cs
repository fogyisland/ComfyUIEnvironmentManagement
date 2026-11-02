using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Models;
using Environment = ComfyUI.Manager.Models.Environment;

namespace ComfyUI.Manager.Mcp.Tools.Ports;

/// <summary>
/// v1.0.0.x (2026-11-02) T9:<b>环境删除端口</b>(Ruling 17 / 88)。
///
/// <para><b>为什么需要端口</b>:<see cref="Services.EnvDeleterService"/> 是
/// <c>public sealed class</c> 且 <c>DeleteAsync</c> 非 <c>virtual</c>
/// ⇒ Moq / NSubstitute 都替身不了。
/// 而 <c>env_delete</c> 是<b>不可逆</b>操作(删目录)⇒ 测试绝不能真跑一个
/// 真的 <c>Directory.Delete</c>。
/// ⇒ 生产类<b>一行不改</b>,在外面包一层窄接口 + 薄适配器,测试里用手写 fake。</para>
///
/// <para><b>接口只声明 tool 用得到的东西</b> —— 删除过程中的「自动停服」
/// (服务层看到 <c>env.Status == "running"</c> 会先 <c>StopEnvAsync</c>)
/// 是服务层的职责,不在端口上暴露。</para>
///
/// <para><b>⚠️ 异常约定(Ruling 41)</b>:实现方<b>不得</b>转换 mapper 已有分支的异常
/// (目前是 <c>EnvDeleterService.DeleteException</c>),必须<b>原样上抛</b>,
/// 由 <see cref="Mcp.McpErrorMapper"/> 统一映射。
/// 只有 mapper <b>没有</b>专门分支的异常,才由实现方包成
/// <see cref="Mcp.McpToolException"/> 带业务上下文上抛。</para>
/// </summary>
public interface IEnvDeleter
{
    /// <summary>
    /// 删除一个环境 —— 删根目录 + 删 SQLite 行。
    /// </summary>
    /// <param name="env">要删除的环境(由调用方先从仓库取出并校验过)。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="ComfyUI.Manager.Services.EnvDeleterService.DeleteException">
    /// 删除失败(目录删不掉 / SQLite 行清理失败)—— <b>原样上抛</b>,
    /// 由 <see cref="Mcp.McpErrorMapper"/> 映射。
    /// </exception>
    /// <exception cref="ComfyUI.Manager.Mcp.McpToolException">
    /// mapper 没有专门分支、且实现方需要补充业务上下文时抛出。
    /// </exception>
    Task DeleteAsync(Environment env, CancellationToken ct);
}
