# Kitopia

**Launch, preview, capture, and automate from one shortcut.**

Kitopia is an open-source (GPL-3.0) desktop productivity toolbox. Press `Alt + Space` to launch apps, search files, preview PDFs, or describe a photo to find it. Capture regions, extract text locally, transfer files over your LAN, or wire repeatable steps into a visual *scenario*.

<div class="kitopia-actions">

[Download Kitopia](https://github.com/Maklith/Kitopia/releases) [Quick start](#quick-start) [Visual scenarios](#turn-repeated-steps-into-a-scenario) [AI & MCP](#draft-a-scenario-with-ai) [中文](../zh-cn/)

</div>

![Semantic photo search in Kitopia 1.8.0: refining 咖啡 (coffee) to 咖啡拉花 (latte art) promotes IMG_4024.png ahead of IMG_4011.png](../assets/README/1.8.0/image-search.gif)

*Kitopia 1.8.0 recording (4.0s, Chinese UI): `IMG_4011.png` matches 咖啡 (coffee); typing 拉花 (latte art) promotes `IMG_4024.png` and `IMG_4023.png`. Requires `KitopiaSemanticSearch` and a local image index.*

## Quick start

Open a release on [GitHub Releases](https://github.com/Maklith/Kitopia/releases) and pick the package under **Assets**.

| Platform | Package & notes |
| --- | --- |
| Windows | Choose `win-x64` or `win-arm64`. Run the `.exe` installer or extract the portable `.zip` and launch Kitopia. |
| Android | Install the APK on Android 6.0+ for Kitopia Mobile LAN chat and file transfers. |
| Linux & iOS | Linux supports a subset of desktop features. No iOS package is currently shipped. |

### Default Windows shortcuts

| Shortcut | Action |
| --- | --- |
| `Alt + Space` | Open or hide search to launch apps, find files, or run scenarios. |
| `Space` | Preview a selected file in Windows Explorer. |
| `Ctrl + Alt + Q` | Capture and annotate a screen region, or run OCR with `KitopiaEx`. |
| `Ctrl + Alt + Y` | Translate selected text (auto-translate on selection is optional). |
| `Ctrl + Alt + T` | Toggle always-on-top for the active window. |

## Core features

### Search apps, files, and document content

Switch between list and split preview views, match apps by Pinyin, pin favorites, or paste a path to open it. Full-disk search uses Everything. Searching by document meaning or image description requires the `KitopiaSemanticSearch` plugin, an inference backend, and a local index.

Describe a document in another language: searching 项目依赖与分层边界 (project dependencies and layer boundaries) ranks the English `architecture.md` first.

![Chinese search query matching English architecture.md with Architecture boundaries visible in the preview pane](../assets/README/1.8.0/document.webp)

With WebView2 Runtime installed, PDF previews support zoom, rotate, page navigation, and search. Searching `不止是工具箱，而是可高度自定义的生产力平台` ranks `Kitopia功能介绍.pdf` first with the matching heading visible on page 1.

![Searching text inside Kitopia功能介绍.pdf with the matching heading visible on page 1](../assets/README/1.8.0/pdf-body.webp)

### Screenshots, OCR, and screen recording

Capture HDR screens, stitch scrolling screenshots, annotate, and pick colors. `KitopiaEx` adds local OCR, QR decoding, pinning, and translation. On Windows, `KitopiaFfmpeg` records a region on one display, a window, or an entire display to MP4, WebM, or silent GIF.

Press `Ctrl + Alt + Q`, select the PDF heading, and click **Text recognition** (`文字识别`) to select and copy text on the image.

![PDF heading selected with the text recognition toolbar button highlighted](../assets/README/1.8.0/ocr-select.webp)

![OCR result matching all 21 characters: 不止是工具箱，而是可高度自定义的生产力平台](../assets/README/1.8.0/ocr-result.webp)

> For the portable build captured above, OCR worked after restoring the bundled OCR models to `%LOCALAPPDATA%\Kitopia\Ocr` and restarting Kitopia.

### Bulk rename and file utilities

Use `KitopiaEx` to add prefixes or suffixes, replace text, sort, and number files with live conflict previews. Enabling image compression writes renamed copies while keeping originals; otherwise files are renamed or moved as previewed.

Turn off **Keep original name**, enter `摄影选集`, enable numbering from `1` with `3` digits, and review before running.

![Batch rename preview for IMG_4021, IMG_4023, and IMG_4025](../assets/README/1.8.0/rename-preview.webp)

![Batch rename completed with three renamed files and zero errors](../assets/README/1.8.0/rename-done.webp)

All three renamed files matched their originals byte for byte (SHA-256).

### LAN chat and file transfer (Windows & Android)

Discover devices on the same LAN without signing in and transfer messages or files over TCP/TLS. Transfer progress and receipt confirmation are tracked separately from device discovery.

This full Windows chat window is captured from the 1.8.0 side of a LAN exchange with 1.8.0-rc.3. It shows a text message, outgoing `IMG_4026.png` (complete), rejected `IMG_4023.png`, and incoming `IMG_4031.png` (saved). Both completed transfers matched their original SHA-256 hashes (no Android or Bluetooth session is depicted).

![Full Windows LAN chat window showing device details and file transfer states](../assets/README/1.8.0/lan-chat.webp)

### Plugins, local models, and system tools

Install extensions in the plugin center and pick a local ONNX inference backend (CPU, Windows GPU, or Intel OpenVINO depending on plugin, hardware, and drivers). The semantic search demo above used `KitopiaSemanticSearch` 1.0.1 on CPU with 40/40 files indexed (148 total entries, 20 documents, 20 images, 150 text vectors, 20 image vectors).

![File index status showing 40/40 files, 148 total entries, 20 images, and 20 image vectors with EmbeddingGemma 2 Q4](../assets/README/1.8.0/indexed.webp)

<details>
<summary>More tools: translation, media compression, file locks, and context menus</summary>

- **Selection translation**: Select text and press `Ctrl + Alt + Y` to send it to your configured translation provider.
- **Image & video batch processing**: With `KitopiaEx` and `KitopiaFfmpeg`, compress images to JPG, PNG, or WebP by quality or target size; resize videos, keep audio, change containers, or convert HDR to SDR.
- **File locks & quick menus**: Inspect processes locking a file, release a lock or terminate the process, toggle always-on-top (`Ctrl + Alt + T`), and customize per-app mouse quick menus.
- **Windows Explorer context menus**: Install Kitopia Companion from the Microsoft Store and choose actions under **Settings → Context menu**.

</details>

## Turn repeated steps into a scenario

Build a *Screenshot translation to clipboard* scenario manually without AI: select a region, extract text, translate it into Simplified Chinese, and copy the translation.

Enable `KitopiaEx` and configure a local OCR model plus a translation service. **Your translation provider may receive the extracted text, and the result replaces your clipboard contents.** Test with non-sensitive text first.

1. Open **Custom scenarios → New scenario** and name it. Drag from **Start** onto the canvas and choose **Select and capture a region** (`运行时选区截图`).
2. **Wire execution order:** Connect each **Done** output to the next **Run** input: **Select and capture a region → Detect text and positions → Join text regions → Translate text → Copy text to clipboard**.
3. **Wire data:** Pass the screenshot to OCR, text regions to the join node, joined text to translation (**Simplified Chinese**), and translated text to the clipboard node.
4. Save and run the scenario, then paste into your notes to verify the translation.

These two crops of the same canvas overlap at **Join text regions** (`合并文字块`). Upper wires set execution order; lower wires carry data. Red outlines reflect unverified wiring before execution.

![Start, capture a region, detect text, and join text regions](../assets/README/1.8.0/ocr.webp)

![Pass joined text to translation, then copy the translation to the clipboard](../assets/README/1.8.0/translation.webp)

Once working, bind a shortcut, trigger, or entry point under **Scenario information → Available entry points** (Quick search, Screenshot toolbar, etc.). If an input conflict disables an entry point, uncheck the conflicting entry point as prompted.

## Draft a scenario with AI

An assistant supporting the Model Context Protocol (MCP) can draft scenarios for you to review. Kitopia's MCP server is **off by default**.

### Connect via MCP

1. Open **Settings → Scenario MCP server** and enable local access.
2. Under **Agent configuration**, pick a trusted client and restart or reload it. Kitopia detects Pi, Codex, Claude Code, OpenCode, Cursor, and Gemini CLI. Automatic setup writes the URL and **plaintext token** into that client's user config for all projects.
3. Ask the assistant to list available capture and OCR nodes to verify connectivity (saving config alone does not confirm a working connection).

![Scenario MCP server settings shown stopped by default](../assets/README/1.8.0/mcp-settings.webp)

<details>
<summary>Manual connection & token lifecycle</summary>

Use Streamable HTTP with the URL shown in Settings (default `http://127.0.0.1:30513/mcp`) and set `Authorization: Bearer <token>` only in a trusted client's auth config. Never paste the token into a prompt or commit it to git.

Clients sharing a token share permissions. Changing the port or regenerating the token requires reconfiguring clients. Changing either, disabling the server, or quitting Kitopia discards unsaved MCP drafts and cancels runs started by that server.

</details>

### Try this prompt

> Draft a Kitopia scenario that lets me select a screen region, extracts the text, translates it into Simplified Chinese, and copies the translation to the clipboard. Check for missing nodes and inputs. Don't save or run it yet.

Open a read-only preview and compare nodes, wiring, target language, and clipboard output against the manual guide above. **Static validation checks structure without executing the scenario.**

### Separate permissions for saving, running, and reading results

**Recorded example (`QA2138 Text Export`):** This is a separate file-append test scenario, not the translation draft above. It joins `kitopia` and `vm-2138` with `:`, converts to uppercase, and appends to a test file.

After creating and validating the draft via MCP, we clicked **Allow once** separately for saving and running:

![First authorization prompt: save a new scenario](../assets/README/1.8.0/mcp-save.webp)

![Second authorization prompt: run the same scenario](../assets/README/1.8.0/mcp-run.webp)

> Notice: in this 1.8.0 capture, the authorization dialog displays the node chain (including `定时重复` / scheduled repeat even though the script declared only concat, uppercase, and append) and the scenario UUID, **not** the target file path or text to write.

After one MCP run (`21:59:18`) and one manual run with MCP turned off (`22:00:30`), the output file contained `KITOPIA:VM-2138KITOPIA:VM-2138`.

![Scenario card updated to 22:00:30 after the manual run](../assets/README/1.8.0/second-run.webp)

Creating a draft neither saves nor executes it. Saving new scenarios, overwriting existing ones, configuring triggers, running, and reading results are separate permissions. Close the scenario editor before asking an assistant to set breakpoints and step through it. **Debugging runs real actions**, and inspecting variables or final outputs requires read-result permission.

## Privacy and FAQ

Windows stores app data under `%LOCALAPPDATA%\Kitopia` by default. File indexes and embeddings remain local. MCP runs over loopback, though your AI assistant may send context to an external provider. Check what is shared before using online translation, AI assistants, or device transfers.

<details>
<summary>Why are files missing from full-disk search?</summary>

Confirm Everything is installed and running, then try `@report`. To omit `@`, enable that option in file indexing settings.

</details>

<details>
<summary>How much CPU or GPU do indexing and OCR use?</summary>

Usage depends on file count, models, and hardware. Check indexing progress, adjust CPU limits, or pick a supported acceleration backend.

</details>

<details>
<summary>Why can't my phone and PC find each other?</summary>

Check that both devices are on the same LAN. Verify guest networks, router client isolation, and Windows Firewall permissions for private networks.

</details>

<details>
<summary>What if a shortcut conflicts with another app?</summary>

Change the key combination or mouse button in hotkey management, or restrict/exclude specific processes.

</details>

## Open source and community

[GitHub](https://github.com/Maklith/Kitopia) · [Report an issue](https://github.com/Maklith/Kitopia/issues) · [Plugin SDK](https://github.com/Maklith/PluginCore) · [GPL-3.0](https://github.com/Maklith/Kitopia/blob/HEAD/LICENSE) · [DeepWiki](https://deepwiki.com/Maklith/Kitopia)

[Architecture](../development/architecture.md) · [Build and test](../development/verification.md) · [English slides](https://github.com/Maklith/Kitopia/blob/HEAD/docs/en-us/演示文稿1.pptx) · [中文演示文稿](https://github.com/Maklith/Kitopia/blob/HEAD/docs/演示文稿1.pptx)
