<div align="center">
  <img src="ui-winui3/Assets/app-title.png" width="96" height="96" alt="星缘巡航 FateRail" />
  <h1>星缘巡航 · FateRail</h1>
  <p><b>《原神》×《崩坏：星穹铁道》多账号日常自动化调度助手</b></p>
  <p>WinUI 3 Fluent 2 桌面端 · 同源响应式 WebUI 远程控制 · 双游联跑队列 · 精细化 QQ 机器人通知 · 全链路登录与进程保护</p>
</div>

---

## 下载与安装

前往 [**GitHub Releases**](https://github.com/linfangchao80-oss/FateRail/releases) 下载最新 Windows x64 安装包（`FateRail-V3.4.0-Setup-x64.exe`）及 `SHA256.txt` 校验文件：

- 支持 **Windows 10 (19041+) / Windows 11 x64**，内置自包含 .NET 10、Windows App SDK 与 PowerShell 7.7.1 运行时，开箱即用。
- 采用独立 `AppId` 与独立默认安装目录（`C:\Program Files\FateRail-V3.4.0`），与旧版完全并存；卸载时仅清理指向当前安装目录的计划任务。
- 安装包通过纯净包红线审计，不含任何个人账号、凭证、密钥、日志或测试夹具；迁移配置与凭证请参见随包 `使用说明.txt`。

---

## V3.4.0 核心特性

- **双游统一交互与实时主题热切换**
  - 原神账号页、星铁账号页、全局设置与「双游总览」全面统一为左侧 `NavigationView` + 右侧贴左自适应（`MaxWidth=1200`）Fluent 2 布局。
  - 支持在「双游总览 → 自动化」中切换 **深色 / 浅色 / 跟随系统** 实时热生效（同步更新主窗口、标题栏与全站弹窗），并监听系统深浅色切换。
  - 补齐「星铁设置」页（`StarRail.exe` 路径与全局默认三月七小助手实例管理）、星铁账号删除（写前备份、可选删快照）与单号启用/禁用（全链路过滤）。
  - 原神账号页支持「局部勾选批跑」（勾选持久化至 `out\full-run-ui\selected-ids.json`，不影响定时计划与双游联跑）。
- **统一登录失效保护与「掉线账号」管理**
  - 新增 `out\state\login-holds.json`（双副本 `.bak` 一致校验 + 防误删守卫），登录页/网络波动/普通超时不误判掉线，明确失效后暂停自动执行、保留原快照并通过独立加密镜像队列发送 QQ 掉线提醒。
  - 「双游总览 → 掉线账号」集中展示暂停与待验证账号，支持桌面端重新采集凭证后单次「验证并单独补跑」，通过核验自动解除暂停；Web 端严格限制为只读查看掉线状态。
  - 星铁在可信前台窗口与 UID 一致前提下支持本机简体中文 OCR 识别掉线提示（不上传任何图片）。
- **阶段超时、静默看门狗与进程所有权保护**
  - 「双游总览 → 自动化」提供「阶段超时」独立卡片，支持配置原神启动、登录核验、BetterGI 启动与双游静默超时。
  - 普通停止、超时、跳过、暂停与清理仅关闭核对过 PID、启动时间与路径的本轮已登记进程；托盘「紧急停止」保留全局关闭能力。
  - 凭证续期绑定运行令牌、报告摘要与入口摘要防伪防重入；星铁续期索引写入中断支持 `.index-txn` 事务安全重放；健康检查集成 `CommissionHealth` 委托资源精准体检。
- **配置防丢、跨进程互斥与精细化 QQ 推送**
  - 跨进程命名互斥锁 + 原子替换 + 乐观并发版本号（Revision）保护全部核心配置与账号清单。
  - QQ 机器人支持 6 项场景分类独立开关与预设，AppSecret 与凭证采用 Windows DPAPI / 独立凭证库加密存储。

---

## 仓库结构

```text
FateRail/
├── ui-winui3/          # WinUI 3 (Windows App SDK) 桌面端主程序、Fluent 2 主题与图标资产
├── web/                # 内嵌 ASP.NET Core Kestrel WebUI 服务端与单文件 Fluent 2 panel.html
├── core/               # 核心业务逻辑、跨游戏队列编排器、登录保护、进程归属与恢复引擎
├── vault/              # 独立加密凭证库模块（GameVault）
├── lib/                # 原神凭证快照、窗口自动化与统一登录保护 PowerShell 脚本
├── StarRail/           # 崩坏：星穹铁道账号管理、切号、本机 OCR 过期帧检测与小助手交接脚本
├── core-tests/         # 核心单元测试（251 项断言）
├── queue-tests/        # 队列编排、状态解析与 13 场景星铁模拟批跑测试
├── tests/              # xUnit 全量回归测试（165 项）与 7 套 PowerShell 专项回归测试
├── installer/          # Inno Setup 6 安装脚本（Build-FateRail-V340.iss）与使用说明
└── build.ps1           # 本地发布脚本
```

---

## 从源码构建与测试（Windows x64）

### 环境要求
- Windows 10 (19041+) / Windows 11 x64（星铁本机 OCR 回归需系统简体中文 OCR 组件）
- [.NET 10 SDK](https://dotnet.microsoft.com/)（含 Windows Desktop / Windows App SDK 工具链）
- PowerShell 7+
- [Inno Setup 6](https://jrsoftware.org/isinfo.php)（仅打包 `.exe` 安装程序时需要）

### 编译与全量测试

```powershell
# 编译 WinUI 3 桌面端与内嵌 WebUI（x64 Release）
dotnet build ui-winui3\GenshinMulti.App.csproj -c Release -p:Platform=x64

# 运行核心测试、队列测试与全量 xUnit 套件（165 项）
dotnet run --project core-tests -c Release
dotnet run --project queue-tests -c Release
dotnet test tests\GenshinMulti.Tests.csproj -c Release

# 运行星铁模拟批跑（13 场景）及 PowerShell 专项回归
pwsh -NoProfile -File queue-tests\rail-worker-tests.ps1
pwsh -NoProfile -File tests\Release.Tests.ps1
```

---

## 免责声明

本项目仅供个人多账号切换与自动化研究学习使用，请遵守各游戏服务条款并合理使用；请勿在公共仓库或公开网络中暴露个人凭证快照、密钥文件、隔离副本（`.damaged-*`）或未受保护的 Web 控制端口。