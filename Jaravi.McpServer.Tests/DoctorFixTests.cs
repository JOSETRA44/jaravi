using System.Text.Json;
using Jaravi.McpServer.Cli;

namespace Jaravi.McpServer.Tests;

/// <summary>
/// 'doctor' tells a cold agent what is wrong AND the exact step that clears it.
///
/// Two defects were measured on 0.13.0 before these tests existed: an agents.json
/// that does not parse made 'doctor --json' print nothing at all on stdout (one
/// line on stderr, exit 1), and the drift remedy 'install --refresh-agents' was
/// offered for a registry that came from JARAVI_AGENTS — running it rewrote a
/// different file and the drift stayed.
/// </summary>
[Collection(ProcessGlobalCollection.Name)]
public class DoctorFixTests
{
    [Fact]
    public async Task An_invalid_agents_json_is_reported_with_a_fix_instead_of_aborting_the_report()
    {
        var (exit, report) = await DoctorJsonAsync("{ \"agents\": [ { \"id\": \"broken\", ");

        Assert.Equal(CliRunner.ExitCode.Error, exit);                 // same exit code as before
        Assert.Equal(1, report.GetProperty("problems").GetInt32());
        var finding = Assert.Single(Findings(report), f => f.GetProperty("code").GetString() == "agents-file-invalid");
        Assert.Equal(DoctorFinding.Problem, finding.GetProperty("severity").GetString());
        Assert.Contains("not valid JSON", finding.GetProperty("message").GetString());
        Assert.Contains("Correct the JSON in", finding.GetProperty("fix").GetString());
        // The rest of the report is still there: clients are what an agent configures next.
        Assert.True(report.GetProperty("clients").GetArrayLength() > 0);
    }

    [Fact]
    public async Task Every_profile_that_cannot_start_carries_a_fix_in_the_report_and_in_findings()
    {
        var (exit, report) = await DoctorJsonAsync(JsonSerializer.Serialize(new
        {
            agents = new[] { new { id = "ghost", command = "jaravi-no-such-cli-xyz", args = new[] { "{task}" } } },
        }));

        Assert.Equal(CliRunner.ExitCode.Ok, exit);                    // a missing optional CLI is not a failure
        var profile = Assert.Single(report.GetProperty("profiles").EnumerateArray());
        Assert.Contains("jaravi-no-such-cli-xyz", profile.GetProperty("fix").GetString());
        var finding = Assert.Single(Findings(report), f => f.GetProperty("code").GetString() == "profile-cannot-start");
        Assert.Equal("ghost", finding.GetProperty("subject").GetString());
        Assert.Equal(DoctorFinding.Warning, finding.GetProperty("severity").GetString());
    }

    [Fact]
    public async Task Every_finding_has_a_non_empty_fix_and_problems_count_only_problem_findings()
    {
        var (_, report) = await DoctorJsonAsync(JsonSerializer.Serialize(new
        {
            agents = new[] { new { id = "ghost", command = "jaravi-no-such-cli-xyz", args = new[] { "{task}" } } },
        }));

        var findings = Findings(report).ToList();
        Assert.NotEmpty(findings);
        Assert.All(findings, f => Assert.False(string.IsNullOrWhiteSpace(f.GetProperty("fix").GetString())));
        Assert.Equal(findings.Count(f => f.GetProperty("severity").GetString() == DoctorFinding.Problem),
            report.GetProperty("problems").GetInt32());
        Assert.Equal(findings.Count(f => f.GetProperty("severity").GetString() == DoctorFinding.Warning),
            report.GetProperty("warnings").GetInt32());
    }

