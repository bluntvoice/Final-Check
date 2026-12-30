using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FinalCheck.Installer
{
    internal sealed class Wizard : Form
    {
        private static readonly Color Blue = Color.FromArgb(36, 100, 155);
        private static readonly Color Border = Color.FromArgb(221, 226, 233);
        private static readonly Color Muted = Color.FromArgb(77, 93, 111);
        private readonly Installer installer;
        private readonly Label heading;
        private readonly Label status;
        private readonly TextBox program;
        private readonly TextBox data;
        private readonly Button next;
        private readonly Button cancel;
        private readonly CheckBox launch;
        private readonly float scale;
        private bool busy;
        private bool complete;

        internal Wizard(Installer installer)
        {
            SuspendLayout();
            this.installer = installer;
            Text = "Final Check 安装向导";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Microsoft YaHei UI", 10);
            BackColor = Color.FromArgb(246, 247, 249);
            ForeColor = Color.FromArgb(26, 40, 57);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            // Point fonts already use system DPI. Scale the 96-DPI bounds exactly once,
            // including labels whose preferred size changes when their font is set.
            AutoScaleMode = AutoScaleMode.None;
            using (var graphics = CreateGraphics()) scale = graphics.DpiX / 96f;
            ClientSize = Scaled(0, 0, 684, 510).Size;
            heading = Caption(this, installer.Maintenance ? "原地升级 / 维护" : "安装 Final Check", 28, 18, 380, 42);
            heading.Font = new Font(Font.FontFamily, 17, FontStyle.Bold);
            var version = Caption(this, "Final Check   v" + installer.Version, 390, 24, 266, 32);
            version.ForeColor = Muted;
            version.TextAlign = ContentAlignment.MiddleRight;
            program = Card(76, "程序安装位置", installer.InstallPath, installer.Maintenance,
                installer.Maintenance ? "已确认现有安装，将在原位置升级或维护。" : "请选择本机固定磁盘上的空目录，程序与业务数据须分开存放。");
            data = Card(218, "数据存储位置", installer.DataPath, installer.Preserve,
                installer.Preserve ? "检测到已有业务数据，本次安装将保留原数据位置不动。如需迁移，请安装后在软件「设置 → 存储」内执行安全迁移。" :
                "合同索引、快照、比对历史与格式恢复工作文件存放于此，与程序安装目录分离。后续升级或卸载程序不会删除业务数据，也可随时在软件「设置 → 存储」中迁移。");
            status = Caption(this, "确认两个位置后开始安装。", 28, 386, 628, 50);
            status.ForeColor = Muted;
            status.AutoEllipsis = true;
            launch = new CheckBox { Text = "立即启动 Final Check", Checked = true, Visible = false,
                Bounds = Scaled(28, 450, 296, 37) };
            Controls.Add(launch);
            cancel = ActionButton(this, "取消", 406, 448, 104);
            cancel.Click += delegate { Close(); };
            next = ActionButton(this, "开始安装", 522, 448, 134);
            next.BackColor = Blue;
            next.ForeColor = Color.White;
            next.FlatAppearance.BorderSize = 0;
            next.Click += Continue;
            CancelButton = cancel;
            FormClosing += delegate(object sender, FormClosingEventArgs args) { args.Cancel = busy; };
            ResumeLayout(true);
        }

        private Rectangle Scaled(int x, int y, int width, int height)
        {
            return Rectangle.Round(new RectangleF(x * scale, y * scale, width * scale, height * scale));
        }

        private Label Caption(Control parent, string text, int x, int y, int width, int height)
        {
            var label = new Label { Text = text, TextAlign = ContentAlignment.MiddleLeft,
                Bounds = Scaled(x, y, width, height), UseMnemonic = false };
            parent.Controls.Add(label);
            return label;
        }

        private Button ActionButton(Control parent, string text, int x, int y, int width)
        {
            var button = new Button { Text = text, Bounds = Scaled(x, y, width, 40),
                BackColor = Color.White, ForeColor = Blue, FlatStyle = FlatStyle.Flat,
                TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand };
            button.FlatAppearance.BorderColor = Border;
            parent.Controls.Add(button);
            return button;
        }

        private TextBox Card(int y, string title, string initial, bool locked, string help)
        {
            int height = y == 76 ? 130 : 164;
            var card = new Panel { Bounds = Scaled(28, y, 628, height), BackColor = Color.White };
            card.Paint += delegate(object sender, PaintEventArgs e)
            {
                ControlPaint.DrawBorder(e.Graphics, card.ClientRectangle, Border, ButtonBorderStyle.Solid);
            };
            Controls.Add(card);
            Caption(card, title, 18, 10, 520, 26).Font = new Font(Font, FontStyle.Bold);
            var field = new TextBox { Text = initial, ReadOnly = locked, AccessibleName = title,
                Bounds = Scaled(18, 51, 480, 30), BorderStyle = BorderStyle.FixedSingle };
            card.Controls.Add(field);
            var browse = ActionButton(card, "浏览…", 510, 43, 100);
            browse.Enabled = !locked;
            browse.Click += delegate
            {
                using (var dialog = new FolderBrowserDialog { Description = title, ShowNewFolderButton = false })
                {
                    if (Directory.Exists(field.Text)) dialog.SelectedPath = field.Text;
                    if (dialog.ShowDialog(this) == DialogResult.OK) field.Text = dialog.SelectedPath;
                }
            };
            var hint = Caption(card, help, 18, 88, 592, height - 94);
            hint.ForeColor = Muted;
            hint.Font = new Font(Font.FontFamily, 9);
            hint.TextAlign = ContentAlignment.TopLeft;
            return field;
        }

        private static void ShowResult(TextBox field, string path, string description)
        {
            field.Text = path;
            field.ReadOnly = true;
            field.Parent.Enabled = true;
            foreach (Control child in field.Parent.Controls)
            {
                if (child is Button) child.Visible = false;
                if (child is Label && child.Top > field.Top) child.Text = description;
            }
            field.Width = field.Parent.ClientSize.Width - 2 * field.Left;
        }

        private async void Continue(object sender, EventArgs args)
        {
            if (complete)
            {
                try
                {
                    if (launch.Checked) installer.Launch();
                    Close();
                }
                catch (Exception error) { MessageBox.Show(this, "启动失败。\n" + error.Message, Text); }
                return;
            }
            var installPath = program.Text;
            var dataPath = data.Text;
            busy = true;
            next.Enabled = cancel.Enabled = program.Parent.Enabled = data.Parent.Enabled = false;
            string stage = "获取安装锁";
            try
            {
                await Task.Run(() => installer.Install(installPath, dataPath,
                    label => Invoke(new Action(() => { stage = label; status.Text = label + "…"; }))));
                complete = true;
                heading.Text = "安装完成";
                ShowResult(program, installer.InstallPath, "程序文件和更新组件已就位。");
                ShowResult(data, installer.DataPath, installer.Preserve ? "已保留原有业务数据位置。" :
                    "数据位置已配置。首次启动时将初始化数据库，后续可在「设置 → 存储」中迁移。");
                status.Text = "Final Check 已安装，程序和数据位置如上。";
                launch.Visible = true;
                cancel.Visible = false;
                next.Text = "完成";
            }
            catch (Exception error)
            {
                status.Text = stage + "失败。请检查后重试。";
                MessageBox.Show(this, stage + "失败。\n" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                cancel.Enabled = program.Parent.Enabled = data.Parent.Enabled = true;
            }
            finally { next.Enabled = true; busy = false; }
        }
    }
}
