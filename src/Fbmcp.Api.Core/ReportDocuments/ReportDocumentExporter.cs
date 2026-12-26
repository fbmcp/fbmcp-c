// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Text;

namespace Fbmcp.Api.Core.ReportDocuments;

/// <summary>
/// Server-side renderer for report documents so headless consumers, MCP tools, and notification channels can
/// read or deliver reports without a browser.
/// </summary>
internal static class ReportDocumentExporter
{
    public static string ToMarkdown(ReportDocumentModel doc)
    {
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(doc.Title);
        sb.AppendLine();

        List<string> meta = [];
        if (doc.From is { } from && doc.To is { } to)
        {
            meta.Add(string.Create(CultureInfo.InvariantCulture, $"Period: {from:yyyy-MM-dd} to {to:yyyy-MM-dd} (UTC)"));
        }
        else if (!string.IsNullOrWhiteSpace(doc.Range))
        {
            meta.Add($"Range: {doc.Range}");
        }
        meta.Add($"Status: {doc.Status}");
        if (doc.Automatic is { } auto)
        {
            meta.Add($"Automatic ({auto.Workspace} · {auto.Cadence})");
        }
        sb.Append('_').Append(string.Join(" · ", meta)).AppendLine("_");
        sb.AppendLine();

        foreach (ReportBlock b in doc.Blocks)
        {
            switch (b.Type)
            {
                case "heading":
                    int lvl = Math.Clamp(b.Level ?? 2, 1, 3);
                    sb.Append(new string('#', Math.Min(lvl + 1, 4))).Append(' ').AppendLine(b.Text ?? b.Title ?? "");
                    sb.AppendLine();
                    break;

                case "text":
                    if (!string.IsNullOrWhiteSpace(b.Title))
                    {
                        sb.Append("### ").AppendLine(b.Title);
                        sb.AppendLine();
                    }
                    if (!string.IsNullOrWhiteSpace(b.Text))
                    {
                        sb.AppendLine(b.Text.Trim());
                        sb.AppendLine();
                    }
                    break;

                case "kpis":
                    if (!string.IsNullOrWhiteSpace(b.Title))
                    {
                        sb.Append("### ").AppendLine(b.Title);
                        sb.AppendLine();
                    }
                    if (b.Kpis is { Count: > 0 } kpis)
                    {
                        sb.AppendLine("| Metric | Value | Note |");
                        sb.AppendLine("| --- | --- | --- |");
                        foreach (ReportKpi k in kpis)
                        {
                            sb.Append("| ").Append(EscapeMdCell(k.Label))
                              .Append(" | ").Append(EscapeMdCell(k.Value))
                              .Append(" | ").Append(EscapeMdCell(k.Note ?? ""))
                              .AppendLine(" |");
                        }
                        sb.AppendLine();
                    }
                    break;

                case "table":
                    if (!string.IsNullOrWhiteSpace(b.Title))
                    {
                        sb.Append("### ").AppendLine(b.Title);
                        sb.AppendLine();
                    }
                    if (b.Columns is { Count: > 0 } cols)
                    {
                        sb.Append("| ").Append(string.Join(" | ", cols.Select(EscapeMdCell))).AppendLine(" |");
                        sb.Append("| ").Append(string.Join(" | ", cols.Select(_ => "---"))).AppendLine(" |");
                        foreach (IReadOnlyList<string> row in b.Rows ?? [])
                        {
                            sb.Append("| ").Append(string.Join(" | ", row.Select(EscapeMdCell))).AppendLine(" |");
                        }
                        sb.AppendLine();
                    }
                    break;

                case "chart":
                    string chartTitle = b.Title ?? "Chart";
                    sb.Append("### ").AppendLine(chartTitle);
                    if (!string.IsNullOrWhiteSpace(b.Text))
                    {
                        sb.AppendLine(b.Text.Trim());
                    }
                    else
                    {
                        sb.AppendLine("_(Chart snapshot attached in JSON export)_");
                    }
                    sb.AppendLine();
                    break;

                case "pageBreak":
                    sb.AppendLine("---");
                    sb.AppendLine();
                    break;
            }
        }

        return sb.ToString().TrimEnd() + "\n";
    }

