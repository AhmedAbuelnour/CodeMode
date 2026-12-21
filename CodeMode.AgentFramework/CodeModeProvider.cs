#pragma warning disable MAAI001
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace CodeMode.AgentFramework;

/// <summary>MAF context provider. Each session gets an independent journal and each invocation captures its own tool set.</summary>
public sealed class CodeModeProvider : AIContextProvider
{
    private readonly CodeModeProviderOptions options;
    private readonly AIFunction[] applicationTools;
    private readonly ConditionalWeakTable<AgentSession, Scope> sessions = new();
    private readonly Lazy<Scope> standalone;

    private sealed class Scope(CodeModeStore store)
    {
        public CodeModeStore Store { get; } = store;
        public AIFunction[] Provided { get; set; } = [];
    }

    public CodeModeProvider(CodeModeProviderOptions? options = null, IEnumerable<AIFunction>? tools = null)
    {
        this.options = options ?? new();
        this.options.Validate();
        applicationTools = tools?.ToArray() ?? [];
        standalone = new(() => CreateScope(null));
    }

    private Scope CreateScope(AgentSession? session) => new(options.StoreFactory?.Invoke(session) ?? new());
    private Scope GetScope(AgentSession? session) => session == null ? standalone.Value : sessions.GetValue(session, CreateScope);

    public CodeModeRuntime ForSession(AgentSession? session = null)
    {
        var scope = GetScope(session);
        return new(applicationTools, scope.Provided, options, session, scope.Store, null);
    }

    public Task WarmUpAsync(CancellationToken cancellationToken = default) =>
        (options.Worker ?? CodeModeWorker.Shared).WarmUpAsync(cancellationToken);

    internal IList<AITool> Visible(IList<AITool> tools)
    {
        if (options.Mode == CodeModeUsage.Auto && options.Policy == null) return tools;
        return Direct(tools, new ToolCatalog(options, applicationTools, [])).ToList();
    }

    private IEnumerable<AITool> Direct(IEnumerable<AITool> tools, ToolCatalog catalog)
    {
        var all = tools.ToArray();
        var hidden = catalog.Bindings.Where(b => Hide(b.Function)).Select(b => b.Function.Name).ToHashSet(StringComparer.Ordinal);
        // Reserved and ambiguous names never enter the catalog. If the policy demands approval for one,
        // keep it direct but behind MAF's own approval. Functions are dispatched by name, so guard every namesake.
        var guarded = all.OfType<AIFunction>().Concat(applicationTools)
            .Where(f => options.Policy?.Invoke(f) == CodeModeAccess.RequireApproval).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        return all.Where(t => !hidden.Contains(t.Name)).Select(t =>
            t is AIFunction f && guarded.Contains(f.Name) && f.GetService<ApprovalRequiredAIFunction>() == null
                ? new ApprovalRequiredAIFunction(f) : t);
    }

    // A CodeMode-managed approval must not leave an unguarded direct copy in the model's tools.
    private bool Hide(AIFunction function) => options.Policy?.Invoke(function) == CodeModeAccess.RequireApproval ||
        options.Mode == CodeModeUsage.CodeModeOnly ||
        (options.Mode == CodeModeUsage.PreferCodeMode && function.Name.StartsWith("mcp__", StringComparison.Ordinal));