    [Fact]
    public void Drift_in_a_registry_from_jaravi_agents_does_not_offer_refresh_agents()
    {
        // Unit-level on purpose: the drift itself needs the packaged agents.json next
        // to the running assembly, which a console test runner does not have. The
        // end-to-end case was measured on the built tool (see the doctor notes).
        var root = Path.Combine(Path.GetTempPath(), "jaravi-doctor-env");
        var custom = Path.Combine(root, "mine", "agents.json");
        var previous = Environment.GetEnvironmentVariable("JARAVI_AGENTS");
        try
        {
            Environment.SetEnvironmentVariable("JARAVI_AGENTS", custom);
            var source = DoctorFixes.SourceOf(custom, Path.Combine(root, "config"), Path.Combine(root, "cwd"),
                Path.Combine(root, "tool", "agents.json"));
            Assert.Equal(DoctorFixes.AgentsSource.EnvironmentVariable, source);

            var fix = DoctorFixes.Drift(custom, source, Path.Combine(root, "tool", "agents.json"));
            Assert.Contains("JARAVI_AGENTS", fix);
            Assert.Contains("would not touch it", fix);
        }
        finally { Environment.SetEnvironmentVariable("JARAVI_AGENTS", previous); }
    }

    [Fact]
    public void Only_the_user_copy_is_sent_to_refresh_agents()
    {
        var root = Path.Combine(Path.GetTempPath(), "jaravi-doctor-source");
        var config = Path.Combine(root, "config");
        var cwd = Path.Combine(root, "project");
        var package = Path.Combine(root, "tool", "agents.json");

        var user = DoctorFixes.SourceOf(Path.Combine(config, "agents.json"), config, cwd, package);
        var local = DoctorFixes.SourceOf(Path.Combine(cwd, "agents.json"), config, cwd, package);
        Assert.Equal(DoctorFixes.AgentsSource.UserCopy, user);
        Assert.Equal(DoctorFixes.AgentsSource.ProjectLocal, local);
        Assert.Equal(DoctorFixes.AgentsSource.Package, DoctorFixes.SourceOf(package, config, cwd, package));

        Assert.Contains("jaravi-mcp install --refresh-agents", DoctorFixes.Drift("a", user, package));
        Assert.DoesNotContain("take the shipped registry", DoctorFixes.Drift("a", local, package));
        Assert.Contains("jaravi-mcp install --refresh-agents", DoctorFixes.AgentsFileInvalid("a", user, package));
        Assert.DoesNotContain("jaravi-mcp install --refresh-agents", DoctorFixes.AgentsFileInvalid("a", local, package));
    }

    [Fact]
    public void A_client_fix_is_the_install_command_for_that_client()
    {
        // 'install --client <id>' is a real flag (InstallCommand.ResolveClients); the
        // fix must name the exact client so running it changes only that one.
        Assert.StartsWith("jaravi-mcp install --client codex", DoctorFixes.ClientNotRegistered("codex"));
        Assert.NotNull(ClientCatalog.Find("codex"));
    }

    private static IEnumerable<JsonElement> Findings(JsonElement report) => report.GetProperty("findings").EnumerateArray();

    /// <summary>Runs 'doctor --json' in-process against a registry with the given content, isolated from the developer's config.</summary>
    private static async Task<(int Exit, JsonElement Report)> DoctorJsonAsync(string agentsJson)
    {
        var dir = Directory.CreateTempSubdirectory("jaravi-doctor-fix-").FullName;
        var agents = Path.Combine(dir, "agents.json");
        File.WriteAllText(agents, agentsJson);

        var previousAgents = Environment.GetEnvironmentVariable("JARAVI_AGENTS");
        var previousXdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var stdout = Console.Out;
        var output = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable("JARAVI_AGENTS", agents);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(dir, "config"));
            Console.SetOut(output);
            var exit = await CliRunner.RunAsync(["doctor", "--json"]);
            using var doc = JsonDocument.Parse(output.ToString());   // throws if doctor printed no JSON
            return (exit, doc.RootElement.Clone());
        }
        finally
        {
            Console.SetOut(stdout);
            Environment.SetEnvironmentVariable("JARAVI_AGENTS", previousAgents);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previousXdg);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
