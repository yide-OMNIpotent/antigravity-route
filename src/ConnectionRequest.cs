using System;
using System.Threading;

namespace AntigravityRoute
{
    enum ConnectionChoice { Cancel, Connect, Rediscover }

    sealed class ConnectionRequest
    {
        internal readonly RouteConfig Config;
        internal readonly ConnectionMode Mode;
        internal readonly FrontSnapshot Front;
        internal readonly bool ReadingApproved, BrowserApproved, Electron;

        internal ConnectionRequest(RouteConfig config, ConnectionMode mode, FrontSnapshot front,
            bool readingApproved = false, bool browserApproved = false, bool electron = false)
        {
            Config = config; Mode = mode; Front = front;
            if ((readingApproved || browserApproved) && !CanBindReading)
                throw new RouteException(Fault.Input, "reading_front");
            if (browserApproved && !electron) throw new RouteException(Fault.Input, "browser_electron");
            ReadingApproved = readingApproved;
            BrowserApproved = browserApproved;
            Electron = electron;
        }

        internal bool CanBindReading
        { get { return Config.Kind != ProxyKind.Current && Front != null && Front.Verdict == FrontVerdict.Verified &&
            Front.Proof != null && Front.Port > 1 && Config.Front == Front.Port; } }

        internal ConnectionRequest WithAccess(bool reading, bool browser, bool electron)
        { return new ConnectionRequest(Config, Mode, Front, reading, browser, electron); }

        internal static int SelectPort(ConnectionMode mode, int fixedPort, FrontDiscovery discovery)
        {
            if (mode == ConnectionMode.Direct) return 0;
            if (mode == ConnectionMode.FixedFront)
            {
                if (fixedPort <= 1) throw new RouteException(Fault.Input, "front_port");
                return fixedPort;
            }
            if (discovery.Conflict) throw new RouteException(Fault.FrontOwner, "front_discovery_conflict");
            return discovery.Port;
        }

        internal bool UsesAutomaticDiscovery
        { get { return Config.Kind != ProxyKind.Current && Mode == ConnectionMode.Automatic; } }

        internal bool CanRediscover
        { get { return UsesAutomaticDiscovery && Front == null; } }

        internal bool NeedsConsent(bool expectedReview)
        {
            return Config.Kind == ProxyKind.Current || Config.Front == 0 || expectedReview ||
                (Mode == ConnectionMode.Automatic && Front != null) ||
                (Config.User.Length > 0 && Config.Kind != ProxyKind.Https);
        }

        internal string Notice(bool expectedReview)
        {
            if (Config.Kind == ProxyKind.Current)
                return "将通过当前网络直接向 api.ipify.org 和 checkip.amazonaws.com 查询公网 IPv4。两家服务可看到当前出口地址和请求时间。本次仅观测。";

            string message = Config.Front == 0
                ? "将直接连接供应商。供应商可能看到当前网络出口。"
                : "将经本机已核验的前置连接供应商。请确认供应商允许这条接入路径。";
            if (Config.User.Length > 0 && Config.Kind != ProxyKind.Https)
                message += "\n\n本协议不加密发送给供应商的代理用户名和密码，路径上的中间方可能读取。供应商支持时请使用证书有效的 HTTPS CONNECT。";
            if (expectedReview)
                message += "\n\n线路入口已变更，请先核对订单的预期出口。";
            return message + "\n\n检测会经这条路径请求 api.ipify.org 和 checkip.amazonaws.com。两家服务可看到对应出口地址和请求时间。";
        }

        internal ConnectionChoice Authorize(bool expectedReview, Func<ConnectionRequest, bool, ConnectionChoice> confirm,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var choice = NeedsConsent(expectedReview) ? confirm(this, expectedReview) : ConnectionChoice.Connect;
            token.ThrowIfCancellationRequested();
            if (choice == ConnectionChoice.Rediscover && CanRediscover) return choice;
            if (choice != ConnectionChoice.Connect) throw new OperationCanceledException();
            return choice;
        }

        internal void ValidateAutomaticPath(FrontDiscovery discovery)
        {
            if (UsesAutomaticDiscovery && (discovery.Conflict || Config.Front != discovery.Port))
                throw new RouteException(Fault.FrontOwner, "front_path_changed");
        }
    }
}
