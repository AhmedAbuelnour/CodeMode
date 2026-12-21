#if os(macOS)
import Foundation

/// Thin transport for native hosts. Call from a background queue. Keep one instance per session.
/// The host owns policy, typed tool declarations and the journal. Only pass trusted worker URLs.
public final class CodeModeWorker: @unchecked Sendable {
    public enum Failure: Error {
        case invalidProtocol, messageTooLarge, stopped, guest(String)
    }

    private let executable: URL
    private let gate = NSLock()
    private var child: Process?
    private var input: FileHandle?
    private var output: FileHandle?

    public init(executable: URL) { self.executable = executable }

    deinit { stop() }

    private func stop() {
        if let child, child.isRunning { child.terminate() }
        try? input?.close()
        try? output?.close()
        child = nil
        input = nil
        output = nil
    }

    private func read() throws -> [String: Any] {
        guard let output else { throw Failure.stopped }
        var bytes = Data()
        repeat {
            let part = output.availableData
            guard !part.isEmpty else { throw Failure.stopped }
            bytes.append(part)
            guard bytes.count <= 8 * 1024 * 1024 else { throw Failure.messageTooLarge }
        } while bytes.last != 10
        guard let message = try JSONSerialization.jsonObject(with: bytes) as? [String: Any] else {
            throw Failure.invalidProtocol
        }
        return message
    }

    private func write(_ value: [String: Any]) throws {
        guard let input else { throw Failure.stopped }
        var bytes = try JSONSerialization.data(withJSONObject: value)
        guard bytes.count < 8 * 1024 * 1024 - 1 else { throw Failure.messageTooLarge }
        bytes.append(10)
        try input.write(contentsOf: bytes)
    }

    private func start() throws {
        if child?.isRunning == true { return }
        stop()
        let process = Process()
        let toWorker = Pipe(), fromWorker = Pipe()
        // A write after the worker stops must throw. The default SIGPIPE would end the host app.
        guard fcntl(toWorker.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1) == 0 else { throw Failure.stopped }
        process.executableURL = executable
        process.currentDirectoryURL = FileManager.default.temporaryDirectory
        process.environment = ["TMPDIR": FileManager.default.temporaryDirectory.path]
        process.standardInput = toWorker
        process.standardOutput = fromWorker
        process.standardError = FileHandle.nullDevice
        try process.run()
        child = process
        input = toWorker.fileHandleForWriting
        output = fromWorker.fileHandleForReading
        let watchdog = DispatchWorkItem { if process.isRunning { process.terminate() } }
        DispatchQueue.global().asyncAfter(deadline: .now() + 90, execute: watchdog)
        defer { watchdog.cancel() }
        guard try read()["op"] as? String == "ready" else { throw Failure.invalidProtocol }
    }

    /// Each callback gets an untrusted SDK operation, tool path and JSON arguments.
    /// Return a JSON value. Throw to abort, including on denial or pending approval.
    /// A "run" operation returns reviewed TypeScript source. "step" returns {replay,value}.
    public func execute(code: String, declarations: String, paths: [String], input: Any = NSNull(),
                        timeout: TimeInterval = 30, memoryMB: Int = 64, maxCalls: Int = 50,
                        invoke: (String, String, Any) throws -> Any) throws -> Any {
        gate.lock()
        defer { gate.unlock() }
        do {
            guard (1...4096).contains(maxCalls), (8...256).contains(memoryMB), timeout > 0, timeout <= 3600
            else { throw Failure.invalidProtocol }
            try start()
            guard let process = child else { throw Failure.stopped }
            let watchdog = DispatchWorkItem { if process.isRunning { process.terminate() } }
            DispatchQueue.global().asyncAfter(deadline: .now() + timeout, execute: watchdog)
            defer { watchdog.cancel() }
            try write(["code": code, "input": input, "declarations": declarations, "paths": paths,
                       "memoryMB": memoryMB, "maxCalls": maxCalls,
                       "timeoutMs": Int((timeout * 1000).rounded(.up))])
            for sequence in 0...maxCalls {
                let frame = try read()
                guard let op = frame["op"] as? String else { throw Failure.invalidProtocol }
                switch op {
                case "done": return frame["value"] ?? NSNull()
                case "error": throw Failure.guest(frame["error"] as? String ?? "CodeMode failed")
                case "call", "search", "describe", "run", "step", "record":
                    guard sequence < maxCalls, process.isRunning else { throw Failure.stopped }
                    let result = try invoke(op, frame["path"] as? String ?? "", frame["args"] ?? [:])
                    guard process.isRunning else { throw Failure.stopped }
                    try write(["op": "result", "value": result])
                default: throw Failure.invalidProtocol
                }
            }
            throw Failure.invalidProtocol
        } catch {
            stop()
            throw error
        }
    }
}
#endif
