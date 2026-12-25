namespace Jaravi.McpServer.Cli;

/// <summary>
/// One thing 'doctor' found, with the exact step that clears it.
///
/// A diagnosis an agent cannot act on is a dead end: it reads "NOT registered" or
/// "MISS", guesses at a remedy, and often guesses wrong. Every finding therefore
/// carries a <see cref="Fix"/> — a command to run or the file and key to change —
/// printed as a "Fix:" line under the finding and returned as the same text in
/// --json. A <see cref="DoctorFinding.Problem"/> is what makes doctor exit 1 ("this
/// install cannot do its job here"); a <see cref="DoctorFinding.Warning"/> leaves
/// the exit code alone, exactly as before findings existed.
/// </summary>
/// <param name="Code">Stable identifier a caller can switch on, e.g. "client-not-registered".</param>
/// <param name="Severity"><see cref="Problem"/> or <see cref="Warning"/>.</param>
/// <param name="Subject">What it is about: a profile id, a client id, a file, a directory.</param>
internal sealed record DoctorFinding(string Code, string Severity, string Subject, string Message, string Fix)
{
    public const string Problem = "problem";
    public const string Warning = "warning";
}

/// <summary>The remedies, kept apart from the report so each can be tested on its own.</summary>
internal static class DoctorFixes
{
    /// <summary>Where the agents.json in use came from — the remedy for it depends on that.</summary>
    internal enum AgentsSource { EnvironmentVariable, ProjectLocal, UserCopy, Package, Other }

    internal static AgentsSource SourceOf(string agentsFile, string userConfigDir, string cwd, string packageFile)
    {
        static bool Same(string a, string b) =>
            string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

        // The user copy first: whichever way it was reached, it is the file
        // 'install --refresh-agents' rewrites, so that remedy applies to it.
        if (Same(Path.Combine(userConfigDir, "agents.json"), agentsFile)) return AgentsSource.UserCopy;
        var env = Environment.GetEnvironmentVariable("JARAVI_AGENTS");
        if (!string.IsNullOrWhiteSpace(env) && Same(env, agentsFile)) return AgentsSource.EnvironmentVariable;
        if (Same(Path.Combine(cwd, "agents.json"), agentsFile)) return AgentsSource.ProjectLocal;
        if (Same(packageFile, agentsFile)) return AgentsSource.Package;
        return AgentsSource.Other;
    }

    public static string AgentsFileMissing() =>
        "Reinstall the tool (dotnet tool update -g Jaravi.McpServer), or set JARAVI_AGENTS to the path of a valid agents.json.";

    /// <summary>
    /// 'install --refresh-agents' rewrites the user copy only. Offering it for a file
    /// that came from JARAVI_AGENTS or the working directory sent the caller to
    /// change a file Jaravi was not reading (measured: drift still reported after).
    /// </summary>
    public static string AgentsFileInvalid(string file, AgentsSource source, string packageFile) => source switch
    {
        AgentsSource.UserCopy =>
            $"Correct the JSON in {file}, or replace it with the shipped registry: jaravi-mcp install --refresh-agents"
            + " (your file is kept as agents.json.jaravi.bak).",
        AgentsSource.EnvironmentVariable =>
            $"Correct the JSON in {file}, or unset JARAVI_AGENTS to fall back to the default registry.",
        AgentsSource.ProjectLocal =>
            $"Correct the JSON in {file} (it is this directory's agents.json, which wins over your user copy),"
            + $" or move it away; the shipped registry to compare with is {packageFile}.",
        _ => $"Correct the JSON in {file}; the shipped registry to compare with is {packageFile}.",
    };

    public static string OutsideScope(string cwd, string appSettings, IReadOnlyList<string> roots) =>
        $"Add \"{cwd}\" to Engine:AllowedRoots in {appSettings}"
        + (roots.Count > 0 ? $", or run from inside {string.Join(" or ", roots)}." : ".");

    public static string ProfileCannotStart(AgentProfileView profile, string agentsFile, string platform) =>
        profile.MissingScript is { } script
            ? $"Install the CLI behind profile \"{profile.Id}\" so that {script} exists, or change the first entry of"
              + $" its \"args\" (or of \"platforms\".\"{platform}\") in {agentsFile}. Ignore this if you do not use \"{profile.Id}\"."
            : $"Install the '{profile.Command}' CLI so it is on PATH, or change \"command\" (or \"platforms\".\"{platform}\")"
              + $" of profile \"{profile.Id}\" in {agentsFile}. Ignore this if you do not use \"{profile.Id}\".";

    public static string Drift(string agentsFile, AgentsSource source, string packageFile) => source switch
    {
        AgentsSource.UserCopy =>
            "If you did not edit those profiles on purpose, take the shipped registry: jaravi-mcp install --refresh-agents"
            + " (your file is kept as agents.json.jaravi.bak).",
        AgentsSource.EnvironmentVariable =>
            $"The registry in use comes from JARAVI_AGENTS ({agentsFile}); 'install --refresh-agents' would not touch it."
            + $" Merge the profiles you want from {packageFile} into it, or unset JARAVI_AGENTS.",
        AgentsSource.ProjectLocal =>
            $"The registry in use is this directory's agents.json ({agentsFile}); 'install --refresh-agents' would not touch it."
            + $" Merge the profiles you want from {packageFile} into it.",
        _ => $"Merge the profiles you want from {packageFile} into {agentsFile}.",
    };

    public static string ClientNotRegistered(string clientId) =>
        $"jaravi-mcp install --client {clientId}   (then restart {clientId}: it reads MCP config only at startup)";
}

/// <summary>What the fix for a profile needs to know, independent of AgentProfile's shape.</summary>
internal sealed record AgentProfileView(string Id, string Command, string? MissingScript);
