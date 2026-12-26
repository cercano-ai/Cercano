// Package llamacompat answers one question: can the bundled llama.cpp /
// llama-server build load a model of a given architecture?
//
// This is the compatibility gate. A GGUF file's first four bytes being the
// "GGUF" magic only prove it's a GGUF *container*; whether llama-server can
// actually run it is decided by the `general.architecture` metadata field
// inside, because llama.cpp loads only the architectures compiled into the
// build. Ollama's library (and HuggingFace at large) include architectures
// that only Ollama's own engine — or a newer llama.cpp — can run, so
// "it's a GGUF" is not "llama-server can run it." Callers ask Supported()
// before offering or downloading a model.
//
// The set below is GENERATED from the pinned build's own architecture
// table: a byte-exact copy of src/llama-arch.cpp at llama.cpp commit
// 7b923e60af99239b876f33c192b736623ab573cf (the shipped Homebrew 1.2.0
// bottle build) is vendored at testdata/llama-arch-1.2.0.cpp, and
// scripts/gen_llamacompat.py regenerates the map between the BEGIN/END
// GENERATED markers from it. The gate therefore mirrors exactly what the
// binary can load — nothing more, nothing less:
//
//   - An architecture the pinned build gained (e.g. qwen3next, qwen35,
//     gpt-oss in 1.2.0) is admitted the moment the table says so.
//   - An architecture the pinned build lacks — whether too new
//     (nemochonk landed upstream after the 1.2.0 tag) or retired
//     (mistral, mixtral are absent from 1.2.0's table) — is gated out,
//     so a model is never downloaded into llama-server only to fail at
//     load time with "unknown model architecture".
//
// arch_table_test.go enforces set equality between this map and the
// vendored table on every test run, so the two cannot drift. When the
// pinned llama.cpp build bumps, replace the testdata snapshot, update its
// sha256 in arch_table_test.go, and re-run the generator.
package llamacompat

import "strings"

