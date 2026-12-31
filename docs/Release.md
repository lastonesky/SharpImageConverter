# 发布流程（Release）

本文是**发版的唯一操作口径**：版本号、tag、GitHub Release、Release 资产、NuGet 发布都由这里定义。

## 一、呼唤方式（约定）

需要发版时，直接对我说：

```
发版 1.0.1
```

可选补充：

- `发版 1.0.1-rc.1` —— 预发布版本
- `只打 tag 不发 NuGet` —— 极少用，仅在你明确要求时

我会按下面的《执行清单》做完前置动作（改版本号、提交、打 tag、推送），**Release 本身由 GitHub Actions 自动生成**，之后我盯 CI 并回报。
版本号不合法（不是 `X.Y.Z` / 该版本已被 NuGet 占用 / 工作树不干净）我会先停下来问，不会擅自换号。

## 二、唯一事实来源

| 项 | 位置 | 规则 |
|---|---|---|
| 包版本 | `src/SharpImageConverter.csproj` 的 `<Version>` | 三段式 `X.Y.Z`（NuGet 不接受 `1.0` 这种两段式） |
| git tag | `vX.Y.Z` | 与 `<Version>` 一一对应，附注 tag |
| NuGet 发布 | `.github/workflows/nuget-publish.yml` | 推 tag 自动触发（OIDC trusted publishing），**不要手动 `dotnet nuget push`** |
| GitHub Release | `.github/workflows/release.yml` | 推 tag 自动触发：三平台构建 CLI 资产 + 打包 + 创建 Release + 上传 |

## 三、执行清单（收到「发版 X.Y.Z」后）

0. **前置检查**：工作树干净、`master` 与两个远端一致、`X.Y.Z` 未被 NuGet 占用（探测命令见第四节坑 2）
1. **改版本号**：`src/SharpImageConverter.csproj` → `<Version>X.Y.Z</Version>`
2. **改 CHANGELOG**：把顶部 `## 未发布` 落成 `## X.Y.Z（相对 v<上一版>）`，并在最上面补一个空的 `## 未发布`
3. **提交并推 master**：`chore(release): bump version to X.Y.Z` → gitee + github
4. **打 tag 并推**：`vX.Y.Z` 推到两个远端。推 github 后同时触发两个工作流：
   - `nuget-publish` → 测试 + 打包 + 推 NuGet.org
   - `release` → win-x64 / linux-x64 / osx-arm64 三平台构建 CLI（各带冒烟测试）+ 打包 + 创建 Release + 上传资产
5. **盯 CI 并核验**：两个工作流都 success；Release 不是 Draft；资产齐全、`SHA256SUMS.txt` 覆盖全部资产
6. **回报**（格式见第七节）

**顺序很重要**：先改版本号再打 tag。反过来做会踩第四节坑 1。

**注意**：Release 现在由工作流自动创建，所以「版本号写错就发错」的代价变高了 —— 推 tag 之前一定先确认 csproj 里的版本号。

## 四、必须避开的坑（都是踩过的）

1. **不要先打 tag 再改版本号。** 删除已推送的 tag 会让对应的 GitHub Release 自动变回 **Draft**（需要 `gh release edit <tag> --draft=false` 重新发布，并确认 target commit）。改了版本号就必然要移动 tag —— 所以版本号必须在打 tag 之前就位。
2. **NuGet 版本号不可复用。** 重复推同一版本会被 `--skip-duplicate` 静默跳过：CI 显示 success，实际什么都没发。发版前探测：
   ```bash
   curl -sL -o /dev/null -w '%{http_code}\n' \
     https://www.nuget.org/api/v2/package/SharpImageConverter/X.Y.Z   # 200=已占用, 404=可发
   ```
