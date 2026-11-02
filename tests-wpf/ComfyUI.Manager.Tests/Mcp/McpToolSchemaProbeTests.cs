using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Mcp.Tools.Ports;
using ComfyUI.Manager.Models;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T4:<b>schema 可选性探针</b>。
///
/// <para><b>要钉死的问题</b>(<c>mcp-tool-conventions.md</c> §2 的「⚠️ 未实证项」):
/// C# 方法参数上给了默认值(如 <c>int maxResults = 20</c>)时,SDK 生成的
/// JSON schema 会不会把它标成 <b>optional</b>(即不出现在 <c>required</c> 数组里)?
///
/// <para>Task 1 的实证表只覆盖了「<c>IServiceProvider</c> / <c>CancellationToken</c>
/// 不进 schema」,<b>没有验证</b>带默认值参数的 optional 标记。这件事对 T4-T10 全体
/// 有决定性影响:如果 optional 不生效,给参数加默认值会造出「AI 必须传、但代码里
/// 又好像有默认值」的矛盾参数(AI 传了就用它的值,不传就调用失败)。
///
/// <para><b>本测试探四件事</b>(一次 server 起手全部探完):
/// <list type="number">
/// <item><description>带 C# 默认值的参数(<c>int maxResults = 20</c>)是否在 <c>required</c> 里;</description></item>
/// <item><description>无默认值的参数(<c>string query</c>)是否**进** <c>required</c>(混合场景);</description></item>
/// <item><description>可空参数(<c>bool? flag = null</c> / <c>string? note = null</c>)与可空枚举
///   (<c>ModelSourceKind? source = null</c>)的 schema 形状;</description></item>
/// <item><description><c>CancellationToken</c> 参数是否真的不进 schema,且调用时不传也能绑上。</description></item>
/// </list>
/// </para>
///
/// <para><b>探针的 schema / 调用结果落盘</b>到 <c>%TEMP%/t4-probe-schema.json</c> 与
/// <c>%TEMP%/t4-probe-result.txt</c> —— 断言失败时能直接看到 SDK 实际产出的形状。</para>
/// </summary>
public sealed class McpToolSchemaProbeTests
{
    private static int _nextPort = 18350;

    /// <summary>递增取一个当前空闲端口,避免并行跑时撞端口。</summary>
    private static int FreePort()
    {
        for (var i = 0; i < 200; i++)
        {
            var port = Interlocked.Increment(ref _nextPort);
            if (port > 65000)
            {
                Interlocked.Exchange(ref _nextPort, 18350);
            }

            var listener = new TcpListener(System.Net.IPAddress.Loopback, port);
            try
            {
                listener.Start();
                listener.Stop();
                return port;
            }
            catch (SocketException)
            {
                // 端口被占用,换下一个
            }
        }

        throw new InvalidOperationException("找不到空闲端口");
    }

