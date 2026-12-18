using System;
using System.IO;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    static partial class SelfTest
    {
        static async Task HandshakeReplyStages()
        {
            foreach (bool partial in new[] { false, true })
            {
                await EarlyClose(Http, "provider_connect_reply", partial, async stream =>
                {
                    await Wire.Header(stream, 8192, None);
                    if (partial) await Wire.Write(stream, "HTTP/1.1 ", None);
                });
                await EarlyClose(Socks, "socks_method_reply", partial, async stream =>
                {
                    await Wire.Read(stream, 3, None);
                    if (partial) await Wire.Write(stream, new byte[] { 5 }, None);
                });
                await EarlyClose(Socks, "socks_auth_reply", partial, async stream =>
                {
                    await ReadFixtureAuthentication(stream);
                    if (partial) await Wire.Write(stream, new byte[] { 1 }, None);
                });
                await EarlyClose(Socks, "socks_connect_reply", partial, async stream =>
                {
                    await ReadFixtureAuthentication(stream);
                    await Wire.Write(stream, new byte[] { 1, 0 }, None);
                    byte[] head = await Wire.Read(stream, 5, None);
                    await Wire.Read(stream, head[4] + 2, None);
                    if (partial) await Wire.Write(stream, new byte[] { 5, 0, 0, 1, 0 }, None);
                });
            }
        }

        static async Task ReadFixtureAuthentication(Stream stream)
        {
            await Wire.Read(stream, 3, None);
            await Wire.Write(stream, new byte[] { 5, 2 }, None);
            var auth = await Wire.Read(stream, 2, None);
            await Wire.Read(stream, auth[1], None);
            var length = await Wire.Read(stream, 1, None);
            await Wire.Read(stream, length[0], None);
        }

        static async Task EarlyClose(RouteConfig config, string stage, bool partial, Func<Stream, Task> fake)
        {
            using (var service = new Fixture())
            {
                var server = service.Serve(fake);
                RouteException fault = null;
                try { using (await new Upstream(config, service.Dial).OpenTunnelAsync("test.example", 443, None)) { } }
                catch (RouteException e) { fault = e; }
                await server;
                Require(fault != null && fault.Code == 1 && fault.Stage == stage && fault.Progress == (partial ? ReplyProgress.Partial : ReplyProgress.Zero), "eof_stage_" + stage);
            }
        }
    }
}
