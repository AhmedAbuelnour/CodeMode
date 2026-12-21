using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CodeMode.AgentFramework;

/// <summary>Execution and snippet storage for one security scope. Give each user/session a different store.</summary>
public sealed partial class CodeModeStore
{
    private readonly object gate = new();
    private readonly OrderedDictionary<string, byte[]> records = new(StringComparer.Ordinal);
    private readonly string? root;
    private readonly byte[]? key;
    private const int MaxRecordBytes = 8 * 1024 * 1024;

    public CodeModeStore() { }

    /// <summary>Persist records under a private, host-owned directory. Keep the 32-byte secret outside that directory.</summary>
    public CodeModeStore(string directory, ReadOnlySpan<byte> encryptionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (encryptionKey.Length != 32) throw new ArgumentException("Expected a 256-bit storage key.", nameof(encryptionKey));
        root = Directory.CreateDirectory(Path.GetFullPath(directory)).FullName;
        key = encryptionKey.ToArray();
    }

    private string[] Keys(string prefix)
    {
        lock (gate) return root is null
            ? records.Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).ToArray()
            : Directory.EnumerateFiles(root, prefix + "*.cm").Select(p => Path.GetFileNameWithoutExtension(p)).ToArray();
    }

    private byte[]? Load(string name)
    {
        if (root is null) return records.GetValueOrDefault(name);
        string path = Path.Combine(root, name + ".cm");
        if (!File.Exists(path)) return null;
        using var input = Retry(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        if (input.Length is < 28 or > MaxRecordBytes + 28) throw new InvalidDataException("Invalid CodeMode record.");
        byte[] data = new byte[(int)input.Length], plain = new byte[data.Length - 28];
        input.ReadExactly(data);
        using var cipher = new AesGcm(key!, 16);
        cipher.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(name));
        return plain;
    }

    private T? Read<T>(string name) where T : class
    {
        lock (gate) return Load(name) is { } data ? JsonSerializer.Deserialize<T>(data, Wire.Json) : null;
    }

    // Another store instance or process may briefly hold the lease or the record. Wait instead of losing a tool result.
    private static T Retry<T>(Func<T> open)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            try { return open(); }
            catch (Exception e) when ((e is UnauthorizedAccessException || e.GetType() == typeof(IOException))
                && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10))
            {
                Thread.Sleep(Random.Shared.Next(2, 20));
            }
        }
    }

    // Cross-process compare-and-swap. A stale approval or a second operator cannot dispatch the same pending write.
    private void Write(string name, byte[]? data, long? expectedRevision = null)
    {
        if (data?.Length > MaxRecordBytes) throw new GuestError("Execution journal exceeds its byte limit.");
        lock (gate)
        {
            using var lease = root == null ? null : Retry(() => new FileStream(Path.Combine(root, ".write.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            if (expectedRevision.HasValue && (Read<Journal>(name)?.Revision ?? 0) != expectedRevision)
                throw new InvalidOperationException("The execution has already changed.");
            if (root == null)
            {
                if (data == null) records.Remove(name);
                else
                {
                    if (!records.ContainsKey(name) && (records.Count >= 128 || records.Values.Sum(v => v.Length) > 32 * 1024 * 1024))
                    {
                        // In-memory retention only, oldest first. Never silently discard a pending run or saved snippet.
                        var oldest = records.Keys.Where(k => k.StartsWith("exec-", StringComparison.Ordinal))
                            .FirstOrDefault(k => Read<Journal>(k)?.Status is ExecutionStatus.Completed or ExecutionStatus.Failed
                                or ExecutionStatus.Cancelled or ExecutionStatus.Rejected or ExecutionStatus.Expired or ExecutionStatus.RolledBack);
                        if (oldest == null) throw new InvalidOperationException("All CodeMode records are active or saved. Clear a record first.");
                        records.Remove(oldest);
                    }
                    records[name] = data;
                }
                return;
            }
            var path = Path.Combine(root, name + ".cm");
            if (data == null) { File.Delete(path); return; }
            var tmp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                byte[] payload = new byte[data.Length + 28];
                RandomNumberGenerator.Fill(payload.AsSpan(0, 12));
                using var cipher = new AesGcm(key!, 16);
                cipher.Encrypt(payload.AsSpan(0, 12), data, payload.AsSpan(28), payload.AsSpan(12, 16), Encoding.UTF8.GetBytes(name));
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(payload);
                    stream.Flush(true);
                }
                Retry(() => { File.Move(tmp, path, true); return true; });
            }
            finally { File.Delete(tmp); }
        }
    }

    internal Journal Get(Guid id) => Read<Journal>("exec-" + id.ToString("N")) ?? throw new KeyNotFoundException("Unknown execution.");
    internal void Save(Journal journal)
    {
        var revision = journal.Revision;
        journal.Revision++;
        try { Write("exec-" + journal.Id.ToString("N"), JsonSerializer.SerializeToUtf8Bytes(journal, Wire.Json), revision); }
        catch { journal.Revision = revision; throw; }
    }

    public IEnumerable<CodeModeExecution> Executions() =>
        Keys("exec-").Select(Read<Journal>).OfType<Journal>().Select(j => j.Summary());
    public IEnumerable<CodeModeExecution> Pending() => Executions().Where(e => e.Status == ExecutionStatus.Paused);

    public void DeleteExecution(Guid id)
    {
        var journal = Get(id);
        if (journal.Status is ExecutionStatus.Paused or ExecutionStatus.Running)
            throw new InvalidOperationException("Execution is active.");
        Write("exec-" + id.ToString("N"), null, journal.Revision);
    }

    [GeneratedRegex(@"\A[a-z][a-z0-9_-]{0,63}\z")]
    private static partial Regex ValidName();
    private static string SnippetKey(string name) => ValidName().IsMatch(name)
        ? "snippet-" + name : throw new GuestError("Use a lowercase snippet name with letters, numbers, underscores or hyphens.");

    internal CodeModeSnippet Snippet(string name) => Read<CodeModeSnippet>(SnippetKey(name)) ?? throw new GuestError("Unknown snippet.");
    public IEnumerable<CodeModeSnippet> Snippets() => Keys("snippet-").Select(Read<CodeModeSnippet>).OfType<CodeModeSnippet>();
    public void DeleteSnippet(string name) => Write(SnippetKey(name), null);

    public CodeModeSnippet SaveSnippet(string name, Guid executionId, string description = "")
    {
        var journal = Get(executionId);
        if (journal.Status != ExecutionStatus.Completed) throw new InvalidOperationException("Only a successful run can become a snippet.");
        var snippet = new CodeModeSnippet(name, description, journal.Code,
            journal.Entries.Where(e => e.Op == "call").Select(e => e.Path).Distinct().ToArray());
        Write(SnippetKey(name), JsonSerializer.SerializeToUtf8Bytes(snippet, Wire.Json));
        return snippet;
    }
}

