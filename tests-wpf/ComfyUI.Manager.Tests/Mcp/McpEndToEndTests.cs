using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-03) T13:<b>端到端集成测试</b>。
///
/// <para><b>它证明什么</b>:真 host(<see cref="McpServerHost"/>,内含真的 Kestrel)
/// + 真 SDK 客户端(<see cref="McpClient"/> + <c>HttpClientTransport</c>)之间
/// 的**完整链路**是通的 —— 握手、鉴权、Streamable HTTP transport、
/// tool 注册、JSON schema 生成、<c>ListTools</c> 响应解析,全部走真的 HTTP 往返。</para>
///
/// <para><b>它刻意不做什么</b>(notes §2.1.4 的裁决):
/// <list type="bullet">
/// <item><description><b>不构造整套假服务图</b>。真调 <c>env_list</c> /
/// <c>dashboard_snapshot</c> 之类需要注册 <c>IEnvironmentRepository</c> /
/// <c>IDashboardService</c> / <c>AppLogger</c> … 一大票假服务 ——
/// 成本高,且与 T4-T10 的单测高度重复。</description></item>
/// <item><description><b>不碰数据库</b>。本文件全程零 DI 依赖、零 <c>state.db</c> 访问
/// ⇒ 不受 SQLite 锁影响,快且稳。</description></item>
/// </list></para>
///
/// <para><b>为什么只 <c>ListToolsAsync()</c> 就够</b>(notes §2.1.4):
/// <c>McpToolFactory.CreateInstance</c> 的 <c>createTargetFunc</c> 是
/// <c>ctx =&gt; ActivatorUtilities.CreateInstance&lt;TTool&gt;(ctx.Services)</c>
/// ⇒ <b>tool 实例是「被调用时」才从 DI 解析的</b>,不是注册时。
/// 只列不调 ⇒ 根本不需要注册任何服务 ⇒ 零 DI 依赖成立。</para>
///
/// <para><b>端口</b>:动态选空闲端口(复用 <see cref="McpServerHostTests.StartHostAsync"/>
/// 的探测 + 重试),绝不用固定端口 ⇒ 不受残留进程影响(notes §2.3 / 红线 3)。
/// <b>网络</b>:只连 127.0.0.1,绝不触碰外部网络(红线 4)。
/// <b>清理</b>:全部用 <c>await using</c> ⇒ host 必被释放,Kestrel 不留端口占用(红线 4)。</para>
/// </summary>
public sealed class McpEndToEndTests
{
    /// <summary>
    /// T13 e2e 专用的 bearer token —— <b>假 token</b>,只在本机回环上用。
    /// </summary>
    private const string E2E_TOKEN = "t13-e2e-fake-token";

    /// <summary>
    /// 🔴 核心断言:<b>整份 tool 清单在真 host 上完整可见</b>。
    ///
    /// <para>这走的是完整链路:真 Kestrel 监听 → HTTP POST <c>initialize</c> →
    /// SDK 客户端建连 → <c>tools/list</c> → SSE 响应体 → SDK 反序列化 → 我们的断言。
    /// 任何一环断了(端口没起、鉴权挂、重载绑定错、tool 被静默注册成 0 个)这里都会红。</para>
    ///
    /// <para>⚠️ 断言用<b>表达式</b>而不是写死数字(总数会随追加而漂移):
    /// <c>McpToolRegistry.CreateAll().Count</c> 是同一进程内的唯一真源。</para>
    /// </summary>
    [Fact]
    public async Task EndToEnd_ListTools_ReturnsEntireRegistryToolSet()
    {
        var expected = McpToolRegistry.CreateAll();

        await using var host = await McpServerHostTests.StartHostAsync(
            bearerToken: E2E_TOKEN,
            tools: expected);

        await using var connection = await McpServerHostTests.ConnectAsync(host.BaseUrl, E2E_TOKEN);
        var client = connection.Client;

        var listed = await client.ListToolsAsync();

        Assert.Equal(expected.Count, listed.Count);

        // 名字集合必须**完全一致**(不多不少)—— 比数量更严,能抓出「多注册了一个」。
        var expectedNames = expected.Select(t => t.ProtocolTool.Name).OrderBy(n => n, StringComparer.Ordinal);
        var listedNames = listed.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal);

