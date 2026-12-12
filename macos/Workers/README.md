# Native language workers

## Sources and build

The initial Mac port of [PlainLyrics/main.mm](PlainLyrics/main.mm) and [gpu-policy.h](PlainLyrics/gpu-policy.h) came from Windows commit `1cd4620dd58a67b0963b73487743137813b8864a`. The Windows [helper](../../tools/plain-lyrics-helper) source and policy header are unchanged at `v1.4.0-beta.1` (`5bc2a79`) and the reviewed snapshot `f0febba`. The Mac worker keeps the model bytes, prompts, sampler, bounded pipe frames, protocol 1, selection protocol 2 and optional prefix experiment. Production translation uses protocol 1 with the experiment disabled.

[build.sh](../scripts/build.sh) requires CMake 3.25 or later via `CMAKE_BIN` or the local tooling directory. It checks both engine revisions and requires clean checkouts. It verifies the language model, embeds the helpers and [attribution](../docs/THIRD-PARTY.md), and signs the app locally. Direct Xcode builds use those prepared assets. Translation models are optional downloads.

- [fastText](https://github.com/facebookresearch/fastText/tree/1142dc4c4ecbc19cc16eee5cdd28472e689267e6) identifies languages on CPU. The helper hashes the 131,266,198-byte `lid.176.bin` mapping, reads the model header and returns the top two predictions. The Swift host serializes requests, validates model and request identities, and caches up to 128 original or provider samples for ten minutes. Each role has a distinct key. The frame limit is 16 MiB.
- [llama.cpp](https://github.com/ggml-org/llama.cpp/tree/7fe450e19305b828c199d602c23a8337aaa1f03b) translates lyrics. The host verifies the license. Before loading GGUF, the helper checks the model's size and SHA-256 through a retained file descriptor opened without following symlinks. It passes the same file to the loader via `/dev/fd/N`.

## Beta 2 startup and fallback

`--capabilities` queries the default Metal device and Mach free and inactive pages without starting llama.cpp. The resulting memory estimate can change after the query. Only a completed translation establishes the actual inference backend.

The pinned [Metal registry](https://github.com/ggml-org/llama.cpp/blob/7fe450e19305b828c199d602c23a8337aaa1f03b/ggml/src/ggml-metal/ggml-metal.cpp#L1011-L1045) creates a device by default and [compiles embedded shader libraries](https://github.com/ggml-org/llama.cpp/blob/7fe450e19305b828c199d602c23a8337aaa1f03b/ggml/src/ggml-metal/ggml-metal-device.m#L452-L484) during registration. Setting the GPU layer count to zero alone still reaches this code. The CPU helper sets `GGML_METAL_DEVICES=0` in its own process before initializing the registry. `--check-cpu` exercises the same setup and reports CPU availability, the linked `MTL` backend and its device count. The expected count is zero.

With acceleration enabled, Automatic and Metal both prefer Metal and allow one CPU fallback. CPU or disabled acceleration selects CPU directly. Metal admission checks device availability, model size, host allowance and the recommended working set before model I/O. The GPU reserve is the larger of 1 GiB and 20% of that working set, in addition to the per-model allowance.

[PlainHyTranslationWorker](../Sources/DropSpaceInfrastructure/PlainHyTranslationWorker.swift) gives each request 60 seconds. A new Metal process has the first 40 seconds to report readiness. A startup timeout or eligible runtime failure, including exit 65 or 66, leaves the remaining time for confirmed exit, lease release and a CPU retry. The original failure and fallback remain visible. A ready process can decode until the original deadline. CPU fallback never bypasses memory checks. The host requires 1 GiB of startup headroom above the resident ceiling of 3 GiB for 1.8B or 12 GiB for 7B. It monitors pressure and resident bytes during startup, inference and idle time.

## Evidence

[Beta 1 records](../docs/EXECUTION.md) cover earlier Apple Silicon tests of language prediction, cache roles, cancellation, 1.8B installation and CPU and Metal translations. Those measurements predate the Beta 2 startup changes.

In [Beta 2 run 48987911625](https://github.com/airanluo-dot/DropSpace/actions/runs/48987911625), the previous capability command timed out after 20 seconds before the translation stage. The log has no stack sample to distinguish slow compilation from a stall. The revised [package review](../scripts/review-language.py) times version, CPU registration and OS capabilities independently with a ten-second limit per command. The optional 1.8B check requires two progressively translated rows, English detection and a fresh disk-cache read without restarting inference. See [lyrics verification](../docs/beta2/LYRICS.md) for input options, receipt states and remaining native checks, including Metal, 7B and real memory pressure.
