# 鸽子下载 · 飞牛版（GeZi for NAS）

> 把 [鸽子下载（GeZi）](https://github.com/huaotem-bot/GeZi-downloader)的下载引擎搬进 Docker，
> 跑在 NAS 上：**浏览器打开就是完整的多网盘下载器**，文件直接落在 NAS 的硬盘里。
> 夸克 / UC / 阿里云盘 / 迅雷云盘 · 分享解析 · 免转存直链 · 高并发多连接 · 磁力 BT · 断点续传。

[![License](https://img.shields.io/badge/license-AGPL--3.0-blue)](LICENSE)
[![Runtime](https://img.shields.io/badge/.NET-8.0-512BD4)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Platform](https://img.shields.io/badge/platform-Linux%20%7C%20fnOS%20%7C%20Docker-1c9d6e)](docs/deploy.md)
[![Upstream](https://img.shields.io/badge/upstream-huaotem--bot%2FGeZi--downloader-orange)](https://github.com/huaotem-bot/GeZi-downloader)

<p align="center">
  <img src="assets/screenshots/hero-tasks-dark.png" width="860" alt="任务页（深色主题）">
</p>

---

## 这是什么

一个跑在 NAS 上的**四网盘网页下载器**。在浏览器里粘贴夸克 / UC / 阿里 / 迅雷的分享链接，
解析、勾选文件、点下载——文件直接出现在 NAS 的下载目录里，手机、电视、其他设备立刻可访问。

- **服务端**：ASP.NET Core 8 容器，一个镜像搞定 Web 服务 + 下载引擎 + 内置 Transmission（磁力/BT）；
- **界面**：按原版 WPF 的设计令牌 1:1 复刻的 Web UI，亮色 / 深色主题，手机浏览器可用；
- **核心**：下载引擎与网盘协议层来自原项目源码，仅做 .NET Framework 4.8 → .NET 8 的平台移植。

<p align="center">
  <img src="assets/screenshots/download-light.png" width="430" alt="下载页（浅色）">
  &nbsp;
  <img src="assets/screenshots/download-dark.png" width="430" alt="下载页（深色）">
</p>
<p align="center">
  <img src="assets/screenshots/tasks-light.png" width="430" alt="任务页（浅色）">
  &nbsp;
  <img src="assets/screenshots/account.png" width="430" alt="账号页">
</p>
<p align="center">
  <sub>任务页支持单任务暂停/继续/取消，多任务自动排队；截图中的连接数、速度为演示数据。</sub>
</p>

---

## 致敬原作者

这个项目的**全部下载能力都来自 [huaotem-bot 的「鸽子下载（GeZi-downloader）」](https://github.com/huaotem-bot/GeZi-downloader)**，
在此向原作者致以最崇高的敬意。

原版是一个打磨得非常好的 Windows 桌面下载器，好在实处：

- **协议层是真的能打**：夸克 / UC / 阿里 / 迅雷四家的分享解析、免转存取直链、连接预算，
  都是按各家服务端实测拐点调出来的参数，不是纸上谈兵；
- **引擎考虑了真实的硬盘**：统一共写落盘自动适配固态与机械盘、机械盘自动压并发走合并写入、
  下载前空间检查——这些细节只有真的用它下过几百 GB 的人才会懂；
- **工程质量高**：0 警告 CI 门禁、零依赖自测宿主、发布包带校验和与 SBOM，AGPL-3.0 全量开源。

**我们完整保留了它的三层核心源码**（`GeZi.Core` 协议层 / `GeZi.Providers` 网盘层 /
`GeZi.DownloadEngine` 引擎层），移植过程中一条业务逻辑都没有改，只做了平台适配。
本仓库的全部价值，都建立在原作者的工作之上。

---

## 为什么没有 Windows 版

**因为不需要——前辈已经把 Windows 版做到很好了，我们没有理由再造一次轮子。**

原版基于 .NET Framework 4.8 + WPF，界面、托盘、悬浮窗、深色模式、边下边播一应俱全。
在 Windows 桌面上，它就是最好的选择，直接去
[原版 Releases](https://github.com/huaotem-bot/GeZi-downloader/releases) 下载即可。

本仓库填补的是另一块空白：**原版只能在 Windows 桌面上运行，而很多人的下载终点根本不是电脑。**

| | 原版（Windows） | 本项目（NAS / Docker） |
|---|---|---|
| 运行位置 | Windows 10/11 桌面 | NAS / 任意 Linux，Docker 容器 |
| 下载落盘 | 电脑硬盘 | **NAS 硬盘** |
| 使用方式 | 桌面客户端 | 浏览器（手机 / 电视 / 任何设备） |
| 常驻下载 | 需要电脑开机 | NAS 本来就 7×24 开机 |
| 磁力 BT | ❌ | ✅ 内置 Transmission |
| 访问控制 | 单机软件 | HTTP Basic Auth + 反代 TLS |
| 核心引擎 | GeZi 原版 | **同一套代码的 .NET 8 移植** |

---

## 初衷：为什么"下载到 NAS"值得单独做一个

用这类工具的人，基本是两种场景：

**一种是工作需要**——下文档、下软件、下安装包、下程序构建产物。这类文件体积不大，
下到电脑里马上就要用，**原版 Windows 桌面就是最优解**，没有任何改进空间。

**另一种是影音娱乐**——几 GB 到几十 GB 的剧集、电影、纪录片。这类下载真正想要的是：

- 文件直接躺在 NAS 的大硬盘里，而不是先占满电脑 SSD 再慢慢腾；
- 电脑可以关机睡觉，NAS 7×24 挂着慢慢下，第二天打开电视就能看；
- 下载完的资源全家都能看：电视、平板、手机，各取所需；
- 手机浏览器上点一下「下载」，回家文件已经在 NAS 里了。

前一种场景前辈已经做好了，后一种场景没人做——所以这个项目只做一件事：
**把同一套优秀的下载引擎，搬到本来就常开的 NAS 上。**

这也是"飞牛版"名字的由来：它最初是为 [飞牛 fnOS](https://www.fnnas.com/) 做的，
但实际上任何能跑 Docker 的 Linux（Debian / Ubuntu / 群晖 / 威联通……）都可以用，
部署方式见 [部署指南](docs/deploy.md)。

---

## 移植版做了什么

在"逻辑零改动"的前提下，围绕 NAS 场景补齐了服务端能力：

**平台移植**
- .NET Framework 4.8 / WPF → **.NET 8 / ASP.NET Core**；WPF 界面层换成等价的 Web UI
  （设计令牌取自原版 `Colors.Light/Dark.xaml`，视觉上尽量让原版用户无缝上手）；
- DPAPI 凭证保护 → AES-GCM + 密钥文件（`chmod 600`）；WinHTTP → SocketsHttpHandler（原生 HTTP/2）；
- 夸克扫码登录走纯托管实现生成 SVG 二维码（不依赖 OpenSSL Windows DLL）。

**NAS / 服务端场景**
- 🐳 一个镜像内置 **Transmission**：磁力 / BT 一并纳入同一个界面管理；
- 🚦 **任务排队**：同一时间只跑 N 个任务（可配），其余自动排队，前一个结束立刻接上；
- ⏸ **暂停即让路**：暂停的任务立刻归还连接与带宽名额，排队任务 0.5 秒接上；继续时从断点续传；
- 🔁 **断点续传加固**：位图与磁盘实际长度对齐（TrimToDisk），重启 / 换链 / 惩罚窗口后都接着下，不从头重下；
- 📶 **自适应并发**：全局连接闸门按利用率动态升降，被服务端限速时整队冷却并自动重试；
- 🩹 **降速自愈**：速度跌破阈值自动换新直链热切换（链接刷新闭包已接通引擎）；
- 🔐 **HTTP Basic Auth**：一个环境变量开启站点口令，配合反向代理 TLS 安全暴露公网；
- 📱 **响应式 Web UI**：≤860px 侧栏变抽屉，手机上完成解析 → 勾选 → 下载全流程。

**原版能力（保留）**
- 四网盘分享解析 / 免转存直链 / 取直链导出；多账号凭证加密存储；深色模式；
- 高并发多连接下载（单文件最高 512 连接，全局上限可调）；MD5/SHA256 校验。

---

## 快速开始

> 完整步骤、参数说明、反向代理与常见问题见 [部署指南](docs/deploy.md)。

```bash
# 1. 克隆并构建（首次构建约 3~5 分钟，多阶段构建产出约 90MB 镜像）
git clone https://github.com/zuodila/GeZi-fnos.git
cd GeZi-fnos

# 2. 修改 docker-compose.example.yml 中的下载目录，另存为 docker-compose.yml
cp docker-compose.example.yml docker-compose.yml
vim docker-compose.yml

# 3. 构建并启动
docker compose up -d --build

# 4. 浏览器打开
#    http://NAS的IP:8139  （账号页配置 Cookie / 扫码后即可使用）
```

**首次使用**：进入「账号」页，为夸克粘贴登录 Cookie（或扫码），其余网盘按提示配置
refresh_token / pan_token；回「下载」页粘贴分享链接即可解析下载。

### 关键环境变量

| 变量 | 默认 | 说明 |
|---|---|---|
| `GEZI_AUTH` | 空 | 站点口令 `用户名:密码`；**暴露到局域网/公网务必设置**，留空则不加密 |
| `GEZI_SECRET_KEY_FILE` | `/app/data/secret.key` | 凭证加密密钥位置；**必须与 data 卷同盘持久化**，否则容器重建后旧密文全部解不开 |
| `GEZI_DOWNLOADS_HOST` | 镜像内默认 | 下载目录在宿主机的路径（界面展示用），compose 里与 volumes 保持一致 |
| `GEZI_MAX_JOBS` | `1` | 同时下载的任务数；多余任务排队 |
| `GEZI_TOTAL_CONNS` | `600` | 全局连接上限（所有任务共享） |
| `GEZI_HEAL_FLOOR_KB` | `1536` | 降速自愈阈值（KB/s），跌破自动换链 |
| `GEZI_DEBUG` | 空 | 设为 `1` 打开分片级调试日志 |

### 端口

| 端口 | 用途 |
|---|---|
| `8139` | Web 界面 / API（compose 中可通过 `ASPNETCORE_URLS` 修改） |
| `51413` | Transmission BT 监听（host 网络下直接生效） |

---

## 已知限制（诚实版）

- **单连接速度由账号侧决定**：四家网盘都会按账号把带宽切碎（实测单连接从几 KB/s 到几百 KB/s
  不等），引擎能做的是用多连接把总吞吐堆上去、被限速后自动退避与换链——但堆不动账号的配额天花板。
- **磁力速度取决于网络环境**：DHT 引导与 HTTP tracker 在部分网络下不可达，能不能出速度看资源
  自带的 tracker（界面里「x 连接 · y 做种」就是判断依据）。
- **OpenSSL 扫码通道未迁移**：原版在 Windows 上通过内置 OpenSSL 完成 UC/阿里/迅雷的扫码登录，
  这条 Windows 专属通道没有移植；夸克扫码走纯托管实现，其余网盘在「账号」页粘贴凭证即可。
- **非公开接口会失效**：四家网盘的协议没有官方文档，服务端一改就可能坏——这同样适用于原版。
  遇到失效请先看原项目 [Issues](https://github.com/huaotem-bot/GeZi-downloader/issues)。

---

## 项目结构

```
GeZi-fnos/
├── GeZi.Core/              # 核心逻辑（来自原项目，逻辑零改动）
│   ├── Api/                #   四网盘 API 客户端
│   └── Support/            #   连接预算、慢连接看门狗、凭证保护等
├── GeZi.Providers/         # 四网盘 Provider（来自原项目）
│   └── Qr/                 #   扫码登录（Linux 下使用纯托管部分）
├── GeZi.DownloadEngine/    # 下载引擎（来自原项目：调度、并发、落盘、续传）
├── GeZi.Web/               # 本项目新增：ASP.NET Core 服务端 + Web UI
├── GeZi.Cli/               # 本项目新增：命令行入口
├── Compat/                 # 本项目新增：net48 → net8 兼容层
├── Dockerfile              # 多阶段构建（SDK 编译 + aspnet 运行时 + Transmission）
├── docker-compose.example.yml
├── docs/deploy.md          # 部署指南
├── LICENSE                 # AGPL-3.0（继承自原项目）
└── THIRD-PARTY-NOTICES.md  # 第三方组件声明（继承自原项目）
```

---

## 免责声明

1. 本项目**仅供学习与技术研究**使用，请勿用于商业用途。
2. 本项目通过调用**网盘的非公开接口**实现功能，可能随服务端变更而随时失效。
3. 本项目**不提供、不分发**任何受版权保护的内容；下载文件的版权归原权利人所有，
   使用者须自行确保遵守所在地的法律法规与网盘服务条款。
4. 因使用本项目产生的任何直接或间接损失，由使用者自行承担，作者不承担任何责任。
5. 完整声明见 [DISCLAIMER.md](DISCLAIMER.md)。

---

## 许可证

与原项目一致，本项目以 **GNU Affero General Public License v3.0** 发布，详见 [LICENSE](LICENSE)。

```
Copyright (C) 2026  Yi Yuan (GeZi-downloader 原项目)

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU Affero General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
```

> ⚠️ AGPL-3.0 第 13 条：如果你把修改版部署成**网络服务**供他人使用，
> 也必须向这些使用者提供完整源代码。自用 NAS 不受影响，自建在线解析服务会触发。

---

## 致谢

- [**huaotem-bot / GeZi-downloader**](https://github.com/huaotem-bot/GeZi-downloader) ——
  本项目的灵魂。没有原作者对四网盘协议的深耕和三年如一日的打磨，就没有这个仓库；
- 原项目在其开发中参考的开源实现
  [LinkSwift](https://github.com/hmjz100/LinkSwift)、
  [YunX](https://github.com/CYQawa/YunX)、
  [wenxi](https://github.com/z7786/wenxi)（协议实现经验，AGPL-3.0）；
- [Transmission](https://transmissionbt.com/) —— 磁力/BT 后端
  （选它而不是 aria2 的原因见 `docker-entrypoint.sh` 顶部注释）；
- [.NET](https://dotnet.microsoft.com/) 与 ASP.NET Core 团队。
