using System.Text.Json;
using VisioMcp.McpServer.Tools;
using Xunit;

namespace VisioMcp.McpServer.Tests.Unit;

[Trait("Layer", "MCP")]
[Trait("Category", "Unit")]
[Trait("RequiresVisio", "false")]
[Trait("Feature", "BoundedDecisions")]
[Trait("Speed", "Fast")]
public sealed class VisioRunToolTests
{
    [Fact]
    public async Task RequiresExactlyOneRunMode()
    {
        var missing = await VisioRunTool.Run("test", "Update");
        var both = await VisioRunTool.Run("test", "Update", steps: [], allowed: []);
        foreach (var response in new[] { missing, both })
        {
            using var json = JsonDocument.Parse(response);
            Assert.True(json.RootElement.GetProperty("isError").GetBoolean());
            Assert.Contains("exactly one of steps or allowed", json.RootElement.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PreflightsLaterOperationsBeforeAnyDecisionOrSessionAccess()
    {
        JsonElement[] allowed =
        [
            JsonSerializer.SerializeToElement(new { label = "Title", action = "text.set", args = new { pageIndex = 2, shapeName = "Box", text = "Start" } }),
            JsonSerializer.SerializeToElement(new { label = "Fill", action = "shape.set-fill", args = new { pageIndex = 2, shapeName = "Box", colorHex = "invalid" } })
        ];
        var response = await VisioRunTool.Run("test", "Update", allowed: allowed, cancellationToken: new CancellationToken(true));

        using var json = JsonDocument.Parse(response);
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Contains("colorHex", json.RootElement.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);
    }
}
