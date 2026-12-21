// A process is reusable, a WebAssembly instance is not. Only compiled modules are shared.
package main

import (
	"bufio"
	"bytes"
	"context"
	"embed"
	"encoding/json"
	"errors"
	"fmt"
	"io/fs"
	"os"
	"path/filepath"
	"runtime"
	"runtime/debug"
	"strings"
	"sync"
	"testing/fstest"
	"time"

	"github.com/tetratelabs/wazero"
	"github.com/tetratelabs/wazero/experimental"
	"github.com/tetratelabs/wazero/experimental/sys"
	"github.com/tetratelabs/wazero/experimental/sysfs"
	wasi "github.com/tetratelabs/wazero/imports/wasi_snapshot_preview1"
)

//go:embed node_modules/@typescript/typescript-wasip1-wasm/lib/*.d.ts
var libs embed.FS

//go:embed node_modules/@typescript/typescript-wasip1-wasm/lib/tsc.wasm
var compiler []byte

//go:embed node_modules/quickjs-wasi/quickjs.wasm
var engine []byte

//go:embed sdk.js
var sdk string

const maxFrame = 8 << 20

type request struct {
	Code, Declarations string
	Paths              []string
	MemoryMB, MaxCalls int
	TimeoutMs          int64
	Input              json.RawMessage
}
type message struct {
	Op    string          `json:"op"`
	Path  string          `json:"path,omitempty"`
	Args  json.RawMessage `json:"args,omitempty"`
	Value json.RawMessage `json:"value,omitempty"`
	Error string          `json:"error,omitempty"`
}
type worker struct {
	ctx      context.Context
	ts       wazero.Runtime
	compiled wazero.CompiledModule
	cache    wazero.CompilationCache
	in       <-chan []byte
	out      *json.Encoder
}

// Extra time for the host to report its own timeout first.
const timeoutGrace = 5 * time.Second

// Read on a separate goroutine to notice a vanished host even while a script or the
// compiler is busy. Nobody can receive a result after stdin closes, so exit at once.
func readFrames() <-chan []byte {
	frames := make(chan []byte)
	go func() {
		in := bufio.NewScanner(os.Stdin)
		in.Buffer(make([]byte, 65536), maxFrame)
		for in.Scan() {
			frames <- bytes.Clone(in.Bytes())
		}
		os.Exit(0)
	}()
	return frames
}

func main() {
	in := readFrames()
	// Bound the extra compiler scratch space on machines with many CPUs.
	ctx := experimental.WithCompilationWorkers(context.Background(), min(runtime.GOMAXPROCS(0), 12))
	// Only a trusted host can supply a private directory for native code.
	// Neither guest module receives the worker's environment or cache directory.
	if dir := os.Getenv("CODEMODE_COMPILATION_CACHE"); filepath.IsAbs(dir) {
		if cache, err := wazero.NewCompilationCacheWithDir(dir); err == nil {
			if serve(ctx, cache, in) == nil {
				return
			}
		}
	}
	if err := serve(ctx, wazero.NewCompilationCache(), in); err != nil {
		panic(err)
	}
}

// Only initialization failures may fall back to an in-memory cache. Never
// restart the protocol once the host can have sent a request.
func serve(ctx context.Context, cache wazero.CompilationCache, in <-chan []byte) error {
	defer cache.Close(ctx)
	r := wazero.NewRuntimeWithConfig(ctx, wazero.NewRuntimeConfig().WithCompilationCache(cache).
		WithMemoryLimitPages(4096).WithCloseOnContextDone(true))
	defer r.Close(ctx)
	wasi.MustInstantiate(ctx, r)

	// Keep a reference to QuickJS's compiled code across runs. Each script still
	// creates its own runtime, memory limit and module instance in run().
	var js wazero.CompiledModule
	var jsErr error
	var wg sync.WaitGroup
	wg.Go(func() {
		js, jsErr = r.CompileModule(experimental.WithCompilationWorkers(ctx, 2), engine)
	})
	mod, err := r.CompileModule(ctx, compiler)
	wg.Wait()
	if jsErr != nil {
		return jsErr
	}
	defer js.Close(ctx)
	if err != nil {
		return err
	}
	defer mod.Close(ctx)
	// Release the large temporary buffers from parallel startup before idling.
	debug.FreeOSMemory()
	w := worker{ctx, r, mod, cache, in, json.NewEncoder(os.Stdout)}
	w.out.SetEscapeHTML(false)
	if w.out.Encode(message{Op: "ready"}) != nil {
		return nil
	}
	for frame := range w.in {
		var req request
		if json.Unmarshal(frame, &req) != nil || req.TimeoutMs < 0 || req.TimeoutMs > 3600_000 || req.MaxCalls < 1 || req.MaxCalls > 4096 || req.MemoryMB < 8 || req.MemoryMB > 256 {
			return nil
		}
		// The host enforces the limit. This is a backstop for a host that cannot.
		var backstop *time.Timer
		if req.TimeoutMs > 0 {
			backstop = time.AfterFunc(time.Duration(req.TimeoutMs)*time.Millisecond+timeoutGrace, func() { os.Exit(1) })
		}
		v, err := w.run(req)
		if backstop != nil {
			backstop.Stop()
		}
		if err != nil {
			s := err.Error()
			if len(s) > 4096 {
				s = s[:4096]
			}
			if w.out.Encode(message{Op: "error", Error: s}) != nil {
				return nil
			}
		} else if w.out.Encode(message{Op: "done", Value: v}) != nil {
			return nil
		}
	}
	return nil
}

