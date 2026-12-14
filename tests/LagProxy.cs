// Proxy TCP que añade latencia, para medir SynoDrive como si el NAS estuviera lejos (Internet, VPN, wifi).
// Uso: LagProxy.exe <puerto de escucha> <puerto destino en 127.0.0.1> <ms de retardo por sentido>
// Un retardo de 15 ms por sentido equivale a un "ping" de 30 ms. No limita el ancho de banda.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;

static class LagProxy
{
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    static int delayMs;

    static void Main(string[] a)
    {
        int listen = int.Parse(a[0]), target = int.Parse(a[1]);
        delayMs = int.Parse(a[2]);
        timeBeginPeriod(1); // esperas con precisión de 1 ms
        var l = new TcpListener(IPAddress.Loopback, listen);
        l.Start();
        Console.WriteLine("LISTENING");
        while (true)
        {
            var c = l.AcceptTcpClient();
            var s = new TcpClient();
            try { s.Connect(IPAddress.Loopback, target); } catch { c.Close(); continue; }
            c.NoDelay = true; s.NoDelay = true;
            Pipe(c, s); Pipe(s, c);
        }
    }

    // Reenvía de 'from' a 'to' entregando cada bloque delayMs después de recibirlo.
    static void Pipe(TcpClient from, TcpClient to)
    {
        var q = new Queue<KeyValuePair<long, byte[]>>();
        bool done = false;
        new Thread(() =>
        {
            try
            {
                var s = from.GetStream();
                while (true)
                {
                    var buf = new byte[65536];
                    int k = s.Read(buf, 0, buf.Length);
                    if (k <= 0) break;
                    if (k < buf.Length) Array.Resize(ref buf, k);
                    lock (q)
                    {
                        while (q.Count >= 256) Monitor.Wait(q);   // contrapresión: como mucho ~16 MB en tránsito
                        q.Enqueue(new KeyValuePair<long, byte[]>(Stopwatch.GetTimestamp(), buf));
                        Monitor.PulseAll(q);
                    }
                }
            }
            catch { }
            lock (q) { done = true; Monitor.PulseAll(q); }
        }) { IsBackground = true }.Start();

        new Thread(() =>
        {
            try
            {
                var s = to.GetStream();
                while (true)
                {
                    KeyValuePair<long, byte[]> item;
                    lock (q)
                    {
                        while (q.Count == 0 && !done) Monitor.Wait(q);
                        if (q.Count == 0) break;
                        item = q.Dequeue();
                        Monitor.PulseAll(q);
                    }
                    double waitMs = delayMs - (Stopwatch.GetTimestamp() - item.Key) * 1000.0 / Stopwatch.Frequency;
                    if (waitMs > 0.5) Thread.Sleep((int)Math.Ceiling(waitMs));
                    s.Write(item.Value, 0, item.Value.Length);
                }
            }
            catch { }
            try { to.Client.Shutdown(SocketShutdown.Send); } catch { }
            try { if (done) { Thread.Sleep(delayMs + 50); from.Close(); to.Close(); } } catch { }
        }) { IsBackground = true }.Start();
    }
}
