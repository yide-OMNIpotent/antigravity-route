using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace AntigravityRoute
{
    sealed class WebDiagnosisWindow : Form
    {
        readonly WebDiagnostics data;
        readonly Func<bool> ready, sharing;
        readonly bool front, electron;
        bool confirmingStart;
        readonly Timer timer = new Timer { Interval = 250 };
        readonly Label state = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4) };
        readonly TextBox details = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
            ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window, TabStop = false };
        readonly CheckBox sameReader = new CheckBox { Text = "与计划中的阅读器相同", Checked = true, AutoSize = true };
        readonly Button start = new AeroButton(true), mark = new AeroButton(), stop = new AeroButton(), export = new AeroButton();

        internal WebDiagnosisWindow(WebDiagnostics data, Func<bool> ready, Func<bool> sharing, bool front, bool electron)
        {
            this.data = data; this.ready = ready; this.sharing = sharing; this.front = front; this.electron = electron;
            Text = "网页读取诊断";
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            ClientSize = new Size(620, 478);
            MinimumSize = new Size(420, 360);
            BackColor = AeroArt.Paper;
            ForeColor = AeroArt.Ink;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 4 };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(state, 0, 0);
            layout.Controls.Add(details, 0, 1);
            layout.Controls.Add(sameReader, 0, 2);
            var actions = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 2 };
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            AddAction(actions, start, "开始 80 秒", 0, 0, BeginRound);
            AddAction(actions, mark, "标记已发起", 1, 0, () => { data.Mark(); RefreshWeb(); });
            AddAction(actions, stop, "中断本轮", 0, 1, () =>
            {
                if (confirmingStart) confirmingStart = false;
                else data.Interrupt(WebEnd.UserStopped);
                RefreshWeb();
            });
            AddAction(actions, export, "预览导出", 1, 1, PreviewExport);
            layout.Controls.Add(actions, 0, 3);
            Controls.Add(layout);
            timer.Tick += (s, e) => RefreshWeb();
            FormClosed += (s, e) =>
            {
                timer.Dispose();
                data.Interrupt(WebEnd.WindowClosed);
            };
            Shown += (s, e) => { RefreshWeb(); timer.Start(); };
        }

        static void AddAction(TableLayoutPanel panel, Button button, string text, int column, int row, Action run)
        {
            button.Text = text;
            button.Dock = DockStyle.Fill;
            button.MinimumSize = new Size(0, 36);
            button.Click += (sender, e) => run();
            panel.Controls.Add(button, column, row);
        }

        void BeginRound()
        {
            if (sharing() || !ready()) return;
            if (confirmingStart)
            {
                confirmingStart = false;
                if (data.Start(sameReader.Checked, front, electron) && !ready()) data.Interrupt(WebEnd.Safety);
            }
            else confirmingStart = true;
            RefreshWeb();
        }

        internal void RefreshWeb()
        {
            bool marked;
            int elapsed = data.Elapsed(out marked);
            int phase = WebDiagnostics.Phase(elapsed);
            bool privateMode = sharing();
            bool allowed = ready();
            if (privateMode || !allowed) confirmingStart = false;
            state.MaximumSize = new Size(Math.Max(280, ClientSize.Width - 30), 0);
            if (privateMode) state.Text = "分享模式 · 网页诊断细节已隐藏";
            else if (confirmingStart) state.Text = "准备好一次网页任务。先空闲 20 秒，出现提示后标记并发起。首字节可能只是 TLS 握手。";
            else if (elapsed < 0) state.Text = allowed ? "等待开始 · 背景 20 秒，阅读 40 秒，尾部 20 秒" : "等待受管线路进入正常转发";
            else
            {
                string message = phase == 0 ? "空闲背景 · 暂停其他网页任务" : phase == 1 ?
                    (marked ? "已标记 · 等待本轮网页任务" : "任务阶段 · 立即标记并发起一次网页操作") : "观察尾部 · 请勿发起新请求";
                state.Text = message + "  |  剩余 " + ((WebDiagnostics.Duration - elapsed + 999) / 1000) + " 秒";
            }
            string text = data.Summary(privateMode);
            if (details.Text != text) details.Text = text;
            sameReader.Visible = !privateMode;
            sameReader.Enabled = elapsed < 0;
            start.Enabled = !privateMode && allowed && elapsed < 0;
            mark.Enabled = !privateMode && phase == 1 && !marked;
            start.Text = confirmingStart ? "确认开始" : "开始 80 秒";
            stop.Text = confirmingStart ? "取消确认" : "中断本轮";
            stop.Enabled = confirmingStart || elapsed >= 0;
            export.Enabled = !privateMode && elapsed < 0 && data.HasResults;
        }

        internal static bool SaveSummary(string file, string summary, bool confirmed, bool privateMode)
        {
            if (!confirmed || privateMode) return false;
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream)) writer.WriteLine(summary);
            return true;
        }

        void PreviewExport()
        {
            bool marked;
            if (sharing() || data.Elapsed(out marked) >= 0 || !data.HasResults) return;
            string text = data.Summary(false);
            using (var preview = new Form { Text = "预览网页诊断汇总", Font = Font, StartPosition = FormStartPosition.CenterParent,
                ShowInTaskbar = false, ClientSize = new Size(610, 420), MinimizeBox = false })
            {
                var content = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = text };
                var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.RightToLeft };
                var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
                actions.Controls.Add(cancel);
                actions.Controls.Add(new Button { Text = "继续保存", DialogResult = DialogResult.OK, AutoSize = true });
                preview.Controls.Add(content);
                preview.Controls.Add(actions);
                preview.AcceptButton = preview.CancelButton = cancel;
                if (preview.ShowDialog(this) != DialogResult.OK) return;
            }
            using (var dialog = new SaveFileDialog { Filter = "文本 (*.txt)|*.txt", FileName = "网页诊断汇总.txt",
                OverwritePrompt = true, Title = "导出匿名网页诊断" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try { SaveSummary(dialog.FileName, text, true, sharing()); }
                catch (Exception) { MessageBox.Show(this, "无法创建文件，请选择新的文件名。", Text); }
            }
        }
    }

    sealed partial class MainForm
    {
        readonly Button openWebDiagnosis = new AeroButton();
        WebDiagnosisWindow webWindow;

        void OpenWebDiagnosis()
        {
            var route = managed;
            if (route == null) return;
            if (webWindow != null) { webWindow.Activate(); return; }
            webWindow = new WebDiagnosisWindow(route.Web,
                () => managed == route && route.Gate.Status().Mode == RouteMode.Running,
                () => sharing, route.Config.Front != 0, route.ElectronProxy);
            webWindow.FormClosed += (sender, e) => webWindow = null;
            webWindow.Show(this);
        }

        bool ConfirmWebDiscard()
        {
            if (managed == null || !managed.Web.HasResults) return true;
            return MessageBox.Show(this, "本会话结束后会清除内存中的网页诊断轮次。可先中断活动轮次，再预览导出已记录的汇总。",
                "结束受管会话", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) == DialogResult.OK;
        }
    }
}
