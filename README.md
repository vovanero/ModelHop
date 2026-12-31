# ModelHop

Use Claude Code and Claude Desktop with the model providers of your choice, and hop between them in the middle of a
conversation. A Windows tray app with one window for providers, keys, profiles, usage and logs.

![The Claude Code page](docs/claude-code.png)

- **One session, every provider.** Type `/model glm` or `/model deepseek` in a running Claude Code session, or pick from
  its `/model` list, and the conversation goes on with the other model.
- **Your keys stay encrypted** for your Windows account. Claude Code and Claude Desktop get a local token instead.
- **Ready-made templates** for Z.ai GLM, DeepSeek, Moonshot Kimi, MiniMax, Alibaba Qwen, OpenRouter, OrcaRouter, Ollama
  and the Anthropic API, and any other endpoint that speaks the Anthropic Messages format.
- **Checks that save time**: test a key, see a balance, read a model's context size, see every request and why it failed.
- **Claude Desktop profiles** side by side: a claude.ai account in one window, your own providers in another.

ModelHop is an independent project. It is not made, endorsed or supported by Anthropic. Claude, Claude Code and Claude
Desktop are products of Anthropic, and Anthropic does not support using them with other companies' models.

## Install

Windows 10 or 11, 64-bit, with [Claude Code](https://code.claude.com/docs/en/setup) installed.

Download `ModelHop-Setup.exe` from the [latest release](https://github.com/vovanero/ModelHop/releases/latest) and run it.
It installs for your Windows account, needs no administrator rights and brings its own runtime. The file is not signed,
so Windows SmartScreen may ask first (**More info > Run anyway**); you can also build it yourself, see below.

- It installs to `%LOCALAPPDATA%\Programs\ModelHop`, or a folder you choose. Settings, keys and profiles stay in there.
- Run a newer Setup to update. The version it replaces is kept (the newest five): **Settings > Version** goes back to one.
- Remove it in Windows Settings > Apps. You choose whether your providers, keys and profiles are deleted too.
- Unattended: `ModelHop-Setup.exe --install --silent [--dir <folder>] [--no-desktop-shortcut] [--start-with-windows]
  [--no-launch]` and `ModelHop.exe --uninstall --silent [--delete-data]`.

## First steps

1. **Providers > Add provider**: pick a template, paste your API key, press **Test connection**, then **Make active**.
2. **Claude Code**: choose what `claude` opens with. Open a new terminal and type `claude`.
3. Inside the session, `/model` lists the models of every provider that has a key.

## Switching inside a session

The gateway listens on `http://127.0.0.1:47921` and only accepts requests that carry the local token. Every request goes
through it, so the model a request names can decide where it goes:

- `/model glm`: three or more letters that start one of a provider's models. `/model zai`: a provider's id or name, for
  its main model. `/model glm-4.5-air`: a model's own name. A name nobody has is passed on as it came.
- The status line shows the provider and the real model.
- "The tray's provider" follows the tray icon: change the provider there, and the next request goes to the new one.
- The new model gets the whole conversation, which costs input tokens. A session keeps the context size it started with,
  except for main models with a million tokens: start with the provider whose context is smaller.
- Each model compacts at its own provider's size. A provider whose server rejects a request over its context window (such
  as a local llama.cpp) gets an auto-compact window a little below it, so Claude Code compacts before the summary request
  fills the window. Your own value goes into Providers > Auto-compact window. Needs Claude Code 2.1.288 or later.
- MCP tools are loaded when the model asks for them. ModelHop does for other providers what Anthropic's API does itself.
- When a conversation is full, Claude Code asks the model for a plain-text summary. For another provider the gateway turns
  tool calls off in that one request, because some models call a tool instead and leave no summary.
- The `claude` command steps aside for scripts (`claude -p`), for commands such as `claude mcp`, for a program that sets
  its own `ANTHROPIC_BASE_URL`, and when `MODELHOP_SKIP=1` is set. These get plain Claude Code. So does the page's switch
  when it is off.
- ModelHop does not touch Claude subscriptions: a claude.ai login is never read, stored or sent through the gateway.

"Skip permission prompts" starts sessions with `--dangerously-skip-permissions`: Claude Code then runs commands and
changes files without asking. It is off unless you switch it on.

## What the gateway changes in a request

- Claude model names (`claude-opus-…`, `claude-sonnet-…`, `claude-haiku-…`) become the provider's models.
- Parts other providers reject are removed: beta headers, non-standard fields, server tools. Each provider has its own
  switches for this on the Providers page.
- `max_tokens` is lowered to what the model allows. The limits, and context sizes, come from the provider or from the public
  [models.dev](https://models.dev) catalog, which is downloaded at most once a day and never when all providers are local.
- Claude Code's built-in web search is an Anthropic server tool. It works with another provider only when that provider
  answers the search request itself.
- Before each WebFetch, Claude Code asks api.anthropic.com about the page's host name. A provider with its own models can
  start Claude Code without that check (Providers, Advanced). It is off unless you switch it on.

## More

![Traffic and usage](docs/traffic.png)

### Import providers from a file

**Providers > Import from file** reads providers from text files in whatever layout they were noted down: labelled lines
(`url:`, `key:`, `model:`, with or without the colon), bare lines that hold just an address, a key and a model name,
environment variables (`ANTHROPIC_BASE_URL=...`, `set DEEPSEEK_API_KEY=...`), curl examples, JSON, tables with a header
row, or one provider per line. Blank lines between providers are optional. An address behind a tunnel or an IP address is
named after its model. A preview shows what was found (keys masked) before anything is added. Known providers get
their Anthropic-format address whichever endpoint the notes mention, a provider that already exists is updated instead
of duplicated, and the keys go into the encrypted vault. The text is parsed locally; nothing in it is sent anywhere.

### Desktop profiles

- Create as many as you like on the **Desktop profiles** tab (**New profile…**). Each keeps its own data folder under `data\profiles`.
- **Official** profiles sign in with a claude.ai account (e.g. one for work, one personal) and can run side by side.
- **3P** profiles start straight on the gateway with no sign-in. Each can follow the tray's active provider or be pinned
  to one provider, and several can run at the same time. Claude Desktop only reads third-party settings from
  `%LOCALAPPDATA%\Claude-3p`, so ModelHop starts each 3P profile with its own private `localappdata` folder that
  contains a `Claude-3p` link to the profile. Your real `%LOCALAPPDATA%` is not changed.
- Claude Code (terminal) is set separately on the **Claude Code** tab, so Desktop and the CLI can use different providers.
- The portable Claude Desktop is a copy of the one installed on your PC, made by **Copy Claude Desktop** on the Home page. It
  does not update itself; when the installed one is newer, the Home page offers the update and keeps the previous copy.
- Do not share that folder: it holds Anthropic's application files and, under `data\`, your sign-ins.

### Logs and health

**Logs & health** shows whether the gateway, the key vault, the Claude Desktop copy and every provider work, and the
app's log: starts and stops, provider switches, Desktop updates and every failed request with the provider's whole
error message. The files are in `data\modelhop\logs`: `modelhop-<date>.log` (this log) and `gateway-<date>.log` (one
line for every request). They are deleted after a day; **Keep logs until I clear them** in Settings turns that off, and
**Clear** deletes them at once. Usage totals are kept. A failing provider shows one tray message per provider and
error code in ten minutes; click it to open the log. A reply you stop yourself (Esc in Claude Code) stays in the
request log as `client cancelled` and is neither logged nor counted as a failure.

### Command line

```
ModelHop.exe                    tray app (one per folder)
ModelHop.exe --background       start without opening the window
ModelHop.exe switch <provider>  change the active provider
ModelHop.exe launch <profile>   start a Claude Desktop profile
ModelHop.exe show | exit
--root <folder>                 use another portable folder
```

## Privacy and security

- Nothing is sent anywhere except to the providers you add, to models.dev (see above) and, by Claude Code and Claude
  Desktop themselves, to Anthropic. ModelHop has no telemetry.
- Keys are encrypted with AES-256, and the vault key with Windows DPAPI: another Windows account or PC cannot open them.
- Claude Code and Claude Desktop get the gateway's local token, not your keys. The one exception is **Direct** mode (Claude
  Code page, Advanced), which writes a key in plain text into a `.bat` file or the user environment.
- The gateway accepts connections from this PC only, refuses requests from web pages and requires the local token.
- Logs hold no keys. They are deleted after a day unless you keep them.

## Build and test

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
powershell -ExecutionPolicy Bypass -File tools\Build-Setup.ps1     # dist\ModelHop-Setup.exe
dotnet run --project tests\ModelHop.SelfTest                       # must end with ALL PASSED
```

The tests start their own gateway and a stand-in provider on local ports. They need no keys and no network.

## License

[MIT](LICENSE)
