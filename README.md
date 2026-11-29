# ComfyUIManagement

ComfyUI 多环境管理桌面应用(WPF / .NET 8,Windows)。

本仓库是**单一 WPF 应用** + 少量打包用 Python 脚本。历史遗留的 Python CLI/QML 前端已下线,`src/comfy_mgr/`
只剩路径/设置等模型层,供打包脚本与 pytest 使用。

## 开发环境

- Windows 10/11
- .NET SDK 8.0(项目 `TargetFramework` = `net8.0-windows`,`RuntimeIdentifier` = `win-x64`)
- Python 3.10 ~ 3.12 + Poetry(仅打包脚本与 Python 侧测试需要)

```bash
poetry install          # 安装 Python 侧开发依赖(pytest)
dotnet restore src-wpf/ComfyUI.Manager.sln
```

## 运行(开发)

```bash
dotnet build src-wpf/ComfyUI.Manager/ComfyUI.Manager.csproj -c Debug
# 产物:src-wpf/ComfyUI.Manager/bin/Debug/net8.0-windows/win-x64/ComfyUI.Manager.exe
```

dev 模式下 `App.ResolveDevProjectRoot` 会从 exe 目录向上找含 `src-wpf/` + `assets/` + `pyproject.toml`
的目录作为 projectRoot,所以 `config/`、`Logs/`、`Envs/` 都落在仓库根,不会写进 `bin/`。

## Python 版本下载(应用设置)

「应用设置 → Python 版本下载」可把 3.10 / 3.11 / 3.12 / 3.13 的**完整 Python**
下载到 `PythonEnv/<版本>/`(每套约 150MB,目录已 gitignore)。每行右侧「下载」按钮
对应一个版本,已下载显示「✓ 已下载」且按钮置灰。

- 用官方 installer 静默安装(`/quiet InstallAllUsers=0 PrependPath=0 Include_test=0 TargetDir=...`),
  不改 PATH、不需要管理员权限。**不用 embeddable 版**:它没有 `ensurepip`/`venv`,
  实测 `python -m venv` 会失败。
- 下载成功后自动登记为 Python 解释器并设为 active,新建环境时 `ApplyTemplate()`
  直接取它建 venv —— 即「下载哪个版本,下一个环境就用哪个版本」。
- 这些解释器仅用于 bootstrap,不在其中预装任何包(用户 2026-08-28 的约束)。

## 测试

```bash
# C# 侧(默认套件不含联网用例:真 GitHub clone / CivitAI / OpenArt 等均标 Skip)
dotnet test tests-wpf/ComfyUI.Manager.Tests/ComfyUI.Manager.Tests.csproj

# Python 侧(版本一致性等)
poetry run pytest tests -q

# i18n:校验 Resources/Strings.resx 与 Strings.zh-CN.resx 的 key 一致性
poetry run python scripts/update_translations.py
```

## MCP server

程序内置进程内 MCP server(Streamable HTTP,仅监听 127.0.0.1),默认端口 `17890`,
token 在「应用设置 → MCP」分区查看/复制。启用设置页的开关后自动启动。

- **35 个 tool**:健康探针 2 + L1 只读 13 + L2 写 12 + L3 破坏性 8(4 组 preview/execute)
- **6 个 Resource**(spec §7.6):`env://list` / `env://{envId}` / `node://{envId}` /
  `settings://current` / `catalog://entries` / `dashboard://snapshot`
- 客户端配置 JSON 在设置页一键复制;凭据字段(`mcp_token` 等)对 tool 和 resource 都不可见

客户端配置示例:

```json
{
  "mcpServers": {
    "comfyuimanager": {
      "type": "http",
      "url": "http://127.0.0.1:17890/mcp",
      "headers": { "Authorization": "Bearer <设置页复制的 token>" }
    }
  }
}
```

## 打包发布

```bash
powershell -ExecutionPolicy Bypass -File scripts/build_release.ps1 -Version 1.0.0
```

- 默认 **单文件压缩发布**(`PUBLISH_SINGLE_FILE=0` 可回退多 DLL 形态)
- 产物:`release/staging/ComfyUIManagement/`,可直接双击 `ComfyUI.Manager.exe` 运行
- 默认不产 zip;`BUILD_ZIP=1` 才生成 `release/ComfyUIManagement-v<ver>-win-x64.zip`
- 打包前会自动清掉 `config/firstrun.inf`(发布包不得预带,否则首启动向导不弹)

发布包顶层目录约定:`ComfyUI.Manager.exe` / `ComfyUITemplate/` / `Embeded/`(python + git-portable)/
`ENVTemplate/` / `Data/` / `Envs/` / `Models/` / `Nodes/` / `localnodes/` / `Workflow/` / `logs/` / `docs/` / `assets/`。

## 目录速览

| 路径 | 说明 |
|---|---|
| `src-wpf/ComfyUI.Manager/` | WPF 主程序 |
| `src-wpf/Tools.Ts2Resx/` | `.ts` → `.resx` 生成工具 |
| `tests-wpf/` | C# 测试(xUnit) |
| `src/comfy_mgr/` | Python 侧模型层(路径/设置/结果类型) |
| `tests/` | Python 侧测试(pytest) |
| `scripts/` | 打包 / 抓取 portable git & ComfyUI 模板 / 预填 catalog 缓存 |
| `docs/superpowers/` | 设计与实施记录(specs + plans) |
| `release/` | 发布说明与 staging 产物(不入 git) |

## 文档

- [Master spec](docs/superpowers/specs/2026-06-21-comfyui-manager-design.md)
- [M1 spec](docs/superpowers/specs/2026-06-24-m1-gui-design.md)
- [v1.0.0 发布说明](release/RELEASE-NOTES-v1.0.0.md)

## 许可证

MIT(见 `LICENSE`)。
