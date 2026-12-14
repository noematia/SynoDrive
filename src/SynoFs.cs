// SynoFs - sistema de archivos WebDAV sobre el driver WinFsp.
// Escritura síncrona: cuando la aplicación (p.ej. el Explorador) termina de escribir, los datos YA están en el NAS.
//  - Copias normales: se conoce el tamaño final de antemano y los datos se envían al NAS mientras se escriben
//    (la barra de copia avanza a la velocidad real de la red). La última escritura espera la confirmación del servidor.
//  - Escrituras aleatorias (Office, etc.): se trabaja sobre una copia temporal y se sube al guardar (Flush) o al cerrar.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using System.Threading;
using System.Xml;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace SynoDrive
{
    static class Log
    {
        static readonly object L = new object();
        public static string FilePath;
        public static void W(string s)
        {
            try
            {
                lock (L)
                {
                    if (FilePath == null) return;
                    var fi = new System.IO.FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 5 * 1024 * 1024) { File.Delete(FilePath + ".old"); File.Move(FilePath, FilePath + ".old"); }
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + s + Environment.NewLine);
                }
            }
            catch { }
        }
    }

    public class DavException : Exception
    {
        public int Status;
        public DavException(int status, string msg) : base(msg) { Status = status; }
    }

    public class DavEntry
    {
        public string Name;
        public bool IsDir;
        public long Size;
        public DateTime Modified = DateTime.UtcNow;
        public DateTime Created = DateTime.UtcNow;
    }

    // ---------------- Utilidades de seguridad ----------------
    static class Net
    {
        static bool done;

        public static void Init()
        {
            if (done) return;
            done = true;
            // Solo TLS 1.2 y 1.3 (TLS 1.0/1.1 están obsoletos). 12288 = TLS 1.3, no existe en .NET antiguos.
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)(3072 | 12288); }
            catch (NotSupportedException) { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; }
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;
        }

        // XML del servidor: sin DTD ni entidades externas (evita XXE y "billion laughs") y con tamaño acotado.
        public static XmlDocument LoadXml(Stream st)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 256L * 1024 * 1024
            };
            var doc = new XmlDocument { XmlResolver = null };
            using (var reader = XmlReader.Create(st, settings)) doc.Load(reader);
            return doc;
        }

        // Nombres que el servidor puede devolver pero que en Windows serían peligrosos o ambiguos:
        // ".", "..", separadores de ruta, flujos alternativos (":"), comodines y caracteres de control.
        public static bool SafeName(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.Length > 255) return false;
            foreach (char c in name)
                if (c < 32 || c == '\\' || c == '/' || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|') return false;
            return true;
        }

        // Descriptor de seguridad: acceso solo para el usuario actual, SYSTEM y administradores.
        // Sin esto, otros usuarios del mismo PC podrían entrar en la unidad con las credenciales de quien la montó.
        public static byte[] UserOnlySd()
        {
            string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            var sd = new RawSecurityDescriptor("O:" + sid + "G:" + sid + "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;" + sid + ")");
            var b = new byte[sd.BinaryLength];
            sd.GetBinaryForm(b, 0);
            return b;
        }
    }

    // ---------------- Cliente WebDAV ----------------
    public class DavClient
    {
        public const int ST_NETWORK = unchecked((int)0xC000023C); // STATUS_NETWORK_UNREACHABLE
        readonly string baseUrl, basePath, auth;
        readonly bool allowUntrusted;
        readonly string pinned;

        // Huella SHA-256 del certificado no válido que se ha aceptado en esta sesión (para guardarla y fijarla).
        public string SeenThumbprint;
        // true si el servidor presentó un certificado no válido distinto del fijado (posible suplantación).
        public bool PinMismatch;

        // allowUntrusted: acepta un certificado no válido (autofirmado), pero SOLO el fijado en pinnedThumbprint;
        // si aún no hay ninguno fijado, acepta el primero que vea y lo deja en SeenThumbprint.
        public DavClient(string url, string user, string pass, bool allowUntrusted, string pinnedThumbprint)
        {
            baseUrl = url.TrimEnd('/');
            basePath = Uri.UnescapeDataString(new Uri(baseUrl + "/").AbsolutePath).TrimEnd('/');
            auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));
            this.allowUntrusted = allowUntrusted;
            pinned = string.IsNullOrEmpty(pinnedThumbprint) ? null : pinnedThumbprint;
            Net.Init();
        }

        // Validación por petición: nunca se toca la validación global del proceso.
        bool ValidateCert(object sender, System.Security.Cryptography.X509Certificates.X509Certificate cert,
            System.Security.Cryptography.X509Certificates.X509Chain chain, System.Net.Security.SslPolicyErrors errors)
        {
            if (errors == System.Net.Security.SslPolicyErrors.None) return true;
            if (!allowUntrusted || cert == null) return false;
            string thumb;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                thumb = BitConverter.ToString(sha.ComputeHash(cert.GetRawCertData())).Replace("-", "");
            string expected = pinned ?? SeenThumbprint;
            if (expected == null) { SeenThumbprint = thumb; return true; }
            if (string.Equals(expected, thumb, StringComparison.OrdinalIgnoreCase)) return true;
            PinMismatch = true;
            return false;
        }

        public string Url(string path, bool dir)
        {
            var sb = new StringBuilder(baseUrl);
            foreach (var seg in path.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
                sb.Append('/').Append(Uri.EscapeDataString(seg));
            if (dir) sb.Append('/');
            return sb.ToString();
        }

        HttpWebRequest Req(string method, string url)
        {
            var r = (HttpWebRequest)WebRequest.Create(url);
            r.Method = method;
            r.Headers[HttpRequestHeader.Authorization] = auth;
            r.AllowAutoRedirect = false;
            r.UserAgent = "SynoDrive/3";
            r.KeepAlive = true;
            r.Timeout = 60000;
            r.ReadWriteTimeout = 300000;
            r.ServicePoint.Expect100Continue = false;
            r.ServerCertificateValidationCallback = ValidateCert;
            return r;
        }

        // Con AllowAutoRedirect=false, .NET devuelve las redirecciones (3xx) como respuestas normales:
        // hay que rechazarlas para no tomar la página de redirección por contenido o por éxito.
        static void Require2xx(HttpWebResponse resp, string what)
        {
            int c = (int)resp.StatusCode;
            if (c < 200 || c > 299) throw new DavException(FileSystemBase.STATUS_IO_DEVICE_ERROR, what + ": HTTP " + c);
        }

        public static DavException Map(WebException we, string what)
        {
            var r = we.Response as HttpWebResponse;
            if (r == null) return new DavException(ST_NETWORK, what + ": " + we.Message);
            int code = (int)r.StatusCode;
            r.Close();
            int st;
            switch (code)
            {
                case 401: case 403: st = FileSystemBase.STATUS_ACCESS_DENIED; break;
                case 404: st = FileSystemBase.STATUS_OBJECT_NAME_NOT_FOUND; break;
                case 405: case 412: st = FileSystemBase.STATUS_OBJECT_NAME_COLLISION; break;
                case 409: st = FileSystemBase.STATUS_OBJECT_PATH_NOT_FOUND; break;
                case 423: st = FileSystemBase.STATUS_SHARING_VIOLATION; break;
                case 413: case 507: st = FileSystemBase.STATUS_DISK_FULL; break;
                default: st = FileSystemBase.STATUS_IO_DEVICE_ERROR; break;
            }
            return new DavException(st, what + ": HTTP " + code);
        }

        static int StatusOf(WebException we)
        {
            var r = we.Response as HttpWebResponse;
            return r == null ? 0 : (int)r.StatusCode;
        }

        const string PropBody = "<?xml version=\"1.0\" encoding=\"utf-8\"?><D:propfind xmlns:D=\"DAV:\"><D:prop>" +
            "<D:resourcetype/><D:getcontentlength/><D:getlastmodified/><D:creationdate/></D:prop></D:propfind>";

        // depth 0: la propia entrada; depth 1: el contenido de la carpeta (sin la carpeta)
        public List<DavEntry> PropFind(string path, int depth, bool dirHint)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool dir = dirHint || attempt == 1;
                var r = Req("PROPFIND", Url(path, dir));
                r.Headers["Depth"] = depth.ToString();
                r.ContentType = "application/xml; charset=utf-8";
                var body = Encoding.UTF8.GetBytes(PropBody);
                r.ContentLength = body.Length;
                try
                {
                    using (var s = r.GetRequestStream()) s.Write(body, 0, body.Length);
                    using (var resp = (HttpWebResponse)r.GetResponse())
                    {
                        int code = (int)resp.StatusCode;
                        if (code == 301 || code == 302) { if (!dir) continue; throw new DavException(FileSystemBase.STATUS_IO_DEVICE_ERROR, "redirección inesperada"); }
                        Require2xx(resp, "PROPFIND " + path);
                        using (var st = resp.GetResponseStream()) return Parse(st, path, depth);
                    }
                }
                catch (WebException we)
                {
                    int c = StatusOf(we);
                    if ((c == 301 || c == 302) && !dir) { if (we.Response != null) we.Response.Close(); continue; }
                    throw Map(we, "PROPFIND " + path);
                }
            }
            throw new DavException(FileSystemBase.STATUS_OBJECT_NAME_NOT_FOUND, path);
        }

        List<DavEntry> Parse(Stream st, string path, int depth)
        {
            var doc = Net.LoadXml(st);
            var ns = new XmlNamespaceManager(doc.NameTable);
            ns.AddNamespace("D", "DAV:");
            string self = (basePath + path.Replace('\\', '/')).TrimEnd('/');
            var list = new List<DavEntry>();
            foreach (XmlNode resp in doc.SelectNodes("//D:response", ns))
            {
                var hrefNode = resp.SelectSingleNode("D:href", ns);
                if (hrefNode == null) continue;
                string href = hrefNode.InnerText.Trim();
                if (href.StartsWith("http", StringComparison.OrdinalIgnoreCase)) href = new Uri(href).AbsolutePath;
                string p = Uri.UnescapeDataString(href).TrimEnd('/');
                bool isSelf = string.Equals(p, self, StringComparison.OrdinalIgnoreCase);
                if (depth == 1 && isSelf) continue;

                XmlNode prop = null;
                foreach (XmlNode ps in resp.SelectNodes("D:propstat", ns))
                {
                    var stn = ps.SelectSingleNode("D:status", ns);
                    if (stn == null || stn.InnerText.Contains(" 200")) { prop = ps.SelectSingleNode("D:prop", ns); break; }
                }
                if (prop == null) continue;
                var e = new DavEntry();
                int slash = p.LastIndexOf('/');
                e.Name = slash >= 0 ? p.Substring(slash + 1) : p;
                e.IsDir = prop.SelectSingleNode("D:resourcetype/D:collection", ns) != null;
                var len = prop.SelectSingleNode("D:getcontentlength", ns);
                long l; if (len != null && long.TryParse(len.InnerText.Trim(), out l) && l > 0) e.Size = l;
                DateTime d;
                var mod = prop.SelectSingleNode("D:getlastmodified", ns);
                if (mod != null && DateTime.TryParse(mod.InnerText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d)) e.Modified = d;
                var cr = prop.SelectSingleNode("D:creationdate", ns);
                if (cr != null && DateTime.TryParse(cr.InnerText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d)) e.Created = d;
                else e.Created = e.Modified;
                if (e.IsDir) e.Size = 0;
                if (depth == 0) { if (isSelf || list.Count == 0) list.Add(e); }
                else if (Net.SafeName(e.Name)) list.Add(e);
                else if (e.Name.Length > 0) Log.W("Nombre no válido en Windows, se omite: " + e.Name);
            }
            return list;
        }

        // Lee un rango. Devuelve los bytes leídos (puede ser menos al final del archivo).
        public int GetRange(string path, long off, byte[] buf, int len)
        {
            var r = Req("GET", Url(path, false));
            r.AddRange(off, off + len - 1);
            try
            {
                using (var resp = (HttpWebResponse)r.GetResponse())
                using (var s = resp.GetResponseStream())
                {
                    Require2xx(resp, "GET " + path);
                    if (resp.StatusCode == HttpStatusCode.OK && off > 0) Skip(s, off); // el servidor ignoró el Range
                    int total = 0, n;
                    while (total < len && (n = s.Read(buf, total, len - total)) > 0) total += n;
                    return total;
                }
            }
            catch (WebException we)
            {
                if (StatusOf(we) == 416) { we.Response.Close(); return 0; }
                throw Map(we, "GET " + path);
            }
        }

        static void Skip(Stream s, long n)
        {
            var b = new byte[65536];
            while (n > 0) { int k = s.Read(b, 0, (int)Math.Min(b.Length, n)); if (k <= 0) break; n -= k; }
        }

        public void Download(string path, Stream dest)
        {
            var r = Req("GET", Url(path, false));
            try
            {
                using (var resp = (HttpWebResponse)r.GetResponse())
                {
                    Require2xx(resp, "GET " + path);
                    using (var s = resp.GetResponseStream()) s.CopyTo(dest, 1 << 20);
                }
            }
            catch (WebException we) { throw Map(we, "GET " + path); }
        }

        public HttpWebRequest BeginPut(string path, long length, out Stream body)
        {
            var r = Req("PUT", Url(path, false));
            r.ContentLength = length;
            r.ContentType = "application/octet-stream";
            r.AllowWriteStreamBuffering = false;
            r.SendChunked = false;
            r.Timeout = Timeout.Infinite;
            try { body = r.GetRequestStream(); }
            catch (WebException we) { throw Map(we, "PUT " + path); }
            return r;
        }

        public void EndPut(HttpWebRequest r, Stream body, string path)
        {
            try
            {
                body.Close();
                using (var resp = (HttpWebResponse)r.GetResponse())
                {
                    int c = (int)resp.StatusCode;
                    if (c < 200 || c > 299) throw new DavException(FileSystemBase.STATUS_IO_DEVICE_ERROR, "PUT " + path + ": HTTP " + c);
                }
            }
            catch (WebException we) { throw Map(we, "PUT " + path); }
        }

        public void Put(string path, Stream src, long length)
        {
            Stream body;
            var r = BeginPut(path, length, out body);
            try
            {
                var b = new byte[1 << 20];
                long left = length;
                while (left > 0)
                {
                    int n = src.Read(b, 0, (int)Math.Min(b.Length, left));
                    if (n <= 0) throw new IOException("archivo temporal más corto de lo esperado");
                    body.Write(b, 0, n);
                    left -= n;
                }
            }
            catch (WebException we) { r.Abort(); throw Map(we, "PUT " + path); }
            catch (IOException ex) { r.Abort(); throw new DavException(DavClient.ST_NETWORK, "PUT " + path + ": " + ex.Message); }
            EndPut(r, body, path);
        }

        void Simple(string method, string url, string what, Action<HttpWebRequest> setup)
        {
            var r = Req(method, url);
            if (setup != null) setup(r);
            r.ContentLength = 0;
            try { using (var resp = (HttpWebResponse)r.GetResponse()) Require2xx(resp, what); }
            catch (WebException we) { throw Map(we, what); }
        }

        public void MkCol(string path) { Simple("MKCOL", Url(path, true), "MKCOL " + path, null); }
        public void Delete(string path, bool dir) { Simple("DELETE", Url(path, dir), "DELETE " + path, null); }

        public void Move(string from, string to, bool dir, bool overwrite)
        {
            Simple("MOVE", Url(from, dir), "MOVE " + from, r =>
            {
                r.Headers["Destination"] = Url(to, dir);
                r.Headers["Overwrite"] = overwrite ? "T" : "F";
            });
        }

        public bool Quota(out long used, out long avail)
        {
            used = avail = -1;
            try
            {
                var r = Req("PROPFIND", Url("\\", true));
                r.Headers["Depth"] = "0";
                r.ContentType = "application/xml; charset=utf-8";
                var body = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><D:propfind xmlns:D=\"DAV:\"><D:prop><D:quota-available-bytes/><D:quota-used-bytes/></D:prop></D:propfind>");
                r.ContentLength = body.Length;
                using (var s = r.GetRequestStream()) s.Write(body, 0, body.Length);
                using (var resp = r.GetResponse())
                using (var st = resp.GetResponseStream())
                {
                    var doc = Net.LoadXml(st);
                    var ns = new XmlNamespaceManager(doc.NameTable); ns.AddNamespace("D", "DAV:");
                    var a = doc.SelectSingleNode("//D:quota-available-bytes", ns);
                    var u = doc.SelectSingleNode("//D:quota-used-bytes", ns);
                    long x;
                    if (a != null && long.TryParse(a.InnerText.Trim(), out x)) avail = x;
                    if (u != null && long.TryParse(u.InnerText.Trim(), out x)) used = x;
                }
            }
            catch { }
            return avail >= 0;
        }
    }

    // ---------------- Estado de un archivo abierto ----------------
    class Node
    {
        public readonly object Lock = new object();
        public string Path;
        public bool IsDir;
        public long Size;
        public DateTime Created, Modified, Accessed;
        public uint ExtraAttrs;
        public int OpenCount;
        public bool Deleted;

        // contenido local (temporal)
        public string TempPath;
        public FileStream Temp;
        public bool Local;        // el temporal tiene el contenido completo y actual
        public bool Dirty;        // hay cambios que no están en el NAS
        public bool NotOnServer;  // recién creado, aún no existe en el NAS

        // subida en directo (copias secuenciales o casi)
        public enum Up { None, Active, Done, Broken }
        public Up Stream = Up.None;
        public bool Fresh;        // contenido nuevo desde cero (creado o truncado), aún sin escrituras
        public long Expected = -1;
        public long Contig;       // bytes escritos sin huecos desde el inicio
        public long Sent;         // bytes ya enviados al NAS
        public List<long[]> Pending = new List<long[]>(); // rangos escritos más allá de Contig
        public HttpWebRequest Req;
        public Stream Body;

        // caché de lectura remota
        public byte[] RBuf;
        public long ROff = -1;
        public int RLen;
    }

    class Handle
    {
        public Node N;
        public List<KeyValuePair<string, FileInfo>> Dir; // listado al enumerar
    }

    // ---------------- Sistema de archivos ----------------
    class DavFs : FileSystemBase
    {
        readonly DavClient dav;
        readonly string label, tempDir;
        readonly object sync = new object();
        readonly Dictionary<string, Node> open = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, KeyValuePair<DateTime, Dictionary<string, DavEntry>>> dirs =
            new Dictionary<string, KeyValuePair<DateTime, Dictionary<string, DavEntry>>>(StringComparer.OrdinalIgnoreCase);
        static readonly TimeSpan DirTtl = TimeSpan.FromSeconds(5);
        static byte[] defaultSd;
        long quotaTotal = 1L << 40, quotaFree = 1L << 40;
        DateTime quotaAt = DateTime.MinValue;
        public event Action<string> UploadFailed;

        const uint ATTR_READONLY = 0x1, ATTR_HIDDEN = 0x2, ATTR_SYSTEM = 0x4, ATTR_DIRECTORY = 0x10, ATTR_ARCHIVE = 0x20;
        const int ReadChunk = 4 << 20;

        public DavFs(DavClient dav, string label, string tempDir)
        {
            this.dav = dav; this.label = label; this.tempDir = tempDir;
            Directory.CreateDirectory(tempDir);
            foreach (var f in Directory.GetFiles(tempDir)) { try { File.Delete(f); } catch { } }
            if (defaultSd == null) defaultSd = Net.UserOnlySd();
        }

        // ---- utilidades ----
        static string Parent(string p) { int i = p.LastIndexOf('\\'); return i <= 0 ? "\\" : p.Substring(0, i); }
        static string NameOf(string p) { int i = p.LastIndexOf('\\'); return p.Substring(i + 1); }
        static string Join(string dir, string name) { return dir == "\\" ? "\\" + name : dir + "\\" + name; }
        static bool Under(string p, string root) { return p.Equals(root, StringComparison.OrdinalIgnoreCase) || p.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase); }

        static uint SpecialAttrs(string name)
        {
            if (name.Equals("@eaDir", StringComparison.OrdinalIgnoreCase) || name.Equals("#recycle", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("#snapshot", StringComparison.OrdinalIgnoreCase)) return ATTR_HIDDEN | ATTR_SYSTEM;
            if (name.StartsWith(".")) return ATTR_HIDDEN;
            return 0;
        }

        static FileInfo Info(bool isDir, long size, DateTime created, DateTime modified, DateTime accessed, uint extra)
        {
            var fi = new FileInfo();
            fi.FileAttributes = (isDir ? ATTR_DIRECTORY : ATTR_ARCHIVE) | extra;
            fi.FileSize = (ulong)size;
            fi.AllocationSize = (ulong)((size + 4095) / 4096 * 4096);
            fi.CreationTime = (ulong)created.ToFileTimeUtc();
            fi.LastWriteTime = (ulong)modified.ToFileTimeUtc();
            fi.ChangeTime = fi.LastWriteTime;
            fi.LastAccessTime = (ulong)accessed.ToFileTimeUtc();
            return fi;
        }

        static FileInfo Info(DavEntry e) { return Info(e.IsDir, e.Size, e.Created, e.Modified, e.Modified, SpecialAttrs(e.Name)); }
        static FileInfo Info(Node n) { return Info(n.IsDir, n.Size, n.Created, n.Modified, n.Accessed, n.ExtraAttrs); }

        Dictionary<string, DavEntry> List(string dir, bool force)
        {
            lock (sync)
            {
                KeyValuePair<DateTime, Dictionary<string, DavEntry>> c;
                if (!force && dirs.TryGetValue(dir, out c) && DateTime.UtcNow - c.Key < DirTtl) return c.Value;
            }
            var list = dav.PropFind(dir, 1, true);
            var d = new Dictionary<string, DavEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in list) d[e.Name] = e;
            lock (sync) dirs[dir] = new KeyValuePair<DateTime, Dictionary<string, DavEntry>>(DateTime.UtcNow, d);
            return d;
        }

        void Invalidate(string path)
        {
            lock (sync)
            {
                dirs.Remove(Parent(path));
                foreach (var k in dirs.Keys.Where(k => Under(k, path)).ToList()) dirs.Remove(k);
            }
        }

        // Devuelve la entrada o null si no existe.
        DavEntry Stat(string path)
        {
            if (path == "\\") return new DavEntry { Name = "", IsDir = true };
            lock (sync)
            {
                Node n;
                if (open.TryGetValue(path, out n) && !n.Deleted)
                    return new DavEntry { Name = NameOf(path), IsDir = n.IsDir, Size = n.Size, Created = n.Created, Modified = n.Modified };
            }
            Dictionary<string, DavEntry> d;
            try { d = List(Parent(path), false); }
            catch (DavException ex)
            {
                if (ex.Status == STATUS_OBJECT_NAME_NOT_FOUND) throw new DavException(STATUS_OBJECT_PATH_NOT_FOUND, ex.Message);
                throw;
            }
            DavEntry e;
            return d.TryGetValue(NameOf(path), out e) ? e : null;
        }

        // Windows puede pasar rutas con otras mayúsculas; el NAS (Linux) distingue mayúsculas.
        // Devuelve la ruta con el nombre real de cada carpeta/archivo que ya exista.
        string Canon(string path)
        {
            if (path == "\\") return path;
            lock (sync)
            {
                Node n;
                if (open.TryGetValue(path, out n) && !n.Deleted) return n.Path;
            }
            string cur = "\\";
            foreach (var part in path.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = part;
                try
                {
                    DavEntry e;
                    if (List(cur, false).TryGetValue(part, out e)) name = e.Name;
                    else
                    {
                        Node on;
                        lock (sync) if (open.TryGetValue(Join(cur, part), out on) && !on.Deleted) name = NameOf(on.Path);
                    }
                }
                catch (DavException) { }
                cur = Join(cur, name);
            }
            return cur;
        }

        Node GetNode(string path, DavEntry e)
        {
            lock (sync)
            {
                Node n;
                if (!open.TryGetValue(path, out n) || n.Deleted)
                {
                    n = new Node { Path = path, IsDir = e.IsDir, Size = e.Size, Created = e.Created, Modified = e.Modified, Accessed = e.Modified, ExtraAttrs = SpecialAttrs(e.Name) };
                    open[path] = n;
                }
                n.OpenCount++;
                return n;
            }
        }

        static int Run(Func<int> f)
        {
            try { return f(); }
            catch (DavException ex) { Log.W("ERROR " + ex.Message); return ex.Status; }
            catch (IOException ex) { Log.W("ERROR E/S local: " + ex.Message); return STATUS_IO_DEVICE_ERROR; }
        }

        // ---- contenido local ----
        void EnsureTemp(Node n)
        {
            if (n.Temp != null) return;
            n.TempPath = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".tmp");
            n.Temp = new FileStream(n.TempPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
        }

        void EnsureLocal(Node n)
        {
            if (n.Local) return;
            EnsureTemp(n);
            n.Temp.SetLength(0);
            if (n.Size > 0 && !n.NotOnServer)
            {
                Log.W("Descargando para editar: " + n.Path);
                dav.Download(n.Path, n.Temp);
                n.Size = n.Temp.Length;
            }
            n.Local = true;
            n.RBuf = null; n.ROff = -1;
        }

        void ResetStream(Node n)
        {
            if (n.Req != null) { try { n.Req.Abort(); } catch { } }
            n.Req = null; n.Body = null;
            n.Stream = Node.Up.None; n.Expected = -1; n.Contig = 0; n.Sent = 0; n.Pending.Clear();
        }

        void BreakStream(Node n, string why)
        {
            if (n.Stream == Node.Up.Active) Log.W("Subida directa cancelada (" + why + "), se subirá al cerrar: " + n.Path);
            if (n.Req != null) { try { n.Req.Abort(); } catch { } }
            n.Req = null; n.Body = null;
            n.Stream = Node.Up.Broken;
        }

        void Truncate(Node n)
        {
            ResetStream(n);
            EnsureTemp(n);
            n.Temp.SetLength(0);
            n.Size = 0; n.Local = true; n.Dirty = true; n.Fresh = true;
            n.RBuf = null; n.ROff = -1;
            n.Modified = DateTime.UtcNow;
        }

        // Registra una escritura y envía al NAS lo que ya sea contiguo. Lanza DavException si falla la red.
        void OnWritten(Node n, long off, long len)
        {
            if (n.Stream == Node.Up.Done) { n.Stream = Node.Up.Broken; return; } // reescritura tras completar: subir de nuevo al cerrar
            if (n.Stream == Node.Up.Broken) return;
            if (n.Stream == Node.Up.None)
            {
                if (!(n.Fresh && n.Expected > 0)) { n.Stream = Node.Up.Broken; return; }
                Log.W("Subida directa (" + n.Expected + " bytes): " + n.Path);
                n.Req = dav.BeginPut(n.Path, n.Expected, out n.Body);
                n.Stream = Node.Up.Active;
            }
            if (off < n.Contig || off + len > n.Expected || n.Size != n.Expected) { BreakStream(n, "escritura no secuencial"); return; }

            // añadir rango y avanzar el frente contiguo
            n.Pending.Add(new[] { off, off + len });
            bool moved = true;
            while (moved)
            {
                moved = false;
                for (int i = 0; i < n.Pending.Count; i++)
                {
                    var r = n.Pending[i];
                    if (r[0] <= n.Contig) { if (r[1] > n.Contig) n.Contig = r[1]; n.Pending.RemoveAt(i); moved = true; break; }
                }
            }

            // enviar lo contiguo desde el temporal
            if (n.Sent < n.Contig)
            {
                var buf = new byte[1 << 20];
                try
                {
                    while (n.Sent < n.Contig)
                    {
                        n.Temp.Position = n.Sent;
                        int k = n.Temp.Read(buf, 0, (int)Math.Min(buf.Length, n.Contig - n.Sent));
                        if (k <= 0) throw new IOException("lectura del temporal");
                        n.Body.Write(buf, 0, k);
                        n.Sent += k;
                    }
                }
                catch (Exception ex)
                {
                    var we = ex as WebException;
                    BreakStream(n, "error de red");
                    n.Stream = Node.Up.Broken;
                    if (we != null) throw DavClient.Map(we, "PUT " + n.Path);
                    throw new DavException(DavClient.ST_NETWORK, "PUT " + n.Path + ": " + ex.Message);
                }
            }

            if (n.Sent == n.Expected)
            {
                // archivo completo: esperar a que el NAS confirme antes de devolver la escritura
                var req = n.Req; var body = n.Body;
                n.Req = null; n.Body = null;
                try { dav.EndPut(req, body, n.Path); }
                catch { n.Stream = Node.Up.Broken; throw; }
                n.Stream = Node.Up.Done;
                n.Dirty = false; n.NotOnServer = false; n.Fresh = false;
                Invalidate(n.Path);
                Log.W("Subido (directo): " + n.Path);
            }
        }

        // Sube el archivo completo si hay cambios pendientes (síncrono).
        void Commit(Node n)
        {
            if (n.IsDir || n.Deleted || !n.Dirty) return;
            if (n.Stream == Node.Up.Active) BreakStream(n, "cierre antes de completar");
            EnsureLocal(n);
            Log.W("Subiendo (" + n.Size + " bytes): " + n.Path);
            n.Temp.Position = 0;
            dav.Put(n.Path, n.Temp, n.Size);
            n.Dirty = false; n.NotOnServer = false; n.Fresh = false;
            n.Stream = Node.Up.None; n.Expected = -1; n.Contig = 0; n.Sent = 0; n.Pending.Clear();
            Invalidate(n.Path);
            Log.W("Subido: " + n.Path);
        }

        // ---------------- Operaciones WinFsp ----------------
        public override int Init(object hostObj)
        {
            var host = (FileSystemHost)hostObj;
            host.SectorSize = 4096;
            host.SectorsPerAllocationUnit = 1;
            host.MaxComponentLength = 255;
            host.FileInfoTimeout = 1000;
            host.CaseSensitiveSearch = false;
            host.CasePreservedNames = true;
            host.UnicodeOnDisk = true;
            host.PersistentAcls = false;
            host.PostCleanupWhenModifiedOnly = false;
            host.PassQueryDirectoryPattern = false;
            host.FlushAndPurgeOnCleanup = true;
            host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
            host.VolumeSerialNumber = (uint)(label.GetHashCode());
            host.FileSystemName = "SynoDrive";
            return STATUS_SUCCESS;
        }

        public override int ExceptionHandler(Exception ex)
        {
            var de = ex as DavException;
            Log.W("EXCEPCIÓN " + ex.GetType().Name + ": " + ex.Message);
            return de != null ? de.Status : STATUS_UNEXPECTED_IO_ERROR;
        }

        public override int GetVolumeInfo(out VolumeInfo vi)
        {
            if (DateTime.UtcNow - quotaAt > TimeSpan.FromSeconds(60))
            {
                quotaAt = DateTime.UtcNow;
                long used, avail;
                if (dav.Quota(out used, out avail)) { quotaFree = avail; quotaTotal = avail + Math.Max(0, used); }
            }
            vi = new VolumeInfo();
            vi.TotalSize = (ulong)quotaTotal;
            vi.FreeSize = (ulong)quotaFree;
            vi.SetVolumeLabel(label);
            return STATUS_SUCCESS;
        }

        public override int GetSecurityByName(string fileName, out uint attrs, ref byte[] sd)
        {
            uint a = 0;
            byte[] s = sd;
            int st = Run(() =>
            {
                var e = Stat(fileName);
                if (e == null) return STATUS_OBJECT_NAME_NOT_FOUND;
                a = Info(e).FileAttributes;
                return STATUS_SUCCESS;
            });
            attrs = a;
            if (st == STATUS_SUCCESS && sd != null) sd = defaultSd;
            return st;
        }

        public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes, byte[] securityDescriptor,
            ulong allocationSize, out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
        {
            object fn = null, fd = null; FileInfo fi = new FileInfo(); string norm = null;
            int st = Run(() =>
            {
                bool isDir = (createOptions & FILE_DIRECTORY_FILE) != 0;
                if (Stat(Parent(fileName)) == null) return STATUS_OBJECT_PATH_NOT_FOUND;
                fileName = Join(Canon(Parent(fileName)), NameOf(fileName));
                norm = fileName;
                var now = DateTime.UtcNow;
                if (isDir)
                {
                    dav.MkCol(fileName);
                    Invalidate(fileName);
                    Log.W("Carpeta creada: " + fileName);
                }
                var n = GetNode(fileName, new DavEntry { Name = NameOf(fileName), IsDir = isDir, Created = now, Modified = now });
                if (!isDir)
                {
                    lock (n.Lock)
                    {
                        Truncate(n);
                        n.NotOnServer = true;
                        n.ExtraAttrs = (fileAttributes & (ATTR_HIDDEN | ATTR_SYSTEM | ATTR_READONLY)) | SpecialAttrs(NameOf(fileName));
                    }
                }
                fn = n; fd = new Handle { N = n }; fi = Info(n);
                return STATUS_SUCCESS;
            });
            fileNode = fn; fileDesc = fd; fileInfo = fi; normalizedName = norm;
            return st;
        }

        public override int Open(string fileName, uint createOptions, uint grantedAccess,
            out object fileNode, out object fileDesc, out FileInfo fileInfo, out string normalizedName)
        {
            object fn = null, fd = null; FileInfo fi = new FileInfo(); string norm = null;
            int st = Run(() =>
            {
                var e = Stat(fileName);
                if (e == null) return STATUS_OBJECT_NAME_NOT_FOUND;
                string real = Canon(fileName);
                var n = GetNode(real, e);
                fn = n; fd = new Handle { N = n }; fi = Info(n);
                norm = n.Path;
                return STATUS_SUCCESS;
            });
            fileNode = fn; fileDesc = fd; fileInfo = fi; normalizedName = norm;
            return st;
        }

        public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes, bool replaceFileAttributes, ulong allocationSize, out FileInfo fileInfo)
        {
            var n = (Node)fileNode;
            lock (n.Lock)
            {
                Truncate(n);
                if (replaceFileAttributes) n.ExtraAttrs = fileAttributes & (ATTR_HIDDEN | ATTR_SYSTEM | ATTR_READONLY);
                fileInfo = Info(n);
            }
            return STATUS_SUCCESS;
        }

        public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
        {
            var n = (Node)fileNode;
            try
            {
                if ((flags & CleanupDelete) != 0)
                {
                    lock (n.Lock)
                    {
                        ResetStream(n);
                        if (!n.NotOnServer) dav.Delete(n.Path, n.IsDir);
                        n.Deleted = true; n.Dirty = false;
                    }
                    Invalidate(n.Path);
                    Log.W("Borrado: " + n.Path);
                    return;
                }
                lock (n.Lock) Commit(n);
            }
            catch (Exception ex)
            {
                Log.W("ERROR al cerrar " + n.Path + ": " + ex.Message);
                var h = UploadFailed;
                if (h != null) h(NameOf(n.Path) + ": " + ex.Message);
            }
        }

        public override void Close(object fileNode, object fileDesc)
        {
            var n = (Node)fileNode;
            bool last;
            lock (sync)
            {
                n.OpenCount--;
                last = n.OpenCount <= 0;
                if (last) { Node cur; if (open.TryGetValue(n.Path, out cur) && cur == n) open.Remove(n.Path); }
            }
            if (!last) return;
            lock (n.Lock)
            {
                if (n.Dirty && !n.Deleted)
                {
                    try { Commit(n); }
                    catch (Exception ex) { Log.W("ERROR subida final " + n.Path + ": " + ex.Message); var h = UploadFailed; if (h != null) h(NameOf(n.Path) + ": " + ex.Message); }
                }
                ResetStream(n);
                if (n.Temp != null) { try { n.Temp.Dispose(); } catch { } n.Temp = null; }
                n.RBuf = null;
            }
        }

        public override int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
        {
            var n = (Node)fileNode;
            uint done = 0;
            int st = Run(() =>
            {
                lock (n.Lock)
                {
                    long off = (long)offset;
                    if (off >= n.Size) return STATUS_END_OF_FILE;
                    int len = (int)Math.Min(length, n.Size - off);
                    if (n.Local)
                    {
                        var b = new byte[len];
                        n.Temp.Position = off;
                        int k = 0, r;
                        while (k < len && (r = n.Temp.Read(b, k, len - k)) > 0) k += r;
                        Marshal.Copy(b, 0, buffer, k);
                        done = (uint)k;
                        return STATUS_SUCCESS;
                    }
                    // lectura remota con caché de bloques
                    if (n.RBuf == null || off < n.ROff || off + len > n.ROff + n.RLen)
                    {
                        int want = Math.Max(len, ReadChunk);
                        if (n.RBuf == null || n.RBuf.Length < want) n.RBuf = new byte[want];
                        n.ROff = off;
                        n.RLen = dav.GetRange(n.Path, off, n.RBuf, (int)Math.Min(want, n.Size - off));
                    }
                    int avail = (int)Math.Min(len, n.ROff + n.RLen - off);
                    if (avail <= 0) return STATUS_END_OF_FILE;
                    Marshal.Copy(n.RBuf, (int)(off - n.ROff), buffer, avail);
                    done = (uint)avail;
                    n.Accessed = DateTime.UtcNow;
                    return STATUS_SUCCESS;
                }
            });
            bytesTransferred = done;
            return st;
        }

        public override int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length, bool writeToEndOfFile, bool constrainedIo,
            out uint bytesTransferred, out FileInfo fileInfo)
        {
            var n = (Node)fileNode;
            uint done = 0; FileInfo fi = new FileInfo();
            int st = Run(() =>
            {
                lock (n.Lock)
                {
                    EnsureLocal(n);
                    long off = writeToEndOfFile ? n.Size : (long)offset;
                    long len = length;
                    if (constrainedIo)
                    {
                        if (off >= n.Size) { fi = Info(n); return STATUS_SUCCESS; }
                        len = Math.Min(len, n.Size - off);
                    }
                    var b = new byte[len];
                    Marshal.Copy(buffer, b, 0, (int)len);
                    n.Temp.Position = off;
                    n.Temp.Write(b, 0, (int)len);
                    if (off + len > n.Size) n.Size = off + len;
                    n.Dirty = true;
                    n.Modified = DateTime.UtcNow;
                    OnWritten(n, off, len);
                    done = (uint)len;
                    fi = Info(n);
                    return STATUS_SUCCESS;
                }
            });
            bytesTransferred = done; fileInfo = fi;
            return st;
        }

        public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
        {
            var n = fileNode as Node;
            FileInfo fi = new FileInfo();
            int st = Run(() =>
            {
                if (n == null) return STATUS_SUCCESS; // flush del volumen
                lock (n.Lock)
                {
                    if (n.Stream != Node.Up.Active) Commit(n); // si la subida directa sigue en curso, la completan las escrituras
                    fi = Info(n);
                }
                return STATUS_SUCCESS;
            });
            fileInfo = fi;
            return st;
        }

        public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
        {
            var n = (Node)fileNode;
            lock (n.Lock) fileInfo = Info(n);
            return STATUS_SUCCESS;
        }

        public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime, ulong lastAccessTime,
            ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
        {
            var n = (Node)fileNode;
            lock (n.Lock)
            {
                if (fileAttributes != unchecked((uint)-1)) n.ExtraAttrs = fileAttributes & (ATTR_HIDDEN | ATTR_SYSTEM | ATTR_READONLY);
                if (creationTime != 0) n.Created = DateTime.FromFileTimeUtc((long)creationTime);
                if (lastWriteTime != 0) n.Modified = DateTime.FromFileTimeUtc((long)lastWriteTime);
                if (lastAccessTime != 0) n.Accessed = DateTime.FromFileTimeUtc((long)lastAccessTime);
                fileInfo = Info(n);
            }
            return STATUS_SUCCESS;
        }

        public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
        {
            var n = (Node)fileNode;
            FileInfo fi = new FileInfo();
            int st = Run(() =>
            {
                lock (n.Lock)
                {
                    long size = (long)newSize;
                    if (setAllocationSize)
                    {
                        if (size >= n.Size) { fi = Info(n); return STATUS_SUCCESS; } // solo reserva: nada que hacer
                    }
                    if (size == n.Size) { fi = Info(n); return STATUS_SUCCESS; }
                    if (size == 0) { Truncate(n); fi = Info(n); return STATUS_SUCCESS; }
                    EnsureLocal(n);
                    n.Temp.SetLength(size);
                    n.Size = size;
                    n.Dirty = true;
                    n.Modified = DateTime.UtcNow;
                    if (n.Stream == Node.Up.None && n.Fresh && n.Contig == 0 && n.Pending.Count == 0)
                        n.Expected = size; // tamaño final conocido: la subida irá en directo
                    else if (n.Stream == Node.Up.Active && size != n.Expected) BreakStream(n, "cambio de tamaño");
                    else if (n.Stream == Node.Up.Done) n.Stream = Node.Up.Broken;
                    fi = Info(n);
                    return STATUS_SUCCESS;
                }
            });
            fileInfo = fi;
            return st;
        }

        public override int CanDelete(object fileNode, object fileDesc, string fileName)
        {
            var n = (Node)fileNode;
            if (!n.IsDir) return STATUS_SUCCESS;
            return Run(() => List(n.Path, true).Count == 0 ? STATUS_SUCCESS : STATUS_DIRECTORY_NOT_EMPTY);
        }

        public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName, bool replaceIfExists)
        {
            var n = (Node)fileNode;
            return Run(() =>
            {
                fileName = n.Path;
                newFileName = Join(Canon(Parent(newFileName)), NameOf(newFileName));
                lock (n.Lock)
                {
                    if (n.Stream == Node.Up.Active) BreakStream(n, "renombrado");
                    if (n.Dirty) Commit(n); // primero al NAS, luego se mueve
                    var target = Stat(newFileName);
                    if (target != null && !replaceIfExists) return STATUS_OBJECT_NAME_COLLISION;
                    dav.Move(fileName, newFileName, n.IsDir, replaceIfExists);
                    Log.W("Renombrado: " + fileName + " -> " + newFileName);
                }
                Invalidate(fileName);
                Invalidate(newFileName);
                lock (sync)
                {
                    foreach (var key in open.Keys.Where(k => Under(k, fileName)).ToList())
                    {
                        var node = open[key];
                        open.Remove(key);
                        node.Path = newFileName + key.Substring(fileName.Length);
                        open[node.Path] = node;
                    }
                }
                return STATUS_SUCCESS;
            });
        }

        public override int GetSecurity(object fileNode, object fileDesc, ref byte[] sd)
        {
            sd = defaultSd;
            return STATUS_SUCCESS;
        }

        public override int SetSecurity(object fileNode, object fileDesc, AccessControlSections sections, byte[] sd)
        {
            return STATUS_SUCCESS;
        }

        public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker, ref object context,
            out string fileName, out FileInfo fileInfo)
        {
            var h = (Handle)fileDesc;
            var n = h.N;
            if (context == null)
            {
                var entries = new List<KeyValuePair<string, FileInfo>>();
                try
                {
                    var d = List(n.Path, h.Dir == null && marker == null);
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var e in d.Values) { entries.Add(new KeyValuePair<string, FileInfo>(e.Name, Info(e))); names.Add(e.Name); }
                    lock (sync)
                    {
                        foreach (var on in open.Values)
                            if (!on.Deleted && on.Path != "\\" && Parent(on.Path).Equals(n.Path, StringComparison.OrdinalIgnoreCase))
                            {
                                string nm = NameOf(on.Path);
                                if (names.Contains(nm)) entries.RemoveAll(x => x.Key.Equals(nm, StringComparison.OrdinalIgnoreCase));
                                entries.Add(new KeyValuePair<string, FileInfo>(nm, Info(on)));
                            }
                    }
                }
                catch (DavException ex) { Log.W("ERROR listando " + n.Path + ": " + ex.Message); }
                entries.Sort((a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
                if (n.Path != "\\")
                {
                    var self = Info(n);
                    entries.Insert(0, new KeyValuePair<string, FileInfo>("..", self));
                    entries.Insert(0, new KeyValuePair<string, FileInfo>(".", self));
                }
                h.Dir = entries;
                int start = 0;
                if (marker != null)
                {
                    start = entries.FindIndex(x => string.Compare(x.Key, marker, StringComparison.OrdinalIgnoreCase) > 0 && x.Key != "." && x.Key != "..");
                    if (start < 0) start = entries.Count;
                }
                context = start;
            }
            int i = (int)context;
            if (i < h.Dir.Count)
            {
                fileName = h.Dir[i].Key;
                fileInfo = h.Dir[i].Value;
                context = i + 1;
                return true;
            }
            fileName = null; fileInfo = new FileInfo();
            return false;
        }
    }

    // ---------------- Montaje ----------------
    static class FsMount
    {
        // Comprueba acceso. Devuelve null si va bien, o un mensaje de error en español.
        public static string Check(DavClient dav)
        {
            try
            {
                var r = dav.PropFind("\\", 0, true);
                return null;
            }
            catch (DavException ex)
            {
                if (dav.PinMismatch)
                    return "El certificado del NAS ha cambiado respecto al que aceptaste. Podría ser una suplantación.\n" +
                           "Si lo has renovado tú, abre la configuración y guarda de nuevo para aceptar el certificado nuevo.";
                if (ex.Message.Contains("HTTP 401")) return "Usuario o contraseña incorrectos.";
                if (ex.Message.Contains("HTTP 403")) return "Tu usuario no tiene permiso para usar WebDAV en el Synology.";
                if (ex.Message.Contains("HTTP 404") || ex.Message.Contains("HTTP 409")) return "La carpeta no existe en el servidor.";
                string m = ex.Message.ToLowerInvariant();
                if (m.Contains("trust") || m.Contains("ssl") || m.Contains("tls") || m.Contains("certific") || m.Contains("confianza"))
                    return "El certificado HTTPS del NAS no es válido (¿autofirmado?).\nMarca «Aceptar certificados autofirmados» en la configuración.";
                if (m.Contains("resolve") || m.Contains("resolver") || m.Contains("nombre remoto")) return "No se encuentra el servidor. Revisa la dirección.";
                return "No se puede conectar con el servidor: " + ex.Message + "\nRevisa la dirección, el puerto y que WebDAV esté activo en el Synology.";
            }
            catch (Exception ex) { return "Error inesperado: " + ex.Message; }
        }

        // Devuelve el host montado (para desmontar después) o lanza excepción con el mensaje.
        public static object Mount(DavClient dav, string drive, string label, string tempDir, Action<string> onUploadError)
        {
            var fs = new DavFs(dav, label, tempDir);
            if (onUploadError != null) fs.UploadFailed += onUploadError;
            var host = new FileSystemHost(fs);
            string share = System.Text.RegularExpressions.Regex.Replace(string.IsNullOrEmpty(label) ? "Synology" : label, @"[\\/:*?""<>|]", "_");
            host.Prefix = @"\Synology\" + share;
            int st = host.Mount(drive, Net.UserOnlySd(), false, 0); // la unidad solo es accesible para el usuario que la monta
            if (st != FileSystemBase.STATUS_SUCCESS)
            {
                host.Dispose();
                throw new Exception("No se pudo crear la unidad " + drive + " (código 0x" + st.ToString("X8") + "). ¿Está la letra en uso?");
            }
            Log.W("Montado " + drive);
            return host;
        }

        public static void Unmount(object host)
        {
            var h = host as FileSystemHost;
            if (h == null) return;
            try { h.Unmount(); } catch { }
            try { h.Dispose(); } catch { }
            Log.W("Desmontado");
        }
    }
}
