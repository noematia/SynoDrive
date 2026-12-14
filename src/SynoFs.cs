// SynoFs - sistema de archivos WebDAV sobre el driver WinFsp.
// Escritura síncrona: cuando la aplicación (p.ej. el Explorador) termina de escribir, los datos YA están en el NAS.
//  - Copias normales: se conoce el tamaño final de antemano y los datos se envían al NAS mientras se escriben
//    (la barra de copia avanza a la velocidad real de la red). La última escritura espera la confirmación del servidor.
//  - Escrituras aleatorias (Office, etc.): se trabaja sobre una copia temporal y se sube al guardar (Flush) o al cerrar.
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
            ServicePointManager.DefaultConnectionLimit = 128;   // lecturas en streaming + peticiones de listado a la vez
            ServicePointManager.UseNagleAlgorithm = false;       // sin esperas de ~200 ms en peticiones pequeñas (PROPFIND)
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

        // Abre una lectura continua desde off hasta el final del archivo. Devuelve null si off está más allá del final.
        public Stream OpenRead(string path, long off, out HttpWebRequest req)
        {
            var r = Req("GET", Url(path, false));
            if (off > 0) r.AddRange(off);
            r.ReadWriteTimeout = 60000;   // si la red se corta a mitad de lectura, el programa recibe el error en 1 min, no en 5
            req = r;
            try
            {
                var resp = (HttpWebResponse)r.GetResponse();
                try
                {
                    Require2xx(resp, "GET " + path);
                    var s = resp.GetResponseStream();
                    if (resp.StatusCode == HttpStatusCode.OK && off > 0) Skip(s, off); // el servidor ignoró el Range
                    return s;
                }
                catch { resp.Close(); throw; }
            }
            catch (WebException we)
            {
                if (StatusOf(we) == 416) { we.Response.Close(); return null; }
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
        public bool Tried;        // se empezó alguna subida (puede haber quedado un trozo en el NAS si se cortó)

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

        // lecturas remotas en streaming (hasta 2 posiciones a la vez, p. ej. un vídeo y su índice)
        public List<RemoteReader> Readers = new List<RemoteReader>();
        public byte[] SendBuf;    // búfer reutilizable para la subida
    }

    // ---------------- Lectura anticipada en streaming ----------------
    // Mantiene UNA petición GET abierta y va descargando por delante de lo que la aplicación lee, en un hilo aparte.
    // Así una lectura secuencial (copiar, reproducir) no paga una petición nueva por bloque ni espera a la red en cada
    // lectura. La ventana de adelanto empieza pequeña y crece mientras la lectura siga siendo secuencial, para no
    // descargar de más cuando un programa solo da saltos.
    class RemoteReader
    {
        const int Chunk = 512 * 1024;
        // KeepBehind y JumpAhead amplios: el copiador de Windows lanza varias lecturas a la vez y llegan en desorden.
        const long MinAhead = 2L << 20, MaxAhead = 32L << 20, KeepBehind = 8L << 20, JumpAhead = 16L << 20, SmallFile = 8L << 20;
        const int MaxLive = 24;   // conexiones de lectura abiertas a la vez en total
        static readonly LinkedList<RemoteReader> live = new LinkedList<RemoteReader>();

        readonly object L = new object();
        readonly DavClient dav;
        readonly string path;
        readonly long size;
        readonly bool keepAll;
        readonly List<KeyValuePair<long, byte[]>> chunks = new List<KeyValuePair<long, byte[]>>(); // (offset, datos)
        readonly List<int> lens = new List<int>();
        readonly Stack<byte[]> free = new Stack<byte[]>();
        long fetched;        // siguiente byte que descargará el hilo
        long want;           // hasta dónde necesita llegar el lector
        long lastEnd = -1;   // final de la última lectura (para detectar lectura secuencial)
        long ahead = MinAhead;
        bool eof, stop;
        Exception error;
        HttpWebRequest req;
        public long LastUse;

        public RemoteReader(DavClient dav, string path, long size, long start)
        {
            this.dav = dav; this.path = path; this.size = size;
            keepAll = size <= SmallFile;
            if (keepAll) { start = 0; ahead = SmallFile; }   // archivos pequeños: se bajan enteros de una vez
            fetched = start; want = start;
            LastUse = Stopwatch.GetTimestamp();
            List<RemoteReader> evict = null;
            lock (live)
            {
                live.AddLast(this);
                while (live.Count > MaxLive)
                {
                    RemoteReader oldest = null;
                    foreach (var r in live) if (r != this && (oldest == null || r.LastUse < oldest.LastUse)) oldest = r;
                    if (oldest == null) break;
                    live.Remove(oldest);
                    (evict ?? (evict = new List<RemoteReader>())).Add(oldest);
                }
            }
            if (evict != null) foreach (var r in evict) r.Dispose();
            new Thread(Pump) { IsBackground = true, Name = "SynoDrive lectura" }.Start();
        }

        public bool Dead { get { lock (L) return stop || error != null; } }

        long Low { get { return chunks.Count > 0 ? chunks[0].Key : fetched; } }

        public bool Covers(long off)
        {
            lock (L)
            {
                if (stop || error != null) return false;
                if (off < Low) return false;
                return eof ? off <= fetched : off <= fetched + JumpAhead;
            }
        }

        void Pump()
        {
            Stream s = null;
            try
            {
                long start; lock (L) start = fetched;
                HttpWebRequest r;
                s = dav.OpenRead(path, start, out r);
                lock (L) { req = r; if (stop) return; }
                if (s == null) { lock (L) { eof = true; Monitor.PulseAll(L); } return; }
                while (true)
                {
                    byte[] buf;
                    lock (L)
                    {
                        // pausa cuando ya hay suficiente descargado por delante (la conexión queda en espera)
                        while (!stop && fetched >= want + ahead) Monitor.Wait(L);
                        if (stop) return;
                        buf = free.Count > 0 ? free.Pop() : new byte[Chunk];
                    }
                    int k = 0, n;
                    while (k < Chunk && (n = s.Read(buf, k, Chunk - k)) > 0) k += n;
                    lock (L)
                    {
                        if (k > 0) { chunks.Add(new KeyValuePair<long, byte[]>(fetched, buf)); lens.Add(k); fetched += k; }
                        if (k < Chunk) eof = true;
                        Monitor.PulseAll(L);
                        if (eof) return;
                    }
                }
            }
            catch (Exception ex)
            {
                lock (L) { if (!stop) error = ex; Monitor.PulseAll(L); }
            }
            finally
            {
                if (s != null) { try { if (!eof && req != null) req.Abort(); s.Dispose(); } catch { } }
                lock (live) live.Remove(this);
            }
        }

        // Copia hasta len bytes desde off. Devuelve los bytes copiados (0 = fin de archivo). Lanza si falla la red.
        public int Read(long off, IntPtr dest, int len)
        {
            lock (L)
            {
                LastUse = Stopwatch.GetTimestamp();
                if (off == lastEnd) ahead = Math.Min(MaxAhead, ahead * 2);   // secuencial: adelantar más
                long end = Math.Min(off + len, size);
                if (end > want) { want = end; Monitor.PulseAll(L); }
                while (fetched < end && !eof && error == null && !stop) Monitor.Wait(L);
                if (fetched < end && error != null)
                {
                    var de = error as DavException;
                    if (de != null) throw de;
                    throw new DavException(DavClient.ST_NETWORK, "GET " + path + ": " + error.Message);
                }
                if (stop && fetched < end) throw new DavException(DavClient.ST_NETWORK, "GET " + path + ": lectura cancelada");
                int done = 0;
                for (int i = 0; i < chunks.Count && done < len; i++)
                {
                    long co = chunks[i].Key; int cl = lens[i];
                    long pos = off + done;
                    if (pos < co) break;
                    if (pos >= co + cl) continue;
                    int k = (int)Math.Min(len - done, co + cl - pos);
                    Marshal.Copy(chunks[i].Value, (int)(pos - co), IntPtr.Add(dest, done), k);
                    done += k;
                }
                lastEnd = off + done;
                if (!keepAll)
                {
                    // soltar lo ya leído (se conserva un poco por si el programa retrocede)
                    while (chunks.Count > 0 && chunks[0].Key + lens[0] <= off - KeepBehind)
                    {
                        if (free.Count < 8) free.Push(chunks[0].Value);
                        chunks.RemoveAt(0); lens.RemoveAt(0);
                    }
                }
                Monitor.PulseAll(L);
                return done;
            }
        }

        public void Dispose()
        {
            lock (L)
            {
                if (stop) return;
                stop = true;
                chunks.Clear(); lens.Clear(); free.Clear();
                if (req != null && !eof) { try { req.Abort(); } catch { } }
                Monitor.PulseAll(L);
            }
        }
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
        // Caducidad de los listados en memoria. Los cambios hechos desde SynoDrive invalidan la caché al instante;
        // estos plazos solo afectan a cambios hechos desde otro equipo.
        const double StatAge = 15;   // para abrir/consultar archivos por su ruta
        const double EnumAge = 3;    // al mostrar una carpeta (el Explorador la enumera varias veces seguidas)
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

        Dictionary<string, DavEntry> List(string dir, double maxAgeSeconds)
        {
            lock (sync)
            {
                KeyValuePair<DateTime, Dictionary<string, DavEntry>> c;
                if (maxAgeSeconds > 0 && dirs.TryGetValue(dir, out c) && (DateTime.UtcNow - c.Key).TotalSeconds < maxAgeSeconds) return c.Value;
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
                preGen++; foreach (var k in pre.Keys.Where(k => Under(k, path)).ToList()) { preBytes -= pre[k].Data.Length; pre.Remove(k); }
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
            try { d = List(Parent(path), StatAge); }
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
                    if (List(cur, StatAge).TryGetValue(part, out e)) name = e.Name;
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
            catch (DavException ex)
            {
                // "no existe" es una respuesta normal (Windows pregunta por muchas rutas que no existen): no es un error
                if (ex.Status != STATUS_OBJECT_NAME_NOT_FOUND && ex.Status != STATUS_OBJECT_PATH_NOT_FOUND) Log.W("ERROR " + ex.Message);
                return ex.Status;
            }
            catch (IOException ex) { Log.W("ERROR E/S local: " + ex.Message); return STATUS_IO_DEVICE_ERROR; }
        }

        // ---- precarga de archivos pequeños ----
        // Al leer varios archivos seguidos de una carpeta (fotos, miniaturas, documentos), cada uno cuesta un viaje de
        // ida y vuelta al NAS. Cuando se detecta ese patrón, los siguientes de la carpeta (en el orden por nombre del
        // Explorador) se descargan por adelantado a memoria, y al abrirlos ya están aquí.
        class Pre { public byte[] Data; public long Size; public DateTime Mod, At; }
        const long PreMaxFile = 2L << 20, PreMaxTotal = 96L << 20;
        const int PreCount = 6;
        const double PreAge = 30;
        readonly Dictionary<string, Pre> pre = new Dictionary<string, Pre>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> preBusy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly System.Runtime.CompilerServices.ConditionalWeakTable<Dictionary<string, DavEntry>, string[]> preOrder =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Dictionary<string, DavEntry>, string[]>();
        long preBytes; int preGen;   // preGen cambia con cada modificación: descarta precargas que estuvieran en curso
        string lastSmallDir; DateTime lastSmallAt;

        class NaturalOrder : IComparer<string>
        {
            [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);
            public static readonly NaturalOrder I = new NaturalOrder();
            public int Compare(string a, string b) { return StrCmpLogicalW(a, b); }
        }

        // Devuelve los bytes servidos desde la precarga, o -1 si el archivo no está precargado.
        int ReadPrefetched(Node n, long off, IntPtr buffer, uint length)
        {
            if (n.IsDir || n.Size <= 0 || n.Size > PreMaxFile) return -1;
            Pre p; string dir = null; bool trigger = false;
            lock (sync)
            {
                if (off == 0)
                {
                    dir = Parent(n.Path);
                    var now = DateTime.UtcNow;
                    trigger = dir.Equals(lastSmallDir, StringComparison.OrdinalIgnoreCase) && (now - lastSmallAt).TotalSeconds < 10;
                    lastSmallDir = dir; lastSmallAt = now;
                }
                if (!pre.TryGetValue(n.Path, out p) || p.Size != n.Size || p.Mod != n.Modified || (DateTime.UtcNow - p.At).TotalSeconds > PreAge) p = null;
            }
            if (trigger) { string name = NameOf(n.Path); ThreadPool.QueueUserWorkItem(_ => SchedulePrefetch(dir, name)); }
            if (p == null) return -1;
            if (off >= p.Data.Length) return 0;
            int k = (int)Math.Min(length, p.Data.Length - off);
            Marshal.Copy(p.Data, (int)off, buffer, k);
            return k;
        }

        void SchedulePrefetch(string dir, string name)
        {
            try
            {
                var d = List(dir, StatAge);
                var names = preOrder.GetValue(d, x => x.Values.Where(e => !e.IsDir && e.Size > 0 && e.Size <= PreMaxFile)
                    .Select(e => e.Name).OrderBy(s => s, NaturalOrder.I).ToArray());
                int i = Array.BinarySearch(names, name, NaturalOrder.I);
                if (i < 0) i = ~i - 1;
                for (int j = i + 1; j < names.Length && j <= i + PreCount; j++)
                {
                    DavEntry e;
                    if (!d.TryGetValue(names[j], out e)) continue;
                    string path = Join(dir, e.Name); int gen;
                    lock (sync)
                    {
                        Pre p;
                        if (preBusy.Contains(path) || open.ContainsKey(path)) continue;
                        if (pre.TryGetValue(path, out p) && p.Size == e.Size && p.Mod == e.Modified && (DateTime.UtcNow - p.At).TotalSeconds < PreAge) continue;
                        preBusy.Add(path); gen = preGen;
                    }
                    var entry = e;
                    ThreadPool.QueueUserWorkItem(_ => Prefetch(path, entry, gen));
                }
            }
            catch { }
        }

        void Prefetch(string path, DavEntry e, int gen)
        {
            try
            {
                HttpWebRequest r;
                using (var s = dav.OpenRead(path, 0, out r))
                {
                    if (s == null) return;
                    var buf = new byte[e.Size];
                    int k = 0, n;
                    while (k < buf.Length && (n = s.Read(buf, k, buf.Length - k)) > 0) k += n;
                    if (k != buf.Length || s.ReadByte() != -1) return;   // el tamaño no coincide con el listado: no fiarse
                    lock (sync)
                    {
                        Pre old;
                        if (gen != preGen) return;   // hubo cambios mientras se descargaba
                        if (pre.TryGetValue(path, out old)) preBytes -= old.Data.Length;
                        pre[path] = new Pre { Data = buf, Size = e.Size, Mod = e.Modified, At = DateTime.UtcNow };
                        preBytes += buf.Length;
                        while (preBytes > PreMaxTotal && pre.Count > 1)
                        {
                            string oldest = null; DateTime at = DateTime.MaxValue;
                            foreach (var kv in pre) if (kv.Value.At < at && kv.Key != path) { at = kv.Value.At; oldest = kv.Key; }
                            if (oldest == null) break;
                            preBytes -= pre[oldest].Data.Length; pre.Remove(oldest);
                        }
                    }
                }
            }
            catch { }
            finally { lock (sync) preBusy.Remove(path); }
        }

        // ---- lectura remota ----
        // Elige el lector que ya cubre esa posición; si no hay, crea uno (máximo 2 por archivo, se recicla el más antiguo).
        RemoteReader PickReader(Node n, long off)
        {
            n.Readers.RemoveAll(r => r.Dead);
            foreach (var r in n.Readers) if (r.Covers(off)) return r;
            if (n.Readers.Count >= 2)
            {
                var old = n.Readers[0];
                foreach (var r in n.Readers) if (r.LastUse < old.LastUse) old = r;
                n.Readers.Remove(old);
                old.Dispose();
            }
            var nr = new RemoteReader(dav, n.Path, n.Size, off);
            n.Readers.Add(nr);
            return nr;
        }

        static void DropReaders(Node n)
        {
            foreach (var r in n.Readers) r.Dispose();
            n.Readers.Clear();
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
            DropReaders(n);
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
            DropReaders(n);
            n.Modified = DateTime.UtcNow;
        }

        // Registra una escritura y envía al NAS lo que ya sea contiguo. Lanza DavException si falla la red.
        void OnWritten(Node n, long off, long len, byte[] data)
        {
            if (n.Stream == Node.Up.Done) { n.Stream = Node.Up.Broken; return; } // reescritura tras completar: subir de nuevo al cerrar
            if (n.Stream == Node.Up.Broken) return;
            if (n.Stream == Node.Up.None)
            {
                if (!(n.Fresh && n.Expected > 0)) { n.Stream = Node.Up.Broken; return; }
                Log.W("Subida directa (" + n.Expected + " bytes): " + n.Path);
                n.Tried = true;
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
                try
                {
                    // caso normal (escritura en orden): se envía directamente lo recibido, sin releer el temporal
                    if (data != null && n.Sent == off && n.Contig == off + len)
                    {
                        n.Body.Write(data, 0, (int)len);
                        n.Sent += len;
                    }
                    var buf = n.Sent < n.Contig ? (n.SendBuf ?? (n.SendBuf = new byte[1 << 20])) : null;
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
            n.Tried = true;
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
                        else if (n.Tried) { try { dav.Delete(n.Path, false); } catch (DavException) { } }   // limpia un posible trozo de una subida cortada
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
                DropReaders(n);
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
                }
                int fromPre = ReadPrefetched(n, (long)offset, buffer, length);
                if (fromPre == 0) return STATUS_END_OF_FILE;
                if (fromPre > 0) { done = (uint)fromPre; return STATUS_SUCCESS; }
                // Lectura remota en streaming, fuera del bloqueo del archivo: varias lecturas pueden ir a la vez.
                for (int attempt = 0; ; attempt++)
                {
                    RemoteReader rd;
                    long off; int len;
                    lock (n.Lock)
                    {
                        off = (long)offset;
                        if (off >= n.Size) return STATUS_END_OF_FILE;
                        len = (int)Math.Min(length, n.Size - off);
                        rd = PickReader(n, off);
                    }
                    try
                    {
                        int got = rd.Read(off, buffer, len);
                        if (got <= 0) return STATUS_END_OF_FILE;
                        done = (uint)got;
                        n.Accessed = DateTime.UtcNow;
                        return STATUS_SUCCESS;
                    }
                    catch (DavException)
                    {
                        // conexión caída o lector retirado (p. ej. tras una pausa larga): se reabre una vez
                        rd.Dispose();
                        if (attempt >= 3) throw;
                    }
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
                    OnWritten(n, off, len, b);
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
            return Run(() => List(n.Path, 0).Count == 0 ? STATUS_SUCCESS : STATUS_DIRECTORY_NOT_EMPTY);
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
                    if (fileName.Equals(newFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        // Solo cambian mayúsculas/minúsculas ("b.txt" -> "B.TXT"): no es una colisión consigo mismo.
                        if (fileName == newFileName) return STATUS_SUCCESS;
                        // Se pasa por un nombre intermedio: en servidores que no distinguen mayúsculas, mover un archivo
                        // "encima de sí mismo" podría borrarlo.
                        string tmp = fileName + ".synodrive-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                        dav.Move(fileName, tmp, n.IsDir, false);
                        try { dav.Move(tmp, newFileName, n.IsDir, false); }
                        catch { try { dav.Move(tmp, fileName, n.IsDir, false); } catch { } throw; }
                    }
                    else
                    {
                        var target = Stat(newFileName);
                        if (target != null && !replaceIfExists) return STATUS_OBJECT_NAME_COLLISION;
                        dav.Move(fileName, newFileName, n.IsDir, replaceIfExists);
                    }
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
            if (context == null && marker != null && h.Dir != null)
            {
                // continuación de una enumeración en curso: se reutiliza la lista ya ordenada (búsqueda binaria del punto)
                context = After(h.Dir, marker, n.Path != "\\" ? 2 : 0);
            }
            if (context == null)
            {
                var entries = new List<KeyValuePair<string, FileInfo>>();
                try
                {
                    var d = List(n.Path, EnumAge);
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
                if (marker != null) start = After(entries, marker, n.Path != "\\" ? 2 : 0);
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

        // Índice de la primera entrada posterior a marker. Las "dots" primeras entradas son "." y "..".
        static int After(List<KeyValuePair<string, FileInfo>> list, string marker, int dots)
        {
            if (dots == 2) { if (marker == ".") return 1; if (marker == "..") return 2; }
            int lo = dots, hi = list.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (string.Compare(list[mid].Key, marker, StringComparison.OrdinalIgnoreCase) <= 0) lo = mid + 1; else hi = mid;
            }
            return lo;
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
