using System;
using System.Drawing;
using System.Windows.Forms;

namespace AppleMusicDiscord
{
    partial class MainForm
    {
        readonly OutputMonitor outputMonitor = new OutputMonitor();
        ActivityOptions options, draftOptions, previewOptions;
        Activity acknowledged;

        async void RefreshOutput()
        {
            bool live = sharing != null && freshForSharing;
            bool mix = (live && options.Mix) || (previewOptions != null && previewOptions.Mix);
            bool enabled = mix || (live && options.Output) || (previewOptions != null && previewOptions.Output);
            await outputMonitor.Refresh(song, enabled, mix, DateTime.UtcNow);
        }

        void EditActivity()
        {
            using (var editor = new ActivityEditor(draftOptions))
            {
                Action update = () =>
                {
                    previewOptions = editor.Choices;
                    RefreshOutput();
                    var now = DateTime.UtcNow;
                    var proposed = Activity.Build(song,artworkBox.Checked ? info : null,buttonsBox.Checked,
                        previewOptions,outputMonitor.Current,now,shareBadge ? quality.Current : null);
                    editor.Preview(proposed,acknowledged,sharing != null && connected,
                        shareBox.Checked, song == null || !song.Eligible(now));
                };
                editor.Changed += update;
                try
                {
                    update();
                    if (editor.ShowDialog(this) == DialogResult.OK) draftOptions = editor.Choices;
                }
                finally
                {
                    previewOptions = null;
                    RefreshOutput();
                }
            }
        }
    }

    internal sealed class ActivityEditor : Form
    {
        readonly ComboBox layout = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList,
            AccessibleName = "Activity layout", Dock = DockStyle.Fill };
        readonly CheckBox source = Choice("Apple Music on &Windows");
        readonly CheckBox output = Choice("&Output category");
        readonly CheckBox mix = Choice("Windows &mix rate");
        readonly CheckBox album = Choice("Al&bum text");
        readonly CheckBox progress = Choice("&Progress bar");
        readonly CheckBox showSent = Choice("Show &last acknowledged activity");
        readonly Label title = new Label { Dock=DockStyle.Fill,AutoEllipsis=true,UseMnemonic=false };
        readonly Label state = new Label { Dock=DockStyle.Fill,AutoEllipsis=true,UseMnemonic=false };
        readonly Label status = new Label { Dock=DockStyle.Fill,UseMnemonic=false,AutoEllipsis=true };
        readonly TextBox json = new TextBox { ReadOnly=true,Multiline=true,Dock=DockStyle.Fill,
            ScrollBars=ScrollBars.Vertical,AccessibleName="Activity JSON",BackColor=Color.FromArgb(18,18,22),
            ForeColor=Color.White, BorderStyle=BorderStyle.FixedSingle };
        readonly Timer timer = new Timer { Interval=750 };
        public event Action Changed;
        static CheckBox Choice(string name)
        {
            return new CheckBox { Text=name,AutoSize=true,Margin=new Padding(2,5,15,5) };
        }

        public ActivityOptions Choices
        {
            get { return new ActivityOptions { Layout=(LayoutChoice)layout.SelectedIndex, Source=source.Checked,
                Output=output.Checked, Mix=mix.Checked, Album=album.Checked, Progress=progress.Checked }; }
        }

