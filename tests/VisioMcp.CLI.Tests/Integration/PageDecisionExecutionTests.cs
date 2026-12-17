using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VisioMcp.Core.Models;
using VisioMcp.Service;
using VisioMcp.Service.Decisions;
using Xunit;

namespace VisioMcp.CLI.Tests.Integration;

[CollectionDefinition("Page decision settings", DisableParallelization = true)]
public sealed class PageDecisionSettingsGroup
{
}

[Collection("Page decision settings")]
[Trait("Layer", "CLI")]
[Trait("Category", "Integration")]
[Trait("RequiresVisio", "true")]
[Trait("Feature", "PageDecisionExecution")]
[Trait("Speed", "Slow")]
public sealed class PageDecisionExecutionTests
{
    [RequiresVisioFact]
    public async Task ExecutePlanDeletesThenRenamesPagesInHiddenSession()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var drawingPath = Path.Combine(repoRoot, "tests", "VisioMcp.CLI.Tests", $"DecisionExecution_{Guid.NewGuid():N}.vsdx");
        var environmentNames = new[]
        {
            "VISIOMCP_DECISIONS",
            "VISIOMCP_DECISION_ENDPOINT",
            "VISIOMCP_DECISION_AUTH",
            "VISIOMCP_DECISION_FORMAT",
            "VISIOMCP_DECISION_MODEL",
            "VISIOMCP_DECISION_ESCALATE"
        };
        var originalValues = environmentNames.ToDictionary(
            name => name,
            name => Environment.GetEnvironmentVariable(name),
            StringComparer.Ordinal);

        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        Environment.SetEnvironmentVariable("VISIOMCP_DECISIONS", "on");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_ENDPOINT", $"http://127.0.0.1:{port}/x");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_AUTH", "none");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_FORMAT", "systemone");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_MODEL", "fake-visio-integration");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_ESCALATE", "none");

        using var service = new VisioMcpService();
        string? sessionId = null;
        Task? endpointTask = null;
        var resolvedIndexes = new List<int>();
        try
        {
            var create = await service.ProcessAsync(new ServiceRequest
            {
                Command = "session.create",
                Args = JsonSerializer.Serialize(new { filePath = drawingPath, show = false }, ServiceProtocol.JsonOptions)
            });
            Assert.True(create.Success, create.ErrorMessage);
            using (var createResult = JsonDocument.Parse(create.Result!))
                sessionId = createResult.RootElement.GetProperty("sessionId").GetString();
            Assert.False(string.IsNullOrWhiteSpace(sessionId));

            await ExecuteServiceCommandAsync("page.create", new { position = 0, name = "Alpha" });
            await ExecuteServiceCommandAsync("page.create", new { position = 0, name = "Beta" });
            await ExecuteServiceCommandAsync("page.create", new { position = 0, name = "Gamma" });

            var initialPagesResponse = await ExecuteServiceCommandAsync("page.list");
            var initialPages = JsonSerializer.Deserialize<PageListResult>(
                initialPagesResponse.Result!,
                ServiceProtocol.JsonOptions)!;
            var initialAlphaIndex = Assert.Single(initialPages.Pages, page => page.Name == "Alpha").PageIndex;
            var initialBetaIndex = Assert.Single(initialPages.Pages, page => page.Name == "Beta").PageIndex;

            endpointTask = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                using var request = await JsonDocument.ParseAsync(context.Request.InputStream);
                var questions = request.RootElement.GetProperty("questions");
                var answers = new Dictionary<string, object>
                {
                    ["q0"] = new { choice = FindChoice(questions, "q0", label => label.Contains(": Alpha", StringComparison.Ordinal)), confidence = 0.99 },
                    ["q1"] = new { choice = FindChoice(questions, "q1", label => label.StartsWith("page.delete:", StringComparison.Ordinal)), confidence = 0.99 },
                    ["q2"] = new { choice = FindChoice(questions, "q2", label => label.Contains(": Beta", StringComparison.Ordinal)), confidence = 0.99 },
                    ["q3"] = new { choice = FindChoice(questions, "q3", label => label.StartsWith("page.set-name:", StringComparison.Ordinal)), confidence = 0.99 }
                };
                var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { answers }));
                context.Response.StatusCode = (int)HttpStatusCode.OK;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            });

            using var stepDocument = JsonDocument.Parse(
                """["Delete Alpha",{"text":"Rename Beta","args":{"name":"Beta Final"}}]""");
            var steps = PageDecisionService.ParseSteps(stepDocument.RootElement);
            var plan = await PageDecisionService.ChoosePlanAsync(
                "Delete Alpha, then rename Beta",
                PageDecisionService.DecisionKind,
                steps,
                token => ExecuteServiceCommandAsync("page.list", cancellationToken: token),
                execute: true,
                executeAction: (command, args, token) =>
                {
                    resolvedIndexes.Add(args["pageIndex"].GetInt32());
                    return ExecuteServiceCommandAsync(command, args, token);
                });
            await endpointTask.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal("selected", plan.Outcome);
            Assert.Equal("fake-visio-integration", plan.Steps[0].Model);
            Assert.True(plan.Steps[0].Executed);
            Assert.True(plan.Steps[1].Executed);
            Assert.Null(plan.Steps[0].Error);
            Assert.Null(plan.Steps[1].Error);
            Assert.Equal(initialAlphaIndex, resolvedIndexes[0]);
            Assert.Equal(initialBetaIndex - 1, resolvedIndexes[1]);

            var finalResponse = await ExecuteServiceCommandAsync("page.list");
            var finalPages = JsonSerializer.Deserialize<PageListResult>(finalResponse.Result!, ServiceProtocol.JsonOptions)!;
            Assert.DoesNotContain(finalPages.Pages, page => page.Name == "Alpha");
            Assert.Contains(finalPages.Pages, page => page.Name == "Beta Final");
        }
        finally
        {
            listener.Close();
            if (endpointTask is not null)
            {
                try { await endpointTask.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch { }
            }

            if (sessionId is not null)
            {
                try
                {
                    await service.ProcessAsync(new ServiceRequest
                    {
                        Command = "session.close",
                        SessionId = sessionId,
                        Args = """{"save":false}"""
                    });
                }
                catch { }
            }

            foreach (var (name, value) in originalValues)
                Environment.SetEnvironmentVariable(name, value);

            if (File.Exists(drawingPath))
                File.Delete(drawingPath);
        }

        Task<ServiceResponse> ExecuteServiceCommandAsync(
            string command,
            object? args = null,
            CancellationToken cancellationToken = default) =>
            service.ProcessAsync(new ServiceRequest
            {
                Command = command,
                SessionId = sessionId,
                Args = args is null ? null : JsonSerializer.Serialize(args, ServiceProtocol.JsonOptions)
            });
    }

    private static string FindChoice(JsonElement questions, string questionName, Func<string, bool> predicate)
    {
        var criteria = questions.GetProperty(questionName).GetProperty("criteria");
        return criteria.EnumerateObject()
            .First(option => predicate(option.Value.GetString()!))
            .Name;
    }
}

public sealed class RequiresVisioFactAttribute : FactAttribute
{
    public RequiresVisioFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Type.GetTypeFromProgID("Visio.Application", throwOnError: false) is null)
            Skip = "Microsoft Visio is not installed.";
    }
}
