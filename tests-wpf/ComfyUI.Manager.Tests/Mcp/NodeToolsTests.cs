using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Infrastructure;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using EnvModel = ComfyUI.Manager.Models.Environment;
using ComfyUI.Manager.Services;
using ComfyUI.Manager.Tests.Fakes;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T5:<see cref="NodeTools"/> 的单元测试(L1 只读 —— 节点类)。
///
/// <para><b>网络 / 进程边界</b>:本文件里没有任何一个 tool 会发 HTTP、也不会 spawn git ——
/// <see cref="IEnvironmentRepository"/> / <see cref="INodeRepository"/> 用内存 fake;
/// <see cref="NodeOperations"/> 派生替身覆写 <c>RescanAsync</c>(它的
/// <c>RescanAsync</c> 是 <c>virtual</c>)⇒ 不会真去扫 <c>custom_nodes/</c>、更不会跑 git。</para>
///
/// <para><b>为什么替身仍然要传真 repository</b>:<see cref="NodeOperations"/> 的构造函数吃的是
/// <b>具体</b> repository(不是接口),所以替身也得喂真对象 ⇒ 用
/// <see cref="TestDb"/> 的临时 SQLite 满足构造签名。真实生产里这两个参数本来就来自 DI。</para>
///
/// <para><b>对外契约(Ruling A)</b>:tool 返回的 JSON 字段名一律 snake_case;
/// description 里点名的字段必须真的出现在 JSON 里。</para>
/// </summary>
public sealed class NodeToolsTests : IDisposable
{
    // —— fake 替身 ————————————————————————————————————————————————

    /// <summary>内存版环境仓库 —— 不碰 SQLite,也不碰磁盘。</summary>
    private sealed class FakeEnvironmentRepository : IEnvironmentRepository
    {
        private readonly List<EnvModel> _envs = new();

        public FakeEnvironmentRepository(params EnvModel[] envs)
        {
            _envs.AddRange(envs);
        }

        public List<EnvModel> ListAll() => _envs.ToList();

        public EnvModel? Get(string envId)
            => _envs.FirstOrDefault(env => string.Equals(env.Id, envId, StringComparison.Ordinal));

        public void Upsert(EnvModel env)
        {
            var index = _envs.FindIndex(item => string.Equals(item.Id, env.Id, StringComparison.Ordinal));
            if (index >= 0)
            {
                _envs[index] = env;
                return;
            }

            _envs.Add(env);
        }

        public int? GetMaxPort() => null;