        public ActivityEditor(ActivityOptions original)
        {
            Text="Discord activity";
            BackColor=Color.FromArgb(30,30,38);
            ForeColor=Color.White;
            Font=new Font("Segoe UI",9);
            AutoScaleDimensions=new SizeF(96,96);
            AutoScaleMode=AutoScaleMode.Dpi;
            ShowInTaskbar=false;
            StartPosition=FormStartPosition.CenterParent;
            ClientSize=new Size(546,554);
            MinimumSize=new Size(375,360);
            var scroll=new Panel { Dock=DockStyle.Fill, AutoScroll=true };
            Controls.Add(scroll);
            var grid=new TableLayoutPanel { Dock=DockStyle.Fill,MinimumSize=new Size(504,516),Padding=new Padding(18),
                ColumnCount=1,RowCount=11 };
            scroll.Controls.Add(grid);
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            foreach(int h in new[]{32,36,64,52,28,30,30,48,0,34,42})
                grid.RowStyles.Add(h==0 ? new RowStyle(SizeType.Percent,100) : new RowStyle(SizeType.Absolute,h));
            grid.Controls.Add(new Label {Text="Listening on Discord",Dock=DockStyle.Fill,
                Font=new Font("Segoe UI",13,FontStyle.Bold)},0,0);
            layout.Items.AddRange(new object[]{"Classic   /   Title and artist","Album   /   Include album in the artist line",
                "Compact   /   One song line with listening context"});
            layout.SelectedIndex=(int)original.Layout;
            grid.Controls.Add(layout,0,1);
            var choices=new FlowLayoutPanel {Dock=DockStyle.Fill,Margin=Padding.Empty};
            source.Checked=original.Source;
            output.Checked=original.Output;
            mix.Checked=original.Mix;
            progress.Checked=original.Progress;
            album.Checked=original.Album;
            choices.Controls.AddRange(new Control[]{source,output,mix,album,progress});
            grid.Controls.Add(choices,0,2);
            grid.Controls.Add(new Label {Dock=DockStyle.Fill,Text="Use Quality (Ctrl+Q) in the player for song quality. Windows mix is the shared output rate. Device names stay private."},0,3);
            grid.Controls.Add(showSent,0,4);
            title.Font=new Font("Segoe UI",12,FontStyle.Bold);
            state.ForeColor=Color.FromArgb(255,175,195);
            grid.Controls.Add(title,0,5);
            grid.Controls.Add(state,0,6);
            grid.Controls.Add(status,0,7);
            grid.Controls.Add(json,0,8);
            grid.Controls.Add(new Label {Text="Choose Use layout, then Save in Settings. Preview changes stay local.",Dock=DockStyle.Fill},0,9);
            var actions=new FlowLayoutPanel { Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,Margin=Padding.Empty };
            var use=new Button { Text="&Use layout",DialogResult=DialogResult.OK,Width=122,Height=34,
                BackColor=Color.FromArgb(180,26,65),FlatStyle=FlatStyle.Flat };
            var cancel=new Button { Text="Cancel",DialogResult=DialogResult.Cancel,Width=95,Height=34,FlatStyle=FlatStyle.Flat };
            actions.Controls.AddRange(new Control[]{use,cancel});
            grid.Controls.Add(actions,0,10);
            AcceptButton=use;
            CancelButton=cancel;
            foreach (var box in new[]{source,output,mix,album,progress,showSent}) box.CheckedChanged += RefreshView;
            layout.SelectedIndexChanged += RefreshView;
            timer.Tick += RefreshView;
            Shown += (s,e) => timer.Start();
        }

        void RefreshView(object sender, EventArgs e)
        {
            var handler = Changed;
            if (handler != null) handler();
        }

        public void Preview(Activity proposed, Activity last, bool connected, bool willShare, bool idle)
        {
            var item = showSent.Checked ? (connected ? last : null) : proposed;
            bool active = item != null && item.Data != null;
            title.Text = active ? (string)item.Data["details"] : showSent.Checked ?
                (connected ? "No active song" : "No connected activity") : "Play a song in Apple Music";
            state.Text = active ? (string)item.Data["state"] : "Activity is empty";
            string note = showSent.Checked ? "Last Discord acknowledgment" :
                (willShare ? "Proposed activity" : "Local preview only. Sharing off");
            if (!showSent.Checked && !idle && (output.Checked || mix.Checked) && proposed.OutputText.Length == 0)
                note += ". No confirmed output details";
            status.Text = note + ". Discord controls the final layout.";
            string value = item == null ? "null" : item.Json;
            if (json.Text != value) json.Text = value;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
