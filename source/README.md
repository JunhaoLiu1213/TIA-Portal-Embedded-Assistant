# 源码说明 · 博途内嵌助手 20261217-1930

这是 2026-12-17 发布版对应的**清理后源码快照**。完整的安装、配置和使用方法见仓库根目录的 [使用说明.md](../使用说明.md)，可安装成品见 [TiaAssistant-release-20261217-1930.zip](../TiaAssistant-release-20261217-1930.zip)。

> 源码快照不含 `bin/`、`obj/`、`dist/`、内部 `cases/` 测试素材、原始验收记录、个人配置 / 日志，也不含 `signing.pfx` 代码签名私钥。它不是一台开发机的完整导出，不能仅凭本目录复现开发时的全部内部测试。

## 组成

```text
TiaAssistant.AddIn.csproj         TIA Add-In（菜单入口 + 启动桌宠 + 基础 Openness 操作）
  AssistantProvider.cs            博途启动时拉起 PetHost
  AssistantContextMenu.cs         项目树右键菜单
  PetLauncher.cs                  命名管道客户端
  TiaProjectService.cs            Openness 读取 / 编译
  LadNetworkParser.cs             梯形图结构解析
  ProjectSnapshot.cs              历史工程快照
  ProjectIdentity.cs              工程身份
  AppLog.cs / AppPaths.cs         日志与数据目录

TiaBridge/                        独立的 Openness 网关（TiaAssistant.TiaBridge.exe）
  TiaGateway.cs                   当前工程、读块、编译、写回与回滚
  BridgeServer.cs                 请求 / 响应管道
  CrossBlockTrace.cs              跨块变量追踪
  ChangeDiff.cs                   修改前后对比
  OpennessAssemblyResolver.cs     从 TIA 安装目录解析 Openness 程序集

PetHost/                          WPF 桌宠与聊天面板（TiaAssistant.PetHost.exe）
  PetWindow.xaml(.cs)             桌宠窗口、聊天、模式、审批入口
  AgentLoop.cs / AgentTools.cs    模型工具循环与工具权限
  AgentPlan.cs / ActiveContext.cs 执行计划、当前编辑上下文
  AutoCorrection.cs               编译失败回滚后的有限自主纠错
  AiClient.cs / VisionClient.cs   OpenAI 兼容 / AgentKit / 视觉请求
  CloudOutboundGuard.cs           出站脱敏与敏感内容拦截
  MemoryPolicy.cs / ProjectNotes.cs / PreferenceMemory.cs
                                 云端记忆开关、本机笔记与确认偏好
  AgentSkills.cs                  5 个本地技能触发
  tools.json / knowledge.json     工具清单与内置知识卡
  Assets/                         小博、MiMo 娘等桌宠素材（WPF Resource）

skills/
  engineering-checkup/            完整工程体检
  quick-checkup/                  快速工程体检
  ladder-analysis/                梯形图分析
  fault-diagnosis/                故障诊断
  auto-programming/               自动编程

Assets/avatar.jpg                 应用头像资源
addin.publish.xml                 Add-In Publisher 打包配置
build.bat                         构建与暂存 dist
install.bat / uninstall.bat       当前用户安装 / 卸载
signing.cer                       原发行包使用的签名公钥（无对应私钥）
THIRD-PARTY-NOTICES.md            第三方组件与素材许可
```

## 构建环境

- Windows 10 / 11 x64；
- .NET SDK（可构建 `net48` 与 WPF 工程）；
- .NET Framework 4.8 运行时；工程通过 `Microsoft.NETFramework.ReferenceAssemblies` 提供编译引用；
- 已安装 **TIA Portal V21**，并带有 STEP 7 / Openness API；
- TIA 安装目录下应存在：
  - `PublicAPI\V21\net48\Siemens.Engineering.Base.dll`
  - `PublicAPI\V21\net48\Siemens.Engineering.Step7.dll`
  - `PublicAPI\V21\Siemens.Engineering.AddIn.Publisher.exe`

脚本默认的 `TIA_ROOT` 是 `D:\TIA-V21\Portal V21`；安装在其他位置时先覆盖：

```bat
set TIA_ROOT=C:\Program Files\Siemens\Automation\Portal V21
build.bat
```

