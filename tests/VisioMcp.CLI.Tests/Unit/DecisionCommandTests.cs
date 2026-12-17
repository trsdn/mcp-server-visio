using VisioMcp.CLI.Tests.Helpers;
using Xunit;

namespace VisioMcp.CLI.Tests.Unit;

[Trait("Layer", "CLI")]
[Trait("Category", "Unit")]
[Trait("Feature", "DecisionSettings")]
[Trait("Speed", "Fast")]
public sealed class DecisionCommandTests
{
    [Fact]
    public async Task DecisionActionsReadAndUpdateTheConfiguredFile()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var configPath = Path.Combine(
            repoRoot,
            "tests",
            "VisioMcp.CLI.Tests",
            $"decision-config-{Guid.NewGuid():N}.json");
        var environment = new Dictionary<string, string>
        {
            ["VISIOMCP_DECISION_CONFIG"] = configPath,
            ["VISIOMCP_DECISIONS"] = "",
            ["VISIOMCP_DECISION_ENDPOINT"] = "",
            ["VISIOMCP_DECISION_FORMAT"] = "",
            ["VISIOMCP_DECISION_MODEL"] = "",
            ["VISIOMCP_DECISION_AUTH"] = "",
            ["VISIOMCP_DECISION_ESCALATE"] = ""
        };

        try
        {
            var (initialResult, initial) = await CliProcessHelper.RunJsonAsync("decision status", environmentVariables: environment);
            Assert.Equal(0, initialResult.ExitCode);
            Assert.False(initial.RootElement.GetProperty("enabled").GetBoolean());
            Assert.False(initial.RootElement.GetProperty("configExists").GetBoolean());

            var (setResult, set) = await CliProcessHelper.RunJsonAsync(
                "decision set --endpoint http://127.0.0.1:8123/decision --format decisions --model unit-test --auth none --escalate none",
                environmentVariables: environment);
            Assert.Equal(0, setResult.ExitCode);
            Assert.True(set.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal("http://127.0.0.1:8123/decision", set.RootElement.GetProperty("endpoint").GetString());
            Assert.Equal("unit-test", set.RootElement.GetProperty("model").GetString());
            Assert.Equal("none", set.RootElement.GetProperty("auth").GetString());

            var (enableResult, enabled) = await CliProcessHelper.RunJsonAsync("decision enable", environmentVariables: environment);
            Assert.Equal(0, enableResult.ExitCode);
            Assert.True(enabled.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("config", enabled.RootElement.GetProperty("enabledSource").GetString());

            var (disableResult, disabled) = await CliProcessHelper.RunJsonAsync("decision disable", environmentVariables: environment);
            Assert.Equal(0, disableResult.ExitCode);
            Assert.False(disabled.RootElement.GetProperty("enabled").GetBoolean());

            var (resetResult, reset) = await CliProcessHelper.RunJsonAsync("decision reset", environmentVariables: environment);
            Assert.Equal(0, resetResult.ExitCode);
            Assert.False(reset.RootElement.GetProperty("configExists").GetBoolean());
        }
        finally
        {
            if (File.Exists(configPath))
                File.Delete(configPath);
        }
    }

    [Fact]
    public async Task DecisionSetAppliesPresetAndAccountAndNeverSavesWithoutOptions()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var configPath = Path.Combine(
            repoRoot,
            "tests",
            "VisioMcp.CLI.Tests",
            $"decision-config-{Guid.NewGuid():N}.json");
        var environment = new Dictionary<string, string>
        {
            ["VISIOMCP_DECISION_CONFIG"] = configPath,
            ["VISIOMCP_DECISIONS"] = "",
            ["VISIOMCP_DECISION_ENDPOINT"] = "",
            ["VISIOMCP_DECISION_FORMAT"] = "",
            ["VISIOMCP_DECISION_MODEL"] = "",
            ["VISIOMCP_DECISION_AUTH"] = "",
            ["VISIOMCP_DECISION_ACCOUNT"] = "",
            ["VISIOMCP_DECISION_ESCALATE"] = ""
        };

        try
        {
            var (emptyResult, empty) = await CliProcessHelper.RunJsonAsync("decision set", environmentVariables: environment);
            Assert.Equal(1, emptyResult.ExitCode);
            Assert.False(empty.RootElement.GetProperty("valid").GetBoolean());
            Assert.Contains("--preset", empty.RootElement.GetProperty("usage").GetString(), StringComparison.Ordinal);
            Assert.False(File.Exists(configPath));

            foreach (var help in new[] { "decision set --help", "decision set -h" })
            {
                var helpResult = await CliProcessHelper.RunAsync(help, environmentVariables: environment);
                Assert.Equal(0, helpResult.ExitCode);
                Assert.Contains("--preset", helpResult.Stdout, StringComparison.Ordinal);
                Assert.False(File.Exists(configPath));
            }

            var (setResult, set) = await CliProcessHelper.RunJsonAsync(
                "decision set --preset luna --account octo-unit --escalate none",
                environmentVariables: environment);
            Assert.Equal(0, setResult.ExitCode);
            Assert.True(set.RootElement.GetProperty("valid").GetBoolean());
            Assert.Equal("decisions", set.RootElement.GetProperty("format").GetString());
            Assert.Equal("gpt-6-luna-decisions", set.RootElement.GetProperty("model").GetString());
            Assert.Equal("gh", set.RootElement.GetProperty("auth").GetString());
            Assert.Equal("octo-unit", set.RootElement.GetProperty("account").GetString());
            Assert.Equal("none", set.RootElement.GetProperty("escalate").GetString());
            Assert.Contains("octo-unit", await File.ReadAllTextAsync(configPath), StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(configPath))
                File.Delete(configPath);
        }
    }
}
