using System;
using System.IO;
using System.Reflection;
using System.Diagnostics;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Apple Music for Discord Setup")]
[assembly: AssemblyInformationalVersion("3.2.0-beta.4")]
[assembly: AssemblyVersion("3.2.0.0")]

static class Setup
{
    const string Name = "Apple Music for Discord";
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AppleMusicDiscord";
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string Folder { get { return Path.Combine(Paths.Local(), "Programs", "AppleMusicDiscord"); } }
    static string App { get { return Path.Combine(Folder, "AppleMusicDiscord.exe"); } }
    static string Uninstaller { get { return Path.Combine(Folder, "Uninstall.exe"); } }
    static string Link { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Name + ".lnk"); } }

    static IDisposable ReserveTargets()
    {
        Paths.Check(App);
        Paths.Check(Uninstaller);
        Paths.Check(Link);
        if (String.Equals(Application.ExecutablePath, App, StringComparison.OrdinalIgnoreCase) ||
            String.Equals(Application.ExecutablePath, Uninstaller, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Run the downloaded setup from outside the installation folder.");
        bool first;
        var guard = new System.Threading.Mutex(false, "AppleMusicDiscordApp", out first);
        if (first) return guard;
        guard.Dispose();
        throw new IOException("The player or another setup is still running.");
    }

    static bool Ask(string question)
    {
        return MessageBox.Show(question, Name, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    static void Extract(Stream output)
    {
        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("Player"))
        {
            if (payload == null || payload.Length == 0) throw new InvalidDataException("Player is missing.");
            payload.CopyTo(output);
        }
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--verify")
        {
            try
            {
                using (var output = new MemoryStream())
                {
                    Extract(output);
                    using (var expected = File.OpenRead(args[1]))
                    {
                        if (expected.Length != output.Length) return 2;
                        foreach (byte b in output.ToArray()) if (expected.ReadByte() != b) return 2;
                        return 0;
                    }
                }
            }
            catch (Exception) { return 1; }
        }
        try
        {
            if (args.Length == 1 && args[0] == "--uninstall")
            {
                // Run from a temporary copy so Windows can remove the installed uninstaller.
                if (!String.Equals(Application.ExecutablePath, Uninstaller, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Use the installed uninstaller.");
                string temp = Path.Combine(Paths.Staging(), "Remove.exe");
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
                using (ReserveTargets())
                {
                    File.Delete(App);
                    File.Delete(Link);
                    using (var run = Registry.CurrentUser.OpenSubKey(Run, true))
                        if (run != null && (string)run.GetValue("AppleMusicDiscord") == "\"" + App + "\" --tray")
                            run.DeleteValue("AppleMusicDiscord", false);
                    File.Delete(Uninstaller);
                    Registry.CurrentUser.DeleteSubKey(Key, false);
                    if (Directory.Exists(Folder) && Directory.GetFileSystemEntries(Folder).Length == 0)
                        Directory.Delete(Folder);
                }
                return 0;
            }
            if (args.Length != 0) return 1;
            if (!Ask("Install Apple Music for Discord 3.2.0-beta.4 (unsigned review build) for this account?\n\n" + Folder + "\n\nSetup adds a Start menu shortcut. Close any running copy first.")) return 0;
            using (ReserveTargets())
            {
                Directory.CreateDirectory(Folder);
                // Do not replace an existing player if the shortcut service is unavailable.
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                dynamic shortcut = shell.CreateShortcut(Link);
                shortcut.TargetPath = App;
                shortcut.WorkingDirectory = Folder;
                shortcut.Arguments = "";
                shortcut.IconLocation = App + ",0";
                Paths.ReplacePair(App, Extract, Uninstaller, output =>
                {
                    using (var source = File.OpenRead(Application.ExecutablePath)) source.CopyTo(output);
                });
                shortcut.Save();
                using (var key = Registry.CurrentUser.CreateSubKey(Key))
                {
                    key.SetValue("DisplayName", Name);
                    key.SetValue("DisplayVersion", "3.2.0-beta.4");
                    key.SetValue("DisplayIcon", App);
                    key.SetValue("InstallLocation", Folder);
                    key.SetValue("UninstallString", "\"" + Uninstaller + "\" --uninstall");
                    key.SetValue("NoModify", 1);
                    key.SetValue("NoRepair", 1);
                }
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
