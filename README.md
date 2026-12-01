# 鸽子下载（GeZi）

> 一个 Windows 桌面端的**五网盘下载器** —— 夸克 / UC / 阿里云盘 / 迅雷云盘 / 百度网盘，
> 分享链接解析、免转存直链、高并发多连接下载、边下边播、多账号管理、深色模式。
> 基于 **.NET Framework 4.8 + WPF** 开发，第三方库固化随仓库分发（仅内嵌登录需还原 1 个 NuGet 包）。

---

## 📌 关于本仓库（衍生分支说明）

本仓库是 **[huaotem-bot/GeZi-downloader](https://github.com/huaotem-bot/GeZi-downloader)（原作者：Yi Yuan / 七十鸽）** 的衍生分支。

**上游项目的一切著作权与贡献归原作者所有。** 本仓库保留上游的 AGPL-3.0 许可与全部原始版权声明，
仅在此之上新增百度网盘支持与若干修复。向原作者致以最诚挚的谢意 —— 没有上游项目就没有本仓库。

本分支相对上游的新增/改动：

| 项 | 说明 |
|---|---|
| **新增百度网盘支持** | 完整实现 `src/GeZi.Providers/Baidu/`：分享解析、目录浏览、提取码校验、免转存直链、转存兜底与副本清理、WebView2 内嵌登录 |
| **百度分享协议真机重校** | 2026-12-01 在真实登录态上逐端点对照官方前端，替换掉已被风控硬拦的 `/share/init`，改用 `/share/list` 双形态 + `/share/verify`（详见 [docs/MULTI-PAN.md §3.5](docs/MULTI-PAN.md)） |
| **百度契约测试** | 新增 `tests/GeZi.SelfTest/BaiduContractTest.cs`，用 mock 服务器把请求形态钉死，防止协议回退 |
| **响应体手动解压** | 修复 `AutomaticDecompression` 遇到「声明 gzip 实则非 gzip」的风控页时抛「解码时找到无效数据」并盖掉真实 HTTP 状态码的问题 |
| **修复 CI 恒红** | 上游 CI 用 `dotnet restore GeZi.slnx`，但 `.slnx` 需 .NET 9+ SDK，.NET 8 SDK 直接报 `MSB4068` ⇒ Restore 必挂。改为按 `.csproj` 构建，.NET 8 即可跑通 |
| **清理编译警告** | 消除上游遗留的 3 处 `CS1998`（`async` 无 `await`），恢复「0 警告 0 错误」门禁 |
| **仓库归属** | 「检查更新」与「关于」窗口的仓库地址改指本仓库；上游地址在致谢里保留 |

> ⚠️ 本仓库**不包含任何使用者的账号信息**。账号档案（`accounts/`）、配置（`GeZi.config.xml`）、
> 运行状态（`GeZi.state.json`）与日志（`*.log`）均已在 `.gitignore` 中排除，从未进入版本库。

---

<p align="center">
  <img src="src/GeZi/Resources/app-logo.png" width="120" alt="鸽子下载">
</p>
<p align="center">
  <img src="https://img.shields.io/github/repo-size/lanshaowei/Downloader?style=social" alt="Repo Size">
  <img src="https://img.shields.io/github/license/lanshaowei/Downloader?style=social" alt="License">
  <img src="https://img.shields.io/github/stars/lanshaowei/Downloader?style=social" alt="Stars">
</p>

---

## ✨ 功能特性

### 下载
- **统一共写落盘**：所有连接写同一个文件，自动适配固态盘与机械盘（机械盘走大批量写合并，磁头友好）
- **高并发多连接**：单文件最高 4096 条连接，按文件大小自动计算合适的并发
- **每网盘独立连接预算**：夸克 512 / UC 256 / 阿里云盘 64 / 迅雷云盘 16，按各家服务端实测拐点取默认值
- **三档性能模式**：标准 / 输出 / 超载，一键切换单文件并发上限（512 / 1024 / 3000）
- **断点续传**：中途暂停、软件重启、直链失效，都能接着下，不会从头重下（免转存任务同样支持）
- **限速自适应**：被服务端限流时自动退避，空闲后自动恢复
- **取消即清理**：取消任务会立刻删除本地残留（想保留进度请用「暂停」）

### 解析与登录
- **分享链接解析**：支持五网盘分享链接（含带口令的链接），按域名自动判断网盘
- **免转存直链**：文件右键可选「免转存下载」，不占用网盘空间
- **二维码识别**：分享页只给二维码图片时，可截图识别（Ctrl+V / 选文件 / 拖拽）
- **扫码登录**：内置 OpenSSL 通道完成扫码登录与账号信息获取
- **多账号**：可保存多个账号，一键切换；账号档案按网盘隔离

### 多网盘
统一在 `IPanProvider` 之下，新增网盘不影响下载引擎：

| 网盘 | 免转存 | 状态 |
|---|---|---|
| 夸克网盘 | ✅ | 已上线 |
| UC 网盘 | ✅ | 已上线 |
| 阿里云盘 | ❌ | 已上线 |
| 迅雷云盘 | ❌ | 已上线 |
| 百度网盘 | ⚠️ 优先免转存，失败回退转存 | 已上线 |

**怎么用**：设置页「网盘线程设置」可分别调各家并发；主界面粘分享链接 → 解析。
程序按域名自动判断网盘。

> **百度网盘的特别说明**（2026-11-30 新增，协议来源 refs/LinkSwift）：
> ① 登录点「内嵌登录」即可 —— 软件内开百度网盘，登录成功后**自动捕获整串 Cookie**（含 BDUSS / BDCLND / BAIDUID）并做真实接口校验；也可手动粘贴（只粘 BDUSS 会取不到 bdstoken，见下）；
> ② 取链**优先免转存**（`/api/sharedownload`），拿不到就自动回退「转存到自己网盘再取链」，下载完成后清理副本；
> ③ 直链下载的 UA 必须是 `pan.baidu.com`，用浏览器 UA 会被服务端 403（>50MB 尤其明显）；
> ④ 免费账号直链限速严重，多连接无收益且易触发风控，所以默认只给 8 条连接、整网盘预算 64 条。

> 详见 [docs/MULTI-PAN.md](docs/MULTI-PAN.md) —— 含**实测数据**（UC 的 CSRF 机制、
> 阿里协议验证、三域名 TLS 可达性）以及如何用你自己的账号一键验证。

### 体验
- **边下边播**：未下完也能用 VLC 播放已下载部分
- **深色模式**：亮色 / 深色 / 跟随系统
- **托盘常驻 + 悬浮小窗**：关掉主窗口也继续下载
- **导出直链**：纯直链 / curl / aria2c 三种格式
- **拖拽添加**：支持拖拽链接、文件到窗口

---

## 🖥 系统要求

| 项 | 要求 |
|---|---|
| 操作系统 | **Windows 10 1903+ / Windows 11**（推荐）<br>Windows 8.1 / Windows 7 SP1 理论可用，需自行安装 .NET Framework 4.8 |
| 运行时 | **.NET Framework 4.8**（Win10 1903 起系统内置） |
| 播放器（可选） | **VLC** —— 仅边下边播功能需要 |
| 架构 | x64 |

> ⚠️ **本软件仅支持 Windows**，不支持 Linux / macOS。
> （UI 基于 WPF、运行时为 .NET Framework，两者均为 Windows 独占。）

---

## 🚀 使用

### 方式一：下载发行版（推荐）

1. 从 [Releases](https://github.com/lanshaowei/Downloader/releases) 下载 `GeZi-v2.4.4-win-x64.zip` 并解压到任意目录
2. 双击 `GeZi-download.exe` 即可运行
3. 若系统缺少 .NET Framework 4.8，Windows 会弹窗提示，按引导安装即可

> 无需安装 Python —— 扫码登录所需的 OpenSSL 已内置于 `lib/OpenSSL/` 目录。
>
> 尚未提供发行版时，可直接从源码构建（方式二），或到**上游**
> [huaotem-bot/GeZi-downloader/releases](https://github.com/huaotem-bot/GeZi-downloader/releases) 取用。

### 方式二：从源码构建

```bash
# 1. 克隆仓库
git clone git@github.com:lanshaowei/Downloader.git
cd Downloader

# 2. 构建（Release）
dotnet build src/GeZi/GeZi.csproj -c Release

# 3. 运行
src/GeZi/bin/Release/net48/GeZi-download.exe
```

> ⚠️ **关于 `GeZi.slnx`**：仓库里提供了 XML 格式的方案文件，但 **.slnx 需要 .NET 9+ SDK**
> 才认（.NET 8 SDK 会直接报 `MSB4068: 无法识别元素 <Solution>`）。
> 因此上面给的是**按项目构建**的写法 —— .NET 8 SDK 就能跑，
> 且 `GeZi.csproj` 会自动带上 `GeZi.Core` / `GeZi.Providers` / `GeZi.DownloadEngine` /
> `GeZi.Application` 四个依赖项目。
> 装了 .NET 9+ SDK 的话，`dotnet build GeZi.slnx -c Release` 也可以。

**依赖说明** —— 除一个包外，其余第三方库均以固化 DLL 形式随仓库分发：

| 依赖 | 形式 | 说明 |
|---|---|---|
| ZXing.Net / OpenSSL | 固化 DLL（`lib/`） | 无需还原 |
| **Microsoft.Web.WebView2** | **NuGet 包** | 多网盘内嵌登录用，`dotnet build` 会自动还原（需联网一次） |

> 自 2.4.0 起不再是「零 NuGet」：引入 WebView2 是为了在程序内打开网盘官方登录页、
> 自动获取 Cookie（UC/阿里/迅雷没有可用的扫码登录接口）。
> 代价是构建时需要能还原这一个包；**运行时**不打包 WebView2 Runtime，
> 机器上缺失时内嵌登录会自动降级为手动粘贴，程序照常可用。

### 方式三：开发、测试与打包

```bash
# 1. 全量重建（要求 0 警告 / 0 错误）
dotnet build src/GeZi/GeZi.csproj -c Release -t:Rebuild -p:TreatWarningsAsErrors=true

# 2. 跑自测（零额外依赖的控制台断言，退出码 0 = 全过）
dotnet run --project tests/GeZi.SelfTest/GeZi.SelfTest.csproj -c Release

# 3. 打包发布产物（含 LICENSE / SHA256SUMS.txt / sbom.json）
python tools/package_release.py --from-build --out artifacts
```

- `tests/GeZi.SelfTest`：覆盖连接预算分配、路径预检、慢连接看门狗、DPAPI 加解密、残留清理、诊断包。
- `.github/workflows/build.yml`：CI 门禁 = 0 警告 0 错误 + 自测全过 + 可打包。
- 详细说明见 [docs/TESTING.md](docs/TESTING.md) 与 [docs/RELEASE-CHECKLIST.md](docs/RELEASE-CHECKLIST.md)。

---

## 🧱 项目结构

```
GeZi/
├── src/
│   ├── GeZi/                     # 主程序（WPF 界面层）
│   │   ├── MainWindow.xaml(.cs)  # 主窗口
│   │   ├── Resources/            # 主题色、样式、图标
│   │   │   ├── Colors.Light.xaml # 亮色配色（36 个键）
│   │   │   ├── Colors.Dark.xaml  # 深色配色（与亮色键一一对应）
│   │   │   └── ...
│   │   └── ...
│   ├── GeZi.Application/         # 应用服务层
│   ├── GeZi.DownloadEngine/      # 下载引擎（调度、并发、落盘、续传）
│   ├── GeZi.Providers/           # 五网盘 Provider
│   └── GeZi.Core/                # 核心逻辑（无 UI 依赖，可单独复用）
│       ├── Api/                  # 五网盘 API 客户端
│       ├── Support/              # 连接预算、慢连接看门狗、二维码等工具
│       ├── lib/ZXing/            # 固化的 ZXing DLL（二维码解码）
│       └── lib/OpenSSL/          # 固化的 OpenSSL 3.5.7（扫码登录通道）
├── tests/GeZi.SelfTest/          # 零 NuGet 自测宿主（控制台断言 + 退出码）
├── tools/package_release.py      # 发布打包：白名单 + LICENSE + 校验和 + SBOM
├── docs/                         # 测试说明 / 发布清单 / 多网盘实测
├── .github/workflows/build.yml   # CI 门禁（构建 + 自测 + 打包）
├── LICENSE                       # AGPL-3.0
└── THIRD-PARTY-NOTICES.md        # 第三方组件声明
```

---

## 📜 许可证

本项目以 **GNU Affero General Public License v3.0** 发布，详见 [LICENSE](LICENSE)。

```
Copyright (C) 2026  Yi Yuan

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU Affero General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU Affero General Public License for more details.
```

这意味着：你可以自由使用、修改、分发本软件，
但**任何分发（含修改版）都必须同样以 AGPL-3.0 开源**，并提供完整源代码。

> 本仓库为上游 [huaotem-bot/GeZi-downloader](https://github.com/huaotem-bot/GeZi-downloader) 的衍生分支。
> 上述版权声明属于**原作者 Yi Yuan**，本仓库予以完整保留；
> 本分支新增的百度网盘实现与相关改动同样以 AGPL-3.0 发布，作者为 **lanshaowei**。

> ⚠️ AGPL-3.0 比 GPL-3.0 多一条：**如果你把修改版部署成网络服务供他人使用，
> 也必须向这些使用者提供完整源代码**（第 13 条）。桌面软件通常不触发这条，
> 但自建在线解析服务会触发。

### 为什么是 AGPL-3.0

上游项目 [huaotem-bot/GeZi-downloader](https://github.com/huaotem-bot/GeZi-downloader) 本身即以 AGPL-3.0 发布，
其多网盘协议实现参考了同样以 AGPL-3.0 发布的开源项目
（[LinkSwift](https://github.com/hmjz100/LinkSwift)、
[YunX](https://github.com/CYQawa/YunX)、
[wenxi](https://github.com/z7786/wenxi)）。
AGPL-3.0 与 GPL-3.0 是**单向兼容**的：GPL 代码可以并入 AGPL 工程，反之不行。
把许可证统一切到 AGPL-3.0，才能合法地复用这些项目的实现经验。

本分支沿用上游的 AGPL-3.0，未作任何变更 —— 衍生分支同样受 AGPL-3.0 约束，
同样需要以 AGPL-3.0 开源并提供完整源代码。

### 第三方组件

本项目使用了以下第三方开源组件，详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)：

| 组件 | 许可证 |
|---|---|
| ZXing.Net | Apache-2.0 |
| OpenSSL | Apache-2.0 |

---

## ⚠️ 免责声明

1. 本项目**仅供学习与技术研究**使用。
2. 本项目通过调用**网盘的非公开接口**实现功能，可能随服务端变更而失效。
3. 请勿将本软件用于**商业用途**，或用于**侵犯他人版权 / 违反服务条款**的行为。
4. 使用者应自行承担因使用本软件产生的一切后果，作者不承担任何责任。
5. 下载的内容版权归原权利人所有，请遵守相关法律法规。

---

## 🙏 致谢

### 原始作者

本项目的一切基础来自 **[huaotem-bot/GeZi-downloader](https://github.com/huaotem-bot/GeZi-downloader)**（作者：**Yi Yuan / 七十鸽**）——
整体架构、UI、下载引擎、多网盘 Provider 的骨架都出自该仓库。
本仓库是它的一个衍生分支，**再次向原作者致以最诚挚的谢意**：没有上游项目，就没有本仓库。

### 协议实现参考（对齐公开协议，未复制源代码）

| 参考项目 | 许可证 | 参考了什么 |
|---|---|---|
| [LinkSwift](https://github.com/hmjz100/LinkSwift) | AGPL-3.0 | **百度网盘**整体协议：PCS 直链、免转存取链（`/share/tplconfig` + `/api/sharedownload`）、直链下载 UA 必须为 `pan.baidu.com`、分享短码的两种形态 |
| [wenxi（文析助手）](https://github.com/z7786/wenxi) | AGPL-3.0 | **阿里云盘**设备会话签名（secp256k1）、分享列目录与转存路径、**迅雷**协议常量与登录流程 |
| [YunX（云析）](https://github.com/CYQawa/YunX) | AGPL-3.0 | **迅雷**接口路径与错误处理、下载引擎的**弹性分块调度**（尾部片长下限 64KB）与慢连接抢占 |
| [网盘直链下载助手](https://github.com/syhyz1990/baiduyun) | AGPL-3.0-or-later | 油猴脚本，**网盘直链**获取思路的上游源头（LinkSwift 即基于它修改而来） |
| [QuarkDownloader](https://github.com/H1d3rOne/QuarkDownloader) | 见其仓库 | 夸克客户端**伪装 UA** 的取值方式与直链导出命令格式（aria2c / curl） |
| 百度网盘官方 Web API 与分享页前端 JS | 服务方专有 | 2026-12-01 真机对照时的**参数集权威来源**（`/share/list` 双形态、`fid_list` 纯数字数组、`extra.sekey` 的有无规则） |

> 📌 以上均为**协议层面的对标**：只依据其公开文档、接口行为与实现经验，
> **未复制其源代码**；本仓库的代码结构、错误处理、并发与清理策略均按 GeZi 自身架构编写。
> 其中 LinkSwift / wenxi / YunX 与本项目同为 AGPL-3.0，许可兼容。

### 第三方组件与工具

- [ZXing.Net](https://github.com/micjahn/ZXing.Net/)（Apache-2.0）—— 二维码解码
- [OpenSSL](https://www.openssl.org/)（Apache-2.0）—— 扫码登录的 TLS 通道
- [Microsoft.Web.WebView2](https://github.com/MicrosoftEdge/WebView2Samples)（MIT）—— 内嵌登录
- [Python](https://www.python.org/) 社区 —— 打包脚本与工具链
- aria2 / curl / wget2 等通用下载器的公开文档 —— 分片调度与并发策略对标

完整清单见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

---

## ☕ 赞赏支持

本项目基于 [huaotem-bot/GeZi-downloader](https://github.com/huaotem-bot/GeZi-downloader) 开发。

**下列赞赏码属于原作者（Yi Yuan / 七十鸽）**，扫码的赞赏将直接支持上游项目的持续维护 —— 欢迎优先支持原作者。

<p align="center">
  <img src="GeZi.png" width="260" alt="赞赏码（原作者）">
</p>
