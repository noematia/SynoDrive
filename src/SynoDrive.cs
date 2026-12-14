// SynoDrive - tu Synology (WebDAV) como una unidad más de Windows. Sin anuncios.
// Interfaz: bandeja del sistema + ventana de configuración. Motor: SynoFs.cs (WinFsp).
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Serialization;
using Microsoft.Win32;

[assembly: AssemblyTitle("SynoDrive")]
[assembly: AssemblyDescription("Monta el WebDAV de un Synology como unidad de Windows")]
[assembly: AssemblyProduct("SynoDrive")]
[assembly: AssemblyCopyright("Licencia MIT")]
[assembly: AssemblyVersion("3.0.0.0")]
[assembly: AssemblyFileVersion("3.0.0.0")]

namespace SynoDrive
{
    public class Config
    {
        public string Server = "";
        public string RemotePath = "";
        public string User = "";
        public string PasswordProtected = "";
        public string DriveLetter = "Z";
        public string Label = "Synology";
        public bool StartWithWindows = true;
        public bool OpenExplorerOnMount = true;
        public bool IgnoreCertErrors = false;

        public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SynoDrive"); } }
        static string FilePath { get { return Path.Combine(Dir, "config.xml"); } }

        public static Config Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return null;
                using (var s = File.OpenRead(FilePath)) return (Config)new XmlSerializer(typeof(Config)).Deserialize(s);
            }
            catch { return null; }
        }

        public void Save()
        {
            Directory.CreateDirectory(Dir);
            using (var s = File.Create(FilePath)) new XmlSerializer(typeof(Config)).Serialize(s, this);
        }

        // Contraseña cifrada con DPAPI: solo tu usuario de Windows en este PC puede descifrarla.
        [XmlIgnore]
        public string Password
        {
            get
            {
                if (string.IsNullOrEmpty(PasswordProtected)) return "";
                try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(PasswordProtected), null, DataProtectionScope.CurrentUser)); }
                catch { return ""; }
            }
            set { PasswordProtected = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value ?? ""), null, DataProtectionScope.CurrentUser)); }
        }

        public bool IsComplete { get { return Server.Trim().Length > 0 && User.Trim().Length > 0 && DriveLetter.Length == 1; } }

        public string Url()
        {
            string s = Server.Trim();
            if (!s.Contains("://")) s = "https://" + s;
            var u = new Uri(s);
            string p = (u.AbsolutePath.TrimEnd('/') + "/" + (RemotePath ?? "").Trim().Trim('/')).TrimEnd('/');
            return u.GetLeftPart(UriPartial.Authority) + p;
        }

        public DavClient Client() { return new DavClient(Url(), User, Password, IgnoreCertErrors); }
    }

    // ---------- WinFsp (driver) ----------
    static class WinFsp
    {
        public static string InstallDir
        {
            get
            {
                foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
                {
                    try
                    {
                        using (var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                        using (var k = b.OpenSubKey(@"SOFTWARE\WinFsp"))
                        {
                            var dir = k == null ? null : k.GetValue("InstallDir") as string;
                            if (dir != null && File.Exists(Path.Combine(dir, @"bin\winfsp-msil.dll"))) return dir;
                        }
                    }
                    catch { }
                }
                return null;
            }
        }

        public static bool Installed { get { return InstallDir != null; } }

        public static void HookAssembly()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
            {
                if (!e.Name.StartsWith("winfsp-msil", StringComparison.OrdinalIgnoreCase)) return null;
                var dir = InstallDir;
                return dir == null ? null : Assembly.LoadFrom(Path.Combine(dir, @"bin\winfsp-msil.dll"));
            };
        }
    }

    // ---------- Estilo ----------
    static class Theme
    {
        public static readonly Color Accent = Color.FromArgb(0, 103, 192);
        public static readonly Color AccentDark = Color.FromArgb(0, 78, 150);
        public static readonly Color Bg = Color.FromArgb(243, 245, 248);
        public static readonly Color Card = Color.White;
        public static readonly Color Text = Color.FromArgb(28, 32, 38);
        public static readonly Color Muted = Color.FromArgb(110, 118, 130);
        public static readonly Color Ok = Color.FromArgb(16, 124, 65);
        public static readonly Color Warn = Color.FromArgb(196, 89, 17);
        public static readonly Font Body = new Font("Segoe UI", 9.75f);
        public static readonly Font Small = new Font("Segoe UI", 8.25f);
        public static readonly Font Section = new Font("Segoe UI Semibold", 10.5f);
        public static readonly Font Title = new Font("Segoe UI Semibold", 17f);

        public static Icon AppIcon;

        public static Icon LoadIcon()
        {
            try { var ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath); if (ic != null) return ic; } catch { }
            return SystemIcons.Application;
        }

        public static Button Primary(string text)
        {
            var b = new Button { Text = text, FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 9.75f), Height = 34, Cursor = Cursors.Hand };
            b.FlatAppearance.BorderSize = 0;
            b.FlatAppearance.MouseOverBackColor = AccentDark;
            return b;
        }

        public static Button Secondary(string text)
        {
            var b = new Button { Text = text, FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Text, Font = Body, Height = 34, Cursor = Cursors.Hand };
            b.FlatAppearance.BorderColor = Color.FromArgb(200, 205, 212);
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(235, 238, 243);
            return b;
        }
    }

    class Header : Panel
    {
        readonly string title, subtitle;
        public Header(string title, string subtitle) { this.title = title; this.subtitle = subtitle; Dock = DockStyle.Top; Height = 84; DoubleBuffered = true; }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (var br = new LinearGradientBrush(ClientRectangle, Color.FromArgb(0, 90, 170), Color.FromArgb(0, 140, 220), 0f)) g.FillRectangle(br, ClientRectangle);
            if (Theme.AppIcon != null) g.DrawIcon(new Icon(Theme.AppIcon, 48, 48), new Rectangle(20, 18, 48, 48));
            using (var w = new SolidBrush(Color.White)) g.DrawString(title, Theme.Title, w, 78, 14);
            using (var w = new SolidBrush(Color.FromArgb(215, 232, 250))) g.DrawString(subtitle, Theme.Body, w, 81, 48);
        }
    }

    class Card : Panel
    {
        public Card() { BackColor = Theme.Card; Padding = new Padding(16); }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var p = new Pen(Color.FromArgb(222, 226, 232))) e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }
    }

    // ---------- Instalación de WinFsp ----------
    class InstallForm : Form
    {
        Label status = new Label { Left = 20, Top = 100, Width = 420, Height = 70, Font = Theme.Body, ForeColor = Theme.Text };
        ProgressBar bar = new ProgressBar { Left = 20, Top = 176, Width = 420, Height = 8 };
        Button go = Theme.Primary("Instalar");
        Button cancel = Theme.Secondary("Cancelar");

        public InstallForm()
        {
            Text = "SynoDrive";
            Icon = Theme.AppIcon;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg; Font = Theme.Body;
            ClientSize = new Size(460, 250);
            Controls.Add(new Header("Un paso más", "SynoDrive necesita el driver de unidades WinFsp"));
            status.Text = "WinFsp es un driver gratuito y de código abierto (winfsp.dev) que permite crear unidades como esta.\n" +
                          "Se descarga de su web oficial y se instala una sola vez. Windows te pedirá permiso.";
            go.SetBounds(240, 200, 100, 34); cancel.SetBounds(346, 200, 94, 34);
            cancel.DialogResult = DialogResult.Cancel;
            Controls.AddRange(new Control[] { status, bar, go, cancel });
            CancelButton = cancel;
            go.Click += delegate { go.Enabled = false; cancel.Enabled = false; new Thread(Work) { IsBackground = true }.Start(); };
        }

        void Ui(Action a) { if (IsHandleCreated) BeginInvoke(a); }

        void Work()
        {
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
                Ui(() => status.Text = "Buscando la última versión de WinFsp…");
                string json;
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "SynoDrive");
                    json = wc.DownloadString("https://api.github.com/repos/winfsp/winfsp/releases/latest");
                }
                var m = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"(https://github\\.com/winfsp/winfsp/releases/download/[^\"]+\\.msi)\"");
                if (!m.Success) throw new Exception("No se encontró el instalador de WinFsp.");
                string dir = Path.Combine(Path.GetTempPath(), "SynoDrive-setup");
                Directory.CreateDirectory(dir);
                string msi = Path.Combine(dir, "winfsp.msi");
                Ui(() => status.Text = "Descargando WinFsp…");
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "SynoDrive");
                    var done = new ManualResetEvent(false); Exception err = null;
                    wc.DownloadProgressChanged += (s, e) => Ui(() => bar.Value = Math.Max(0, Math.Min(100, e.ProgressPercentage)));
                    wc.DownloadFileCompleted += (s, e) => { err = e.Error; done.Set(); };
                    wc.DownloadFileAsync(new Uri(m.Groups[1].Value), msi);
                    done.WaitOne();
                    if (err != null) throw err;
                }
                Ui(() => status.Text = "Instalando WinFsp… acepta el aviso de Windows.");
                var p = Process.Start(new ProcessStartInfo("msiexec.exe", "/i \"" + msi + "\" /passive /norestart") { UseShellExecute = true, Verb = "runas" });
                p.WaitForExit();
                if (!WinFsp.Installed) throw new Exception("La instalación no se completó (código " + p.ExitCode + ").");
                Ui(() => { DialogResult = DialogResult.OK; Close(); });
            }
            catch (Exception ex)
            {
                Ui(() => { status.Text = "No se pudo instalar: " + ex.Message; go.Text = "Reintentar"; go.Enabled = true; cancel.Enabled = true; });
            }
        }
    }

    // ---------- Configuración ----------
    class SettingsForm : Form
    {
        TextBox server = new TextBox(), path = new TextBox(), user = new TextBox(), pass = new TextBox(), label = new TextBox();
        ComboBox letter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        CheckBox auto = new CheckBox(), openExp = new CheckBox(), cert = new CheckBox();
        Label testResult = new Label { AutoSize = false, Height = 36, Font = Theme.Small };
        public Config Result;

        public SettingsForm(Config c, bool connected)
        {
            Text = "SynoDrive - Configuración";
            Icon = Theme.AppIcon;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg; Font = Theme.Body; ForeColor = Theme.Text;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(520, 692);

            Controls.Add(new Header("SynoDrive", "Tu Synology como una unidad más. Sin anuncios."));

            int y = 100;
            var conn = AddCard("Conexión", ref y, 208);
            int cy = 40;
            Row(conn, "Servidor", server, "https://minas.synology.me:5006   ·   http://192.168.1.10:5005", ref cy);
            Row(conn, "Carpeta", path, "Opcional. Ej: /home · vacío para ver todas", ref cy);
            Row(conn, "Usuario", user, null, ref cy);
            pass.UseSystemPasswordChar = true;
            Row(conn, "Contraseña", pass, null, ref cy);

            var drive = AddCard("Unidad", ref y, 112);
            cy = 40;
            for (char ch = 'D'; ch <= 'Z'; ch++) letter.Items.Add(ch + ":");
            letter.Width = 70;
            Row(drive, "Letra", letter, null, ref cy, 70);
            Row(drive, "Nombre", label, null, ref cy);

            var opts = AddCard("Opciones", ref y, 122);
            cy = 38;
            Check(opts, auto, "Abrir SynoDrive al iniciar Windows", ref cy);
            Check(opts, openExp, "Abrir el Explorador al conectar", ref cy);
            Check(opts, cert, "Aceptar certificados autofirmados (solo si tu NAS no tiene uno válido)", ref cy);

            var test = Theme.Secondary("Probar conexión");
            test.SetBounds(16, y + 4, 140, 34);
            testResult.SetBounds(164, y + 4, 340, 36);
            test.Click += delegate { Test(); };
            Controls.Add(test); Controls.Add(testResult);

            var ok = Theme.Primary(connected ? "Guardar y reconectar" : "Guardar y conectar");
            var cancel = Theme.Secondary("Cancelar");
            ok.SetBounds(260, ClientSize.Height - 52, 160, 36);
            cancel.SetBounds(426, ClientSize.Height - 52, 78, 36);
            cancel.DialogResult = DialogResult.Cancel;
            ok.Click += OnOk;
            Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;

            var link = new LinkLabel { Text = "Código fuente · Licencia MIT", Left = 16, Top = ClientSize.Height - 42, AutoSize = true, Font = Theme.Small, LinkColor = Theme.Muted };
            link.LinkClicked += delegate { try { Process.Start(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "README.md")); } catch { } };
            Controls.Add(link);

            c = c ?? new Config();
            server.Text = c.Server; path.Text = c.RemotePath; user.Text = c.User; pass.Text = c.Password; label.Text = c.Label;
            letter.SelectedItem = (string.IsNullOrEmpty(c.DriveLetter) ? "Z" : c.DriveLetter.ToUpper()) + ":";
            if (letter.SelectedIndex < 0) letter.SelectedItem = "Z:";
            auto.Checked = c.StartWithWindows; openExp.Checked = c.OpenExplorerOnMount; cert.Checked = c.IgnoreCertErrors;
        }

        Card AddCard(string title, ref int y, int h)
        {
            var card = new Card();
            card.SetBounds(16, y, 488, h);
            card.Controls.Add(new Label { Text = title, Font = Theme.Section, ForeColor = Theme.Accent, Left = 14, Top = 10, AutoSize = true });
            Controls.Add(card);
            y += h + 12;
            return card;
        }

        static void Row(Control parent, string lbl, Control ctl, string hint, ref int y, int width = 330)
        {
            parent.Controls.Add(new Label { Text = lbl, Left = 14, Top = y + 4, Width = 120, ForeColor = Theme.Text });
            ctl.SetBounds(140, y, width, 26);
            parent.Controls.Add(ctl);
            y += 32;
            if (hint != null)
            {
                parent.Controls.Add(new Label { Text = hint, Left = 140, Top = y - 6, Width = 336, Height = 18, ForeColor = Theme.Muted, Font = Theme.Small });
                y += 14;
            }
        }

        static void Check(Control parent, CheckBox cb, string text, ref int y)
        {
            cb.Text = text; cb.SetBounds(14, y, 460, 22); cb.ForeColor = Theme.Text;
            parent.Controls.Add(cb);
            y += 24;
        }

        Config Build()
        {
            var c = new Config
            {
                Server = server.Text.Trim(), RemotePath = path.Text.Trim(), User = user.Text.Trim(),
                DriveLetter = ((string)letter.SelectedItem).Substring(0, 1), Label = label.Text.Trim(),
                StartWithWindows = auto.Checked, OpenExplorerOnMount = openExp.Checked, IgnoreCertErrors = cert.Checked
            };
            c.Password = pass.Text;
            return c;
        }

        bool CheckInput(Config c)
        {
            if (!c.IsComplete) { MessageBox.Show(this, "Rellena el servidor y el usuario.", "SynoDrive"); return false; }
            try { c.Url(); } catch { MessageBox.Show(this, "La dirección del servidor no es válida.", "SynoDrive"); return false; }
            return true;
        }

        void Test()
        {
            var c = Build();
            if (!CheckInput(c)) return;
            testResult.ForeColor = Theme.Muted; testResult.Text = "Probando…";
            new Thread(() =>
            {
                string err = FsMount.Check(c.Client());
                BeginInvoke((Action)(() =>
                {
                    testResult.ForeColor = err == null ? Theme.Ok : Theme.Warn;
                    testResult.Text = err == null ? "✔ Conexión correcta" : err;
                }));
            }) { IsBackground = true }.Start();
        }

        void OnOk(object s, EventArgs e)
        {
            var c = Build();
            if (!CheckInput(c)) return;
            Result = c;
            DialogResult = DialogResult.OK;
        }
    }

    static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static void Apply(bool on)
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (k == null) return;
                if (on) k.SetValue("SynoDrive", "\"" + Application.ExecutablePath + "\"");
                else if (k.GetValue("SynoDrive") != null) k.DeleteValue("SynoDrive");
            }
        }
    }

    // ---------- App de bandeja ----------
    class App : ApplicationContext
    {
        NotifyIcon tray;
        Config cfg;
        object host;  // FileSystemHost montado (object para no cargar WinFsp antes de tiempo)
        bool busy;
        ToolStripMenuItem stateItem;
        SynchronizationContext ui;

        public App()
        {
            ui = SynchronizationContext.Current;
            tray = new NotifyIcon { Icon = Theme.AppIcon, Text = "SynoDrive", Visible = true };
            var menu = new ContextMenuStrip { Font = Theme.Body, ShowImageMargin = false };
            stateItem = new ToolStripMenuItem("Desconectada") { Enabled = false };
            menu.Items.Add(stateItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Abrir unidad", null, delegate { OpenDrive(); }).Font = new Font(Theme.Body, FontStyle.Bold);
            menu.Items.Add("Reconectar", null, delegate { Connect(true); });
            menu.Items.Add("Desconectar", null, delegate { Disconnect(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Configuración…", null, delegate { ShowSettings(); });
            menu.Items.Add("Ver registro", null, delegate { try { Process.Start("notepad.exe", Log.FilePath); } catch { } });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Salir", null, delegate { Quit(); });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { OpenDrive(); };

            cfg = Config.Load();
            if (cfg == null || !cfg.IsComplete) { if (!ShowSettings()) Quit(); }
            else Connect(cfg.OpenExplorerOnMount);
        }

        bool Connected { get { return host != null; } }

        void SetState(string s)
        {
            stateItem.Text = s;
            tray.Text = ("SynoDrive · " + s).Length > 63 ? ("SynoDrive · " + s).Substring(0, 63) : "SynoDrive · " + s;
        }

        bool ShowSettings()
        {
            using (var f = new SettingsForm(cfg, Connected))
            {
                if (f.ShowDialog() != DialogResult.OK) return false;
                Disconnect();
                cfg = f.Result;
                cfg.Save();
                try { Autostart.Apply(cfg.StartWithWindows); } catch { }
                Connect(cfg.OpenExplorerOnMount);
                return true;
            }
        }

        void Connect(bool openAfter)
        {
            if (cfg == null || busy) return;
            if (Connected) { if (openAfter) OpenDrive(); return; }
            if (!WinFsp.Installed)
            {
                using (var f = new InstallForm())
                    if (f.ShowDialog() != DialogResult.OK || !WinFsp.Installed) { MessageBox.Show("Sin el driver WinFsp no se puede crear la unidad.", "SynoDrive"); return; }
            }
            busy = true;
            SetState("Conectando…");
            var c = cfg;
            new Thread(() =>
            {
                string err = null; object h = null;
                string drive = c.DriveLetter.ToUpper() + ":";
                if (Directory.Exists(drive + "\\")) err = "La letra " + drive + " ya está en uso. Elige otra en la configuración.";
                else
                {
                    var dav = c.Client();
                    for (int i = 0; i < 5; i++) // al arrancar Windows la red puede tardar
                    {
                        err = FsMount.Check(dav);
                        if (err == null || err.Contains("contraseña") || err.Contains("permiso") || err.Contains("certificado") || err.Contains("no existe")) break;
                        Thread.Sleep(3000);
                    }
                    if (err == null)
                    {
                        try { h = FsMount.Mount(dav, drive, c.Label, Path.Combine(Config.Dir, "tmp"), OnUploadError); }
                        catch (Exception ex) { err = ex.Message; }
                    }
                }
                ui.Post(_ =>
                {
                    busy = false;
                    host = h;
                    if (err == null)
                    {
                        SetState("Conectada en " + drive);
                        tray.ShowBalloonTip(2500, "SynoDrive", (string.IsNullOrEmpty(c.Label) ? "Synology" : c.Label) + " está en " + drive, ToolTipIcon.Info);
                        if (openAfter) OpenDrive();
                    }
                    else
                    {
                        SetState("Desconectada");
                        Log.W("No se pudo conectar: " + err);
                        if (MessageBox.Show("No se pudo conectar:\n\n" + err + "\n\n¿Abrir la configuración?", "SynoDrive",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes) ShowSettings();
                    }
                }, null);
            }) { IsBackground = true }.Start();
        }

        void OnUploadError(string msg)
        {
            ui.Post(_ => tray.ShowBalloonTip(6000, "SynoDrive: no se pudo guardar en el NAS", msg, ToolTipIcon.Error), null);
        }

        void Disconnect()
        {
            if (host == null) return;
            FsMount.Unmount(host);
            host = null;
            SetState("Desconectada");
        }

        void OpenDrive()
        {
            if (cfg == null) return;
            if (!Connected) { Connect(true); return; }
            try { Process.Start("explorer.exe", cfg.DriveLetter + ":\\"); } catch { }
        }

        void Quit()
        {
            Disconnect();
            if (tray != null) tray.Visible = false;
            ExitThread();
            Environment.Exit(0);
        }

        [STAThread]
        static void Main()
        {
            WinFsp.HookAssembly();
            Directory.CreateDirectory(Config.Dir);
            Log.FilePath = Path.Combine(Config.Dir, "synodrive.log");
            bool first;
            using (var m = new Mutex(true, "SynoDrive_SingleInstance", out first))
            {
                if (!first) { MessageBox.Show("SynoDrive ya está abierto (mira el icono junto al reloj).", "SynoDrive"); return; }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                Theme.AppIcon = Theme.LoadIcon();
                Application.Run(new App());
            }
        }
    }
}
