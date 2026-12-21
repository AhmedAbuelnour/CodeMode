#pragma warning disable MAAI001
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace CodeMode.AgentFramework;

internal sealed record Binding(string Path, AIFunction Function, string Signature, string Fingerprint, bool Explicit);

internal sealed partial class ToolCatalog
{
    private readonly CodeModeProviderOptions options;
    private readonly Dictionary<string, Binding> tools = new(StringComparer.Ordinal);
    internal IEnumerable<Binding> Bindings => tools.Values;
    internal string[] Paths => [.. tools.Keys];
    internal string Declarations { get; }

    internal ToolCatalog(CodeModeProviderOptions options, AIFunction[] functions, AIFunction[] provided)
    {
        this.options = options;
        var app = functions.ToHashSet(ReferenceEqualityComparer.Instance);
        List<(string Namespace, string Method, AIFunction Function, bool Explicit)> found = [];
        foreach (var group in functions.Concat(provided).Distinct<AIFunction>(ReferenceEqualityComparer.Instance).GroupBy(f => f.Name))
        {
            if (group.Count() != 1) continue; // Ambiguous bindings must never select a different permission wrapper.
            var function = group.First();
            bool explicitTool = app.Contains(function);
            if (Access(function, explicitTool) == CodeModeAccess.DirectOnly) continue;
            string[] parts = function.Name.Split("__", 3, StringSplitOptions.None);
            string ns = "tools", method = SafeIdentifier(function.Name);
            if (parts.Length == 3 && parts[0] == "mcp")
            {
                ns = SafeIdentifier(parts[1]);
                if (!char.IsAsciiLetterLower(ns[0]) || Reserved.Contains(ns)) ns = "mcp_" + ns;
                method = SafeIdentifier(parts[2]);
            }
            found.Add((ns, method, function, explicitTool));
        }
        var shared = found.GroupBy(f => f.Namespace + "." + f.Method).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (ns, name, function, explicitTool) in found)
        {
            string method = name;
            // Names such as get-user and get_user clean up to one path. The exact name keeps it. Others get a stable suffix.
            if (shared.Contains(ns + "." + name) && function.Name != (ns == "tools" ? name : $"mcp__{ns}__{name}"))
                method += "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(function.Name)))[..8].ToLowerInvariant();
            string path = ns + "." + method;
            var schema = function.JsonSchema;
            bool required = schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var req)
                && req.ValueKind == JsonValueKind.Array && req.GetArrayLength() > 0;
            string input = TypeOf(schema);
            string output = function.ReturnJsonSchema is { } result ? TypeOf(result) : "any";
            string signature = $"{method}(args{(required ? "" : "?")}: {input}): Promise<{output}>";
            string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                function.Name + "\n" + schema + "\n" + function.ReturnJsonSchema + "\n" + function.Description)));
            if (!tools.TryAdd(path, new(path, function, signature, fingerprint, explicitTool)))
                throw new InvalidOperationException($"Duplicate CodeMode path {path}.");
        }
        var text = new StringBuilder("""
            declare const codemode: {
              search(query: string): Promise<{results: {path: string; kind: string; description: string}[]}>;
              describe(path: string): Promise<{path: string; signature?: string; description: string; code?: string}>;
              call(path: string, args?: Record<string, unknown>): Promise<any>;
              step<T>(name: string, fn: () => T | Promise<T>): Promise<T>;
              run(name: string, input?: unknown): Promise<any>;
            };

            """);
        foreach (var group in Bindings.GroupBy(b => b.Path.Split('.')[0]))
            text.Append("declare const ").Append(group.Key).Append(": { ").AppendJoin("; ", group.Select(t => t.Signature)).AppendLine(" };");
        Declarations = text.ToString();
    }

    private static readonly HashSet<string> Reserved = new(("tools codemode globalThis eval arguments function async await let this null true false class const new for break case catch continue debugger default delete do else enum export extends finally if import in instanceof return super switch throw try typeof var void while with yield implements interface package private protected public static undefined isNaN isFinite parseInt parseFloat console constructor prototype").Split(' '), StringComparer.Ordinal);

    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex UnsafeCharacters();
    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex Separator();

    private static string SafeIdentifier(string name)
    {
        var cleaned = UnsafeCharacters().Replace(name, "_");
        return cleaned.Length == 0 || char.IsAsciiDigit(cleaned[0]) || cleaned is "__proto__" or "constructor" or "prototype"
            ? "fn_" + cleaned : cleaned;
    }

    internal CodeModeAccess Access(AIFunction function, bool explicitTool)
    {
        if (function.Name is "codemode" or "execute_code" or "request_secret" or "ask_person" or "run_shell" or "run_skill_script"
            || function.GetService<ApprovalRequiredAIFunction>() != null) return CodeModeAccess.DirectOnly;
        return options.Policy?.Invoke(function) ?? (explicitTool ? CodeModeAccess.Allow : CodeModeAccess.DirectOnly);
    }

    internal Binding Resolve(string path)
    {
        if (!tools.TryGetValue(path, out var tool) || Access(tool.Function, tool.Explicit) == CodeModeAccess.DirectOnly)
            throw new GuestError("Unknown or unavailable tool. Use codemode.search().");
        return tool;
    }

    internal JsonElement Discover(string operation, string query, CodeModeStore store)
    {
        if (!options.EnableToolDiscovery) throw new GuestError("Discovery is disabled.");
        if (operation == "describe")
        {
            if (tools.ContainsKey(query))
            {
                var b = Resolve(query);
                return Wire.Value(new { path = query, b.Signature, b.Function.Description, schema = b.Function.JsonSchema });
            }
            var snippet = store.Snippet(query);
            return Wire.Value(new { path = query, snippet.Description, snippet.Code, snippet.RequiredTools });
        }
        var words = Separator().Split(query.ToLowerInvariant()).Where(s => s.Length > 0).Distinct().Take(16).ToArray();
        var entries = Bindings.Where(b => Access(b.Function, b.Explicit) != CodeModeAccess.DirectOnly)
            .Select(b => (path: b.Path, kind: "tool", description: b.Function.Description ?? ""))
            .Concat(store.Snippets().Select(s => (path: s.Name, kind: "snippet", description: s.Description)));
        return Wire.Value(new
        {
            results = entries.Select(e => new { e.path, e.kind, e.description,
                score = e.path.Equals(query, StringComparison.OrdinalIgnoreCase) ? 999 : words.Sum(w =>
                    e.path.Contains(w, StringComparison.OrdinalIgnoreCase) ? 5 : e.description.Contains(w, StringComparison.OrdinalIgnoreCase) ? 1 : 0) })
                .Where(e => words.Length == 0 || e.score > 0).OrderByDescending(e => e.score).ThenBy(e => e.path, StringComparer.Ordinal)
                .Take(12).Select(e => new { e.path, e.kind, description = e.description[..Math.Min(240, e.description.Length)] })
        });
    }

    // Generate declarations from schema data, never splice descriptions or unescaped names into source.
    private static string TypeOf(JsonElement schema, int depth = 0)
    {
        if (depth >= 10 || schema.ValueKind != JsonValueKind.Object) return "any";
        if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array && values.GetArrayLength() != 0)
            return string.Join(" | ", values.EnumerateArray().Select(v => JsonSerializer.Serialize(v)));
        foreach (var key in new[] { "anyOf", "oneOf" })
            if (schema.TryGetProperty(key, out var union) && union.ValueKind == JsonValueKind.Array)
                return string.Join(" | ", union.EnumerateArray().Select(v => TypeOf(v, depth + 1)));
        if (schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            HashSet<string?> required = schema.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array
                ? [.. req.EnumerateArray().Select(s => s.GetString())] : [];
            bool nullable = schema.TryGetProperty("type", out var kinds) && kinds.ValueKind == JsonValueKind.Array
                && kinds.EnumerateArray().Any(k => k.ValueEquals("null"));
            return "{ " + string.Join("; ", props.EnumerateObject().Select(p =>
                JsonSerializer.Serialize(p.Name) + (required.Contains(p.Name) ? ": " : "?: ") + TypeOf(p.Value, depth + 1))) + (nullable ? " } | null" : " }");
        }
        if (!schema.TryGetProperty("type", out var type)) return "any";
        string Simple(string? kind) => kind switch
        {
            "integer" or "number" => "number", "boolean" => "boolean", "string" => "string", "null" => "null",
            "object" => "Record<string, any>",
            "array" => schema.TryGetProperty("items", out var item) ? $"Array<{TypeOf(item, depth + 1)}>" : "any[]",
            _ => "any"
        };
        return type.ValueKind == JsonValueKind.Array ? string.Join(" | ", type.EnumerateArray().Select(v => Simple(v.GetString())))
            : Simple(type.GetString());
    }
}
