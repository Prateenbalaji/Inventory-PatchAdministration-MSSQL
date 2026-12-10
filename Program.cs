using System;
using System.Windows.Forms;

namespace PatchAdministration
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) =>
                MessageBox.Show(e.Exception.Message, "Patch Administration", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Application.Run(new frmMain());
        }
    }
}
