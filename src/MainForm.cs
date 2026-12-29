using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AntigravityRoute
{
    sealed class ManagedRoute : IDisposable
    {
        readonly object sync = new object();
        internal readonly RouteConfig Config;
        readonly ConnectionRequest request;
        internal IDisposable EarlierVersions;
        internal readonly WebDiagnostics Web;
        internal bool ElectronProxy { get { return request.Electron; } }
        internal bool ReadingActive { get { return request.ReadingApproved; } }
        internal bool BrowserActive { get { return request.BrowserApproved; } }
        internal volatile string BrowserStatus;
        internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
        internal readonly AppSession App = new AppSession();
        internal readonly ExitMonitor Monitor;
        internal readonly ExitGate Gate;
        internal readonly ConnectRelay Relay;
        internal ServiceLog Log;
        internal string ConfirmedReply, LastConnection;
        internal DateTime? LastRelay;
        internal int LastBackend;
        readonly Journal journal;
        readonly object draining = new object();
        readonly SemaphoreSlim wake = new SemaphoreSlim(0, 1);
        CancellationTokenSource runningProbe;
        readonly Action<ManagedRoute, ExitResult> completed;
        internal RouteException Failure { get { return Gate.Status().Fault; } }

        internal ManagedRoute(ConnectionRequest request, ExitResult last, Journal journal, Action<ManagedRoute, string> changed,
            Action<ManagedRoute, ExitResult> completed
#if ROUTE_TEST
            , RouteClock clock = null
#endif
            )
        {
            this.request = request;
            var config = Config = request.Config;
#if ROUTE_TEST
            Gate = new ExitGate(last, clock ?? RouteClock.Live);
            Web = new WebDiagnostics(clock ?? RouteClock.Live);
#else
            Gate = new ExitGate(last, RouteClock.Live);
            Web = new WebDiagnostics(RouteClock.Live);
#endif
            this.journal = journal; this.completed = completed;
            var upstream = new Upstream(config, evidence: (stage, result) => journal.RouteEvent(config, "local", stage, result, 0),
                pinned: request.Front);
            Monitor = new ExitMonitor(config, upstream);
            Relay = new ConnectRelay(upstream, pid =>
            {
                var info = App.Resolve(pid, true);
                return info == null ? null : AppSession.Names[info.Role];
            },
            (role, target, state, code) =>
            {
                string category = state == "Restricted/host" ? "restricted_host" :
                    target.Contains("oauth") || target == "accounts.google.com" ? "auth" :
                    target.Contains("cloudcode") || target.Contains("aicode") || target.Contains("generativelanguage") ? "api" : "other";
                journal.Add(config.Id, role, category, state, code);
                if (state == "Restricted/host") changed(this, "已拒绝未获准的目标");
                if (state == "connect_ok")
                {
                    var processRole = Array.IndexOf(AppSession.Names, role);
                    if (processRole >= 0)
                    {
                        App.CountRelay(processRole);
                        lock (sync)
                        {
                            LastRelay = DateTime.Now;
                            LastConnection = AppSession.Display[processRole] + " · " + category;
                        }
                        changed(this, LastConnection);
                    }
                }
            }, fault =>
            {
                Halt(fault);
                changed(this, MainForm.MessageFor(fault));
            }, Gate, Web, App.ObserveOwner, request.ReadingApproved ? new ReadingTunnel(request.Front) : null, entry =>
            {
                journal.Add(config.Id, "tool", "reading", entry.Stage + "/" + entry.Outcome, entry.Code);
                if (entry.Outcome != ReadingOutcome.Closed)
                    changed(this, MainForm.ReadingNotice(entry.Outcome));
            }, request.BrowserApproved ? new BrowserTunnel(request.Front) : null, entry =>
            {
                if (entry.Outcome == ReadingOutcome.Closed) return;
                BrowserStatus = MainForm.BrowserNotice(entry);
                changed(this, "网页接入状态已更新");
            });
        }

        internal void Open() { Gate.Start(); Drain(); }

        internal void StartChecks()
        {
            var worker = Task.Run((Func<Task>)CheckLoop);
            GC.KeepAlive(worker);
        }

        async Task CheckLoop()
        {
            var token = Stop.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    Drain();
                    var round = Gate.TryStart();
                    if (round == null)
                    {
                        var state = Gate.Status();
                        if (state.Mode == RouteMode.Locked || state.Mode == RouteMode.Stopped) return;
                        await wake.WaitAsync((int)Math.Max(100, Math.Min(1000, state.Next)), token).ConfigureAwait(false);
                        continue;
                    }
                    using (var probe = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        lock (sync)
                        {
                            if (token.IsCancellationRequested) return;
                            runningProbe = probe;
                        }
                        try
                        {
                            ExitResult result;
                            try
                            {
                                if (request.Mode == ConnectionMode.Automatic)
                                    request.ValidateAutomaticPath(FrontDiscovery.Read());
                                result = await Monitor.Check(probe.Token, i => Gate.ProbeSource(round, i), () => Gate.Confirm(round)).ConfigureAwait(false);
                            }
                            catch (RouteException e) { Halt(e); return; }
                            catch (OperationCanceledException) { Gate.Abandon(round); continue; }
                            catch (Exception) { result = new ExitResult(Config.Expected, new System.Net.IPAddress[2],
                                new[] { new RouteException(Fault.Io, "exit_probe"), null }); }
                            if (Gate.Apply(round, result))
                            {
                                if (Gate.Status().Mode == RouteMode.Locked) Relay.Gate(false, true);
                                Web.ExitCheck(result);
                                completed(this, result);
                            }
                        }
                        finally
                        {
                            lock (sync) if (runningProbe == probe) runningProbe = null;
                            Drain();
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        void Wake()
        { lock (wake) if (wake.CurrentCount == 0) wake.Release(); }

        internal void Recheck()
        { if (Gate.Trigger()) Wake(); }

        internal void Resume()
        {
            Web.Interrupt(WebEnd.Wake);
            Gate.Resume();
            lock (sync) if (runningProbe != null) runningProbe.Cancel();
            Wake();
            Drain();
        }

        internal void Halt(RouteException e)
        {
            if (!Gate.Lock(e)) return;
            Relay.Gate(false, true);
            lock (sync) if (runningProbe != null) runningProbe.Cancel();
            Wake();
            Drain();
        }

        internal void Drain()
        {
            lock (draining)
                foreach (var entry in Gate.Drain())
                {
                    if (entry.Kind == "paused" || entry.Kind == "locked" || entry.Kind == "power_resume")
                        Web.Interrupt(WebEnd.Safety);
                    journal.Critical(Config.Id, entry);
                }
        }

        public void Dispose()
        {
            Web.Interrupt(WebEnd.SessionEnded);
            Gate.Stop();
            Stop.Cancel();
            Relay.Dispose();
            App.Dispose();
            if (EarlierVersions != null) EarlierVersions.Dispose();
            Drain();
        }
    }

    sealed partial class MainForm : Form
    {
        readonly ComboBox protocol = new ComboBox(), connection = new ComboBox();
        readonly TextBox host = new TextBox(), username = new TextBox(), password = new TextBox(), expected = new TextBox();
        readonly NumericUpDown port = new NumericUpDown(), frontPort = new NumericUpDown();
        readonly CheckBox remember = new CheckBox(), electron = new CheckBox(), readingIntent = new CheckBox();
        readonly CheckBox browserIntent = new CheckBox();
        readonly Label readingState = new Label(), browserState = new Label();
        bool electronPreference, syncingOptions;
        const string ProtocolNeeded = "请先选择供应商协议，再检测线路。";
        readonly Button detect = new AeroButton(true), launch = new AeroButton(true), stop = new AeroButton(true), details = new AeroButton();
        readonly Button paste = new AeroButton(), advanced = new AeroButton(), recheck = new AeroButton();
        readonly TableLayoutPanel advancedFields = new TableLayoutPanel();
        readonly Label routeHint = new Label { AutoSize = true, Padding = new Padding(3) };
        FrontDiscovery discovered;
        FrontSnapshot frontPreview;
        int discoveryGeneration;
        bool advancedOpen, batchEdit, expectedManual, frontManual;
        const int AutoMode = 0, DirectMode = 1, FrontMode = 2, UnconfirmedProtocol = 4;
        readonly TextBox lineStatus = StatusBox(), appStatus = StatusBox(), googleStatus = StatusBox();
        readonly Label guidance = new Label();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly Journal journal;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1500 };
        readonly TabControl status = new TabControl();
        readonly TextBox diagnostic = StatusBox();
        readonly Button export = new AeroButton(), confirmReply = new AeroButton();
        sealed class PendingOperation : IDisposable
        {
            readonly CancellationTokenSource source = new CancellationTokenSource();
            readonly object sync = new object();
            bool disposed;
            internal readonly CancellationToken Token;
            internal readonly long Wake;

            internal PendingOperation(long wake) { Wake = wake; Token = source.Token; }

            internal void Cancel()
            {
                lock (sync) if (!disposed) source.Cancel();
            }

            public void Dispose()
            {
                lock (sync)
                {
                    disposed = true;
                    source.Dispose();
                }
            }
        }

        readonly object launchBoundary = new object();
        volatile PendingOperation operation;
        ManagedRoute managed;
        long wakeGeneration, appliedWake, managedWake;
        bool importBlocked, importEdited;
        const string ResumeNotice = "系统已唤醒，请重新检测。";
        const string ImportNotice = "新线路导入失败，原线路未启用。";
        ConnectionRequest verified;
        RouteConfig measured;
        readonly ProfileStore profile;
        bool hasStored;
        ExitResult last;
        bool observing, allowClose, initialized, showingDetails, launchPending;
        string lastNotification;
        string appText, lastEndpoint, lastProvider, notices, startup;
        bool expectedNeedsReview;
        int lastProtocol;
        readonly bool liveWindow;
        internal MainForm(EventWaitHandle activation
#if ROUTE_TEST
            , bool loadProfile = false, ProfileStore storage = null
#elif ROUTE_PREVIEW
            , RoutePreview presentation
#endif
            )
        {
#if ROUTE_TEST
            liveWindow = loadProfile;
            profile = storage;
            journal = new Journal(null);
#elif ROUTE_PREVIEW
            preview = presentation;
            journal = preview.Journal;
            profile = null;
            liveWindow = false;
#else
            liveWindow = true;
            profile = new DiskProfile();
            journal = new Journal(DiskProfile.DirectoryPath);
#endif
            Text = "Antigravity Route " + Program.Version;
            Icon = AeroArt.Load("Route.Aero.Icon", stream => new Icon(stream)) ?? SystemIcons.Shield;
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            MinimumSize = new Size(395, 478);
            ClientSize = new Size(464, 632);
            StartPosition = FormStartPosition.CenterScreen;
            Build();
            tray.Icon = Icon;
            tray.Text = Text;
            var menu = new ContextMenuStrip();
            menu.Items.Add("显示窗口", null, (s, e) => ActivateWindow());
            menu.Items.Add("停止转发", null, (s, e) => StopRoute());
            menu.Items.Add("退出", null, (s, e) => Close());
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => ActivateWindow();
            tray.Visible = liveWindow;

            var waiter = liveWindow ? ThreadPool.RegisterWaitForSingleObject(activation, (s, timeout) => Ui(ActivateWindow), null, -1, false) : null;
            if (liveWindow) SystemEvents.PowerModeChanged += OnPower;
            timer.Tick += (s, e) => Heartbeat();
            FormClosed += (s, e) =>
            {
                timer.Stop();
                CancelOperation();
                var route = Interlocked.Exchange(ref managed, null);
                if (route != null) route.Dispose();
#if !ROUTE_PREVIEW
                journal.Dispose();
#endif
                tray.Dispose();
                menu.Dispose();
                if (waiter != null) waiter.Unregister(null);
                if (liveWindow) SystemEvents.PowerModeChanged -= OnPower;
            };
            try
            {
                var saved = profile == null ? null : profile.Load();
                if (saved != null)
                {
                    var config = saved.Config;
                    hasStored = true;
                    protocol.SelectedIndex = (int)config.Kind;
                    host.Text = config.Host;
                    port.Value = config.Port;
                    username.Text = config.User;
                    password.Text = config.Password;
                    expected.Text = config.Expected.ToString();
                    connection.SelectedIndex = (int)saved.Mode;
                    if (saved.Mode == ConnectionMode.FixedFront) { frontPort.Value = config.Front; frontManual = true; }
                    expectedManual = true;
                }
            }
            catch (Exception) { hasStored = true; startup = "已保存配置不可读，仍可选择忘记或重新检测。"; }
            initialized = true;
            RememberEndpoint();
            UpdateControls();
            if (liveWindow)
            {
                Shown += async (s, e) => await RefreshFront();
                timer.Start();
            }
        }

        static TextBox StatusBox()
        {
            return new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
                ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window, BorderStyle = BorderStyle.None, HideSelection = true, TabStop = false };
        }

        void AddTab(string title, Control control)
        {
            var page = new TabPage(title) { Padding = new Padding(12), BackColor = SystemColors.Window };
            page.Controls.Add(control);
            status.TabPages.Add(page);
        }

        string Provider() { return host.Text.Trim().ToLowerInvariant() + "/" + port.Value; }

        string Endpoint()
        { return protocol.SelectedIndex + "/" + Provider() + "/" + connection.SelectedIndex + "/" +
            (connection.SelectedIndex == FrontMode ? frontPort.Value.ToString() : "-"); }

        void RememberEndpoint()
        { lastEndpoint = Endpoint(); lastProtocol = protocol.SelectedIndex; lastProvider = Provider(); }

        void Edited()
        {
            if (!initialized || batchEdit) return;
            string endpoint = Endpoint();
            bool confirmingImportedProtocol = lastProtocol == UnconfirmedProtocol &&
                protocol.SelectedIndex >= 0 && protocol.SelectedIndex < (int)ProxyKind.Current && Provider() == lastProvider;
            if (endpoint != lastEndpoint && !confirmingImportedProtocol)
            {
                batchEdit = true;
                remember.Checked = false;
                if (Provider() != lastProvider || protocol.SelectedIndex != lastProtocol)
                {
                    username.Clear();
                    password.Clear();
                    expectedNeedsReview = expected.TextLength > 0;
                }
                batchEdit = false;
            }
            RememberEndpoint();
            if (importBlocked) importEdited = true;
            InvalidateDetection();
            if (!importBlocked) startup = null;
            UpdateControls();
        }

        void AccessOptionsChanged()
        {
            if (!initialized || batchEdit || syncingOptions) return;
            InvalidateDetection();
            if (!importBlocked) startup = null;
            UpdateControls();
        }

        void BrowserOptionChanged()
        {
            syncingOptions = true;
            try
            {
                if (browserIntent.Checked) electronPreference = electron.Checked;
                electron.Checked = browserIntent.Checked || electronPreference;
            }
            finally { syncingOptions = false; }
            AccessOptionsChanged();
        }

        void InvalidateDetection()
        {
            CancelOperation();
            verified = null;
            measured = null;
            last = null;
            if (managed == null) journal.BeginSession(null);
        }

        void Paste()
        {
            if (managed != null || sharing) return;
            importBlocked = true;
            importEdited = false;
            InvalidateDetection();
            try { ApplyImport(ProxyImport.Parse(Clipboard.GetText(TextDataFormat.UnicodeText))); }
            catch (RouteException) { ShowImportFailure("请粘贴单条有效代理资料。"); }
            catch (System.Runtime.InteropServices.ExternalException) { ShowImportFailure("剪贴板暂不可读。"); }
        }

        void ShowImportFailure(string reason)
        {
            startup = ImportNotice + reason + "可重新导入、编辑后确认或恢复原输入。";
            UpdateControls();
        }

        void AcceptRetainedInputs()
        {
            if (!importBlocked || managed != null) return;
            ApplyPendingResume();
            importBlocked = importEdited = false;
            InvalidateDetection();
            startup = "已确认当前输入，请重新检测。";
            UpdateControls();
        }

        internal void ApplyImport(ProxyImport item)
        {
            importBlocked = importEdited = false;
            batchEdit = true;
            try
            {
                host.Text = item.Host;
                port.Value = item.Port;
                username.Text = item.User;
                password.Text = item.Password;
                protocol.SelectedIndex = item.Kind == null ? UnconfirmedProtocol : (int)item.Kind.Value;
                remember.Checked = false;
                expectedNeedsReview = expectedManual && expected.TextLength > 0 &&
                    (Provider() != lastProvider || protocol.SelectedIndex != lastProtocol);
                if (!expectedManual || expected.Text.Length == 0)
                {
                    expected.Text = item.ExpectedCandidate;
                    expectedManual = false;
                    expectedNeedsReview = false;
                }
                RememberEndpoint();
            }
            finally { batchEdit = false; }
            Edited();
            startup = (item.Kind != null ? "已导入协议。" : "已导入。请按供应商说明选择协议。") +
                (expected.TextLength == 0 ? "可先检测出口。" : expectedManual ? "请核对手填的预期出口。" : "已预填出口候选，请与订单核对。");
            UpdateControls();
        }

        async Task RefreshFront()
        {
            int request = ++discoveryGeneration;
            try
            {
                var state = await Task.Run(() =>
                {
                    var report = DiscoverFront();
                    var identity = report.Port == 0 ? null : InspectFront(report.Port);
                    return Tuple.Create(report, identity);
                });
                if (IsDisposed || request != discoveryGeneration) return;
                discovered = state.Item1;
                frontPreview = state.Item2;
                if (!frontManual && connection.SelectedIndex != FrontMode && discovered.Port > 0)
                {
                    batchEdit = true;
                    frontPort.Value = discovered.Port;
                    RememberEndpoint();
                    batchEdit = false;
                }
            }
            catch (Exception)
            {
                if (request != discoveryGeneration || IsDisposed) return;
                discovered = new FrontDiscovery { Conflict = true, Source = "unavailable" };
                frontPreview = null;
            }
            UpdateControls();
        }

#if ROUTE_TEST
        internal Func<FrontDiscovery> TestDiscovery;
        internal Func<int, FrontSnapshot> TestInspect;
        internal Func<ConnectionRequest, bool, ConnectionChoice> TestConfirm;
        internal Func<ConnectionRequest, CancellationToken, Task<ExitResult>> TestProbe;
        internal Func<ConnectionRequest, bool> TestReadingConfirm;
        internal Func<ConnectionRequest, bool, bool> TestBrowserConfirm;
        internal Func<Task> TestVerifyLaunch;
        internal Action TestStartLaunch;
#endif

        FrontDiscovery DiscoverFront()
        {
#if ROUTE_TEST
            if (TestDiscovery != null) return TestDiscovery();
            if (!liveWindow) throw new InvalidOperationException("Set isolated discovery");
#endif
            return FrontDiscovery.Read();
        }

        FrontSnapshot InspectFront(int localPort)
        {
#if ROUTE_TEST
            if (TestInspect != null) return TestInspect(localPort);
            if (!liveWindow) throw new InvalidOperationException("Set isolated front proof");
#endif
            return FrontProxy.Live.Inspect(localPort);
        }

        async Task<ConnectionRequest> ReadConfig(CancellationToken token)
        {
            if (protocol.SelectedIndex == UnconfirmedProtocol) throw new RouteException(Fault.Input, "paste_protocol");
            var kind = (ProxyKind)protocol.SelectedIndex;
            var mode = (ConnectionMode)connection.SelectedIndex;
            var direct = new RouteConfig(kind, host.Text, (int)port.Value, username.Text, password.Text, 0,
                kind == ProxyKind.Current ? "" : expected.Text);
            if (kind == ProxyKind.Current || mode == ConnectionMode.Direct)
                return new ConnectionRequest(direct, mode, null);

            int selectedPort = (int)frontPort.Value;
            FrontDiscovery discovery = mode == ConnectionMode.Automatic ? await Task.Run(() => DiscoverFront(), token) : null;
            token.ThrowIfCancellationRequested();
            int localPort = ConnectionRequest.SelectPort(mode, selectedPort, discovery);
            if (localPort == 0) return new ConnectionRequest(direct, mode, null);

            var snapshot = await Task.Run(() => InspectFront(localPort), token);
            token.ThrowIfCancellationRequested();
            if (snapshot.Verdict != FrontVerdict.Verified)
                throw new RouteException(Fault.FrontOwner, "front_owner/" + snapshot.Reason, snapshot.Code);
            var proposed = new RouteConfig(kind, direct.Host, direct.Port, direct.User, direct.Password, localPort,
                direct.Expected == null ? "" : direct.Expected.ToString());
            return new ConnectionRequest(proposed, mode, snapshot);
        }

        ConnectionChoice ConfirmConnection(ConnectionRequest request, bool expectedReview)
        {
#if ROUTE_TEST
            if (TestConfirm != null) return TestConfirm(request, expectedReview);
            if (!liveWindow) throw new InvalidOperationException("Set isolated confirmation");
#endif
            if (!request.CanRediscover)
            {
                var choice = MessageBox.Show(this, request.Notice(expectedReview), "确认本轮检测",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                return choice == DialogResult.OK ? ConnectionChoice.Connect : ConnectionChoice.Cancel;
            }
            using (var dialog = new Form { Text = "自动识别未发现前置", StartPosition = FormStartPosition.CenterParent,
                Font = Font, FormBorderStyle = FormBorderStyle.FixedDialog, AutoScaleMode = AutoScaleMode.Dpi,
                ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false, ClientSize = new Size(445, 245) })
            {
                var content = new Label { Dock = DockStyle.Fill, Padding = new Padding(16), Text = request.Notice(expectedReview) };
                var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 52, Padding = new Padding(8),
                    FlowDirection = FlowDirection.RightToLeft };
                var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
                buttons.Controls.Add(cancel);
                buttons.Controls.Add(new Button { Text = "重新检测前置", DialogResult = DialogResult.Retry, AutoSize = true });
                buttons.Controls.Add(new Button { Text = "仅本次直连", DialogResult = DialogResult.OK, AutoSize = true });
                dialog.Controls.Add(content);
                dialog.Controls.Add(buttons);
                dialog.AcceptButton = dialog.CancelButton = cancel;
                dialog.Shown += (s, e) => cancel.Select();
                var result = dialog.ShowDialog(this);
                return result == DialogResult.OK ? ConnectionChoice.Connect :
                    result == DialogResult.Retry ? ConnectionChoice.Rediscover : ConnectionChoice.Cancel;
            }
        }

        void CancelOperation()
        {
            var previous = operation;
            if (previous == null) return;
            operation = null;
            launchPending = false;
            previous.Cancel();
        }

        bool IsCurrent(PendingOperation ticket)
        {
            return operation == ticket && ticket.Wake == Interlocked.Read(ref wakeGeneration) &&
                !ticket.Token.IsCancellationRequested;
        }

        void RequireCurrent(PendingOperation ticket)
        {
            if (!IsCurrent(ticket)) throw new OperationCanceledException();
        }

        void RecheckPath(ConnectionRequest request)
        {
            if (request.UsesAutomaticDiscovery) request.ValidateAutomaticPath(DiscoverFront());
            if (request.Front != null && !request.Front.Same(InspectFront(request.Config.Front)))
                throw new RouteException(Fault.FrontOwner, "front_peer_changed");
        }

        async Task<ExitResult> Probe(ConnectionRequest request, PendingOperation ticket)
        {
#if ROUTE_TEST
            if (TestProbe == null && !liveWindow) throw new InvalidOperationException("Set isolated probe");
            if (TestProbe != null)
            {
                if (request.UsesAutomaticDiscovery || request.ReadingApproved || request.BrowserApproved)
                    await Task.Run(() => RecheckPath(request), ticket.Token);
                RequireCurrent(ticket);
                return await TestProbe(request, ticket.Token);
            }
#endif
            return await Task.Run(() =>
            {
                RequireCurrent(ticket);
                if (request.UsesAutomaticDiscovery || request.ReadingApproved || request.BrowserApproved) RecheckPath(request);
                RequireCurrent(ticket);
                var config = request.Config;
                return new ExitMonitor(config, new Upstream(config,
                    evidence: (stage, result) => journal.RouteEvent(config, "local", stage, result, 0),
                    pinned: request.Front)).Check(ticket.Token);
            }, ticket.Token);
        }

        bool ProtocolConfirmed { get { return protocol.SelectedIndex >= 0 && protocol.SelectedIndex < UnconfirmedProtocol; } }

        const string BrowserConsent = "本次会话允许已核验的 Antigravity 桌面进程通过本机 Clash 访问普通 HTTPS 网站及其页面资源。" +
            "权限也可能覆盖同进程的后台请求，无法只限定一个标签页。需同时设置 Electron 代理参数。\n\n" +
            "Clash 负责解析与出口选择，可能使用本机公网地址。请确认你的 Clash 规则能拦截私网目的和重新解析后的私网地址。" +
            "固定 ISP 核验仅适用于核心线路，网页线路不会收到 ISP 账号密码。退出本轮即可收回权限。";

#if ROUTE_PREVIEW
        string previewBrowserStatus;
#endif

        internal static Form MakeBrowserConsent(bool reading)
        {
            var dialog = new Form { Text = "确认本轮网页访问范围", StartPosition = FormStartPosition.CenterParent,
                Font = new Font("Microsoft YaHei UI", 9F), FormBorderStyle = FormBorderStyle.FixedDialog,
                ShowInTaskbar = false, MaximizeBox = false, MinimizeBox = false, AutoScaleMode = AutoScaleMode.Dpi,
                ClientSize = new Size(480, 252) };
            string message = BrowserConsent;
            if (reading) message += "\n\n微信阅读也将在本轮单独授权，仅允许微信主站。";
            var text = new Label { Dock = DockStyle.Fill, Padding = new Padding(16), Text = message };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 47, Padding = new Padding(8),
                FlowDirection = FlowDirection.RightToLeft };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
            bar.Controls.Add(cancel);
            bar.Controls.Add(new Button { Text = "仅本次允许", DialogResult = DialogResult.OK, AutoSize = true });
            dialog.Controls.Add(text);
            dialog.Controls.Add(bar);
            dialog.AcceptButton = dialog.CancelButton = cancel;
            dialog.Shown += (sender, args) => cancel.Select();
            return dialog;
        }

        bool ConfirmBrowser(ConnectionRequest request, bool reading)
        {
#if ROUTE_TEST
            if (TestBrowserConfirm != null) return TestBrowserConfirm(request, reading);
            if (!liveWindow) throw new InvalidOperationException("Set isolated browser confirmation");
#endif
            if (!request.CanBindReading)
                return MessageBox.Show(this, "通用网页需要已核验的 Clash。请取消并改用自动识别或指定前置，或确定本轮仅使用核心线路。",
                    "通用网页暂不可用", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
            using (var dialog = MakeBrowserConsent(reading))
                return dialog.ShowDialog(this) == DialogResult.OK;
        }

        bool ConfirmReading(ConnectionRequest request)
        {
#if ROUTE_TEST
            if (TestReadingConfirm != null) return TestReadingConfirm(request);
            if (!liveWindow) throw new InvalidOperationException("Set isolated reading confirmation");
#endif
            if (!request.CanBindReading)
                return MessageBox.Show(this, "本轮未核验 Clash。请选择可用前置并重新检测，或点「确定」本轮仅使用核心线路。",
                    "微信阅读暂不可用", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
            return MessageBox.Show(this, "本轮允许已核验客户端将 mp.weixin.qq.com:443 的新隧道交给已绑定的 Clash。该授权覆盖此主机全部路径。\n\n" +
                "Clash 会按现有规则选择最终出口，可能使用本地公网地址或其他节点。固定 ISP 检查只覆盖核心线路。",
                "确认本轮微信阅读", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
        }

        async Task Detect()
        {
            ApplyPendingResume();
            if (managed != null || operation != null || importBlocked || IsDisposed) return;
            if (!ProtocolConfirmed)
            {
                startup = ProtocolNeeded;
                UpdateControls();
                return;
            }
            InvalidateDetection();
            var ticket = new PendingOperation(appliedWake);
            operation = ticket;
            startup = "正在准备核验线路…";
            UpdateControls();
            try
            {
                ConnectionRequest request;
                do
                {
                    RequireCurrent(ticket);
                    request = await ReadConfig(ticket.Token);
                    RequireCurrent(ticket);
                    if (request.Authorize(expectedNeedsReview, ConfirmConnection, ticket.Token) != ConnectionChoice.Rediscover) break;
                    await RefreshFront();
                } while (true);

                RequireCurrent(ticket);
                bool proxy = request.Config.Kind != ProxyKind.Current;
                bool reading = proxy && readingIntent.Checked, browser = proxy && browserIntent.Checked;
                if (browser ? !ConfirmBrowser(request, reading) : reading && !ConfirmReading(request))
                    throw new OperationCanceledException();
                RequireCurrent(ticket);
                bool bound = request.CanBindReading;
                request = request.WithAccess(reading && bound, browser && bound,
                    browser && !bound ? electronPreference : electron.Checked);
                var config = request.Config;
                journal.BeginSession(config.Id);
                journal.RouteEvent(config, "both", "route_selected", "selected", 0);
                startup = "正在核验两个 HTTPS 出口来源…";
                UpdateControls();
                var result = await Probe(request, ticket);
                RequireCurrent(ticket);
                startup = null;
                if (result.State == ExitState.Match && config.Kind != ProxyKind.Current && config.Expected != null && !result.HardFailure)
                {
                    if (remember.Checked && profile != null)
                    {
                        try { profile.Save(new SavedRoute(config, request.Mode), () => RequireCurrent(ticket)); hasStored = true; }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception) { startup = "本轮线路已匹配。保存配置失败。"; }
                    }
                    RequireCurrent(ticket);
                    verified = request;
                }
                expectedNeedsReview = false;
                last = result;
                measured = config;
                RecordExit(config, result);
            }
            catch (OperationCanceledException) { if (IsCurrent(ticket)) startup = "检测已取消。"; }
            catch (RouteException e) { if (IsCurrent(ticket)) startup = MessageFor(e); }
            catch (Exception) { if (IsCurrent(ticket)) startup = "检测未完成。请重新检测并查看诊断。"; }
            finally
            {
                if (operation == ticket) operation = null;
                ticket.Dispose();
                UpdateControls();
            }
        }

        void Forget()
        {
            if (!hasStored) return;
            bool confirmed = MessageBox.Show(this, "要清除本版已保存的线路和凭据吗？活动转发继续用内存中的线路，直到停止。",
                "忘记已保存线路", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;
            ForgetSaved(confirmed);
        }

        void ForgetSaved(bool confirmed)
        {
            if (!confirmed || !hasStored || profile == null) return;
            if (managed == null) InvalidateDetection();
            batchEdit = true;
            try
            {
                remember.Checked = false;
                readingIntent.Checked = browserIntent.Checked = false;
                profile.Forget();
                hasStored = false;
                protocol.SelectedIndex = UnconfirmedProtocol;
                host.Clear(); username.Clear(); password.Clear(); expected.Clear();
                connection.SelectedIndex = AutoMode;
                port.Value = 443;
                frontPort.Value = 1;
                frontManual = expectedManual = expectedNeedsReview = false;
                RememberEndpoint();
                startup = "已清除本版保存的线路。";
            }
            catch (Exception) { startup = "无法清除已保存线路。可重试。"; }
            finally { batchEdit = false; UpdateControls(); }
        }

        async Task Launch()
        {
            ApplyPendingResume();
#if ROUTE_TEST
            bool testLaunch = !liveWindow && TestVerifyLaunch != null && TestStartLaunch != null;
            if (!liveWindow && !testLaunch) return;
#else
            if (!liveWindow) return;
#endif
            if (importBlocked || verified == null || last == null || managed != null || operation != null || IsDisposed) return;
            if (!ExitGate.Fresh(last, RouteClock.Live)) { verified = null; startup = "出口证据已过期，请重新检测。"; UpdateControls(); return; }
            launchPending = true;
            var ticket = new PendingOperation(appliedWake);
            operation = ticket;
            var request = verified;
            ManagedRoute candidate = null;
            Program.VersionGuards guards = null;
            try
            {
                RequireCurrent(ticket);
#if ROUTE_TEST
                if (!testLaunch)
#endif
                {
                    guards = Program.VersionGuards.Acquire(Program.StableReleaseMutex, Program.CurrentReleaseMutex,
                        Program.DiagnosticMutex, Program.ReadingReleaseMutex);
                    candidate = new ManagedRoute(request, last, journal, (route, notice) => Ui(() =>
                    {
                        if (managed != route) return;
                        notices = notice;
                        UpdateControls();
                    }), (route, sample) =>
                    {
                        RecordExit(route.Config, sample);
                        Ui(() =>
                        {
                            if (managed != route) return;
                            last = sample;
                            UpdateControls();
                        });
                    });
                    candidate.EarlierVersions = guards;
                    guards = null;
                }
                startup = "正在验证 Google 签名并检查既有实例…";
                UpdateControls();
#if ROUTE_TEST
                if (testLaunch) await TestVerifyLaunch();
                else
#endif
                await Task.Run(() =>
                {
                    RequireCurrent(ticket);
                    candidate.App.Verify();
                    RequireCurrent(ticket);
                    RecheckPath(request);
                }, ticket.Token);

                RequireLaunchEvidence(ticket);
#if ROUTE_TEST
                if (testLaunch)
                {
                    TestStartLaunch();
                    verified = null;
                    return;
                }
#endif
                candidate.Log = new ServiceLog(ServiceLog.LogPath) { PauseCause = at => journal.LocalCause(candidate.Config.Id, at) };
                lock (launchBoundary)
                {
                    RequireLaunchEvidence(ticket);
                    candidate.Open();
                    candidate.App.Launch(candidate.Relay.Port, request.Electron, () => RequireLaunchEvidence(ticket));
                    managedWake = ticket.Wake;
                    Volatile.Write(ref managed, candidate);
                }
                journal.Add(request.Config.Id, "desktop", "app", "launched", 0);
                verified = null;
                startup = null;
                notices = null;
                appText = null;
                status.SelectedIndex = 1;
                candidate.StartChecks();
            }
            catch (OperationCanceledException) { }
            catch (RouteException e)
            {
                if (IsCurrent(ticket))
                {
                    startup = MessageFor(e);
                    journal.Failure(request.Config.Id, e);
                    if (e.Fault == Fault.FrontOwner || e.Fault == Fault.Stale) verified = null;
                }
            }
            catch (Exception) { if (IsCurrent(ticket)) startup = "启动失败。请检查官方 Antigravity 的安装状态。"; }
            finally
            {
                if (managed != candidate && candidate != null) candidate.Dispose();
                if (guards != null) guards.Dispose();
                if (operation == ticket) { operation = null; launchPending = false; }
                ticket.Dispose();
                UpdateControls();
            }
        }

        void RequireLaunchEvidence(PendingOperation ticket)
        {
            RequireCurrent(ticket);
            if (!ExitGate.Fresh(last, RouteClock.Live)) throw new RouteException(Fault.Stale, "launch_evidence");
        }

        void RecordExit(RouteConfig config, ExitResult result)
        {
            journal.RouteEvent(config, "both", "exit_compare", result.State.ToString(), result.Count);
            for (int i = 0; i < result.Failures.Length; i++)
            {
                var e = result.Failures[i];
                string source = i == 0 ? "ipify" : "aws";
                if (e != null) journal.RouteEvent(config, source, e.Stage, e.Fault.ToString(), 0, e);
                else if (result.Samples[i] != null) journal.RouteEvent(config, source, "exit_address", "sample", 1);
            }
        }

        async void Heartbeat()
        {
            var route = managed;
            if (route == null) { UpdateControls(); return; }
            route.Drain();
            if (!observing)
            {
                observing = true;
                try
                {
                    string result = await Task.Run(() => route.App.Observe(route.Relay.Port, route.Config.Front));
                    if (managed == route) appText = result;
                }
                catch (RouteException e)
                {
                    if (managed == route && route.Failure == null)
                    {
                        if (e.Fault == Fault.Bypass || e.Fault == Fault.Update) route.Halt(e);
                        else appText = "本轮进程监视暂不可用。 " + MessageFor(e);
                        journal.Failure(route.Config.Id, e);
                    }
                }
                catch (Exception)
                {
                    if (managed == route) appText = "本轮进程监视暂不可用。";
                }
                finally { observing = false; }
                if (managed == route)
                {
                    int backend = route.App.BackendPid;
                    if (backend != 0 && route.LastBackend != 0 && route.LastBackend != backend)
                    {
                        route.Log.BackendChanged(route.App.BackendBorn);
                        route.ConfirmedReply = null;
                        journal.Add(route.Config.Id, "tool", "backend", "restarted", 0);
                    }
                    if (backend != 0) route.LastBackend = backend;
                    route.Log.Read();
                }
            }

            UpdateControls();
        }

        void OnPower(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume) return;
            long wake = Interlocked.Increment(ref wakeGeneration);
            var pending = operation;
            if (pending != null && pending.Wake < wake) pending.Cancel();

            // If Process.Start already crossed its authorization boundary, pause the
            // published session instead of treating it as an unfinished launch.
            ManagedRoute route;
            lock (launchBoundary) route = managedWake < wake ? Volatile.Read(ref managed) : null;
            if (route != null) route.Resume();
            if (IsHandleCreated && !InvokeRequired) UpdateControls();
            else Ui(UpdateControls);
        }

        void ApplyPendingResume()
        {
            var wake = Interlocked.Read(ref wakeGeneration);
            if (appliedWake == wake) return;
            appliedWake = wake;
            if (managed != null) return;
            InvalidateDetection();
            startup = importBlocked ? ImportNotice + "系统已唤醒。请先确认输入，再重新检测。" : ResumeNotice;
        }

        void StopRoute()
        {
            if (!ConfirmWebDiscard()) return;
            if (webWindow != null) webWindow.Close();
            CancelOperation();
            var previous = Interlocked.Exchange(ref managed, null);
            batchEdit = true;
            readingIntent.Checked = browserIntent.Checked = false;
            batchEdit = false;
            if (previous != null)
            {
                previous.Dispose();
                journal.Add(previous.Config.Id, "tool", "relay", "stopped", 0);
            }
            verified = null;
            measured = null;
            journal.BeginSession(null);
            last = null;
            startup = previous == null ? "检测或启动已取消。" : "转发已停止。请在官方应用保存工作并正常退出，重启前再检测。";
            appText = notices = null;
            UpdateControls();
        }

        void ConfirmReply()
        {
            if (managed == null) return;
            managed.ConfirmedReply = "用户确认已收到完整回复";
            journal.Add(managed.Config.Id, "user", "model", "reply_confirmed", 0);
            UpdateControls();
        }

        string DiagnosticText()
        {
            string service = managed == null || managed.Log == null ? "" : managed.Log.Snapshot();
            return "Antigravity Route " + Program.Version + Environment.NewLine + journal.Snapshot() +
                (service.Length == 0 ? "" : Environment.NewLine + service);
        }

        void Export()
        {
            string text = DiagnosticText();
            using (var previewDialog = new Form { Text = "预览本轮脱敏诊断", StartPosition = FormStartPosition.CenterParent,
                Font = Font, ShowInTaskbar = false, Size = new Size(570, 400), MinimizeBox = false })
            {
                var previewText = StatusBox();
                previewText.Text = text;
                var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft };
                var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
                bar.Controls.Add(cancel);
                bar.Controls.Add(new Button { Text = "继续保存", DialogResult = DialogResult.OK, AutoSize = true });
                previewDialog.Controls.Add(previewText);
                previewDialog.Controls.Add(bar);
                previewDialog.AcceptButton = previewDialog.CancelButton = cancel;
                if (previewDialog.ShowDialog(this) != DialogResult.OK) return;
            }
            using (var dialog = new SaveFileDialog { Filter = "诊断文本 (*.txt)|*.txt", FileName = "AntigravityRoute-diagnostics.txt",
                OverwritePrompt = true, Title = "导出脱敏诊断" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using (var stream = new FileStream(dialog.FileName, FileMode.CreateNew, FileAccess.Write))
                    using (var writer = new StreamWriter(stream)) writer.WriteLine(text);
                }
                catch (Exception) { MessageBox.Show(this, "无法创建导出文件。请选择新的文件名。", Text); }
            }
        }

        string DescribePath(bool proxy)
        {
            int mode = connection.SelectedIndex;
            if (!proxy) return "仅检测当前网络出口";
            if (mode == DirectMode) return "已选直连供应商 · 待核验";
            if (mode == FrontMode) return "已选指定前置 · 检测时核验监听者及对端";
            if (discovered == null) return "自动识别 · 尚未核验前置";
            if (discovered.Conflict) return "自动识别 · 前置来源冲突";
            if (discovered.Port == 0) return "自动识别 · 未发现前置，直连前需确认";
            return "自动识别 · 已发现候选前置，" +
                (frontPreview != null && frontPreview.Verdict == FrontVerdict.Verified ? "监听者已核验，待检测" : "身份待核验");
        }

        string ObservedPath()
        {
            var config = managed == null ? measured : managed.Config;
            if (config == null) return DescribePath(protocol.SelectedIndex != (int)ProxyKind.Current);
            string path = config.Kind == ProxyKind.Current ? "当前网络" : config.Front == 0 ? "直连供应商" : "经核验的本机前置";
            return (last != null && last.Count > 0 ? "实测 · " : "本轮尝试 · ") + path;
        }

        void UpdateControls()
        {
            if (IsDisposed) return;
            ApplyPendingResume();
            bool edit = managed == null && !launchPending;
            openWebDiagnosis.Enabled = managed != null && !sharing;
            if (webWindow != null && !webWindow.IsDisposed) webWindow.RefreshWeb();
            bool proxy = protocol.SelectedIndex != (int)ProxyKind.Current;
            advancedFields.Visible = advancedOpen;
            paste.Enabled = edit;
            protocol.Enabled = expected.Enabled = edit;
            host.Enabled = port.Enabled = username.Enabled = password.Enabled = connection.Enabled = remember.Enabled = electron.Enabled = edit && proxy;
            frontPort.Enabled = edit && proxy && connection.SelectedIndex == FrontMode;
            forget.Enabled = hasStored;
            UpdatePrivacyControls();
            detect.Enabled = edit && operation == null && !importBlocked && ProtocolConfirmed;
            readingIntent.Enabled = browserIntent.Enabled = edit && proxy;
            electron.Enabled = edit && proxy && !browserIntent.Checked;
            browserState.Text = BrowserStateText(runtime: managed == null ? null : managed.Gate.Status());
            readingIntent.Visible = browserIntent.Visible = electron.Visible = !sharing;
            readingState.Text = sharing ? "微信阅读 · 分享时隐藏" : managed != null ? (managed.ReadingActive ? "微信阅读 · 已绑定本机 Clash" : "微信阅读 · 未开启") :
                verified != null ? (verified.ReadingApproved ? "微信阅读 · 本轮核验通过，待启动" : "微信阅读 · 未开启") :
                readingIntent.Checked ? "微信阅读 · 待核验并确认" : "微信阅读 · 关闭";
            launch.Enabled = detect.Enabled && verified != null && ExitGate.Fresh(last, RouteClock.Live);
            acceptInputs.Visible = importBlocked;
            acceptInputs.Enabled = edit && !sharing;
            acceptInputs.Text = importEdited ? "确认当前输入" : "恢复原输入";
            stop.Enabled = managed != null || operation != null;
            var runtime = managed == null ? null : managed.Gate.Status();
            recheck.Visible = runtime != null;
            recheck.Enabled = runtime != null && runtime.Mode != RouteMode.Locked && !runtime.Probing;
            export.Visible = showingDetails;
            confirmReply.Enabled = managed != null;
            details.Text = "诊断详情";
            routeHint.Text = DescribePath(proxy);
            lineStatus.Text = protocol.Text + "  |  " + ObservedPath() + Environment.NewLine +
                readingState.Text + Environment.NewLine + browserState.Text + Environment.NewLine + DescribeExit();
            if (managed != null)
            {
                string routeState = StatusTitle(runtime) + " · " + StatusDetail(runtime);
                string notification = runtime.Incident == null ? "" : runtime.Incident + "/" + runtime.Mode;
                if (tray.Visible && runtime.Incident != null && notification != lastNotification &&
                    (runtime.Mode == RouteMode.Paused || runtime.Mode == RouteMode.Locked))
                    tray.ShowBalloonTip(4000, StatusTitle(runtime), StatusDetail(runtime), ToolTipIcon.Warning);
                if (notification != lastNotification && notification == "" && lastNotification != null && runtime.Mode == RouteMode.Running && tray.Visible)
                    tray.ShowBalloonTip(4000, "已恢复转发", "如上一条消息失败，请检查后再发送。", ToolTipIcon.Info);
                lastNotification = notification;
                appStatus.Text = "Antigravity " + managed.App.Version + "  |  Google LLC" + Environment.NewLine +
                    "官方默认安装目录" + Environment.NewLine + routeState + Environment.NewLine +
                    (appText ?? "正在观察本轮进程") + Environment.NewLine +
                    (sharing || String.IsNullOrEmpty(notices) ? "" : "最近事件  " + notices + Environment.NewLine) +
                    "系统浏览器、插件、UDP/WebRTC 和系统 DNS 未覆盖。TCP 采样可能漏掉短连接。";
                googleStatus.Text = (String.IsNullOrEmpty(managed.Log.Snapshot()) ? (managed.Log.Status ?? "尚无本轮官方日志证据") : managed.Log.Snapshot()) + Environment.NewLine + Environment.NewLine +
                    (managed.ConfirmedReply ?? "实际回复尚待用户验证") + Environment.NewLine +
                    (managed.ConfirmedReply == null ? "" : "后台模型证据  " + (managed.Log.ModelCorrelation == null ? "未识别" : "已观测") + Environment.NewLine) +
                    (managed.LastRelay == null ? "" : "最近成功转发  " + managed.LastConnection + Environment.NewLine) +
                    "时间邻近无法确认单条加密请求的路由。";
            }
            else
            {
                appStatus.Text = "等待线路匹配及官方应用全新启动。";
                googleStatus.Text = "等待本轮官方日志及测试消息。";
            }
            tray.Text = "Antigravity Route · " + (runtime == null ? (launch.Enabled ? "可启动" : "待检测") : StatusTitle(runtime));
            if (showingDetails) diagnostic.Text = !sharing && localHistory.Checked ? journal.LocalSnapshot() : DiagnosticText();
            guidance.Text = (startup ?? (!ProtocolConfirmed ? ProtocolNeeded : null) ?? (journal.Limited ? "诊断日志已达到容量上限。" :
                journal.Unavailable ? "诊断日志暂不可写。" :
                "检测会查询 ipify 和 AWS。预期出口留空时只观测。IP 白名单模式可留空账号和密码。")) +
                ((protocol.SelectedIndex == 1 || protocol.SelectedIndex == 2) && username.TextLength > 0 ?
                    " 本协议不加密发给供应商的凭据。" : "");
            RenderAero(runtime);
        }

        static string StatusTitle(RouteStatus state)
        {
            switch (state.Mode)
            {
                case RouteMode.Fluctuating: return "出口核验波动";
                case RouteMode.Paused: return "已暂停新连接";
                case RouteMode.Recovering: return "正在确认恢复";
                case RouteMode.Locked: return "已锁定，需处理";
                case RouteMode.Stopped: return "转发已停止";
                case RouteMode.Ready: return "线路已就绪";
                default: return state.SinceRecovery >= 0 && state.SinceRecovery < 15000 ? "已恢复转发" : "正在转发";
            }
        }

        static string StatusDetail(RouteStatus state)
        {
            if (state.Fault != null) return MessageFor(state.Fault) + "。停止后重新检测。";
            string next = state.Probing ? "正在核验 " + (state.Source == 0 ? "ipify" : "AWS") + " · " + state.ProbeAge / 1000 + " 秒" :
                (state.Next == 0 ? "即将复检" : "下次复检 " + (state.Next + 999) / 1000 + " 秒后");
            string when = "上次匹配 " + state.Age / 1000 + " 秒前";
            if (state.Mode == RouteMode.Paused) return (state.Cause == "power_resume" ? "系统唤醒" : "出口证据已过期") +
                "。已建立连接继续，新请求先等待恢复。" + when + " · " + next;
            if (state.Mode == RouteMode.Recovering) return "连续通过 " + state.Streak + "/2 轮 · " + when + " · " + next;
            if (state.Mode == RouteMode.Fluctuating) return "仍可转发 · " + when + " · " + next;
            if (state.SinceRecovery >= 0 && state.SinceRecovery < 15000)
                return "暂停 " + state.RecoveryDuration / 1000 + " 秒，" + (state.RecoveredDenials == 0 ? "没有拒绝新连接。如有消息失败，请确认后再重发。" : "拒绝 " + state.RecoveredDenials + " 条新连接。请确认后再重发失败消息。");
            return when + " · " + next;
        }

        string DescribeExit()
        {
            if (last == null) return startup ?? "等待检测。未指定预期地址时，结果只供核对。";
            string[] states = { "两源一致 · 待核对预期出口", "两源符合预期", "出口不一致", "观测不足", "地址族不一致" };
            return (managed != null && last.Enough && last.Count < 2 ? "单源符合预期，继续转发" : states[(int)last.State]) + "  |  样本 " + last.Count + "/2" + Environment.NewLine +
                "ipify  " + ShowSource(0) + Environment.NewLine + "AWS  " + ShowSource(1);
        }

        string ShowSource(int index)
        {
            if (last.Failures[index] != null) return MessageFor(last.Failures[index]);
            if (last.Samples[index] == null) return "无样本";
            return sharing ? "收到样本" : "收到样本 · " + ExitResult.Mask(last.Samples[index]);
        }

        string BrowserStateText(RouteStatus runtime)
        {
            const string title = "通用网页 · ";
            if (sharing) return title + "分享时隐藏";
#if ROUTE_PREVIEW
            if (previewBrowserStatus != null) return previewBrowserStatus;
#endif
            if (managed != null)
            {
                if (!managed.BrowserActive) return title + "本轮未开启";
                if (runtime.Mode == RouteMode.Paused || runtime.Mode == RouteMode.Recovering) return title + "等待复检";
                if (runtime.Mode == RouteMode.Locked) return title + "线路已锁定";
                return managed.BrowserStatus ?? (title + "已启用，未见新连接");
            }
            if (verified != null) return title + (verified.BrowserApproved ? "已绑定 Clash，待启动" :
                browserIntent.Checked ? "本轮仅核心" : "未开启");
            return title + (browserIntent.Checked ? "待确认 · 需已核验 Clash" : "未开启");
        }

        internal static string BrowserNotice(ReadingEvent entry)
        {
            switch (entry.Outcome)
            {
                case ReadingOutcome.Established: return (entry.Group == WebGroup.Ncbi ? "NCBI" : "通用网页") + "隧道已建立";
                case ReadingOutcome.Rejected: return "网页前置拒绝（403）";
                case ReadingOutcome.Authentication: return "网页前置要求认证（407）";
                case ReadingOutcome.Timeout: return "网页建隧道超时";
                case ReadingOutcome.IdentityChanged: return "共用前置身份变化";
                case ReadingOutcome.IdentityUnknown: return "网页连接身份未核验";
                case ReadingOutcome.Paused: return "网页等待复检";
                case ReadingOutcome.Busy: return "网页连接已满";
                case ReadingOutcome.Refused: return "网页前置拒绝回环连接";
                default: return "网页隧道未建立";
            }
        }

        internal static string ReadingNotice(ReadingOutcome outcome)
        {
            switch (outcome)
            {
                case ReadingOutcome.Established: return "微信隧道已建立";
                case ReadingOutcome.Authentication: return "微信前置要求认证（407）";
                case ReadingOutcome.Rejected: return "微信前置拒绝请求（403）";
                case ReadingOutcome.Timeout: return "微信前置请求超时";
                case ReadingOutcome.IdentityChanged: return "共用前置身份变化";
                case ReadingOutcome.IdentityUnknown: return "无法核验微信前置身份";
                case ReadingOutcome.Paused: return "微信新连接已暂停";
                case ReadingOutcome.Busy: return "微信阅读连接已满";
                default: return "微信隧道未建立";
            }
        }

        internal static string MessageFor(RouteException error)
        {
            string message;
            switch (error.Fault)
            {
                case Fault.Input: message = error.Stage.StartsWith("paste", StringComparison.Ordinal) ?
                    "请粘贴单条有效代理资料，并确认供应商协议" : "请检查入口、端口、成对凭据和预期公网 IPv4"; break;
                case Fault.Permission: message = "Windows 拒绝连接"; break;
                case Fault.Refused: message = "连接被拒绝。前置模式请核对混合端口"; break;
                case Fault.Timeout: message = "连接或读取超时"; break;
                case Fault.Tls: message = "TLS 握手或证书校验失败"; break;
                case Fault.Authentication: message = error.Stage == "front_connect_reply" ? "前置代理要求认证" :
                    error.Stage == "socks_method_reply" ? "供应商拒绝当前 SOCKS5 认证方法" : "供应商拒绝认证，请核对凭据或白名单"; break;
                case Fault.Insufficient: message = "已因前一项结果停止，本源未执行"; break;
                case Fault.FrontOwner: message = error.Stage == "front_path_changed" || error.Stage == "front_peer_changed"
                    ? "前置线路已变化或无法核验。请重新选择线路并检测"
                    : "无法核验 Clash 监听者，已停止前置连接"; break;
                case Fault.FrontConnect: message = "Clash 未能连到供应商"; break;
                case Fault.Target: message = "上游未能连接目标或目标响应异常"; break;
                case Fault.Family: message = "发现不同地址族，暂停转发"; break;
                case Fault.Mismatch: message = "出口与预期不符，暂停转发"; break;
                case Fault.AppActive: message = error.Stage == "legacy_route" ? "旧版 Route 正在运行。请继续使用旧版，或正常退出后重试" :
                    "已存在官方实例。保存工作并正常退出后重试"; break;
                case Fault.Signature: message = "官方组件签名或文件核验失败"; break;
                case Fault.Owner: message = "进程归属未验证，暂停接入"; break;
                case Fault.Bypass: message = "Antigravity 没有走 Route，直接连了" + (error.Stage == "external_tcp" ? "外网" :
                    error.Evidence != null && error.Evidence.EndsWith("/configured_front", StringComparison.Ordinal) ? " Clash" : "其他本机程序") +
                    "。请退出 Antigravity，确认已勾选「同时设置 Electron 代理参数」"; break;
                case Fault.Update: message = "App 已退出或组件变更，需重新核验"; break;
                case Fault.Stale: message = "出口证据过期，请重新检测"; break;
                case Fault.Protocol: message = "代理或测量源返回了无效响应"; break;
                default: message = error.Code == 1 ? "连接提前结束（EOF）" : "连接或读取失败"; break;
            }
            string evidence = error.Progress == ReplyProgress.Zero ? " · 未收到响应字节" :
                error.Progress == ReplyProgress.Partial ? " · 仅收到部分响应" :
                error.Progress == ReplyProgress.Complete ? " · 响应完整" : "";
            string code = error.Fault == Fault.Io && error.Code == 1 ? " 内部 EOF=1" : error.Code == 0 ? "" : " " + error.Code;
            return message + "  [" + error.Stage + code + "]" + evidence +
                (error.Timed ? " · " + error.StageElapsed + " ms · 第 " + error.Attempt + " 次" : "") +
                (error.Deadline == "-" ? "" : " · " + error.Deadline);
        }

        void Ui(Action action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        void ActivateWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized && tray != null && tray.Visible) Hide();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!allowClose && managed != null && e.CloseReason == CloseReason.UserClosing)
            {
                var answer = MessageBox.Show(this, "选择「是」保留转发并隐藏到托盘。\n选择「否」退出工具并停止转发，官方应用仍由你关闭。",
                    Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
                if (answer != DialogResult.No)
                {
                    e.Cancel = true;
                    if (answer == DialogResult.Yes) Hide();
                }
                else if (ConfirmWebDiscard()) allowClose = true;
                else e.Cancel = true;
            }
            base.OnFormClosing(e);
        }
    }
}
