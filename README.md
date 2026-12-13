# 邻控 · LanRemote (`v0.7.0`)

<p align="center">
  <strong>纯局域网 · 零云端 · 高帧率 · 端到端加密的 Windows 远程桌面控制与协同工具</strong>
</p>

<p align="center">
  <img alt="Platform" src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D4?style=flat-square&logo=windows" />
  <img alt="Runtime" src="https://img.shields.io/badge/.NET-10.0%20WPF-512BD4?style=flat-square&logo=dotnet" />
  <img alt="Network" src="https://img.shields.io/badge/Network-LAN%20Only%20(Zero%20Cloud)-10B981?style=flat-square" />
  <img alt="FPS" src="https://img.shields.io/badge/Video-Up%20to%20120%20FPS%20DXGI-F59E0B?style=flat-square" />
  <img alt="Security" src="https://img.shields.io/badge/Security-TLS%20%2B%20HMAC%20%2B%20DPAPI-3B82F6?style=flat-square" />
</p>

**邻控（LanRemote）** 是一款完全基于本地局域网运行的高性能 Windows 远程控制桌面客户端。它**不依赖任何云端服务器、中继节点或第三方账号**，所有设备发现、加密配对、高刷桌面流、多机低延迟音频、双向跨机文件剪贴板与局域网版本同步均直接在内网点对点直连完成。

---

## 目录

