# CodeMode for Microsoft Agent Framework

CodeMode adds an isolated TypeScript 7 tool to a .NET agent on Windows and macOS (x64 and ARM64). The package includes its worker, TypeScript 7.1.2 experimental WASI compiler, and QuickJS-NG WebAssembly engine. Consumers need .NET 10 or newer. No local Node, Go or TypeScript installation is required.

## Install

```sh
dotnet add package CodeMode.AgentFramework --version 0.1.0-preview.4
```

Target .NET 10 or newer. The package depends on `Microsoft.Agents.AI.Harness` 1.29.0 or a compatible later version. Publish for `win-x64`, `win-arm64`, `osx-x64` or `osx-arm64`. Keep the worker beside the application or under its runtime directory. The worker must be executable. Check the signing of the helper when distributing a signed Mac app.

## Try it without a model

Paste this into a console project. The host supplies one read function. TypeScript sums five pages locally and prints `35`.

```csharp
using CodeMode.AgentFramework;
using Microsoft.Extensions.AI;

var list = AIFunctionFactory.Create((int page) => new[] { page, page + 1 }, "mcp__tickets__list");
var runtime = new CodeModeRuntime([list]);
var result = await runtime.ExecuteAsync("""
    async () => {
      let sum = 0;
      for (let page = 1; page <= 5; page++) {
        for (const n of await tickets.list({ page })) sum += n;
      }
      return sum;
    }
    """);
if (result.Status != ExecutionStatus.Completed) throw new InvalidOperationException(result.Error);
Console.WriteLine(result.Value);
```

## Register once

```csharp
using CodeMode.AgentFramework;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

var list = AIFunctionFactory.Create((int page) => new[] { page, page + 1 }, "mcp__tickets__list");
var options = new ChatClientAgentOptions { ChatOptions = new() { Tools = [list] } };
var provider = options.UseCodeMode();
var agent = new ChatClientAgent(chatClient, options); // Supply your IChatClient.
await provider.WarmUpAsync(); // Optional. Prepare the compiler and JavaScript engine before the first request.
var session = await agent.CreateSessionAsync();
var response = await agent.RunAsync("Sum all values on tickets pages 1 through 5.", session);
```

The registration sample assumes a configured `IChatClient chatClient`. `UseCodeMode` captures the current tool list. By default ordinary functions supplied by the application are callable. Set `Policy` to allow only the operations the program needs. `DirectOnly` excludes a tool from CodeMode while preserving its regular access rules. Use `InvokeAsync` to route callbacks through existing authorization, redaction and audit middleware.

The same extension accepts `HarnessAgentOptions`. Register after configuring tools. Auto keeps direct calls available and teaches the model to prefer CodeMode for repeated calls and data processing. Model selection is probabilistic. PreferCodeMode hides eligible MCP functions from the direct catalog. CodeModeOnly hides all eligible functions from that catalog. Both preserve interactive and approval-wrapped functions. If a policy returns `RequireApproval` for a function that CodeMode cannot expose, such as `run_shell`, the function stays direct and is wrapped in `ApprovalRequiredAIFunction`. Handle MAF approval requests in that case. Tool names must be unique. Do not reuse a configured ChatOptions instance across agents with different permissions.

A program is an async arrow function. It returns JSON. Ordinary functions appear under `tools`. MCP names such as `mcp__tickets__list` become `tickets.list`. Other characters become underscores. If two names on one connector become the same path, the exact match keeps it and the others get a stable suffix. Find them with `codemode.search`. Use `codemode.search(query)`, `codemode.describe(path)` and `codemode.call(path, args)` for dynamic discovery and invocation. Return selected descriptions to the model if it needs them to write its next program.

```typescript
async () => {
  let total = 0;
  for (let page = 1; page <= 5; page++) {
    const values = await tickets.list({ page });
    for (const n of values) total += n;
  }
  return total;
}
```

## Startup and restarts

The worker compiles the bundled engines in parallel and keeps their compiled code in memory. Reuse the worker across requests. Each program is still type-checked and runs in a fresh JavaScript VM. To overlap startup with other application initialization, start `provider.WarmUpAsync()` early and await that task before the first agent run.

For frequent process restarts, you can opt into a disk cache. A cache entry contains executable code for the bundled engines. Use an absolute path in private application storage that only trusted code can modify. Keep it outside the agent workspace and shared temporary directories.

```csharp
// Keep this worker alive for the lifetime of the agent.
await using var worker = new CodeModeWorker
{
    CompilationCacheDirectory = Path.Combine(privateAppDirectory, "CodeMode", "engines")
};
var provider = options.UseCodeMode(o => o.Worker = worker);
```

The first start builds the cache. Subsequent workers can load compatible entries. The cache stores no user programs, tool declarations or results. Allow about 185 MiB per engine pair on Windows x64. Updates can create additional entries. You can remove the directory when workers have stopped. An unavailable directory falls back to memory. Leave the property unset for memory-only operation.

## Authorize calls and resume

