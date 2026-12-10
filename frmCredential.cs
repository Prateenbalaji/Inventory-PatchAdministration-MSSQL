using System;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace PatchAdministration
{
    /// <summary>
    /// Patch account pop-up (service / admin account with local admin + WinRM on the servers and read on the patch share).
    /// The password is saved only with Windows DPAPI (CurrentUser): just this Windows login on this PC can decrypt it,
    /// so a scheduled run can use it; the runner deletes the file when the run ends.
    /// </summary>
    internal class frmCredential : Form
    {
        static string AppData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PatchAdministration");
        static string LastUserFile => Path.Combine(AppData, "last_patch_account.txt");
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PatchAdministration.PatchAccount");

        readonly TextBox txtUser = new TextBox(), txtPwd = new TextBox { UseSystemPasswordChar = true };
        public string UserName => txtUser.Text.Trim();

        public frmCredential(string forWhat)
        {
            Text = "Patch Account";
            Icon = frmMain.AppIcon;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            Size = new Size(520, 300);
            Font = new Font("Microsoft Sans Serif", 8.25f);

            var info = new Label
            {
                Dock = DockStyle.Top, Height = 92, Padding = new Padding(10, 10, 10, 0),
                Text = $"Account used to patch {forWhat}:\r\n" +
                       "  - local admin + remote PowerShell (WinRM) on the server(s)\r\n" +
                       $"  - read access to {PatchRepo.Root}\r\n" +
                       "SQL checks still use " + Db.CurrentUser + ". The password is kept encrypted for your Windows login only and deleted after the run.",
            };
            var tl = new TableLayoutPanel { Dock = DockStyle.Top, Height = 70, ColumnCount = 2, Padding = new Padding(10, 0, 20, 0) };
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            tl.Controls.Add(new Label { Text = "Account (DOMAIN\\user):", TextAlign = ContentAlignment.MiddleRight, Dock = DockStyle.Fill });
            txtUser.Dock = DockStyle.Fill; tl.Controls.Add(txtUser);
            tl.Controls.Add(new Label { Text = "Password:", TextAlign = ContentAlignment.MiddleRight, Dock = DockStyle.Fill });
            txtPwd.Dock = DockStyle.Fill; tl.Controls.Add(txtPwd);

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 42, Padding = new Padding(8) };
            var ok = new Button { Text = "OK", Width = 90 };
            var cancel = new Button { Text = "Cancel", Width = 90, DialogResult = DialogResult.Cancel };
            btns.Controls.AddRange(new Control[] { cancel, ok });
            Controls.Add(tl); Controls.Add(info); Controls.Add(btns);
            AcceptButton = ok; CancelButton = cancel;

            try { if (File.Exists(LastUserFile)) txtUser.Text = File.ReadAllText(LastUserFile).Trim(); } catch { }
            Shown += (s, e) => (txtUser.Text == "" ? txtUser : txtPwd).Focus();
            ok.Click += (s, e) =>
            {
                if (!UserName.Contains("\\") && !UserName.Contains("@"))
                {
                    MessageBox.Show(this, "Enter the account as DOMAIN\\user (e.g. CONTOSO\\a12345).", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (txtPwd.Text == "") { txtPwd.Focus(); return; }
                DialogResult = DialogResult.OK;
            };
        }

        /// <summary>Writes "user\nDPAPI(base64)" - read back by PatchRunner.ps1.</summary>
        public void Save(string file)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(txtPwd.Text), Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllText(file, UserName + "\n" + Convert.ToBase64String(enc));
            txtPwd.Clear();
            try { File.WriteAllText(LastUserFile, UserName); } catch { }
        }

        /// <summary>Shows the pop-up and saves to <paramref name="file"/>. False = cancelled.</summary>
        public static bool Ask(IWin32Window owner, string forWhat, string file)
        {
            using (var f = new frmCredential(forWhat))
            {
                if (f.ShowDialog(owner) != DialogResult.OK) return false;
                f.Save(file);
                return true;
            }
        }
    }
}
