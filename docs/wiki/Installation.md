# Installation

**Requirements:** macOS 14 Sonoma or later, Apple Silicon or Intel (universal), and
[Claude Code](https://code.claude.com/docs) installed. Usage numbers are shown for Pro and Max plans.

```bash
brew install --cask roypadina/tap/agents-session-hopper
```

This installs `AgentsSessionHopper.app` and links the `sessionhopper` command
(it lives in `AgentsSessionHopper.app/Contents/Helpers/`).

## Linux

x86_64, glibc 2.35 or newer, e.g. Ubuntu 22.04+ or Debian 12+ (the Swift runtime is built in). The CLI only, no menu-bar app:

```bash
curl -LO https://github.com/roypadina/AgentsSessionHopper/releases/latest/download/sessionhopper-linux-x86_64.tar.gz
tar -xzf sessionhopper-linux-x86_64.tar.gz
install -Dm755 sessionhopper-linux-x86_64/sessionhopper ~/.local/bin/sessionhopper
sessionhopper profiles import && sessionhopper doctor
```

State lives in `~/.local/state/agents-session-hopper/`. Uninstall: delete the binary and that folder.
For bots and services see [Servers, bots and OpenRouter](Servers-bots-and-OpenRouter).

## First launch

The app is self-signed, not notarized. If macOS blocks it, open **System Settings → Privacy & Security**
and click **Open Anyway**, or clear quarantine once (this also unblocks the CLI):

```bash
xattr -dr com.apple.quarantine /Applications/AgentsSessionHopper.app
```

On first launch a **Welcome** window explains what the app does and never does, where its icon is and how
to start Claude Code with it. It has an **Open at Login** switch (also in Settings → General) and a
**Set Up Profiles…** button that opens the setup window.

## Updating

AgentsSessionHopper 1.8.0 and later ask once whether to check for updates automatically; with your yes they check once a day and ask before installing a new version. Check by hand with **Check for Updates…** in the About window. When a version is found, **Install Update X.Y.Z…** shows in the menu and in Settings → About → Updates, with the changes of every version you missed. There you also choose when a pop-up tells you about it (**When it is out**, **Once a week** or **Never**) and can turn **Check for new versions every day** off. An update installed this way needs no `xattr` step, and the `sessionhopper` CLI comes with it. Homebrew works too: `brew upgrade --cask agents-session-hopper`. Running terminal sessions keep the version they started with until their next start; to have them switch in place, start them with `SESSIONHOPPER_LIVE_UPDATE=1` (opt-in, 1.32.0 and later): after an update a running session moves to the new version within about a minute, without restarting the conversation or Claude Code.

## Uninstall

```bash
sessionhopper uninstall-hooks --profile <name>   # only for profiles where you ran install-hooks
brew uninstall --zap --cask agents-session-hopper
```

Your Claude Code profiles and conversations are not touched. If you saved an Anthropic Admin key for API-key
spend, remove it in Settings first, or afterwards: `security delete-generic-password -s agents-session-hopper-anthropic-admin -a admin`.