    protected override ValueTask<AIContext> InvokingCoreAsync(InvokingContext context, CancellationToken cancellationToken = default)
    {
        var current = context.AIContext;
        var existing = current.Tools?.ToArray() ?? [];
        if (existing.Concat(applicationTools).Any(t => t.Name == "codemode"))
            throw new InvalidOperationException("Register only one codemode tool.");
        var provided = existing.OfType<AIFunction>().ToArray();
        var scope = GetScope(context.Session);
        scope.Provided = provided;
        var catalog = new ToolCatalog(options, applicationTools, provided);
        var code = new Function(this, context.Session, scope.Store, provided);
        current.Tools = [.. Direct(existing, catalog), code];
        string mode = options.Mode switch
        {
            CodeModeUsage.Auto => "Use a direct tool for a simple lookup. Prefer codemode for pagination, loops, joins, filtering, bulk reads and aggregation.",
            CodeModeUsage.PreferCodeMode => "Prefer codemode for supported work, particularly connector calls.",
            _ => "Use codemode for the registered operations. Interactive tools remain separate."
        };
        string discovery = options.EnableToolDiscovery
            ? "Use (await codemode.search(query)).results and await codemode.describe(path) for unfamiliar tools or snippets. " +
              "Use await codemode.call(path, args) for a dynamic name. "
            : "";
        string paths = string.Join(", ", catalog.Paths.Order(StringComparer.Ordinal).Take(12));
        current.Instructions = (current.Instructions + "\n" + mode +
            " Pass code as a TypeScript 7 async arrow function, e.g. async () => { return 2 + 2; }. " +
            discovery + "Call methods as await namespace.method({ ... }). Await calls in sequence. " +
            "Use await codemode.step(name, () => value) for time or randomness, codemode.run(name, input) for saved snippets. " +
            "No imports, network or filesystem. Return a compact JSON result. Stop on paused status and wait for host approval. " +
            (paths.Length > 0 ? "Available paths include " + paths + "." : "")).Trim();
        return ValueTask.FromResult(current);
    }

    private sealed class Function(CodeModeProvider owner, AgentSession? session, CodeModeStore store, AIFunction[] provided) : AIFunction
    {
        public override string Name => "codemode";
        public override string Description => "Run isolated TypeScript 7 to combine tool calls and return a small result.";
        private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"code":{"type":"string","description":"An async TypeScript arrow function returning JSON."}},
             "required":["code"],"additionalProperties":false}
            """);
        public override JsonElement JsonSchema => Schema;
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            if (!arguments.TryGetValue("code", out var source) || string.IsNullOrWhiteSpace(source?.ToString()))
                return Wire.Value(new { status = "error", error = "Provide a TypeScript async arrow function." });
            var runtime = new CodeModeRuntime(owner.applicationTools, provided, owner.options, session, store, arguments);
            var result = await runtime.ExecuteAsync(source.ToString()!, cancellationToken: cancellationToken);
            return result.Status switch
            {
                ExecutionStatus.Completed => Wire.Value(new { status = "completed", result.ExecutionId, result = result.Value }),
                ExecutionStatus.Paused => Wire.Value(new { status = "paused", result.ExecutionId, result.Pending }),
                _ => Wire.Value(new { status = "error", result.ExecutionId, result.Error })
            };
        }
    }
}

public static class CodeModeExtensions
{
    public static CodeModeProvider UseCodeMode(this ChatClientAgentOptions options, Action<CodeModeProviderOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var provider = Configure(options.ChatOptions, options.AIContextProviders, configure);
        options.AIContextProviders = [.. options.AIContextProviders ?? [], provider];
        return provider;
    }

    public static CodeModeProvider UseCodeMode(this HarnessAgentOptions options, Action<CodeModeProviderOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var provider = Configure(options.ChatOptions, options.AIContextProviders, configure);
        options.AIContextProviders = [.. options.AIContextProviders ?? [], provider];
        return provider;
    }

    private static CodeModeProvider Configure(ChatOptions? chat, IEnumerable<AIContextProvider>? providers,
        Action<CodeModeProviderOptions>? configure)
    {
        if (providers?.OfType<CodeModeProvider>().Any() == true || chat?.Tools?.Any(t => t.Name == "codemode") == true)
            throw new InvalidOperationException("CodeMode is already registered.");
        var settings = new CodeModeProviderOptions();
        configure?.Invoke(settings);
        var provider = new CodeModeProvider(settings, chat?.Tools?.OfType<AIFunction>());
        if (chat?.Tools is { } tools) chat.Tools = provider.Visible(tools);
        return provider;
    }
}
