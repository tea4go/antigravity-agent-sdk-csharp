namespace AntigravityAgentSDK.Internal.Cli;

/// <summary>跨平台自动探测本机 Antigravity CLI (<c>agy</c>) 可执行文件路径。</summary>
internal static class AgyCliDiscovery
{
    private const string EnvPrimary = "ANTIGRAVITY_CLI_PATH";
    private const string EnvSecondary = "AGY_CLI_PATH";

    internal static string FindCli(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (File.Exists(explicitPath))
            {
                return explicitPath;
            }

            throw new CliNotFoundException(explicitPath, "Specified Antigravity CLI path does not exist");
        }

        foreach (var envName in new[] { EnvPrimary, EnvSecondary })
        {
            var envPath = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            {
                return envPath;
            }
        }

        var isWindows = OperatingSystem.IsWindows();
        var executableNames = isWindows
            ? new[] { "agy.exe", "agy.cmd", "agy.bat", "agy" }
            : new[] { "agy" };

        // 1. 搜索 PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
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
            "Could not find Antigravity CLI ('agy'). Install it from https://antigravity.google/docs/cli/reference or set AntigravityAgentOptions.CliPath / ANTIGRAVITY_CLI_PATH.");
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
