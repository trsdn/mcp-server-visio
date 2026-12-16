using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VisioMcp.CLI.Commands;
using VisioMcp.Core.Models;
using VisioMcp.Service;
using VisioMcp.Service.Decisions;
using Xunit;

namespace VisioMcp.CLI.Tests.Unit;

[Collection("Page decision settings")]
public sealed class PageDecisionServiceTests
{
    [Fact]
    public void BuildTargetsCapsPageCountAndSanitizesLabels()
    {
        var pages = new PageListResult
        {
            Pages = Enumerable.Range(1, PageDecisionService.MaximumTargetPages + 10)
                .Select(index => new PageInfo
                {
                    PageIndex = index,
                    Name = index == 1 ? $"Long\n{new string('x', 500)}" : $"Page {index}",
                    ShapeCount = 3
                })
                .ToList()
        };

        Assert.Throws<ArgumentException>(() => PageDecisionService.BuildTargets(pages));
        pages.Pages.RemoveRange(PageDecisionService.MaximumTargetPages, 10);
        var targets = PageDecisionService.BuildTargets(pages);

        Assert.Equal(PageDecisionService.MaximumTargetPages, targets.Count);
        Assert.All(targets, target => Assert.True(target.Value.Length <= PageDecisionService.MaximumLabelLength));
        Assert.DoesNotContain("\n", targets["1"]);
    }

    [Fact]
    public async Task DisabledGateRunsBeforePageListRead()
    {
        var pageListWasRead = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PageDecisionService.ChooseAsync(
                "read a page",
                PageDecisionService.DecisionKind,
                _ =>
                {
                    pageListWasRead = true;
                    return Task.FromResult(new ServiceResponse
                    {
                        Success = true,
                        Result = """{"pages":[]}"""
                    });
                },
                _ => throw new InvalidOperationException("decisions are disabled")));

