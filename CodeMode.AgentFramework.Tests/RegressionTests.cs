#pragma warning disable MAAI001
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeMode.AgentFramework.Tests;

public sealed class RegressionTests
{
    private sealed class WorkerFactAttribute : FactAttribute
    {
        public WorkerFactAttribute()
        {
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) Skip = "Desktop workers target Windows and macOS.";
        }
    }

    private static CodeModeProviderOptions ApproveWrites() => new()
    {
        Policy = f => f.Name == "write" ? CodeModeAccess.RequireApproval : CodeModeAccess.Allow
    };

    // Journals are still written when the worker cannot start, which exercises the store without a compiler.
    private static CodeModeWorker Missing => new(Path.Combine(Path.GetTempPath(), "missing", "codemode-worker"));

    [WorkerFact]
    public async Task VoidToolsAndNullStepsReplayAfterApproval()
    {
        int logs = 0, writes = 0;
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create(() => { logs++; }, "log"),
            AIFunctionFactory.Create(() => { writes++; }, "write")], ApproveWrites());
        var first = await runtime.ExecuteAsync(
            "async () => { await tools.log(); const s = await codemode.step('s', () => null); await tools.write(); return s === null; }");
        Assert.True(first.Status == ExecutionStatus.Paused, first.Error);
        var final = await runtime.ApproveAsync(first.ExecutionId, first.Pending!.Sequence);
        Assert.True(final.Status == ExecutionStatus.Completed, final.Error);
        Assert.True(final.Value!.Value.GetBoolean());
        Assert.Equal((1, 1), (logs, writes));
        Assert.All(runtime.Store.Executions().Single().Entries, e => Assert.True(e.Completed));
    }

    [WorkerFact]
    public async Task VoidToolsAreCompensated()
    {
        List<JsonValueKind> undone = [];
        var options = new CodeModeProviderOptions();
        options.Revert["send"] = (call, _) => { undone.Add(call.Result.ValueKind); return ValueTask.CompletedTask; };
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create(() => { }, "send")], options);
        var run = await runtime.ExecuteAsync("async () => { await tools.send(); return 1; }");
        Assert.Equal(1, await runtime.RollbackAsync(run.ExecutionId));
        Assert.Equal([JsonValueKind.Null], undone);
    }

    [Theory]
    [InlineData("run_shell")]
    [InlineData("write", "write")]
    public async Task ToolsOutsideTheCatalogKeepTheRequiredApproval(params string[] names)
    {
        int calls = 0;
        var options = new ChatClientAgentOptions
        {
            ChatOptions = new() { Tools = [.. names.Select(n => AIFunctionFactory.Create(() => ++calls, n))] }
        };
        options.UseCodeMode(o => o.Policy = _ => CodeModeAccess.RequireApproval);
        Assert.Equal(names, options.ChatOptions.Tools!.Select(t => t.Name));
        Assert.All(options.ChatOptions.Tools!, t => Assert.NotNull(t.GetService(typeof(ApprovalRequiredAIFunction))));
        using var client = new DirectCaller(names[0]);
        if (names.Length == 1)
        {
            await new ChatClientAgent(client, options).RunAsync("go");
            Assert.True(client.Called);
        }
        else await Assert.ThrowsAsync<InvalidOperationException>(() => new ChatClientAgent(client, options).RunAsync("go"));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task MafItselfRejectsDuplicateToolNames()
    {
        int calls = 0;
        var options = new ChatClientAgentOptions
        {
            ChatOptions = new() { Tools = [AIFunctionFactory.Create(() => ++calls, "write"), AIFunctionFactory.Create(() => ++calls, "write")] }
        };
        using var client = new DirectCaller("write");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ChatClientAgent(client, options).RunAsync("go"));
        Assert.Equal(0, calls);
    }

    [WorkerFact]
    public async Task PendingActionOverTheJournalLimitFailsTheRun()
    {
        int writes = 0;
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create(() => new string('x', 1_000_000), "read"),
            AIFunctionFactory.Create((string s) => ++writes, "write")], ApproveWrites());
        var result = await runtime.ExecuteAsync(
            "async () => { for (let i = 0; i < 8; i++) await tools.read(); await tools.write({ s: 'y'.repeat(300000) }); }");
        Assert.Equal(ExecutionStatus.Failed, result.Status);
        Assert.Contains("byte limit", result.Error);
        Assert.Null(result.Pending);
        Assert.Equal(0, writes);
        runtime.Store.DeleteExecution(result.ExecutionId);
        Assert.Empty(runtime.Store.Executions());
    }

    [WorkerFact]
    public async Task HostCanEndAnInterruptedRunAndFenceItsNextDispatch()
    {
        int calls = 0;
        CodeModeRuntime runtime = null!;
        var options = new CodeModeProviderOptions
        {
            InvokeAsync = (call, _) =>
            {
                calls++;
                Assert.Equal(ExecutionStatus.Failed, runtime.EndInterrupted(call.ExecutionId).Status);
                return ValueTask.FromResult<object?>(1);
            }
        };
        runtime = new([AIFunctionFactory.Create(() => 1, "write")], options);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.ExecuteAsync("async () => { await tools.write(); await tools.write(); }"));
        Assert.Equal(1, calls);
        var ended = Assert.Single(runtime.Store.Executions());
        Assert.Equal(ExecutionStatus.Failed, ended.Status);
        Assert.False(Assert.Single(ended.Entries).Completed);
        Assert.Throws<InvalidOperationException>(() => runtime.EndInterrupted(ended.Id));
        runtime.Store.DeleteExecution(ended.Id);
    }

    [Fact]
    public async Task InMemoryRetentionDropsTheOldestRuns()
    {
        var runtime = new CodeModeRuntime([], new() { Worker = Missing });
        List<Guid> ids = [];
        for (int i = 0; i < 140; i++) ids.Add((await runtime.ExecuteAsync("async () => 1")).ExecutionId);
        Assert.Equal(ids.TakeLast(128), runtime.Store.Executions().Select(e => e.Id));
    }

    [Fact]
    public async Task StoresSharingADirectoryWaitForEachOther()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                var runtime = new CodeModeRuntime([], new() { Worker = Missing, StoreFactory = _ => new(dir.FullName, new byte[32]) });
                for (int i = 0; i < 15; i++)
                {
                    await runtime.ExecuteAsync("async () => 1");
                    Assert.NotEmpty(runtime.Store.Executions());
                }
            })));
            var saved = new CodeModeStore(dir.FullName, new byte[32]).Executions().ToArray();
            Assert.Equal(60, saved.Length);
            Assert.All(saved, e => Assert.Equal(ExecutionStatus.Failed, e.Status));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task WorkerSetupFailureIsReportedToTheHost()
    {
        var result = await new CodeModeRuntime([], new() { Worker = Missing }).ExecuteAsync("async () => 1");
        Assert.Contains("could not start", result.Error);
        Assert.NotNull(result.Exception);
        Assert.DoesNotContain("exception", JsonSerializer.Serialize(result), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CollidingNamesGetStablePathsInAnyOrder()
    {
        var tools = new[] { "mcp__a__get-user", "mcp__a__get_user", "mcp__a__get.user" }
            .Select(n => AIFunctionFactory.Create(() => 1, n, n)).ToArray();
        var runtime = new CodeModeRuntime(tools);
        Assert.Equal("mcp__a__get_user", runtime.Describe("a.get_user").GetProperty("description").GetString());
        string[] Paths(CodeModeRuntime r) => [.. r.Search("get").GetProperty("results").EnumerateArray().Select(e => e.GetProperty("path").GetString()!)];
        Assert.Equal(3, Paths(runtime).Distinct().Count());
        Assert.Equal(Paths(runtime), Paths(new CodeModeRuntime(tools.Reverse())));
    }

    public sealed record Address(string City);
    public sealed record Person(string Name, Address? Home);

    [WorkerFact]
    public async Task NullableObjectsMustBeChecked()
    {
        var runtime = new CodeModeRuntime([AIFunctionFactory.Create(() => new Person("a", null), "get")]);
        var unchecked_ = await runtime.ExecuteAsync("async () => (await tools.get()).home.city");
        Assert.Contains("TS2531", unchecked_.Error);
        var result = await runtime.ExecuteAsync("async () => (await tools.get()).home?.city ?? 'none'");
        Assert.True(result.Status == ExecutionStatus.Completed, result.Error);
        Assert.Equal("none", result.Value!.Value.GetString());
    }

    [WorkerFact]
    public Task BusyWorkerExitsWhenTheHostDisappears() => AssertBusyWorkerExits(0, closeInput: true);

    [WorkerFact]
    public Task BusyWorkerExitsAfterItsOwnDeadline() => AssertBusyWorkerExits(500, closeInput: false);

    private static async Task AssertBusyWorkerExits(int timeoutMs, bool closeInput)
    {
        string name = OperatingSystem.IsWindows() ? "codemode-worker.exe" : "codemode-worker";
        using var worker = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Assert.Contains("ready", await worker.StandardOutput.ReadLineAsync(limit.Token));
            // The search call proves that the script is running before the loop starts.
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                code = "async () => { await codemode.search(''); while (true) {} }",
                declarations = new CodeModeRuntime([]).TypeScriptDeclarations,
                paths = Array.Empty<string>(), memoryMB = 64, maxCalls = 5, timeoutMs
            }));
            Assert.Contains("search", await worker.StandardOutput.ReadLineAsync(limit.Token));
            await worker.StandardInput.WriteLineAsync("""{"op":"result","value":{}}""");
            await Task.Delay(300, limit.Token);
            if (closeInput) worker.StandardInput.Close();
            await worker.WaitForExitAsync(limit.Token);
        }
        finally { if (!worker.HasExited) worker.Kill(); }
    }

    private sealed class DirectCaller(string tool) : IChatClient
    {
        public bool Called { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var reply = Called ? new ChatMessage(ChatRole.Assistant, "done")
                : new(ChatRole.Assistant, [new FunctionCallContent("1", tool, new Dictionary<string, object?>())]);
            Called = true;
            return Task.FromResult(new ChatResponse(reply));
        }
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
