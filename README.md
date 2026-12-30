# Codex 智能连接助手 (`codex-proxy-fix`)

一款**零依赖、免管理员权限**的 Windows 图形界面小工具（单文件原生 WPF，编译后仅 ~64 KB），用于解决 Windows 环境下 **OpenAI Codex（桌面端 / CLI）** 配合 Clash Verge 等本地代理使用时反复提示 **「重新连接」**（WebSocket 断连 / 未遵循系统代理）的问题。

![Codex 智能连接助手运行效果](docs/preview.png)

---

## 核心功能

* **可视化 3 节点链路拓扑**：实时展示 `Codex 客户端 → 本地代理 → OpenAI 服务` 三段状态，一眼定位是「未走代理」还是「当前节点不支持 WebSocket」。
* **智能人话诊断 + WS 稳定性测速**：自动调用官方 `codex doctor --network-only` 验证 HTTP 可达性与 WebSocket 长连接并显示耗时；支持一键连续 3 轮「稳定性测速」对比不同节点延迟与波动；复制日志自动脱敏隐藏本机用户名。
* **安全护栏与精准回滚**：
  * **仅在临时验证通过后才写入**：先临时附加 `--enable respect_system_proxy` 验证连通性，失败则不改动任何配置文件。
  * **SHA-256 防并发篡改**：写入前自动备份 `%USERPROFILE%\.codex\config.toml` 至 `clash-before.bak`，并校验文件只读/符号链接及并发修改。
  * **精准单行还原**：点击「一键还原」仅恢复 `respect_system_proxy` 一项（原来没有则删除，原来为 `false` 则改回 `false`），保留你后续修改的其他配置。
* **贴心交互细节**：
  * 普通用户权限运行（`asInvoker`），不修改 Clash、不改注册表、不改系统代理、不安装证书。
  * 全自动读取 Windows 当前系统代理端口（不写死端口号），支持一键关闭运行中的 `codex.exe` 与冲突代理环境变量排查。
  * 兼容 TUN 模式下的「仅诊断」测试；支持深色/浅色主题自动适配与手动切换、高 DPI（`PerMonitorV2`）清晰显示。

---

## 使用方法

### 方式一：直接运行预编译程序（推荐）
1. 前往本仓库右侧 [**Releases**](https://github.com/wuxing578/codex-proxy-fix/releases/latest) 下载最新版 `CodexProxyFix-v2.3.0.exe`。
2. 打开 Clash Verge，选择支持 WebSocket 的可用节点，开启 **系统代理**（`127.0.0.1`，关闭 PAC）。
3. 双击运行，点击 **「✦ 智能检测并修复」**，等待约 10–15 秒诊断完成。
4. 看到提示修复成功后，重新打开 Codex 并新建对话验证。

### 方式二：自行从源码编译（零外部依赖）
本项目仅使用 Windows 10/11 自带的 `.NET Framework 4.x` 编译器（`csc.exe`），无需安装 Visual Studio 或 .NET SDK：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

约 1 秒即可在 `dist\Codex连接助手.exe` 生成可执行程序（含多分辨率图标与高 DPI 清单）。

---

## 目录结构

```text
codex-proxy-fix/
├── src/
│   ├── CodexProxyFix.cs   # 单文件 C# WPF 源码（界面 + 代理检测 + 诊断 + 安全回滚）
│   ├── app.manifest       # 高 DPI（PerMonitorV2）与普通用户权限（asInvoker）清单
│   └── app.ico            # 多分辨率矢量风格应用图标
├── docs/
│   └── preview.png        # 界面实机运行截图
├── build.ps1              # 一键零依赖编译脚本（输出至 dist/Codex连接助手.exe）
├── README.md              # 项目说明
├── LICENSE                # MIT 开源协议
└── .gitignore
```

---

## 常见问题

* **为什么提示「HTTP 可达但 WebSocket 失败」？**  
  说明本地代理端口本身已连通，但当前选用的 Clash 节点不支持 WebSocket，或 Clash 分流规则未将 `chatgpt.com` / OpenAI 相关域名走代理。此时工具会自动中止写入以保护原配置，请在 Clash 中切换节点或检查规则后重试。
* **本工具会指定或修改我的代理节点/端口吗？**  
  不会。本工具仅通过官方命令 `codex features enable respect_system_proxy` 让 Codex 遵循 Windows 系统代理；端口全自动读取，以后在 Clash 里换节点或改端口也不需要重新修复。

---

## 致谢与许可

* 解决思路参考开源项目 [mmoottter/chatgpt-desktop-websocket-fix](https://github.com/mmoottter/chatgpt-desktop-websocket-fix)。
* 本项目采用 [MIT License](LICENSE) 开源，非 OpenAI 官方工具。
