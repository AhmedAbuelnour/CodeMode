// The language runtimes are pinned by package-lock.json and embedded in the worker.
// Consumers don't need npm, a Go SDK or network access.
import { existsSync, readFileSync, readdirSync, mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { execFileSync } from "node:child_process";
import { homedir } from "node:os";

const targets = {
  "win-x64": ["windows", "amd64"], "win-arm64": ["windows", "arm64"],
  "osx-x64": ["darwin", "amd64"], "osx-arm64": ["darwin", "arm64"]
};
const rid = process.argv[2];
if (rid !== "all" && !Object.hasOwn(targets, rid)) throw Error("Unsupported CodeMode target: " + rid);
const env = { ...process.env, CGO_ENABLED: "0" };
let go = env.GO_EXE || "go";
try { execFileSync(go, ["version"], { env }); }
catch {
  // Go's downloaded toolchains can also be used without installing a global SDK.
  const root = join(homedir(), "go/pkg/mod/golang.org");
  const platform = process.platform === "win32" ? "windows" : process.platform;
  const arch = process.arch === "x64" ? "amd64" : process.arch;
  const sdk = existsSync(root) && readdirSync(root).filter(x => x.startsWith("toolchain@v0.0.1-go1.26.") && x.endsWith("." + platform + "-" + arch)).sort().at(-1);
  if (!sdk) throw Error("Install Go 1.26 or set GO_EXE to its executable.");
  env.GOROOT = join(root, sdk);
  go = join(env.GOROOT, "bin", process.platform === "win32" ? "go.exe" : "go");
}
const lock = readFileSync("package-lock.json", "utf8");
if (!existsSync("node_modules/.codemode-lock") || readFileSync("node_modules/.codemode-lock", "utf8") !== lock ||
    !existsSync("node_modules/@typescript/typescript-wasip1-wasm/lib/tsc.wasm") || !existsSync("node_modules/quickjs-wasi/quickjs.wasm")) {
  const args = ["ci", "--ignore-scripts", "--no-audit", "--no-fund"];
  if (process.platform === "win32")
    execFileSync(process.env.ComSpec || "cmd.exe", ["/d", "/c", "npm.cmd", ...args], { stdio: "inherit" });
  else execFileSync("npm", args, { stdio: "inherit" });
  writeFileSync("node_modules/.codemode-lock", lock);
}
for (const id of rid === "all" ? Object.keys(targets) : [rid]) {
  const [GOOS, GOARCH] = targets[id];
  const out = join("dist", id, GOOS === "windows" ? "codemode-worker.exe" : "codemode-worker");
  execFileSync(go, ["build", "-mod=readonly", "-buildvcs=false", "-trimpath", "-ldflags=-s -w", "-o", out, "."],
    { env: { ...env, GOOS, GOARCH }, stdio: "inherit" });
}
if (rid === "all") {
  mkdirSync("dist/notices", { recursive: true });
  const dir = name => execFileSync(go, ["list", "-m", "-f", "{{.Dir}}", name], { env, encoding:"utf8" }).trim();
  const goroot = execFileSync(go, ["env","GOROOT"], { env, encoding:"utf8" }).trim();
  for (const [name, path] of Object.entries({
    "TypeScript": "node_modules/@typescript/typescript-wasip1-wasm/LICENSE",
    "TypeScript-notices": "node_modules/@typescript/typescript-wasip1-wasm/NOTICE.txt",
    "QuickJS-WASI": "node_modules/quickjs-wasi/LICENSE",
    "QuickJS-NG": "QuickJS-LICENSE.txt",
    "Go": join(goroot,"LICENSE"), "Go-sys": join(dir("golang.org/x/sys"),"LICENSE"),
    "wazero": join(dir("github.com/tetratelabs/wazero"),"LICENSE")
  })) writeFileSync(join("dist/notices", name + ".txt"), readFileSync(path));
}
