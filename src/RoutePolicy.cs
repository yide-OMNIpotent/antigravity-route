using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;

namespace AntigravityRoute
{
    enum RelayPath { Denied, CoreIsp, ReadingClash, BrowserClash }

    static class RoutePolicy
    {
        internal const string WechatHost = "mp.weixin.qq.com";
        const string NcbiRoot = "ncbi.nlm.nih.gov";

        // The delegated labels are a build-time IANA snapshot, not a DNS lookup or a public-IP guarantee.
        static readonly Lazy<HashSet<string>> PublicRoots = new Lazy<HashSet<string>>(LoadPublicRoots);
        static readonly string[] SpecialDomains = {
            "localhost", "local", "localdomain", "lan", "internal", "intranet", "private", "home", "corp",
            "alt", "arpa", "onion", "example", "invalid", "test", "example.com", "example.net", "example.org",
            "localtest.me", "lvh.me", "vcap.me", "localhost.direct", "nip.io", "sslip.io", "xip.io",
            "clash.razord.top", "yacd.metacubex.one", "d.metacubex.one"
        };
        static readonly string[] ProtectedServices = {
            "googleapis.com", "googleapis.cn", "antigravity.google", "antigravity.google.com",
            "oauth.googleusercontent.com", "accounts.googleusercontent.com", "googleauth.com",
            "googleidentity.com", "clients6.google.com"
        };
        static readonly Regex SensitiveGoogle = new Regex(
            @"(?:\A|\.)(?:accounts|account|myaccount|signin|login|sso|sts|identity|oauth[0-9]*|oauthaccountmanager|token|securetoken|security|apis|antigravity|gemini|aistudio|cloudcode[a-z0-9-]*|aicode|businessaicode|generativelanguage|console)(?:\.[a-z0-9-]+)*\.google(?:\.com|\.co\.[a-z]{2}|\.com\.[a-z]{2}|\.[a-z]{2})?\z",
            RegexOptions.CultureInvariant);

        static HashSet<string> LoadPublicRoots()
        {
            var roots = new HashSet<string>(StringComparer.Ordinal);
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("Route.PublicTlds"))
            {
                if (resource == null) return roots;
                using (var reader = new StreamReader(resource))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                        if (line.Length > 0 && line[0] != '#') roots.Add(line.ToLowerInvariant());
                }
            }
            return roots;
        }

        static bool Within(string host, string domain)
        { return host == domain || host.EndsWith("." + domain, StringComparison.Ordinal); }

        internal static bool IsNcbi(string host)
        { return Within(host, NcbiRoot); }

        internal static bool IsProtected(string host, string supplierHost)
        {
            if (host == supplierHost || host == "api.ipify.org" || host == "checkip.amazonaws.com" ||
                SensitiveGoogle.IsMatch(host)) return true;
            foreach (string domain in ProtectedServices)
                if (Within(host, domain)) return true;
            foreach (string domain in SpecialDomains)
                if (Within(host, domain)) return true;
            return false;
        }

        internal sealed class BrowserTarget
        {
            internal readonly string Host;
            BrowserTarget(string host) { Host = host; }

            internal static BrowserTarget Approve(string host, string supplierHost)
            {
                if (String.IsNullOrEmpty(host) || Normalize(host) != host || host == WechatHost ||
                    Allowed.Contains(host) || IsProtected(host, supplierHost)) return null;
                if (!PublicRoots.Value.Contains(host.Substring(host.LastIndexOf('.') + 1))) return null;
                if (host.Contains("xn--"))
                {
                    try
                    {
                        var idn = new System.Globalization.IdnMapping { UseStd3AsciiRules = true };
                        if (!String.Equals(idn.GetAscii(idn.GetUnicode(host)), host, StringComparison.OrdinalIgnoreCase)) return null;
                    }
                    catch (ArgumentException) { return null; }
                }
                return new BrowserTarget(host);
            }
        }

        static readonly HashSet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "oauth2.googleapis.com", "www.googleapis.com", "cloudcode-pa.googleapis.com",
            "daily-cloudcode-pa.googleapis.com", "aicode.googleapis.com", "businessaicode.googleapis.com",
            "generativelanguage.googleapis.com", "accounts.google.com", "antigravity.google",
            "antigravity.google.com", "oauthaccountmanager.googleapis.com", "storage.googleapis.com",
            "fonts.googleapis.com", "fonts.gstatic.com", "lh3.googleusercontent.com",
            "update.googleapis.com", "dl.google.com", "www.gstatic.com", "www.google.com"
        };

        static readonly Regex Dns = new Regex(
            @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+\z",
            RegexOptions.CultureInvariant);

        internal static string Normalize(string authorityHost)
        {
            if (String.IsNullOrEmpty(authorityHost) || authorityHost.Length > 253 || !Dns.IsMatch(authorityHost) ||
                Uri.CheckHostName(authorityHost) != UriHostNameType.Dns) return null;
            return authorityHost.ToLowerInvariant();
        }

        internal static RelayPath Classify(string normalized, bool readingBound, bool browserBound, string supplierHost,
            out BrowserTarget browserTarget)
        {
            browserTarget = null;
            if (Allowed.Contains(normalized)) return RelayPath.CoreIsp;
            if (normalized == WechatHost) return readingBound ? RelayPath.ReadingClash : RelayPath.Denied;
            if (!browserBound) return RelayPath.Denied;
            browserTarget = BrowserTarget.Approve(normalized, supplierHost);
            return browserTarget == null ? RelayPath.Denied : RelayPath.BrowserClash;
        }

        internal static bool Authorizes(RelayPath path, string role)
        {
            return role != null && role != "unknown" &&
                (path == RelayPath.CoreIsp || (path == RelayPath.ReadingClash && Array.IndexOf(AppSession.Names, role) >= 0) ||
                    (path == RelayPath.BrowserClash && role == AppSession.Names[0]));
        }

#if ROUTE_TEST
        internal static IEnumerable<string> CoreHosts { get { return Allowed; } }
#endif
    }
}