Treat every nested call as untrusted input. Register only functions you explicitly authorize for generated code. The default exposes ordinary functions supplied directly to ChatOptions or the runtime. Functions from earlier context providers require a policy. Interactive, shell, recursive and MAF approval-wrapped functions stay direct. Use an allowlist when authorization depends on host middleware. MAF does not automatically run per-function middleware for nested calls. Set `InvokeAsync` to route them through the host's current authorization, validation, hooks and secret filtering. Type declarations cannot enforce access controls. Prevent a script from forwarding sensitive data to unrelated tools.

```csharp
var store = new CodeModeStore(privateSessionDirectory, secretKey); // 32 random bytes held by the host
var runtime = new CodeModeRuntime([list, createTicket], new()
{
    StoreFactory = _ => store,
    Policy = f => f.Name switch
    {
        "mcp__tickets__list" => CodeModeAccess.Allow,
        "create_ticket" => CodeModeAccess.RequireApproval,
        _ => CodeModeAccess.DirectOnly
    }
});
var result = await runtime.ExecuteAsync("async () => tools.create_ticket({title:'Review'})");
// In your trusted approval UI, show the exact tool and arguments from result.Pending.
// On explicit approval, pass both the saved execution ID and that pending sequence.
var resumed = await runtime.ApproveAsync(executionId, sequence);
```

For agent registration use the same options delegate and `provider.ForSession(session)`. Inspect `Store.Pending()` after a pause. Only the host may approve or call `Reject(id, sequence)`. Send the resulting outcome back to your conversation through your normal continuation flow. Each new approval requires its own decision. Recreate a runtime after restart with the same tools, policy, private directory and key. Use one store per authenticated account/session. The in-memory default lasts only for that session. Use a private directory outside the workspace for persistence. Protect the key separately. Records contain source, arguments and results. The file store authenticates and encrypts records with AES-GCM.

Replay checks operation order, arguments and tool identity. Completed calls return their recorded results. Await calls sequentially. Wrap nondeterministic calculations in `await codemode.step("clock", () => Date.now())`. Keep tool calls outside steps. An interruption after dispatch can leave a running record with an uncertain outcome. Reconcile it with the external service before any retry. Then call `EndInterrupted(id)` to mark the run as failed so that you can roll it back or delete it. Rollback skips entries whose `Completed` value is false because their outcome is unknown. Use the execution ID and sequence as an idempotency key where supported. No automatic retry of uncertain actions. Rejection and expiry do not undo past calls. Register host-authorized `Revert` callbacks for reversible operations and use `RollbackAsync(id)` for reverse-order compensation. Unsupported operations remain applied.

Only the host can promote completed code with `Store.SaveSnippet("totals", result.ExecutionId, "Sum pages")`. Review code for embedded data first. A script can then call `await codemode.run("totals", input)`. Use `Store.Snippets()`, `Store.DeleteSnippet(name)`, `Store.Executions()`, `ExpirePaused()` and `Store.DeleteExecution(id)` for management.

## Operational limits

Each script gets a new VM, no mounted directories, network APIs or environment. The compiler sees only in-memory inputs, an in-memory output file and bundled TypeScript libraries. A process serializes requests and caches compiled modules. Supply a dedicated `CodeModeWorker` when independent concurrency or explicit disposal matters. Start-up uses a separate 90-second limit. Default run limits are 30 seconds, 64 MiB guest memory, 50 SDK operations, 1 MiB per intermediate value, 64 KiB final output and 8 MiB per journal. Guest memory is separate from compiler and worker overhead. Host functions must honor cancellation. A timeout terminates the worker and the next call starts a new process. The worker also exits when its host process ends. For an unexpected failure, `CodeModeResult.Exception` holds the host-side cause. It can contain sensitive details and is never sent to the model. Isolation is software-based. Telemetry excludes code, arguments and tool results. Subscribe to the `CodeMode.AgentFramework` ActivitySource and Meter for spans, host call counts and execution duration.

The compiler package is experimental. For Swift integrations the NuGet archive includes a low-level transport example under the swift directory. The native host supplies policy, discovery and durable state in that arrangement. Test your target platform, company security policies, model behavior and native signing requirements before distribution.

## Upgrade from preview.3

Finish or reject paused runs before you upgrade a durable store. Preview.3 did not record that a call returning null or nothing had finished, so those runs still require reconciliation. Nullable objects are now typed with `| null`. Saved snippets that read them without a check fail type checking until you update them. Tools whose names collided now register instead of throwing.

## Agent skill

The NuGet archive contains `skills/codemode/SKILL.md`. To install it in a repository using Codex, copy the entire `codemode` folder from the extracted package into `.agents/skills/`. Agents can then discover it automatically or you can request `$codemode`. For other hosts, add the file to the host's skill directory. Register `UseCodeMode` in the host first. The provider supplies its own concise tool instructions even without the optional skill.

## Distribution

CodeMode is an independent extension for Microsoft Agent Framework. The archive includes `LICENSE.txt` and third-party licenses and notices in `notices/`. Keep the applicable notices with redistributions.
