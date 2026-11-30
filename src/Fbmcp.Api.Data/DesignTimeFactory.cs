// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Fbmcp.Api.Data;

/// <summary>For `dotnet ef migrations add`. The connection string is only used by commands that touch a database.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<FbmcpDbContext>
{
    public FbmcpDbContext CreateDbContext(string[] args)
    {
        string cs = Environment.GetEnvironmentVariable("FBMCPC_DB") ?? "Host=localhost;Database=fbmcpc_design";
        return new FbmcpDbContext(new DbContextOptionsBuilder<FbmcpDbContext>().UseFbmcp(cs).Options);
    }
}
