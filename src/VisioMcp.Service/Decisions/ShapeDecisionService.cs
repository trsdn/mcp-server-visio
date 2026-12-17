using System.Text.Json;
using LocalDecisions;
using VisioMcp.Core.Models;

namespace VisioMcp.Service.Decisions;

/// <summary>Runs caller-approved shape edits without enumerating pages or shapes.</summary>
public static class ShapeDecisionService
{
    public static Task<RunResult> RunAllowedAsync(
        string goal,
        string allowed,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>> executeAction,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executeAction);
        return LocalDecision.RunAllowedAsync(
            goal,
            allowed,
            Validate,
            (item, token) => ExecuteAsync(item, executeAction, token),
            allowCloud,
            threshold,
            cancellationToken);
    }

    internal static void Validate(AllowedAction item)
    {
        var valueName = item.Action switch
        {
            "text.set" => "text",
            "shape.set-alt-text" => "altText",
            "shape.set-fill" => "colorHex",
            _ => throw new ArgumentException("Allowed actions are text.set, shape.set-alt-text and shape.set-fill.")
        };
        item.RequireArguments("pageIndex", "shapeName", valueName);
        var page = item.Args.GetProperty("pageIndex");
        if (page.ValueKind != JsonValueKind.Number || !page.TryGetInt32(out var index) || index < 1)
            throw new ArgumentException("pageIndex must be a positive integer.");

        RequireString("shapeName");
        var value = RequireString(valueName);
        if (valueName == "colorHex" && (value.Length != 7 || value[0] != '#' || !value.Skip(1).All(char.IsAsciiHexDigit)))
            throw new ArgumentException("colorHex must be a #RRGGBB colour.");

        string RequireString(string name)
        {
            var argument = item.Args.GetProperty(name);
            var text = argument.ValueKind == JsonValueKind.String ? argument.GetString() : null;
            if (string.IsNullOrWhiteSpace(text) || text.Contains('\0'))
                throw new ArgumentException($"{name} must be a non-blank string without null characters.");
            return text;
        }
    }

    internal static async Task<object?> ExecuteAsync(
        AllowedAction item,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>> executeAction,
        CancellationToken cancellationToken)
    {
        var args = item.Args.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        var response = await executeAction(item.Action, args, cancellationToken).ConfigureAwait(false);
        if (!response.Success || string.IsNullOrWhiteSpace(response.Result))
            throw new InvalidOperationException(response.ErrorMessage ?? "The shape action returned no result.");

        var result = ServiceProtocol.Deserialize<OperationResult>(response.Result);
        if (result?.Success != true)
            throw new InvalidOperationException(result?.ErrorMessage ?? "The shape action failed.");
        return result;
    }
}
