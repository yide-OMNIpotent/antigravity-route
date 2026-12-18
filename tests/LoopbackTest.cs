using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        internal static async Task<string> Run(bool offline)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Server.ExclusiveAddressUse = true;
            listener.Start();
            try
            {
                using (var sender = new TcpClient())
                {
                    var accept = listener.AcceptTcpClientAsync();
                    var connect = sender.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
                    if (await Task.WhenAny(connect, Task.Delay(3000)) != connect) return "timeout";
                    await connect;
                    using (var peer = await accept)
                    {
                        sender.GetStream().WriteByte(42);
                        peer.ReceiveTimeout = 3000;
                        if (peer.GetStream().ReadByte() != 42) return "data";
                    }
                }
                return "ok";
            }
            finally { listener.Stop(); }
        }
    }
}