        Assert.Equal(expectedNames, listedNames);
    }

    /// <summary>
    /// 🔴 抓「绕过 registry,自己只 new 了业务 tool」的回归。
    ///
    /// <para>T12 装配走 <c>McpToolRegistry.CreateAll()</c>,它<b>内含</b>两个健康探针
    /// (<c>mcp_ping</c> / <c>mcp_server_info</c>)—— 少了它们,AI 连上后
    /// 「server 还活着吗」就没法自检(见 <see cref="McpToolRegistry"/> 的类注释)。</para>
    ///
    /// <para>同时断言几个<b>跨层</b>代表 tool 都在 —— 只读层(<c>env_list</c>)、
    /// 状态层(<c>dashboard_snapshot</c>)、写层(<c>settings_set</c>)、
    /// 破坏性层(<c>env_delete</c>,需 confirmToken)。</para>
    /// </summary>
    [Fact]
    public async Task EndToEnd_ListTools_ContainsProbesAndRepresentativeBusinessTools()
    {
        await using var host = await McpServerHostTests.StartHostAsync(
            bearerToken: E2E_TOKEN,
            tools: McpToolRegistry.CreateAll());

        await using var connection = await McpServerHostTests.ConnectAsync(host.BaseUrl, E2E_TOKEN);
        var client = connection.Client;

        var listed = await client.ListToolsAsync();

        // 健康探针(registry 必须带上,否则 T12 装配完就少了存活探针)。
        Assert.Contains(listed, t => t.Name == HealthTools.PingToolName);
        Assert.Contains(listed, t => t.Name == HealthTools.ServerInfoToolName);

        // 业务 tool 的代表 —— 用各 tool 类自己的常量,避免抄字面量漂移。
        Assert.Contains(listed, t => t.Name == EnvTools.EnvListToolName);
        Assert.Contains(listed, t => t.Name == SystemTools.DashboardSnapshotToolName);
        Assert.Contains(listed, t => t.Name == SettingsTools.SettingsGetToolName);
        Assert.Contains(listed, t => t.Name == SettingsTools.SettingsSetToolName);
        Assert.Contains(listed, t => t.Name == DestructiveTools.EnvDeleteToolName);
    }

    /// <summary>
    /// 🔴 破坏性 tool 必须<b>成对</b>出现(execute 与它的 preview)。
    ///
    /// <para>Ruling 86:只注册 execute 会让 AI 拿到「必须带 confirmToken」的要求
    /// 却<b>无处拿票</b> ⇒ 破坏性操作永远执行不了。这是纯静默失败 ——
    /// 不抛异常,AI 侧只表现为「怎么传参都报错」。</para>
    ///
    /// <para>⇒ 这条断言是端到端层面的:它在<b>真 host</b> 上验证注册结果,
    /// 而不是只验证 registry 内部 —— 防止 <c>WithTools</c> 重载把某一批悄悄丢掉。</para>
    /// </summary>
    [Fact]
    public async Task EndToEnd_ListTools_DestructiveToolsAppearInPreviewAndExecutePairs()
    {
        await using var host = await McpServerHostTests.StartHostAsync(
            bearerToken: E2E_TOKEN,
            tools: McpToolRegistry.CreateAll());

        await using var connection = await McpServerHostTests.ConnectAsync(host.BaseUrl, E2E_TOKEN);
        var client = connection.Client;

        var listed = await client.ListToolsAsync();
        var names = listed.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        (string Preview, string Execute)[] pairs =
        {
            (DestructiveTools.EnvDeletePreviewToolName, DestructiveTools.EnvDeleteToolName),
            (DestructiveTools.NodeUninstallPreviewToolName, DestructiveTools.NodeUninstallToolName),
            (DestructiveTools.BulkUpdatePreviewToolName, DestructiveTools.BulkUpdateToolName),
            (DestructiveTools.NodeRollbackPreviewToolName, NodeLifecycleTools.NodeRollbackToolName),
        };

        foreach (var (preview, execute) in pairs)
        {
            Assert.Contains(preview, names);
            Assert.Contains(execute, names);
        }
    }

    /// <summary>
    /// 🔴 每个 tool 在真 host 上都必须:<b>description 非空</b>且<b>schema 合法</b>。
    ///
    /// <para>description 空 ⇒ AI 判断不了何时调用(Ruling 7,功能性缺陷)。</para>
    /// <para>schema 缺失 <c>properties</c> 节点 ⇒ SDK 没生成出参数契约 ——
    /// 对无参 tool 也应该有 <c>properties: {}</c>。</para>
    /// <para>schema 里出现 <c>$ref</c> / <c>$defs</c> ⇒ 复杂对象(可能是服务对象)
    /// 被暴露给了 AI(Ruling 2)。</para>
    /// </summary>
    [Fact]
    public async Task EndToEnd_ListTools_EveryToolHasDescriptionAndWellFormedSchema()
    {
        await using var host = await McpServerHostTests.StartHostAsync(
            bearerToken: E2E_TOKEN,
            tools: McpToolRegistry.CreateAll());

        await using var connection = await McpServerHostTests.ConnectAsync(host.BaseUrl, E2E_TOKEN);
        var client = connection.Client;

        var listed = await client.ListToolsAsync();

        Assert.NotEmpty(listed);

        foreach (var tool in listed)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description),
                $"tool '{tool.Name}' 的 description 为空 —— AI 无法判断何时调用它");

            var schema = tool.JsonSchema;
            Assert.True(schema.ValueKind == System.Text.Json.JsonValueKind.Object,
                $"tool '{tool.Name}' 的 schema 不是 JSON 对象");
            Assert.True(schema.TryGetProperty("properties", out _),
                $"tool '{tool.Name}' 的 schema 缺少 properties 节点");

            Assert.False(schema.TryGetProperty("$ref", out _),
                $"tool '{tool.Name}' 的 schema 出现了 $ref —— 疑似泄漏了复杂对象定义");
            Assert.False(schema.TryGetProperty("$defs", out _),
                $"tool '{tool.Name}' 的 schema 出现了 $defs —— 疑似泄漏了复杂对象定义");
        }
    }

    /// <summary>
    /// 🔴 端到端验证<b>鉴权</b>:错 token 必须被拒。
    ///
    /// <para>这条走的是真 HTTP(不是 SDK 客户端的建连异常路径)——
    /// 因为它同时验证了「服务端中间件真的读了 <c>Authorization</c> 头」这件事,
    /// 而不只是客户端行为。</para>
    ///
    /// <para>⚠️ Streamable HTTP 要求客户端声明可接受 SSE —— 否则先吃 406,
    /// 根本测不到鉴权(与 <see cref="McpServerHostTests"/> 的同名用例同一道理)。</para>
    /// </summary>
    [Fact]
    public async Task EndToEnd_WrongBearerToken_IsRejectedWith401()
    {
        await using var host = await McpServerHostTests.StartHostAsync(bearerToken: E2E_TOKEN);

        using var http = new System.Net.Http.HttpClient();
        var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, host.BaseUrl)
        {
            Content = new System.Net.Http.StringContent(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
                System.Text.Encoding.UTF8,
                "application/json"),
        };

        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer wrong-token");

        var response = await http.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>
    /// 🔴 端到端验证<b>成功路径</b>:带对 token 时,<c>initialize</c> 必须返回 200。
    ///
    /// <para>这是「层 1」里最朴素也最关键的一条:证明<b>带鉴权的 initialize 握手</b>
    /// 在真 host 上成立 —— 它是所有 tool 调用的前置。</para>
    ///
    /// <para>⚠️ <c>params</c> 必须是<b>完整</b>的 initialize 参数
    /// (<c>protocolVersion</c> / <c>capabilities</c> / <c>clientInfo</c>)——
    /// 空 <c>{}</c> 会让服务端在反序列化后处理阶段抛异常 ⇒ 返回 <b>500</b>。
    /// 这不是本应用的缺陷(SDK 服务端要求合法 initialize 参数),
    /// 但它是一条值得钉住的契约:<b>握手必须带齐三个字段</b>。</para>
    /// </summary>
    [Fact]
    public async Task EndToEnd_ValidBearerToken_InitializeSucceeds()
    {
        await using var host = await McpServerHostTests.StartHostAsync(bearerToken: E2E_TOKEN);

        using var http = new System.Net.Http.HttpClient();
        var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, host.BaseUrl)
        {
            Content = new System.Net.Http.StringContent(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{" +
                "\"protocolVersion\":\"2025-06-18\"," +
                "\"capabilities\":{}," +
                "\"clientInfo\":{\"name\":\"t13-e2e\",\"version\":\"1.0.0\"}}}",

                System.Text.Encoding.UTF8,
                "application/json"),
        };

        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {E2E_TOKEN}");

        var response = await http.SendAsync(request);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// 🔴 端到端验证<b>真调用</b>存活探针 —— 证明 tool 真的能被调起来并返回结果。
    ///
    /// <para><c>mcp_ping</c> 是<b>静态</b> tool(无 DI 依赖)⇒ 在「零 DI 依赖」的 e2e 里
    /// 依然可调 ⇒ 用它把「注册 → 调用 → 结果返回」这一段也端到端打通。</para>
    ///
    /// <para>⚠️ 只调 ping / server_info 这类<b>零依赖</b> tool ——
    /// 真调 <c>env_list</c> 之类需要注册业务服务,已由 notes §2.1.4 明确排除(层 2)。</para>
    /// </summary>
    [Fact]
    public async Task EndToEnd_CallTool_Ping_ReturnsPong()
    {
        await using var host = await McpServerHostTests.StartHostAsync(
            bearerToken: E2E_TOKEN,
            tools: McpToolRegistry.CreateAll());

        await using var connection = await McpServerHostTests.ConnectAsync(host.BaseUrl, E2E_TOKEN);
        var client = connection.Client;

        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = HealthTools.PingToolName,
            Arguments = new Dictionary<string, System.Text.Json.JsonElement>(),
        });

        var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        Assert.Equal("pong", text);
    }
}