3. **`api.nuget.org` 的 flatcontainer 索引在国内可能命中滞后镜像**（会被 302 到 `nuget.azure.cn`，看不到刚发布的版本）。判断版本是否存在请用上面的 `www.nuget.org/api/v2/package/...`。
4. **`.github/` 被 `.gitignore` 忽略**（见 `.gitignore` 末尾）：新增或修改 workflow 必须 `git add -f`。
5. **NuGet 认证是 OIDC trusted publishing**（`NuGet/login@v1` + `id-token: write` + environment `production`），不要改成长期 API Key。
6. **Windows 文件系统不保存 Linux 可执行位**：打包 linux/osx 的 `tar.gz` 必须显式写入模式，否则用户解压后 `Permission denied`（`tools/build-cli.sh` 里用 GNU tar 的 `--mode`；macOS 的 BSD tar 不需要）。CI 在原生 Linux/macOS runner 上构建，天然没有这个问题。
7. **发布产物不含原生库**：WebP 编解码为纯托管 C#，无需按 RID 选择/拷贝原生库，也没有 `install_name_tool` / `@rpath` 修复步骤。CLI 项目不配置 RID 相关的原生库拷贝。
8. **未签名的 arm64 二进制在 macOS 上会被直接杀掉**：`tools/build-cli.sh` 在构建目录式产物时已做 `codesign --force --sign -`，冒烟测试直接运行即可。
9. **osx-arm64 仍须在 macOS 上构建**：原因是上面的 ad-hoc 签名只能在 macOS 上执行；与原生库无关。目录式产物形态沿用至今（签名后不便再打进单文件），在 Windows/Linux 上执行 `-r osx-arm64` 会因脚本的平台检查直接退出。
10. **macOS arm64 runner 不要用 `macos-latest`**：`macos-latest`=macos-26 arm64，实测排队超时被取消；用 `macos-15`（同为 arm64）。

## 五、自动化：`.github/workflows/release.yml`

| 触发方式 | 行为 |
|---|---|
| 推送 `v*` tag | 构建三平台 CLI → 冒烟测试 → 打包 → **创建并公开发布** Release、上传资产 |
| 手动 `workflow_dispatch`（输入一个已存在的 tag） | 同上，但创建的是**草稿** Release（试跑/补发用，不会公开） |

矩阵（三个平台都在**原生** runner 上构建：产物均为纯托管代码，osx-arm64 只需在 macOS 上做 ad-hoc 签名）：

| RID | runner | 产物形态 | 冒烟测试 |
|---|---|---|---|
| win-x64 | `windows-latest` | 单文件 `.exe` | 实机：`PNG→WebP→PNG` + `PNG→JPEG` |
| linux-x64 | `ubuntu-latest` | 单文件（`tar.gz` 内含单个可执行文件） | 实机：同上 |
| osx-arm64 | `macos-15`（arm64） | 目录式（`tar.gz` 内含同名目录） | 实机：同上 |

**osx-arm64 为什么是目录式而不是单文件**：历史遗留的产物形态，当时是为了修复随包 dylib 的
`@rpath`；如今已无原生库，目录式仅因为 ad-hoc 签名发生在 `dotnet publish` **之后**，不便再打回
单文件，同时便于用 `file` 确认 Mach-O 架构。若将来要统一成单文件，需先验证签名时序与
arm64 Gatekeeper 行为，不要顺手改发布口径。

**runner 选择**：`macos-latest`（= macos-26 arm64）实测常排队 15 分钟后被 GitHub 直接取消
（`The job was not acquired by Runner of type hosted`）；`macos-15` 同样也是 arm64，实测秒级拿到。
若哪天真遇到排队被取消，重跑一次 workflow_dispatch 即可。

手动触发命令（草稿 Release）：

```bash
gh workflow run release.yml --repo lastonesky/SharpImageConverter --ref master -f tag=v1.0.1
```

## 六、Release 资产约定