    public static string ToHtml(ReportDocumentModel doc)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\"/>");
        sb.Append("<title>").Append(Enc(doc.Title)).AppendLine("</title>");
        sb.AppendLine("<style>body{font-family:system-ui,-apple-system,sans-serif;max-width:860px;margin:2rem auto;padding:0 1rem;line-height:1.5;color:#111}table{border-collapse:collapse;width:100%;margin:1rem 0}th,td{border:1px solid #ddd;padding:.45rem .65rem;text-align:left}th{background:#f6f7f9}.meta{color:#555;font-size:.9rem;margin-bottom:1.5rem}hr{border:0;border-top:1px solid #ddd;margin:1.5rem 0}</style>");
        sb.AppendLine("</head><body>");
        sb.Append("<h1>").Append(Enc(doc.Title)).AppendLine("</h1>");
        sb.Append("<p class=\"meta\">Status: ").Append(Enc(doc.Status));
        if (doc.From is { } from && doc.To is { } to)
        {
            sb.Append(string.Create(CultureInfo.InvariantCulture, $" &middot; Period: {from:yyyy-MM-dd} to {to:yyyy-MM-dd} (UTC)"));
        }
        sb.AppendLine("</p>");

        foreach (ReportBlock b in doc.Blocks)
        {
            switch (b.Type)
            {
                case "heading":
                    int lvl = Math.Clamp((b.Level ?? 2) + 1, 2, 4);
                    sb.Append(string.Create(CultureInfo.InvariantCulture, $"<h{lvl}>")).Append(Enc(b.Text ?? b.Title ?? "")).AppendLine(string.Create(CultureInfo.InvariantCulture, $"</h{lvl}>"));
                    break;
                case "text":
                    if (!string.IsNullOrWhiteSpace(b.Title)) sb.Append("<h3>").Append(Enc(b.Title)).AppendLine("</h3>");
                    if (!string.IsNullOrWhiteSpace(b.Text)) sb.Append("<p>").Append(Enc(b.Text).Replace("\n", "<br/>", StringComparison.Ordinal)).AppendLine("</p>");
                    break;
                case "kpis":
                    if (!string.IsNullOrWhiteSpace(b.Title)) sb.Append("<h3>").Append(Enc(b.Title)).AppendLine("</h3>");
                    if (b.Kpis is { Count: > 0 } kpis)
                    {
                        sb.AppendLine("<table><thead><tr><th>Metric</th><th>Value</th><th>Note</th></tr></thead><tbody>");
                        foreach (ReportKpi k in kpis)
                        {
                            sb.Append("<tr><td>").Append(Enc(k.Label)).Append("</td><td>").Append(Enc(k.Value)).Append("</td><td>").Append(Enc(k.Note ?? "")).AppendLine("</td></tr>");
                        }
                        sb.AppendLine("</tbody></table>");
                    }
                    break;
                case "table":
                    if (!string.IsNullOrWhiteSpace(b.Title)) sb.Append("<h3>").Append(Enc(b.Title)).AppendLine("</h3>");
                    if (b.Columns is { Count: > 0 } cols)
                    {
                        sb.Append("<table><thead><tr>");
                        foreach (string c in cols) sb.Append("<th>").Append(Enc(c)).Append("</th>");
                        sb.AppendLine("</tr></thead><tbody>");
                        foreach (IReadOnlyList<string> row in b.Rows ?? [])
                        {
                            sb.Append("<tr>");
                            foreach (string cell in row) sb.Append("<td>").Append(Enc(cell)).Append("</td>");
                            sb.AppendLine("</tr>");
                        }
                        sb.AppendLine("</tbody></table>");
                    }
                    break;
                case "chart":
                    sb.Append("<h3>").Append(Enc(b.Title ?? "Chart")).AppendLine("</h3>");
                    if (!string.IsNullOrWhiteSpace(b.Text)) sb.Append("<p>").Append(Enc(b.Text)).AppendLine("</p>");
                    break;
                case "pageBreak":
                    sb.AppendLine("<hr/>");
                    break;
            }
        }

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static string EscapeMdCell(string s) =>
        s.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string Enc(string s) => WebUtility.HtmlEncode(s);
}
