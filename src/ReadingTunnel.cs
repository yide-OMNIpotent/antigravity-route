using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityRoute
{
    enum ReadingStage { Listener, Peer, FrontConnect, Admission, Stream, Loopback }
    enum ReadingOutcome { Established, Closed, Rejected, Authentication, Timeout, IdentityUnknown, IdentityChanged, Paused, Busy, Error, Refused }
    sealed class ReadingEvent
    {
        internal readonly ReadingStage Stage;
        internal readonly ReadingOutcome Outcome;
        internal readonly int Code;
        internal readonly WebGroup Group;
        internal ReadingEvent(ReadingStage stage, ReadingOutcome outcome, int code = 0, WebGroup group = WebGroup.WechatMain)
        { Stage = stage; Outcome = outcome; Code = code; Group = group; }
    }

    sealed class ReadingFailure : Exception
    {
        internal readonly ReadingEvent Event;
        internal bool Shared { get { return Event.Outcome == ReadingOutcome.IdentityChanged; } }
        internal ReadingFailure(ReadingStage stage, ReadingOutcome outcome, int code = 0)
        { Event = new ReadingEvent(stage, outcome, code); }
    }

    sealed class ClashTunnel
    {
        readonly FrontSnapshot bound;
        readonly FrontProxy front;
        readonly int budgetMs;
#if ROUTE_TEST
        internal Action TestDialing;
#endif

        internal ClashTunnel(FrontSnapshot bound
#if ROUTE_TEST
            , FrontProxy evidence = null, int milliseconds = 8000
#endif
            )
        {
            if (bound == null || bound.Verdict != FrontVerdict.Verified || bound.Proof == null || bound.Port <= 1)
                throw new ArgumentException("A verified front is required.");
            this.bound = bound;
#if ROUTE_TEST
            front = evidence ?? FrontProxy.Live;
            budgetMs = milliseconds;
#else
            front = FrontProxy.Live;
            budgetMs = 8000;
#endif
        }

        internal async Task<Tunnel> Open(string host, CancellationToken token, Action check, Action<WebStep, long> measure)
        {
            check();
            var watch = measure == null ? null : Stopwatch.StartNew();
            var stage = ReadingStage.Listener;
            var client = new TcpClient(AddressFamily.InterNetwork);
            bool keep = false;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (timeout.Token.Register(client.Close))
            {
                timeout.CancelAfter(budgetMs);
                try
                {
                    var latest = front.Inspect(bound.Port);
                    if (!bound.Same(latest))
                        throw new ReadingFailure(stage, latest.Verdict == FrontVerdict.Indeterminate ?
                            ReadingOutcome.IdentityUnknown : ReadingOutcome.IdentityChanged);
                    Mark(measure, watch, WebStep.Listener);
                    stage = ReadingStage.Loopback;
                    Check(check, timeout.Token);
                    client.NoDelay = true;
#if ROUTE_TEST
                    if (TestDialing != null) TestDialing();
#endif
                    await client.ConnectAsync(IPAddress.Loopback, bound.Port).ConfigureAwait(false);
                    Mark(measure, watch, WebStep.Loopback);
                    stage = ReadingStage.Peer;
                    Check(check, timeout.Token);
                    await front.VerifyConnected(client, bound, timeout.Token).ConfigureAwait(false);
                    Mark(measure, watch, WebStep.Peer);
                    stage = ReadingStage.FrontConnect;
                    var stream = client.GetStream();
                    // Rebuild CONNECT from the validated target. This connector has no ISP configuration or client headers.
                    await Wire.Connect(stream, host, 443, "", "", "front_connect_reading", timeout.Token,
                        ensure: () => Check(check, timeout.Token)).ConfigureAwait(false);
                    Check(check, timeout.Token);
                    Mark(measure, watch, WebStep.Clash);
                    keep = true;
                    return new Tunnel(client, stream);
                }
                catch (ReadingFailure) { throw; }
                catch (Exception e)
                {
                    var error = Wire.Error(e, "reading", token, timeout.Token) as RouteException;
                    if (error == null || error.Fault == Fault.Stale || error.Fault == Fault.Update || error.Fault == Fault.Owner) throw;
                    if (error.Fault == Fault.FrontOwner)
                        throw new ReadingFailure(stage, error.IdentityChanged ? ReadingOutcome.IdentityChanged : ReadingOutcome.IdentityUnknown);
                    var outcome = error.Fault == Fault.Timeout ? ReadingOutcome.Timeout :
                        error.Code == 407 ? ReadingOutcome.Authentication :
                        error.Code == 403 ? ReadingOutcome.Rejected :
                        error.Fault == Fault.Refused ? ReadingOutcome.Refused : ReadingOutcome.Error;
                    throw new ReadingFailure(stage, outcome, error.Code == 403 || error.Code == 407 || error.Code == 10061 ? error.Code : 0);
                }
                finally { if (!keep) client.Close(); }
            }
        }

        static void Mark(Action<WebStep, long> measure, Stopwatch watch, WebStep step)
        {
            if (watch == null) return;
            measure(step, watch.ElapsedMilliseconds);
            watch.Restart();
        }

        static void Check(Action check, CancellationToken token)
        {
            check();
            token.ThrowIfCancellationRequested();
        }
    }

    sealed class ReadingTunnel
    {
        readonly ClashTunnel tunnel;
        internal ReadingTunnel(FrontSnapshot bound
#if ROUTE_TEST
            , FrontProxy evidence = null, int milliseconds = 8000
#endif
            )
        {
            tunnel = new ClashTunnel(bound
#if ROUTE_TEST
                , evidence, milliseconds
#endif
                );
        }
#if ROUTE_TEST
        internal Action TestDialing { set { tunnel.TestDialing = value; } }
#endif
        internal Task<Tunnel> Open(CancellationToken token, Action check, Action<WebStep, long> measure = null)
        { return tunnel.Open(RoutePolicy.WechatHost, token, check, measure); }
    }

    sealed class BrowserTunnel
    {
        readonly ClashTunnel tunnel;
        internal BrowserTunnel(FrontSnapshot bound
#if ROUTE_TEST
            , FrontProxy evidence = null, int milliseconds = 8000
#endif
            )
        {
            tunnel = new ClashTunnel(bound
#if ROUTE_TEST
                , evidence, milliseconds
#endif
                );
        }
#if ROUTE_TEST
        internal Action TestDialing { set { tunnel.TestDialing = value; } }
#endif
        internal Task<Tunnel> Open(RoutePolicy.BrowserTarget target, CancellationToken token, Action check, Action<WebStep, long> measure)
        { return tunnel.Open(target.Host, token, check, measure); }
    }
}
