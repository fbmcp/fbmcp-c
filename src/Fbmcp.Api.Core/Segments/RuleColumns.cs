// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core.Segments;

/// <summary>
/// The bookkeeping columns fbmcp-w adds to a rule row (fbmcp-w docs/features/rules.md): <c>end_ts</c>, <c>open_ms</c>, and for each
/// step seen <c>&lt;step&gt;_ms</c>, <c>&lt;step&gt;_file</c> and <c>&lt;step&gt;_line</c>. They are numbers, but nobody
/// charts a step's line number or offset over time, and they were most of the numeric rollups of a rule-heavy
/// ingest. So fbmcp-c keeps no numeric rollups for them and does not offer them as numeric attributes
/// (docs/features/rules.md). <c>duration_ms</c>, the captures and the first line's own attributes stay numeric.
/// </summary>
internal static class RuleColumns
{
    /// <summary>
    /// Whether <paramref name="attr"/> is a bookkeeping column of a rule segment whose attribute names are
    /// <paramref name="attrs"/>. A <c>x_ms</c> or <c>x_line</c> column is a step's only when <c>x_file</c> is there
    /// too, so a capture that happens to end in <c>_ms</c> stays numeric.
    /// </summary>
    public static bool IsBookkeeping(string attr, ISet<string> attrs)
    {
        ArgumentNullException.ThrowIfNull(attr);
        ArgumentNullException.ThrowIfNull(attrs);
        if (attr is "end_ts" or "open_ms") return true;
        string? step = StepOf(attr);
        return step is not null && attrs.Contains(step + "_file");
    }

    /// <summary>
    /// Whether <paramref name="attr"/> may be a bookkeeping column, by its name alone: what a reader can tell before
    /// it sees a segment.
    /// </summary>
    public static bool MaybeBookkeeping(string attr) => attr is "end_ts" or "open_ms" || StepOf(attr) is not null;

    private static string? StepOf(string attr) =>
        attr.EndsWith("_line", StringComparison.Ordinal) ? attr[..^"_line".Length]
        : attr.EndsWith("_ms", StringComparison.Ordinal) && attr != "duration_ms" ? attr[..^"_ms".Length]
        : null;
}
