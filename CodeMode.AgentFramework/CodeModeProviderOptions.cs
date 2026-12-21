using Microsoft.Extensions.AI;
using Microsoft.Agents.AI;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeMode.AgentFramework;

public enum CodeModeUsage { Auto, PreferCodeMode, CodeModeOnly }
public enum CodeModeAccess { DirectOnly, Allow, RequireApproval }
public enum ExecutionStatus { Running, Paused, Completed, Rejected, Failed, Cancelled, RolledBack, Expired }
public sealed record PendingAction(int Sequence, string Tool, JsonElement Arguments);
public sealed record CodeModeResult(Guid ExecutionId, ExecutionStatus Status, JsonElement? Value = null,
    PendingAction? Pending = null, string? Error = null)
{
    /// <summary>Host-only diagnostics for an unexpected failure. May hold sensitive details. Never sent to the model or serialized.</summary>
    [JsonIgnore] public Exception? Exception { get; init; }
}
public sealed record CodeModeCall(Guid ExecutionId, int Sequence, AIFunction Function, JsonElement Arguments,
    bool Approved, AgentSession? Session);
public sealed record CodeModeRevert(CodeModeCall Call, JsonElement Result);
public sealed record CodeModeAuditEntry(string Operation, string Path, bool Completed, bool Reverted);
public sealed record CodeModeExecution(Guid Id, DateTimeOffset Created, ExecutionStatus Status,
    PendingAction? Pending, IReadOnlyList<CodeModeAuditEntry> Entries);
public sealed record CodeModeSnippet(string Name, string Description, string Code, string[] RequiredTools);

public sealed class CodeModeProviderOptions
{
    public CodeModeUsage Mode { get; set; } = CodeModeUsage.Auto;
    public TimeSpan ExecutionTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public int MemoryLimitMB { get; set; } = 64;
    public int MaxToolCalls { get; set; } = 50;
    public int MaxResultBytes { get; set; } = 64 * 1024;
    public int MaxIntermediateBytes { get; set; } = 1024 * 1024;
    public bool EnableToolDiscovery { get; set; } = true;
    public TimeSpan ApprovalLifetime { get; set; } = TimeSpan.FromHours(1);
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
    public CodeModeWorker? Worker { get; set; }
    /// <summary>Supply a separate store per authenticated user and session for durable runs.</summary>
    public Func<AgentSession?, CodeModeStore>? StoreFactory { get; set; }
    /// <summary>Classify host tools. Without a policy only explicitly supplied, ordinary app functions are exposed.</summary>
    public Func<AIFunction, CodeModeAccess>? Policy { get; set; }
    /// <summary>Route through the application's authorized invoker when it provides middleware, auditing or result filtering.</summary>
    public Func<CodeModeCall, CancellationToken, ValueTask<object?>>? InvokeAsync { get; set; }
    /// <summary>Optional host compensations by original function name. These must be authorized by the host.</summary>
    public IDictionary<string, Func<CodeModeRevert, CancellationToken, ValueTask>> Revert { get; } =
        new Dictionary<string, Func<CodeModeRevert, CancellationToken, ValueTask>>(StringComparer.Ordinal);

    internal void Validate()
    {
        if (MemoryLimitMB is < 8 or > 256) throw new ArgumentOutOfRangeException(nameof(MemoryLimitMB));
        if (MaxToolCalls is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(MaxToolCalls));
        if (ExecutionTimeout <= TimeSpan.Zero || ExecutionTimeout > TimeSpan.FromHours(1)) throw new ArgumentOutOfRangeException(nameof(ExecutionTimeout));
        if (ApprovalLifetime <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ApprovalLifetime));
        if (MaxIntermediateBytes is < 128 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(MaxIntermediateBytes));
        if (MaxResultBytes is < 128 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(MaxResultBytes));
        if (!Enum.IsDefined(Mode)) throw new ArgumentOutOfRangeException(nameof(Mode));
    }
}