| 资产 | 说明 |
|---|---|
| `SharpImageConverter.X.Y.Z.nupkg` | 由 `release` 工作流从**该 tag 的源码**打包上传；`nuget-publish` 工作流也把同版本推到了 nuget.org。同源同版本，但不保证逐字节相同（两者打包环境不同），以 nuget.org 上的为权威。 |
| `SharpImageConverter.X.Y.Z.snupkg` | 同上（符号包） |
| `SharpImageConverter.Cli-X.Y.Z-win-x64.exe` | 单文件**依赖框架**发布，需已安装 .NET 10 运行时 |
| `SharpImageConverter.Cli-X.Y.Z-linux-x64.tar.gz` | 单文件**依赖框架**发布（tar 内含单个可执行文件） |
| `SharpImageConverter.Cli-X.Y.Z-osx-arm64.tar.gz` | 目录式**依赖框架**发布（tar 内含同名目录，解压后跑目录里的 `SharpImageConverter.Cli`）；用 `macos-15`(arm64) 原生构建，已在实机冒烟测试通过 |
| `SHA256SUMS.txt` | 覆盖以上全部资产 |

本机构建 CLI 资产用同名脚本（版本号自动取自 csproj，产物落在被 gitignore 的 `.artifacts/release/`）：

```bash
tools/build-cli.sh win-x64                       # 默认
tools/build-cli.sh win-x64 linux-x64             # 多平台
tools/build-cli.sh osx-arm64                     # 必须在 macOS 上跑（否则脚本直接报错退出）
```

发布参数：win/linux 用 `-c Release -r <rid> --self-contained false -p:PublishSingleFile=true
-p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none
-p:GenerateDocumentationFile=false`；macOS 用 `-p:PublishSingleFile=false`，外加 ad-hoc 签名
（详见脚本注释）。产物均不含原生库，`IncludeNativeLibrariesForSelfExtract` 只是沿用的无害参数。

**1.3.0 起依赖框架发布**：不再 `--self-contained true`（自包含运行时体积太大，win exe
38 MB → 1.35 MB）。注意 `EnableCompressionInSingleFile` 在依赖框架下会报
NETSDK1176，不能带。使用者需自行安装 .NET 10 运行时；CI 冒烟测试能跑是因为 runner
上本来就装了 setup-dotnet 指定的运行时。

## 七、发布前验证

CI 工作流对**三个平台都做实机冒烟测试**（同一份 `examples/car.png` 跑 `PNG→WebP`、`WebP→PNG`、`PNG→JPEG`，三个输出都必须非空），目的就是证明纯托管编解码在该平台/架构可运行（含 NEON 分派路径）。日常提交由 `ci.yml` 在 `windows-latest` / `ubuntu-latest` 上跑快速测试集；`macos-15`（arm64）的测试覆盖在 `nightly.yml`（arm64 托管 runner 容量不足，排队超时会误报日常提交，已移出 ci 门禁；发 tag 时 `release.yml` 仍会在 `macos-15` 上做实机冒烟）。

| RID | 验证方式 | 本机可行性 |
|---|---|---|
| win-x64 | 直接跑一次往返 | ✅ |
| linux-x64 | WSL 里解包后跑同一套往返（`wsl.exe -e bash -lc '...'`） | ✅ |
| osx-arm64 | 在 macOS arm64 实机（M4 Mac mini 或 CI 的 `macos-15`）跑 | ✅ Mac mini M4 可直接验证 |

本地自测（win/linux/macOS）：

```bash
bash tools/build-cli.sh win-x64
# 解包后跑 examples/car.png → a.webp → b.png，三个文件都要非空
bash tools/build-cli.sh osx-arm64   # 仅在 macOS 上执行；产物已 ad-hoc 签名
```

## 八、回报格式

每次发版我会回：

- tag 与指向的 commit（两个远端各一行 `git ls-remote` 证据）
- 两个工作流（`nuget-publish` / `release`）的运行链接与结论，以及**每个平台的实机冒烟测试是否通过**（含 macOS Mach-O 架构确认）
- GitHub Release URL + 资产清单（含大小、状态）
- `SHA256SUMS.txt` 内容
- nuget.org 版本页链接
- 已知残留风险

## 九、版本号规范

- 正式版：`<Version>X.Y.Z</Version>` + tag `vX.Y.Z`
- 预发布：`<Version>X.Y.Z-preview.N</Version>` + tag `vX.Y.Z-preview.N`（历史沿用过 `0.1.4-preview`、`0.2.8` 这类写法；tag 带 `v`，版本号不带）
- CHANGELOG 段落标题惯例：`## X.Y.Z（相对 v<上一版>）`
