// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;

namespace FakeFbmcpW;

/// <summary>
/// Acts like <c>fbmcp version</c> and <c>fbmcp sandbox</c>. The workflow id picks what it does: <c>sleep</c> never ends,
/// <c>license</c> exits 4, <c>crash</c> fails with a message, <c>flood</c> writes too much output, <c>disk</c> fills its folder, anything else returns a result
/// that tells the test what the child saw (its folder, its input and its environment).
/// </summary>
internal static class Entry
{
    public static int Main(string[] args)
    {
        if (args is ["version", ..])
        {
            Console.WriteLine("fbmcp-w 0.0.0-fake");
            return 0;
        }
        if (args is not ["sandbox", ..])
        {
            Console.Error.WriteLine("error: unknown command");
            return 2;
        }
        string dir = Arg(args, "--dir")!;
        string input = Arg(args, "--input")!;
        JsonObject request = (JsonObject)JsonNode.Parse(Console.In.ReadToEnd())!;
        string id = request["workflow"]?["id"]?.GetValue<string>() ?? "";
        switch (id)
        {
            case "sleep":
                Thread.Sleep(TimeSpan.FromMinutes(5));
                return 0;
            case "license":
                Console.Error.WriteLine("error: license missing");
                return 4;
            case "crash":
                Console.Error.WriteLine("error: something broke");
                return 2;
            case "disk":
                // Keeps writing rows, like a match-all filter on an archive that expands a lot.
                Directory.CreateDirectory(Path.Combine(dir, "out"));
                using (var f = File.Create(Path.Combine(dir, "out", "rows.ndjson")))
                {
                    byte[] block = new byte[1024 * 1024];
                    for (int i = 0; i < 4096; i++)
                    {
                        f.Write(block);
                        f.Flush();
                        Thread.Sleep(5);
                    }
                }
                return 0;
            case "flood":
                Console.Write(new string('x', 4 * 1024 * 1024));
                return 0;
        }
        string path = Path.Combine(dir, "input", input);
        string[] lines = File.ReadAllLines(path);
        var warnings = new JsonArray();
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            if (((string)e.Key).StartsWith("FBMCPC_SANDBOX_TEST_", StringComparison.Ordinal)) warnings.Add("env:" + e.Key);
        }
        warnings.Add("config:" + (Arg(args, "--config") is { } c ? Path.GetFileName(c) : ""));
        warnings.Add("maxDetail:" + Arg(args, "--max-detail"));
        warnings.Add("maxRecords:" + Arg(args, "--max-records"));
        var result = new JsonObject
        {
            ["status"] = "ok",
            ["configHash"] = "sha256:fake",
            ["run"] = new JsonObject
            {
                ["status"] = "ok",
                ["warnings"] = warnings,
                ["files"] = new JsonArray(new JsonObject
                {
                    ["innerArchive"] = "",
                    ["path"] = input,
                    ["size"] = new FileInfo(path).Length,
                    ["extractStatus"] = "ok",
                    ["recordsSeen"] = lines.Length,
                }),
                ["terminals"] = new JsonArray(new JsonObject
                {
                    ["archive"] = input,
                    ["terminal"] = request["machineName"]?.GetValue<string>() ?? "T-" + input,
                    ["source"] = request["machineName"] is null ? "archiveName" : "machineName",
                }),
            },
            ["lines"] = new JsonObject
            {
                ["total"] = lines.Length,
                ["matched"] = lines.Length,
                ["lines"] = new JsonArray(lines.Select((l, i) => (JsonNode)new JsonObject
                {
                    ["file"] = input,
                    ["line"] = i + 1,
                    ["text"] = l,
                    ["verdict"] = "matched",
                    ["ruleSteps"] = new JsonArray(),
                }).ToArray()),
            },
            ["rows"] = new JsonArray(new JsonObject { ["terminal"] = "T", ["value"] = 1 }),
            ["rowsTotal"] = 1,
        };
        Console.Write(result.ToJsonString());
        return 0;
    }

    private static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
