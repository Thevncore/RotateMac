using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RotateMacApp
{
    public class MainForm : Form
    {
        readonly ComboBox adapters = new ComboBox { Name = "adapters", DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        readonly TextBox adapterName, support, network, accessPoint, current, original, mode, seed, next;
        readonly Button rotate = new Button { Name = "rotate", Text = "&Rotate MAC", AutoSize = true, Padding = new Padding(10, 4, 10, 4), Enabled = false };
        readonly Button restore = new Button { Name = "restore", Text = "Use &original MAC", AutoSize = true, Padding = new Padding(10, 4, 10, 4), Enabled = false };
        readonly Label message = new Label { Name = "message", AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 8, 3, 3) };
        readonly Timer timer = new Timer { Interval = 3000 };
        readonly TableLayoutPanel grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, Padding = new Padding(12) };
        List<Adapter> known = new List<Adapter>();
        Snapshot snap;
        bool busy, reading, filling, keepMessage;

        public MainForm()
        {
            SuspendLayout();
            Text = "RotateMac";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(520, 390);

            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            adapterName = AddRow("Adapter", "adapterName", adapters);
            support = AddRow("MAC randomization", "support");
            network = AddRow("Network", "network");
            accessPoint = AddRow("Access point", "accessPoint");
            current = AddRow("Current MAC", "current");
            original = AddRow("Original MAC", "original");
            mode = AddRow("Mode for this network", "mode");
            seed = AddRow("Seed", "seed");
            next = AddRow("Next connection", "next");
            current.Font = new Font(Font, FontStyle.Bold);

            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 0) };
            buttons.Controls.AddRange(new Control[] { rotate, restore });
            AddWide(buttons);
            AddWide(message);
            Controls.Add(grid);
            AcceptButton = rotate;

            adapters.Visible = false;
            adapters.SelectedIndexChanged += async (s, e) => { if (!filling) { keepMessage = false; await RefreshStatus(); } };
            rotate.Click += async (s, e) => await Run(Change.Rotate);
            restore.Click += async (s, e) => await Run(Change.Original);
            timer.Tick += async (s, e) => await RefreshStatus();
            Load += async (s, e) => { timer.Start(); await RefreshStatus(); };
            FormClosing += (s, e) =>
            {
                // Closing between disconnect and reconnect would leave the user offline.
                if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            };
            ResumeLayout(true);
        }

        protected override void Dispose(bool disposing) { if (disposing) timer.Dispose(); base.Dispose(disposing); }

        // Values are read-only text boxes so they can be selected and copied.
        TextBox AddRow(string caption, string name, Control alternative = null)
        {
            int row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 5, 12, 5) }, 0, row);
            var box = new TextBox { Name = name, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Control, TabStop = false, Dock = DockStyle.Fill, Margin = new Padding(3, 5, 3, 5) };
            if (alternative == null) grid.Controls.Add(box, 1, row);
            else
            {
                var host = new Panel { Dock = DockStyle.Fill, Height = alternative.PreferredSize.Height, Margin = new Padding(3, 2, 3, 2) };
                box.Dock = DockStyle.None;
                box.SetBounds(0, 4, host.Width, box.Height);
                box.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right;
                host.Controls.Add(box);
                host.Controls.Add(alternative);
                grid.Controls.Add(host, 1, row);
            }
            return box;
        }

        void AddWide(Control c)
        {
            int row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(c, 0, row);
            grid.SetColumnSpan(c, 2);
        }

        static void Set(TextBox t, string v) { if (t.Text != v) t.Text = v; }

        void Say(string text, Color? color = null) { message.Text = text; message.ForeColor = color ?? SystemColors.GrayText; }

        async Task RefreshStatus()
        {
            if (busy || reading) return;
            reading = true;
            Guid? selected = (adapters.SelectedItem as Adapter)?.Id;
            try
            {
                var r = await Task.Run(() =>
                {
                    using (var w = new Wlan())
                    {
                        var list = w.Adapters();
                        var a = list.FirstOrDefault(x => x.Id == selected) ?? list.FirstOrDefault(x => x.State == Wlan.Connected) ?? list.FirstOrDefault();
                        return Tuple.Create(list, a == null ? null : w.Read(a));
                    }
                });
                if (IsDisposed || busy) return;
                FillAdapters(r.Item1, r.Item2?.Adapter);
                Show(r.Item2, "No Wi-Fi adapter found.");
            }
            catch (Exception e)
            {
                if (IsDisposed || busy) return;
                FillAdapters(new List<Adapter>(), null);
                Show(null, e.Message);
            }
            finally { reading = false; }
            // The selection may have changed while reading.
            if (!IsDisposed && !busy && adapters.SelectedItem is Adapter now && snap != null && now.Id != snap.Adapter.Id) await RefreshStatus();
        }

        void FillAdapters(List<Adapter> list, Adapter pick)
        {
            if (!known.Select(x => x.Id).SequenceEqual(list.Select(x => x.Id)))
            {
                filling = true;
                adapters.Items.Clear();
                adapters.Items.AddRange(list.ToArray());
                adapters.SelectedIndex = pick == null ? -1 : list.FindIndex(x => x.Id == pick.Id);
                filling = false;
                known = list;
            }
            adapters.Visible = list.Count > 1;
            adapterName.Visible = list.Count <= 1;
            Set(adapterName, pick?.Description ?? "none");
        }

        void Show(Snapshot s, string problem)
        {
            if (s?.ProfileName != snap?.ProfileName) keepMessage = false;
            snap = s;
            if (s == null)
            {
                foreach (var t in new[] { support, network, accessPoint, current, original, mode, seed, next }) Set(t, "–");
                support.ForeColor = SystemColors.WindowText;
                rotate.Enabled = restore.Enabled = false;
                Say(problem, Color.Firebrick);
                return;
            }
            var p = s.Profile;
            Set(support, Capital(Wlan.Describe(s.Support)));
            support.ForeColor = s.Support == Support.Unknown ? SystemColors.WindowText : s.CanRandomize ? Color.Green : Color.Firebrick;
            Set(network, !s.Connected ? "Not connected" : s.Ssid ?? "Connected (Windows is hiding the name)");
            Set(accessPoint, s.Bssid == null ? "–" : s.Bssid + ", signal " + s.Signal + "%");
            Set(original, Wlan.Hex(s.Permanent));
            Set(current, Wlan.Hex(s.Current) + (s.OnOriginal ? "  (original)" : s.Current != null && (s.Current[0] & 2) != 0 ? "  (randomized)" : ""));
            Set(mode, p == null ? "–" : !p.Enabled ? "Off, uses the original MAC" : p.Daily ? "On, changes daily" : "On, same MAC until rotated");
            Set(seed, p == null ? "–" : p.Seed == 0 ? "none" : p.Seed.ToString());
            Set(next, p == null ? "–" : Wlan.Hex(s.Next) + (s.CanRandomize && p.Enabled && p.Daily
                ? "  until " + DateTime.UtcNow.Date.AddDays(1).ToLocalTime().ToString("t") : ""));

            bool editable = p != null && !p.GroupPolicy;
            rotate.Enabled = editable && s.CanRandomize;
            restore.Enabled = editable && s.CanRandomize && (p.Enabled || !s.OnOriginal);
            if (keepMessage) return;
            Say(!s.CanRandomize ? "This adapter can't randomize its MAC, so there is nothing to rotate."
                : !s.Connected ? "Connect to a Wi-Fi network first."
                : p == null ? "Windows did not share this network's saved settings. On Windows 11, check that Location access is on."
                : p.GroupPolicy ? "This network is managed by Group Policy and can't be changed."
                : "Either button drops the Wi-Fi connection for a few seconds.");
        }

        static string Capital(string s) => char.ToUpper(s[0]) + s.Substring(1);

        async Task Run(Change change)
        {
            var s = snap;
            if (busy || s?.Profile == null) return;
            if (s.Profile.OneX && MessageBox.Show(this, "'" + s.Profile.Name + "' uses 802.1X sign-in. Changing it may remove your saved sign-in details. Continue?",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            busy = true;
            rotate.Enabled = restore.Enabled = adapters.Enabled = false;
            Say("Reconnecting to " + s.Profile.Name + "...");
            try
            {
                var r = await Task.Run(() =>
                {
                    using (var w = new Wlan()) return w.Apply(s.Adapter, s.Profile.Name, change, force: s.Profile.OneX);
                });
                Say(r.Message + Environment.NewLine + Wlan.Hex(r.Before) + "  →  " + Wlan.Hex(r.After), r.Ok ? Color.Green : Color.Firebrick);
            }
            catch (Exception e) { Say(e.Message, Color.Firebrick); }
            keepMessage = true;   // keep the result visible across automatic refreshes
            busy = false;
            adapters.Enabled = true;
            await RefreshStatus();
        }
    }
}
