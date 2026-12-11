using System;
using System.Collections.Generic;
using System.Globalization;

namespace RemoteHub.Agent.Helper
{
    public enum HelperMode { Relay, Thumbnails, Bench }

    /// <summary>
    /// Command line (set by the Agent service):
    ///   --relay --server &lt;url&gt; --pin &lt;hex&gt; --session &lt;id&gt; --monitor &lt;n&gt; --mode control|view --admin &lt;login&gt; [--proxy &lt;url&gt;]
    ///   --thumbnails --server &lt;url&gt; --pin &lt;hex&gt; --request &lt;id&gt; --max-width &lt;n&gt; [--proxy &lt;url&gt;]
    /// The one-time token comes in the REMOTEHUB_TOKEN environment variable (kept off the command line); --token &lt;t&gt;
    /// is still accepted for manual runs.
    ///   --bench [--seconds &lt;n&gt;]
    /// </summary>
    public sealed class HelperOptions
    {
        public const int DefaultMaxWidth = 320;

        public HelperMode Mode { get; private set; }
        public Uri Server { get; private set; }
        public string Pin { get; private set; }
        public string SessionId { get; private set; }
        public string Token { get; private set; }
        public int Monitor { get; private set; }
        public bool Control { get; private set; }
        public string Admin { get; private set; }
        public string RequestId { get; private set; }
        public int MaxWidth { get; private set; }
        public Uri Proxy { get; private set; }
        public int BenchSeconds { get; private set; }

        public Uri RelayUri { get { return BuildRelayUri(Server, SessionId); } }
        public Uri ThumbnailUri { get { return new Uri(Server, "api/agent/thumbnails"); } }
        public string BannerText { get { return BannerFor(Admin, Control); } }

        public static string BannerFor(string admin, bool control) { return "원격 접속 중 – " + admin + (control ? " (제어)" : " (보기)"); }

        public static Uri BuildRelayUri(Uri server, string sessionId)
        {
            var b = new UriBuilder(server) { Scheme = server.Scheme == Uri.UriSchemeHttp ? "ws" : "wss" };
            b.Path = b.Path.TrimEnd('/') + "/ws/relay";
            b.Query = "session_id=" + Uri.EscapeDataString(sessionId);
            return b.Uri;
        }

        /// <exception cref="ArgumentException">missing/invalid arguments</exception>
        public const string TokenVariable = "REMOTEHUB_TOKEN";

        public static HelperOptions Parse(string[] args) { return Parse(args, Environment.GetEnvironmentVariable(TokenVariable)); }

        public static HelperOptions Parse(string[] args, string tokenFromEnvironment)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var o = new HelperOptions { Pin = "", Admin = "", MaxWidth = DefaultMaxWidth, BenchSeconds = 5 };
            bool modeSet = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--relay" || a == "--thumbnails" || a == "--bench")
                {
                    o.Mode = a == "--relay" ? HelperMode.Relay : a == "--thumbnails" ? HelperMode.Thumbnails : HelperMode.Bench;
                    modeSet = true;
                }
                else if (Known.Contains(a) && i + 1 < args.Length) values[a] = args[++i];
                else throw new ArgumentException("Unknown or incomplete argument: " + a);
            }
            if (!modeSet) throw new ArgumentException("One of --relay, --thumbnails, --bench is required");
            if (o.Mode == HelperMode.Bench)
            {
                if (values.ContainsKey("--seconds")) o.BenchSeconds = PositiveInt(values, "--seconds");
                return o;
            }

            o.Server = HttpUri(Required(values, "--server"), "--server");
            if (o.Server.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("--server must be https (tokens are sent to it)");
            o.Token = values.ContainsKey("--token") ? Required(values, "--token") : (tokenFromEnvironment ?? "").Trim();
            if (o.Token.Length == 0) throw new ArgumentException("Missing token (" + TokenVariable + " or --token)");
            o.Pin = Optional(values, "--pin");
            string proxy = Optional(values, "--proxy");
            if (proxy.Length > 0) o.Proxy = HttpUri(proxy, "--proxy");

            if (o.Mode == HelperMode.Relay)
            {
                o.SessionId = Required(values, "--session");
                o.Admin = Optional(values, "--admin");
                o.Monitor = values.ContainsKey("--monitor") ? NonNegativeInt(values, "--monitor") : 0;
                string mode = Required(values, "--mode");
                if (mode != "control" && mode != "view") throw new ArgumentException("--mode must be control or view");
                o.Control = mode == "control";
            }
            else
            {
                o.RequestId = Required(values, "--request");
                if (values.ContainsKey("--max-width")) o.MaxWidth = PositiveInt(values, "--max-width");
            }
            return o;
        }

        private static readonly HashSet<string> Known = new HashSet<string>
        {
            "--server", "--pin", "--session", "--token", "--monitor", "--mode", "--admin", "--request", "--max-width",
            "--proxy", "--seconds",
        };

        private static string Required(Dictionary<string, string> v, string key)
        {
            string s;
            if (!v.TryGetValue(key, out s) || string.IsNullOrWhiteSpace(s)) throw new ArgumentException(key + " is required");
            return s;
        }

        private static string Optional(Dictionary<string, string> v, string key)
        {
            string s;
            return v.TryGetValue(key, out s) ? s ?? "" : "";
        }

        private static Uri HttpUri(string s, string key)
        {
            Uri u;
            if (!Uri.TryCreate(s, UriKind.Absolute, out u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
                throw new ArgumentException(key + " must be an absolute http(s) URL");
            return u;
        }

        private static int NonNegativeInt(Dictionary<string, string> v, string key)
        {
            int n;
            if (!int.TryParse(v[key], NumberStyles.None, CultureInfo.InvariantCulture, out n)) throw new ArgumentException(key + " must be a non-negative integer");
            return n;
        }

        private static int PositiveInt(Dictionary<string, string> v, string key)
        {
            int n = NonNegativeInt(v, key);
            if (n == 0) throw new ArgumentException(key + " must be positive");
            return n;
        }
    }
}
