# CodeMode for Microsoft Agent Framework

Add a TypeScript tool to a .NET agent so it can process several authorized tool calls and return a compact result. The [package guide](CodeMode.AgentFramework/README.md) includes a runnable console sample, agent registration, host policy, approvals, replay and worker configuration.

```sh
dotnet add package CodeMode.AgentFramework --version 0.1.0-preview.4
```

The client needs .NET 10 or later on Windows or macOS, x64 or ARM64. TypeScript 7.1.2 and QuickJS run in the bundled worker. The [agent skill](skills/codemode/SKILL.md) is optional and is also packed under `skills/codemode/`.

## Build from source

Use .NET SDK 11 for the tests, Go 1.26 and Node 22 or newer with npm. The first build fetches the WebAssembly dependencies pinned by `package-lock.json` and Go dependencies verified against `go.sum`. Set `GO_EXE` to use a specific Go executable.

```sh
dotnet restore CodeMode.slnx --locked-mode
dotnet test CodeMode.slnx -c Release --no-restore
dotnet pack CodeMode.AgentFramework -c Release --no-restore -o artifacts
```

Windows and macOS builds produce the current host worker. Packing cross-compiles all four workers and collects third-party notices. A Linux host can build the managed code. Use Windows and macOS to run the native tests. Run `go vet ./...` in `CodeMode.AgentFramework/Worker` after the first worker build.

## Native integrations

The NuGet package includes `swift/CodeModeWorker.swift` and binaries under `runtimes/<rid>/native/`. A Swift host can launch the matching helper without .NET. The host owns tool declarations, authorization, callback routing, cancellation and persistence. Send `timeoutMs` with each request so that the worker stops itself if the host cannot. The worker also exits when its standard input closes, so keep that pipe open until you have read the result. Verify signatures and run a program from the final app bundle.

## Evaluate

Compare the same model, prompts and permissions with direct calls and CodeMode. Record correctness, input and output tokens, latency, returned bytes and tool calls. Measure the first call separately from repeat calls. Scripted tests verify the execution path. Evaluate tool choice separately with the model you intend to use.

See [LICENSE.txt](LICENSE.txt) for the distribution terms.
