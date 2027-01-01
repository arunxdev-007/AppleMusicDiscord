using System;
using System.IO;

// Only the fixed product directories and random staging names are used for executables.
internal static class Paths
{
    internal static string Local()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (String.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root) || root.StartsWith(@"\\") ||
            new DriveInfo(Path.GetPathRoot(root)).DriveType != DriveType.Fixed)
            throw new IOException("A local, fixed application data folder is required.");
        Check(root);
        return root;
    }

    internal static void Check(string path)
    {
        if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || path.StartsWith(@"\\") ||
            !String.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Expected a full local path.");
        for (string part = path; part != null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Refusing to follow a redirected installer path.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static string Staging()
    {
        string dir = Path.Combine(Local(), "AppleMusicDiscord", Guid.NewGuid().ToString("N"));
        Check(dir);
        Directory.CreateDirectory(dir);
        Check(dir);
        return dir;
    }

    internal static void ReplacePair(string app, Action<Stream> player, string setup, Action<Stream> uninstaller)
    {
        Check(app);
        Check(setup);
        string backup = File.Exists(app) ? Path.Combine(Path.GetDirectoryName(app), Guid.NewGuid().ToString("N") + ".bak") : null;
        ReplaceFile(app, player, backup);
        try { ReplaceFile(setup, uninstaller); }
        catch
        {
            Check(app);
            if (backup == null) File.Delete(app);
            else { Check(backup); File.Replace(backup, app, null); }
            throw;
        }
        if (backup != null) File.Delete(backup);
    }

    internal static void ReplaceFile(string target, Action<Stream> write, string backup = null)
    {
        Check(target);
        string temp = Path.Combine(Path.GetDirectoryName(target), Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                write(output);
                output.Flush(true);
            }
            Check(target);
            if (File.Exists(target)) File.Replace(temp, target, backup);
            else File.Move(temp, target);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }
}
