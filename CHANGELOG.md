# Changelog

## [2.6.0] - 2026-12-24

- Upgrade the CLI, package (including Python core) and Player together. Rebuild Players before use. Execution accepts matching major.minor versions, including different patches. Health checks remain available across versions.
- JSON execution, compile, completion, command, batch and refresh requests carry a top-level `packageVersion`, and bundled clients preflight `/health/probe` (leaving `/health` available for diagnostics). Older unversioned requests are refused. A 2.5 Editor may already have changed local state before receiving the refusal; start a fresh session after upgrading.
- One-shot execution avoids retained REPL state. Named sessions have bounded idle/LRU retention. An expired runtime session returns `session_expired` without replaying submissions; a delayed continuation cannot invalidate a newer generation.
- Resolve compiler defines from matching Bee responses and refuse ambiguous builds. Runtime initialization runs directly from `RuntimeInitializer` in `Zh1Zh1.CSharpConsole.Runtime`: Development Players auto-start on Unity 6000.0.31f1+ / 6000.1+ (unless `ZH1ZH1_CSC_DISABLE_AUTOSTART` is defined), while Unity 2022.3.x, 2023.x, and 6000.0.0f1–6000.0.30f1 call `Zh1Zh1.CSharpConsole.RuntimeInitializer.ConsoleInitialize()` under `#if DEVELOPMENT_BUILD` due to Unity UUM-85476.
