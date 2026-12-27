using System;
using System.IO;
using System.Reflection;
using System.Diagnostics;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Apple Music for Discord Setup")]
[assembly: AssemblyVersion("3.1.0.0")]

static class Setup
{
    const string Name = "Apple Music for Discord";
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AppleMusicDiscord";
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AppleMusicDiscord");
    static readonly string App = Path.Combine(Folder, "AppleMusicDiscord.exe");
    static readonly string Uninstaller = Path.Combine(Folder, "Uninstall.exe");
    static readonly string Link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk");

    static bool Ask(string question)
    {
        return MessageBox.Show(question, Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--uninstall")
            {
                // Run from a temporary copy so Windows can remove the installed uninstaller.
                string temp = Path.Combine(Path.GetTempPath(), "AMD-" + Guid.NewGuid().ToString("N") + ".exe");
                File.Copy(Application.ExecutablePath, temp);
                Process.Start(temp, "--remove " + Process.GetCurrentProcess().Id);
                return 0;
            }
            if (args.Length == 2 && args[0] == "--remove")
            {
                try {
                    using (var parent = Process.GetProcessById(int.Parse(args[1])))
                        if (!parent.WaitForExit(5000)) throw new IOException("Close setup and try again.");
                } catch (ArgumentException) { }
                if (!Ask("Finish removing the app from " + Folder + "?")) return 0;
                File.Delete(App);
                File.Delete(Link);
                using (var run = Registry.CurrentUser.OpenSubKey(Run, true))
                    if (run != null && (string)run.GetValue("AppleMusicDiscord") == "\"" + App + "\" --tray")
                        run.DeleteValue("AppleMusicDiscord", false);
                File.Delete(Uninstaller);
                Registry.CurrentUser.DeleteSubKey(Key, false);
                if (Directory.Exists(Folder) && Directory.GetFileSystemEntries(Folder).Length == 0)
                    Directory.Delete(Folder);
                return 0;
            }
            if (!Ask("Install Apple Music for Discord 3.1 for this account?\n\n" + Folder + "\n\nSetup adds a Start menu shortcut. Close any running copy first.")) return 0;
            Directory.CreateDirectory(Folder);
            using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("Player"))
            using (var output = File.Create(App)) payload.CopyTo(output);
            File.Copy(Application.ExecutablePath, Uninstaller, true);
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic shortcut = shell.CreateShortcut(Link);
            shortcut.TargetPath = App;
            shortcut.WorkingDirectory = Folder;
            shortcut.Save();
            using (var key = Registry.CurrentUser.CreateSubKey(Key))
            {
                key.SetValue("DisplayName", Name);
                key.SetValue("DisplayVersion", "3.1.0");
                key.SetValue("DisplayIcon", App);
                key.SetValue("InstallLocation", Folder);
                key.SetValue("UninstallString", "\"" + Uninstaller + "\" --uninstall");
                key.SetValue("NoModify", 1);
                key.SetValue("NoRepair", 1);
            }
            if (Ask("Installation complete. Open Apple Music for Discord now?")) Process.Start(App);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show("Close the app, including its tray icon, and try again.\n\n" + ex.Message, Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
