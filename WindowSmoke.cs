using System;
using System.Reflection;
using System.Windows.Forms;
class WindowSmoke {
    [STAThread] static int Main() {
        var type=Assembly.LoadFrom("dist/AppleMusicDiscord.exe").GetType("AppleMusicDiscord.MainForm",true);
        using (var f=(Form)Activator.CreateInstance(type,new object[]{false})) {
            f.Show();
            Pump();
            for(int i=0;i<3;i++) {
                f.WindowState=FormWindowState.Minimized;
                Pump();
                Check(f,FormWindowState.Minimized);
                if(i==1) type.GetMethod("Restore",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(f,null);
                else f.WindowState=FormWindowState.Normal;
                Pump();
                Check(f,FormWindowState.Normal);
            }
            f.Close();
        }
        return 0;
    }
    static void Pump() {
        for(int i=0;i<25;i++) { Application.DoEvents(); System.Threading.Thread.Sleep(20); }
    }
    static void Check(Form f,FormWindowState expected) {
        Console.WriteLine("{0} visible={1} taskbar={2}",f.WindowState,f.Visible,f.ShowInTaskbar);
        if(f.WindowState!=expected || !f.Visible || !f.ShowInTaskbar) throw new Exception("Window state mismatch");
    }
}
