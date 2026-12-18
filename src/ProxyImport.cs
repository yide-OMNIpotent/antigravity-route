using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace AntigravityRoute
{
    sealed class ProxyImport
    {
        internal string Host, User, Password;
        internal int Port;
        internal ProxyKind? Kind;

        internal static ProxyImport Parse(string input)
        {
            if (String.IsNullOrWhiteSpace(input) || input.Length > 2048 || input.Any(Char.IsControl))
                throw new RouteException(Fault.Input, "paste_single");
            var result = new ProxyImport { User = "", Password = "" };
            var prefix = Regex.Match(input, @"\A[A-Za-z][A-Za-z0-9+.-]*://");
            int scheme = prefix.Success ? prefix.Length - 3 : -1;
            if (scheme >= 0)
            {
                switch (input.Substring(0, scheme).ToLowerInvariant())
                {
                    case "http": result.Kind = ProxyKind.Http; break;
                    case "https": result.Kind = ProxyKind.Https; break;
                    case "socks5": case "socks5h": result.Kind = ProxyKind.Socks5; break;
                    default: throw new RouteException(Fault.Input, "paste_scheme");
                }
                input = input.Substring(scheme + 3);
                if (input.EndsWith("/", StringComparison.Ordinal)) input = input.Substring(0, input.Length - 1);
                if (input.IndexOfAny(new[] { '/', '?', '#', '\\' }) >= 0 || input.Any(Char.IsWhiteSpace))
                    throw new RouteException(Fault.Input, "paste_uri");
            }
            if (input.IndexOfAny(new[] { '[', ']' }) >= 0) throw new RouteException(Fault.Input, "paste_ipv6");
            int at = input.LastIndexOf('@');
            string address = input;
            bool authentication = false;
            if (at >= 0)
            {
                // Raw four-field records can contain @ in the password. An authority
                // with user-info ends in a separately valid host:port.
                string after = input.Substring(at + 1);
                if (scheme >= 0 || (!Regex.IsMatch(input, @"\A[^:]+:[0-9]{1,5}:") && Regex.IsMatch(after, @"\A[^:]+:[0-9]{1,5}\z")))
                {
                    string[] auth = input.Substring(0, at).Split(new[] { ':' }, 2);
                    if (auth.Length != 2 || (scheme >= 0 && input.IndexOf('@') != at))
                        throw new RouteException(Fault.Input, "paste_auth");
                    result.User = scheme >= 0 ? Decode(auth[0]) : auth[0];
                    result.Password = scheme >= 0 ? Decode(auth[1]) : auth[1];
                    address = after;
                    authentication = true;
                }
            }

            string[] fields = address.Split(new[] { ':' }, 4);
            if (fields.Length != 2 && (authentication || scheme >= 0 || fields.Length != 4))
                throw new RouteException(Fault.Input, "paste_fields");
            if (fields.Length == 4)
            {
                result.User = fields[2];
                result.Password = fields[3];
                authentication = true;
            }
            if (authentication && (result.User == "" || result.Password == ""))
                throw new RouteException(Fault.Input, "paste_auth");
            if (!Int32.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out result.Port))
                throw new RouteException(Fault.Input, "paste_port");
            result.Host = scheme >= 0 ? Decode(fields[0]) : fields[0];
            var cfg = new RouteConfig(result.Kind ?? ProxyKind.Socks5, result.Host, result.Port, result.User, result.Password, 0, "");
            result.Host = cfg.Host;
            return result;
        }

        static string Decode(string field)
        {
            if (Regex.IsMatch(field, @"%(?![0-9a-fA-F]{2})")) throw new RouteException(Fault.Input, "paste_escape");
            return Uri.UnescapeDataString(field);
        }

        internal string ExpectedCandidate
        {
            get
            {
                IPAddress parsed;
                return IPAddress.TryParse(Host, out parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    AddressRules.Public(parsed) ? parsed.ToString() : "";
            }
        }
    }
}