        public int CountByStatus(string status)
            => _envs.Count(env => string.Equals(env.Status, status, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>内存版节点仓库 —— 只需要 ListByEnv。</summary>
    private sealed class FakeNodeRepository : INodeRepository
    {
        private readonly List<ScannedNode> _nodes = new();

        public FakeNodeRepository(params ScannedNode[] nodes)
        {
            _nodes.AddRange(nodes);
        }

        public Task<long> CountAllAsync(CancellationToken ct = default)
            => Task.FromResult((long)_nodes.Count);

        public List<ScannedNode> ListByEnv(string envId)
            => _nodes.Where(node => string.Equals(node.EnvId, envId, StringComparison.Ordinal)).ToList();

        public ScannedNode? Get(string nodeId)
            => _nodes.FirstOrDefault(node => string.Equals(node.Id, nodeId, StringComparison.Ordinal));
    }

    /// <summary>
    /// 假的节点操作服务 —— 覆写 <c>RescanAsync</c> 返回固定结果,
    /// 不扫目录、不跑 git、不写库(测试绝不能碰真实环境)。
    /// </summary>
    private sealed class FakeNodeOperations : NodeOperations
    {
        private readonly List<ScannedNode> _scanned;

        public FakeNodeOperations(IReadOnlyList<ScannedNode> scanned, TestDb db)
            : base(
                new GitRunner("git"),
                new EnvironmentRepository(db.Factory),
                new NodeRepository(db.Factory),
                new Settings(),
                new NodeInstallDiffService(
                    (exe, args, timeout, ct) =>
                        Task.FromResult(new ProcessResult(false, -1, string.Empty, string.Empty))))
        {
            _scanned = scanned.ToList();
        }

        public override Task<IReadOnlyList<ScannedNode>> RescanAsync(
            string envId,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ScannedNode>>(_scanned);
    }

    // —— 测试脚手架 ————————————————————————————————————————————————

    private readonly TestDb _db = new();

    /// <summary>造一个测试用环境。</summary>
    private static EnvModel MakeEnv(string id, string name)
        => new()
        {
            Id = id,
            Name = name,
            Status = "stopped",
            RootPath = $@"D:\envs\{name}",
            CustomNodesPath = $@"D:\envs\{name}\ComfyUI\custom_nodes",
            ComfyuiLayout = "isolated",
            TemplateKind = "ComfyUI",
        };

    /// <summary>造一个测试用节点。</summary>
    private static ScannedNode MakeNode(string envId, string package)
        => new()
        {
            Id = $"{envId}:{package}",
            EnvId = envId,
            Package = package,
            PackagePath = $@"D:\envs\{envId}\ComfyUI\custom_nodes\{package}",
            Version = "1.2.3",
            Author = "someone",
            Status = "enabled",
            Source = "env",
            RepositoryUrl = $"https://example.invalid/{package}",
            LastScannedAt = "2026-11-01 10:00:00",
            ClassMappings = new List<string> { "SampleNode" },
        };

    /// <summary>造一个被测 tool —— 依赖全是 fake,不需要 DI 容器。</summary>
    private NodeTools CreateTool(
        IEnvironmentRepository envRepo,
        INodeRepository nodeRepo,
        IReadOnlyList<ScannedNode>? rescanResult = null)
        => new(envRepo, nodeRepo, new FakeNodeOperations(rescanResult ?? Array.Empty<ScannedNode>(), _db));

    // —— node_list ————————————————————————————————————————————————

    [Fact]
    public async Task NodeListAsync_ReturnsNodeArray()
    {
        var envRepo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var nodeRepo = new FakeNodeRepository(
            MakeNode("env-1", "node-a"),
            MakeNode("env-1", "node-b"),
            MakeNode("env-2", "other-env-node"));
        var tool = CreateTool(envRepo, nodeRepo);

        var json = await tool.NodeListAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("node-a", items[0].GetProperty("package").GetString());
        Assert.Equal("1.2.3", items[0].GetProperty("version").GetString());
        Assert.Equal("SampleNode", items[0].GetProperty("class_mappings")[0].GetString());
    }

    /// <summary>环境存在但一个节点都没有 ⇒ 空数组,<b>不是</b>错误。</summary>
    [Fact]
    public async Task NodeListAsync_NoNodes_ReturnsEmptyArray()
    {
        var envRepo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var tool = CreateTool(envRepo, new FakeNodeRepository());

        var json = await tool.NodeListAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        Assert.Empty(doc.RootElement.EnumerateArray().ToList());
    }

    /// <summary>环境不存在 ⇒ ENV_NOT_FOUND —— 不能当成「这个环境没节点」。</summary>
    [Fact]
    public async Task NodeListAsync_MissingEnvironment_ReturnsEnvNotFoundError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository(), new FakeNodeRepository());

        var json = await tool.NodeListAsync("env-missing");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("ENV_NOT_FOUND", error.GetProperty("code").GetString());
        Assert.Contains("env-missing", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NodeListAsync_BlankEnvId_ReturnsInvalidArgumentError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository(), new FakeNodeRepository());

        var json = await tool.NodeListAsync("   ");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
        Assert.Contains("envId", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    // —— node_rescan ————————————————————————————————————————————————

    [Fact]
    public async Task NodeRescanAsync_ReturnsRescanResult()
    {
        var envRepo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var tool = CreateTool(
            envRepo,
            new FakeNodeRepository(),
            new[] { MakeNode("env-1", "node-a"), MakeNode("env-1", "node-b") });

        var json = await tool.NodeRescanAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("env-1", root.GetProperty("env_id").GetString());
        Assert.Equal(2, root.GetProperty("count").GetInt32());
        Assert.Equal(2, root.GetProperty("nodes").EnumerateArray().Count());
        Assert.Equal(@"D:\envs\Alpha\ComfyUI\custom_nodes", root.GetProperty("custom_nodes").GetString());
    }

    /// <summary>扫不到节点(目录空 / 不存在)⇒ count=0 + 空数组,<b>不是</b>错误。</summary>
    [Fact]
    public async Task NodeRescanAsync_NoNodesFound_ReturnsZeroCountAndEmptyArray()
    {
        var envRepo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var tool = CreateTool(envRepo, new FakeNodeRepository());

        var json = await tool.NodeRescanAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(0, root.GetProperty("count").GetInt32());
        Assert.Empty(root.GetProperty("nodes").EnumerateArray().ToList());
    }

    [Fact]
    public async Task NodeRescanAsync_MissingEnvironment_ReturnsEnvNotFoundError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository(), new FakeNodeRepository());

        var json = await tool.NodeRescanAsync("env-missing");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("ENV_NOT_FOUND", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task NodeRescanAsync_BlankEnvId_ReturnsInvalidArgumentError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository(), new FakeNodeRepository());

        var json = await tool.NodeRescanAsync("");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
    }

    /// <summary>
    /// Ruling 26:<c>node_rescan</c> 的描述里<b>必须</b>出现「有写副作用」——
    /// 这个 tool 会写本地节点库,AI 决策前要知道。
    /// </summary>
    [Fact]
    public void NodeRescanToolDescription_MentionsWriteSideEffect()
    {
        Assert.Contains("有写副作用", NodeTools.NodeRescanToolDescription, StringComparison.Ordinal);
    }

    // —— Ruling A:description 承诺的字段必须真的存在 ————————————

    [Theory]
    [InlineData(NodeTools.NodeListToolDescription)]
    [InlineData(NodeTools.NodeRescanToolDescription)]
    public async Task ToolDescriptions_PromisedFieldNames_AllExistInResponse(string description)
    {
        var envRepo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var nodeRepo = new FakeNodeRepository(MakeNode("env-1", "node-a"));
        var tool = CreateTool(envRepo, nodeRepo, new[] { MakeNode("env-1", "node-a") });

        var json = description == NodeTools.NodeListToolDescription
            ? await tool.NodeListAsync("env-1")
            : await tool.NodeRescanAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var actual = CollectPropertyNames(root);
        var conditional = ExtractConditionalItemFields(description);
        var promised = ExtractPromisedFields(description);
        Assert.NotEmpty(promised);

        foreach (var field in promised)
        {
            if (actual.Contains(field))
            {
                continue;
            }

            if (IsMissingOnlyBecauseCollectionIsEmpty(field, conditional, root))
            {
                continue;
            }

            Assert.True(false,
                $"description 承诺的字段 '{field}' 在实际 JSON 里不存在。实际字段: {string.Join(", ", actual)}");
        }
    }

    // —— 工具 ————————————————————————————————————————————————

    /// <summary>清理临时 SQLite —— 别在 %TEMP% 里留垃圾。</summary>
    public void Dispose()
    {
        _db.Dispose();
    }

    // —— 断言 / 解析辅助 ——————————————————————————————————————————

    /// <summary>
    /// 从 description 里抽出「对外承诺的字段名」——
    /// = snake_case 词 ∪ 「含:」之后那一段里的所有小写标识符。
    ///
    /// <para>为什么要加后半段:snake_case 正则要求字段名<b>含下划线</b>,
    /// 而 <c>env_log_tail</c> 的字段是 <c>path</c> / <c>lines</c> / <c>truncated</c>
    /// —— 单词字段光靠正则抓不到,只能按 description 的固定句式「含:a、b、c」来取。</para>
    /// </summary>
    private static IReadOnlyCollection<string> ExtractPromisedFields(string description)
    {
        var result = new HashSet<string>(ExtractSnakeCaseTokens(description), StringComparer.Ordinal);

        var marker = description.IndexOf("含:", StringComparison.Ordinal);
        if (marker >= 0)
        {
            var rest = description[(marker + "含:".Length)..];
            var end = rest.IndexOf('。');
            var segment = end >= 0 ? rest[..end] : rest;

            foreach (Match match in Regex.Matches(segment, @"(?<![A-Za-z])[a-z][a-z0-9_]*"))
            {
                result.Add(match.Value);
            }
        }

        return result;
    }

    /// <summary>从 description 里抽出所有 snake_case 词 —— 这些就是「对外承诺的字段名」。</summary>
    private static IReadOnlyCollection<string> ExtractSnakeCaseTokens(string description)
        => Regex.Matches(description, @"(?<![A-Za-z])[a-z][a-z0-9]*(?:_[a-z0-9]+)+")
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// 从 description 里抽出「集合 → 该集合每一项承诺的字段」的映射。
    /// 句式:<c>xxx(……,每项含 a / b / c)</c>。这类字段是<b>条件字段</b> ——
    /// 集合为空时它们根本不会出现在 JSON 里。
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyCollection<string>> ExtractConditionalItemFields(
        string description)
    {
        var result = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);

        foreach (Match match in Regex.Matches(
                     description,
                     @"(?<collection>[a-z][a-z0-9_]*)\((?<body>[^)]*每项含[^)]*)\)"))
        {
            var collection = match.Groups["collection"].Value;
            var body = match.Groups["body"].Value;
            var marker = body.IndexOf("每项含", StringComparison.Ordinal);
            if (marker < 0)
            {
                continue;
            }

            var fields = body[(marker + "每项含".Length)..]
                .Split(new[] { '/', '、', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => Regex.IsMatch(part, @"^[a-z][a-z0-9_]*$"))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (fields.Count > 0)
            {
                result[collection] = fields;
            }
        }

        return result;
    }

    /// <summary>判断「字段没出现」是否只是因为它所属的集合这次恰好是空的。</summary>
    private static bool IsMissingOnlyBecauseCollectionIsEmpty(
        string field,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> conditional,
        JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var pair in conditional)
        {
            if (!pair.Value.Contains(field, StringComparer.Ordinal))
            {
                continue;
            }

            if (!root.TryGetProperty(pair.Key, out var collection))
            {
                continue;
            }

            if (collection.ValueKind == JsonValueKind.Array && collection.GetArrayLength() == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>递归收集 JSON 里出现过的所有属性名(含嵌套对象 / 数组元素)。</summary>
    private static HashSet<string> CollectPropertyNames(JsonElement element)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        Collect(element, names);
        return names;

        static void Collect(JsonElement current, HashSet<string> sink)
        {
            switch (current.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in current.EnumerateObject())
                    {
                        sink.Add(property.Name);
                        Collect(property.Value, sink);
                    }

                    break;

                case JsonValueKind.Array:
                    foreach (var item in current.EnumerateArray())
                    {
                        Collect(item, sink);
                    }

                    break;

                default:
                    break;
            }
        }
    }

    /// <summary>断言返回值是结构化错误 envelope,并返回其中的 <c>error</c> 节点。</summary>
    private static JsonElement AssertErrorEnvelope(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("error", out var error),
            $"期望结构化错误 envelope,实际: {json}");
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("code").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        return error.Clone();
    }
}
