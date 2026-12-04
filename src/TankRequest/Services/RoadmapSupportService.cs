namespace TankRequest.Services
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Text;
    using System.Threading;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    public sealed class RoadmapSupportConfig
    {
        public bool Enabled { get; set; }
        public string ApiUrl { get; set; } = "https://mrscheff.eu/api/roadmap/rewards";
        public string ApiToken { get; set; } = "";
        public string SeChannelId { get; set; } = "";
        public string SeJwt { get; set; } = "";
    }

    public sealed class RoadmapHttpResult
    {
        public int Status { get; set; }
        public JObject Body { get; set; } = new JObject();
        public bool Ok => Status >= 200 && Status < 300;
    }

    public sealed class RoadmapDelivery
    {
        public JObject Event { get; set; }
        public string Stage { get; set; }
        public string TipId { get; set; }
        public int HttpStatus { get; set; }
        // Existing journals without this field used EUR. New deliveries explicitly use USD 1:1.
        public string SeCurrency { get; set; } = "EUR";
        public DateTimeOffset? SendStartedAt { get; set; }
    }

    /// <summary>Imports confirmed roadmap supports into SE. Tokens come only from the existing SE Tip handler.</summary>
    public sealed class RoadmapSupportService
    {
        private static int _polling;
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        private readonly Func<string, string> _get;
        private readonly Action<string, string> _set;
        private readonly Action<string> _log;
        private readonly Func<string, string, string, JObject, RoadmapHttpResult> _request;
        private const string JournalKey = "tq.roadmap.deliveries";

        public RoadmapSupportService(Func<string, string> get, Action<string, string> set, Action<string> log,
            Func<string, string, string, JObject, RoadmapHttpResult> request = null)
        {
            _get = get; _set = set; _log = log; _request = request ?? Send;
        }

        public static RoadmapSupportConfig LoadConfig(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) path = Path.Combine(Path.GetDirectoryName(typeof(RoadmapSupportService).Assembly.Location), "roadmap-support.local.json");
            return File.Exists(path) ? JsonConvert.DeserializeObject<RoadmapSupportConfig>(File.ReadAllText(path)) ?? new RoadmapSupportConfig() : new RoadmapSupportConfig();
        }

        public void Poll(RoadmapSupportConfig cfg, bool seConnected)
            => Poll(cfg, () => seConnected);

        public void Poll(RoadmapSupportConfig cfg, Func<bool> seConnected)
        {
            if (!cfg.Enabled || !seConnected() || Interlocked.CompareExchange(ref _polling, 1, 0) != 0) return;
            try
            {
                if (!ValidConfig(cfg)) { _log("[Roadmap] Invalid config; no requests sent."); return; }
                var journal = JsonConvert.DeserializeObject<Dictionary<string, RoadmapDelivery>>(_get(JournalKey) ?? "") ?? new Dictionary<string, RoadmapDelivery>();
                // Recover receipts before claiming anything new. Never repeat an SE POST after an ambiguous result.
                foreach (var pair in journal.ToArray())
                {
                    Recover(cfg, pair.Value);
                    if (Acknowledge(cfg, pair.Value)) { journal.Remove(pair.Key); Save(journal); }
                }
                if (journal.Count > 0) return; // Receipt/reconciliation outage: apply backpressure.
                string worker = _get("tq.roadmap.worker");
                if (string.IsNullOrEmpty(worker)) { worker = Guid.NewGuid().ToString("N"); _set("tq.roadmap.worker", worker); }
                for (int i = 0; i < 5; i++)
                {
                    if (!seConnected()) return;
                    var claim = Backend(cfg, new JObject { ["action"] = "claim", ["worker"] = worker });
                    if (!claim.Ok) { _log("[Roadmap] Claim unavailable (HTTP " + claim.Status + ")."); return; }
                    var ev = claim.Body["event"] as JObject;
                    if (ev == null) return;
                    if (!ValidEvent(ev)) { _log("[Roadmap] Invalid event; not sent to SE."); return; }
                    string id = (string)ev["id"];
                    var delivery = new RoadmapDelivery { Event = ev, Stage = "preparing", SeCurrency = "USD" };
                    journal[id] = delivery; Save(journal);
                    var begin = Backend(cfg, Receipt(delivery, "begin"));
                    if (!begin.Ok) { journal.Remove(id); Save(journal); _log("[Roadmap] Begin not confirmed; SE POST not attempted (HTTP " + begin.Status + ")."); return; }
                    var refreshed = begin.Body["event"] as JObject;
                    if (refreshed != null) refreshed["claim_token"] = ev["claim_token"].DeepClone();
                    if (refreshed == null || !ValidEvent(refreshed)) { delivery.Stage = "uncertain"; Save(journal); return; }
                    delivery.Event = refreshed;
                    if (!string.IsNullOrWhiteSpace((string)refreshed["alert_message"]))
                        delivery.SendStartedAt = DateTimeOffset.UtcNow;
                    delivery.Stage = "sending"; Save(journal); // Durable marker before the irreversible SE request.
                    var payload = new JObject {
                        ["user"] = new JObject { ["userId"] = refreshed["twitch_user_id"].DeepClone(), ["username"] = refreshed["twitch_login"].DeepClone(), ["email"] = "roadmap-import@example.com" },
                        ["provider"] = refreshed["provider"].DeepClone(), ["message"] = AlertMessage(refreshed),
                        // Reward policy, not FX conversion: 1 EUR support = 1 USD for SE rewards.
                        ["amount"] = (decimal)refreshed["amount_minor"] / 100m, ["currency"] = delivery.SeCurrency, ["imported"] = true,
                    };
                    RoadmapHttpResult imported;
                    try { imported = _request("POST", SeUrl(cfg, ""), cfg.SeJwt, payload); }
                    catch { imported = new RoadmapHttpResult { Status = 0 }; }
                    string tipId = (string)imported.Body["_id"];
                    if (imported.Ok && IsTipId(tipId) && (string)imported.Body["status"] == "success")
                    { delivery.Stage = "complete"; delivery.TipId = tipId; }
                    else if (new[] { 400, 401, 403, 404, 422, 429 }.Contains(imported.Status))
                    { delivery.Stage = "failed"; delivery.HttpStatus = imported.Status; }
                    else delivery.Stage = "uncertain";
                    Save(journal);
                    if (delivery.Stage == "uncertain") Recover(cfg, delivery);
                    Save(journal);
                    if (!Acknowledge(cfg, delivery)) return;
                    journal.Remove(id); Save(journal);
                    _log("[Roadmap] Support " + id + ": " + delivery.Stage + (delivery.TipId == null ? "" : " (SE " + delivery.TipId + ")"));
                    if (delivery.Stage != "complete") return;
                }
            }
            catch { _log("[Roadmap] Poll failed; local journal retained, no blind retry."); }
            finally { Interlocked.Exchange(ref _polling, 0); }
        }

        private void Recover(RoadmapSupportConfig cfg, RoadmapDelivery d)
        {
            if (d.Stage == "complete" || d.Stage == "failed") return;
            if (d.SendStartedAt.HasValue)
            {
                var started = d.SendStartedAt.Value;
                var name = (string)d.Event["twitch_login"];
                var query = "?limit=100&offset=0&sort=-createdAt&username=" + Uri.EscapeDataString(name) +
                    "&after=" + started.AddMinutes(-2).ToUnixTimeMilliseconds() +
                    "&before=" + started.AddMinutes(2).ToUnixTimeMilliseconds();
                var lookup = _request("GET", SeUrl(cfg, query), cfg.SeJwt, null);
                var candidates = (lookup.Body["docs"] as JArray ?? new JArray()).OfType<JObject>()
                    .Where(t => IsTipId((string)t["_id"]) && (string)t["status"] == "success" &&
                        (string)t["provider"] == (string)d.Event["provider"] &&
                        string.Equals((string)t["donation"]?["user"]?["username"], name, StringComparison.OrdinalIgnoreCase) &&
                        (string)t["donation"]?["message"] == AlertMessage(d.Event) &&
                        (string)t["donation"]?["currency"] == d.SeCurrency &&
                        (decimal?)t["donation"]?["amount"] == (decimal)d.Event["amount_minor"] / 100m &&
                        DateTimeOffset.TryParse((string)t["createdAt"], out var created) &&
                        created >= started.AddMinutes(-2) && created <= started.AddMinutes(2))
                    .Select(t => (string)t["_id"]).ToArray();
                _log("[Roadmap] Manual reconciliation for " + (string)d.Event["id"] +
                    ": SE lookup HTTP " + lookup.Status + "; candidate tip IDs: " + string.Join(", ", candidates));
                d.Stage = "uncertain";
                return;
            }
            // Exact unique message, scoped donor; do not infer absence from a bounded list.
            var result = _request("GET", SeUrl(cfg, "?limit=100&offset=0&sort=-createdAt&username=" + Uri.EscapeDataString((string)d.Event["twitch_login"]) + "&message=" + Uri.EscapeDataString((string)d.Event["message"])), cfg.SeJwt, null);
            if (!result.Ok) throw new InvalidOperationException("SE reconciliation unavailable");
            var matches = (result.Body["docs"] as JArray ?? new JArray()).OfType<JObject>()
                .Where(t => (string)t["donation"]?["message"] == (string)d.Event["message"] &&
                    (string)t["donation"]?["user"]?["username"] == (string)d.Event["twitch_login"] &&
                    (string)t["donation"]?["currency"] == d.SeCurrency && (decimal?)t["donation"]?["amount"] == (decimal)d.Event["amount_minor"] / 100m &&
                    (string)t["status"] == "success" && IsTipId((string)t["_id"])).ToArray();
            if (matches.Length == 1) { d.TipId = (string)matches[0]["_id"]; d.Stage = "complete"; }
            else d.Stage = "uncertain"; // Operator checks absent/ambiguous imports; never automatic resend.
        }

        private bool Acknowledge(RoadmapSupportConfig cfg, RoadmapDelivery d)
        {
            var result = Backend(cfg, Receipt(d, d.Stage));
            return result.Ok;
        }
        private JObject Receipt(RoadmapDelivery d, string action) => new JObject {
            ["action"] = action, ["id"] = d.Event["id"].DeepClone(), ["claim_token"] = d.Event["claim_token"].DeepClone(),
            ["tip_id"] = d.TipId, ["http_status"] = d.HttpStatus,
        };
        private RoadmapHttpResult Backend(RoadmapSupportConfig cfg, JObject body) => _request("POST", cfg.ApiUrl, cfg.ApiToken, body);
        private static string SeUrl(RoadmapSupportConfig cfg, string suffix) => "https://api.streamelements.com/kappa/v2/tips/" + cfg.SeChannelId + suffix;
        private void Save(Dictionary<string, RoadmapDelivery> journal) => _set(JournalKey, JsonConvert.SerializeObject(journal));
        private static bool IsTipId(string value) => value != null && System.Text.RegularExpressions.Regex.IsMatch(value, "^[a-f0-9]{24}$");
        private static string AlertMessage(JObject ev) => (string)ev["alert_message"] ?? (string)ev["message"];
        private static bool ValidConfig(RoadmapSupportConfig cfg) => Uri.TryCreate(cfg.ApiUrl, UriKind.Absolute, out var url) && url.Scheme == "https" &&
            string.IsNullOrEmpty(url.UserInfo) && string.IsNullOrEmpty(url.Query) && string.IsNullOrEmpty(url.Fragment) &&
            cfg.ApiToken.Length >= 32 && IsTipId(cfg.SeChannelId) && !string.IsNullOrWhiteSpace(cfg.SeJwt);
        private static bool ValidEvent(JObject ev) => Guid.TryParse((string)ev["id"], out _) && Guid.TryParse((string)ev["claim_token"], out _) &&
            System.Text.RegularExpressions.Regex.IsMatch((string)ev["twitch_login"] ?? "", "^[a-z0-9_]{1,25}$") &&
            System.Text.RegularExpressions.Regex.IsMatch((string)ev["twitch_user_id"] ?? "", "^[0-9]+$") &&
            (string)ev["currency"] == "EUR" && (long?)ev["amount_minor"] > 0 && (long?)ev["amount_minor"] <= 99999999 &&
            (string)ev["message"] == "ROADMAP:" + (string)ev["id"] && (string)ev["provider"] == "mrscheff-roadmap";
        private static RoadmapHttpResult Send(string method, string url, string token, JObject body)
        {
            using (var request = new HttpRequestMessage(new HttpMethod(method), url))
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                if (body != null) request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                using (var response = Client.SendAsync(request).GetAwaiter().GetResult())
                {
                    string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    JObject parsed;
                    try { parsed = JObject.Parse(text); } catch { parsed = new JObject(); }
                    return new RoadmapHttpResult { Status = (int)response.StatusCode, Body = parsed };
                }
            }
        }
    }
}
