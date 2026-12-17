using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using ModelContextProtocol.Server;
using VisioMcp.Service.Decisions;

namespace VisioMcp.McpServer.Tools;

[McpServerToolType]
public static class VisioVerifyTool
{
    [McpServerTool(Name = "visio_verify", Title = "Verify Visio Page State", ReadOnly = true)]
    [Description("Check whether an expectation holds for the current page list of the active session (page names and shape counts, "
        + "the same candidates visio_choose reads; page contents are not read). "
        + "Outcome is verified, not-verified or uncertain, with the probability and threshold. "
        + "Decision features are disabled unless VISIOMCP_DECISIONS=on. Cloud endpoints require the explicit allow_cloud=true opt-in. "
        + "The result includes timingsMs (collect, decide, total).")]
    public static async Task<string> Verify(
        [Description("Active Visio session ID from file(open) or file(create)")]
        string session_id,
        [Description("The expectation to check, at most 500 characters (for example: a page named Network exists)")]
        string expectation,
        [Description("Explicitly allow a configured cloud decision endpoint")]
        bool allow_cloud = false,
        [Description("Minimum probability required to report verified or not-verified")]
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
            return VisioToolsBase.SerializeToolError("verify", null, new ArgumentException("session_id is required."));

        if (string.IsNullOrWhiteSpace(expectation))
            return VisioToolsBase.SerializeToolError("verify", null, new ArgumentException("expectation is required."));

        try
        {
            using var scope = LocalDecision.Override(model, account, escalate);
            var result = await PageDecisionService.VerifyAsync(
                expectation,
                token => VisioMcp.McpServer.ServiceBridge.ServiceBridge.SendAsync(
                    "page.list",
                    session_id,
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
            return VisioToolsBase.SerializeToolError("verify", null, ex);
        }
    }
}
