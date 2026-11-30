// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Hashing;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Detail and summary rows as fbmdr's http reporter sends them for fbmcp-w (docs/plan.md 1.2 and 1.3).</summary>
internal static class Rows
{
    public static JsonObject Detail(string agent, string runId, string raw, string terminal = "T42", JsonObject? attrs = null,
        long line = 1, string cycleId = "", long? ts = 1796032800000000000, string? tamperedHash = null)
    {
        attrs ??= new JsonObject { ["level"] = "ERROR" };
        string? date = ts is null ? null : "2026-11-30";
        string? time = ts is null ? null : "10:00:00.000";
        var e = new RowEvent(attrs, date, "logs/app.log", "", line, raw, terminal, time, ts);
        return new JsonObject
        {
            ["instance"] = agent, ["cycle_id"] = cycleId, ["backup_dir"] = "/backup", ["workflow"] = "wf-rows",
            ["workflow_revision"] = 1, ["config_hash"] = "cfg123", ["run_id"] = runId, ["terminal"] = terminal,
            ["archive"] = "/data/in/a.zip", ["file"] = "logs/app.log", ["line"] = line, ["raw"] = raw,
            ["event_ts"] = ts, ["event_date"] = date, ["event_time"] = time, ["event_attrs"] = attrs.ToJsonString(),
            ["inner_archive"] = "", ["row_hash"] = tamperedHash ?? RowHashes.RowHash(e), ["row_simhash"] = RowHashes.SimHash(e),
            ["hash_version"] = 1, ["msg"] = raw,
        };
    }

    public static JsonObject Summary(string agent, string runId, string terminal, long matched, string cycleId = "") => new()
    {
        ["instance"] = agent, ["cycle_id"] = cycleId, ["backup_dir"] = "/backup", ["workflow"] = "wf-rows",
        ["workflow_revision"] = 1, ["config_hash"] = "cfg123", ["run_id"] = runId, ["terminal"] = terminal,
        ["matched"] = matched, ["first_ts"] = "2026-11-30T10:00:00Z", ["last_ts"] = "2026-11-30T11:00:00Z",
    };

    public static JsonObject Batch(long request, params JsonObject[] rows) =>
        new() { ["request"] = request, ["rows"] = new JsonArray(rows.Select(r => (JsonNode?)r).ToArray()) };
}
