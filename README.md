# 合肥师范学院 锦绣校区 校园网自动登录

一个常驻托盘、无人值守的 Windows 校园网自动登录工具。开机自动醒来 → 检查网络 → 掉线立即重新认证。

**v4.0 是最终版本。今后仅在发现严重 bug 时发布修复。**

> **仅适用于合肥师范学院锦绣校区。**
>
> 认证服务器为 `192.168.1.100`，协议为华为 **ePortal** Web Portal。
> （2026-11-16 认证页改版：登录/注销由旧 `?c=ACSetting&a=Login|Logout` 接口切换为
> 新 `eportal/portal/login|logout` GET + JSONP 接口，v3.0 起全面适配。）
> 其他校区、其他学校的认证地址与协议参数均不相同，**直接拿去用不会有任何效果**。

![主界面](shots/main-connected.png)

---

## 适用范围

| 项 | 值 |
|---|---|
| 学校 | 合肥师范学院（HFNU） |
| 校区 | **锦绣校区** |
| 认证服务器 | `192.168.1.100:801` |
| 协议 | 华为 ePortal（`portal/login|logout`，v3.0 适配新版接口） |

> ⚠️ 不要在合肥师范学院其他校区使用，也不要用于其他学校 —— 参数对不上，程序不会工作。

---

## 功能

| 层级 | 功能 |
|---|---|
| **核心** | 开机自启（任务计划，延迟 30s）· DPAPI 加密记住账号 · 自动登录 · 隐藏式启动 |
| **支撑** | 连通性探测 · 掉线重连 · 休眠唤醒恢复 · 网络事件监听 · 失败重试 · 单实例 |
| **体验** | 托盘状态图标 · 右键菜单 · 设置窗口 · 首次运行引导 |
| **增强** | 一键注销 · 自启开关 · 检测间隔可调 · 登录成功通知 |

---

## 下载

