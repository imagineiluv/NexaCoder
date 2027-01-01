using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using NexaCoder.Core.Files;

namespace NexaCoder.Core.Mcp
{
    public sealed record ScenarioValidation(int Plans, int Steps)
    {
        public int? DeviceConflictCount { get; init; }
        public string DeviceIssues { get; init; } = "";
        public override string ToString() => $"TestBench MCP • {Plans} plans, {Steps} visible steps validated • no execution"+
            (DeviceConflictCount>0 ? $" • 장치 충돌 {DeviceConflictCount}건\n"+DeviceIssues : "");

        internal static ScenarioValidation WithDevices(int plans,int steps,JsonObject report)
        {
            if (!report.ContainsKey("deviceConflictCount") && !report.ContainsKey("deviceConflicts"))
                return new ScenarioValidation(plans,steps);
            if (report["deviceConflictCount"] is not JsonValue value || !value.TryGetValue<int>(out var count) ||
                count<0 || report["deviceConflicts"] is not JsonArray items || items.Count!=Math.Min(count,12) ||
                items.Any(i=>i is not JsonValue entry || !entry.TryGetValue<string>(out var reason) || string.IsNullOrWhiteSpace(reason)))
                throw new InvalidDataException("Incomplete device conflict report.");
            return new ScenarioValidation(plans,steps) { DeviceConflictCount=count,
                DeviceIssues=string.Join("\n",items.Select(i=>(string)i!))+(count>12?$"\n외 {count-12}건":"") };
        }

        public static async Task<ScenarioValidation> CheckAsync(McpServerConnection server, string draft, CancellationToken token)
        {
            const string tool = "tb_validate_all";
            if (server.Name != BuiltInMcpRegistry.TestBench || server.Options.BuiltIn == null ||
                !server.Options.Enabled || server.Options.Url != null || server.State == McpServerState.Stopped)
                throw new InvalidOperationException("Connect the built-in local TestBench server.");
            if (Encoding.UTF8.GetByteCount(draft) > 4 * 1024 * 1024)
                throw new InvalidDataException("TestBench profile exceeds 4 MiB.");
            if (!server.IsConnected && !await server.ConnectAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException(server.Problem ?? "Could not connect to TestBench.");
            if (!server.AuthoringStatus.StartsWith("TestBench scenario v",StringComparison.Ordinal) ||
                !server.Tools.Any(t => t.Name == tool && t.ReadOnlyHint))
                throw new InvalidOperationException("TestBench scenario skill or read-only tb_validate_all is unavailable.");
            var result = await server.CallAsync(tool,new JsonObject { ["json"] = draft },token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.IsError || result.Text.Length > 65536 || JsonNode.Parse(result.Text) is not JsonObject report)
                throw new InvalidDataException("TestBench did not return a validation report.");
            if (report["valid"]?.GetValue<bool>() != true || report["workflowValid"]?.GetValue<bool>() != true)
            {
                var errors = report["problems"] as JsonArray;
                throw new InvalidDataException("TestBench validation failed. " +
                    (errors == null ? "" : string.Join("\n",errors.Take(10).Select(e => e?.ToString()))));
            }
            int plans = report["plans"]?.GetValue<int>() ?? 0;
            int steps = report["visibleSteps"]?.GetValue<int>() ?? -1;
            if (plans < 1 || steps < 0 || report["saved"]?.GetValue<bool>() != false ||
                report["executed"]?.GetValue<bool>() != false ||
                !string.Equals(BackupStore.HashBytes(Encoding.UTF8.GetBytes(draft)),
                    report["profileRevision"]?.GetValue<string>(),StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Incomplete validation or draft revision mismatch.");
            return WithDevices(plans,steps,report);
        }
    }
}
