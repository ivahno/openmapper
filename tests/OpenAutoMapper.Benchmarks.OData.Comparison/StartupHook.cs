using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// Allocation probe for the benchmark driver, loaded into any JIT server (this app or the sample) with
/// DOTNET_STARTUP_HOOKS=&lt;this assembly&gt; and OAM_ALLOC_PROBE_PORT=&lt;port&gt;: each connection to 127.0.0.1:port
/// reads GC.GetTotalAllocatedBytes(precise: true), so the driver gets bytes allocated per request from two readings
/// around N requests. It does nothing without the variable, and a native (AOT) binary cannot load it.
/// </summary>
[SuppressMessage("Design", "CA1050:Declare types in namespaces", Justification = "A startup hook is a type named StartupHook outside any namespace.")]
public static class StartupHook
{
    public static void Initialize()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("OAM_ALLOC_PROBE_PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            return;
        }

        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        new Thread(() =>
        {
            while (true)
            {
                using var client = listener.AcceptTcpClient();
                var bytes = GC.GetTotalAllocatedBytes(precise: true);
                client.GetStream().Write(Encoding.ASCII.GetBytes(bytes.ToString(CultureInfo.InvariantCulture) + "\n"));
            }
        })
        { IsBackground = true, Name = "alloc-probe" }.Start();
    }
}
