using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using ModelContextProtocol.Server;
using VisioMcp.Service;
using VisioMcp.Service.Decisions;

namespace VisioMcp.McpServer.Tools;

[McpServerToolType]
public static class VisioRunTool
{
    [McpServerTool(Name = "visio_run", Title = "Run Visio Page Steps or Approved Shape Edits", Destructive = true)]
    [Description("Execute exactly one of steps or allowed in the active session. Each ordered step reads the page list, "
        + "picks a page and action as in visio_choose and executes it with the step's local args (never pageIndex). "
        + "Instead, allowed lets the model choose the order of complete approved shape edits, each at most once, and finish early. "
        + "All allowed edits are validated first, without discovery. Only the goal, public labels, action names and completion history go to the decision model. "
        + "Outcome is completed, abstained, stuck (same page and action again on an unchanged page list), stale (the page vanished twice) or failed; completed steps are kept. "
        + "Enable decisions in settings or with VISIOMCP_DECISIONS=on. Cloud endpoints require the explicit allow_cloud=true opt-in. "
        + "The result includes timingsMs (observe, decide, act, total).")]
    public static async Task<string> Run(
        [Description("Active Visio session ID from file(open) or file(create)")]
        string session_id,
        [Description("The overall goal the steps work towards")]
        string goal,
        [Description("Ordered steps (1-20 strings or {text,args} objects; each text is 1-200 characters). Only text is sent to the decision model.")]
        JsonElement[]? steps = null,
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
        [Description("1-20 {label,action,args} objects with unique public labels (1-200 characters). Exact local args: positive pageIndex, shapeName and text (text.set), altText (shape.set-alt-text) or colorHex (shape.set-fill, #RRGGBB).")]
        JsonElement[]? allowed = null,
        [Description("Cancellation token for the current tool call")]
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(session_id))
            return VisioToolsBase.SerializeToolError("run", null, new ArgumentException("session_id is required."));

        if (string.IsNullOrWhiteSpace(goal))
            return VisioToolsBase.SerializeToolError("run", null, new ArgumentException("goal is required."));

        if ((steps is null) == (allowed is null))
            return VisioToolsBase.SerializeToolError("run", null, new ArgumentException("Provide exactly one of steps or allowed."));

        try
        {
            Task<ServiceResponse> ExecuteActionAsync(string command, IReadOnlyDictionary<string, JsonElement> args, CancellationToken token) =>
                VisioMcp.McpServer.ServiceBridge.ServiceBridge.SendAsync(command, session_id, args, cancellationToken: token);

            using var scope = LocalDecision.Override(model, account, escalate);
            var result = allowed is not null
                ? await ShapeDecisionService.RunAllowedAsync(
                    goal, JsonSerializer.Serialize(allowed), ExecuteActionAsync, allow_cloud, threshold, cancellationToken).ConfigureAwait(false)
                : await PageDecisionService.RunAsync(
                    goal,
                    PageDecisionService.ParseRunSteps(JsonSerializer.SerializeToElement(steps)),
                    token => VisioMcp.McpServer.ServiceBridge.ServiceBridge.SendAsync(
                        "page.list", session_id, cancellationToken: token),
                    ExecuteActionAsync,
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
