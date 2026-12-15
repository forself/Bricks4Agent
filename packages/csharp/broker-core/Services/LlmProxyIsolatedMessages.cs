using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrokerCore.Services;

public partial class LlmProxyService
{
    private static JsonArray ChatMessages(JsonElement messages, HashSet<string> names)
    {
        Require(messages.GetArrayLength() is > 0 and <= 512);
        var result = new JsonArray();
        foreach (var message in messages.EnumerateArray())
        {
            var role = Text(message, "role");
            var item = new JsonObject { ["role"] = role };
            switch (role)
            {
                case "user" or "system":
                    Fields(message, "role", "content");
                    item["content"] = Text(message, "content");
                    break;
                case "assistant":
                    Fields(message, "role", "content", "tool_calls");
                    var calls = ReadCalls(message, names, history: true);
                    item["content"] = AssistantText(message, calls.Count > 0);
                    if (calls.Count > 0)
                        item["tool_calls"] = calls;
                    break;
                case "tool":
                    Fields(message, "role", "content", "tool_call_id");
                    item["content"] = Text(message, "content");
                    item["tool_call_id"] = Identifier(Text(message, "tool_call_id"));
                    break;
                default:
                    throw InvalidProtocol();
            }
            result.Add(item);
        }
        return result;
    }

    private static string AssistantText(JsonElement message, bool hasCalls)
    {
        if (hasCalls && (!message.TryGetProperty("content", out var content) || content.ValueKind == JsonValueKind.Null))
            return string.Empty;
        return Text(message, "content");
    }

    // Agent history has object arguments. OpenAI chat requires their JSON string, never content parts.
    private static JsonArray ReadCalls(JsonElement message, HashSet<string> names, bool history)
    {
        var result = new JsonArray();
        if (!message.TryGetProperty("tool_calls", out var calls) || calls.ValueKind == JsonValueKind.Null)
            return result;
        Require(calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() <= 8);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls.EnumerateArray())
        {
            Fields(call, "id", "type", "function", "index");
            if (call.TryGetProperty("index", out var index))
                Require(index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var n) && n == result.Count);
            Require(!call.TryGetProperty("type", out _) || Text(call, "type") == "function");
            var id = call.TryGetProperty("id", out var key) && key.ValueKind != JsonValueKind.Null
                ? Text(call, "id") : string.Empty;
            if (id.Length > 0) Require(ids.Add(Identifier(id)));
            else Require(!history);
            var function = Required(call, "function", JsonValueKind.Object);
            Fields(function, "name", "arguments");
            var name = Text(function, "name");
            Require(names.Contains(name));
            function.TryGetProperty("arguments", out var args);
            var raw = args.ValueKind switch
            {
                JsonValueKind.String => args.GetString()!,
                JsonValueKind.Object => args.GetRawText(),
                JsonValueKind.Null or JsonValueKind.Undefined => "{}",
                _ => throw InvalidProtocol()
            };
            Require(Encoding.UTF8.GetByteCount(raw) <= 256 * 1024);
            var arguments = ParseObject(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
            var normalized = new JsonObject
            {
                ["id"] = id,
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["arguments"] = history ? JsonValue.Create(arguments.GetRawText()) : JsonObject.Create(arguments)
                }
            };
            if (history) normalized["type"] = "function";
            result.Add(normalized);
        }
        return result;
    }

    private static string Identifier(string value)
    {
        Require(value.Length is > 0 and <= 128 &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'));
        return value;
    }

    private static void ValidateTool(JsonElement tool, HashSet<string> names)
    {
        Fields(tool, "type", "function");
        Require(Text(tool, "type") == "function");
        var function = Required(tool, "function", JsonValueKind.Object);
        Fields(function, "name", "description", "parameters", "strict");
        Require(names.Add(Identifier(Text(function, "name"))));
        if (function.TryGetProperty("description", out _)) _ = Text(function, "description");
        if (function.TryGetProperty("strict", out var strict))
            Require(strict.ValueKind is JsonValueKind.True or JsonValueKind.False);
        var schema = Required(function, "parameters", JsonValueKind.Object);
        Require(Text(schema, "type") == "object");
        ValidateSchema(schema, 0);
    }

    // Closed subset used by tools/agent/lib/tool-registry.js. No schema references or remote resolvers.
    private static void ValidateSchema(JsonElement schema, int depth)
    {
        Require(depth <= 12);
        Fields(schema, "type", "description", "properties", "required", "additionalProperties", "items", "enum", "maxLength");
        var type = Text(schema, "type");
        Require(type is "object" or "array" or "string" or "integer" or "number" or "boolean");
        if (schema.TryGetProperty("description", out _)) _ = Text(schema, "description");
        if (schema.TryGetProperty("properties", out var properties))
        {
            Require(type == "object" && properties.ValueKind == JsonValueKind.Object);
            foreach (var property in properties.EnumerateObject())
            {
                Identifier(property.Name);
                ValidateSchema(property.Value, depth + 1);
            }
        }
        if (schema.TryGetProperty("required", out var required))
        {
            Require(type == "object" && required.ValueKind == JsonValueKind.Array);
            foreach (var key in required.EnumerateArray())
                Require(key.ValueKind == JsonValueKind.String && properties.ValueKind == JsonValueKind.Object &&
                    properties.TryGetProperty(key.GetString()!, out _));
        }
        if (schema.TryGetProperty("additionalProperties", out var additional))
            Require(type == "object" && additional.ValueKind is JsonValueKind.True or JsonValueKind.False);
        if (schema.TryGetProperty("items", out var items))
        {
            Require(type == "array");
            ValidateSchema(items, depth + 1);
        }
        if (schema.TryGetProperty("enum", out var values))
            Require(values.ValueKind == JsonValueKind.Array && values.GetArrayLength() > 0 &&
                values.EnumerateArray().All(e => e.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False));
        if (schema.TryGetProperty("maxLength", out var length))
            Require(type == "string" && length.ValueKind == JsonValueKind.Number && length.TryGetInt32(out var n) && n >= 0);
    }
}
