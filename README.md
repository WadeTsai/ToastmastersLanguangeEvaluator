# ToastmastersLanguangeEvaluator
Generating the script of Language Evaluation automatically, leveraging the STT and LLM.

A Windows desktop app (.NET 10 + WinUI 3 + Whisper.net on an NVIDIA GPU) for the **Language Evaluator** role
in a Toastmasters club of non-native English speakers.

## Features

- **Speaker list**: add every speaker of today's meeting; each row has **Start** / **Stop**.
- **Start** records the microphone and shows the live speech-to-text result on the right.
- **Stop** saves two files in `<Output folder>\yyyy-MM-dd\`:
  - `{Name}_{NN}.mp3` – 16 kHz, 16-bit, mono MP3
  - `{Name}_{NN}.txt` – the Whisper transcript
  (a second recording of the same speaker becomes `{Name}_{NN}_take2.*`)
- The transcript can be corrected by hand after Stop (fix obvious recognition mistakes, not the speaker's grammar).
- **Language Evaluation** sends all transcripts to the selected LLM (**Google Gemini** or **Meta Muse**, picked next to the
  button) and opens a result window.
  If today's folder already has a result, it first asks: **Open existing result** / **Ask again** / Cancel
  (and warns when recordings changed after that result). The window has
  - a **5-minute script** (editable, word count and estimated reading time), with **Speak** (Windows TTS, voice and rate selectable),
  - (not shown in the window) one **feedback file per speaker** in the output folder, written to that speaker
    (corrections table "What you said → A native speaker would say → Why", good expressions, filler words,
    suggestions), ready to send: `Gemini_feedback_yyyyMMdd_NN_Name.md`.
  - an **Open slides** button (**Create slides** for a result that has no deck yet): an HTML slide deck in the default browser – a slide per correction
    ("We heard" → "A native speaker would say", changed words struck through / highlighted), great expressions,
    filler-word chart and takeaways. Navigate with ← → / Space / a presentation clicker, F for full screen,
    Ctrl+P prints one slide per page.
    Gemini returns the slide content as JSON in an `===SLIDES===` part (or in a separate request if that part is missing);
    the app renders the HTML.
  Everything is also saved to the day folder as `{Provider}_script_yyyyMMdd.txt`, `{Provider}_feedback_yyyyMMdd_NN_Name.md`
  and `{Provider}_slides_yyyyMMdd.html` (Provider = `Gemini` or `Muse`); asking the same provider again on the same day
  replaces that set. Only one result window and one Settings window are open at a time
  (opening again brings the existing one to the front).
- **Settings**: per-provider API key (encrypted with Windows DPAPI), endpoint/model/fallback models, system prompt and prompt template,
  Whisper model / GPU / language / initial prompt, microphone, MP3 bitrate, output folder.
- Today's speakers and transcripts are kept in `session.json`, so closing the app by accident loses nothing.

## Requirements

- Windows 11 x64, .NET 10 SDK, [VC++ 2022 redistributable](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist)
- NVIDIA GPU + **CUDA Toolkit** for GPU inference
  - CUDA 13.x for Turing (RTX 20xx) and newer
  - **CUDA 12.x for Pascal (GTX 10xx)** – CUDA 13 dropped these GPUs
  - The app reads the GPU's compute capability and picks the right build (compute capability below 7.5 → CUDA 12 only).
    The CUDA 12 build needs `cudart64_12.dll` and `cublas64_12.dll` from the toolkit on `PATH`.
  - Without CUDA the app falls back to the CPU automatically (the header shows which runtime is in use).
    If the GPU runtime ever crashes the process, the next start uses the CPU; delete
    `%LOCALAPPDATA%\ToastmastersLanguageEvaluator\gpu-load.pending` to try the GPU again.

## Build & run

```powershell
cd src\ToastmastersLanguageEvaluator
dotnet run
# or a self-contained folder:
dotnet publish -c Release
```

The first start downloads the Whisper model (default `LargeV3Turbo` `Q5_0`, ~550 MB) to
`%LOCALAPPDATA%\ToastmastersLanguageEvaluator\models`.

## Gemini API key

The app uses the Gemini API (free tier is enough), so it needs an API key from
[Google AI Studio](https://aistudio.google.com/apikey) – a web-chat login cannot be used.

- Endpoint: `https://generativelanguage.googleapis.com/v1beta` (the full cURL-quickstart URL also works)
- Model: `gemini-flash-latest` (newest Flash, free tier). Pro models have no free quota.
- Fallback models: `gemini-3.5-flash, gemini-flash-lite-latest`. The free tier has a small **daily quota per model**
  (e.g. 20 requests/day), and the newest Flash is often overloaded. On HTTP 5xx the app retries twice (5 s / 15 s);
  on overload, quota used up (429) or a retired model (404) it switches to the next fallback model.
- Use **Test connection** in Settings to check the key.

## Meta Muse (Meta Model API)

- Endpoint: `https://api.meta.ai/v1` (OpenAI-compatible `/chat/completions`, `Authorization: Bearer <key>`)
- Key: [dev.meta.ai](https://dev.meta.ai) → API keys (starts with `LLM_`)
- Model: `muse-spark-1.3`, fallback `muse-spark-1.2`. Pay-as-you-go – there is no general free tier;
  the `*-contributor` variants are much cheaper but let Meta use prompts and answers for training.

GitHub Models is not offered: GitHub retired it (playground and inference API) on 2026-07-30.
Copilot and ChatGPT have no free API plan.

## How live transcription works

Whisper is not a streaming model, so `LiveTranscriber` keeps a pending audio window that is re-transcribed every 1.5 s
(tentative text). When the speaker pauses, or the window passes 15 s, it is cut at the quietest point, transcribed once more
and committed. The Whisper initial prompt contains filler words so that "um / uh" and the speaker's own grammar are kept
instead of being silently "corrected" – that's the raw material a Language Evaluator needs.

## Project layout

```
src/ToastmastersLanguageEvaluator/
  MainWindow.xaml(.cs)        speakers, recording, live transcript, evaluation button
  EvaluationWindow.xaml(.cs)  5-minute script + TTS, slides button
  SettingsWindow.xaml(.cs)    accounts, prompts, STT, audio
  Services/
    AudioRecorder.cs          NAudio capture 16 kHz/16-bit/mono → LAME MP3
    TranscriptionService.cs   Whisper.net model download/load (CUDA → CUDA12 → CPU)
    LiveTranscriber.cs        pseudo-streaming transcription
    LlmService.cs             Gemini generateContent + Meta Muse (OpenAI-compatible) clients, model fallback
    ResultFiles.cs            result file names, save / load latest
    SlidesBuilder.cs          slide JSON → self-contained HTML deck
  Assets/                     Toastmasters logo (app icon + header)
    SettingsService.cs        settings.json + DPAPI-encrypted keys, default prompts
```
