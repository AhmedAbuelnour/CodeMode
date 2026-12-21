using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace CodeMode.AgentFramework;

/// <summary>The host control surface. Keep a runtime scoped to one session and its current grants.</summary>
public sealed class CodeModeRuntime
{
    public const string InstrumentationName = "CodeMode.AgentFramework";
    private static readonly ActivitySource Source = new(InstrumentationName);
    private static readonly Meter Meter = new(InstrumentationName);
    private static readonly Counter<long> Calls = Meter.CreateCounter<long>("codemode.tool.calls");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("codemode.execution.duration", "s");
    private readonly CodeModeProviderOptions options;
    private readonly AgentSession? session;
    private readonly ToolCatalog catalog;
    private readonly AIFunctionArguments? outer;
    public CodeModeStore Store { get; }

    public CodeModeRuntime(IEnumerable<AIFunction> tools, CodeModeProviderOptions? options = null, AgentSession? session = null)
        : this(tools.ToArray(), [], options ?? new(), session, null, null) { }

    internal CodeModeRuntime(AIFunction[] tools, AIFunction[] provided, CodeModeProviderOptions options, AgentSession? session,
        CodeModeStore? store, AIFunctionArguments? outer)
    {
        options.Validate();
        this.options = options;
        this.session = session;
        this.outer = outer;
        Store = store ?? options.StoreFactory?.Invoke(session) ?? new();
        catalog = new(options, tools, provided);
    }

    public string TypeScriptDeclarations => catalog.Declarations;
    public JsonElement Search(string query) => catalog.Discover("search", query, Store);
    public JsonElement Describe(string path) => catalog.Discover("describe", path, Store);
    public Task WarmUpAsync(CancellationToken cancellationToken = default) =>
        (options.Worker ?? CodeModeWorker.Shared).WarmUpAsync(cancellationToken);

    public Task<CodeModeResult> ExecuteAsync(string code, object? input = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (Encoding.UTF8.GetByteCount(code) > 128 * 1024) throw new ArgumentException("Source exceeds 128 KiB.", nameof(code));
        var journal = new Journal { Code = code, Input = Bounded(Wire.Value(input), options.MaxIntermediateBytes), Created = options.TimeProvider.GetUtcNow() };
        return RunAsync(journal, null, cancellationToken);
    }

    public Task<CodeModeResult> ApproveAsync(Guid executionId, int sequence, CancellationToken cancellationToken = default)
    {
        var journal = Paused(executionId, sequence);
        if (options.TimeProvider.GetUtcNow() - journal.Created >= options.ApprovalLifetime)
            return Task.FromResult(End(journal, ExecutionStatus.Expired));
        return RunAsync(journal, sequence, cancellationToken);
    }

    public CodeModeResult Reject(Guid executionId, int sequence) => End(Paused(executionId, sequence), ExecutionStatus.Rejected);

    /// <summary>
    /// End a run left in the Running state by a host crash, so that it can be rolled back or deleted. Reconcile entries that
    /// did not complete first. Their outcome is unknown and rollback skips them. If the run is still active elsewhere,
    /// its next journal write fails and it cannot dispatch another tool.
    /// </summary>
    public CodeModeResult EndInterrupted(Guid executionId)
    {
        var journal = Store.Get(executionId);
        if (journal.Status != ExecutionStatus.Running) throw new InvalidOperationException("The execution is not running.");
        return End(journal, ExecutionStatus.Failed, "The host ended an interrupted execution.");
    }

    public void ExpirePaused()
    {
        foreach (var item in Store.Pending())
            if (options.TimeProvider.GetUtcNow() - item.Created >= options.ApprovalLifetime)
                End(Paused(item.Id, item.Pending!.Sequence), ExecutionStatus.Expired);
    }

    private Journal Paused(Guid id, int sequence)
    {
        var j = Store.Get(id);
        if (j.Status != ExecutionStatus.Paused || j.Pending?.Sequence != sequence)
            throw new InvalidOperationException("No matching pending action.");
        return j;
    }