        Assert.Equal("decisions are disabled", error.Message);
        Assert.False(pageListWasRead);
    }

    [Fact]
    public async Task ChooseUsesLocalFakeDecisionEndpointAndOnlyReturnsSuggestion()
    {
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var oldEnabled = Environment.GetEnvironmentVariable("VISIOMCP_DECISIONS");
        var oldEndpoint = Environment.GetEnvironmentVariable("VISIOMCP_DECISION_ENDPOINT");
        var oldModel = Environment.GetEnvironmentVariable("VISIOMCP_DECISION_MODEL");
        var oldFormat = Environment.GetEnvironmentVariable("VISIOMCP_DECISION_FORMAT");
        var oldAuth = Environment.GetEnvironmentVariable("VISIOMCP_DECISION_AUTH");

        Environment.SetEnvironmentVariable("VISIOMCP_DECISIONS", "on");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_ENDPOINT", $"http://127.0.0.1:{port}/");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_MODEL", "fake-test-model");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_FORMAT", "decisions");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_AUTH", "none");

        try
        {
            var endpointTask = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
                var requestBody = await reader.ReadToEndAsync();
                var body = Encoding.UTF8.GetBytes(
                    """{"answers":[{"name":"q0","choice":"c0","confidence":0.99},{"name":"q1","choice":"c0","confidence":0.98}]}""");
                context.Response.StatusCode = (int)HttpStatusCode.OK;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
                return requestBody;
            });

            var suggestion = await PageDecisionService.ChooseAsync(
                "read the overview",
                PageDecisionService.DecisionKind,
                _ => Task.FromResult(new ServiceResponse
                {
                    Success = true,
                    Result = JsonSerializer.Serialize(new PageListResult
                    {
                        Success = true,
                        Pages = [new PageInfo { PageIndex = 1, Name = "Overview", ShapeCount = 2 }]
                    }, ServiceProtocol.JsonOptions)
                }));

            var request = await endpointTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("selected", suggestion.Outcome);
            Assert.Equal("1", suggestion.TargetPage);
            Assert.Equal("Overview", suggestion.TargetPageName);
            Assert.Equal("page.read", suggestion.Action);
            Assert.Equal("fake-test-model", suggestion.Model);
            Assert.Contains("Overview", request);
            Assert.DoesNotContain("Rectangle", request, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            listener.Close();
            Environment.SetEnvironmentVariable("VISIOMCP_DECISIONS", oldEnabled);
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_ENDPOINT", oldEndpoint);
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_MODEL", oldModel);
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_FORMAT", oldFormat);
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_AUTH", oldAuth);
        }
    }

    [Fact]
    public async Task ChoosePlanMapsEveryStepToTheResolvedPageAndAction()
    {
        var (suggestion, request) = await ChoosePlanWithFakeEndpointAsync(
            """{"answers":[{"name":"q0","choice":"c0","confidence":0.99},{"name":"q1","choice":"c0","confidence":0.98},{"name":"q2","choice":"c1","confidence":0.97},{"name":"q3","choice":"c0","confidence":0.96}],"usage":{"input_tokens":11,"output_tokens":5}}""",
            ["Read the overview", "Inspect the network"]);

        Assert.Equal("selected", suggestion.Outcome);
        Assert.Equal("fake-test-model", suggestion.Model);
        Assert.Equal(2, suggestion.Steps.Count);
        Assert.Equal(0, suggestion.Escalations);
        Assert.Equal(11, suggestion.InputTokens);
        Assert.Equal(5, suggestion.OutputTokens);

        var first = suggestion.Steps[0];
        Assert.Equal(1, first.Step);
        Assert.Equal("Read the overview", first.Text);
        Assert.Equal("selected", first.Outcome);
        Assert.Equal("1", first.TargetPage);
        Assert.Equal("Overview", first.TargetPageName);
        Assert.Equal("page-id-overview", first.TargetPageId);
        Assert.Equal("page.read", first.Action);
        Assert.Equal(0.99, first.TargetConfidence);
        Assert.Equal(0.98, first.ActionConfidence);
        Assert.Equal("fake-test-model", first.Model);

        var second = suggestion.Steps[1];
        Assert.Equal(2, second.Step);
        Assert.Equal("Inspect the network", second.Text);
        Assert.Equal("selected", second.Outcome);
        Assert.Equal("2", second.TargetPage);
        Assert.Equal("Network", second.TargetPageName);
        Assert.Equal("page-id-network", second.TargetPageId);
        Assert.Equal("page.read", second.Action);
        Assert.Equal(0.97, second.TargetConfidence);
        Assert.Equal(0.96, second.ActionConfidence);
        Assert.Contains("Inspect the network", request);
    }

    [Fact]
    public async Task ChoosePlanReturnsPartialAndOmitsUnselectedStepTarget()
    {
        var (suggestion, _) = await ChoosePlanWithFakeEndpointAsync(
            """{"answers":[{"name":"q0","choice":"c0","confidence":0.99},{"name":"q1","choice":"c0","confidence":0.98},{"name":"q2","choice":"c1","confidence":0.74},{"name":"q3","choice":"c0","confidence":0.99}]}""",
            ["Read the overview", "Inspect the network"]);

        Assert.Equal("partial", suggestion.Outcome);
        Assert.Equal("selected", suggestion.Steps[0].Outcome);
        Assert.Equal("abstained", suggestion.Steps[1].Outcome);
        Assert.Null(suggestion.Steps[1].TargetPage);
        Assert.Null(suggestion.Steps[1].TargetPageName);
        Assert.Null(suggestion.Steps[1].TargetPageId);
        Assert.Null(suggestion.Steps[1].Action);
        Assert.Equal(0.74, suggestion.Steps[1].TargetConfidence);
    }

    [Fact]
    public async Task InvalidPlanStepsAreRejectedBeforeReadingPagesOrCallingModel()
    {
        var pageListWasRead = false;
        var decisionGateWasChecked = false;

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            PageDecisionService.ChoosePlanAsync(
                "update the diagram",
                PageDecisionService.DecisionKind,
                ["Read the overview", " "],
                _ =>
                {
                    pageListWasRead = true;
                    throw new InvalidOperationException("The page list should not be read.");
                },
                _ => decisionGateWasChecked = true));

        Assert.Contains("1-200 characters", error.Message);
        Assert.False(pageListWasRead);
        Assert.False(decisionGateWasChecked);
        Assert.Throws<ArgumentException>(() => ChooseCommand.ParseSteps("""["Read overview",42]"""));
        Assert.Throws<ArgumentException>(() => ChooseCommand.ParseSteps("[]"));
        Assert.Throws<ArgumentException>(() => ChooseCommand.ParseSteps("""[{"text":"Rename overview","args":{"pageIndex":1}}]"""));
        var objectSteps = ChooseCommand.ParseSteps("""[{"text":"Rename overview","args":{"name":"Final"}}]""");
        Assert.Equal("Rename overview", Assert.Single(objectSteps).Text);
        Assert.Equal("Final", objectSteps[0].Args!["name"].GetString());
    }

    [Fact]
    public async Task ExecuteDoesNotRunWhenAnyStepAbstains()
    {
        var executedCommands = new List<string>();
        var answer = """
            {"answers":[
              {"name":"q0","choice":"c0","confidence":0.99},
              {"name":"q1","choice":"c0","confidence":0.99},
              {"name":"q2","choice":"c1","confidence":0.99},
              {"name":"q3","choice":"c0","confidence":0.60}
            ]}
            """;

        var (suggestion, _) = await ChoosePlanWithFakeEndpointAsync(
            answer,
            ["Read the overview", "Read the network"],
            execute: true,
            executeAction: (command, _, _) =>
            {
                executedCommands.Add(command);
                return Task.FromResult(new ServiceResponse
                {
                    Success = true,
                    Result = """{"success":true,"action":"read"}"""
                });
            });

        Assert.Empty(executedCommands);
        Assert.False(suggestion.Success);
        Assert.False(suggestion.Steps[0].Executed);
        Assert.False(suggestion.Steps[1].Executed);
        Assert.Equal("abstained", suggestion.Steps[1].Outcome);
        Assert.Contains("step 2 abstained", suggestion.Steps[1].Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutePrevalidatesEverySelectedStepBeforeRunningAnyAction()
    {
        var executedCommands = new List<string>();
        var answer = """
            {"answers":[
              {"name":"q0","choice":"c0","confidence":0.99},
              {"name":"q1","choice":"c0","confidence":0.99},
              {"name":"q2","choice":"c1","confidence":0.99},
              {"name":"q3","choice":"c1","confidence":0.99}
            ]}
            """;

        var (suggestion, _) = await ChoosePlanWithFakeEndpointAsync(
            answer,
            ["Read the overview", "Rename the network"],
            execute: true,
            executeAction: (command, _, _) =>
            {
                executedCommands.Add(command);
                return Task.FromResult(new ServiceResponse { Success = true });
            });

        Assert.Empty(executedCommands);
        Assert.False(suggestion.Success);
        Assert.False(suggestion.Steps[0].Executed);
        Assert.False(suggestion.Steps[1].Executed);
        Assert.Contains("Argument 'name' is required", suggestion.Steps[1].Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteStopsAfterTheFirstFailedAction()
    {
        var executedCommands = new List<string>();
        var answer = """
            {"answers":[
              {"name":"q0","choice":"c0","confidence":0.99},
              {"name":"q1","choice":"c2","confidence":0.99},
              {"name":"q2","choice":"c1","confidence":0.99},
              {"name":"q3","choice":"c1","confidence":0.99}
            ]}
            """;

        var (suggestion, _) = await ChoosePlanWithFakeEndpointAsync(
            answer,
            [
                new PageDecisionStepInput("Delete the overview"),
                new PageDecisionStepInput("Rename the network", new Dictionary<string, JsonElement>
                {
                    ["name"] = JsonSerializer.SerializeToElement("Final")
                })
            ],
            execute: true,
            executeAction: (command, _, _) =>
            {
                executedCommands.Add(command);
                return Task.FromResult(new ServiceResponse
                {
                    Success = false,
                    ErrorMessage = "The action failed."
                });
            });

        Assert.Equal(["page.delete"], executedCommands);
        Assert.True(suggestion.Steps[0].Executed);
        Assert.Equal("The action failed.", suggestion.Steps[0].Error);
        Assert.False(suggestion.Steps[1].Executed);
        Assert.Null(suggestion.Steps[1].Error);
    }

    [Fact]
    public async Task ExecuteResolvesPageIndexAgainAfterEarlierDelete()
    {
        var currentPages = new PageListResult
        {
            Success = true,
            Pages =
            [
                new PageInfo { PageIndex = 1, PageId = "page-id-overview", Name = "Overview" },
                new PageInfo { PageIndex = 2, PageId = "page-id-network", Name = "Network" }
            ]
        };
        var executionRequests = new List<(string Command, Dictionary<string, JsonElement> Args)>();
        var steps = new[]
        {
            new PageDecisionStepInput("Delete the overview"),
            new PageDecisionStepInput("Rename the network", new Dictionary<string, JsonElement>
            {
                ["name"] = JsonSerializer.SerializeToElement("Renamed Network")
            })
        };
        var answer = """
            {"answers":[
              {"name":"q0","choice":"c0","confidence":0.99},
              {"name":"q1","choice":"c2","confidence":0.99},
              {"name":"q2","choice":"c1","confidence":0.99},
              {"name":"q3","choice":"c1","confidence":0.99}
            ]}
            """;

        var (suggestion, request) = await ChoosePlanWithFakeEndpointAsync(
            answer,
            steps,
            execute: true,
            readPages: _ => Task.FromResult(new ServiceResponse
            {
                Success = true,
                Result = JsonSerializer.Serialize(currentPages, ServiceProtocol.JsonOptions)
            }),
            executeAction: (command, args, _) =>
            {
                var copiedArgs = args.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                executionRequests.Add((command, copiedArgs));
                if (command == "page.delete")
                {
                    currentPages.Pages.RemoveAt(0);
                    currentPages.Pages[0].PageIndex = 1;
                }

                return Task.FromResult(new ServiceResponse
                {
                    Success = true,
                    Result = JsonSerializer.Serialize(new { success = true, action = command })
                });
            });

        Assert.Equal(2, executionRequests.Count);
        Assert.Equal("page.delete", executionRequests[0].Command);
        Assert.Equal(1, executionRequests[0].Args["pageIndex"].GetInt32());
        Assert.Equal("page.set-name", executionRequests[1].Command);
        Assert.Equal(1, executionRequests[1].Args["pageIndex"].GetInt32());
        Assert.Equal("Renamed Network", executionRequests[1].Args["name"].GetString());
        Assert.All(suggestion.Steps, step => Assert.True(step.Executed));
        Assert.Contains("Network", request);
        Assert.DoesNotContain("Renamed Network", request);
        Assert.All(suggestion.Steps, step => Assert.Equal("fake-test-model", step.Model));
        Assert.Equal("page.set-name", suggestion.Steps[1].Action);
    }

    private static async Task<(PageDecisionPlanSuggestion Suggestion, string Request)> ChoosePlanWithFakeEndpointAsync(
        string answer,
        IReadOnlyList<string> steps,
        double threshold = 0.75,
        bool execute = false,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>>? executeAction = null)
    {
        return await ChoosePlanWithFakeEndpointAsync(
            answer,
            steps.Select(step => new PageDecisionStepInput(step)).ToArray(),
            threshold,
            execute,
            readPages: null,
            executeAction: executeAction).ConfigureAwait(false);
    }

    private static async Task<(PageDecisionPlanSuggestion Suggestion, string Request)> ChoosePlanWithFakeEndpointAsync(
        string answer,
        IReadOnlyList<PageDecisionStepInput> steps,
        double threshold = 0.75,
        bool execute = false,
        Func<CancellationToken, Task<ServiceResponse>>? readPages = null,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>>? executeAction = null)
    {
        using var portReservation = new TcpListener(IPAddress.Loopback, 0);
        portReservation.Start();
        var port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
        portReservation.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var environmentNames = new[]
        {
            "VISIOMCP_DECISIONS",
            "VISIOMCP_DECISION_ENDPOINT",
            "VISIOMCP_DECISION_MODEL",
            "VISIOMCP_DECISION_FORMAT",
            "VISIOMCP_DECISION_AUTH",
            "VISIOMCP_DECISION_ESCALATE"
        };
        var originalValues = environmentNames.ToDictionary(
            name => name,
            name => Environment.GetEnvironmentVariable(name),
            StringComparer.Ordinal);

        Environment.SetEnvironmentVariable("VISIOMCP_DECISIONS", "on");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_ENDPOINT", $"http://127.0.0.1:{port}/");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_MODEL", "fake-test-model");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_FORMAT", "decisions");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_AUTH", "none");
        Environment.SetEnvironmentVariable("VISIOMCP_DECISION_ESCALATE", "none");

        try
        {
            var endpointTask = Task.Run(async () =>
            {
                var context = await listener.GetContextAsync();
                using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
                var requestBody = await reader.ReadToEndAsync();
                var body = Encoding.UTF8.GetBytes(answer);
                context.Response.StatusCode = (int)HttpStatusCode.OK;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
                return requestBody;
            });

            var suggestion = await PageDecisionService.ChoosePlanAsync(
                "Update the diagram in the requested order",
                PageDecisionService.DecisionKind,
                steps,
                readPages ?? (_ => Task.FromResult(new ServiceResponse
                {
                    Success = true,
                    Result = JsonSerializer.Serialize(new PageListResult
                    {
                        Success = true,
                        Pages =
                        [
                            new PageInfo { PageIndex = 1, PageId = "page-id-overview", Name = "Overview", ShapeCount = 2 },
                            new PageInfo { PageIndex = 2, PageId = "page-id-network", Name = "Network", ShapeCount = 3 }
                        ]
                    }, ServiceProtocol.JsonOptions)
                })),
                _ => { },
                threshold: threshold,
                execute: execute,
                executeAction: executeAction);

            var request = await endpointTask.WaitAsync(TimeSpan.FromSeconds(10));
            return (suggestion, request);
        }
        finally
        {
            listener.Close();
            foreach (var (name, value) in originalValues)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
