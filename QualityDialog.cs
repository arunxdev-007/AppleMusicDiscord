using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace AppleMusicDiscord
{
    partial class MainForm
    {
        readonly QualityMonitor quality=new QualityMonitor();
        readonly Button qualityButton=new Button {Text="Quality", AccessibleName="Song quality", FlatStyle=FlatStyle.Flat,
            ForeColor=Color.White, BackColor=Color.FromArgb(53,40,56), TabStop=true };
        bool readBadge, shareBadge;

        void BuildQuality()
        {
            string saved=ReadFile("quality.txt");
            readBadge=saved=="read" || saved=="both";
            shareBadge=saved=="share" || saved=="both";
            qualityButton.FlatAppearance.BorderSize=0;
            qualityButton.SetBounds(S(173),S(14),S(139),S(28));
            qualityButton.Click+=(s,e)=>EditQuality();
            Controls.Add(qualityButton);
        }

        void PaintQuality()
        {
            if (IsDisposed) return;
            string label=quality.Current==null ? "" : quality.Current.Label(song,DateTime.UtcNow);
            qualityButton.Text=label=="" ? (readBadge ? "Quality unknown" : "Quality") :
                Formats.Name(quality.Current.Badge)+(quality.Current.Manual ? " *" : "");
            qualityButton.AccessibleName="Song quality, "+(label=="" ? "unknown" : label)+". Ctrl+Q";
            qualityButton.BackColor=label=="" ? Color.FromArgb(53,40,56) : Color.FromArgb(157,26,66);
        }

        async void RefreshQuality()
        {
            await quality.Refresh(song,DateTime.UtcNow,readBadge);
            PaintQuality();
        }

        void EditQuality()
        {
            var now=DateTime.UtcNow;
            quality.Observe(song,now);
            int generation=quality.Generation;
            bool active=Formats.Track(song,now)!=null;
            string label=quality.Current==null ? "" : quality.Current.Label(song,now);
            string status=!readBadge ? "Automatic reading is off" :
                song==null || !song.Playing ? "Waiting for playback" :
                !song.UniqueSession ? "Multiple or uncertain sessions" :
                !Media.PackagedApple(song.AppId) ? "Unsupported Apple Music identity" :
                String.IsNullOrWhiteSpace(song.Artist) ? "Missing artist metadata" :
                quality.Reason ?? "Checking playback controls";
            using(var dialog=new QualityDialog(active ? song.Title : null,label,status,readBadge,shareBadge,
                quality.Current!=null && quality.Current.Manual ? quality.Current.Badge : FormatBadge.Unknown))
            {
                if (dialog.ShowDialog(this)!=DialogResult.OK) return;
                now=DateTime.UtcNow;
                var mark=dialog.Choice;
                bool applied=mark==FormatBadge.Unknown || quality.Mark(song,now,generation,mark);
                if (mark==FormatBadge.Unknown || !applied) quality.Clear();
                bool read=dialog.ReadBadge, share=dialog.ShareBadge;
                try
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder,"quality.txt"),
                        read ? (share ? "both" : "read") : (share ? "share" : "off"));
                    readBadge=read;
                    shareBadge=share;
                }
                catch(Exception)
                {
                    shareBadge=readBadge=false;
                    quality.Clear();
                    MessageBox.Show(this,"Quality disabled for now. Preferences could not be saved. Check them after restart.",Text);
                }
                RefreshQuality();
                if (!applied) MessageBox.Show(this,"Playback changed. Choose the label again for the current song.",Text);
            }
        }
    }

    internal sealed class QualityDialog : Form
    {
        readonly ComboBox choice=new ComboBox {DropDownStyle=ComboBoxStyle.DropDownList,
            AccessibleName="Manual label for this song", Dock=DockStyle.Fill};
        readonly CheckBox auto=new CheckBox {Text="Read Apple Music's visible playback badge (experimental)",AutoSize=true};
        readonly CheckBox share=new CheckBox {Text="Include this quality label on Discord when sharing",AutoSize=true};
        internal bool ReadBadge { get { return auto.Checked; } }
        internal bool ShareBadge { get { return share.Checked; } }
        internal FormatBadge Choice { get { return (FormatBadge)choice.SelectedIndex; } }

        public QualityDialog(string track,string label,string status,bool read,bool publish,FormatBadge manual)
        {
            Text="Song quality";
            Font=new Font("Segoe UI",9.5f);
            BackColor=Color.FromArgb(30,30,38);
            ForeColor=Color.White;
            AutoScaleDimensions=new SizeF(96,96);
            AutoScaleMode=AutoScaleMode.Dpi;
            StartPosition=FormStartPosition.CenterParent;
            ShowInTaskbar=false;
            ClientSize=new Size(484,456);
            MinimumSize=new Size(365,340);
            var scroll=new Panel {Dock=DockStyle.Fill, AutoScroll=true};
            var grid=new TableLayoutPanel {Dock=DockStyle.Fill, Padding=new Padding(20),
                MinimumSize=new Size(470,446),ColumnCount=1,RowCount=10};
            Controls.Add(scroll);
            scroll.Controls.Add(grid);
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            foreach(var height in new[]{30,35,30,64,28,40,62,30,40,44})
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute,height));
            grid.Controls.Add(new Label {Text=track??"Play a song in Apple Music",UseMnemonic=false,
                AutoEllipsis=true,Dock=DockStyle.Fill,Font=new Font("Segoe UI",12,FontStyle.Bold)},0,0);
            grid.Controls.Add(new Label {Text=label=="" ? status : "Current label: "+label,
                ForeColor=Color.FromArgb(255,175,195),Dock=DockStyle.Fill},0,1);
            auto.Checked=read;
            share.Checked=publish;
            grid.Controls.Add(auto,0,2);
            grid.Controls.Add(new Label {Text="Checks the visible English playback controls for this song using Windows accessibility. If the badge is missing, quality stays unknown. No screenshots or audio are taken.",Dock=DockStyle.Fill},0,3);
            grid.Controls.Add(new Label {Text="Manual label for this song",Dock=DockStyle.Fill},0,4);
            choice.Items.Add("No manual label");
            for(int i=1;i<Formats.Names.Length;i++) choice.Items.Add(Formats.Names[i]);
            choice.SelectedIndex=(int)manual;
            choice.Enabled=track!=null;
            grid.Controls.Add(choice,0,5);
            grid.Controls.Add(new Label {Text="Choose what Apple Music shows while playing. A manual label overrides detection and clears on pause or track change. An asterisk marks your selection in the player.",Dock=DockStyle.Fill},0,6);
            grid.Controls.Add(share,0,7);
            grid.Controls.Add(new Label {Text="Manual labels say “(manual)” on Discord. The Windows mix rate is separate.",Dock=DockStyle.Fill},0,8);
            var actions=new FlowLayoutPanel {Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};
            var save=new Button {Text="&Apply",DialogResult=DialogResult.OK,FlatStyle=FlatStyle.Flat,
                BackColor=Color.FromArgb(180,26,65),Width=112,Height=31};
            var cancel=new Button {Text="Cancel",DialogResult=DialogResult.Cancel,FlatStyle=FlatStyle.Flat,Width=90,Height=31};
            actions.Controls.AddRange(new Control[]{save,cancel});
            grid.Controls.Add(actions,0,9);
            AcceptButton=save;
            CancelButton=cancel;
        }
    }
}
