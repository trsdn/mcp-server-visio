using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using ModelContextProtocol.Server;
using VisioMcp.Service.Decisions;

namespace VisioMcp.McpServer.Tools;

[McpServerToolType]
public static class VisioChooseTool
{
    [McpServerTool(Name = "visio_choose", Title = "Suggest Visio Page Action")]
    [Description("Suggest a target page and page action for a goal using the active session. "
        + "By default it returns suggestions only; set execute=true with plan steps to execute selected steps in order. "
        + "Decision features are disabled unless VISIOMCP_DECISIONS=on. "
        + "Optional plan steps are all resolved against the document state before the plan runs; page indexes can shift after edits, so prefer page names or IDs. "
        + "Each step may be a string or {text,args} object; args are action parameters, are not shown to the model, and must not include pageIndex. "
        + "Execution requires every step selected and its args valid before doing anything; it re-resolves the current page index before each action and stops on the first failure. "
        + "Cloud endpoints require the explicit allow_cloud=true opt-in. "
        + "Optional model, account and escalate override the decision settings for this call only. "
        + "The result includes timingsMs (collect, decide, execute when executing, total).")]
    public static async Task<string> Choose(
        [Description("Active Visio session ID from file(open) or file(create)")]
        string session_id,
        [Description("The page operation you want to perform")]
        string goal,
        [Description("Explicitly allow a configured cloud decision endpoint")]
        bool allow_cloud = false,
        [Description("Minimum confidence required for a selected suggestion")]
        double threshold = 0.75,
        [Description("Optional ordered plan steps (1-10 strings or {text,args} objects; each text is 1-200 characters). Only text is sent to the decision model.")]
        JsonElement[]? steps = null,
        [Description("Execute the plan only if every step is selected and its args validate; requires steps and stops on the first failure.")]
        bool execute = false,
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
        {
            return VisioToolsBase.SerializeToolError(
                "choose",
                null,
                new ArgumentException("session_id is required."));
        }

        if (string.IsNullOrWhiteSpace(goal))
        {
            return VisioToolsBase.SerializeToolError(
                "choose",
                null,
                new ArgumentException("goal is required."));
        }

        try
        {
            using var scope = LocalDecision.Override(model, account, escalate);
            if (steps is null)
            {
                if (execute)
                    throw new ArgumentException("execute requires plan steps.");

                var suggestion = await PageDecisionService.ChooseAsync(
                    goal,
                    PageDecisionService.DecisionKind,
                    token => VisioMcp.McpServer.ServiceBridge.ServiceBridge.SendAsync(
                        "page.list",
                        session_id,
                        cancellationToken: token),
                    allow_cloud,
                    threshold,
                    cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(suggestion, VisioToolsBase.JsonOptions);
            }

            var planSteps = PageDecisionService.ParseSteps(JsonSerializer.SerializeToElement(steps));
            var plan = await PageDecisionService.ChoosePlanAsync(
                goal,
                PageDecisionService.DecisionKind,
                planSteps,
                token => VisioMcp.McpServer.ServiceBridge.ServiceBridge.SendAsync(
                    "page.list",
                    session_id,
                    cancellationToken: token),
                allow_cloud,
                threshold,
                execute,
                (command, args, token) => VisioMcp.McpServer.ServiceBridge.ServiceBridge.SendAsync(
                    command,
                    session_id,
                    args,
                    cancellationToken: token),
                cancellationToken).ConfigureAwait(false);

            return JsonSerializer.Serialize(plan, VisioToolsBase.JsonOptions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return VisioToolsBase.SerializeToolError("choose", null, ex);
        }
    }
}