或在命令行显式传 `-p:TiaPortalRoot="..."`。`build.bat` 流程：

1. `dotnet build TiaAssistant.AddIn.csproj -c Debug`（引用 `TiaAssistant.AddIn.csproj` 中的 Openness 程序集；程序集不复制到输出）
2. `dotnet build PetHost\TiaAssistant.PetHost.csproj -c Debug`
3. `dotnet build TiaBridge\TiaAssistant.TiaBridge.csproj -c Debug`
4. 运行 Siemens `Siemens.Engineering.AddIn.Publisher.exe -f addin.publish.xml -o TiaAssistant.addin -p tia-addin -c`
5. 将三个输出暂存到 `dist\`

开发时也可以用 `dotnet build <project> -c Release` 做 Release 构建；正式发布包使用 Release 产物并替换 `dist/`。请勿把本仓库的 Debug 产物当正式发行版。

### 关于签名证书（重要）

`addin.publish.xml` 中 `<SigningCertificate>signing.pfx</SigningCertificate>` 是私有签名密钥，**不会也不应随公开源码提供**。`signing.cer` 只是原发行包的公开证书，无法用于重新打包。

要自行构建可激活的 Add-In：

1. 按 Siemens Add-In Publisher 的要求生成 / 准备你自己的代码签名证书和自己的 `.pfx`；
2. 将 `.pfx` 放在本目录（或修改 `addin.publish.xml` 路径），确认打包工具能读取；
3. 把对应的受信任 `.cer` 导入测试机当前用户的「受信任的根证书颁发机构」；证书对象不同时，TIA 的激活确认框会显示你的证书对象；
4. 把 `.pfx`、密码和任何私钥加入本地忽略规则，**不要提交**。

如果只做 UI / 工具逻辑调试，可跳过 Publisher 步骤并用已有发行的 AddIn 配合新构建的 PetHost / TiaBridge；但版本混搭需自行验证，发布时请用同一版本重新构建三者。

## 安装构建产物（开发机）

1. 退出 TIA、旧 PetHost 与 TiaBridge。
2. 运行 `build.bat` 生成 `dist\`。
3. 运行 `install.bat`（它从 `dist\` 安装，并信任 `signing.cer`——如果你使用的是自己的证书，信任你自己的 `.cer`）。
4. 启动 TIA V21 → Add-Ins → 用户 Add-In → 激活 `TiaAssistant.addin` → 项目树右键打开助手。

普通用户请直接使用发行包里的 `dist/`，不要用源码目录覆盖已安装版本，除非已经核对过哈希与版本。

## 运行时配置与日志（不在源码里）

- `%APPDATA%\TiaAssistant\agents.json`：模型端点、API Key、授权等（**敏感**）；
- `%APPDATA%\TiaAssistant\memory-policy.json`：云端记忆开关 / 隐私模式；
- `%APPDATA%\TiaAssistant\knowledge\*.json`：用户知识卡；
- `%APPDATA%\TiaAssistant\experience\`：本机经验卡；
- `%APPDATA%\TiaAssistant\assistant.log`：运行日志与云端调用审计；
- `%APPDATA%\TiaAssistant\exports\`：体检报告。

仓库与发行包均不包含这些个人数据。

## 调试与安全约定

- 写操作必须走 `preview → 本机确认 → ticket → 写 → 编译 → 回读`；不要为调试加入绕过确认的直接写入。
- `TIA_PORTAL_ROOT` 可覆盖 TiaBridge 的博途根目录；验证代码时避免改动用户的原始工程，使用副本。
- 云端授权、出站守卫与写入审批是产品边界，不应通过测试钩子绕过。
- 本仓库未附统一的开源许可证；第三方组件和 MiMo 娘素材的许可见 [THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md) 和 `PetHost/Assets/MiMo/` 中的来源与许可文件。

## 验证状态

2026-12-17 的开发机记录：6 个构建组合全部通过（0 警告 0 错误），内部离线回归 `Passed: 1471`，并在真实 TIA V21 的工程副本上验证了部分读工程 / 编译 / 追踪 / 预览能力。**自主纠错、故障诊断、自动编程等功能的真实 TIA 端到端仍未全部验证**。详见根目录 [使用说明.md](../使用说明.md) 的「已知限制」。
