<p align="center"><img src="docs/paper-wing-scene.png" width="560" alt="Antigravity Route · 纸翼"></p>

<h1 align="center">Antigravity Route</h1>

<p align="center"><strong>先核验出口，再启动。</strong><br>Verify your proxy exit before launch.</p>

<p align="center"><a href="https://github.com/yide-OMNIpotent/antigravity-route/releases/tag/v2.2">下载 Windows x64 · Download</a> · <a href="docs/网页诊断说明.txt">网页诊断说明</a> · <a href="#english">English</a> · <a href="PRIVACY.md">隐私说明</a> · <a href="docs/用户手册.txt">使用手册</a></p>

**V2.2 · 程序未签名 · 中文界面**

Antigravity Route 是适用于 Google Antigravity 桌面端的第三方 Windows 启动器。它用两个独立来源核对你自备代理的出口 IPv4。两个来源都符合预期才能启动客户端，运行期间定期复检。项目独立开发，与 Google 没有隶属关系，未经 Google 背书。

## 通用网页、微信与本地诊断

如要用内置浏览器访问 NCBI、PubMed 或其他普通 HTTPS 站点，在「接入设置」勾选「通用网页浏览（仅本次会话）」。它会同步勾选 Electron 代理参数。选用自动识别或指定可信前置，检测时确认网页访问范围，两源符合预期后再启动官方客户端。首页显示实际授权和已观察的隧道状态。

通用网页只授予本轮已核验的桌面进程。该进程的后台请求也可能使用它。Clash 负责解析域名和选择出口，可能使用本机公网地址。使用前确认 Clash 已限制私网目标及重解析后的私网地址。核心精确目标仍经固定 ISP。Google 的账号、登录和 googleapis.com 接口域名不会交给 Clash。其余不在核心名单里的 Google 域名会走 Clash，同一账号可能因此多出一个出口 IP，介意时不要开启通用网页。微信主站继续由独立开关控制。关闭通用网页使用下一轮会话，或停止转发以收回本轮权限。

从 V1.0（原名 0.1.4-rc.2）升级时，旧版保存的线路不会带过来，第一次需要重新填写。「同时设置 Electron 代理参数」默认勾选，请保持勾选，否则桌面端会绕开 Route 并触发锁定。默认严格模式。需要微信阅读时，先勾选「微信阅读（仅本次会话）」，检测并单独确认。仅已核验的客户端角色可以将 mp.weixin.qq.com:443 的新隧道交给本轮绑定的 Clash。核心服务和两项出口检查继续使用原固定 ISP。退出或停止后须重新选择微信阅读。

Clash 按现有规则决定阅读出口，固定 ISP 核验只覆盖核心线路。80 秒诊断保留背景、阅读、尾部及匿名汇总。请见[网页诊断说明](docs/网页诊断说明.txt)。

## 三步开始

