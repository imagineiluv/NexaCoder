using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NexaSwarmer.Core;

namespace NexaSwarmer.Server
{
    internal sealed class Api : IDisposable
    {
        readonly HttpListener listener = new HttpListener();
        readonly JobStore store;
        readonly Coordinator coordinator;
        readonly string token;
        public Api(int port, string token, JobStore store, Coordinator coordinator)
        {
            if (port < 1024 || port > 65535 || token.Length < 40) throw new ArgumentException("Invalid loopback port or token.");
            this.token = "Bearer " + token; this.store = store; this.coordinator = coordinator;
            listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
        }
        public void Start() => listener.Start();
        public async Task LoopAsync(CancellationToken stop)
        {
            using var reg = stop.Register(() => listener.Stop());
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (HttpListenerException) when (stop.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (stop.IsCancellationRequested) { break; }
                await Handle(context);
            }
        }
        static bool Equal(string? a, string b)
        {
            if (a == null || a.Length != b.Length) return false;
            int d = 0; for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i]; return d == 0;
        }
        async Task Handle(HttpListenerContext c)
        {
            try
            {
                if (!IPAddress.IsLoopback(c.Request.RemoteEndPoint.Address) || !Equal(c.Request.Headers["Authorization"], token))
                { await Reply(c, 401, new { error = "Unauthorized." }); return; }
                if (c.Request.Headers["Origin"] != null)
                { await Reply(c, 403, new { error = "Browser origin is disabled in local preview." }); return; }
                var path = c.Request.Url!.AbsolutePath;
                var method = c.Request.HttpMethod;
                if (method == "GET" && path == "/api/v1/health") { await Reply(c, 200, new { version = 1, scope = "local", running = true }); return; }
                if (method == "GET" && path == "/api/v1/projects") { await Reply(c, 200, coordinator.Projects); return; }
                if (method == "GET" && path == "/api/v1/config") { await Reply(c, 200, coordinator.Config()); return; }
                if (method == "PUT" && path == "/api/v1/config") { await Reply(c, 200, coordinator.UpdateConfig(await Body<ConfigSnapshot>(c))); return; }
                if (method == "POST" && path == "/api/v1/model-probe") { await Reply(c, 200, await coordinator.ProbeModel(await Body<ModelProbeRequest>(c))); return; }
                if (method == "GET" && (path == "/api/v1/performance/summary" || path == "/api/v1/performance/runs"))
                {
                    var query = ReadPerformanceQuery(c.Request.QueryString);
                    if(path.EndsWith("/summary",StringComparison.Ordinal)) await Reply(c,200,store.PerformanceSummary(query));
                    else await Reply(c,200,store.PerformanceRuns(query));
                    return;
                }
                if (method == "GET" && path == "/api/v1/jobs/page")
                {
                    var q = c.Request.QueryString;
                    int offset = 0, limit = 50;
                    if ((q["offset"] != null && !int.TryParse(q["offset"], out offset)) ||
                        (q["limit"] != null && !int.TryParse(q["limit"], out limit))) throw new ArgumentException("Invalid page.");
                    Stage? stage = null;
                    if (q["stage"] != null)
                    {
                        if (!Enum.TryParse<Stage>(q["stage"], true, out var parsed)) throw new ArgumentException("Invalid stage.");
                        stage = parsed;
                    }
                    bool compact=false;
                    if(q["compact"]!=null && !bool.TryParse(q["compact"],out compact)) throw new ArgumentException("Invalid compact mode.");
                    await Reply(c, 200, store.ListPage(offset, limit, q["projectId"], stage, q["search"],q["status"],q["boardSearch"],compact)); return;
                }

                if (method == "GET" && path == "/api/v1/jobs") { await Reply(c, 200, store.List()); return; }
                if (method == "POST" && path == "/api/v1/jobs") { await Reply(c, 201, coordinator.Create(await Body<CreateJobRequest>(c))); return; }
                if (path=="/api/v1/workflows/proposals" && method=="POST")
                {
                    var body=await WorkflowBody<WorkflowProposalRequest>(c,new[]{"name","goal","plannerProjectId","allowedProjectIds","expectedConfigRevision"},"timeoutSeconds");
                    await Reply(c,202,coordinator.GenerateProposal(body));return;
                }
                if (path == "/api/v1/templates" && method == "GET") { await Reply(c, 200, coordinator.Templates()); return; }
                if (path == "/api/v1/templates" && method == "POST")
                {
                    var body = await WorkflowBody<SaveWorkflowTemplateRequest>(c, new[] { "name", "nodes" }, "templateId", "expectedRevision", "provenance", "expectedConfigRevision");
                    if (body.TemplateId == null ? body.ExpectedRevision.HasValue : !CanonicalId(body.TemplateId) || !body.ExpectedRevision.HasValue || body.ExpectedRevision.Value < 1)
                        throw new ArgumentException("Template revision is required for update.");
                    await Reply(c, 201, coordinator.SaveTemplate(body)); return;
                }
                if (path == "/api/v1/templates/run" && method == "POST")
                {
                    var body = await WorkflowBody<RunWorkflowTemplateRequest>(c, new[] { "templateId", "revision", "requestId", "confirmed" });
                    if (!CanonicalId(body.TemplateId) || body.Revision < 1 || !CanonicalId(body.RequestId) || !body.Confirmed)
                        throw new ArgumentException("Exact template revision, request ID and confirmation are required.");
                    await Reply(c, 201, coordinator.RunTemplate(body)); return;
                }
                if (path == "/api/v1/schedules" && method == "GET") { await Reply(c, 200, coordinator.Schedules()); return; }
                if (path == "/api/v1/schedules" && method == "POST")
                {
                    var body = await WorkflowBody<CreateWorkflowScheduleRequest>(c, new[] { "templateId", "revision", "startUtc", "intervalMinutes", "maxOccurrences", "graceMinutes", "confirmed" });
                    if (!CanonicalId(body.TemplateId) || body.Revision < 1 || body.StartUtc == default)
                        throw new ArgumentException("Exact template revision and UTC start are required.");
                    await Reply(c, 201, coordinator.CreateSchedule(body)); return;
                }
                if (path == "/api/v1/occurrences" && method == "GET") { await Reply(c, 200, coordinator.Occurrences()); return; }

                var segments = path.Split('/');
                if (segments.Length>=6&&segments[1]=="api"&&segments[2]=="v1"&&segments[3]=="workflows"&&segments[4]=="proposals")
                {
                    if(!CanonicalId(segments[5]))throw new ArgumentException("Invalid proposal id.");
                    if(segments.Length==6&&method=="GET"){await Reply(c,200,coordinator.Proposal(segments[5]));return;}
                    if(segments.Length==7&&segments[6]=="cancel"&&method=="POST"){await Reply(c,200,coordinator.CancelProposal(segments[5]));return;}
                }
                if (method == "POST" && segments.Length == 6 && segments[1] == "api" && segments[2] == "v1" && segments[3] == "schedules" && segments[5] == "enabled")
                {
                    if (!CanonicalId(segments[4])) throw new ArgumentException("Invalid schedule identifier.");
                    var body = await WorkflowBody<SetWorkflowScheduleEnabledRequest>(c, new[] { "expectedVersion", "enabled", "confirmed" });
                    if (body.ExpectedVersion < 1) throw new ArgumentException("Exact schedule version required.");
                    await Reply(c, 200, coordinator.SetScheduleEnabled(segments[4], body)); return;
                }
                if (method == "GET" && segments.Length == 5 && segments[1] == "api" && segments[2] == "v1" && segments[3] == "occurrences")
                {
                    if (!OccurrenceId(segments[4])) throw new ArgumentException("Invalid occurrence identifier.");
                    await Reply(c, 200, coordinator.Occurrence(segments[4])); return;
                }

                if (segments.Length == 6 && segments[1] == "api" && segments[2] == "v1" && segments[3] == "jobs" && segments[5] == "progress" && method == "GET")
                { var progress = coordinator.Progress(segments[4]); if (progress == null) await Reply(c, 404, new { error = "No current progress." }); else await Reply(c, 200, progress); return; }
                if (segments.Length == 6 && segments[1] == "api" && segments[2] == "v1" && segments[3] == "jobs" && method == "POST")
                {
                    string id = segments[4];
                    if (segments[5] == "cancel")
                    {
                        // Interrupted execution is not re-enabled by an HTTP button: operator must inspect.
                        if (store.Get(id).Stage == Stage.Interrupted) throw new InvalidOperationException("Inspect interrupted worker and any child processes before recovery.");
                        await Reply(c, 200, store.Cancel(id)); return;
                    }
                    if (segments[5] == "retire") { var body = await Body<RetireJobRequest>(c); await Reply(c, 200, coordinator.RetireInterrupted(id, body.Acknowledged)); return; }
                    if (segments[5] == "prepare-release") { var body = await Body<PrepareReleaseRequest>(c); await Reply(c, 201, coordinator.PrepareRelease(id, body)); return; }
                    if (segments[5] == "approve") { var body = await Body<ApproveJobRequest>(c); await Reply(c, 200, coordinator.Approve(id, body.CandidateSha)); return; }
                }
                await Reply(c, 404, new { error = "Endpoint not found." });
            }
            catch (Exception e) when (e is ArgumentException || e is JsonException || e is IOException)
            { await SafeReply(c, 400, "Invalid request or local state."); }
            catch (System.Collections.Generic.KeyNotFoundException) { await SafeReply(c, 404, "Job not found."); }
            catch (InvalidOperationException) { await SafeReply(c, 409, "Operation not allowed in this state."); }
            catch (Exception) { await SafeReply(c, 500, "Server error; inspect local service."); }
            finally { try { c.Response.Close(); } catch (ObjectDisposedException) { } }
        }
        static PerformanceQuery ReadPerformanceQuery(System.Collections.Specialized.NameValueCollection q)
        {
            DateTimeOffset? Date(string key)
            {
                var raw=q[key]; if(raw==null)return null;
                if(raw.Length>40 || !DateTimeOffset.TryParse(raw,System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal,out var value))throw new ArgumentException("Invalid UTC date.");
                return value.ToUniversalTime();
            }
            int Int(string key,int fallback)
            {
                var raw=q[key];if(raw==null)return fallback;
                if(!int.TryParse(raw,out var value))throw new ArgumentException("Invalid page.");
                return value;
            }
            T? EnumValue<T>(string key) where T:struct
            {
                var raw=q[key];if(raw==null)return null;
                if(!Enum.TryParse<T>(raw,true,out var value)||!Enum.IsDefined(typeof(T),value))throw new ArgumentException("Invalid filter.");
                return value;
            }
            if(q.Count>8 || q.AllKeys.Any(k=>k==null || !new[] {"fromUtc","toUtc","projectId","role","model","provenance","offset","limit"}.Contains(k,StringComparer.OrdinalIgnoreCase) || q.GetValues(k)!.Length!=1))
                throw new ArgumentException("Invalid query parameter.");
            return new PerformanceQuery { FromUtc=Date("fromUtc"),ToUtc=Date("toUtc"),ProjectId=q["projectId"],Role=EnumValue<Stage>("role"),
                Model=q["model"],Provenance=EnumValue<RunProvenance>("provenance"),Offset=Int("offset",0),Limit=Int("limit",50) };
        }
        static bool CanonicalId(string? value) => Guid.TryParseExact(value, "N", out var id) && value == id.ToString("N");

