using System.Collections.Generic;
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace AntigravityRoute
{
    static class AeroArt
    {
        internal static readonly Color Paper = Color.FromArgb(255, 253, 250);
        internal static readonly Color Card = Color.FromArgb(247, 244, 238);
        internal static readonly Color Ink = Color.FromArgb(49, 39, 31);
        internal static readonly Color Muted = Color.FromArgb(105, 94, 79);
        internal static readonly Color Accent = Color.FromArgb(195, 58, 34);
        internal static readonly Color Green = Color.FromArgb(32, 119, 93);
        internal static readonly Color Amber = Color.FromArgb(144, 86, 17);
        internal static readonly Color Red = Color.FromArgb(173, 41, 34);
        internal static readonly Color Border = Color.FromArgb(225, 215, 202);

        internal static T Load<T>(string name, Func<Stream, T> decode)
        {
            using (var stream = typeof(AeroArt).Assembly.GetManifestResourceStream(name))
                return stream == null ? default(T) : decode(stream);
        }

        internal static GraphicsPath Rounded(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            int diameter = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height));
            if (diameter <= 0) return path;
            path.AddArc(rect.Left, rect.Top, diameter, diameter, 180, 90);
            path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270, 90);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    sealed class AeroButton : Button
    {
        readonly bool primary;
        bool hover;
        internal AeroButton(bool primary = false)
        {
            this.primary = primary;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = AeroArt.Paper;
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(AeroArt.Paper);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = Rectangle.Inflate(ClientRectangle, -1, -1);
            if (rect.Width < 3 || rect.Height < 3) return;
            int radius = Math.Max(7, (int)(g.DpiX / 96 * 11));
            Color fill = !Enabled ? AeroArt.Card : primary ? (hover ? Color.FromArgb(174, 50, 30) : AeroArt.Accent) :
                hover ? AeroArt.Card : AeroArt.Paper;
            using (var shape = AeroArt.Rounded(rect, radius))
            using (var brush = new SolidBrush(fill))
            using (var pen = new Pen(primary && Enabled ? fill : AeroArt.Border))
            {
                g.FillPath(brush, shape);
                g.DrawPath(pen, shape);
            }
            TextRenderer.DrawText(g, Text, Font, Rectangle.Inflate(rect, -6, -2),
                !Enabled ? AeroArt.Muted : primary ? Color.White : AeroArt.Ink,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(rect, -5, -5));
        }
    }

    sealed class AeroScene : Control
    {
        readonly Image picture = AeroArt.Load("Route.Aero.Scene", s => { using (var image = Image.FromStream(s)) return new Bitmap(image); });
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(AeroArt.Paper);
            if (picture == null || Width < 4 || Height < 4) return;
            using (var shape = AeroArt.Rounded(ClientRectangle, 16))
            {
                e.Graphics.SetClip(shape);
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                int height = Width * picture.Height / picture.Width;
                if (height >= Height) e.Graphics.DrawImage(picture, 0, (Height - height) / 4, Width, height);
                else
                {
                    int width = Height * picture.Width / picture.Height;
                    e.Graphics.DrawImage(picture, (Width - width) / 2, 0, width, Height);
                }
            }
        }
        protected override void Dispose(bool disposing)
        { if (disposing && picture != null) picture.Dispose(); base.Dispose(disposing); }
    }

    sealed partial class MainForm
    {
        readonly Panel homePage = new Panel(), settingsPage = new Panel(), diagnosticsPage = new Panel();
        readonly Label headline = new Label(), subline = new Label(), providerValue = new Label(), pathValue = new Label(), exitValue = new Label();
        readonly Button homeDetect = new AeroButton(), settingsDetect = new AeroButton(true);
        AeroScene scene;
#if ROUTE_PREVIEW
        RouteStatus previewStatus;
        RoutePreview preview;
#endif
        readonly Button forget = new AeroButton(), editPrivate = new AeroButton(), acceptInputs = new AeroButton();
        readonly Button[] share = { new AeroButton(), new AeroButton(), new AeroButton() };
        readonly CheckBox localHistory = new CheckBox { Text = "查看本机历史", AutoSize = true };
        readonly System.Windows.Forms.Timer revealTimer = new System.Windows.Forms.Timer { Interval = 30000 };
        readonly Dictionary<Control, Label> privateFields = new Dictionary<Control, Label>();
        bool sharing, privateVisible;
        int page;

        void Build()
        {
            BackColor = AeroArt.Paper;
            ForeColor = AeroArt.Ink;
            InitSettings();

            var home = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 14, 20, 18), ColumnCount = 1, RowCount = 5 };
            home.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            home.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            for (int i = 1; i < 5; i++) home.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Resize += (s, e) => { if (initialized) UpdateControls(); };
            scene = new AeroScene { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 14), AccessibleName = "纸翼山景" };
            home.Controls.Add(scene, 0, 0);

            var titles = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(0, 2, 0, 8) };
            titles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            StyleText(headline, 22, true, ContentAlignment.MiddleCenter);
            headline.MinimumSize = new Size(1, 38);
            StyleText(subline, 9, false, ContentAlignment.MiddleCenter);
            subline.MinimumSize = new Size(1, 35);
            titles.Controls.Add(headline);
            titles.Controls.Add(subline);
            home.Controls.Add(titles, 0, 1);

            var card = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(12, 7, 12, 7),
                BackColor = AeroArt.Card, Margin = new Padding(0, 8, 0, 14) };
            card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
            card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
            SummaryField(card, 0, "静态 ISP", providerValue);
            SummaryField(card, 1, "前置线路", pathValue);
            SummaryField(card, 2, "出口核验", exitValue);
            home.Controls.Add(card, 0, 2);

            var action = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 8) };
            action.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
            action.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
            var main = new Panel { Dock = DockStyle.Fill, Height = 48, Margin = new Padding(0, 0, 8, 0) };
            var minor = new Panel { Dock = DockStyle.Fill, Height = 48, Margin = new Padding(0) };
            SetAction(launch, "启动 Antigravity", async (s, e) => { if (liveWindow) await Launch(); });
            SetAction(stop, "停止转发", (s, e) => { if (liveWindow) StopRoute(); });
            SetAction(detect, "检测线路", async (s, e) => { if (liveWindow) await Detect(); });
            SetAction(homeDetect, "重新检测", async (s, e) => { if (liveWindow) await Detect(); });
            SetAction(recheck, "立即复检", (s, e) => { if (liveWindow && managed != null) managed.Recheck(); });
            main.Controls.Add(launch); main.Controls.Add(stop); main.Controls.Add(detect);
            minor.Controls.Add(homeDetect); minor.Controls.Add(recheck);
            action.Controls.Add(main, 0, 0); action.Controls.Add(minor, 1, 0);
            home.Controls.Add(action, 0, 3);

            var foot = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3 };
            for (int i = 0; i < 3; i++) foot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3));
            SetAction(advanced, "接入设置", (s, e) => SelectPage(1));
            SetAction(details, "诊断详情", (s, e) => SelectPage(2));
            advanced.Height = details.Height = 36;
            foot.Controls.Add(advanced, 0, 0); foot.Controls.Add(details, 1, 0);
            AddShare(foot, 2, 0, 0);
            home.Controls.Add(foot, 0, 4);

            homePage.Controls.Add(home);
            MakeSettings();
            MakeDiagnostics();
            foreach (var p in new[] { homePage, settingsPage, diagnosticsPage })
            { p.Dock = DockStyle.Fill; p.BackColor = AeroArt.Paper; Controls.Add(p); }
            SelectPage(0);
        }

        void InitSettings()
        {
            protocol.DropDownStyle = connection.DropDownStyle = ComboBoxStyle.DropDownList;
            protocol.Items.AddRange(new object[] { "HTTPS CONNECT", "HTTP CONNECT", "SOCKS5", "仅检测当前出口", "待确认供应商协议" });
            protocol.SelectedIndex = UnconfirmedProtocol;
            connection.Items.AddRange(new object[] { "自动识别", "直连供应商", "经已核验的本机代理连接" });
            connection.SelectedIndex = AutoMode;
            port.Minimum = frontPort.Minimum = 1;
            port.Maximum = frontPort.Maximum = 65535;
            port.Value = 443;
            password.UseSystemPasswordChar = true;
            protocol.SelectedIndexChanged += (s, e) => Edited();
            connection.SelectedIndexChanged += async (s, e) =>
            {
                if (initialized && !batchEdit && connection.SelectedIndex == FrontMode) frontManual = true;
                Edited();
                if (liveWindow && initialized && !batchEdit) await RefreshFront();
            };
            port.ValueChanged += (s, e) => Edited();
            frontPort.ValueChanged += (s, e) => { if (initialized && !batchEdit) frontManual = true; Edited(); };
            expected.TextChanged += (s, e) => { if (initialized && !batchEdit) { expectedManual = true; expectedNeedsReview = false; } Edited(); };
            foreach (var field in new[] { host, username, password }) field.TextChanged += (s, e) => Edited();
            revealTimer.Tick += (s, e) => HidePrivateFields();
            FormClosed += (s, e) => revealTimer.Dispose();
            VisibleChanged += (s, e) => { if (initialized && !Visible) HidePrivateFields(); };
            Resize += (s, e) => { if (WindowState == FormWindowState.Minimized) HidePrivateFields(); };
        }

        void MakeSettings()
        {
            var surface = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 12, 18, 14), ColumnCount = 1, RowCount = 3 };
            surface.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            surface.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            surface.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            surface.Controls.Add(PageHeader("接入设置", paste, "粘贴并识别", (s, e) => { if (liveWindow && !sharing) Paste(); }), 0, 0);
            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            advancedFields.AutoSize = true;
            advancedFields.Dock = DockStyle.Top;
            advancedFields.ColumnCount = 2;
            advancedFields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            advancedFields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            Field(0, 0, "供应商协议", protocol); Field(1, 0, "连接方式", connection);
            Field(0, 1, "供应商主机", host); Field(1, 1, "供应商端口", port);
            Field(0, 2, "用户名", username); Field(1, 2, "密码", password);
            Field(0, 3, "预期公网 IPv4", expected); Field(1, 3, "Clash 混合端口", frontPort);
            remember.Text = "验证成功后记住线路与凭据";
            electron.Text = "同时设置 Electron 代理参数";
            // Without it the client follows the Windows proxy or connects directly, and the session locks.
            electron.Checked = true;
            readingIntent.Text = "微信阅读（仅本次会话）";
            browserIntent.Text = "通用网页浏览（仅本次会话）";
            readingIntent.CheckedChanged += (s, e) => AccessOptionsChanged();
            browserIntent.CheckedChanged += (s, e) => BrowserOptionChanged();
            electron.CheckedChanged += (s, e) => AccessOptionsChanged();
            remember.AutoSize = electron.AutoSize = readingIntent.AutoSize = browserIntent.AutoSize = true;
            remember.Margin = electron.Margin = readingIntent.Margin = browserIntent.Margin = new Padding(4, 10, 4, 2);
            advancedFields.Controls.Add(remember, 0, 4); advancedFields.SetColumnSpan(remember, 2);
            advancedFields.Controls.Add(electron, 0, 5); advancedFields.SetColumnSpan(electron, 2);
            advancedFields.Controls.Add(readingIntent, 0, 6); advancedFields.SetColumnSpan(readingIntent, 2);
            advancedFields.Controls.Add(browserIntent, 0, 7); advancedFields.SetColumnSpan(browserIntent, 2);
            int row = 8;
            foreach (var entry in new[] { readingState, browserState, routeHint, guidance })
            {
                StyleText(entry, 9, false, ContentAlignment.MiddleLeft);
                advancedFields.Controls.Add(entry, 0, row++);
                advancedFields.SetColumnSpan(entry, 2);
            }
            scroll.Controls.Add(advancedFields);
            surface.Controls.Add(scroll, 0, 1);
            var actions = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            SetAction(editPrivate, "查看或编辑私密字段", (s, e) =>
            {
                if (sharing) return;
                if (privateVisible) HidePrivateFields();
                else { privateVisible = true; revealTimer.Start(); UpdatePrivacyControls(); }
            });
            SetAction(forget, "忘记已保存线路", (s, e) => { if (liveWindow) Forget(); });
            editPrivate.MinimumSize = forget.MinimumSize = new Size(0, 36);
            actions.Controls.Add(editPrivate, 0, 0);
            actions.Controls.Add(forget, 1, 0);
            AddShare(actions, 0, 1, 1);
            SetAction(settingsDetect, "检测线路", async (s, e) => { if (liveWindow) { SelectPage(0); await Detect(); } });
            settingsDetect.MinimumSize = new Size(0, 44);
            actions.Controls.Add(settingsDetect, 1, 1);
            SetAction(acceptInputs, "恢复原输入", (s, e) => AcceptRetainedInputs());
            acceptInputs.MinimumSize = new Size(0, 36);
            acceptInputs.Visible = false;
            actions.Controls.Add(acceptInputs, 0, 2);
            actions.SetColumnSpan(acceptInputs, 2);
            surface.Controls.Add(actions, 0, 2);
            settingsPage.Controls.Add(surface);
        }

        void MakeDiagnostics()
        {
            var panels = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 12, 18, 14), ColumnCount = 1, RowCount = 3 };
            panels.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panels.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            panels.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panels.Controls.Add(PageHeader("诊断详情", export, "导出诊断", (s, e) => { if (liveWindow) Export(); }), 0, 0);
            status.Dock = DockStyle.Fill;
            AddTab("线路", lineStatus);
            AddTab("桌面与后端", appStatus);
            AddTab("Google 服务", googleStatus);
            var events = new Panel { Dock = DockStyle.Fill };
            localHistory.Dock = DockStyle.Bottom;
            localHistory.CheckedChanged += (s, e) => { if (initialized) UpdateControls(); };
            SetAction(openWebDiagnosis, "网页读取诊断", (s, e) => { if (liveWindow) OpenWebDiagnosis(); });
            openWebDiagnosis.Dock = DockStyle.Bottom;
            openWebDiagnosis.Height = 38;
            openWebDiagnosis.Enabled = false;
            events.Controls.Add(diagnostic);
            events.Controls.Add(localHistory);
            events.Controls.Add(openWebDiagnosis);
            AddTab("近期事件", events);
            panels.Controls.Add(status, 0, 1);
            SetAction(confirmReply, "记录已收到完整回复", (s, e) => { if (liveWindow) ConfirmReply(); });
            confirmReply.MinimumSize = new Size(0, 38);
            var actions = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            AddShare(actions, 0, 0, 2);
            actions.Controls.Add(confirmReply, 1, 0);
            panels.Controls.Add(actions, 0, 2);
            diagnosticsPage.Controls.Add(panels);
        }

        Control PageHeader(string heading, Button extra, string action, EventHandler click)
        {
            var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, 0, 0, 9) };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 54));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108));
            var back = new AeroButton();
            SetAction(back, "返回", (s, e) => SelectPage(0));
            back.Height = 36;
            header.Controls.Add(back, 0, 0);
            var title = new Label { Text = heading };
            StyleText(title, 16, true, ContentAlignment.MiddleLeft);
            header.Controls.Add(title, 1, 0);
            SetAction(extra, action, click);
            extra.Height = 36;
            header.Controls.Add(extra, 2, 0);
            return header;
        }

        void Field(int x, int y, string title, Control input)
        {
            var cell = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, RowCount = 2, AutoSize = true, Margin = new Padding(0, 4, 9, 8) };
            var caption = new Label { Text = title };
            StyleText(caption, 9, false, ContentAlignment.MiddleLeft);
            caption.ForeColor = AeroArt.Muted;
            input.Dock = DockStyle.Top;
            input.MinimumSize = new Size(1, 26);
            input.AccessibleName = title;
            cell.Controls.Add(caption, 0, 0);
            if (input == protocol || input == connection) cell.Controls.Add(input, 0, 1);
            else
            {
                var field = new Panel { Dock = DockStyle.Top, Height = 27 };
                var hidden = new Label { Dock = DockStyle.Fill, Text = "已隐藏", Padding = new Padding(3),
                    BackColor = AeroArt.Card, ForeColor = AeroArt.Muted };
                input.Height = field.Height;
                field.Controls.Add(input);
                field.Controls.Add(hidden);
                hidden.BringToFront();
                privateFields.Add(input, hidden);
                cell.Controls.Add(field, 0, 1);
            }
            advancedFields.Controls.Add(cell, x, y);
        }

        static void SummaryField(TableLayoutPanel panel, int y, string name, Label value)
        {
            var title = new Label { Text = name, MinimumSize = new Size(1, 32) };
            StyleText(title, 9, false, ContentAlignment.MiddleLeft);
            title.ForeColor = AeroArt.Muted;
            StyleText(value, 9, true, ContentAlignment.MiddleRight);
            value.MinimumSize = new Size(1, 32);
            panel.Controls.Add(title, 0, y);
            panel.Controls.Add(value, 1, y);
        }

        static void StyleText(Label control, float point, bool bold, ContentAlignment align)
        {
            control.Font = new Font("Microsoft YaHei UI", point, bold ? FontStyle.Bold : FontStyle.Regular);
            control.TextAlign = align;
            control.AutoSize = true;
            control.Dock = DockStyle.Top;
            control.Margin = new Padding(3);
        }

        static void SetAction(Button button, string caption, EventHandler click)
        {
            button.Text = caption;
            button.Dock = DockStyle.Fill;
            button.AutoSize = false;
            button.Click += click;
        }

        void AddShare(TableLayoutPanel panel, int column, int row, int index)
        {
            var toggle = share[index];
            SetAction(toggle, "开启分享模式", (s, e) => SetSharing(!sharing));
            toggle.MinimumSize = new Size(0, 36);
            panel.Controls.Add(toggle, column, row);
        }

        void SetSharing(bool value)
        {
            sharing = value;
            if (value) { localHistory.Checked = false; HidePrivateFields(); }
            UpdateControls();
        }

        void HidePrivateFields()
        {
            privateVisible = false;
            revealTimer.Stop();
            UpdatePrivacyControls();
        }

        void UpdatePrivacyControls()
        {
            bool reveal = privateVisible && !sharing;
            foreach (var field in privateFields)
            {
                field.Key.Visible = reveal;
                field.Value.Visible = !reveal;
            }
            editPrivate.Enabled = !sharing;
            editPrivate.Text = reveal ? "隐藏私密字段" : "查看或编辑私密字段";
            paste.Enabled = paste.Enabled && !sharing;
            localHistory.Enabled = !sharing;
            foreach (var toggle in share) toggle.Text = sharing ? "退出分享模式" : "开启分享模式";
        }

        internal void SelectPage(int target)
        {
            if (target != 1) HidePrivateFields();
            if (target != 2) localHistory.Checked = false;
            page = target;
            advancedOpen = target == 1;
            showingDetails = target == 2;
            homePage.Visible = target == 0;
            settingsPage.Visible = target == 1;
            diagnosticsPage.Visible = target == 2;
            if (initialized) UpdateControls();
        }

        void RenderAero(RouteStatus runtime)
        {
            bool canStart = launch.Enabled;
            var result = last;
#if ROUTE_PREVIEW
            if (previewStatus != null)
            {
                runtime = previewStatus;
                canStart = previewStatus.Mode == RouteMode.Ready;
                result = previewStatus.Result;
            }
#endif
            bool active = runtime != null && runtime.Mode != RouteMode.Ready && runtime.Mode != RouteMode.Stopped;
            bool issue = runtime != null && runtime.Mode != RouteMode.Running && runtime.Mode != RouteMode.Ready;
            bool detected = result != null;
            bool busy = operation != null;
            headline.Text = runtime != null ? StatusTitle(runtime) : importBlocked ? "线路导入失败" :
                startup == ResumeNotice ? "唤醒后需重新检测" : busy ? "正在检测线路" :
                canStart ? "线路已就绪" : detected ? "请检查线路" : "等待检测";
            headline.ForeColor = runtime != null && runtime.Mode == RouteMode.Locked ? AeroArt.Red :
                issue || (detected && !canStart && !active) ? AeroArt.Amber : canStart || active ? AeroArt.Green : AeroArt.Ink;
            int wrap = Math.Max(260, ClientSize.Width - homePage.Padding.Horizontal - 52);
            subline.MaximumSize = new Size(wrap, 0);
            routeHint.MaximumSize = guidance.MaximumSize = new Size(wrap, 0);
            foreach (Control slot in homePage.Controls[0].Controls) slot.MaximumSize = new Size(Math.Max(100, ClientSize.Width - 42), 0);
            subline.ForeColor = AeroArt.Muted;
            subline.Text = active ? StatusDetail(runtime) : (startup ?? (!ProtocolConfirmed ? ProtocolNeeded : null) ?? (canStart ? "ipify 与 AWS 的出口地址一致" :
                runtime != null && runtime.Mode == RouteMode.Stopped ? "重新检测后可启动。" :
                detected ? DescribeExit().Split(new[] { Environment.NewLine }, StringSplitOptions.None)[0] : "在接入设置中粘贴或填写供应商资料。"));
            providerValue.Text = protocol.SelectedIndex == UnconfirmedProtocol ? "待确认协议" : protocol.Text;
            pathValue.Text = ObservedPath() + (sharing ? "" : Environment.NewLine + readingState.Text +
                Environment.NewLine + browserState.Text);
            exitValue.Text = result == null ? "尚无样本" : result.Count + "/2 样本 · " +
                (result.State == ExitState.Match || (active && result.Enough) ? (issue && runtime.Mode != RouteMode.Fluctuating ? "上轮符合预期" : "符合预期") :
                    result.State == ExitState.Confirm ? "一致，待核对" :
                    result.State == ExitState.Mismatch ? "不一致" : result.State == ExitState.Family ? "地址族不符" : "观测不足");
            scene.Visible = !issue || ClientSize.Height >= 550;
            detect.Visible = !active && !canStart;
            launch.Visible = canStart;
            launch.Enabled = canStart;
            stop.Visible = active || busy;
#if ROUTE_PREVIEW
            if (previewStatus != null) stop.Enabled = active;
#endif
            if (busy) { stop.BringToFront(); stop.Text = "取消检测"; }
            else stop.Text = "停止转发";
            homeDetect.Visible = canStart;
            homeDetect.Enabled = !busy;
            recheck.Visible = active;
            recheck.Enabled = active && runtime.Mode != RouteMode.Locked && !runtime.Probing;
            settingsDetect.Enabled = detect.Enabled && !active && !busy;
            export.Visible = page == 2;
        }
    }
}