// supportedArches is the set of GGUF `general.architecture` values the
// pinned llama.cpp build can load. Names are the canonical lowercase
// identifiers llama.cpp writes into the GGUF header (and that HuggingFace
// echoes back as `gguf.architecture`), so no case folding beyond a trim is
// needed on well-formed input — Normalize handles the ragged edges.
var supportedArches = map[string]struct{}{
	// BEGIN GENERATED supportedArches — regenerate with scripts/gen_llamacompat.py
	// Source: llama-arch-1.2.0.cpp (llama.cpp 7b923e60af99239b876f33c192b736623ab573cf,
	// the pinned 1.2.0 Homebrew bottle build), sha256 7accfd5caea1f624fc89035b4c595f241760f39d9926c7a3241e8aafafe68665.
	// 189 table entries; 187 loadable architectures
	// (excluded: dummy arch, only used by llama-quantize).
	// (excluded: sentinel value, not an architecture).
	"llama":            {},
	"llama4":           {},
	"deci":             {},
	"falcon":           {},
	"grok":             {},
	"gpt2":             {},
	"gptj":             {},
	"gptneox":          {},
	"mpt":              {},
	"baichuan":         {},
	"starcoder":        {},
	"refact":           {},
	"bert":             {},
	"modern-bert":      {},
	"nomic-bert":       {},
	"nomic-bert-moe":   {},
	"neo-bert":         {},
	"jina-bert-v2":     {},
	"jina-bert-v3":     {},
	"eurobert":         {},
	"bloom":            {},
	"stablelm":         {},
	"qwen":             {},
	"qwen2":            {},
	"qwen2moe":         {},
	"qwen2vl":          {},
	"sensenova_u1":     {},
	"qwen3":            {},
	"flint":            {},
	"qwen3moe":         {},
	"clover_moe":       {},
	"qwen3next":        {},
	"qwen3vl":          {},
	"qwen3vlmoe":       {},
	"qwen35":           {},
	"qwen35moe":        {},
	"clef":             {},
	"clef-omni":        {},
	"clef2":            {},
	"vllm-decision2":   {},
	"qwen4exp":         {},
	"phi2":             {},
	"phi3":             {},
	"phimoe":           {},
	"plamo":            {},
	"plamo2":           {},
	"plamo3":           {},
	"codeshell":        {},
	"orion":            {},
	"internlm2":        {},
	"minicpm":          {},
	"minicpm3":         {},
	"gemma":            {},
	"gemma2":           {},
	"gemma3":           {},
	"gemma3n":          {},
	"gemma4":           {},
	"gemma4-assistant": {},
	"gemma-embedding":  {},
	"gemma-embedding2": {},
	"starcoder2":       {},
	"mamba":            {},
	"mamba2":           {},
	"maple":            {},
	"jamba":            {},
	"falcon-h1":        {},
	"xverse":           {},
	"command-r":        {},
	"cohere2":          {},
	"cohere2moe":       {},
	"dbrx":             {},
	"olmo":             {},
	"olmo2":            {},
	"olmoe":            {},
	"muse-glimmer":     {},
	"muse-spark":       {},
	"openelm":          {},
	"arctic":           {},
	"deepseek":         {},
	"deepseek2":        {},
	"deepseek2-ocr":    {},
	"deepseek32":       {},
	"deepseek4":        {},
	"deepseek41":       {},
	"xing4_0":          {},
	"chatglm":          {},
	"glm4":             {},
	"glm4moe":          {},
	"glm-dsa":          {},
	"bitnet":           {},
	"t5":               {},
	"t5encoder":        {},
	"cohere_asr_v2":    {},
	"jais":             {},
	"jais2":            {},
	"nemotron":         {},
	"nemotron_h":       {},
	"nemotron_h_moe":   {},
	"metis16":          {},
	"exaone":           {},
	"exaone4":          {},
	"exaone-moe":       {},
	"rwkv6":            {},
	"rwkv6qwen2":       {},
	"rwkv7":            {},
	"arwkv7":           {},
	"granite":          {},
	"granitemoe":       {},
	"granitehybrid":    {},
	"graniteswitch":    {},
	"granite_swa":      {},
	"chameleon":        {},
	"wavtokenizer-dec": {},
	"plm":              {},
	"bailingmoe":       {},
	"bailingmoe2":      {},
	"bailingmoe3":      {},
	"dots1":            {},
	"dots3note":        {},
	"arcee":            {},
	"afmoe":            {},
	"minicpm5_moe":     {},
	"laguna":           {},
	"ernie4_5":         {},
	"ernie4_5-moe":     {},
	"hunyuan-moe":      {},
	"hunyuan-dense":    {},
	"hunyuan_vl":       {},
	"hy_v3":            {},
	"hy_v4":            {},
	"hy_v4_flash":      {},
	"smollm3":          {},
	"gpt-oss":          {},
	"lfm2":             {},
	"lfm2moe":          {},
	"lfm3":             {},
	"zaya1":            {},
	"dream":            {},
	"smallthinker":     {},
	"llada":            {},
	"llada-moe":        {},
	"seed_oss":         {},
	"grovemoe":         {},
	"apertus":          {},
	"minimax-01":       {},
	"hrm_text":         {},
	"limite":           {},
	"minimax-m2":       {},
	"minimax-m3":       {},
	"cogvlm":           {},
	"rnd1":             {},
	"pangu-embedded":   {},
	"mistral3":         {},
	"eagle3":           {},
	"dflash":           {},
	"mistral4":         {},
	"mistral-large4":   {},
	"paddleocr":        {},
	"mimo2":            {},
	"step35":           {},
	"spark2_5":         {},
	"llama-embed":      {},
	"maincoder":        {},
	"maion-coder":      {},
	"kimi-linear":      {},
	"kimi-k3":          {},
	"kimi-k31":         {},
	"raon1":            {},
	"glm5-next":        {},
	"talkie":           {},
	"mellum":           {},
	"nanbeige":         {},
	"qwen3tts":         {},
	"pockettts":        {},
	"moshi":            {},
	"zonos3":           {},
	"kokoro":           {},
	"tiny-voca":        {},
	"k2-horizon":       {},
	"beam":             {},
	"ergo":             {},
	"bienenelfe1":      {},
	"kolibri1":         {},
	"ricursive":        {},
	"inkling2":         {},
	"inkling2_loop":    {},
	"domynedge":        {},
	// END GENERATED supportedArches
}

// Normalize canonicalizes a raw architecture string for lookup: trims
// surrounding whitespace and lowercases. HuggingFace's `gguf.architecture`
// and llama.cpp's header value are already canonical, but callers may pass
// values from looser sources (filenames, user input), so we fold here rather
// than trusting the input.
func Normalize(arch string) string {
	return strings.ToLower(strings.TrimSpace(arch))
}

// Supported reports whether the pinned llama.cpp build can load a model of
// this architecture. An empty or unknown architecture returns false — the
// safe default is "don't claim we can run it."
func Supported(arch string) bool {
	if arch == "" {
		return false
	}
	_, ok := supportedArches[Normalize(arch)]
	return ok
}

// SupportedArches returns a copy of the supported architecture identifiers.
// Intended for diagnostics and for the curated-catalog validity test, which
// asserts every catalog entry's architecture is in this set — not for hot
// paths (allocates).
func SupportedArches() []string {
	out := make([]string, 0, len(supportedArches))
	for arch := range supportedArches {
		out = append(out, arch)
	}
	return out
}
