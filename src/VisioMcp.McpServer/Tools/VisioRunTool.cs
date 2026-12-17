using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using ModelContextProtocol.Server;
using VisioMcp.Service.Decisions;

namespace VisioMcp.McpServer.Tools;

[McpServerToolType]
public static class VisioRunTool
{
    [McpServerTool(Name = "visio_run", Title = "Run Visio Page Steps", Destructive = true)]
    [Description("Run 1-20 caller-written steps one at a time in the active session: each step reads the current page list, "
        + "picks one page and page action (the same candidates as visio_choose) and executes it with that step's args. "
        + "Each step may be a string or {text,args} object; args are action parameters, are not shown to the model, are validated against the chosen action and must not include pageIndex. "
        + "Outcome is completed, abstained, stuck (same page and action again on an unchanged page list), stale (the page vanished twice) or failed; completed steps are kept. "
        + "Decision features are disabled unless VISIOMCP_DECISIONS=on. Cloud endpoints require the explicit allow_cloud=true opt-in. "
        + "The result includes timingsMs (observe, decide, act, total).")]
    public static async Task<string> Run(
        [Description("Active Visio session ID from file(open) or file(create)")]
        string session_id,
        [Description("The overall goal the steps work towards")]
        string goal,
        [Description("Ordered steps (1-20 strings or {text,args} objects; each text is 1-200 characters). Only text is sent to the decision model.")]
        JsonElement[] steps,
        [Description("Explicitly allow a configured cloud decision endpoint")]
        bool allow_cloud = false,
        [Description("Minimum confidence required to act on a step")]
        double threshold = 0.75,
        [Description("Optional decision model or preset (ms11, luna) for this call only")]
        string? model = null,
        [Description("Optional GitHub login whose gh token is used for this call only")]
        string? account = null,
        [Description("Optional escalation for this call only: auto, luna, ms11, none, or a model identifier")]
        string? escalate = null,
        [Description("Cancellation token for the current tool call")]
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(session_id))
            return VisioToolsBase.SerializeToolError("run", null, new ArgumentException("session_id is required."));

        if (string.IsNullOrWhiteSpace(goal))
            return VisioToolsBase.SerializeToolError("run", null, new ArgumentException("goal is required."));

        if (steps is null)
            return VisioToolsBase.SerializeToolError("run", null, new ArgumentException("steps are required."));

        try
        {
            var runSteps = PageDecisionService.ParseRunSteps(JsonSerializer.SerializeToElement(steps));
            using var scope = LocalDecision.Override(model, account, escalate);
            var result = await PageDecisionService.RunAsync(
                goal,
                runSteps,
                token => VisioMcp.McpServer.ServiceBridge.ServiceBridge.SendAsync(
                    "page.list",
                    session_id,
                    cancellationToken: token),
                (command, args, token) => VisioMcp.McpServer.ServiceBridge.ServiceBridge.SendAsync(
                    command,
                    session_id,
                    args,
                    cancellationToken: token),
                allow_cloud,
                threshold,
                cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(result, VisioToolsBase.JsonOptions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return VisioToolsBase.SerializeToolError("run", null, ex);
        }
    }
}
