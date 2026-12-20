package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"strings"

	"github.com/tetratelabs/wazero"
	"github.com/tetratelabs/wazero/api"
	wasi "github.com/tetratelabs/wazero/imports/wasi_snapshot_preview1"
)

type vm struct {
	context.Context
	api.Module
}

// The QuickJS reactor needs six callbacks. No JS-to-Go calls, module loader,
// timers or other extensions are installed. Polling the queue is the only bridge.
func (w *worker) run(req request) (value json.RawMessage, err error) {
	js, err := w.transpile(strings.TrimSuffix(strings.TrimSpace(req.Code), ";"), req.Declarations)
	if err != nil {
		return nil, err
	}
	ctx := w.ctx
	r := wazero.NewRuntimeWithConfig(ctx, wazero.NewRuntimeConfig().WithCompilationCache(w.cache).
		WithMemoryLimitPages(uint32(req.MemoryMB)*16).WithCloseOnContextDone(true))
	defer r.Close(ctx)
	wasi.MustInstantiate(ctx, r)
	c, err := r.CompileModule(ctx, engine)
	if err != nil {
		return nil, err
	}
	defer c.Close(ctx)
	env := r.NewHostModuleBuilder("env")
	for _, f := range c.ImportedFunctions() {
		mod, name, _ := f.Import()
		if mod != "env" {
			continue
		}
		switch name {
		case "host_get_timezone_offset", "host_interrupt", "host_promise_rejection", "host_module_normalize", "host_module_load", "host_call":
		default:
			return nil, errors.New("unsupported engine import")
		}
		env.NewFunctionBuilder().WithGoFunction(api.GoFunc(func(_ context.Context, s []uint64) { clear(s) }), f.ParamTypes(), f.ResultTypes()).Export(name)
	}
	if _, err = env.Instantiate(ctx); err != nil {
		return nil, err
	}
	m, err := r.InstantiateModule(ctx, c, wazero.NewModuleConfig().WithStartFunctions("_initialize").WithSysWalltime())
	if err != nil {
		return nil, err
	}
	v := vm{ctx, m}
	// Calls to the low-level reactor ABI trap on resource exhaustion.
	defer func() {
		if p := recover(); p != nil {
			err = fmt.Errorf("sandbox execution failed: %v", p)
			value = nil
		}
	}()
	if v.call("qjs_init") != 0 {
		return nil, errors.New("cannot initialize JS engine")
	}
	v.call("qjs_set_memory_limit", uint64(req.MemoryMB)<<20)
	paths, _ := json.Marshal(req.Paths)
	if req.Paths == nil {
		paths = []byte("[]")
	}
	if len(req.Input) == 0 {
		req.Input = json.RawMessage("null")
	}
	v.eval(sdk+"("+string(paths)+",JSON.parse("+quote(string(req.Input))+"),"+quote(js)+")", false)
	for i := 0; i <= req.MaxCalls; i++ {
		for v.call("qjs_is_job_pending") != 0 {
			if int32(v.call("qjs_execute_pending_job")) < 0 {
				return nil, errors.New("JS promise failed")
			}
		}
		frame := v.eval("__poll()", true)
		var msg message
		if json.Unmarshal([]byte(frame), &msg) != nil {
			return nil, errors.New("invalid guest message")
		}
		switch msg.Op {
		case "done":
			if msg.Value == nil {
				return nil, errors.New("return a JSON value")
			}
			return msg.Value, nil
		case "error":
			return nil, errors.New(msg.Error)
		case "search", "describe", "call", "step", "record", "run":
		default:
			return nil, errors.New("unknown guest operation")
		}
		if i >= req.MaxCalls {
			return nil, errors.New("tool call budget exhausted")
		}
		if w.out.Encode(msg) != nil || !w.in.Scan() {
			return nil, errors.New("host stopped")
		}
		var reply message
		if json.Unmarshal(w.in.Bytes(), &reply) != nil || reply.Op != "result" || reply.Value == nil {
			return nil, errors.New("host refused call")
		}
		if msg.Op == "run" {
			var code string
			if json.Unmarshal(reply.Value, &code) != nil {
				return nil, errors.New("invalid snippet")
			}
			compiled, e := w.transpile(strings.TrimSuffix(strings.TrimSpace(code), ";"), req.Declarations)
			if e != nil {
				return nil, e
			}
			reply.Value, _ = json.Marshal(compiled)
		}
		v.eval("__reply(JSON.parse("+quote(string(reply.Value))+"))", false)
	}
	return nil, errors.New("exceeded call limit")
}

func quote(s string) string { b, _ := json.Marshal(s); return string(b) }

func (v vm) call(name string, args ...uint64) uint64 {
	result, e := v.ExportedFunction(name).Call(v.Context, args...)
	if e != nil {
		panic(e)
	}
	if len(result) == 0 {
		return 0
	}
	return result[0]
}

func (v vm) write(text string) uint64 {
	ptr := v.call("wasm_malloc", uint64(len(text)+1))
	if ptr == 0 || !v.Memory().WriteString(uint32(ptr), text+"\x00") {
		panic("memory limit")
	}
	return ptr
}

func (v vm) eval(src string, read bool) string {
	code := v.write(src)
	file := v.write("codemode.js")
	result := v.call("qjs_eval", code, uint64(len(src)), file, 0)
	v.call("wasm_free", code)
	v.call("wasm_free", file)
	if result == 0 {
		panic("JS allocation failed")
	}
	if v.call("qjs_is_exception", result) != 0 {
		panic(v.read(v.call("qjs_get_exception")))
	}
	defer v.call("qjs_free_value", result)
	if read {
		return v.read(result)
	}
	return ""
}
func (v vm) read(result uint64) string {
	n := v.call("wasm_malloc", 4)
	if n == 0 || result == 0 {
		panic("memory limit")
	}
	defer v.call("wasm_free", n)
	p := v.call("qjs_get_string_len", result, n)
	if p == 0 {
		panic("invalid JS result")
	}
	defer v.call("qjs_free_cstring", p)
	size, ok := v.Memory().ReadUint32Le(uint32(n))
	if !ok || size > maxFrame/2 {
		panic("result size limit")
	}
	b, ok := v.Memory().Read(uint32(p), size)
	if !ok {
		panic("invalid result")
	}
	return string(b)
}
