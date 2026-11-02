using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ComfyUI.Manager.Data;
using ComfyUI.Manager.Mcp.Tools;
using ComfyUI.Manager.Models;
using EnvModel = ComfyUI.Manager.Models.Environment;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Mcp;

/// <summary>
/// v1.0.0.x (2026-11-01) T5:<see cref="EnvTools"/> 的单元测试(L1 只读 —— 环境类)。
///
/// <para><b>网络边界</b>:本文件里没有任何一个 tool 会发 HTTP 或 spawn 进程 ——
/// <see cref="IEnvironmentRepository"/> 用内存 fake,<see cref="EnvComponentReportBuilder"/>
/// 派生替身(它的 <c>BuildAsync</c> 是 <c>virtual</c>)⇒ 不跑 git / pip。</para>
///
/// <para><b>日志路径</b>:<see cref="AppLogger"/> 的 <c>LogDirectory</c> 是
/// <c>&lt;baseDir&gt;/Logs</c>,而 <c>OperationLogPath(envName, date, baseDir)</c> 是
/// <c>&lt;baseDir&gt;/Logs/env/&lt;环境名&gt;/&lt;yyyy-MM-dd&gt;.log</c> ⇒ 测试里用同一个
/// 公开静态 API 算出路径再写文件,验证「读回来的跟写进去的一致」。</para>
///
/// <para><b>对外契约(Ruling A)</b>:tool 返回的 JSON 字段名一律 snake_case;
/// description 里点名的字段必须真的出现在 JSON 里。</para>
/// </summary>
public sealed class EnvToolsTests : IDisposable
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

        public List<EnvModel> ListAll()
            => _envs.OrderBy(env => env.Name, StringComparer.Ordinal).ToList();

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

        public int? GetMaxPort()
        {
            var ports = _envs.Where(env => env.Port.HasValue).Select(env => env.Port!.Value).ToList();
            return ports.Count == 0 ? null : ports.Max();
        }

        public int CountByStatus(string status)
            => _envs.Count(env => string.Equals(env.Status, status, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 假的组件报告构造器 —— 覆写 <c>BuildAsync</c> 直接返回固定报告,
    /// 不跑 git / pip(测试绝不能碰真实环境)。
    /// </summary>
    private sealed class FakeReportBuilder : EnvComponentReportBuilder
    {
        private readonly EnvComponentReport _report;

        public FakeReportBuilder(IEnvironmentRepository envRepo, EnvComponentReport report)
            : base(new BaseEnvProfileLoader(Path.GetTempPath()), envRepo, "git", "v-test")
        {
            _report = report;
        }

        public override Task<EnvComponentReport> BuildAsync(
            EnvModel env,
            CancellationToken ct = default)
            => Task.FromResult(_report);
    }

    // —— 测试脚手架 ————————————————————————————————————————————————

    private readonly List<string> _tempDirs = new();
    private readonly AppLogger _logger;
    private readonly string _baseDir;

    public EnvToolsTests()
    {
        _baseDir = TempDir();
        _logger = new AppLogger(_baseDir);
    }

    /// <summary>建一个临时目录 —— 用例结束后由 <see cref="Dispose"/> 清理。</summary>
    private string TempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"t5-envtools-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    /// <summary>造一个测试用环境。</summary>
    private static EnvModel MakeEnv(
        string id,
        string name,
        string status = "stopped",
        int? port = null)
        => new()
        {
            Id = id,
            Name = name,
            Status = status,
            RootPath = $@"D:\envs\{name}",
            VenvPath = $@"D:\envs\{name}\venv",
            PythonExecutable = $@"D:\envs\{name}\venv\Scripts\python.exe",
            CustomNodesPath = $@"D:\envs\{name}\ComfyUI\custom_nodes",
            ComfyuiSource = "github",
            ComfyuiLayout = "isolated",
            Port = port,
            TemplateKind = "ComfyUI",
            PythonVersion = "3.11.9",
            BedProfileId = "bed-x",
            BedStatus = "installed",
        };

    /// <summary>造一个被测 tool —— 依赖全是 fake,不需要 DI 容器。</summary>
    private EnvTools CreateTool(
        IEnvironmentRepository envRepo,
        EnvComponentReport? report = null)
        => new(
            envRepo,
            new FakeReportBuilder(
                envRepo,
                report ?? BuildReport()),
            _logger);

    /// <summary>造一份「字段齐全」的组件报告 —— 用来验证 description 承诺的字段都存在。</summary>
    private static EnvComponentReport BuildReport() => new()
    {
        EnvName = "FakeEnv",
        GeneratedAtUtc = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
        AppVersion = "v1.0.0",
        Required = new BedSpec
        {
            ProfileId = "bed-x",
            TorchVersion = "2.4.0",
            CudaVersion = "12.1",
            CudaLabel = "cu121",
            Channel = "pytorch",
            Packages = new[] { "torch==2.4.0" },
        },
        KeyPackages = new[]
        {
            new ActualKeyPackage
            {
                PackageName = "torch",
                RequiredVersion = "2.4.0",
                ActualVersion = "2.4.0",
                Status = KeyPackageMatchStatus.Match,
            },
        },
        FullPipList = new[]
        {
            new PipPackage { Name = "torch", Version = "2.4.0" },
        },
        ComfyuiStatus = new GitTargetStatus
        {
            DisplayName = "ComfyUI",
            Path = @"D:\envs\FakeEnv\ComfyUI",
            State = GitTargetState.Ok,
            CommitHash = "abc123",
            Branch = "main",
        },
        CustomNodes = new[]
        {
            new GitTargetStatus
            {
                DisplayName = "node-a",
                Path = @"D:\envs\FakeEnv\ComfyUI\custom_nodes\node-a",
                State = GitTargetState.Ok,
            },
        },
        Metadata = new EnvMetadata
        {
            RootPath = @"D:\envs\FakeEnv",
            Port = "8188",
            Status = "stopped",
            TemplateKind = "ComfyUI",
        },
        SectionWarnings = new[] { "测试告警" },
    };

    /// <summary>算环境日志文件的路径 —— 跟 <see cref="EnvTools"/> 内部算的是同一条路径。</summary>
    private string LogPath(string envName)
        => AppLogger.OperationLogPath(envName, DateTime.Now, _baseDir);

    /// <summary>往环境日志文件里写内容(自动建目录)。</summary>
    private void WriteEnvLog(string envName, string content)
    {
        var path = LogPath(envName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    // —— env_list ————————————————————————————————————————————————

    [Fact]
    public async Task EnvListAsync_ReturnsEnvironmentArray()
    {
        var repo = new FakeEnvironmentRepository(
            MakeEnv("env-1", "Alpha", "running", 8188),
            MakeEnv("env-2", "Beta"));
        var tool = CreateTool(repo);

        var json = await tool.EnvListAsync();

        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("Alpha", items[0].GetProperty("name").GetString());
        Assert.Equal("env-1", items[0].GetProperty("id").GetString());
        Assert.Equal(8188, items[0].GetProperty("port").GetInt32());
        Assert.Equal("running", items[0].GetProperty("status").GetString());
    }

    /// <summary>includeStopped=false ⇒ 只剩未停止的环境。</summary>
    [Fact]
    public async Task EnvListAsync_ExcludeStopped_ReturnsOnlyRunningEnvironments()
    {
        var repo = new FakeEnvironmentRepository(
            MakeEnv("env-1", "Alpha", "running"),
            MakeEnv("env-2", "Beta", "stopped"));
        var tool = CreateTool(repo);

        var json = await tool.EnvListAsync(includeStopped: false);

        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.EnumerateArray().ToList();
        var item = Assert.Single(items);
        Assert.Equal("Alpha", item.GetProperty("name").GetString());
    }

    /// <summary>一个环境都没有 ⇒ 空数组,<b>不是</b>错误。</summary>
    [Fact]
    public async Task EnvListAsync_EmptyRepository_ReturnsEmptyArray()
    {
        var tool = CreateTool(new FakeEnvironmentRepository());

        var json = await tool.EnvListAsync();

        using var doc = JsonDocument.Parse(json);
        Assert.Empty(doc.RootElement.EnumerateArray().ToList());
    }

    // —— env_get ————————————————————————————————————————————————

    [Fact]
    public async Task EnvGetAsync_ReturnsEnvironmentDetail()
    {
        var repo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha", "running", 8188));
        var tool = CreateTool(repo);

        var json = await tool.EnvGetAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("env-1", root.GetProperty("id").GetString());
        Assert.Equal("Alpha", root.GetProperty("name").GetString());
        Assert.Equal(@"D:\envs\Alpha", root.GetProperty("root_path").GetString());
        Assert.Equal(8188, root.GetProperty("port").GetInt32());
    }

    /// <summary>环境不存在 ⇒ ENV_NOT_FOUND(不是 INTERNAL,也不是空对象)。</summary>
    [Fact]
    public async Task EnvGetAsync_MissingEnvironment_ReturnsEnvNotFoundError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository());

        var json = await tool.EnvGetAsync("env-missing");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("ENV_NOT_FOUND", error.GetProperty("code").GetString());
        Assert.Contains("env-missing", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    /// <summary>envId 是空白 ⇒ 参数错误(INVALID_ARGUMENT),不是「找不到」。</summary>
    [Fact]
    public async Task EnvGetAsync_BlankEnvId_ReturnsInvalidArgumentError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository());

        var json = await tool.EnvGetAsync("   ");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
        Assert.Contains("envId", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    // —— env_component_report ————————————————————————————————————————

    [Fact]
    public async Task EnvComponentReportAsync_ReturnsReportJson()
    {
        var repo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var tool = CreateTool(repo);

        var json = await tool.EnvComponentReportAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("FakeEnv", root.GetProperty("env_name").GetString());
        Assert.Equal("v1.0.0", root.GetProperty("app_version").GetString());
        Assert.Equal("Match", root.GetProperty("key_packages")[0].GetProperty("status").GetString());
        Assert.Equal("Ok", root.GetProperty("comfyui_status").GetProperty("state").GetString());
    }

    [Fact]
    public async Task EnvComponentReportAsync_MissingEnvironment_ReturnsEnvNotFoundError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository());

        var json = await tool.EnvComponentReportAsync("env-missing");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("ENV_NOT_FOUND", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task EnvComponentReportAsync_BlankEnvId_ReturnsInvalidArgumentError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository());

        var json = await tool.EnvComponentReportAsync("");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
    }

    // —— env_log_tail ————————————————————————————————————————————

    /// <summary>日志文件不存在(环境建了但没启动过)⇒ 空数组,<b>不是</b>错误。</summary>
    [Fact]
    public async Task EnvLogTailAsync_NoLogFile_ReturnsEmptyLinesWithoutError()
    {
        var repo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var tool = CreateTool(repo);

        var json = await tool.EnvLogTailAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("error", out _));
        Assert.Empty(root.GetProperty("lines").EnumerateArray().ToList());
        Assert.False(root.GetProperty("truncated").GetBoolean());
        Assert.Equal(LogPath("Alpha"), root.GetProperty("path").GetString());
    }

    [Fact]
    public async Task EnvLogTailAsync_ReturnsLogLines()
    {
        var repo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var tool = CreateTool(repo);
        WriteEnvLog("Alpha", "第一行\n第二行\n第三行\n");

        var json = await tool.EnvLogTailAsync("env-1");

        using var doc = JsonDocument.Parse(json);
        var lines = doc.RootElement.GetProperty("lines").EnumerateArray()
            .Select(item => item.GetString())
            .ToList();
        Assert.Equal(new[] { "第一行", "第二行", "第三行" }, lines);
        Assert.False(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    /// <summary>
    /// 字节上限截断了首行 ⇒ 首行被丢掉,<c>truncated</c> 为 true。
    /// </summary>
    [Fact]
    public async Task EnvLogTailAsync_TruncatedFirstLine_IsDiscardedAndFlagged()
    {
        var repo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha"));
        var tool = CreateTool(repo);
        WriteEnvLog("Alpha", "first-line-padding\nsecond\nthird\n");

        var json = await tool.EnvLogTailAsync("env-1", maxBytes: 10);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var lines = root.GetProperty("lines").EnumerateArray()
            .Select(item => item.GetString())
            .ToList();
        Assert.Equal(new[] { "third" }, lines);
        Assert.True(root.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task EnvLogTailAsync_MissingEnvironment_ReturnsEnvNotFoundError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository());

        var json = await tool.EnvLogTailAsync("env-missing");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("ENV_NOT_FOUND", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task EnvLogTailAsync_BlankEnvId_ReturnsInvalidArgumentError()
    {
        var tool = CreateTool(new FakeEnvironmentRepository());

        var json = await tool.EnvLogTailAsync("  ");

        var error = AssertErrorEnvelope(json);
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1048577)]
    public async Task EnvLogTailAsync_OutOfRangeMaxBytes_ReturnsInvalidArgumentError(int maxBytes)
    {
        var tool = CreateTool(new FakeEnvironmentRepository());

        var json = await tool.EnvLogTailAsync("env-1", maxBytes);

        var error = AssertErrorEnvelope(json);
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
        Assert.Contains("maxBytes", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    // —— Ruling A:description 承诺的字段必须真的存在 ————————————

    [Theory]
    [InlineData(EnvTools.EnvListToolDescription)]
    [InlineData(EnvTools.EnvGetToolDescription)]
    [InlineData(EnvTools.EnvComponentReportToolDescription)]
    [InlineData(EnvTools.EnvLogTailToolDescription)]
    public async Task ToolDescriptions_PromisedFieldNames_AllExistInResponse(string description)
    {
        var repo = new FakeEnvironmentRepository(MakeEnv("env-1", "Alpha", "running", 8188));
        var tool = CreateTool(repo);
        WriteEnvLog("Alpha", "日志一行\n");

        var json = description switch
        {
            EnvTools.EnvListToolDescription => await tool.EnvListAsync(),
            EnvTools.EnvGetToolDescription => await tool.EnvGetAsync("env-1"),
            EnvTools.EnvComponentReportToolDescription => await tool.EnvComponentReportAsync("env-1"),
            _ => await tool.EnvLogTailAsync("env-1"),
        };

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

    /// <summary>清理所有临时目录 —— 避免测试在 %TEMP% 里留垃圾。</summary>
    public void Dispose()
    {
        _logger.Dispose();

        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (IOException)
            {
                Console.WriteLine($"[EnvToolsTests] 临时目录清理失败: {dir}");
            }
            catch (UnauthorizedAccessException)
            {
                Console.WriteLine($"[EnvToolsTests] 临时目录无权限清理: {dir}");
            }
        }

        _tempDirs.Clear();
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