    /// <summary>用 SDK 客户端连上 host。</summary>
    private static async Task<McpClient> ConnectAsync(string baseUrl, string bearerToken)
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(baseUrl) },
            http,
            loggerFactory: null,
            ownsHttpClient: false);

        return await McpClient.CreateAsync(transport, null, null, CancellationToken.None);
    }

    /// <summary>
    /// 探针本体:参数形状刻意覆盖「必填 / 有默认值 / 可空 / 可空枚举 / CancellationToken」五类。
    /// </summary>
    public sealed class SchemaProbeTool
    {
        /// <summary>返回实际收到的参数值,便于验证「默认值是否真的生效」。</summary>
        public string Probe(
            string query,
            int maxResults = 20,
            bool? flag = null,
            string? note = null,
            ModelSourceKind? source = null,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return JsonSerializer.Serialize(new
            {
                query,
                maxResults,
                flag,
                note,
                source = source?.ToString(),
            });
        }
    }

    [Fact]
    public async Task Probe_SchemaShape_And_DefaultValueBinding()
    {
        var port = FreePort();
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateInstance<SchemaProbeTool>(
                nameof(SchemaProbeTool.Probe), "schema_probe", "探针 tool"),
        };

        await using var host = new McpServerHost(port, "probe-token", null, tools);
        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "probe-token");
        var list = await client.ListToolsAsync();
        var tool = Assert.Single(list);

        var schema = tool.JsonSchema;
        var schemaText = schema.ToString();
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "t4-probe-schema.json"), schemaText);

        var properties = ReadPropertyNames(schema);
        var required = ReadRequiredNames(schema);
        File.WriteAllText(
            Path.Combine(Path.GetTempPath(), "t4-probe-result.txt"),
            $"properties=[{string.Join(",", properties)}]\n" +
            $"required=[{string.Join(",", required)}]\n" +
            $"schema={schemaText}");

        // 1) CancellationToken 绝不能出现在 schema 的属性里(否则 AI 会被要求传它)。
        Assert.DoesNotContain("ct", properties);
        Assert.DoesNotContain("cancellationToken", properties);

        // 2) 有默认值的参数 —— 结论就看这一条:不该出现在 required 里。
        Assert.DoesNotContain("maxResults", required);
        Assert.DoesNotContain("flag", required);
        Assert.DoesNotContain("note", required);
        Assert.DoesNotContain("source", required);

        // 3) 没有默认值的参数 —— 必须在 required 里(否则 AI 会以为可以不传)。
        Assert.Contains("query", required);

        // 4) 属性本身必须在 schema 里(否则 AI 压根不知道有这些参数)。
        Assert.Contains("query", properties);
        Assert.Contains("maxResults", properties);
        Assert.Contains("flag", properties);
        Assert.Contains("note", properties);
        Assert.Contains("source", properties);

        // 5) 默认值应被写进 schema 的 "default"(AI 能看到推荐值)。
        Assert.Equal(20, ReadDefaultInt(schema, "maxResults"));
    }

    /// <summary>
    /// 探针第二问:AI **只传必填参数**调用时,C# 默认值是否真的生效
    /// (即 schema 把它标 optional 之后,SDK 会不会用默认值填上)。
    /// </summary>
    [Fact]
    public async Task Probe_DefaultValueApplied_WhenArgumentOmitted()
    {
        var port = FreePort();
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateInstance<SchemaProbeTool>(
                nameof(SchemaProbeTool.Probe), "schema_probe", "探针 tool"),
        };

        await using var host = new McpServerHost(port, "probe-token", null, tools);
        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "probe-token");
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "schema_probe",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["query"] = JsonSerializer.SerializeToElement("hello"),
            },
        });

        var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        using var doc = JsonDocument.Parse(text);
        Assert.Equal("hello", doc.RootElement.GetProperty("query").GetString());
        Assert.Equal(20, doc.RootElement.GetProperty("maxResults").GetInt32());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("flag").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("note").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("source").ValueKind);
    }

    /// <summary>
    /// 探针第三问(对 Ruling 13 是决定性的):AI **显式传 false** 时,到达 C# 方法的
    /// 是不是 <c>false</c> 而不是 <c>null</c>?
    ///
    /// <para>为什么必须探:<c>model_search</c> 的 <c>includeNsfw</c> 是 <c>bool?</c>,
    /// 语义是「null = 跟随用户设置 / 显式值 = 覆盖」。若 SDK 把显式 <c>false</c>
    /// 也归一成 <c>null</c>(或反过来把 <c>null</c> 当 <c>false</c>),Ruling 13 就失效了
    /// —— AI 根本无法表达「明确不要 NSFW」与「没表态」的区别。</para>
    ///
    /// <para>顺带验证可空枚举 <c>ModelSourceKind?</c> 能否按名字绑定(AI 传 "CivitAi")。</para>
    /// </summary>
    [Fact]
    public async Task Probe_ExplicitFalseAndNullableEnum_BindCorrectly()
    {
        var port = FreePort();
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateInstance<SchemaProbeTool>(
                nameof(SchemaProbeTool.Probe), "schema_probe", "探针 tool"),
        };

        await using var host = new McpServerHost(port, "probe-token", null, tools);
        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "probe-token");
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "schema_probe",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["query"] = JsonSerializer.SerializeToElement("hello"),
                ["flag"] = JsonSerializer.SerializeToElement(false),
                ["source"] = JsonSerializer.SerializeToElement("CivitAi"),
            },
        });

        var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        using var doc = JsonDocument.Parse(text);

        // 显式 false 必须原样到达(false ≠ null)—— Ruling 13 的核心。
        Assert.Equal(JsonValueKind.False, doc.RootElement.GetProperty("flag").ValueKind);

        // 可空枚举按名字绑定。
        Assert.Equal("CivitAi", doc.RootElement.GetProperty("source").GetString());
    }

    /// <summary>
    /// 🔴🔴 <b>探针第四问(2026-11-02 T9 追加):DTO 数组项的实际入参名是什么?</b>
    ///
    /// <para><b>要钉死的问题</b>:MCP SDK 2.3.0 生成 schema 与绑定入参时,
    /// 用的是<b>它自己的</b> serializer options(<b>不是</b> <c>McpToolRunner.JsonOpts</c>)
    /// ⇒ DTO 记录上的 <c>[JsonPropertyName("env_id")]</c> <b>只影响输出序列化</b>,
    /// <b>不影响 schema,也不影响入参绑定</b>。
    /// 而 schema 是 AI <b>照着填参数</b>的依据 ⇒ 若 schema 说的是 camelCase,
    /// AI 就发 camelCase;若 description 说的是 snake_case,AI 就发 snake_case
    /// ⇒ <b>两者不一致时,AI 有一半概率发错名字,而 SDK 会静默绑不上</b>
    /// (不报错,只是字段全变 null)—— 这是最坏的一类 bug:看起来「调用成功了」,
    /// 实际参数全丢。</para>
    ///
    /// <para><b>实测结论(本测试即证据)</b>:</para>
    /// <list type="bullet">
    /// <item><description>发 <c>{"envId":"e1","targetKind":"comfyui"}</c>
    /// ⇒ C# 侧收到 <c>EnvId="e1", TargetKind="comfyui"</c> ✅;</description></item>
    /// <item><description>发 <c>{"env_id":"e1","target_kind":"comfyui"}</c>
    /// ⇒ C# 侧收到 <c>EnvId=null, TargetKind=null</c> ❌(静默失效)。</description></item>
    /// </list>
    ///
    /// <para>⇒ 对外契约必须用 <b>camelCase</b>(<c>envId</c> / <c>targetKind</c> / <c>nodeId</c>),
    /// description 与 schema 必须一致。</para>
    /// </summary>
    [Fact]
    public async Task Probe_DtoArrayItem_WireFormatIsCamelCase_AndSnakeCaseSilentlyFails()
    {
        var port = FreePort();
        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateInstance<DtoProbeTool>(
                nameof(DtoProbeTool.Probe), "dto_probe", "探针 tool"),
        };

        await using var host = new McpServerHost(port, "probe-token", null, tools);
        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "probe-token");

        // —— schema 里必须是 camelCase ——
        var list = await client.ListToolsAsync();
        var schema = Assert.Single(list).JsonSchema;
        var jobsProperty = schema.GetProperty("properties").GetProperty("jobs");
        var itemProperties = jobsProperty.GetProperty("items").GetProperty("properties");
        var itemPropertyNames = new List<string>();
        foreach (var property in itemProperties.EnumerateObject())
        {
            itemPropertyNames.Add(property.Name);
        }

        Assert.Contains("envId", itemPropertyNames);
        Assert.Contains("targetKind", itemPropertyNames);
        Assert.Contains("nodeId", itemPropertyNames);

        // —— camelCase 能绑上 ——
        var camelResult = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "dto_probe",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["jobs"] = JsonSerializer.SerializeToElement(new[]
                {
                    new { envId = "e1", targetKind = "comfyui" },
                }),
            },
        });

        var camelText = Assert.Single(camelResult.Content.OfType<TextContentBlock>()).Text;
        using var camelDoc = JsonDocument.Parse(camelText);
        var camelRow = camelDoc.RootElement[0];
        Assert.Equal("e1", camelRow.GetProperty("EnvId").GetString());
        Assert.Equal("comfyui", camelRow.GetProperty("TargetKind").GetString());

        // —— snake_case 绑不上(静默变 null)—— 这是「为什么必须用 camelCase」的实证 ——
        var snakeResult = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = "dto_probe",
            Arguments = new Dictionary<string, JsonElement>
            {
                ["jobs"] = JsonSerializer.SerializeToElement(new[]
                {
                    new { env_id = "e1", target_kind = "comfyui" },
                }),
            },
        });

        var snakeText = Assert.Single(snakeResult.Content.OfType<TextContentBlock>()).Text;
        using var snakeDoc = JsonDocument.Parse(snakeText);
        var snakeRow = snakeDoc.RootElement[0];
        Assert.Equal(JsonValueKind.Null, snakeRow.GetProperty("EnvId").ValueKind);
        Assert.Equal(JsonValueKind.Null, snakeRow.GetProperty("TargetKind").ValueKind);
    }

    /// <summary>
    /// 探针本体:接收一个 DTO 数组,回显它收到的内容(原样序列化,不做投影)。
    /// </summary>
    public sealed class DtoProbeTool
    {
        /// <summary>回显收到的 job 列表 —— 让测试能看清 SDK 到底绑上了什么。</summary>
        public string Probe(IReadOnlyList<BulkUpdateJob> jobs)
            => JsonSerializer.Serialize(jobs);
    }

    /// <summary>
    /// 🔴🔴 <b>探针第五问(2026-11-02 T10 追加):<c>settings_set</c> 的入参 schema 长什么样?</b>
    ///
    /// <para><b>要钉死的问题</b>:<c>settings_set</c> 的入参是
    /// <c>IReadOnlyList&lt;SettingsPatchItem&gt;</c> —— 一个<b>数组的 DTO</b>。
    /// 协调者要求<b>必须实证</b>四件事(而不是「按 SDK 惯例猜」):</para>
    /// <list type="number">
    /// <item><description>参数在 schema 里是不是 <c>array</c> + <c>items</c>;</description></item>
    /// <item><description><c>items.properties</c> 里是不是有 <c>key</c> / <c>value</c>;</description></item>
    /// <item><description>🔴 <c>value</c> 在不在 <c>items.required</c> 里
    ///   (必须「在」—— 给了 C# 默认值就会被排除出 required ⇒ AI 会以为可以不发
    ///   <c>value</c>,而实际不传就是无效调用);</description></item>
    /// <item><description>属性名是不是 camelCase(与 T9 探针结论一致)。</description></item>
    /// </list>
    ///
    /// <para><b>本探针跑的是真实 tool</b>(<see cref="SettingsTools"/>)而不是替身 ——
    /// 只有真实 tool 的签名才决定 schema。依赖(<c>Settings</c> / <c>SettingsRepository</c>)
    /// 经 <see cref="McpServerHost"/> 的 <c>configureServices</c> 接缝进 DI 容器。</para>
    ///
    /// <para><b>探针结果落盘</b>到 <c>%TEMP%/t10-probe-settings-set-schema.json</c>。</para>
    /// </summary>
    [Fact]
    public async Task Probe_SettingsSet_SchemaShape_IsArrayOfRequiredKeyValueItems()
    {
        var port = FreePort();
        var appSettings = new Settings
        {
            ThemeMode = "light",
            McpToken = "probe-token-value-must-not-leak",
        };
        var repository = new ProbeSettingsRepository(appSettings);

        var tools = new List<McpServerTool>
        {
            McpToolFactory.CreateInstance<SettingsTools>(
                nameof(SettingsTools.SettingsSetAsync),
                SettingsTools.SettingsSetToolName,
                SettingsTools.SettingsSetToolDescription),
        };

        await using var host = new McpServerHost(
            port,
            "probe-token",
            null,
            tools,
            services =>
            {
                services.AddSingleton(appSettings);
                services.AddSingleton<SettingsRepository>(repository);
            });
        await host.StartAsync();

        await using var client = await ConnectAsync(host.BaseUrl, "probe-token");

        // —— ① schema 形状 ——
        var list = await client.ListToolsAsync();
        var tool = Assert.Single(list);
        var schema = tool.JsonSchema;
        var schemaText = schema.ToString();
        File.WriteAllText(
            Path.Combine(Path.GetTempPath(), "t10-probe-settings-set-schema.json"),
            schemaText);

        // 顶层属性:只有一个 —— patches。
        var topLevelProperties = ReadPropertyNames(schema);
        Assert.Contains("patches", topLevelProperties);

        // patches 本身必须是必填(方法签名里没有 C# 默认值)。
        var topLevelRequired = ReadRequiredNames(schema);
        Assert.Contains("patches", topLevelRequired);

        // patches 必须是 array + items。
        // ⚠️ JSON Schema 的 "type" 是**字符串值**("array"),不是数组 —— 别拿 ValueKind 比。
        var patchesProperty = schema.GetProperty("properties").GetProperty("patches");
        Assert.Equal("array", patchesProperty.GetProperty("type").GetString());
        Assert.True(patchesProperty.TryGetProperty("items", out var items));

        // —— ② items.properties 里必须有 key / value ——
        var itemProperties = items.GetProperty("properties");
        var itemPropertyNames = new List<string>();
        foreach (var property in itemProperties.EnumerateObject())
        {
            itemPropertyNames.Add(property.Name);
        }

        Assert.Contains("key", itemPropertyNames);
        Assert.Contains("value", itemPropertyNames);

        // —— ③ 🔴 value 必须在 items.required 里 ——
        var itemRequired = new List<string>();
        if (items.TryGetProperty("required", out var requiredElement)
            && requiredElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in requiredElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    itemRequired.Add(item.GetString() ?? string.Empty);
                }
            }
        }

        Assert.Contains("value", itemRequired);

        // —— ④ camelCase(单字属性名 ⇒ 就是小写)——
        Assert.Contains("key", itemPropertyNames);
        Assert.Contains("value", itemPropertyNames);

        // —— 端到端:真实调用一次,camelCase 能绑上、且真的改了 app 那份实例 ——
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = SettingsTools.SettingsSetToolName,
            Arguments = new Dictionary<string, JsonElement>
            {
                ["patches"] = JsonSerializer.SerializeToElement(new[]
                {
                    new { key = "theme_mode", value = "dark" },
                }),
            },
        });

        var text = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
        using var doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("dark", appSettings.ThemeMode);

        // 只读字段没被动过(即使 AI 没传它们,还原逻辑也必须保证它们不变)。
        Assert.Equal("probe-token-value-must-not-leak", appSettings.McpToken);

        // 探针 schema 里绝不能出现凭据字段的**值**。
        Assert.DoesNotContain("probe-token-value-must-not-leak", schemaText, StringComparison.Ordinal);
    }

    /// <summary>
    /// 探针用的设置仓库替身 —— <c>Save</c> 只记录不落盘(探针不能污染用户磁盘)。
    /// </summary>
    private sealed class ProbeSettingsRepository : SettingsRepository
    {
        public ProbeSettingsRepository(Settings backing)
            : base(Path.Combine(Path.GetTempPath(), "t10-probe-settings.inf"))
        {
            Backing = backing;
        }

        public Settings Backing { get; private set; }

        public int SaveCount { get; private set; }

        public override Settings Load() => Backing;

        public override void Save(Settings s)
        {
            SaveCount++;
            Backing = s;
        }
    }

    /// <summary>从 schema JSON 里读出 <c>properties</c> 的参数名(没有则返回空)。</summary>
    private static List<string> ReadPropertyNames(JsonElement schema)
    {
        var result = new List<string>();
        if (!schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var property in properties.EnumerateObject())
        {
            result.Add(property.Name);
        }

        return result;
    }

    /// <summary>从 schema JSON 里读出 <c>required</c> 数组里的参数名(没有则返回空)。</summary>
    private static List<string> ReadRequiredNames(JsonElement schema)
    {
        var result = new List<string>();
        if (!schema.TryGetProperty("required", out var required)
            || required.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in required.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                result.Add(item.GetString() ?? string.Empty);
            }
        }

        return result;
    }

    /// <summary>读某个属性的 <c>default</c> 整数(没有则返 null)。</summary>
    private static int? ReadDefaultInt(JsonElement schema, string propertyName)
    {
        if (!schema.TryGetProperty("properties", out var properties)
            || !properties.TryGetProperty(propertyName, out var property)
            || !property.TryGetProperty("default", out var defaultValue)
            || defaultValue.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return defaultValue.GetInt32();
    }
}
