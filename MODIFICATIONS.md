# Modifications in this fork

This is a modified version of [SakiRinn/LiveCaptions-Translator](https://github.com/SakiRinn/LiveCaptions-Translator),
licensed under the Apache License 2.0 (see `LICENSE`). It is based on upstream commit `a6fee12` (after v1.7.1300.1822).
The changes target continuous speech in meetings with a local Ollama model, where LiveCaptions rarely emits
sentence-ending punctuation.

## Changes

**Sentence splitting** (`src/Translator.cs`, `src/utils/TextUtil.cs`, `src/utils/SplitRules.cs`, `src/utils/RegexPatterns.cs`)

- A caption that grows past about 40 CJK characters (120 bytes) without a sentence end is split at the last comma,
  and the head is translated as a complete sentence.
- Without a comma, it is split before a transition word, or sent as is once it reaches a hard limit.
- Per-language rules live in `split_rules.json` next to the executable (written with defaults on first run):
  split words, fillers removed before translation, split punctuation, minimum head length and hard-split length,
  for Chinese, Japanese and English. The language is detected from the text itself.
- The already-sent head is matched by similarity, because LiveCaptions keeps revising recognized words.
- Nearly identical sentences sent within 20 seconds are not sent again.
- A dot right after a digit (`2.5%`) is treated as a decimal point, not a sentence end.
- Heads that would be shorter than the minimum, and punctuation-only segments, are not sent.

**Translation queue** (`src/models/TranslationTaskQueue.cs`, `src/Translator.cs`)

- Single-slot serialized worker: only one translation request is sent to the backend at a time, eliminating
  concurrent request pile-ups and GPU thrashing on local Ollama models.
- Two-stage timeout separation:
  - Queue-wait limit (`MaxQueueWaitSeconds`, default 10 s, bounded to 4 complete sentences) drops stale queued
    sentences **before** inference starts (zero GPU cost) and logs `[SKIPPED]` so the original transcript is kept.
  - Inference timeout (`TranslateTimeout`, 5–30 s) now measures pure inference time once the request enters the
    single active slot.
- Complete sentences (EOS or force-split heads) always take priority over partial previews, discard waiting
  partials, and preempt any in-flight partial translation.
- Partial previews occupy a single replaceable slot (never queue up).
- Optional `Complete Only` toggle (`CompleteSentencesOnly`) skips mid-speech partial previews (`syncCount`)
  while still flushing trailing unpunctuated speech once after a pause (`MaxIdleInterval`).
- Thread-safe `ConcurrentQueue` hand-off between `SyncLoop` and `TranslateLoop`, plus prompt-echo sanitization.

**Ollama** (`src/models/TranslateAPIConfig.cs`, `src/models/RequestData.cs`, `src/apis/TranslateAPI.cs`)

- `keep_alive` defaults to -1, so the model is not unloaded after 10 idle minutes.
- `load_duration` is a `long`; loads over about 2 seconds used to fail with an Int32 conversion error.
- Sampling and resource limits are sent inside `options`: `temperature`, `num_ctx` (default `1024`, auto-raised
  to `2048` when `ContextAware` is enabled), and `num_predict` (default `128`), configurable in API Setting.
- Uses streaming (`stream: true`) with per-request `HttpRequestMessage` so timeout/preemption cancels Ollama
  generation immediately and avoids mutating shared `HttpClient.DefaultRequestHeaders`.
- Conditional `think: false` with automatic HTTP 400 fallback cache: disables CoT for thinking models (e.g.
  `qwen3`) while remaining compatible with non-thinking models (e.g. `translategemma:4b`, `HY-MT1.5-1.8B`).
- Native single-user-turn prompt formatting when the model name contains `translategemma`.
- Multi-line `<think>...</think>` stripping (`RegexOptions.Singleline`).

**Settings** (`src/models/Setting.cs`, `src/pages/SettingPage.xaml`, `src/windows/SettingWindow.xaml`, `src/apis/TranslateAPI.cs`)

- The API Interval slider goes up to 30 and shows its value.
- API Timeout slider (5–30 s, default 12 s, `TranslateTimeout`) for pure inference timeout.
- New `Complete Only` toggle (`CompleteSentencesOnly`) and `Queue Limit (s)` box (`MaxQueueWaitSeconds`, 3–30 s).
- `MaxIdleInterval` is now writable from `setting.json`.
- Ollama API Setting adds `Num Ctx` and `Max Tokens` (`NumPredict`) controls.

## Recommended prompt for local models

```
You are a subtitle translator. Translate the text inside 🔤 into the language with code {0} (zh-TW means Traditional Chinese as used in Taiwan, en-US means English, ja-JP means Japanese). Always output that language, even if the text is a fragment or an incomplete sentence; never repeat the original text unchanged. Keep personal names as they are. Output only the translation in one line, with no explanations and no Markdown. Remove the 🔤 symbols.
```

With the default prompt, qwen3:8b often returned sentence fragments unchanged instead of translating them.