- [核心亮点](#核心亮点)
- [与传统远控方案对比](#与传统远控方案对比)
- [功能全景详解](#功能全景详解)
  - [1. 零云端安全信任与网络边界](#1-零云端安全信任与网络边界)
  - [2. 最高 120 FPS DXGI 硬件采集与智能画质联动](#2-最高-120-fps-dxgi-硬件采集与智能画质联动)
  - [3. 真全屏沉浸控制与专业级操作体验](#3-真全屏沉浸控制与专业级操作体验)
  - [4. 多机实时 WASAPI 音频混音](#4-多机实时-wasapi-音频混音)
  - [5. 拖拽直传与双向跨机 Ctrl+V 文件粘贴](#5-拖拽直传与双向跨机-ctrlv-文件粘贴)
  - [6. 跨网段自动探测与 Wake-on-LAN 唤醒](#6-跨网段自动探测与-wake-on-lan-唤醒)
  - [7. 一键局域网 OTA 同步更新](#7-一键局域网-ota-同步更新)
- [快捷键速查表](#快捷键速查表)
- [系统要求与快速上手](#系统要求与快速上手)
- [从源码编译与发布](#从源码编译与发布)
- [目录结构](#目录结构)
- [排障与日志](#排障与日志)
- [后续演进路线](#后续演进路线)
- [使用许可](#使用许可)

---

## 核心亮点

- **零云端纯内网**：设备发现、证书交换与音视频/控制流 100% 驻留局域网私网（`10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`），从协议层隔离公网风险。
- **最高 120 FPS 硬件加速桌面流**：自动探测物理显卡，启用 DXGI Desktop Duplication + 局部脏矩形增量刷新 + 零分配画布直刷；`1080p Q92` 实测四核分带编码仅 **`2.1~3.0ms`**、并行解码约 **`2.6~3.3ms`**、画布上屏约 **`0.7ms`**；结合多核查表并行双线性缩放，**4K 降采样输出 `1080p` 并完成 4 核条带编码实测仅 `~4.7ms`**，端到端从容支撑 60 / 90 / 120 FPS 高刷控屏。
- **零延迟手感调优与抗漂移音频**：游戏级鼠标移动去重合并 + **4ms 尾帧终末坐标补偿**，既降低高回报鼠标 75%+ 小包负载又确保悬停像素零偏差；音频搭载 **C0 连续迟滞重采样时钟补偿**，多机同步混音长时播放无频偏跳音。
- **顶级防误触与系统热键透传**：默认**长按 `Esc` 1 秒退出**（短按直接透传远端，再也不会因按 `Esc` 关远端弹窗而意外退控）；低级键盘钩子精准透传 `Win+E`、`Win+D`、`Alt+Tab` 且彻底屏蔽本机中文输入法吞键。
- **多显示器自由切换与拼接**：控制端顶栏支持在远端多块物理显示器之间热切换，并支持“全部显示器拼接”全景视图，坐标实时重映射。
- **远端隐私黑屏护盾**：基于 Windows 10 2004+ `WDA_EXCLUDEFROMCAPTURE` + DXGI 穿透，一键使被控电脑物理屏幕变黑防旁人偷窥，而控制端依然正常显示画面（非 DXGI 模式下自动安全拦截防止误黑屏）。
- **多机同步低延迟音频混音**：控制多台主机时，可同时实时混音收听全部未静音被控端系统声音，支持 5.1/7.1 多声道自动下混与抗抖动快追，并可单窗口独立静音。
- **真无缝双向文件与剪贴板协同**：支持向远控窗口直接**拖拽文件上传**、**本机 → 远程 `Ctrl+V` 粘贴**、以及**远程 → 本机 `Ctrl+V` 直接拉取粘贴文件**；全链路 128 KiB 分块加密 + SHA-256 校验 + 断点续传。
- **离线卡片保留与 WOL 一键唤醒**：自动记录已配对主机网卡 MAC 与 GPU 硬件摘要；设备离线时保留卡片并支持广播 **Wake-on-LAN** 魔术包一键开机。
- **一键局域网自更新（OTA）**：主控端更新新版本后，点击右上角一键同步，自动加密校验分发给局域网内全部在线已配对主机并热重启。

---

## 与传统远控方案对比

| 维度 | 传统云端远控工具 | 邻控（LanRemote） |
| :--- | :--- | :--- |
| **网络架构** | 依赖公网账号与云服务器信令/中继 | **纯局域网直连，无任何云端依赖与账号注册** |
| **内网延迟与帧率** | 常见免费档限制 30 FPS / 限速画质 | **支持 1080p@120FPS / 2K@90FPS / 4K@30FPS 智能联动** |
| **高刷多屏与光标** | 多屏/高刷或光标形状需付费或卡顿 | **原生多屏热切与拼接、系统光标形状语义低开销同步** |
| **多机声音监控** | 多窗口通常仅保留焦点音或延迟积压 | **多路 WASAPI 实时混音 + 独立静音 + 高水位防积压** |
| **跨机文件粘贴** | 多需打开专用传输面板 | **支持拖拽直传 + 双向桌面/文件夹直接 `Ctrl+V` 互贴** |
| **防误关与隐私** | 单击 `Esc` 易误退、隐私屏常需装驱动 | **长按 `Esc` 防误关 + 原生无驱动隐私黑屏 + 系统快捷键直达** |
| **内网多机升级** | 需逐台手动拷包安装 | **SHA-256 + TLS 鉴权的一键局域网 OTA 批量更新重启** |

---

## 功能全景详解

### 1. 零云端安全信任与网络边界
- **双向设备证书 + HMAC 挑战**：每台安装实例独立生成设备 ID 与自签 X.509 证书，通过 16 位一次性配对码结合双方随机数完成 HMAC-SHA256 双向认证；配对密钥使用当前 Windows 用户 **DPAPI** 加密保存于 `%LOCALAPPDATA%\LanRemote`。
- **独占控制权租约（Control Lease）**：同一台被控端同一时间仅授予一个控制端操纵权限；新控制端接入时旧控制租约自动优雅撤回。
- **严格私网防火墙策略**：
  - `UDP 39517`：同网段发现与跨网段私网点对点探测。
  - `TCP 39518`：TLS 1.2/1.3 加密探测、配对、保活回连、控制、音视频流及文件传输通道。
  - 防火墙默认放行 `LocalSubnet` 与 RFC1918 私网段，屏蔽公网入站。

### 2. 最高 120 FPS DXGI 硬件采集与全链路性能引擎
- **硬件探测与自动加速**：自动枚举本机 GPU（`GpuAdapterDetector`），优先启用 DXGI Desktop Duplication 零拷抓屏，并在无交互桌面或受限输出下无缝切换至 GDI 兼容采集。
- **多核并行缩放与分带编解码**：利用多线程按 8px MCU 边界分带并行 `WicJpegEncoder` 编码与 `WriteableBitmap` 零分配后台直刷解码；跨分辨率缩放时采用预计算水平查找表（LUT）+ 多核并行行双线性插值并维护分辨率基线，实现 4K 屏输出 1080p 依然保持 4 核分带高刷（仅约 `4.7ms`）；静态与微动桌面自动只传局部脏矩形。
- **零清零税与时间门控抽检**：`RemoteWireProtocol` 对音视频包分别采用 `ArrayPool` 合并发包与零冗余内存清零策略，大幅降低 120 FPS 下的内存写带宽与 GC 抖动；光学防嵌套信标扫描在正常态按 **250ms 时间门控**抽检（占单核 CPU `< 1%`），疑似嵌套时毫秒级切回逐帧熔断。
- **画质 × 帧率双向智能联动（`VideoProfilePolicy`）**：
  - **1080p（Q92）**：默认满血解锁至 **120 FPS**；
  - **2K（Q92）**：智能锁定至高流畅 **90 FPS**（切 120 帧自动提示并联动至 1080p）；
  - **4K（Q90）**：在原生 4K 屏下稳态锁定 **30 FPS**（若被控端原生分辨率低于 4K，会自动放开帧率限制避免无谓降帧）。
- **轻量鼠标节流与尾帧精准补偿**：对高速鼠标移动事件进行同像素去重与 `3.5ms` 节流合并，并通过 `4ms` 单次尾帧定时器保证指针停驻的最后一个像素坐标零偏差直达远端。

### 3. 真全屏沉浸控制与专业级操作体验
- **无黑边真全屏 · 双击顶栏缩放与拖动**：全屏控制时隐藏系统标题栏；顶部默认自动收起仅保留居中**极细胶囊呼吸指示条**，鼠标移至顶部自动浮现，离开后自动隐藏。在悬浮条空白区域**双击**即可缩小窗口（同时顶栏自动固定在窗口最顶部并支持按住空白区拖动及四边调大小）；窗口化下再次**双击顶栏**即可瞬间切回真全屏。低频控制项折叠入右侧 **「更多 ▾」** 浮窗，视觉零遮挡。
- **左上角等宽数字 HUD**：支持 **详细**（`FPS · 画质 · RTT 延迟(ms) · 带宽(Mbps) · GPU`）/ **极简**（`FPS · RTT`）/ **隐藏** 三态循环切换，采用 `Consolas` 等宽字符与深色半透明胶囊，数字变化零横向抖动。
- **轻量化光标形状同步**：被控端低频率轮询系统标准光标句柄（`arrow`、`ibeam`、`hand`、`wait`、`size*` 等），零像素回传即可让本机鼠标在悬停输入框/超链接/窗口边缘时实时变换形状。
- **本机截图自由切换**：控制窗口**默认允许**本机微信/QQ/系统截图工具直接截取远控画面；如需防止截图泄露或防止特殊场景嵌套，可在 **「更多 ▾」** 菜单一键切换为本机硬件防抓屏保护（也可在设置中心设为默认开启）。

### 4. 多机实时 WASAPI 音频混音与连续漂移补偿
- 被控端通过 `WasapiLoopbackCapture` 捕获系统声卡回环音频，支持 16/24/32-bit PCM、32-bit Float 及 5.1/7.1 多声道自动立体声下混，使用 `ArrayPool` 单包紧凑发送。
- 控制端通过全局单例 `RemoteAudioMixerPlayer` 对多路远控音频流进行高优先级混音播放，结合 `[24ms, 36ms]` **迟滞区间连续重采样时钟微调**（最大 `±0.6%` 人耳无感动态步长平滑吸收跨机声卡晶振频差，消除长期运行导致的离散跳变杂音）及 `70ms` 高水位硬保护防积压。

### 5. 拖拽直传与双向跨机 `Ctrl+V` 文件粘贴
- **拖拽上传**：直接从本机桌面或文件管理器拖入单个或多个文件落入远程控制窗口，即可选择目标盘符目录高速分块发送。
- **本机 → 远程 `Ctrl+V`**：在本机复制单个或多个文件后，切到远程控制窗口内的目标磁盘文件夹或桌面按 `Ctrl+V`，即刻推送并直达该远程文件夹。
- **远程 → 本机 `Ctrl+V`**：在被控电脑复制文件或完整多层文件夹后，回到本机桌面或资源管理器按 `Ctrl+V` 即可直接粘贴拉取到本地（中小批量文件自动预取进入本机剪贴板，也支持顶部点击 **「保存远程文件」** 选择保存目录）。
- **可靠传输底座**：基于 `PrioritizedStreamWriter` 严格四级优先级调度保障文件大流量传输绝不卡死键盘鼠标和声音流；支持 128 KiB 分块、SHA-256 校验与同名安全防覆盖。

### 6. 跨网段自动探测与 Wake-on-LAN 唤醒
- **无需手填 IP**：`PeerDiscoveryService` 与拓扑规划器综合本机路由表、ARP 邻居表、活跃网络连接、网卡 DNS/DHCP/网关、多跳 TTL 1~5 路由追踪与 NAT-PMP 探测，自动流式覆盖同网段与跨网段私网设备。
- **非对称 NAT 自动回连**：若两台电脑分别处于上下级路由/不同子网且仅单向可通，一侧配对成功后双方自动维持双向安全回连通道，两端卡片均可直接双击远控。
- **离线卡片与 WOL 唤醒**：配对成功后即使主机关机或休眠，设备卡片仍会保留在列表并标注 **「离线」**，展示其显卡与 MAC 摘要；点击 **「局域网唤醒 (WOL)」** 即可广播 102 字节标准魔术包将其唤醒。

### 7. 一键局域网 OTA 同步更新
- 主控端在版本更新后点击顶部 **「一键同步版本」（`一键同步 v0.7.0`）**，程序会自动校验本机自包含可执行文件（SHA-256 + 版本号比对），过滤离线主机后并发通过 TLS 加密推送至局域网内全部在线已配对旧版本电脑。
- 接收端在隔离暂存目录完成哈希与签名/版本核验后自动平滑替换并重新拉起服务，保留原有配对信任与配置。

---

## 快捷键速查表

| 按键 / 组合键 | 行为说明 |
| :--- | :--- |
| **长按 `Esc`（1.0 秒）** | 退出当前远程控制窗口（默认防误触；顶部显示圆形/进度提示；可在「设置」改为单击退出） |
| **短按 `Esc`** | 在开启防误触时直接透传给被控电脑（用于关闭远程弹窗、退出游戏/视频全屏等） |
| **`Ctrl + Alt + Shift + Q`** | 立即强制退出当前远程控制窗口 |
| **`Win + E` / `Win + D` / `Win + R` 等** | 全局低级键盘钩子自动截获并透传给远端电脑（防止触发本机弹出与中文 IME 干扰） |
| **`Alt + Tab` / `Alt + Esc`** | 聚焦远程窗口时直接切换被控电脑的应用程序窗口 |
| **`Ctrl + V`** | 双向智能识别本地与远程文件剪贴板，支持跨机粘贴文件/文件夹与文本同步 |
| **顶栏「更多 ▾」内置指令** | 一键发送远端 `Ctrl + Shift + Esc`（任务管理器）、`Win + D`（显示桌面）或锁定远端电脑 |

---

## 系统要求与快速上手

### 系统要求
- **操作系统**：Windows 10 x64 版本 1809（Build 17763）或更高版本 / Windows 11 x64。
  - 注：硬件隐私黑屏护盾与窗口捕获排除特性需 Windows 10 2004（Build 19041）及以上版本；不支持 Windows 7 / 8 / 8.1，ARM64 暂未单独验收。
- **运行环境**：发布版 `LanRemote.exe` 已内置 `.NET 10` 自包含运行时，目标电脑无需提前安装额外环境，绿色单文件即点即用。

### 使用步骤
1. 将发布包中的 `LanRemote.exe` 拷入需要互控的每台 Windows 电脑并双击启动。
2. 首次点击顶部 **「一键配置并扫描」**（或弹窗提示中放行），确认 UAC 授权放行局域网私有网段端口（`UDP 39517` / `TCP 39518`）。
3. 在被控电脑打开 **「本机接入信息」** 查看当前一次性配对码；在控制电脑设备卡片点击 **「输入配对码」** 并输入该配对码建立信任。
4. 配对成功后卡片变为可用状态，点击 **「远程控制」** 或双击卡片即刻进入高刷控制画面！
5. **推荐在「设置」页面开启**「开机静默自动启动（最小化到系统托盘）」，并将常用电脑的接收路径按习惯定好，随时随地一键接入。

> **常用运维命令行**：
> - `LanRemote.exe --minimized`：静默启动直接最小化至右下角系统托盘（开机自启默认参数）。
> - 在 **「设置」→「以管理员身份重启」**：当需要远程操作远端 UAC 提权对话框、注册表或管理员终端时，建议在被控端以管理员权限运行邻控。

---

## 从源码编译与发布

本地开发构建需安装 **.NET 10 SDK**（Windows 桌面工作负载）与 Windows 10/11 SDK 环境。

### Debug / Release 编译
```powershell
dotnet build src/LanRemote.csproj -c Release
```

### 打包自包含压缩单文件 `LanRemote.exe`
```powershell
dotnet publish src/LanRemote.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:EnableCompressionInSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o src/bin/publish
```
生成的压缩单文件位于 `src/bin/publish/LanRemote.exe`（正式发行版亦可直接从仓库的 **GitHub Releases** 页面下载，GitHub Actions 会在打 Tag 时自动构建打包 `LanRemote-Windows10-11-x64.zip` 与 `SHA256SUMS.txt`）。

---

## 目录结构

```text
LanRemote-Windows10-11-x64/
├── .github/                               # CI/Release 自动构建打包流与 Issue 模板
├── docs/
│   └── MOBILE-APP-DESIGN.md               # 移动端 App 外网穿透与全触屏交互规划案
├── README.md                              # 项目说明文档
├── CHANGELOG.md                           # 版本演进记录
├── CONTRIBUTING.md                        # 贡献指南与 CLA 贡献者许可条款
├── SECURITY.md                            # 安全架构边界与漏洞私密披露策略
├── Setup-LanRemote-Firewall.ps1           # 独立的防火墙规则配置脚本
├── LICENSE                                # 个人非商业使用许可条款
├── COMMERCIAL-LICENSING.md                # 商业授权说明、场景对照与联系入口
├── COMMERCIAL-LICENSE-AGREEMENT-DRAFT.md  # 商业软件许可协议模板
├── THIRD-PARTY-NOTICES.md                 # 第三方依赖许可汇总
└── src/                                   # C# (.NET 10 WPF) 完整工程源码
    ├── LanRemote.csproj                   # 项目配置 (net10.0-windows10.0.17763.0 / x64)
    ├── app.manifest                       # PerMonitorV2 DPI 适配清单
    ├── Properties/AssemblyInfo.cs         # 版本号与程序集元数据
    ├── LanRemote/                         # UI 界面层 (XAML + Code-Behind)
    │   ├── App.cs                         # 单实例守卫与开机静默启动入口
    │   ├── MainWindow.xaml(.cs)           # 现代化工作台：设备/会话/传输历史/活动记录/设置
    │   ├── RemoteControlWindow.xaml(.cs)  # 沉浸式远控视图：真全屏/悬浮把/HUD/多屏/拖拽/键鼠
    │   └── ReceiveFolderWindow.xaml(.cs)  # 跨机文件粘贴目标浏览窗口
    ├── LanRemote.Models/                  # 协议数据模型与视图实体
    └── LanRemote.Services/                # 核心网络、加密、音视频采集、注入与存储引擎
        ├── DxgiDesktopDuplicator.cs       # DXGI Desktop Duplication 显卡桌面抓屏
        ├── WicJpegEncoder.cs              # 多核并行 WIC JPEG 编解码与脏矩形更新
        ├── VideoProfilePolicy.cs          # 画质与 30/60/90/120 FPS 联动策略矩阵
        ├── WasapiLoopbackCapture.cs       # 10ms 低延迟声卡系统音采集
        ├── RemoteAudioMixerPlayer.cs      # 多路混音器、多声道下混与高水位追帧
        ├── RemoteCursorMonitor.cs         # 系统光标句柄语义采集与同步
        ├── PrivacyShieldService.cs        # Win10 2004+ WDA_EXCLUDEFROMCAPTURE 隐私黑屏
        ├── RemoteInputInjector.cs         # Win32 SendInput 鼠标/系统组合键/快捷指令注入
        ├── RemoteClipboardCoordinator.cs  # 双向文件剪贴板监听与跨机粘贴协同
        ├── FileTransferSender/Receiver.cs # 128 KiB 分块加密传输、校验与断点续传
        ├── PeerDiscoveryService.cs        # 同/跨网段设备发现、ARP/路由/NAT-PMP 探测
        ├── PeerSessionService.cs          # TLS 双向鉴权监听、租约控制、媒体泵与 OTA 接收
        ├── RemoteControlClient.cs         # 客户端会话管理、RTT 测速与流量统计
        ├── AppUpdateService.cs            # 局域网自更新检验、打包定位与热替换重启
        ├── WakeOnLanService.cs            # MAC 探测与 102 字节 WOL 魔术包广播
        ├── AppPreferencesStore.cs         # preferences.json 持久化与注册表开机自启
        └── ActivityHistoryStore.cs        # 本地活动审计日志与文件收发历史存储
```

---

## 排障与日志

- **本地配置与信任存储位置**：`%LOCALAPPDATA%\LanRemote\`
  - `preferences.json`：偏好设置与接收路径配置
  - `activity-history.json` / `transfer-history.json`：操作审计记录与文件收发明细
  - `diagnostics.log`：连接握手、配对验证、防火墙或视频采集详细运行日志（不含任何配对码或私钥）
- **防火墙脚本日志**：`%ProgramData%\LanRemote\firewall-setup.log`。若将 `LanRemote.exe` 移动到新路径，建议在界面重新点击一次 **「一键配置并扫描」**，让入站规则刷新到新路径。
- **常见跨网段排查**：若处于无线路由器的 AP 隔离 / 访客网络模式下，交换机可能禁止内网主机互访，请确保所有互控主机关闭客户端隔离；双层路由仅单向互通场景，请先在能访问对方的主机发起配对，待双向回连建立后即可两端互通。

---

## 后续演进路线

- [ ] 引入可选硬件编码通道（NVENC / AMF / QuickSync H.264/HEVC 视频流），进一步降低高分辨率与全屏动态视频场景带宽占用
- [ ] **移动端 App 与外网加密接入**：支持外网 P2P 打洞 / 密文中继与竖屏单手双区/长按放大镜全触屏控制（详细架构见 [`docs/MOBILE-APP-DESIGN.md`](docs/MOBILE-APP-DESIGN.md)）
- [ ] 支持更细粒度的被控端权限分级（只读观摩模式 / 禁用对方剪贴板 / 文件只传不取）
- [ ] 支持远端 UAC 安全桌面在未提权启动情况下的系统服务守护穿透
- [ ] 完善高分辨率图标替换与可自定义的快捷键映射

---

## 使用许可与社区规范

- **个人非商业免费**：自然人个人和家庭自用、学习源码及非商业用途完全免费，详见 [`LICENSE`](LICENSE)。
- **商业授权必读**：公司、企业、组织内部运维部署、对外技术支持服务、分销或 OEM 集成必须事先取得书面商业授权；详尽场景划分、试用与咨询入口见 [`COMMERCIAL-LICENSING.md`](COMMERCIAL-LICENSING.md)，书面协议草案见 [`COMMERCIAL-LICENSE-AGREEMENT-DRAFT.md`](COMMERCIAL-LICENSE-AGREEMENT-DRAFT.md)。
- **开源贡献与 CLA**：向本仓库提交 Pull Request 前请务必阅读 [`CONTRIBUTING.md`](CONTRIBUTING.md) 中的贡献者许可协议条款。
- **安全与更新**：漏洞反馈规范请见 [`SECURITY.md`](SECURITY.md)；完整版本变更历史见 [`CHANGELOG.md`](CHANGELOG.md)。
- **第三方依赖**：.NET 10 运行时及相关组件受各自原始许可证约束，详见 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md)。
