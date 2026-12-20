#pragma warning disable MAAI001
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeMode.AgentFramework.Tests;

public sealed class RuntimeTests
{
    private sealed class WorkerFactAttribute : FactAttribute
    {
        public WorkerFactAttribute()
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) Skip = "Desktop workers target Windows and macOS.";
        }
    }

    [WorkerFact]
    public async Task TypeScriptChecksRunBeforeAnyHostCall()
    {
        int calls = 0;
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create((int id) => ++calls, "find")]);
        var result = await runtime.ExecuteAsync("async () => { await tools.find({ id: 'wrong' }); return true; }");
        Assert.Equal(ExecutionStatus.Failed, result.Status);
        Assert.Contains("TS2322", result.Error);
        Assert.Equal(0, calls);
    }

    [WorkerFact]
    public async Task PagesAreProcessedLocallyThroughTypedConnectorAndDynamicLookup()
    {
        int pages = 0;
        var tool = AIFunctionFactory.Create((int page) =>
        {
            pages++;
            return new[] { page, page + 1 };
        }, "mcp__tickets__list", "Read tickets");
        var runtime = new CodeModeRuntime([tool]);
        var result = await runtime.ExecuteAsync("""
            async () => {
              const path = (await codemode.search("tickets")).results[0].path;
              const doc = await codemode.describe(path);
              const totals: number[] = [];
              for (let page = 1; page <= 5; page++) {
                const rows = page === 1 ? await codemode.call(path, {page}) : await tickets.list({page});
                totals.push(...rows);
              }
              return { count: totals.length, total: totals.reduce((a,b) => a+b), signature: doc.signature };
            }
            """);
        Assert.True(result.Status == ExecutionStatus.Completed, result.Error);
        Assert.Equal(5, pages);
        Assert.Equal(35, result.Value!.Value.GetProperty("total").GetInt32());
        Assert.Contains("number", result.Value.Value.GetProperty("signature").GetString());
        Assert.Equal(7, runtime.Store.Executions().Single().Entries.Count);
    }

    [WorkerFact]
    public async Task ApprovalPersistsAndReplaysAcrossRuntimeRestartAndRollbackIsExplicit()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            byte[] key = RandomNumberGenerator.GetBytes(32);
            var options = new CodeModeProviderOptions
            {
                StoreFactory = _ => new(dir.FullName, key),
                Policy = f => f.Name == "write" ? CodeModeAccess.RequireApproval : CodeModeAccess.Allow
            };
            int reads = 0;
            List<int> writes = [], undo = [];
            var read = AIFunctionFactory.Create(() => ++reads, "read");
            var write = AIFunctionFactory.Create((int id) => { writes.Add(id); return id; }, "write");
            options.Revert["write"] = (call, _) => { undo.Add(call.Result.GetInt32()); return ValueTask.CompletedTask; };
            var runtime = new CodeModeRuntime([read, write], options);
            const string code = """
                async () => {
                  const stamp = await codemode.step("time", () => Date.now());
                  const id = await tools.read();
                  try { await tools.write({id}); } catch {}
                  await tools.write({id:id+1});
                  return { stamp, id };
                }
                """;
            var first = await runtime.ExecuteAsync(code);
            Assert.True(first.Status == ExecutionStatus.Paused, first.Error);
            Assert.Equal("write", first.Pending!.Tool);
            Assert.Empty(writes);
            Assert.DoesNotContain("tools.write", File.ReadAllText(Directory.GetFiles(dir.FullName, "*.cm").Single()));
            Assert.ThrowsAny<CryptographicException>(() => new CodeModeStore(dir.FullName, RandomNumberGenerator.GetBytes(32)).Pending().ToArray());
            var restarted = new CodeModeRuntime([read, write], options);
            var pending = Assert.Single(restarted.Store.Pending());
            var second = await restarted.ApproveAsync(pending.Id, first.Pending.Sequence);
            Assert.True(second.Status == ExecutionStatus.Paused, second.Error);
            Assert.Equal([1], writes);
            await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ApproveAsync(pending.Id, first.Pending.Sequence));
            var final = await restarted.ApproveAsync(pending.Id, second.Pending!.Sequence);
            Assert.True(final.Status == ExecutionStatus.Completed, final.Error);
            Assert.Equal(1, reads);
            Assert.Equal([1, 2], writes);
            Assert.Equal(2, await restarted.RollbackAsync(pending.Id));
            Assert.Equal([2, 1], undo);
            Assert.Equal(0, await restarted.RollbackAsync(pending.Id));
        }
        finally { dir.Delete(true); }
    }

    [WorkerFact]
    public async Task RevocationRejectionAndChangedIdentityFailClosed()
    {
        int writes = 0;
        var tool = AIFunctionFactory.Create(() => ++writes, "change");
        var options = new CodeModeProviderOptions { Policy = _ => CodeModeAccess.RequireApproval };
        var runtime = new CodeModeRuntime([tool], options);
        var first = await runtime.ExecuteAsync("async () => tools.change()");
        var pending = first.Pending!;
        Assert.Equal(ExecutionStatus.Rejected, runtime.Reject(first.ExecutionId, pending.Sequence).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ApproveAsync(first.ExecutionId, pending.Sequence));
        var next = await runtime.ExecuteAsync("async () => tools.change()");
        options.Policy = _ => CodeModeAccess.DirectOnly;
        Assert.Equal(ExecutionStatus.Failed, (await runtime.ApproveAsync(next.ExecutionId, next.Pending!.Sequence)).Status);
        Assert.Equal(0, writes);
    }

    [WorkerFact]
    public async Task HostPromotesTypedParameterizedSnippet()
    {
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create((int a) => 2 * a, "doubleIt")]);
        var first = await runtime.ExecuteAsync("async (input: {a:number}) => tools.doubleIt(input)", new { a = 3 });
        Assert.True(first.Status == ExecutionStatus.Completed, first.Error);
        runtime.Store.SaveSnippet("double", first.ExecutionId, "Double input");
        Assert.Contains("snippet", runtime.Search("double").ToString());
        var second = await runtime.ExecuteAsync("async () => codemode.run('double', {a:21})");
        Assert.True(second.Status == ExecutionStatus.Completed, second.Error);
        Assert.Equal(42, second.Value!.Value.GetInt32());
        runtime.Store.DeleteSnippet("double");
        Assert.Empty(runtime.Store.Snippets());
    }

    [WorkerFact]
    public async Task CachedEnginesSurviveRestartAndStillTypeCheckNewPrograms()
    {
        var dir = Directory.CreateTempSubdirectory("CodeMode-engines-");
        try
        {
            await using (var first = new CodeModeWorker { CompilationCacheDirectory = dir.FullName })
            {
                await first.WarmUpAsync();
                var result = await new CodeModeRuntime([], new() { Worker = first })
                    .ExecuteAsync("async () => { const n: number = 40; return n + 2; }");
                Assert.Equal(42, result.Value!.Value.GetInt32());
            }
            var files = dir.GetFiles("*", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            var writes = files.Select(file => file.LastWriteTimeUtc).ToArray();
            await using var second = new CodeModeWorker { CompilationCacheDirectory = dir.FullName };
            var runtime = new CodeModeRuntime([], new() { Worker = second, MemoryLimitMB = 16 });
            var invalid = await runtime.ExecuteAsync("async () => { const n: number = 'bad'; return n; }");
            Assert.Contains("TS2322", invalid.Error);
            var result2 = await runtime.ExecuteAsync("async () => { const n: number = 6; return n * 9; }");
            Assert.Equal(54, result2.Value!.Value.GetInt32());
            Assert.Equal(writes, files.Select(file => File.GetLastWriteTimeUtc(file.FullName)));
            Assert.Equal(files.Length, dir.GetFiles("*", SearchOption.AllDirectories).Length);
        }
        finally { dir.Delete(true); }
    }

    [WorkerFact]
    public async Task UnavailableCacheFallsBackToInMemoryCompilation()
    {
        string file = Path.GetTempFileName();
        try
        {
            await using var worker = new CodeModeWorker { CompilationCacheDirectory = file };
            var result = await new CodeModeRuntime([], new() { Worker = worker }).ExecuteAsync("async () => 42");
            Assert.Equal(42, result.Value!.Value.GetInt32());
            Assert.Equal(0, new FileInfo(file).Length);
        }
        finally { File.Delete(file); }
    }

    [WorkerFact]
    public async Task WorkerHasNoAmbientHostObjectsAndNoStateAcrossCalls()
    {
        var runtime = new CodeModeRuntime([]);
        var probe = await runtime.ExecuteAsync("""
            async () => {
              const g = globalThis as any;
              g.customValue = 5;
              return ["fetch","require","Deno","process","Bun","WebSocket","console"].filter(name => name in g);
            }
            """);
        Assert.True(probe.Status == ExecutionStatus.Completed, probe.Error);
        Assert.Empty(probe.Value!.Value.EnumerateArray());
        var second = await runtime.ExecuteAsync("async () => (globalThis as any).customValue ?? 0");
        Assert.Equal(0, second.Value!.Value.GetInt32());
    }

    [WorkerFact]
    public async Task GuardedToolsStayDirectAndLimitsStopSubsequentCalls()
    {
        int calls = 0;
        var tool = AIFunctionFactory.Create(() => ++calls, "tick");
        var guarded = new ApprovalRequiredAIFunction(AIFunctionFactory.Create(() => ++calls, "guarded"));
        var runtime = new CodeModeRuntime([tool, guarded], new() { MaxToolCalls = 2, MaxResultBytes = 200 });
        Assert.DoesNotContain("guarded", runtime.TypeScriptDeclarations);
        var denial = await runtime.ExecuteAsync("async () => codemode.call('tools.guarded')");
        Assert.Equal(ExecutionStatus.Failed, denial.Status);
        Assert.Equal(0, calls);
        var result = await runtime.ExecuteAsync("async () => {for(let i=0;i<3;i++) await tools.tick();}");
        Assert.Contains("budget", result.Error);
        Assert.Equal(2, calls);
        var oversized = await runtime.ExecuteAsync("async () => 'x'.repeat(1000)");
        Assert.Contains("byte limit", oversized.Error);
    }

    [WorkerFact]
    public async Task WatchdogStopsInfiniteLoop()
    {
        var runtime = new CodeModeRuntime([], new() { ExecutionTimeout = TimeSpan.FromSeconds(2) });
        var result = await runtime.ExecuteAsync("async () => { while(true) {} }");
        Assert.Contains("timed out", result.Error);
    }

    [WorkerFact]
    public async Task RealMafInvokesCodeModeAndReturnsOnlyFinalAnswer()
    {
        int calls = 0;
        var tool = AIFunctionFactory.Create((int value) => { calls++; return value * 2; }, "twice");
        var options = new ChatClientAgentOptions { ChatOptions = new() { Tools = [tool] } };
        var provider = options.UseCodeMode(o => o.Mode = CodeModeUsage.CodeModeOnly);
        using var client = new Model();
        var agent = new ChatClientAgent(client, options);
        var session = await agent.CreateSessionAsync();
        var response = await agent.RunAsync("double 21", session);
        Assert.Equal("42", response.Text);
        Assert.Equal(1, calls);
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(["codemode"], client.Tools[0]);
        Assert.Contains("42", client.Requests.Last().SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result!.ToString());
        Assert.Single(provider.ForSession(session).Store.Executions());
        Assert.Empty(provider.ForSession(await agent.CreateSessionAsync()).Store.Executions());
    }

    [WorkerFact]
    public async Task ParallelApprovalUsesOneDispatchAndNewInstructionsCannotReplaceAReviewedWrite()
    {
        int calls = 0;
        var tool = AIFunctionFactory.Create(() => ++calls, "change");
        var config = new ChatClientAgentOptions { ChatOptions = new() { Tools = [tool] } };
        var provider = config.UseCodeMode(o => o.Policy = _ => CodeModeAccess.RequireApproval);
        Assert.Empty(config.ChatOptions.Tools!);
        var runtime = provider.ForSession();
        var result = await runtime.ExecuteAsync("async () => tools.change()");
        var resume = runtime.ApproveAsync(result.ExecutionId, result.Pending!.Sequence);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ApproveAsync(result.ExecutionId, result.Pending.Sequence));
        Assert.Equal(ExecutionStatus.Completed, (await resume).Status);
        Assert.Equal(1, calls);
    }

    [WorkerFact]
    public async Task CancellationHonoredInsideHostPreventsLaterDispatch()
    {
        int writes = 0;
        using var cancel = new CancellationTokenSource();
        var options = new CodeModeProviderOptions
        {
            InvokeAsync = async (call, ct) =>
            {
                if (call.Function.Name == "change") ++writes;
                await cancel.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return 0;
            }
        };
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create(() => 0, "read"), AIFunctionFactory.Create(() => 1, "change")], options);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.ExecuteAsync(
            "async () => {await tools.read(); return await tools.change();}", cancellationToken: cancel.Token));
        Assert.Equal(0, writes);
        Assert.Equal(ExecutionStatus.Cancelled, Assert.Single(runtime.Store.Executions()).Status);
    }

    [WorkerFact]
    public async Task StaleApprovalExpiresAndNeverDispatches()
    {
        var time = new Clock();
        int changes = 0;
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create(() => ++changes, "change")],
            new() { Policy = _ => CodeModeAccess.RequireApproval, TimeProvider = time });
        var result = await runtime.ExecuteAsync("async () => tools.change()");
        time.Now = time.Now.AddDays(1);
        Assert.Equal(ExecutionStatus.Expired, (await runtime.ApproveAsync(result.ExecutionId, result.Pending!.Sequence)).Status);
        Assert.Equal(0, changes);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [WorkerFact]
    public async Task MemoryExhaustionIsConfinedToOneScript()
    {
        var runtime = new CodeModeRuntime([], new() { MemoryLimitMB = 16 });
        var failure = await runtime.ExecuteAsync("async () => new Uint8Array(64 * 1024 * 1024).length");
        Assert.Equal(ExecutionStatus.Failed, failure.Status);
        var next = await runtime.ExecuteAsync("async () => 10");
        Assert.Equal(10, next.Value!.Value.GetInt32());
    }

    [WorkerFact]
    public async Task SnapshotCannotResumeAgainstAChangedToolSignature()
    {
        int writes = 0;
        var store = new CodeModeStore();
        var options = new CodeModeProviderOptions { Policy = _ => CodeModeAccess.RequireApproval, StoreFactory = _ => store };
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create(() => ++writes, "doIt", "First definition")], options);
        var pending = await runtime.ExecuteAsync("async () => tools.doIt()");
        var changed = new CodeModeRuntime([AIFunctionFactory.Create(() => ++writes, "doIt", "Different definition")], options);
        var result = await changed.ApproveAsync(pending.ExecutionId, pending.Pending!.Sequence);
        Assert.Contains("diverged", result.Error);
        Assert.Equal(0, writes);
    }

    [Fact]
    public void ModesAndHarnessRegistrationAreOptIn()
    {
        var direct = AIFunctionFactory.Create(() => "ok", "get");
        var options = new HarnessAgentOptions { ChatOptions = new() { Tools = [direct] } };
        var provider = options.UseCodeMode();
        Assert.Contains(provider, options.AIContextProviders!);
        Assert.Contains(direct, options.ChatOptions.Tools!);
        Assert.Throws<InvalidOperationException>(() => options.UseCodeMode());
        var chat = new ChatClientAgentOptions
        {
            ChatOptions = new() { Tools = [direct, AIFunctionFactory.Create(() => "ok", "mcp__example__get")] }
        };
        chat.UseCodeMode(o => o.Mode = CodeModeUsage.PreferCodeMode);
        Assert.Equal([direct], chat.ChatOptions.Tools);
    }

    private sealed class Model : IChatClient
    {
        public List<ChatMessage[]> Requests { get; } = [];
        public List<string[]> Tools { get; } = [];
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Add([.. messages]);
            Tools.Add([.. (options?.Tools ?? []).Select(t => t.Name)]);
            ChatMessage reply = Requests.Count == 1
                ? new(ChatRole.Assistant, [new FunctionCallContent("code", "codemode", new Dictionary<string,object?>
                    { ["code"] = "async () => tools.twice({value:21})" })])
                : new(ChatRole.Assistant, "42");
            return Task.FromResult(new ChatResponse(reply));
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates()) yield return update;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
