import pathlib,sys
s=pathlib.Path(sys.argv[1]).read_text()
handler=s[s.index('            Resize +='):].split('\n')[0]
restore=s[s.index('        void Restore()'):s.index('        // ---------- settings')]
print('''using System;
class Probe {
enum FormWindowState { Normal,Minimized }
bool Visible=true,ShowInTaskbar=true;
class Tray { public bool Visible; }
Tray tray=new Tray();
void Hide(){Visible=false;}
void Show(){Visible=true;}
void Activate(){}
event EventHandler Resize;
FormWindowState state;
FormWindowState WindowState {get{return state;} set{state=value; Resize(this,EventArgs.Empty);}}
''' + restore + '''
Probe(){
''' + ('ShowInTaskbar=true;' if 'ShowInTaskbar = true;' in s else 'ShowInTaskbar=true;') + handler + '''
}
static int Main(){
var f=new Probe();
for(int i=0;i<4;i++){
f.WindowState=FormWindowState.Minimized;
if(!f.Visible || !f.ShowInTaskbar || !f.tray.Visible) return 1;
if(i%2==0) f.WindowState=FormWindowState.Normal;
else f.Restore();
if(!f.Visible || !f.ShowInTaskbar || f.tray.Visible || f.WindowState!=FormWindowState.Normal) return 2;
}
Console.WriteLine("PASS simulated minimize, normal and tray restore cycles");
return 0;
}
}''')
