using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TankRequest;
using TankRequest.Models;
using TankRequest.Services;

const string Id = "554d2f03-1ce8-40de-b268-f4a0a011f574";
const string Claim = "28a55a37-dbb2-4b23-b963-ceb74fba3ae4";
const string Tip = "6acbc78cc256a9a98ec6d91a";
var cfg = new RoadmapSupportConfig { Enabled = true, ApiUrl = "https://example.com/api/roadmap/rewards", ApiToken = new string('x', 40), SeChannelId = new string('a', 24), SeJwt = "test-only" };
JObject Event() => new JObject { ["id"] = Id, ["claim_token"] = Claim, ["twitch_login"] = "mrscheff", ["twitch_user_id"] = "47167396", ["amount_minor"] = 500, ["currency"] = "EUR", ["message"] = "ROADMAP:" + Id, ["alert_message"] = "Roadmap közösségi platform", ["provider"] = "mrscheff-roadmap" };
void Assert(bool ok, string msg) { if (!ok) throw new Exception(msg); }

// ACK outage followed by restart: only the receipt is retried, not the import.
{
    var globals = new Dictionary<string, string>(); int posts = 0, claims = 0, acks = 0;
    var calls = new List<string>();
    RoadmapHttpResult Request(string method, string url, string token, JObject body)
    {
        if (url.Contains("streamelements"))
        {
            Assert(method == "POST", "Successful import must not need reconciliation"); posts++;
            Assert((string)body["message"] == (string)Event()["alert_message"], "Use the website's alert message");
            Assert((decimal)body["amount"] == 5m && (string)body["currency"] == "USD" && (bool)body["imported"], "5 EUR must import as 5 USD, without FX conversion");
            Assert(globals["tq.roadmap.deliveries"].Contains("sending"), "Journal must precede SE POST");
            return new RoadmapHttpResult { Status = 200, Body = new JObject { ["_id"] = Tip, ["status"] = "success" } };
        }
        string action = (string)body["action"]; calls.Add(action);
        if (action == "claim") return new RoadmapHttpResult { Status = 200, Body = new JObject { ["event"] = claims++ == 0 ? Event() : null } };
        if (action == "begin") { var ev = Event(); ev.Remove("claim_token"); return new RoadmapHttpResult { Status = 200, Body = new JObject { ["event"] = ev } }; }
        Assert(action == "complete" && (string)body["tip_id"] == Tip, "Receipt wrong");
        return new RoadmapHttpResult { Status = ++acks == 1 ? 503 : 200 };
    }
    RoadmapSupportService Service() => new RoadmapSupportService(k => globals.GetValueOrDefault(k), (k,v) => globals[k] = v, _ => {}, Request);
    Service().Poll(cfg, false); Assert(claims == 0, "Disconnected bot must not claim");
    Service().Poll(cfg, true); Assert(posts == 1 && globals["tq.roadmap.deliveries"].Contains(Tip), "Receipt not preserved");
    Service().Poll(cfg, true); Assert(posts == 1 && acks == 2, "Restart duplicated SE import");
    Assert(calls.IndexOf("begin") < calls.IndexOf("complete"), "Begin order wrong");
}

// Ambiguous POST: list candidates for manual reconciliation and never resend.
foreach (bool found in new[] { true, false })
{
    var globals = new Dictionary<string, string>(); int posts = 0, claims = 0; string ack = "";
    var service = new RoadmapSupportService(k => globals.GetValueOrDefault(k), (k,v) => globals[k] = v, _ => {}, (method,url,token,body) => {
        if (url.Contains("streamelements"))
        {
            if (method == "POST") { posts++; throw new TimeoutException(); }
            var docs = new JArray();
            Assert(url.Contains("&after=") && url.Contains("&before="), "Search must use the send time window");
            if (found) docs.Add(new JObject { ["_id"] = Tip, ["status"] = "success", ["provider"] = "mrscheff-roadmap", ["createdAt"] = DateTimeOffset.UtcNow.ToString("O"), ["donation"] = new JObject { ["message"] = Event()["alert_message"], ["currency"] = "USD", ["amount"] = 5, ["user"] = new JObject { ["username"] = "mrscheff" } } });
            return new RoadmapHttpResult { Status = 200, Body = new JObject { ["docs"] = docs } };
        }
        if ((string)body["action"] == "claim") return new RoadmapHttpResult { Status = 200, Body = new JObject { ["event"] = claims++ == 0 ? Event() : null } };
        if ((string)body["action"] == "begin") return new RoadmapHttpResult { Status = 200, Body = new JObject { ["event"] = Event() } };
        ack = (string)body["action"]; return new RoadmapHttpResult { Status = 200 };
    });
    service.Poll(cfg, true); service.Poll(cfg, true);
    Assert(posts == 1 && ack == "uncertain", "Ambiguous import was repeated or misclassified");
}

// Actual existing Tip handler, including a persisted ledger reload: credit only once.
{
    var cph = new MockCPH();
    var tipArgs = new Dictionary<string, object> { ["tipAmount"] = "3", ["tipCurrency"] = "EUR", ["tipUsername"] = "mrscheff", ["tipId"] = Tip };
    new TankRequestController(cph, tipArgs).Execute();
    new TankRequestController(cph, tipArgs).Execute();
    var state = JsonConvert.DeserializeObject<LedgerState>(cph.GetGlobalVar<string>("tq.state", true));
    Assert(state.users["se_mrscheff"].buckets.Sum(b => b.amount) == 1, "Duplicate Tip credited twice");
    Assert(cph.ChatMessages.Count == 1, "Duplicate Tip announced twice");
}
Console.WriteLine("Roadmap tests passed: disconnect gate, receipt retry, ambiguous reconciliation, no blind resend, Tip deduplication.");