前往 [v4.0 发布页](https://github.com/Tangmastrain/HFNUAutoLogin/releases/tag/v4.0) 下载：

| 文件 | 大小 | 说明 |
|---|---|---|
| `HFNUautologin.exe` | ~48 MB | **Windows x64 自包含单文件版**，双击即用 |

> 系统要求：Windows 10 1809 (build 17763) 或更高。运行时已打包进 exe，**无需安装 .NET**。

---

## 使用

1. 双击运行，首次会打开主窗口
2. 填入校园网账号密码后点击「登录」。勾选「保存密码」时，程序使用 DPAPI 加密存储密码
3. 按需开启「开机自启」
4. 之后它就在托盘里待着，掉线自动重连

配置和凭据保存在 `%APPDATA%\HFNUautologindata\`。v4.0 已移除应用日志和查看入口。

> 新版接口的账号格式为 `,0,账号@运营商`。默认运营商后缀为 `telecom`（电信），
> 如使用联通/移动等其他出口，请在 `%APPDATA%\HFNUautologindata\config.json` 中
> 修改 `AccountSuffix` 字段（如 `unicom`）；账号本身已带 `@` 时后缀不生效。

### 权限说明

程序**请求以管理员身份运行**（清单 `requireAdministrator` 已编译进 exe）：创建「免登录开机自启」计划任务需要管理员权限。

- 需求随 exe 走 —— 换目录、换机器都自带，无需再手工设置「以管理员身份运行」
- 若 UAC 弹窗，请点「是」；若账户不在 Administrators 组，会自动回退为「登录后运行」

---

## 安全说明

认证请求按 ePortal 接口要求，通过 HTTP 向校园网认证服务器提交密码。连通性检测会访问外部探测站点，探测请求不携带账号和密码。

保存的密码使用 Windows DPAPI 加密。启用免登录开机自启时，程序会额外保存一份供本机 SYSTEM 账户读取的机器级加密凭据。

---

## 从源码构建

```bash
# 自包含单文件版（约 48 MB，免运行时；发布到 Releases 即此版本）
dotnet publish CampusAutoLogin2.0.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -o out

# 框架依赖版（体积小，需 .NET 8 Desktop Runtime，仅供本地调试）
dotnet publish CampusAutoLogin2.0.csproj \
  -c Release -r win-x64 --self-contained false -o out
```

需要 .NET 8 SDK。

> 自包含单文件版务必带 `-p:EnableCompressionInSingleFile=true`，否则体积会从 ~48 MB 涨到 ~130 MB。
> 自包含单文件中的 WPF / 设计器 / 调试程序集剔除由 csproj 的 `RemoveWpfFromSingleFileBundle` 目标完成（v3.0.2 起）。

---

## 目录结构

```
├── Auth/          # ePortal 登录和注销
├── Core/          # 协调器、连通性监控、重试策略
├── Platform/      # 自启、托盘图标、移动热点
├── Storage/       # DPAPI 凭据存储、配置持久化
├── UI/            # 主窗口、设置窗口、托盘菜单、主题
└── tools/         # 图标生成脚本
```

---

## 免责声明

**本工具仅面向合肥师范学院锦绣校区的师生**，用于在已获授权的校园网络内自动完成登录认证。

请在遵守学校网络使用规定的前提下使用。*未经授权，不得用于其他学校或校区的网络。*

---

## 更新记录

### v4.0 — 最终版

- 移除应用日志，以及主窗口和托盘菜单中的查看日志入口。
- 登录、注销接口返回 HTTP 错误时，直接报告请求失败，避免根据外网探测结果误报成功。
- 关闭自动登录时取消当前检测或登录，启动时先应用上次保存的自动登录开关。暂停后仍可从托盘触发一次「立即登录」。
- 统一 WinForms 的逐显示器 DPI 配置，消除 WFAC010 构建警告。

### v3.0.3 — 修复「断网期间探测超时 → 整夜空转，早 6 点也不登录」

12-16 夜里的日志：00:01 起整晚只有 `ERROR 请求超时，按网络类失败退避重试`（间隔 5→10→…→300s），
再没有 `AUTH ...`，6 点后也没有 `AUTH 登录成功`。

- 原因：`ConnMonitor.IsOnlineAsync()` 里 `HttpClient.Timeout`（3 秒）抛的 `TaskCanceledException`
  被 `catch (OperationCanceledException) { throw; }` 原样抛到了 `Coordinator` 的超时分支 →
  只记日志 + 退避，**下一轮又先调 IsOnlineAsync → 又超时**，永远走不到 `LoginAsync`。
- 修复：探测超时只说明「探测不到」→ **按未联网处理**：
  `ConnMonitor.IsOnlineAsync()` 的 3s 超时不再向上抛（只有 `ct` 真取消才抛），
  换备用探测后 `return false` → 正常进入登录流程；
  `Coordinator` 也兜底：`IsOnlineAsync` 的 OCE 超时 → `online=false` → 继续尝试登录。
  `PortalAuthProvider` 的同类 catch（LoginAsync / DiscoverAsync / LogoutAsync）也一并改为
  「只有 ct 取消才抛」——超时按普通网络失败处理（或换下个探测地址）。
- 超时日志带上阶段：`ERROR 请求超时（CONN 检测 / CONN 认证态确认 / AUTH 登录）…`，便于定位。

### v3.0.2 — 发行版瘦身 + 修任务栏图标

- **自包含单文件 78.4 MB → 47.9 MB**（功能不变）：
  - 剔除 `UseWindowsForms` 自带但本项目不用的 **WPF 运行时**（~45 MB）；
  - 剔除 WinForms 设计器 / 调试器专用程序集（~11 MB）；
  - 不再引用 **Microsoft.Windows.SDK.NET.dll**（WinRT 投影，23.7 MB）——「自动开启热点」改由
    系统自带 Windows PowerShell 5.1 的 WinRT 支持完成（同一套 `NetworkOperatorTetheringManager` API）；
    目标框架 `net8.0-windows10.0.19041.0` → `net8.0-windows`。
- **修任务栏图标**：`MainWindow` / `SettingsForm` 的 `Form.Icon` 原来没设（WinForms 默认 null →
  任务栏显示系统默认图标；csproj 的 `ApplicationIcon` 只管资源管理器里的文件图标）。
  现在显式设为嵌入的 `app.ico`（`AppIcon.WindowIcon()`）。

### v3.0.1 — 修复「夜间断网后早上 6 点不能自动恢复」

现象：晚上 24:00 学校断网 → 认证失败；次日 6:00 网络恢复后程序不再自动登录，
界面停在「已连接」但其实没有网。

- `IsPortalAuthenticatedAsync` 原来是 fail-open：**没看到劫持特征（或检测异常）就当「已认证」**。
  断网恢复后 AC 的应答未必再带 `wlanuserip` 劫持特征 → 误判「已连接」→ 再也不会尝试登录。
  现在必须再经 `ConnMonitor.IsRealInternetAsync()` 的 **HTTPS 真外网确认**（AC 伪造不了可信 HTTPS）才算已认证；
  确认不了 → 按未认证处理 → 走登录流程。
- `Coordinator` 的 `catch (OperationCanceledException)` 曾把 `HttpClient.Timeout` 抛出的
  `TaskCanceledException` 误当成「注销取消」→ 直接 `continue`，既不退避也不记日志（空转重试）。
  现按网络类失败处理：记录日志 + 指数退避。
- `FailKeys` 移除「网络错误」（瞬时网络类提示，不是账号错误）→ 不再误判业务失败、600 秒休眠。
