using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LocalDecisions;
using VisioMcp.CLI.Commands;
using VisioMcp.CLI.Tests.Helpers;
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
        Assert.Equal(["collect", "decide", "total"], suggestion.TimingsMs.Keys.Order(StringComparer.Ordinal));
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
        Assert.Equal(["collect", "decide", "execute", "total"], suggestion.TimingsMs.Keys.Order(StringComparer.Ordinal));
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

    [Fact]
    public async Task ChooseAppliesTheRequestModelOverrideAndReportsTimings()
    {
        using var endpoint = new FakeDecisionEndpoint(
            """{"answers":[{"name":"q0","choice":"c0","confidence":0.99},{"name":"q1","choice":"c0","confidence":0.98}]}""");
        PageDecisionSuggestion suggestion;
        using (LocalDecision.Override(model: "override-model"))
        {
            suggestion = await PageDecisionService.ChooseAsync(
                "read the overview",
                PageDecisionService.DecisionKind,
                ReadPages(TwoPages()),
                _ => { });
        }

        Assert.Equal("selected", suggestion.Outcome);
        Assert.Equal("override-model", suggestion.Model);
        Assert.Contains("override-model", Assert.Single(endpoint.Requests), StringComparison.Ordinal);
        Assert.Contains("page.layout-page: automatically lay out (arrange) all shapes on a page", endpoint.Requests[0], StringComparison.Ordinal);
        Assert.Equal(["collect", "decide", "total"], suggestion.TimingsMs.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RunObservesChooseCandidatesAndExecutesEachStepWithItsArgs()
    {
        using var endpoint = new FakeDecisionEndpoint(
            """{"answers":[{"name":"q0","choice":"c0","confidence":0.99},{"name":"q1","choice":"c2","confidence":0.99}]}""",
            """{"answers":[{"name":"q0","choice":"c0","confidence":0.99},{"name":"q1","choice":"c1","confidence":0.99}]}""");
        var pages = TwoPages();
        var executions = new List<(string Command, Dictionary<string, JsonElement> Args)>();

        var result = await PageDecisionService.RunAsync(
            "Tidy the diagram",
            [
                new PageDecisionStepInput("Delete the overview"),
                new PageDecisionStepInput("Rename the network", new Dictionary<string, JsonElement>
                {
                    ["name"] = JsonSerializer.SerializeToElement("Final")
                })
            ],
            ReadPages(pages),
            (command, args, _) =>
            {
                executions.Add((command, args.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)));
                if (command == "page.delete")
                {
                    pages.Pages.RemoveAt(0);
                    pages.Pages[0].PageIndex = 1;
                }

                return Task.FromResult(new ServiceResponse { Success = true, Result = """{"success":true}""" });
            },
            _ => { });

        Assert.Equal("completed", result.Outcome);
        Assert.Equal(2, result.CompletedSteps);
        Assert.Equal(["page.delete", "page.set-name"], executions.Select(execution => execution.Command));
        Assert.Equal(1, executions[0].Args["pageIndex"].GetInt32());
        Assert.Equal(1, executions[1].Args["pageIndex"].GetInt32());
        Assert.Equal("Final", executions[1].Args["name"].GetString());
        Assert.Equal(2, endpoint.Requests.Length);
        Assert.Contains("Page 1: Overview (2 shapes)", endpoint.Requests[0], StringComparison.Ordinal);
        Assert.Contains("Page 2: Network (3 shapes)", endpoint.Requests[0], StringComparison.Ordinal);
        Assert.Contains("Page 1: Network (3 shapes)", endpoint.Requests[1], StringComparison.Ordinal);
        Assert.DoesNotContain("Page 1: Overview", endpoint.Requests[1], StringComparison.Ordinal);
        Assert.All(endpoint.Requests, request => Assert.DoesNotContain("Final", request, StringComparison.Ordinal));
        Assert.Equal(["act", "decide", "observe", "total"], result.TimingsMs.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RunReportsStaleWhenTheChosenPageDisappearsAgainAfterReobserving()
    {
        var answer = """{"answers":[{"name":"q0","choice":"c0","confidence":0.99},{"name":"q1","choice":"c0","confidence":0.99}]}""";
        using var endpoint = new FakeDecisionEndpoint(answer, answer);
        var reads = 0;
        var executed = false;

        var result = await PageDecisionService.RunAsync(
            "Inspect the diagram",
            [new PageDecisionStepInput("Read the overview")],
            _ =>
            {
                // Observation sees the page; the re-read right before the action no longer does.
                var name = ++reads % 2 == 1 ? "Overview" : "Archive";
                return ReadPages(new PageListResult
                {
                    Success = true,
                    Pages = [new PageInfo { PageIndex = 1, PageId = $"page-id-{name}", Name = name }]
                })(CancellationToken.None);
            },
            (_, _, _) =>
            {
                executed = true;
                return Task.FromResult(new ServiceResponse { Success = true });
            },
            _ => { });

        Assert.Equal("stale", result.Outcome);
        Assert.Equal("stale", Assert.Single(result.Steps).Outcome);
        Assert.False(executed);
        Assert.Equal(2, endpoint.Requests.Length);
        Assert.Equal(4, reads);
    }

    [Fact]
    public async Task RunReportsFailedWhenThePageActionFails()
    {
        using var endpoint = new FakeDecisionEndpoint(
            """{"answers":[{"name":"q0","choice":"c1","confidence":0.99},{"name":"q1","choice":"c1","confidence":0.99}]}""");

        var result = await PageDecisionService.RunAsync(
            "Tidy the diagram",
            [
                new PageDecisionStepInput("Rename the network", new Dictionary<string, JsonElement>
                {
                    ["name"] = JsonSerializer.SerializeToElement("Final")
                }),
                new PageDecisionStepInput("Read the overview")
            ],
            ReadPages(TwoPages()),
            (_, _, _) => Task.FromResult(new ServiceResponse { Success = false, ErrorMessage = "The action failed." }),
            _ => { });

        Assert.Equal("failed", result.Outcome);
        Assert.Equal(0, result.CompletedSteps);
        var step = Assert.Single(result.Steps);
        Assert.Equal("page.set-name", step.Action);
        Assert.Equal("The action failed.", step.Error);
    }

    [Fact]
    public async Task VerifySendsTheChooseCandidatesAsDocumentState()
    {
        using var endpoint = new FakeDecisionEndpoint(
            """{"answers":[{"name":"verified","probability":0.95}],"usage":{"input_tokens":7,"output_tokens":2}}""");

        var result = await PageDecisionService.VerifyAsync(
            "a page named Network exists",
            ReadPages(TwoPages()),
            _ => { });

        Assert.Equal("verified", result.Outcome);
        Assert.Equal(0.95, result.Probability);
        Assert.Equal("fake-test-model", result.Model);
        Assert.Equal(7, result.InputTokens);
        var request = Assert.Single(endpoint.Requests);
        Assert.Contains("observed document state", request, StringComparison.Ordinal);
        Assert.Contains("Page 2: Network (3 shapes)", request, StringComparison.Ordinal);
        Assert.Equal(["collect", "decide", "total"], result.TimingsMs.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            """{"pages":["Page 1: Overview (2 shapes)","Page 2: Network (3 shapes)"]}""",
            PageDecisionService.BuildObservedState(PageDecisionService.BuildTargets(TwoPages())));
    }

    [Fact]
    public async Task RunAndVerifyCheckTheDecisionGateBeforeReadingPages()
    {
        var pagesWereRead = false;
        Task<ServiceResponse> Read(CancellationToken token)
        {
            pagesWereRead = true;
            return ReadPages(TwoPages())(token);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => PageDecisionService.RunAsync(
            "Tidy the diagram",
            [new PageDecisionStepInput("Read the overview")],
            Read,
            (_, _, _) => Task.FromResult(new ServiceResponse { Success = true }),
            _ => throw new InvalidOperationException("decisions are disabled")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PageDecisionService.VerifyAsync(
            "a page named Network exists",
            Read,
            _ => throw new InvalidOperationException("decisions are disabled")));

        Assert.False(pagesWereRead);
    }

    [Fact]
    public void RunStepsAcceptTwentyStepsAndRejectPageIndexOrMixedSources()
    {
        static JsonElement Steps(int count) =>
            JsonSerializer.SerializeToElement(Enumerable.Range(1, count).Select(index => $"Step {index}"));

        Assert.Equal(LocalDecision.MaxRunSteps, PageDecisionService.ParseRunSteps(Steps(LocalDecision.MaxRunSteps)).Count);
        Assert.Throws<ArgumentException>(() => PageDecisionService.ParseRunSteps(Steps(LocalDecision.MaxRunSteps + 1)));
        Assert.Throws<ArgumentException>(() => PageDecisionService.ParseRunSteps(
            JsonSerializer.SerializeToElement(new[] { new { text = "Rename", args = new { pageIndex = 1 } } })));

        var fromStdin = RunCommand.ResolveSteps(
            null,
            "-",
            new StringReader("""[{"text":"Rename the network","args":{"name":"Final"}},"Read the overview"]"""));
        Assert.Equal(["Rename the network", "Read the overview"], fromStdin.Select(step => step.Text));
        Assert.Equal("Final", fromStdin[0].Args!["name"].GetString());
        Assert.Equal(["One", "Two"], RunCommand.ResolveSteps(["One", "Two"], null, TextReader.Null).Select(step => step.Text));
        Assert.Throws<ArgumentException>(() => RunCommand.ResolveSteps(["One"], "-", TextReader.Null));
        Assert.Throws<ArgumentException>(() => RunCommand.ResolveSteps(null, null, TextReader.Null));
        Assert.Equal(
            ["run", "--goal", "g", "--steps-json=-", "--threshold", "0.8"],
            RunCommand.NormalizeStdinArguments(["run", "--goal", "g", "--steps-json", "-", "--threshold", "0.8"]));
        Assert.Equal(["run", "--steps-json", "plan.json"], RunCommand.NormalizeStdinArguments(["run", "--steps-json", "plan.json"]));
    }

    [Theory]
    [InlineData("--step inspect", "--allowed")]
    [InlineData("--steps-json missing.json", "--allowed")]
    [InlineData("", "Decisions are off")]
    public async Task AllowedRunRejectsStepSourcesAndHonorsDisabledDecisions(string extra, string expected)
    {
        const string allowed = """[{"label":"Set title","action":"text.set","args":{"pageIndex":1,"shapeName":"Rectangle.2","text":"Local title"}}]""";
        var escaped = allowed.Replace("\"", "\\\"", StringComparison.Ordinal);
        var (process, response) = await CliProcessHelper.RunJsonAsync(
            $"run -s test --goal label --allowed \"{escaped}\" {extra}",
            environmentVariables: new Dictionary<string, string>
            {
                ["VISIOMCP_DECISIONS"] = "off",
                ["VISIOMCP_DECISION_CONFIG"] = Path.Combine(AppContext.BaseDirectory, "missing-decision-config.json")
            });

        using (response)
        {
            Assert.Equal(1, process.ExitCode);
            Assert.Contains(expected, response.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("shape.delete", """{"pageIndex":1,"shapeName":"A"}""")]
    [InlineData("text.set", """{"pageIndex":0,"shapeName":"A","text":"B"}""")]
    [InlineData("text.set", """{"pageIndex":"1","shapeName":"A","text":"B"}""")]
    [InlineData("text.set", """{"pageIndex":1,"shapeName":" ","text":"B"}""")]
    [InlineData("text.set", """{"pageIndex":1,"shapeName":"A","text":"B","sessionId":"other"}""")]
    [InlineData("text.set", """{"pageIndex":1,"shapeName":"A","shapeName":"B","text":"C"}""")]
    [InlineData("text.set", """{"pageIndex":1,"shapeName":"A","text":true}""")]
    [InlineData("shape.set-alt-text", """{"pageIndex":1,"shapeName":"A"}""")]
    [InlineData("shape.set-fill", """{"pageIndex":1,"shapeName":"A","colorHex":"#ZZ9911"}""")]
    public void AllowedRunRequiresExactTargetsAndValues(string action, string args)
    {
        var item = new AllowedAction("Label", action, JsonSerializer.Deserialize<JsonElement>(args));
        Assert.Throws<ArgumentException>(() => ShapeDecisionService.Validate(item));
    }

    [Theory]
    [InlineData("text.set", "text", "Local title")]
    [InlineData("shape.set-alt-text", "altText", "Local description")]
    [InlineData("shape.set-fill", "colorHex", "#00aACC")]
    public async Task AllowedRunDispatchesOnlyTheApprovedOperation(string action, string key, string value)
    {
        var args = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["pageIndex"] = 3,
            ["shapeName"] = "Rectangle.7",
            [key] = value
        });
        var item = new AllowedAction("Public label", action, args);
        ShapeDecisionService.Validate(item);
        using var cancellation = new CancellationTokenSource();

        var result = await ShapeDecisionService.ExecuteAsync(item, (command, sent, token) =>
        {
            Assert.Equal(action, command);
            Assert.True(JsonElement.DeepEquals(args, JsonSerializer.SerializeToElement(sent)));
            Assert.Equal(cancellation.Token, token);
            return Task.FromResult(new ServiceResponse { Success = true, Result = """{"success":true,"message":"Done"}""" });
        }, cancellation.Token);

        Assert.Equal("Done", Assert.IsType<OperationResult>(result).Message);
    }

    [Fact]
    public async Task AllowedRunTreatsAnUnsuccessfulOperationAsFailureEvenWhenTransportSucceeded()
    {
        var item = new AllowedAction("Set title", "text.set",
            JsonSerializer.SerializeToElement(new { pageIndex = 1, shapeName = "Rectangle.2", text = "Start" }));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ShapeDecisionService.ExecuteAsync(
            item,
            (_, _, _) => Task.FromResult(new ServiceResponse
            {
                Success = true,
                Result = """{"success":false,"errorMessage":"Missing shape"}"""
            }),
            CancellationToken.None));

        Assert.Equal("Missing shape", error.Message);
    }

    private static PageListResult TwoPages() => new()
    {
        Success = true,
        Pages =
        [
            new PageInfo { PageIndex = 1, PageId = "page-id-overview", Name = "Overview", ShapeCount = 2 },
            new PageInfo { PageIndex = 2, PageId = "page-id-network", Name = "Network", ShapeCount = 3 }
        ]
    };

    private static Func<CancellationToken, Task<ServiceResponse>> ReadPages(PageListResult pages) =>
        _ => Task.FromResult(new ServiceResponse
        {
            Success = true,
            Result = JsonSerializer.Serialize(pages, ServiceProtocol.JsonOptions)
        });

    /// <summary>Loopback decision endpoint that answers requests in order and records their bodies.</summary>
    private sealed class FakeDecisionEndpoint : IDisposable
    {
        private static readonly string[] EnvironmentNames =
        [
            "VISIOMCP_DECISIONS",
            "VISIOMCP_DECISION_ENDPOINT",
            "VISIOMCP_DECISION_MODEL",
            "VISIOMCP_DECISION_FORMAT",
            "VISIOMCP_DECISION_AUTH",
            "VISIOMCP_DECISION_ESCALATE",
            "VISIOMCP_DECISION_CONFIG"
        ];

        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, string?> _originalValues;
        private readonly List<string> _requests = [];

        public FakeDecisionEndpoint(params string[] answers)
        {
            using var portReservation = new TcpListener(IPAddress.Loopback, 0);
            portReservation.Start();
            var port = ((IPEndPoint)portReservation.LocalEndpoint).Port;
            portReservation.Stop();

            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _originalValues = EnvironmentNames.ToDictionary(
                name => name,
                name => Environment.GetEnvironmentVariable(name),
                StringComparer.Ordinal);
            Environment.SetEnvironmentVariable("VISIOMCP_DECISIONS", "on");
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_ENDPOINT", $"http://127.0.0.1:{port}/");
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_MODEL", "fake-test-model");
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_FORMAT", "decisions");
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_AUTH", "none");
            Environment.SetEnvironmentVariable("VISIOMCP_DECISION_ESCALATE", "none");
            Environment.SetEnvironmentVariable(
                "VISIOMCP_DECISION_CONFIG",
                Path.Combine(AppContext.BaseDirectory, $"missing-decision-config-{Guid.NewGuid():N}.json"));

            _ = Task.Run(async () =>
            {
                foreach (var answer in answers)
                {
                    var context = await _listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
                    var requestBody = await reader.ReadToEndAsync();
                    lock (_requests)
                        _requests.Add(requestBody);
                    var body = Encoding.UTF8.GetBytes(answer);
                    context.Response.StatusCode = (int)HttpStatusCode.OK;
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body);
                    context.Response.Close();
                }
            });
        }

        public string[] Requests
        {
            get
            {
                lock (_requests)
                    return _requests.ToArray();
            }
        }

        public void Dispose()
        {
            _listener.Close();
            foreach (var (name, value) in _originalValues)
                Environment.SetEnvironmentVariable(name, value);
        }
    }
}
