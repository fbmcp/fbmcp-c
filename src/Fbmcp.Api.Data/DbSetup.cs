// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Data;

public static class DbSetup
{
    /// <summary>Npgsql with pgvector, used by the host, the tests and the design-time factory alike.</summary>
    public static DbContextOptionsBuilder<FbmcpDbContext> UseFbmcp(this DbContextOptionsBuilder<FbmcpDbContext> builder, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(builder);
        UseFbmcp((DbContextOptionsBuilder)builder, connectionString);
        return builder;
    }

    public static DbContextOptionsBuilder UseFbmcp(this DbContextOptionsBuilder builder, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseNpgsql(connectionString, o =>
        {
            o.UseVector();
            o.MigrationsHistoryTable("ef_migrations_history");
        });
    }
}