        static bool OccurrenceId(string value)
        {
            if (value.Length == 33 && value[0] == 'm') return CanonicalId(value.Substring(1));
            if (value.Length < 35 || value.Length > 36 || value[0] != 's' || value[33] != '-' || !CanonicalId(value.Substring(1,32)))
                return false;
            string suffix = value.Substring(34);
            return int.TryParse(suffix, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int sequence)
                && sequence >= 0 && sequence < 100 && suffix == sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // Workflow mutations require explicit field presence. Default false must not silently pause a schedule
        // if "enabled" was misspelled or omitted. Reject duplicate JSON members, including nested definitions.
        static async Task<T> WorkflowBody<T>(HttpListenerContext c, string[] required, params string[] optional) where T : class
        {
            using var payload = await ReadBody(c);
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("JSON object required.");
            ValidateUniqueMembers(root);
            var allowed = new System.Collections.Generic.HashSet<string>(required, StringComparer.OrdinalIgnoreCase);
            allowed.UnionWith(optional);
            var present = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var member in root.EnumerateObject())
            {
                if (!allowed.Contains(member.Name)) throw new ArgumentException("Unknown workflow request property.");
                present.Add(member.Name);
            }
            foreach (var name in required)
                if (!present.Contains(name)) throw new ArgumentException("Missing workflow request property.");
            payload.Position = 0;
            return JsonSerializer.Deserialize<T>(payload, JobStore.Json) ?? throw new ArgumentException("JSON body required.");
        }