1. **准备**　Windows x64、.NET Framework 4.8、当前用户默认位置安装的官方桌面端和自备代理。从 [V2.2 发布页](https://github.com/yide-OMNIpotent/antigravity-route/releases/tag/v2.2) 下载 `AntigravityRoute-2.2-Windows-x64.zip` 和 `SHA256SUMS.txt`，校验后解压。保存工作，正常退出已打开的官方客户端和旧版 Route。
2. **设置**　打开 `AntigravityRoute.exe`，进入「接入设置」，粘贴一条代理资料或手填。根据供应商说明选择 HTTPS CONNECT、HTTP CONNECT 或 SOCKS5，填写预期公网 IPv4。地址留空只能观测。可选择直连供应商或使用受支持的本机 Clash 前置。
3. **核验**　点击「检测线路」。如有确认提示，先核对真实路径和凭据传输方式。看到「符合预期」后点「启动 Antigravity」。保持 Route 运行。正常退出时先保存工作并退出官方桌面端，再停止转发并退出 Route。

> **2/2 只表示收到了两个样本。** 请看是否符合预期。系统浏览器、插件、UDP/WebRTC 和系统 DNS 不在此工具的代理覆盖范围内。TCP 采样可能遗漏短连接。请在官方客户端核实登录和模型回复。

### 遇到问题

| 情况 | 怎么处理 |
| --- | --- |
| 导入失败 | 重新导入，或选择「恢复原输入」「确认当前输入」，再检测 |
| 自动识别发现线路变化 | 核对前置状态后重新选择。不要误把直连当作前置 |
| 显示「已暂停新连接」 | 供应商线路连续 90 秒核验不通。新请求最多等 60 秒，连续两轮合格后自动恢复。经常出现时请检查供应商线路 |
| 电脑唤醒 | 启动前需要重测。转发期间先暂停新连接，连续两轮合格后恢复 |
| 线路锁定 | 停止转发，核对出口、证书和认证信息后重新检测 |
| 提示「没有走 Route」 | 退出官方客户端，停止转发，勾选「同时设置 Electron 代理参数」后重新检测 |

如果代理商支持，优先使用证书有效的 HTTPS CONNECT。HTTP CONNECT 和 SOCKS5 的用户名密码认证本身不加密。检测会请求 ipify 和 AWS。请先阅读[隐私说明](PRIVACY.md)。公开反馈仅提供[脱敏信息](docs/issue-example.md)。

## English

**Windows x64 · .NET Framework 4.8 · Unsigned · Chinese UI**

An independent Windows launcher for the Google Antigravity desktop client. It checks your proxy's exit IPv4 against two sources before launch and periodically rechecks it during use. This project is not affiliated with or endorsed by Google.

1. Download the Windows x64 ZIP and `SHA256SUMS.txt` from the [V2.2 release](https://github.com/yide-OMNIpotent/antigravity-route/releases/tag/v2.2). Verify the archive, then extract it. Install the official desktop app separately and bring your own proxy.
2. Exit any running desktop client and earlier Route versions. Open `AntigravityRoute.exe`, choose **接入设置** (Connection settings) and enter your proxy details and expected exit IPv4.
3. Choose **检测线路** (Check route). Wait for **符合预期** (Matches expected address), then click **启动 Antigravity**. Leave Route running until you close the client.

For NCBI, PubMed, or other ordinary HTTPS sites in the built-in browser, select the session-only general browsing option before checking the route. It needs the Electron proxy option, which is on by default, and a verified local Clash front. Keep that option on in every mode. Without it the desktop app bypasses Route and the session locks. Consent covers the verified desktop process, including possible background requests. Clash resolves names and selects egress, which can use the local public IP. Ensure Clash blocks private destinations and private re-resolution before enabling the mode. Fixed ISP checks still apply to core traffic. Google sign-in and googleapis.com hosts are never handed to Clash, but other Google hosts outside the core list are, so one account may show a second exit IP. Stop forwarding to revoke the session permissions.

WeChat reading is off by default. Enable it before checking the route, then explicitly confirm the verified local Clash path. Only new tunnels to mp.weixin.qq.com:443 are eligible. Core traffic keeps its fixed ISP path. Clash chooses the reading exit. A successful tunnel does not establish that the article body can be read.

Two samples alone do not prove a match. Browser, plugin, UDP/WebRTC and system DNS traffic are outside coverage. Read the [English quick start](docs/QUICKSTART.txt) and [privacy notice](PRIVACY.md) before use.

## 校验下载 · Verify the download

将 ZIP 和校验文件放在同一目录，用 PowerShell 比对 ZIP 对应的哈希值。Run these commands in the download folder. Compare the ZIP hash with its entry before extracting.

~~~powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\AntigravityRoute-2.2-Windows-x64.zip
Get-Content -LiteralPath .\SHA256SUMS.txt
~~~

## 构建与离线测试 · Build and test

在源码根目录运行。使用新的输出目录。Use PowerShell 5.1 or 7 on Windows with the Framework64 C# compiler and Python 3.12. Use fresh output directories.

~~~powershell
.\build.ps1 -Target Release -OutputDirectory .\artifacts\release
.\build.ps1 -Target Test -OutputDirectory .\artifacts\test
python -B .\tests\run.py --binary .\artifacts\test\AntigravityRoute.Tests.exe
python -B .\tests\run.py --binary .\artifacts\test\AntigravityRoute.Tests.exe --long-flow
~~~

换回 V2.0 时，先保存并退出官方客户端，停止并退出本版，再打开旧版。两版共用保存的线路和历史，不能同时运行。

The bundled delegated TLD snapshot is the IANA TLD list version 2026121901. It is used offline and does not identify a destination IP. See [IANA Root Files](https://www.iana.org/domains/root/files) and the [IANA Special-Use Registry](https://www.iana.org/assignments/special-use-domain-names/).

## 许可 · License

代码与文字文档采用 [MIT](LICENSE)。[图标与插画](ARTWORK.md) 仅允许随本软件原样分发。
The [MIT license](LICENSE) covers code and written documentation. [Separate terms](ARTWORK.md) apply to the unmodified artwork.

[更新记录](CHANGELOG.md) · [安全反馈](SECURITY.md)
