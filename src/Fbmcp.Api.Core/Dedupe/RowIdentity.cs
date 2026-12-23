// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Fbmcp.Api.Core.Segments;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>
/// What makes a row of a dedupe workflow the same row (docs/features/datasets.md). The hash covers the terminal, the
/// time and every stored value, by attribute name; not the line number, the file, archive or path it was read from, nor
/// values taken from those names, so the same booking in tomorrow's export is the same row. A missing value and a
/// missing column hash the same.
/// </summary>
internal sealed class RowIdentity(DedupeSpec spec)
{
    private static readonly byte[] Sep = [0x1f];
    private readonly Dictionary<(string[], Part), int[]> _orders = [];

    /// <summary>Which columns a hash covers.</summary>
    private enum Part : byte
    {
        /// <summary>A match row: every value.</summary>
        Row,

        /// <summary>A flow instance's first line: its text and its own values, not what the rule added.</summary>
        FirstLine,

        /// <summary>A flow instance: every value but where its steps were read.</summary>
        Instance,
    }

    /// <summary>A match row's hash.</summary>
    public UInt128 Hash(StoredSegment s, int i) => Hash(s, i, Part.Row);

    /// <summary>A flow instance's hash: what it is now (its outcome, duration, steps and captures).</summary>
    public UInt128 InstanceHash(StoredSegment s, int i) => Hash(s, i, Part.Instance);

    /// <summary>
    /// A flow instance's key: its rule and the line that started it. A line starts at most one instance of a rule, and
    /// the next read finds the same line again, so an instance that was open and has finished since is the same key.
    /// </summary>
    public string InstanceKey(StoredSegment s, int i)
    {
        UInt128 first = Hash(s, i, Part.FirstLine);
        return "\u001e" + s.Rule + "\u001e" + first.ToString("x32", CultureInfo.InvariantCulture);
    }

    private UInt128 Hash(StoredSegment s, int i, Part part)
    {
        SegmentData d = s.Data;
        var h = new XxHash128();
        h.Append(Encoding.UTF8.GetBytes(s.Terminal));
        h.Append(Sep);
        Span<byte> time = stackalloc byte[9];
        time[0] = d.HasTime(i) ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(time[1..], d.HasTime(i) ? d.Ts(i) : 0);
        h.Append(time);
        // A rule row carries none of its line's own fields, so the line itself tells apart cases that start at the same
        // time: house sales have a date and no time of day.
        if (part == Part.FirstLine)
        {
            h.Append(d.Raw(i));
            h.Append(Sep);
        }
        Span<byte> tag = stackalloc byte[1];
        foreach (int a in OrderOf(d.Attrs, part))
        {
            byte t = d.AttrTag(a, i);
            if (t == SegmentFormat.TagNull) continue;
            h.Append(Encoding.UTF8.GetBytes(d.Attrs[a]));
            h.Append(Sep);
            // A slice of the raw line and a string are the same value.
            tag[0] = t == SegmentFormat.TagJson ? SegmentFormat.TagJson : SegmentFormat.TagString;
            h.Append(tag);
            h.Append(d.AttrBytes(a, i));
            h.Append(Sep);
        }
        return h.GetCurrentHashAsUInt128();
    }

    /// <summary>The row's key, or null when the workflow has none or a key field has no value.</summary>
    public string? Key(StoredSegment s, int i)
    {
        if (spec.Key.Count == 0) return null;
        SegmentData d = s.Data;
        var sb = new StringBuilder();
        for (int k = 0; k < spec.Key.Count; k++)
        {
            if (k > 0) sb.Append('\u001f');
            string field = spec.Key[k];
            if (field == DedupeSpec.KeySource)
            {
                sb.Append(s.Terminal);
                continue;
            }
            if (field == DedupeSpec.KeyTime)
            {
                if (!d.HasTime(i)) return null;
                sb.Append(d.Ts(i).ToString(CultureInfo.InvariantCulture));
                continue;
            }
            int a = d.AttrIndex(field);
            if (a < 0 || d.AttrTag(a, i) == SegmentFormat.TagNull) return null;
            ReadOnlySpan<byte> v = d.AttrBytes(a, i);
            if (v.IsEmpty) return null;
            sb.Append(Encoding.UTF8.GetString(v));
        }
        return sb.ToString();
    }

    /// <summary>The hashed columns of a segment, by name: the column order differs between segments.</summary>
    private int[] OrderOf(string[] attrs, Part part)
    {
        if (_orders.TryGetValue((attrs, part), out int[]? order)) return order;
        order = [.. Enumerable.Range(0, attrs.Length)
            .Where(a => !spec.NotHashed.Contains(attrs[a]))
            .Where(a => part switch
            {
                Part.FirstLine => !spec.RuleColumns.Contains(attrs[a]),
                Part.Instance => !spec.RuleWhere.Contains(attrs[a]),
                _ => true,
            })
            .OrderBy(a => attrs[a], StringComparer.Ordinal)];
        _orders[(attrs, part)] = order;
        return order;
    }
}
