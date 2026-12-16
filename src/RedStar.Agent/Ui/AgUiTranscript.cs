using System.Text.Json;

using AGUI.Abstractions;

using RedStar.Agent.Context;
using RedStar.Agent.Tapes;

namespace RedStar.Agent.Ui;

/// <summary>
/// The tape as AG-UI messages, for the <c>MESSAGES_SNAPSHOT</c> every run opens with. The tape is the only history:
/// the UI shows what this snapshot says, and nothing a client sends back can change it.
/// </summary>
/// <remarks>
/// The whole tape is shown, including what anchors have moved out of the model's view, because it is the
/// conversation the user had. Message ids are the tape entry ids (<c>e42</c>, <c>e42.1</c> for a result batch), so
/// they are stable across snapshots. Sub-agents' own conversations live on their own tapes and are not part of it:
/// the UI shows them live while the run streams them.
/// </remarks>
internal static class AgUiTranscript
{
    public static List<AGUIMessage> FromTape(IEnumerable<TapeEntry> entries)
    {
        var messages = new List<AGUIMessage>();
        foreach (var entry in entries)
        {
            switch (entry.Kind)
            {
                case TapeEntryKinds.Message:
                    var content = TapeJson.GetString(entry.Payload, "content") ?? "";
                    messages.Add(TapeJson.GetString(entry.Payload, "role") == "assistant"
                        ? new AGUIAssistantMessage { Id = $"e{entry.Id}", Content = content }
                        : new AGUIUserMessage { Id = $"e{entry.Id}", Content = new AGUIContent(content) });
                    break;
                case TapeEntryKinds.ToolCall:
                    messages.Add(new AGUIAssistantMessage
                    {
                        Id = $"e{entry.Id}",
                        Content = TapeJson.GetString(entry.Payload, "content"),
                        ToolCalls = [.. TapeProjection.ReadCalls(entry).Select(call => new AGUIToolCall
                        {
                            Id = call.Id,
                            Type = "function",
                            Function = new AGUIToolCallFunction
                            {
                                Name = call.Name,
                                Arguments = call.Arguments.ValueKind == JsonValueKind.Undefined ? "{}" : call.Arguments.GetRawText(),
                            },
                        })],
                    });
                    break;
                case TapeEntryKinds.ToolResult:
                    var index = 0;
                    foreach (var result in TapeProjection.ReadResults(entry))
                    {
                        messages.Add(new AGUIToolMessage
                        {
                            Id = $"e{entry.Id}.{++index}",
                            ToolCallId = result.CallId,
                            Content = new AGUIContent(result.Output),
                            Error = result.IsError ? result.Output : null,
                        });
                    }

                    break;
            }
        }

        return messages;
    }

    /// <summary>The text of a user message from a client: its text, or its text parts joined.</summary>
    /// <remarks>Read from the message's JSON: <see cref="AGUIContent"/> is a C# union, which this language version
    /// can't take apart.</remarks>
    public static string TextOf(AGUIUserMessage message)
    {
        var json = JsonSerializer.SerializeToElement<AGUIMessage>(message, AGUIJsonSerializerContext.Default.AGUIMessage);
        if (!json.TryGetProperty("content", out var content))
        {
            return "";
        }

        return content.ValueKind switch
        {
            JsonValueKind.String => content.GetString() ?? "",
            JsonValueKind.Array => string.Join("\n", content.EnumerateArray()
                .Where(part => TapeJson.GetString(part, "type") == "text")
                .Select(part => TapeJson.GetString(part, "text"))
                .OfType<string>()
                .Where(text => text.Length > 0)),
            _ => "",
        };
    }
}
