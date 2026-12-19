namespace AcpAgentSDK.Internal.Cli;

/// <summary>跨平台自动探测 ACP CLI 可执行文件路径（未显式指定 <see cref="AcpAgentOptions.CliPath"/> 时默认回退探测本机 <c>agy</c>）。</summary>
internal static class AcpCliDiscovery
{
    private const string EnvPrimary = "ANTIGRAVITY_CLI_PATH";
    private const string EnvSecondary = "AGY_CLI_PATH";

    internal static string FindCli(string? explicitPath = null)
    {
        var isWindows = OperatingSystem.IsWindows();
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var trimmed = explicitPath.Trim().Trim('"');
            if (File.Exists(trimmed))
            {
                return trimmed;
            }

            // 支持传裸命令名（例如 "dsh"、"agy"），按当前平台可执行后缀从 PATH 搜索。
            var hasDirectorySeparator = trimmed.IndexOf(Path.DirectorySeparatorChar) >= 0
                || trimmed.IndexOf(Path.AltDirectorySeparatorChar) >= 0;
            if (!hasDirectorySeparator && !Path.IsPathRooted(trimmed))
            {
                var found = FindInPath(BuildExecutableCandidates(trimmed, isWindows));
                if (found is not null)
                {
                    return found;
                }
            }

            throw new CliNotFoundException(explicitPath, "Specified ACP CLI path does not exist");
        }

        foreach (var envName in new[] { EnvPrimary, EnvSecondary })
        {
            var envPath = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            {
                return envPath;
            }
        }

        var executableNames = BuildExecutableCandidates("agy", isWindows);

        // 1. 搜索 PATH
        var pathHit = FindInPath(executableNames);
        if (pathHit is not null)
        {
            return pathHit;
        }

        // 2. 搜索官方安装器的默认路径
        foreach (var candidate in GetWellKnownLocations(isWindows))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new CliNotFoundException(
            "",
            "Could not find default ACP CLI ('agy'). Set AcpAgentOptions.CliPath (e.g. 'agy' or 'dsh') or ANTIGRAVITY_CLI_PATH.");
    }

    private static string[] BuildExecutableCandidates(string commandName, bool isWindows)
    {
        if (!isWindows)
        {
            return new[] { commandName };
        }

        if (Path.HasExtension(commandName))
        {
            return new[] { commandName };
        }

        return new[] { commandName + ".exe", commandName + ".cmd", commandName + ".bat", commandName };
    }

    private static string? FindInPath(IReadOnlyList<string> executableNames)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (dir.Length == 0)
            {
                continue;
            }

            foreach (var name in executableNames)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    internal static IEnumerable<string> GetWellKnownLocations(bool isWindows)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (isWindows)
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                yield return Path.Combine(localAppData, "agy", "bin", "agy.exe");
                yield return Path.Combine(localAppData, "Programs", "agy", "agy.exe");
            }

            if (!string.IsNullOrEmpty(userProfile))
            {
                yield return Path.Combine(userProfile, ".local", "bin", "agy.exe");
            }
        }
        else
        {
            if (!string.IsNullOrEmpty(userProfile))
            {
                yield return Path.Combine(userProfile, ".local", "bin", "agy");
            }

            yield return "/opt/homebrew/bin/agy";
            yield return "/usr/local/bin/agy";
            yield return "/usr/bin/agy";
        }
    }
}
