// Herramienta de prueba: monta un WebDAV en una letra sin interfaz.
// Uso: MountTest.exe <url> <letra:> <usuario> <contraseña> [log]
// Se desmonta al cerrar la entrada estándar o al matar el proceso.
using System;
using System.IO;
using System.Reflection;

namespace SynoDrive
{
    static class MountTest
    {
        static int Main(string[] a)
        {
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
                e.Name.StartsWith("winfsp-msil") ? Assembly.LoadFrom(@"C:\Program Files (x86)\WinFsp\bin\winfsp-msil.dll") : null;
            return Run(a);
        }

        static int Run(string[] a)
        {
            Log.FilePath = a.Length > 4 ? a[4] : null;
            var dav = new DavClient(a[0], a[2], a[3], false);
            var err = FsMount.Check(dav);
            if (err != null) { Console.WriteLine("CHECK: " + err); return 1; }
            var host = FsMount.Mount(dav, a[1], "Prueba", Path.Combine(Path.GetTempPath(), "SynoDriveTest"), m => Console.WriteLine("UPLOAD ERROR: " + m));
            Console.WriteLine("MOUNTED");
            Console.In.ReadToEnd();
            FsMount.Unmount(host);
            return 0;
        }
    }
}
