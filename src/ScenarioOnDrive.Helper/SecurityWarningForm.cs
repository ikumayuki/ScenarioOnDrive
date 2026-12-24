using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using ScenarioOnDrive.Core.Security;

namespace ScenarioOnDrive.Helper
{
    internal enum SecurityPromptDecision
    {
        Cancel = 0,
        AllowOnce = 1,
        TrustAndAllow = 2
    }

    internal sealed class SecurityWarningForm : Form
    {
        public SecurityPromptDecision Decision { get; private set; } = SecurityPromptDecision.Cancel;

        public SecurityWarningForm(string scenarioTitle, IList<ExecutableFinding> findings)
        {
            Text = "ScenarioOnDrive - 実行可能ファイルのセキュリティ確認";
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(760, 440);
            MinimumSize = new Size(640, 360);
            MaximizeBox = false;
            MinimizeBox = false;

            var warningLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 64,
                Padding = new Padding(12, 10, 12, 6),
                BackColor = Color.FromArgb(255, 244, 214),
                ForeColor = Color.FromArgb(90, 50, 0),
                Text = $"シナリオ「{scenarioTitle}」には、PC 上で任意コードを実行できる新規または変更済みのファイル（.dll / .exe 等）が含まれています。\r\n信頼できる共有元のデータであることを確認した上で続行してください。"
            };

            var listView = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true
            };
            listView.Columns.Add("状態", 90);
            listView.Columns.Add("相対パス", 320);
            listView.Columns.Add("サイズ", 90);
            listView.Columns.Add("MD5 ハッシュ", 220);

            foreach (ExecutableFinding f in findings)
            {
                string statusText = f.Status == BinaryTrustStatus.Modified
                    ? "変更検知!"
                    : (f.Status == BinaryTrustStatus.New ? "新規" : "信頼済み");
                var item = new ListViewItem(statusText);
                item.SubItems.Add(f.VirtualPath);
                item.SubItems.Add(FormatSize(f.Size));
                item.SubItems.Add(string.IsNullOrEmpty(f.Md5Checksum) ? "(不明)" : f.Md5Checksum);
                if (f.Status == BinaryTrustStatus.Modified)
                {
                    item.BackColor = Color.FromArgb(255, 224, 224);
                }
                else if (f.Status == BinaryTrustStatus.New)
                {
                    item.BackColor = Color.FromArgb(255, 248, 220);
                }
                listView.Items.Add(item);
            }

            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 48,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(10, 8, 10, 8)
            };

            var cancelBtn = new Button { Text = "キャンセル", Width = 110, Height = 30 };
            cancelBtn.Click += (s, e) => { Decision = SecurityPromptDecision.Cancel; Close(); };

            var trustBtn = new Button { Text = "ハッシュを信頼して許可", Width = 180, Height = 30 };
            trustBtn.Click += (s, e) => { Decision = SecurityPromptDecision.TrustAndAllow; Close(); };

            var allowOnceBtn = new Button { Text = "今回だけ許可して開く", Width = 160, Height = 30 };
            allowOnceBtn.Click += (s, e) => { Decision = SecurityPromptDecision.AllowOnce; Close(); };

            buttonPanel.Controls.Add(cancelBtn);
            buttonPanel.Controls.Add(allowOnceBtn);
            buttonPanel.Controls.Add(trustBtn);

            CancelButton = cancelBtn;

            Controls.Add(listView);
            Controls.Add(warningLabel);
            Controls.Add(buttonPanel);
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
            return (bytes / (1024.0 * 1024.0)).ToString("0.00") + " MB";
        }
    }
}