// No user files or temporary directory. Only the emitted JS can be written, even
// if the compiler is interrupted. The execution VM has no filesystem at all.
type compilerFS struct {
	*sysfs.AdaptFS
	output bytes.Buffer
}

type emittedFile struct {
	sys.File
	output *bytes.Buffer
}

func (s *compilerFS) OpenFile(path string, flag sys.Oflag, perm fs.FileMode) (sys.File, sys.Errno) {
	if flag&(sys.O_WRONLY|sys.O_RDWR|sys.O_CREAT|sys.O_TRUNC) == 0 {
		return s.AdaptFS.OpenFile(path, flag, perm)
	}
	if strings.TrimPrefix(path, "/") != "program.js" {
		return nil, sys.EROFS
	}
	base, errno := s.AdaptFS.OpenFile("program.js", sys.O_RDONLY, 0)
	if errno != 0 {
		return nil, errno
	}
	s.output.Reset()
	return &emittedFile{base, &s.output}, 0
}

func (f *emittedFile) Write(data []byte) (int, sys.Errno) {
	if f.output.Len()+len(data) > 512<<10 {
		return 0, sys.EIO
	}
	n, _ := f.output.Write(data)
	return n, 0
}

func (w *worker) transpile(code, declarations string) (string, error) {
	if len(code) > 128<<10 || len(declarations) > 2<<20 {
		return "", errors.New("TypeScript source or declarations exceed budget")
	}
	files := &compilerFS{AdaptFS: &sysfs.AdaptFS{FS: fstest.MapFS{
		"program.ts": {Data: []byte("const __script: (input: any) => unknown = (\n" + code + "\n);\n")},
		"tools.d.ts": {Data: []byte(declarations)},
		"program.js": {},
	}}}
	lib, _ := fs.Sub(libs, "node_modules/@typescript/typescript-wasip1-wasm/lib")
	mounts := wazero.NewFSConfig().(sysfs.FSConfig).WithSysFSMount(files, "/").WithFSMount(lib, "/lib")
	diagnostics := new(limitedOutput)
	conf := wazero.NewModuleConfig().WithFSConfig(mounts).WithName("").
		WithArgs("/lib/tsc", "--ignoreConfig", "--strict", "--noResolve", "--skipLibCheck", "--noEmitOnError", "--target", "es2023", "--lib", "es2023", "--module", "esnext", "--moduleDetection", "legacy", "--pretty", "false", "/tools.d.ts", "/program.ts").
		WithStderr(diagnostics).WithStdout(diagnostics).WithSysWalltime().WithSysNanotime().WithSysNanosleep()
	m, err := w.ts.InstantiateModule(w.ctx, w.compiled, conf)
	if m != nil {
		m.Close(w.ctx)
	}
	if err != nil {
		if diagnostics.Len() > 0 {
			return "", errors.New(strings.TrimSpace(diagnostics.String()))
		}
		return "", fmt.Errorf("TypeScript compilation failed: %w", err)
	}
	js := files.output.Bytes()
	if len(js) == 0 || len(js) > 512<<10 {
		return "", errors.New("invalid TypeScript compiler output")
	}
	return string(js) + "\n__script;", nil
}

type limitedOutput struct{ bytes.Buffer }

func (b *limitedOutput) Write(p []byte) (int, error) {
	n := len(p)
	if b.Len() < 4096 {
		b.Buffer.Write(p[:min(n, 4096-b.Len())])
	}
	return n, nil
}