        static void ValidateUniqueMembers(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var member in element.EnumerateObject())
                {
                    if (!names.Add(member.Name)) throw new ArgumentException("Duplicate JSON property.");
                    ValidateUniqueMembers(member.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) ValidateUniqueMembers(item);
        }

        static async Task<T> Body<T>(HttpListenerContext c) where T : class
        {
            using var body = await ReadBody(c);
            return JsonSerializer.Deserialize<T>(body, JobStore.Json) ?? throw new ArgumentException("JSON body required.");
        }

        static async Task<MemoryStream> ReadBody(HttpListenerContext c)
        {
            if (c.Request.ContentLength64 < 0 || c.Request.ContentLength64 > 65536 || !(c.Request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Bounded JSON body required.");
            var body = new MemoryStream();
            try
            {
                var buf = new byte[4096]; int n;
                while ((n = await c.Request.InputStream.ReadAsync(buf, 0, buf.Length)) > 0)
                { if (body.Length + n > 65536) throw new IOException("Body too large."); body.Write(buf, 0, n); }
                body.Position = 0;
                return body;
            }
            catch { body.Dispose(); throw; }
        }

        static async Task Reply(HttpListenerContext c, int status, object data)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, JobStore.Json));
            c.Response.StatusCode = status; c.Response.ContentType = "application/json; charset=utf-8"; c.Response.ContentLength64 = bytes.Length;
            c.Response.Headers["Cache-Control"] = "no-store";
            await c.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        }
        static async Task SafeReply(HttpListenerContext c, int code, string message)
        { try { await Reply(c, code, new { error = message }); } catch (Exception) { } }
        public void Dispose() { listener.Close(); }
    }
}

