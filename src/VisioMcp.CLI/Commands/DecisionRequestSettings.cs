using System.ComponentModel;
using System.Text.Json;
using Spectre.Console.Cli;
using VisioMcp.CLI.Infrastructure;
using VisioMcp.Service;

namespace VisioMcp.CLI.Commands;

/// <summary>Options shared by choose, run and verify.</summary>
internal abstract class DecisionRequestSettings : CommandSettings
{
    [CommandOption("-s|--session <SESSION>")]
    [Description("Active Visio session ID")]
    public string SessionId { get; init; } = string.Empty;

    [CommandOption("--allow-cloud")]
    [Description("Explicitly allow the configured decision endpoint to be a cloud service")]
    public bool AllowCloud { get; init; }

    [CommandOption("--threshold <THRESHOLD>")]
    [Description("Minimum confidence required for a selected or verified decision (default: 0.75)")]
    public double Threshold { get; init; } = 0.75;

    [CommandOption("--model <MODEL>")]
    [Description("Decision model or preset (ms11, luna) for this request only")]
    public string? Model { get; init; }

    [CommandOption("--account <GH_LOGIN>")]
    [Description("GitHub login whose gh token is used for this request only")]
    public string? Account { get; init; }

    [CommandOption("--escalate <MODEL>")]
    [Description("Escalation for this request only: auto, luna, ms11, none, or a model identifier")]
    public string? Escalate { get; init; }
}

/// <summary>Daemon calls and error output shared by the page decision commands.</summary>
internal static class DecisionCommandSupport
{
    internal static int WriteError(string message)
    {
        FastInvocation.Output.WriteLine(JsonSerializer.Serialize(
            new { success = false, error = message },
            ServiceProtocol.JsonOptions));
        return 1;
    }

    internal static async Task<ServiceResponse> ReadPagesAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var client = await DaemonAutoStart.EnsureAndConnectAsync(cancellationToken);
        return await client.SendAsync(new ServiceRequest
        {
            Command = "page.list",
            SessionId = sessionId
        }, cancellationToken);
    }

    internal static async Task<ServiceResponse> ExecuteActionAsync(
        string sessionId,
        string command,
        IReadOnlyDictionary<string, JsonElement> args,
        CancellationToken cancellationToken)
    {
        using var client = await DaemonAutoStart.EnsureAndConnectAsync(cancellationToken);
        return await client.SendAsync(new ServiceRequest
        {
            Command = command,
            SessionId = sessionId,
            Args = JsonSerializer.Serialize(args, ServiceProtocol.JsonOptions)
        }, cancellationToken);
    }
}
