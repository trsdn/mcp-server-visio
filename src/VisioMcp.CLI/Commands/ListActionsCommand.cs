using System.ComponentModel;
using System.Text.Json;
using VisioMcp.Service;
using VisioMcp.Generated;
using Spectre.Console.Cli;

namespace VisioMcp.CLI.Commands;

/// <summary>
/// Lists available actions for CLI commands.
/// </summary>
internal sealed class ListActionsCommand : Command<ListActionsCommand.Settings>
{
    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        // Session actions are hand-maintained (bootstrap operations, not generated)
        // All other commands use the generated ValidActionsByCommand mapping
        var actionsByCommand = new Dictionary<string, IEnumerable<string>>(
            _CliCategoryMetadata.ValidActionsByCommand.Select(kv =>
                new KeyValuePair<string, IEnumerable<string>>(kv.Key, kv.Value)),
            StringComparer.OrdinalIgnoreCase)
        {
            // Session management (REQUIRED FIRST STEP - not generated)
            ["session"] = new[] { "create", "open", "close", "list", "save", "test" },
            ["decision"] = new[] { "status", "enable", "disable", "reset", "set" }
        };

        if (!string.IsNullOrWhiteSpace(settings.CommandName))
        {
            var key = settings.CommandName.Trim().ToLowerInvariant();
            if (!actionsByCommand.TryGetValue(key, out var actions))
            {
                var error = new { success = false, error = $"Unknown command '{key}'." };
                Console.WriteLine(JsonSerializer.Serialize(error, ServiceProtocol.JsonOptions));
                return 1;
            }

            var result = new
            {
                success = true,
                command = key,
                actions = actions.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToArray()
            };
            Console.WriteLine(JsonSerializer.Serialize(result, ServiceProtocol.JsonOptions));
            return 0;
        }

        var all = actionsByCommand.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToArray(),
            StringComparer.OrdinalIgnoreCase);

        var payload = new
        {
            success = true,
            workflow = "REQUIRED: 1) session open/create <file> → get sessionId, 2) all commands need --session <id>, 3) session close --save to persist",
            example = "session create drawing.vsdx → returns {sessionId:'abc'} → shape add-shape --session abc --page-index 1 --left 1 --top 1 --width 2 --height 1 → session close --save --session abc",
            decisions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["choose"] = "choose -s <id> --goal <GOAL> [--steps <JSON> [--execute]] [--allow-cloud] [--threshold 0.75] [--model] [--account] [--escalate]",
                ["run"] = "run -s <id> --goal <GOAL> (--step <TEXT> [--step ...] | --steps-json <FILE|-> | --allowed <JSON>) [--allow-cloud] [--threshold 0.75] [--model] [--account] [--escalate]",
                ["verify"] = "verify -s <id> --expect <TEXT> [--allow-cloud] [--threshold 0.75] [--model] [--account] [--escalate]",
                ["decision set"] = DecisionCommand.SetUsage
            },
            commands = all
        };
        Console.WriteLine(JsonSerializer.Serialize(payload, ServiceProtocol.JsonOptions));
        return 0;
    }

    internal sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "[COMMAND]")]
        [Description("Command name to list actions for (omit to list all commands)")]
        public string? CommandName { get; init; }
    }
}


