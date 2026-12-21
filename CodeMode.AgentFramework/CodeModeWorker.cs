using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace CodeMode.AgentFramework;

/// <summary>A reusable compiler process. Each execution gets an independent QuickJS VM.</summary>
public sealed class CodeModeWorker(string? executable = null) : IAsyncDisposable
{
    internal static readonly CodeModeWorker Shared = new();
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly SemaphoreSlim gate = new(1);
    private Process? child;
    private bool disposed;
    private static readonly AsyncLocal<bool> InCallback = new();

    /// <summary>
    /// Optional trusted, private, absolute directory for compiled TypeScript and QuickJS engines.
    /// The files contain executable code. Keep the directory outside workspaces and inaccessible
    /// to untrusted writers. The default keeps compiled code in process memory only.
    /// </summary>
    public string? CompilationCacheDirectory { get; init; }

    public static string RuntimeIdentifier => (OperatingSystem.IsWindows() ? "win-" : OperatingSystem.IsMacOS() ? "osx-" : "linux-")
        + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    private string FindWorker()
    {
        if (executable != null) return Path.GetFullPath(executable);
        string name = OperatingSystem.IsWindows() ? "codemode-worker.exe" : "codemode-worker";
        var file = Path.Combine(AppContext.BaseDirectory, name);
        if (!File.Exists(file)) file = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeIdentifier, "native", name);
        if (!File.Exists(file)) throw new PlatformNotSupportedException($"Missing CodeMode worker for {RuntimeIdentifier}.");
        return file;
    }

    private async Task StartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (child is { HasExited: false }) return;
        Stop();
        var start = new ProcessStartInfo(FindWorker())
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8,
            WorkingDirectory = Path.GetTempPath()
        };
        start.Environment.Clear();
        if (CompilationCacheDirectory is { } directory)
        {
            if (!Path.IsPathFullyQualified(directory))
                throw new ArgumentException("The compilation cache directory must be an absolute path.", nameof(CompilationCacheDirectory));
            start.Environment["CODEMODE_COMPILATION_CACHE"] = Path.GetFullPath(directory);
        }
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        start.Environment["TMPDIR"] = start.Environment["TEMP"] = Path.GetTempPath();
        child = Process.Start(start) ?? throw new IOException("Could not start the CodeMode worker.");
        _ = child.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        startup.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            if ((await ReadAsync(startup.Token)).GetProperty("op").GetString() != "ready")
                throw new InvalidDataException("Invalid CodeMode handshake.");
        }
        catch { Stop(); throw; }
    }

    public async Task WarmUpAsync(CancellationToken cancellationToken = default)
    {
        if (InCallback.Value) throw new InvalidOperationException("Recursive CodeMode execution is disabled.");
        await gate.WaitAsync(cancellationToken);
        try { await StartAsync(cancellationToken); }
        finally { gate.Release(); }
    }

    internal async Task<JsonElement> ExecuteAsync(object request, TimeSpan timeout,
        Func<JsonElement, CancellationToken, ValueTask<JsonElement>> handle, CancellationToken token)
    {
        if (InCallback.Value) throw new InvalidOperationException("Recursive CodeMode execution is disabled.");
        await gate.WaitAsync(token);
        try
        {
            try { await StartAsync(token); }
            catch (Exception e) when (!token.IsCancellationRequested) { throw new WorkerStartException(e); }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(timeout);
            var ct = limit.Token;
            try
            {
                await SendAsync(request, ct);
                while (true)
                {
                    var response = await ReadAsync(ct);
                    switch (response.GetProperty("op").GetString())
                    {
                        case "done": return response.GetProperty("value");
                        case "error": throw new GuestError(response.GetProperty("error").GetString() ?? "Execution failed.");
                    }
                    try
                    {
                        InCallback.Value = true;
                        var result = await handle(response, ct);
                        await SendAsync(new { op = "result", value = result }, ct);
                    }
                    catch when (!ct.IsCancellationRequested)
                    {
                        // Discard the VM on a host refusal, including a pause. No guest catch block can keep running.
                        try
                        {
                            await SendAsync(new { op = "abort" }, ct);
                            if ((await ReadAsync(ct)).GetProperty("op").GetString() != "error") Stop();
                        }
                        catch { Stop(); }
                        throw;
                    }
                    finally { InCallback.Value = false; }
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                Stop();
                throw new GuestError("Execution timed out.");
            }
            catch (Exception e) when (e is IOException or JsonException or OperationCanceledException)
            {
                Stop();
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task SendAsync(object value, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(value, Wire.Json);
        if (Utf8.GetByteCount(json) >= 8 * 1024 * 1024 - 2) throw new GuestError("Message too large.");
        await child!.StandardInput.WriteLineAsync(json.AsMemory(), ct);
    }

    private async Task<JsonElement> ReadAsync(CancellationToken ct)
    {
        string line = await child!.StandardOutput.ReadLineAsync(ct) ?? throw new EndOfStreamException("CodeMode worker exited.");
        if (line.Length > 8 * 1024 * 1024) throw new InvalidDataException("Worker response too large.");
        return JsonSerializer.Deserialize<JsonElement>(line, Wire.Json);
    }

    private void Stop()
    {
        if (child == null) return;
        try { if (!child.HasExited) child.Kill(); }
        catch (InvalidOperationException) { }
        finally { child.Dispose(); child = null; }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { disposed = true; Stop(); }
        finally { gate.Release(); }
    }
}

internal static class Wire
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 48 };
    internal static JsonElement Value(object? value) => JsonSerializer.SerializeToElement(value, Json);
}

internal sealed class WorkerStartException(Exception inner) : Exception("The CodeMode worker could not start.", inner);
internal sealed class GuestError(string message) : Exception(message);
