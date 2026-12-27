// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Sandbox;

namespace Fbmcp.Api.Tests;

public class SandboxNamesTests
{
    [Theory]
    [InlineData("TERM-01.zip", false, "TERM-01.zip")]
    [InlineData("../../etc/passwd", false, "passwd")]
    [InlineData(@"C:\logs\TERM 02.log", false, "TERM_02.log")]
    [InlineData("..", false, "upload.bin")]
    [InlineData("", true, "paste.log")]
    [InlineData(null, true, "paste.log")]
    [InlineData("a:b*c?.log", false, "a_b_c_.log")]
    public void Input_names_lose_folders_and_odd_characters(string? name, bool paste, string expected) =>
        Assert.Equal(expected, SandboxService.SafeName(name, paste));

    [Fact]
    public void Long_names_keep_their_end()
    {
        string name = SandboxService.SafeName(new string('a', 200) + ".zip", false);
        Assert.Equal(120, name.Length);
        Assert.EndsWith(".zip", name, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PATH", true)]
    [InlineData("TMPDIR", true)]
    [InlineData("DOTNET_ROOT", true)]
    [InlineData("FBMCP_W_LICENSE", true)]
    [InlineData("FBMP_LICENSE", false)]
    [InlineData("ConnectionStrings__Database", false)]
    [InlineData("Keycloak__ClientSecret", false)]
    [InlineData("FBMCP_C_SIGNING_KEY", false)]
    [InlineData("PGPASSWORD", false)]
    public void Only_the_variables_the_child_needs_are_passed(string name, bool kept) =>
        Assert.Equal(kept, SandboxService.KeepVariable(name));
}
