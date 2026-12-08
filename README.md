<p align="center">
  <img src="icon.svg" width="96" alt="Claude Desktop Local AI Switch icon">
</p>

<h1 align="center">Claude Desktop Local AI Switch</h1>

<p align="center">
  A Windows tray app that switches <b>Claude Desktop</b> between Claude models and the <b>local models you run in LM Studio</b>, with one toggle.
</p>

<p align="center">
  <img src="docs/screenshot.png" width="640" alt="Claude Desktop Local AI Switch window in local mode, with qwen/qwen4-35b-a3b as the default model">
</p>

> **Unofficial project.** Not affiliated with, endorsed by, or supported by Anthropic. "Claude" and "Claude Desktop" are trademarks of Anthropic. This tool uses Claude Desktop's documented third-party inference settings, plus a small relay. A Claude Desktop update could change how they behave.

---

## Contents

- [Features](#features)
- [How it works](#how-it-works)
- [Requirements](#requirements)
- [Installation](#installation)
- [Set up LM Studio](#set-up-lm-studio)
- [Usage](#usage)
- [Other local backends](#other-local-backends)
- [What the app changes on your PC](#what-the-app-changes-on-your-pc)
- [Going back / uninstalling](#going-back--uninstalling)
- [Troubleshooting](#troubleshooting)
- [Limitations](#limitations)
- [Privacy](#privacy)
- [Building from source](#building-from-source)

---

## Features

- **One toggle:** switch between *Claude models* (your normal claude.ai account) and *Local (LM Studio)*.
- **All your local models in Claude's model picker,** shown under their real LM Studio names.
- **The loaded model is the default:** the model currently loaded in LM Studio is picked automatically.
- **Restarts Claude Desktop for you,** so the change takes effect right away.
- **Runs in the tray** and can start with Windows, so local mode keeps working after a reboot.
- **No installer and no dependencies:** a single small `.exe` that uses the .NET Framework 4.8 built into Windows.
- **Your Claude account is untouched.** Local mode runs in a separate Claude Desktop profile, and switching back returns you to your claude.ai account.

## How it works

Claude Desktop can send its requests to a "gateway" instead of Anthropic's servers. This is its *third-party inference* mode, normally used by companies. It's configured through documented settings under `HKCU\SOFTWARE\Policies\Claude`.

Two things stop you from pointing it straight at LM Studio:

1. Claude Desktop **drops model IDs that don't look like Claude models** (`qwen/qwen3-…`, `google/gemma-…`).
2. It **merges model IDs that name the same Claude model** into one picker entry.

So the app runs a small relay on your own PC:

```
Claude Desktop ──► relay (127.0.0.1:1235) ──► LM Studio (localhost:1234)
   sees: anthropic/claude-local-a557d693         gets: qwen/qwen4-35b-a3b
   shows: "qwen/qwen4-35b-a3b"
```

- Each LM Studio model gets a neutral ID, `anthropic/claude-local-<8 hex characters>`, derived from its real name. It contains no Claude family name or version, so Claude Desktop neither drops nor merges it.
- The real name is set as the model's display label (`labelOverride`), so the picker shows names you recognise.
- The relay swaps the neutral ID back to the real model name before passing each request to LM Studio. It streams replies back unchanged.

Switching to **Local**:

1. Starts the relay.
2. Writes the gateway settings: the relay address and the full model list, with the default first.
3. Turns off Claude Desktop's "sign in to Claude.ai instead" choice, so it opens straight into local mode.
4. Adds itself to Windows startup, unless you untick that option.
5. Quits every Claude Desktop process and reopens the app.

Switching back to **Claude**:

1. Removes only the settings this app wrote.
2. Removes itself from Windows startup.
3. Stops the relay.
4. Restarts Claude Desktop.

## Requirements

| | |
|---|---|
| OS | Windows 10 (2004+) or Windows 11, x64 |
| Claude Desktop | A current version from [claude.com/download](https://claude.com/download) (the `.msix` package, needed for Cowork) |
| LM Studio | 0.4.1 or later, which has the Anthropic-compatible `/v1/messages` endpoint, with the local server running |
| .NET | .NET Framework 4.8, included with Windows |
| Hardware | Enough GPU/RAM to run a capable model with a **large context window** (see below) |

A Claude account is **not** needed for local mode.

## Installation

1. Download `ClaudeDesktopLocalAISwitch.exe` from this repository (or from Releases, if available).
2. If you downloaded it inside a zip: right-click the zip → **Properties** → tick **Unblock** → **OK**, then extract.
3. Run `ClaudeDesktopLocalAISwitch.exe`. No installation needed.
   - The exe is not code-signed, so Windows SmartScreen may warn about an unrecognized app. Click **More info → Run anyway**, or [build it yourself](#building-from-source) from the source.
   - Administrator rights are **not** needed: everything the app changes belongs to your own Windows user.

## Set up LM Studio

1. **Start the server:** open the **Developer** tab and click **Start Server**. The default port is `1234`.
2. **Turn on Just-in-Time model loading** in the server settings. Without it, picking a model that isn't loaded fails with *"Model is unloaded"*. Turning on the option to keep only the last loaded model avoids running out of GPU memory.
3. **Use a large context length:** set your models' default context length to **at least 32k tokens**. Every Claude Desktop request starts with about **30,000 tokens** of instructions and tool definitions, so a 4k–8k context will fail.
4. **Prefer models with good tool calling:** Claude Desktop relies heavily on tools, and small models tend to struggle.

## Usage

1. Open the app with LM Studio's server running. It lists your chat models, with the loaded one first.
2. Pick the **Default model**. Every model still appears in Claude's picker.
3. Flip the toggle to **Local (LM Studio)** and confirm. Claude Desktop closes and reopens on your local models.
   - The first launch in local mode creates a separate Claude Desktop profile and **downloads its components (over 1 GB), so keep the internet on** the first time. After that, inference is fully local.
4. Pick any model from Claude's model picker.
5. **Keep the app running:** closing the window sends it to the tray. While local mode is on, Claude reaches LM Studio only through the app's relay. If you exit the app, local mode stops working until you start it again.
6. To go back, flip the toggle to **Claude models**. Claude Desktop reopens on your claude.ai account. You may have to sign in again.

The window shows a status line with the relay's address, the number of requests it has handled and the last error. It's a quick way to check that Claude is actually talking to your local model. LM Studio's server log shows the incoming `/v1/messages` requests too.

### Command line

| Option | What it does |
|---|---|
| `--tray` | Start hidden in the tray, with the relay on if local mode is set. Used for Windows startup |
| `--status` | Print the current mode |

## Other local backends

The relay passes Anthropic-format requests through unchanged, so any backend with an **Anthropic Messages API** (`POST /v1/messages`, including streaming) and a model list (`GET /v1/models`) should work. Type its address into the **LM Studio server** field:

| Backend | Address | Status |
|---|---|---|
| LM Studio ≥ 0.4.1 | `http://localhost:1234` | Tested |
| Ollama ≥ 0.14 | `http://localhost:11434` | Untested, should work |
| llama.cpp `llama-server` | `http://localhost:8080` | Untested, should work |
| vLLM | `http://localhost:8000` | Untested, should work |

Backends that only offer the **OpenAI** format (`/v1/chat/completions`) won't work directly. Put a translating proxy such as LiteLLM in between, or run the model through one of the backends above. This includes Unsloth-trained models, which you can serve through llama.cpp or Ollama.

## What the app changes on your PC

**Claude Desktop settings:** `HKCU\SOFTWARE\Policies\Claude`, written in Local mode and removed in Claude mode. Other values under that key are left untouched.

| Value | Local mode |
|---|---|
| `inferenceProvider` | `gateway` |
| `inferenceGatewayBaseUrl` | `http://127.0.0.1:1235` (the relay) |
| `inferenceGatewayApiKey` | `lm-studio` (placeholder) |
| `inferenceGatewayAuthScheme` | `bearer` |
| `inferenceModels` | JSON list of `{ "name": "anthropic/claude-local-…", "labelOverride": "<real model name>" }` |
| `modelDiscoveryEnabled` | `false` |
| `disableDeploymentModeChooser` | `true` |

**The app's own settings:** `HKCU\Software\ClaudeDesktopLocalAISwitch`
- `LmStudioUrl`: the backend address. Default `http://localhost:1234`.
- `RelayPort`: the relay port. Default `1235`; set it here by hand if that port is in use.

**Startup:** `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` → `ClaudeDesktopLocalAISwitch` (`"<path>\ClaudeDesktopLocalAISwitch.exe" --tray`), only while local mode is on.

**Claude Desktop data:** local mode creates its own profile in `%LOCALAPPDATA%\Claude-3p`. Your normal Claude Desktop data is not modified.

## Going back / uninstalling

1. Flip the toggle to **Claude models**. This removes the Claude Desktop settings and the startup entry.
2. Exit the app from the tray icon (right-click → **Exit**).
3. Delete the exe. Optionally, delete `HKCU\Software\ClaudeDesktopLocalAISwitch` and `%LOCALAPPDATA%\Claude-3p`.

If the app is already gone and Claude Desktop is stuck in local mode, run this in PowerShell, then restart Claude Desktop:

```powershell
Remove-Item "HKCU:\SOFTWARE\Policies\Claude" -Recurse
Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name ClaudeDesktopLocalAISwitch -ErrorAction SilentlyContinue
```

This deletes the entire `Policies\Claude` key. If you also had other Claude settings there, delete only the values listed above instead.

## Troubleshooting

| Problem | Cause / fix |
|---|---|
| `Model is unloaded` (HTTP 500) | Turn on **Just-in-Time model loading** in LM Studio's server settings, or load the model first. |
| Claude still uses Claude models (stops working offline, LM Studio shows no requests) | Claude Desktop wasn't fully restarted, or a machine-wide policy is present. The app warns if `HKLM\SOFTWARE\Policies\Claude` exists, which takes priority over per-user settings, usually on company PCs. |
| Only some models (or none) appear in the picker | Flip the toggle to **Claude** and back to **Local** to rewrite the model list. If it persists, go to Help → Troubleshooting → **Generate Diagnostic Report** in Claude Desktop and check `managed-config.txt` and `provider-status.txt`. |
| Requests fail or are cut off | The model's context length is too small. Use at least 32k. |
| "Relay NOT running" | Start the app again, or check the startup entry. Another program may be using port 1235: change `RelayPort` (see above). |
| "Can't start the relay on port 1235" | Another copy of the app, or another program, is using the port. Exit the other copy from the tray. |
| Some Claude processes couldn't be closed | Quit Claude Desktop from its tray icon (right-click → **Quit**), then reopen it. |
| The app crashes on start / when toggling | Make sure you're using the latest build, and report the error text in an issue. |
| SmartScreen warning / file blocked | Unblock the downloaded zip (Properties → **Unblock**), or build from source. |

## Limitations

- **Windows only:** it relies on the Windows registry and .NET Framework. macOS would need a different approach, since Claude Desktop reads these settings from a configuration profile there.
- **Unofficial:** the neutral model ID and model-list handling are based on how current Claude Desktop versions behave, not on a documented guarantee.
- **Features tied to Claude models** don't work in local mode, for example Anthropic's built-in web search. You can add a search MCP server instead.
- **The first request is slow:** large system prompts plus big local models mean long prompt processing, even on strong GPUs.
- **Fixed placeholder API key:** backends that need a real API key (such as LM Studio with *Require Authentication* on) aren't supported yet.
- **Company-managed PCs:** a machine-wide `HKLM\SOFTWARE\Policies\Claude` policy overrides this app.

## Privacy

- **Local only:** the relay listens only on `127.0.0.1` and isn't reachable from other machines. Prompts and replies go only between Claude Desktop and your local backend.
- **No data collection:** the app sends no telemetry and makes no network requests other than to your local backend.
- **Claude Desktop itself** may still contact Anthropic in local mode for things like updates and component downloads, as described in Anthropic's third-party deployment docs.

## Building from source

No SDK or Visual Studio is needed; Windows includes the C# compiler. From the repository folder in PowerShell:

```powershell
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /out:ClaudeDesktopLocalAISwitch.exe /win32icon:icon.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ClaudeDesktopLocalAISwitch.cs
```

The source is a single file, `ClaudeDesktopLocalAISwitch.cs`, written in C# 5 for .NET Framework 4.x. It contains:

- `ClaudeConfig`: reads and writes Claude Desktop's settings
- `LocalRelay`: the HTTP relay that maps the neutral IDs to real model names
- `LmStudio`: lists the backend's models
- `ClaudeApp`: restarts Claude Desktop
- `MainForm` / `ToggleSwitch`: the window and the toggle control

## References

- [Claude Desktop third-party inference: in-app configuration](https://claude.com/docs/third-party/claude-desktop/in-app-configuration)
- [Claude Desktop configuration reference](https://claude.com/docs/third-party/claude-desktop/configuration)
- [Where Claude Desktop reads its configuration](https://claude.com/docs/third-party/claude-desktop/configuration-format)
- [LM Studio: Anthropic-compatible endpoint](https://lmstudio.ai/docs/developer/anthropic-compat)