    private CodeModeResult End(Journal j, ExecutionStatus status, string? error = null, JsonElement? value = null)
    {
        j.Status = status;
        if (status != ExecutionStatus.Paused) j.Pending = null;
        try { Store.Save(j); }
        catch (GuestError) when (status is ExecutionStatus.Failed or ExecutionStatus.Cancelled)
        {
            // A result can put the journal over budget after a tool has already run. Retain its persisted
            // intent as incomplete, leave the execution terminal, and never dispatch it again.
            var previous = Store.Get(j.Id);
            if (previous.Revision != j.Revision) throw;
            previous.Status = status;
            previous.Pending = null;
            Store.Save(previous);
        }
        return new(j.Id, status, value, j.Pending, error);
    }

    private async Task<CodeModeResult> RunAsync(Journal j, int? approved, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        options.Validate();
        j.Status = ExecutionStatus.Running;
        Store.Save(j);
        using var activity = Source.StartActivity("codemode.execute");
        activity?.SetTag("codemode.execution.id", j.Id);
        long start = Stopwatch.GetTimestamp();
        var run = new Run(this, j, approved);
        try
        {
            var request = new { j.Code, j.Input, declarations = catalog.Declarations, paths = catalog.Paths,
                memoryMB = options.MemoryLimitMB, maxCalls = options.MaxToolCalls,
                timeoutMs = (long)Math.Ceiling(options.ExecutionTimeout.TotalMilliseconds) };
            var value = await (options.Worker ?? CodeModeWorker.Shared).ExecuteAsync(request, options.ExecutionTimeout, run.HandleAsync, ct);
            run.VerifyCompleted();
            return End(j, ExecutionStatus.Completed, value: Bounded(value, options.MaxResultBytes));
        }
        catch (Pause)
        {
            try { return End(j, ExecutionStatus.Paused); }
            catch (GuestError e) { return End(j, ExecutionStatus.Failed, e.Message); } // The pending action does not fit in the journal.
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            End(j, ExecutionStatus.Cancelled);
            throw;
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.GetType().Name);
            return e switch
            {
                GuestError => End(j, ExecutionStatus.Failed, e.Message),
                WorkerStartException => End(j, ExecutionStatus.Failed, "The CodeMode worker could not start. No code ran in this attempt. The host must check its worker setup.")
                    with { Exception = e.InnerException },
                _ => End(j, ExecutionStatus.Failed, "Execution failed. Check the host audit before retrying any side effects.") with { Exception = e }
            };
        }
        finally
        {
            activity?.SetTag("codemode.status", j.Status.ToString());
            Latency.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, new KeyValuePair<string, object?>("status", j.Status.ToString()));
        }
    }

    private static JsonElement Bounded(JsonElement value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > maxBytes) throw new GuestError("Value exceeds the configured byte limit.");
        return value;
    }

    private sealed class Pause : Exception;

    private sealed class Run(CodeModeRuntime runtime, Journal j, int? approval)
    {
        private int cursor, calls;
        private Entry? step;
        private readonly CodeModeProviderOptions options = runtime.options;
        private readonly CodeModeStore store = runtime.Store;
        private readonly ToolCatalog catalog = runtime.catalog;

        public void VerifyCompleted()
        {
            if (cursor != j.Entries.Count || step != null || j.Pending != null)
                throw new GuestError("Replay diverged or a step did not finish.");
        }

        public async ValueTask<JsonElement> HandleAsync(JsonElement frame, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (++calls > options.MaxToolCalls) throw new GuestError("Tool call budget exhausted.");
            string op = frame.GetProperty("op").GetString()!;
            string path = frame.TryGetProperty("path", out var pathValue) ? pathValue.GetString() ?? "" : "";
            if (path.Length > 1024 || (path.Length == 0 && op != "search")) throw new GuestError("Invalid method or step name.");
            var args = Bounded(frame.GetProperty("args"), options.MaxIntermediateBytes);
            // Reject ambiguous JSON argument names before policy checks, logging and dispatch.
            if (args.ValueKind == JsonValueKind.Object && args.EnumerateObject().Select(p => p.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != args.EnumerateObject().Count())
                throw new GuestError("Duplicate tool argument.");
            if (step != null)
            {
                if (op != "record" || step.Path != path || !args.TryGetProperty("value", out var value))
                    throw new GuestError("A step may only compute a value. Keep tool calls outside it.");
                step.Complete(value);
                step = null;
                store.Save(j);
                return value;
            }
            if (op is not ("call" or "search" or "describe" or "run" or "step")) throw new GuestError("Unexpected operation.");
            Binding? binding = op == "call" ? catalog.Resolve(path) : null;
            if (binding != null && args.ValueKind != JsonValueKind.Object) throw new GuestError("Expected a tool argument object.");
            var sequence = cursor++;
            Entry entry;
            if (sequence < j.Entries.Count)
            {
                entry = j.Entries[sequence];
                if (entry.Op != op || entry.Path != path || !JsonElement.DeepEquals(entry.Args, args) ||
                    entry.Function != binding?.Function.Name || entry.Fingerprint != binding?.Fingerprint)
                    throw new GuestError("Replay diverged. Check the arguments, tool definitions and step order.");
                if (entry.Completed)
                {
                    var recorded = entry.Value;
                    if (op == "run" && store.Snippet(path).Code != recorded.GetString())
                        throw new GuestError("Saved snippet changed during approval.");
                    return op == "step" ? Wire.Value(new { replay = true, value = recorded }) : recorded;
                }
                if (approval != sequence || j.Pending?.Sequence != sequence || binding == null)
                    throw new GuestError("An interrupted operation requires host reconciliation.");
                j.Pending = null;
            }
            else
            {
                entry = new() { Op = op, Path = path, Args = args, Function = binding?.Function.Name, Fingerprint = binding?.Fingerprint };
                j.Entries.Add(entry);
            }
            if (op == "step")
            {
                step = entry;
                return Wire.Value(new { replay = false });
            }
            JsonElement result;
            if (binding != null)
            {
                var access = catalog.Access(binding.Function, binding.Explicit);
                if (access is not (CodeModeAccess.Allow or CodeModeAccess.RequireApproval)) throw new GuestError("Tool access revoked.");
                if (access == CodeModeAccess.RequireApproval && sequence != approval)
                {
                    j.Pending = new(sequence, binding.Function.Name, args);
                    throw new Pause();
                }
                // Persist intent before doing anything externally observable. Never auto-retry an interrupted write.
                store.Save(j);
                ct.ThrowIfCancellationRequested();
                using var activity = Source.StartActivity("codemode.tool");
                activity?.SetTag("codemode.sequence", sequence);
                Calls.Add(1);
                var call = new CodeModeCall(j.Id, sequence, binding.Function, args, sequence == approval, runtime.session);
                object? output = options.InvokeAsync != null
                    ? await options.InvokeAsync(call, ct)
                    : await binding.Function.InvokeAsync(new AIFunctionArguments(
                        args.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal))
                        { Services = runtime.outer?.Services, Context = runtime.outer?.Context }, ct);
                result = Wire.Value(output);
            }
            else if (op == "run")
            {
                var snippet = store.Snippet(path);
                foreach (string required in snippet.RequiredTools) catalog.Resolve(required);
                result = Wire.Value(snippet.Code);
            }
            else result = catalog.Discover(op, path, store);

            entry.Complete(Bounded(result, options.MaxIntermediateBytes));
            store.Save(j);
            return result;
        }
    }

    /// <summary>Invoke only host-configured compensations in reverse order. Uncertain compensations are never retried.</summary>
    public async Task<int> RollbackAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        var j = Store.Get(executionId);
        if (j.Status is ExecutionStatus.Paused or ExecutionStatus.Running)
            throw new InvalidOperationException("End the run before rollback.");
        int count = 0;
        for (int i = j.Entries.Count - 1; i >= 0; --i)
        {
            var e = j.Entries[i];
            if (e.Reverting) throw new InvalidOperationException("An interrupted rollback requires reconciliation.");
            if (e.Reverted || !e.Completed || e.Function == null || !options.Revert.TryGetValue(e.Function, out var revert)) continue;
            var binding = catalog.Resolve(e.Path);
            if (e.Fingerprint != binding.Fingerprint) throw new InvalidOperationException("Changed tool definition.");
            cancellationToken.ThrowIfCancellationRequested();
            e.Reverting = true;
            Store.Save(j);
            await revert(new(new(j.Id, i, binding.Function, e.Args, false, session), e.Value), cancellationToken);
            e.Reverted = true;
            e.Reverting = false;
            Store.Save(j);
            count++;
        }
        if (count > 0) End(j, ExecutionStatus.RolledBack);
        return count;
    }
}
