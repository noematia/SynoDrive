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
[assembly: AssemblyVersion("3.3.1.0")]
[assembly: AssemblyFileVersion("3.3.1.0")]

namespace SynoDrive
{
    public class Config
    {
        public string Server = "";
        public string RemotePath = "/home";   // carpeta personal del usuario en el Synology
        public string User = "";
        public bool SavePassword = true;
        public string PasswordProtected = "";
        public string DriveLetter = "Z";
        public string Label = "Synology";
        public bool StartWithWindows = true;
        public bool OpenExplorerOnMount = true;
        public bool IgnoreCertErrors = false;
        // Huella SHA-256 del certificado autofirmado aceptado. Con "aceptar autofirmados" solo se admite ESTE
        // certificado: si cambia (posible suplantación), la conexión se rechaza. Se fija en la primera conexión.
        public string CertPin = "";

        // En modo portable (--portable) la configuración va en la carpeta "data" junto al .exe.
        public static string PortableDir;
        public static string Dir { get { return PortableDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SynoDrive"); } }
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

        // Contraseña: si se recuerda, se guarda cifrada con DPAPI (solo tu usuario de Windows en este PC puede descifrarla).
        // Si no, solo se mantiene en memoria mientras SynoDrive está abierto.
        string memPassword;

        [XmlIgnore]
        public string Password
        {
            get
            {
                if (memPassword != null) return memPassword;
                if (!SavePassword || string.IsNullOrEmpty(PasswordProtected)) return "";
                try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(PasswordProtected), null, DataProtectionScope.CurrentUser)); }
                catch { return ""; }
            }
            set
            {
                memPassword = value ?? "";
                PasswordProtected = SavePassword && memPassword.Length > 0
                    ? Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(memPassword), null, DataProtectionScope.CurrentUser))
                    : "";
            }
        }

        public void ForgetSessionPassword() { if (!SavePassword) memPassword = null; }

        public bool IsComplete { get { return Server.Trim().Length > 0 && User.Trim().Length > 0 && DriveLetter.Length == 1; } }

        public string Url()
        {
            string s = Server.Trim();
            if (!s.Contains("://")) s = "https://" + s;
            var u = new Uri(s);
            if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) throw new UriFormatException("Solo http o https");
            string p = (u.AbsolutePath.TrimEnd('/') + "/" + (RemotePath ?? "").Trim().Trim('/')).TrimEnd('/');
            // se reconstruye sin "usuario:contraseña@" para que nunca acabe en la URL ni en el registro
            string host = u.HostNameType == UriHostNameType.IPv6 ? "[" + u.DnsSafeHost + "]" : u.Host;
            return u.Scheme + "://" + host + (u.IsDefaultPort ? "" : ":" + u.Port) + p;
        }

        // true si la conexión va sin cifrar (http) a un servidor que no parece de la red local
        public bool IsInsecureRemote()
        {
            var u = new Uri(Url());
            if (u.Scheme == Uri.UriSchemeHttps) return false;
            string h = u.Host.ToLowerInvariant();
            System.Net.IPAddress ip;
            if (System.Net.IPAddress.TryParse(h.Trim('[', ']'), out ip))
            {
                if (System.Net.IPAddress.IsLoopback(ip)) return false;
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || h.Trim('[').StartsWith("fd") || h.Trim('[').StartsWith("fc"));
                var b = ip.GetAddressBytes();
                return !(b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254));
            }
            return !(h == "localhost" || !h.Contains(".") || h.EndsWith(".local") || h.EndsWith(".lan") || h.EndsWith(".home.arpa"));
        }

        public DavClient Client() { return new DavClient(Url(), User, Password, IgnoreCertErrors, CertPin); }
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

        public static Icon AppIcon;   // icono de ventana
        public static Icon TrayIcon;  // icono pequeño (bandeja)

        // Carga el icono embebido al tamaño exacto pedido (nítido a cualquier escala de pantalla).
        public static Icon LoadIcon(int size)
        {
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SynoDrive.icon.ico"))
                    if (s != null) return new Icon(s, size, size);
            }
            catch { }
            return SystemIcons.Application;
        }

        // Logo para dibujar: toma la imagen PNG más adecuada del .ico y la escala con alta calidad.
        public static Bitmap LoadBitmap(int size)
        {
            var bmp = new Bitmap(size, size);
            try
            {
                byte[] ico;
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SynoDrive.icon.ico"))
                using (var ms = new MemoryStream()) { s.CopyTo(ms); ico = ms.ToArray(); }
                int count = BitConverter.ToUInt16(ico, 4), best = -1, bestSize = 0;
                for (int i = 0; i < count; i++)
                {
                    int sz = ico[6 + i * 16]; if (sz == 0) sz = 256;
                    if (best < 0 || (bestSize < size && sz > bestSize) || (sz >= size && sz < bestSize)) { best = i; bestSize = sz; }
                }
                int len = BitConverter.ToInt32(ico, 6 + best * 16 + 8), off = BitConverter.ToInt32(ico, 6 + best * 16 + 12);
                using (var img = Image.FromStream(new MemoryStream(ico, off, len)))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(img, 0, 0, size, size);
                }
            }
            catch { }
            return bmp;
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

    // Base de todas las ventanas: escala correctamente con el DPI de la pantalla.
    class ThemedForm : Form
    {
        public ThemedForm(int width, int height)
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);   // las medidas del código están pensadas para 100 %
            AutoScaleMode = AutoScaleMode.Dpi;            // WinForms las multiplica por la escala real (125 %, 150 %...)
            Font = Theme.Body; BackColor = Theme.Bg; ForeColor = Theme.Text;
            Icon = Theme.AppIcon;
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(width, height);
        }

        protected override void OnLoad(EventArgs e) { ResumeLayout(false); base.OnLoad(e); }
    }

    class Header : Panel
    {
        readonly string title, subtitle;
        Bitmap logo;
        public Header(string title, string subtitle) { this.title = title; this.subtitle = subtitle; Dock = DockStyle.Top; Height = 84; DoubleBuffered = true; }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            float k = g.DpiX / 96f;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (var br = new LinearGradientBrush(ClientRectangle, Color.FromArgb(0, 90, 170), Color.FromArgb(0, 140, 220), 0f)) g.FillRectangle(br, ClientRectangle);
            int s = (int)Math.Round(48 * k);
            if (logo == null || logo.Width != s) logo = Theme.LoadBitmap(s);
            g.DrawImage(logo, new Rectangle((int)(20 * k), (Height - s) / 2, s, s));
            using (var w = new SolidBrush(Color.White)) g.DrawString(title, Theme.Title, w, 78 * k, 12 * k);
            using (var w = new SolidBrush(Color.FromArgb(215, 232, 250))) g.DrawString(subtitle, Theme.Body, w, 81 * k, 48 * k);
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
    class InstallForm : ThemedForm
    {
        Label status = new Label { Left = 20, Top = 100, Width = 420, Height = 70, Font = Theme.Body, ForeColor = Theme.Text };
        ProgressBar bar = new ProgressBar { Left = 20, Top = 176, Width = 420, Height = 8 };
        Button go = Theme.Primary("Instalar");
        Button cancel = Theme.Secondary("Cancelar");

        public InstallForm() : base(460, 250)
        {
            Text = "SynoDrive";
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
                try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)(3072 | 12288); }
                catch (NotSupportedException) { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
                Ui(() => status.Text = "Buscando la última versión de WinFsp…");
                string json;
                using (var wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "SynoDrive");
                    json = wc.DownloadString("https://api.github.com/repos/winfsp/winfsp/releases/latest");
                }
                var m = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"(https://github\\.com/winfsp/winfsp/releases/download/[^\"]+\\.msi)\"");
                if (!m.Success) throw new Exception("No se encontró el instalador de WinFsp.");
                // carpeta temporal con nombre aleatorio: otro programa no puede dejar preparado un archivo ahí
                string dir = Path.Combine(Path.GetTempPath(), "SynoDrive-setup-" + Guid.NewGuid().ToString("N"));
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
                // Antes de ejecutar nada: la descarga debe llevar la firma digital válida del autor de WinFsp.
                Ui(() => status.Text = "Comprobando la firma digital de WinFsp…");
                string why = Authenticode.Check(msi, "NAVIMATICS");
                if (why != null) { try { File.Delete(msi); } catch { } throw new Exception("la descarga no ha pasado la comprobación de firma (" + why + ")."); }
                Ui(() => status.Text = "Instalando WinFsp… acepta el aviso de Windows.");
                // Sin "runas": es Windows Installer quien pide permiso, mostrando el editor verificado del paquete.
                var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "/i \"" + msi + "\" /passive /norestart") { UseShellExecute = false });
                p.WaitForExit();
                try { Directory.Delete(dir, true); } catch { }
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
    class SettingsForm : ThemedForm
    {
        TextBox server = new TextBox(), path = new TextBox(), user = new TextBox(), pass = new TextBox(), label = new TextBox();
        ComboBox letter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        CheckBox auto = new CheckBox(), openExp = new CheckBox(), cert = new CheckBox(), remember = new CheckBox();
        Label testResult = new Label { AutoSize = false, Height = 36, Font = Theme.Small };
        public Config Result;

        public SettingsForm(Config c, bool connected) : base(520, 720)
        {
            Text = "SynoDrive - Configuración";

            Controls.Add(new Header("SynoDrive", "Tu Synology como una unidad más. Sin anuncios."));

            int y = 100;
            var conn = AddCard("Conexión", ref y, 236);
            int cy = 40;
            Row(conn, "Servidor", server, "https://minas.synology.me:5006   ·   http://192.168.1.10:5005", ref cy);
            Row(conn, "Carpeta", path, "/home = tu carpeta personal · vacío = todas las carpetas", ref cy);
            Row(conn, "Usuario", user, null, ref cy);
            pass.UseSystemPasswordChar = true;
            Row(conn, "Contraseña", pass, null, ref cy);
            remember.Text = "Recordar contraseña en este PC (cifrada)";
            remember.SetBounds(140, cy - 4, 330, 22); remember.ForeColor = Theme.Text;
            conn.Controls.Add(remember);
            var tip = new ToolTip();
            tip.SetToolTip(remember, "Si no la recuerdas, SynoDrive te la pedirá cada vez que conecte.");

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

            var link = new LinkLabel { Text = "Código fuente · v" + Installer.Version, Left = 16, Top = ClientSize.Height - 42, AutoSize = true, Font = Theme.Small, LinkColor = Theme.Muted };
            link.LinkClicked += delegate { try { Process.Start(Installer.RepoUrl); } catch { } };
            Controls.Add(link);

            c = c ?? new Config();
            server.Text = c.Server; path.Text = c.RemotePath; user.Text = c.User; pass.Text = c.Password; label.Text = c.Label;
            remember.Checked = c.SavePassword;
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
            parent.Controls.Add(new Label { Text = lbl, Left = 14, Top = y + 4, AutoSize = true, ForeColor = Theme.Text });
            ctl.SetBounds(140, y, width, 26);
            parent.Controls.Add(ctl);
            ctl.BringToFront();
            y += 32;
            if (hint != null)
            {
                var h = new Label { Text = hint, Left = 140, Top = y - 6, AutoSize = true, ForeColor = Theme.Muted, Font = Theme.Small };
                parent.Controls.Add(h);
                h.BringToFront();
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
                StartWithWindows = auto.Checked, OpenExplorerOnMount = openExp.Checked, IgnoreCertErrors = cert.Checked,
                SavePassword = remember.Checked
            };
            c.Password = pass.Text;
            return c;
        }

        bool CheckInput(Config c)
        {
            if (!c.IsComplete) { MessageBox.Show(this, "Rellena el servidor y el usuario.", "SynoDrive"); return false; }
            if (c.Password.Length == 0) { MessageBox.Show(this, "Escribe la contraseña.", "SynoDrive"); return false; }
            try { c.Url(); } catch { MessageBox.Show(this, "La dirección del servidor no es válida. Debe empezar por https:// o http://.", "SynoDrive"); return false; }
            return true;
        }

        // Avisos de seguridad que el usuario debe aceptar a sabiendas antes de guardar.
        bool ConfirmRisks(Config c)
        {
            if (c.IsInsecureRemote() && MessageBox.Show(this,
                "Vas a conectar por http:// (sin cifrar) a un servidor que no parece estar en tu red local.\n\n" +
                "Tu contraseña y tus archivos viajarían sin protección y cualquiera en el camino podría leerlos.\n" +
                "Lo seguro es usar https:// (puerto 5006 en Synology).\n\n¿Continuar de todos modos?",
                "SynoDrive - Conexión sin cifrar", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return false;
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
            if (!CheckInput(c) || !ConfirmRisks(c)) return;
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
            tray = new NotifyIcon { Icon = Theme.TrayIcon, Text = "SynoDrive", Visible = true };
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
            if (string.IsNullOrEmpty(cfg.Password))
            {
                // contraseña no guardada: pedirla para esta sesión
                using (var pf = new PasswordForm(cfg))
                {
                    if (pf.ShowDialog() != DialogResult.OK) { SetState("Desconectada"); return; }
                    cfg.SavePassword = pf.Remember.Checked;
                    cfg.Password = pf.Pass.Text;
                    if (cfg.SavePassword) cfg.Save();
                }
            }
            busy = true;
            SetState("Conectando…");
            var c = cfg;
            new Thread(() =>
            {
                string err = null; object h = null; DavClient dav = null;
                string drive = c.DriveLetter.ToUpper() + ":";
                if (Directory.Exists(drive + "\\")) err = "La letra " + drive + " ya está en uso. Elige otra en la configuración.";
                else
                {
                    dav = c.Client();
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
                        if (c.IgnoreCertErrors && string.IsNullOrEmpty(c.CertPin) && dav != null && dav.SeenThumbprint != null)
                        {
                            // primera conexión con certificado autofirmado: se fija para detectar cambios futuros
                            c.CertPin = dav.SeenThumbprint;
                            try { c.Save(); } catch { }
                            Log.W("Certificado autofirmado aceptado y fijado (SHA-256 " + c.CertPin + ")");
                        }
                        SetState("Conectada en " + drive);
                        tray.ShowBalloonTip(2500, "SynoDrive", (string.IsNullOrEmpty(c.Label) ? "Synology" : c.Label) + " está en " + drive, ToolTipIcon.Info);
                        if (openAfter) OpenDrive();
                    }
                    else
                    {
                        SetState("Desconectada");
                        Log.W("No se pudo conectar: " + err);
                        if (err.Contains("contraseña")) c.ForgetSessionPassword();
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
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Theme.AppIcon = Theme.LoadIcon(SystemInformation.IconSize.Width);
            Theme.TrayIcon = Theme.LoadIcon(SystemInformation.SmallIconSize.Width);

            if (Array.IndexOf(args, "--uninstall") >= 0) { Installer.Uninstall(); return; }
            bool portable = Array.IndexOf(args, "--portable") >= 0;
            if (portable) Config.PortableDir = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "data");
            else if (Installer.InstallIfNeeded()) return;

            WinFsp.HookAssembly();
            Directory.CreateDirectory(Config.Dir);
            Log.FilePath = Path.Combine(Config.Dir, "synodrive.log");
            bool first;
            using (var m = new Mutex(true, portable ? Installer.MutexName + "_portable" : Installer.MutexName, out first))
            {
                if (!first) { MessageBox.Show("SynoDrive ya está abierto (mira el icono junto al reloj).", "SynoDrive"); return; }
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                Application.Run(new App());
            }
        }
    }

    // ---------- Comprobación de firma digital (Authenticode) ----------
    static class Authenticode
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        struct WINTRUST_FILE_INFO { public int cbStruct; public string pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct WINTRUST_DATA
        {
            public int cbStruct; public IntPtr pPolicyCallbackData, pSIPClientData;
            public int dwUIChoice, fdwRevocationChecks, dwUnionChoice;
            public IntPtr pFile;
            public int dwStateAction; public IntPtr hWVTStateData, pwszURLReference;
            public int dwProvFlags, dwUIContext; public IntPtr pSignatureSettings;
        }

        [System.Runtime.InteropServices.DllImport("wintrust.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

        // Devuelve null si el archivo tiene una firma válida y de confianza cuyo titular contiene expectedSigner;
        // si no, el motivo.
        public static string Check(string path, string expectedSigner)
        {
            var file = new WINTRUST_FILE_INFO { cbStruct = System.Runtime.InteropServices.Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)), pcwszFilePath = path };
            IntPtr pFile = System.Runtime.InteropServices.Marshal.AllocHGlobal(file.cbStruct);
            try
            {
                System.Runtime.InteropServices.Marshal.StructureToPtr(file, pFile, false);
                var data = new WINTRUST_DATA
                {
                    cbStruct = System.Runtime.InteropServices.Marshal.SizeOf(typeof(WINTRUST_DATA)),
                    dwUIChoice = 2,          // sin interfaz
                    fdwRevocationChecks = 0,
                    dwUnionChoice = 1,       // archivo
                    pFile = pFile,
                    dwProvFlags = 0x80       // comprobar revocación de toda la cadena salvo la raíz
                };
                var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
                int r = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                if (r != 0) return "firma no válida, código 0x" + r.ToString("X8");
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.DestroyStructure(pFile, typeof(WINTRUST_FILE_INFO));
                System.Runtime.InteropServices.Marshal.FreeHGlobal(pFile);
            }
            string subject = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(path).Subject;
            if (subject.IndexOf("O=" + expectedSigner, StringComparison.OrdinalIgnoreCase) < 0) return "firmado por otro editor: " + subject;
            return null;
        }
    }

    // ---------- Pedir contraseña (si no se guarda) ----------
    class PasswordForm : ThemedForm
    {
        public TextBox Pass = new TextBox { UseSystemPasswordChar = true };
        public CheckBox Remember = new CheckBox { Text = "Recordar contraseña en este PC (cifrada)" };

        public PasswordForm(Config c) : base(420, 236)
        {
            Text = "SynoDrive";
            string host;
            try { host = new Uri(c.Url()).Host; } catch { host = c.Server; }
            Controls.Add(new Header("Contraseña", c.User + " · " + host));
            Controls.Add(new Label { Text = "Contraseña", Left = 20, Top = 100, AutoSize = true });
            Pass.SetBounds(20, 122, 380, 26);
            Remember.SetBounds(20, 156, 380, 22);
            var ok = Theme.Primary("Conectar");
            var cancel = Theme.Secondary("Cancelar");
            ok.SetBounds(206, 190, 110, 34);
            cancel.SetBounds(322, 190, 78, 34);
            ok.Click += delegate { if (Pass.Text.Length > 0) DialogResult = DialogResult.OK; };
            cancel.DialogResult = DialogResult.Cancel;
            Controls.AddRange(new Control[] { Pass, Remember, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
            Shown += delegate { Activate(); Pass.Focus(); };
        }
    }

    // ---------- Instalación en el PC (sin administrador) ----------
    // Al abrir el .exe descargado, se copia a %LOCALAPPDATA%\Programs\SynoDrive, crea el acceso del menú Inicio
    // y se registra en "Aplicaciones instaladas" para poder desinstalarlo. Con --portable no se instala.
    static class Installer
    {
        public const string RepoUrl = "https://github.com/noematia/SynoDrive";
        public const string MutexName = "SynoDrive_SingleInstance";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SynoDrive";

        public static string Version
        {
            get { var v = Assembly.GetExecutingAssembly().GetName().Version; return v.Major + "." + v.Minor + "." + v.Build; }
        }

        public static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SynoDrive"); } }
        public static string ExePath { get { return Path.Combine(Dir, "SynoDrive.exe"); } }
        static string StartMenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "SynoDrive.lnk"); } }

        static bool InnoInstalled
        {
            get
            {
                const string key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8C5E2F3A-6B1D-4E7A-9C2F-5D3B1A7E4F90}_is1";
                foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                    foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    {
                        try
                        {
                            using (var b = RegistryKey.OpenBaseKey(hive, view))
                            using (var k = b.OpenSubKey(key))
                                if (k != null) return true;
                        }
                        catch { }
                    }
                return false;
            }
        }

        static bool RunningInstalled
        {
            get { return string.Equals(Path.GetFullPath(Application.ExecutablePath), Path.GetFullPath(ExePath), StringComparison.OrdinalIgnoreCase); }
        }

        // Devuelve true si este proceso debe terminar (porque se ha lanzado la copia instalada).
        public static bool InstallIfNeeded()
        {
            // Instalado con el asistente (Inno Setup): él gestiona accesos y desinstalación.
            if (File.Exists(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "unins000.exe"))) return false;
            // Ya hay una instalación hecha con el asistente: no crear una segunda copia; este .exe se usa tal cual.
            if (InnoInstalled) return false;
            if (RunningInstalled) { try { Register(); } catch { } return false; }
            try
            {
                bool copy = true;
                if (File.Exists(ExePath))
                {
                    var installed = new Version(FileVersionInfo.GetVersionInfo(ExePath).FileVersion ?? "0.0.0.0");
                    var mine = Assembly.GetExecutingAssembly().GetName().Version;
                    copy = installed < mine;
                }
                if (copy)
                {
                    if (IsRunning())
                    {
                        MessageBox.Show("SynoDrive ya está abierto. Ciérralo (icono junto al reloj → Salir) y vuelve a abrir este archivo para actualizarlo.", "SynoDrive");
                        return true;
                    }
                    Directory.CreateDirectory(Dir);
                    File.Copy(Application.ExecutablePath, ExePath, true);
                }
                Register();
                Process.Start(ExePath);
                return true;
            }
            catch (Exception ex)
            {
                // si no se puede instalar, se sigue usando desde donde está
                MessageBox.Show("No se pudo instalar SynoDrive (" + ex.Message + "). Se abrirá sin instalar.", "SynoDrive");
                return false;
            }
        }

        static bool IsRunning()
        {
            Mutex m;
            if (Mutex.TryOpenExisting(MutexName, out m)) { m.Dispose(); return true; }
            return false;
        }

        static void Register()
        {
            CreateShortcut(StartMenuLink, ExePath, "Tu Synology como una unidad de Windows");
            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "SynoDrive");
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", "SynoDrive (código abierto)");
                k.SetValue("DisplayIcon", ExePath + ",0");
                k.SetValue("InstallLocation", Dir);
                k.SetValue("URLInfoAbout", RepoUrl);
                k.SetValue("UninstallString", "\"" + ExePath + "\" --uninstall");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                try { k.SetValue("EstimatedSize", (int)(new System.IO.FileInfo(ExePath).Length / 1024), RegistryValueKind.DWord); } catch { }
            }
            // si el arranque con Windows apuntaba a otra copia, apuntarlo a la instalada
            using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                if (run != null && run.GetValue("SynoDrive") != null) run.SetValue("SynoDrive", "\"" + ExePath + "\"");
        }

        static void CreateShortcut(string lnkPath, string target, string description)
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            try
            {
                object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                var lt = lnk.GetType();
                lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
                lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Path.GetDirectoryName(target) });
                lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { description });
                lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { target + ",0" });
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(lnk);
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }

        public static void Uninstall()
        {
            if (IsRunning())
            {
                MessageBox.Show("Cierra SynoDrive antes de desinstalarlo (icono junto al reloj → Salir).", "SynoDrive");
                return;
            }
            var r = MessageBox.Show("Se va a desinstalar SynoDrive.\n\n¿Borrar también tu configuración guardada (servidor, usuario y contraseña)?\n\n" +
                "Sí: borrar todo · No: conservar la configuración · Cancelar: no desinstalar",
                "Desinstalar SynoDrive", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) return;
            try { File.Delete(StartMenuLink); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
            try { Autostart.Apply(false); } catch { }
            if (r == DialogResult.Yes) { try { Directory.Delete(Config.Dir, true); } catch { } }
            // el .exe en uso no se puede borrar a sí mismo: se borra la carpeta un momento después de salir
            Process.Start(new ProcessStartInfo("cmd.exe", "/c timeout /t 2 /nobreak >nul & rmdir /s /q \"" + Dir + "\"")
                { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
            MessageBox.Show("SynoDrive se ha desinstalado.", "SynoDrive");
        }
    }
}
