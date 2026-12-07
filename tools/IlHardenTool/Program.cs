// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace IlHardenTool;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: IlHardenTool --obfuscate <publishDir> --seed <int> | --il-hashes <publishDir>");
            return 1;
        }

        string mode = args[0];
        string publishDir = Path.GetFullPath(args[1]);

        if (string.Equals(mode, "--obfuscate", StringComparison.Ordinal))
        {
            int seed = 1;
            for (int i = 2; i < args.Length - 1; i++)
            {
                if (args[i] == "--seed" && int.TryParse(args[i + 1], out int parsed))
                {
                    seed = parsed;
                }
            }
            IlObfuscator.ObfuscatePublishDir(publishDir, seed);
            return 0;
        }

        if (string.Equals(mode, "--il-hashes", StringComparison.Ordinal))
        {
            Dictionary<string, string> hashes = IlHashReader.ComputeIlHashes(publishDir);
            Console.WriteLine(JsonSerializer.Serialize(hashes));
            return 0;
        }

        Console.Error.WriteLine($"Unknown mode: {mode}");
        return 1;
    }
}
