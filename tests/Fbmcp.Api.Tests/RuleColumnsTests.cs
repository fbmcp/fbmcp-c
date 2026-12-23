// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Segments;

namespace Fbmcp.Api.Tests;

public class RuleColumnsTests
{
    private static readonly HashSet<string> Attrs =
    [
        "outcome", "duration_ms", "end_ts", "card-in_ms", "card-in_file", "card-in_line", "card-out_ms", "card-out_file",
        "card-out_line", "start_amount", "auth_ms", "level",
    ];

    [Theory]
    [InlineData("end_ts", true)]
    [InlineData("open_ms", true)]
    [InlineData("card-in_ms", true)]
    [InlineData("card-out_line", true)]
    [InlineData("duration_ms", false)]
    [InlineData("start_amount", false)]
    [InlineData("auth_ms", false)] // No auth_file: a capture, not a step.
    [InlineData("level", false)]
    public void Only_step_offsets_step_lines_and_the_end_time_are_bookkeeping(string attr, bool expected) =>
        Assert.Equal(expected, RuleColumns.IsBookkeeping(attr, Attrs));

    [Theory]
    [InlineData("end_ts", true)]
    [InlineData("card-in_ms", true)]
    [InlineData("x_line", true)]
    [InlineData("duration_ms", false)]
    [InlineData("amount", false)]
    public void By_name_alone_a_reader_can_tell_what_may_be_bookkeeping(string attr, bool expected) =>
        Assert.Equal(expected, RuleColumns.MaybeBookkeeping(attr));
}
