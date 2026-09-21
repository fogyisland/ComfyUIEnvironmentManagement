using System;
using ComfyUI.Manager.Services;
using Xunit;

namespace ComfyUI.Manager.Tests.Services;

/// <summary>
/// v1.0.0.x (2026-09-21) nodelist-details-zero-hotfix:BuildUrl 单元测试。
///
/// Root cause:nodelist_details 表 0 行的根本原因不是脏数据 sanitize,而是
/// NodeRepoQueryService.FetchRepoMetadataAsync 把 host 当成裸 base URL 拼 path,
/// 而用户在 UI 输入的是完整 endpoint URL(含 `/api/v1/repos/` 尾巴)。
/// 代码拼出来的 URL 变成 `https://github.pudafo.com/api/v1/repos/api/v1/repos/{owner}/{repo}`,
/// API 返 404 → RepoNotFoundException → 详情 0 行。
///
/// 修复:BuildUrl 自动识别 host 形态 ——
/// - 末尾已含 "/api/v1/repos" → 只拼 owner/repo
/// - 否则按原规则拼 "/api/v1/repos/{owner}/{repo}"
///
/// 测试覆盖 (8 个 case):
/// 1. 裸 host (不带 path) → 拼完整 path
/// 2. 裸 host (带尾 slash) → 拼完整 path
/// 3. 完整 endpoint (不带尾 slash) → 只拼 owner/repo
/// 4. 完整 endpoint (带尾 slash) → 只拼 owner/repo
/// 5. 大小写不敏感(host 全大写 / 完整 endpoint 大小写混合)
/// 6. owner/repo 含特殊字符(Slash / 中文 / Spaces)走 Uri.EscapeDataString
/// 7. 兜底:host 不含 endpoint 但 path 含其他 segment(防止误判)
/// 8. 现有真实场景:settings.inf 当前值 "https://github.pudafo.com/api/v1/repos/"
/// </summary>
public class NodeRepoQueryServiceBuildUrlTests
{
    [Theory]
    [InlineData("https://github.pudafo.com",
                "ltdrdata", "ComfyUI-Manager",
                "https://github.pudafo.com/api/v1/repos/ltdrdata/ComfyUI-Manager")]  // (a) 裸 host
    [InlineData("https://github.pudafo.com/",
                "ltdrdata", "ComfyUI-Manager",
                "https://github.pudafo.com/api/v1/repos/ltdrdata/ComfyUI-Manager")]  // (b) 裸 host + 尾 slash
    [InlineData("https://github.pudafo.com/api/v1/repos",
                "ltdrdata", "ComfyUI-Manager",
                "https://github.pudafo.com/api/v1/repos/ltdrdata/ComfyUI-Manager")]  // (c) 完整 endpoint 不带尾 slash
    [InlineData("https://github.pudafo.com/api/v1/repos/",
                "ltdrdata", "ComfyUI-Manager",
                "https://github.pudafo.com/api/v1/repos/ltdrdata/ComfyUI-Manager")]  // (d) 完整 endpoint + 尾 slash(磁盘当前值)
    [InlineData("HTTPS://GITHUB.PUDAFO.COM/API/V1/REPOS/",
                "owner", "repo",
                "HTTPS://GITHUB.PUDAFO.COM/API/V1/REPOS/owner/repo")]  // (e) 大小写不敏感 — host 全大写
    public void BuildUrl_ResolvesToSingleApiV1ReposLayer(string host, string owner, string repo, string expected)
    {
        // 关键 invariant:无论 host 是裸 URL 还是完整 endpoint,最终 URL 必须只含 1 层 /api/v1/repos,
        // 修这个 root cause 之前是双层 → 404 → 详情 0 行。
        Assert.Equal(expected, NodeRepoQueryService.BuildUrl(host, owner, repo));
    }

    [Fact]
    public void BuildUrl_OwnerWithSlash_EscapesCorrectly()
    {
        // owner 含 "/" 必须走 Uri.EscapeDataString 转义成 %2F,否则会被当 path segment 切。
        var url = NodeRepoQueryService.BuildUrl("https://github.pudafo.com/api/v1/repos/",
                                                "owner/with/slash", "repo");
        Assert.Equal("https://github.pudafo.com/api/v1/repos/owner%2Fwith%2Fslash/repo", url);
    }

    [Fact]
    public void BuildUrl_OwnerAndRepoWithSpecialChars_EscapesCorrectly()
    {
        // 中文 + spaces + 特殊符号都应正确 escape
        var url = NodeRepoQueryService.BuildUrl("https://github.pudafo.com",
                                                "中文 owner", "repo name");
        // Uri.EscapeDataString("中文 owner") = "%E4%B8%AD%E6%96%87%20owner"
        // Uri.EscapeDataString("repo name") = "repo%20name"
        Assert.Equal("https://github.pudafo.com/api/v1/repos/%E4%B8%AD%E6%96%87%20owner/repo%20name", url);
    }

    [Fact]
    public void BuildUrl_EndpointHostWithExtraPathBeforeApi_DoesNotMisclassify()
    {
        // 防御性负 case:host 含 `/api/v1/repos` 子串但不在末尾,不能误判为 endpoint 形态。
        // 例 "https://github.pudafo.com/api/v1/repos-other/foo" — 末尾不是 "/api/v1/repos",
        // 应按裸 host 拼完整 path,否则会拼成 ".../repos-other/foo/api/v1/repos/..." 双层。
        // 这种情况实际 API 形态比较罕见,但要避免误判引入新 bug。
        var url = NodeRepoQueryService.BuildUrl("https://github.pudafo.com/api/v1/repos-other",
                                                "owner", "repo");
        // 裸 host 规则:trim '/' 后末尾 "repos-other" 不等于 "/api/v1/repos" → 拼完整 path
        Assert.Equal("https://github.pudafo.com/api/v1/repos-other/api/v1/repos/owner/repo", url);
    }

    [Fact]
    public void BuildUrl_RealDiskValueFromSettingsInf_ProducesSingleLayerUrl()
    {
        // 镜像验证 root cause 修复:
        // 磁盘 nodelist_source_config.server_url = "https://github.pudafo.com/api/v1/repos/"
        // 修之前:line 123 拼 "https://github.pudafo.com/api/v1/repos/api/v1/repos/owner/repo" → 404
        // 修之后:BuildUrl 输出 "https://github.pudafo.com/api/v1/repos/owner/repo" → 200 OK
        const string diskServerUrl = "https://github.pudafo.com/api/v1/repos/";
        var url = NodeRepoQueryService.BuildUrl(diskServerUrl, "ltdrdata", "ComfyUI-Manager");
        Assert.Equal("https://github.pudafo.com/api/v1/repos/ltdrdata/ComfyUI-Manager", url);

        // 反向断言:URL 必须只含 1 层 /api/v1/repos
        var apiV1ReposCount = System.Text.RegularExpressions.Regex.Matches(
            url, "/api/v1/repos").Count;
        Assert.Equal(1, apiV1ReposCount);
    }
}
