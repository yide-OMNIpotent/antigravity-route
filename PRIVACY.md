# Antigravity Route 0.1.4-rc.2 隐私说明

## 使用过程中的读取与连接

- 只有点「粘贴并识别」才会由 Route 读取剪贴板文本。Route 不后台读写或清空剪贴板。手填和导入的数据在当前进程内使用。用户名、入口、预期出口和端口默认遮挡，密码在编辑时仍遮挡。进入分享模式时关闭私密字段和本机历史视图。
- 导入失败会立即清除本轮的检测资格并取消待处理请求。已存记录仍可由用户管理。重新导入、明确恢复原输入或确认手动更正后，仍需重新检测。
- 查找前置时，Route 在本机读取受支持的 Clash 运行配置中的混合端口、Windows 当前用户的代理设置、TCP 表及相关监听者、实际对端、进程或服务身份信息。Route 不修改系统代理、DNS、防火墙或证书。
- 点「检测线路」后，Route 按当轮核验的路径向 api.ipify.org 和 checkip.amazonaws.com 请求公网出口，服务可看到该路径的出口地址和请求时间。首轮失败已足以判定不合格时会停止后续来源。「仅检测当前出口」需确认并通过当前网络请求这两家服务，仅供观测。直连供应商也需确认。自动模式在确认后、探测前重新核验选定路径。若发现路径变化、身份变化或冲突，本轮停止，等你重新选择。
- 代理商会收到代理认证资料和隧道目标，可看到接入来源和请求时间。HTTP CONNECT 与 SOCKS5 的用户名、密码认证未加密，使用前会提示。HTTPS CONNECT 使用 Windows TLS 证书校验。TLS 失败会停止，且不会降级。
- 转发监听在本机回环。启动受管客户端时验证官方组件及签名，并用进程归属和 TCP 表观察相关进程。运行中增量读取本轮官方后台日志，从中提取服务阶段与结果。系统唤醒会作废未完成的检测与启动准备。已在转发的会话暂停新连接并重新核验，已建立连接仍可继续。不会把登录链接、消息内容、令牌或原始官方日志写入导出。
- 正常转发期间约每 30 秒复检出口，波动、暂停和恢复期间频率可变。出口变化及部分安全故障会锁定。收到两个样本、两份一致、符合预期、正在转发分别表示不同状态。2/2 表示收到两份样本。登录和模型回复结果需在官方应用中核对。系统浏览器、插件、UDP/WebRTC、系统 DNS 不受这条线路约束，TCP 采样可能看不到极短连接。

## 保存、忘记与导出

- 候选版使用当前用户本机应用数据中的 AntigravityRoute-RC 目录。勾选「验证成功后记住线路与凭据」并核验通过后，才用当前 Windows 用户的 DPAPI 保存线路。自动模式保存用户选择，不保留一次直连许可。未勾选时只保留内存中的本次输入，已有保存项依然存在。
- 「忘记已保存线路」需二次确认，以加密的空记录原子替换保存项。已经转发的线路在停止前继续使用内存配置。忘记操作不清理诊断历史，也不保证磁盘级安全擦除。保存写入失败时可能留下加密临时文件。当前 Windows 用户内运行的程序仍可能访问所在账户可用的资料。
- 本地记录为结构化诊断。普通日志每日最多 256 KiB，关键事件环形记录和普通日志合计最多 4 MiB，达到限额时保留有界内存摘要。发生事件后可选择在本机查看历史。
- 导出先预览，确认保存后写入新文件。默认内容限本会话，包含版本、相对时间、阶段、分类、错误码、样本数和恢复状态。导出不附带存储配置或历史日志。无当前会话时显示提示。Route 没有向开发者回传诊断的功能。

## Privacy in English

### What the launcher reads

The launcher reads clipboard text when you choose **粘贴并识别** (Paste and detect). It does not poll or clear the clipboard. Private fields are hidden by default. Share mode hides those fields and closes the local history view. A failed import cancels the pending check. Re-enter or explicitly restore the input and run a fresh check.

To discover a local proxy, Route checks supported Clash configuration files, Windows proxy settings, local TCP connections and process or service identities. It does not change system proxy settings, DNS, certificates or firewall rules. When launching the official client, Route verifies components and signatures. It reads new entries in the client's local backend log to classify sign-in and service events.

### What goes over the network

Route checks the exit IPv4 using api.ipify.org and checkip.amazonaws.com. Each service contacted sees the exit address and request time. Checks normally repeat about every 30 seconds while forwarding. Timing varies during a failure or recovery. A decisive failure can stop a check early. Current-network measurement uses your current connection and requires confirmation. Connecting directly to a provider can reveal your network's public address to the provider.

The proxy provider receives any proxy authentication data and the requested tunnel destination. HTTP CONNECT with Basic authentication and SOCKS5 username/password authentication do not encrypt those credentials on their own. Use HTTPS CONNECT with a valid certificate when supported. A TLS failure does not trigger a downgrade.

The local relay listens on loopback. Two samples do not guarantee that all traffic uses the route. Browser, plugin, UDP/WebRTC and system DNS traffic are outside its coverage. TCP sampling can miss short connections.

### Local storage and diagnostics

This candidate uses the current user's local application data directory under AntigravityRoute-RC. Opting in to remember a route saves it using Windows DPAPI for the current user only after verification succeeds. Other software running under the same Windows account may still access this data. A one-time direct connection decision is not saved. Unchecking the box does not clear a previously saved record.

Forgetting a route replaces the saved record with an encrypted empty record. It does not guarantee secure erasure or remove diagnostic history. An active route continues using its in-memory settings until stopped. A failed write may leave an encrypted temporary file.

Regular logs are limited to 256 KiB per day. Regular logs and the event ring together are capped at 4 MiB. Diagnostic export shows a preview and saves only current-session categories, stages, relative times, error codes, sample counts and recovery status. It excludes raw client logs, login links, tokens and messages. Route does not report diagnostics to the developer.
