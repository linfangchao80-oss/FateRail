<div align="center">
  <img src="ui-winui3/Assets/app-title.png" width="96" height="96" alt="星缘巡航 FateRail" />
  <h1>星缘巡航 · FateRail</h1>
  <p><b>《原神》×《崩坏：星穹铁道》多账号日常自动化调度助手</b></p>
  <p>WinUI 3 Fluent 2 桌面端 · 同源响应式 WebUI 远程控制 · 双游联跑队列 · 精细化 QQ 机器人通知</p>
</div>

---

## 下载与安装

前往 [**GitHub Releases**](https://github.com/linfangchao80-oss/FateRail/releases) 下载最新 Windows x64 安装包（`星缘巡航-V3.3.7-安装程序-x64.exe`）及 `SHA256.txt` 校验文件：

- 支持 **Windows 10 (19041+) / Windows 11 x64**，内置自包含 .NET 10 与 Windows App SDK 运行时，开箱即用。
- 安装包不包含任何个人账号、凭证、密钥或运行日志；重装或升级时自动保留已有账号配置与凭证库。

---

## 核心特性

- **双游统一调度与一键联跑**
  - 支持《原神》（联动 BetterGI）与《崩坏：星穹铁道》（联动三月七小助手 March7thAssistant）多账号自动切号、日常执行、凭证续期与跨游戏队列编排。
  - 支持自由选择联跑顺序（`原神 → 星铁` / `星铁 → 原神`）、一键重跑今天、补跑今日失败、跳过间隔与运行中暂停/跳过/紧急停止。
- **WinUI 3 + WebUI 双端统一 Fluent 2 视觉**
  - 原生 WinUI 3 Fluent 2 材质与语义令牌，**跟随系统深浅色自动切换**，采用低饱和度**暮岚蓝紫（Slate Indigo）**统一强调色。
  - WebUI 单文件内嵌托管，共享同一套 Fluent 2 变量体系与仿 WinUI 3 现代滑动开关，兼容电脑宽屏与手机竖屏远程操控。
- **定时计划与开机托盘自启**
  - 支持固定时间或随机时间窗口每日联跑，支持多附加时段与独立账号白名单；可配置开机仅驻留系统托盘。
- **精细化 QQ 机器人通知（6 项分类开关）**
  - 独立开关控制：队列启动提醒、单号完成通知、失败/异常/超时告警、单游戏批量/分游戏报告、双游联跑总汇总、手动停止/跳过通知；支持一键预设（全选 / 仅异常与汇总）。
  - AppSecret 与凭证均采用 Windows DPAPI / 独立凭证库加密存储，不以明文落盘。
- **原神统一启动参数与登录间隔保护**
  - 支持全局统一配置原神启动参数（内置 1080P 无边框一键预设），支持同账号最小登录间隔与账号间随机等待防风控策略。

---

## 仓库结构

```text
FateRail/
├── ui-winui3/          # WinUI 3 (Windows App SDK) 桌面端主程序、Fluent 2 Styles/Theme.xaml 与图标资产
├── web/                # 内嵌 ASP.NET Core Kestrel WebUI 服务端与单文件 Fluent 2 panel.html
├── core/               # 核心业务逻辑、跨游戏队列编排器、计划任务、QQ 推送与凭证规则
├── vault/              # 独立加密凭证库模块
├── lib/                # 原神凭证快照与窗口自动化 PowerShell 模块
├── StarRail/           # 崩坏：星穹铁道账号管理、切号与小助手交接脚本
├── core-tests/         # 核心单元测试
├── queue-tests/        # 队列编排与状态解析测试
├── installer/          # Inno Setup 6 安装脚本（Build-FateRail-V337.iss）与使用说明
└── build.ps1           # 本地发布脚本
```

---

## 从源码构建（Windows x64）

### 环境要求
- Windows 10 (19041+) / Windows 11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/)（含 Windows Desktop / Windows App SDK 工具链）
- [Inno Setup 6](https://jrsoftware.org/isinfo.php)（仅打包 `.exe` 安装程序时需要）

### 编译与测试

```powershell
# 编译 WinUI 3 桌面端与内嵌 WebUI（x64）
dotnet build ui-winui3\GenshinMulti.App.csproj -p:Platform=x64

# 运行队列编排测试
dotnet run --project queue-tests -c Release

# 发布自包含 Release 产物
dotnet publish ui-winui3\GenshinMulti.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:Platform=x64 -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true `
  -p:Version=3.3.7 -p:FileVersion=3.3.7.0 -p:InformationalVersion=3.3.7 `
  -o dist\app
```

---

## 免责声明

本项目仅供个人多账号切换与自动化研究学习使用，请遵守各游戏服务条款并合理使用；请勿在公共仓库或公开网络中暴露个人凭证快照、密钥文件或未受保护的 Web 控制端口。
