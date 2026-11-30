// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Tests;

internal static class TestData
{
    /// <summary>A file of tests/TestData, as copied next to the test assembly.</summary>
    public static string Path(string relative) => System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", relative);

    /// <summary>The same file in the source tree, for regenerating expected values on purpose.</summary>
    public static string SourcePath(string relative)
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(System.IO.Path.Combine(d.FullName, "fbmcp-c.slnx")))
        {
            d = d.Parent;
        }
        return System.IO.Path.Combine(d?.FullName ?? throw new InvalidOperationException("repo root not found"), "tests", "TestData", relative);
    }
}