internal sealed class Journal
{
    public long Revision { get; set; }
    public Guid Id { get; init; } = Guid.NewGuid();
    public required DateTimeOffset Created { get; init; }
    public required string Code { get; init; }
    public JsonElement? Input { get; init; }
    public ExecutionStatus Status { get; set; }
    public PendingAction? Pending { get; set; }
    public List<Entry> Entries { get; init; } = [];
    public CodeModeExecution Summary() => new(Id, Created, Status, Pending,
        Entries.Select(e => new CodeModeAuditEntry(e.Op, e.Path, e.Completed, e.Reverted)).ToArray());
}

internal sealed class Entry
{
    public required string Op { get; init; }
    public required string Path { get; init; }
    public required JsonElement Args { get; init; }
    public string? Function { get; init; }
    public string? Fingerprint { get; init; }
    public JsonElement? Result { get; set; }
    // A JSON null result reads back as a missing one, so completion is recorded separately.
    // Journals written before this flag existed count as complete only when they hold a result.
    public bool Completed { get => field || Result.HasValue; set; }
    [JsonIgnore] public JsonElement Value => Result ?? Wire.Value(null);
    public void Complete(JsonElement value) { Result = value; Completed = true; }
    public bool Reverting { get; set; }
    public bool Reverted { get; set; }
}
