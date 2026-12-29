# Two engines, one behaviour

The Mac and Linux engine is Swift (here: `Sources/SessionHopperCore`, `Sources/sessionhopper`). Windows has its own in C#, because ending and
resuming Claude Code in a terminal, links, rights and secrets all work differently there. It lives in its own repo,
[AgentsSessionHopper-Windows](https://github.com/roypadina/AgentsSessionHopper-Windows), which holds this repo as a pinned submodule.

- **A change to what the engine or the app decides, stores or says is done when both repos have it**, and all of these pass:
  1. here, `swift test` (this includes `VectorTests`, which fails when `vectors/*.json` no longer match the Swift code;
     `ASH_WRITE_VECTORS=1 swift test --filter VectorTests` writes them again);
  2. there, the C# tests, which read the same vectors;
  3. there, `Scripts/parity.sh`: the Swift integration tests of this repo, driving the C# program on a Mac.
- This repo is the source of the shared files (`vectors/`, the integration tests): change them here, never in the Windows repo's submodule. Order:
  1. Commit here.
  2. In the Windows repo: move the pin (`external/AgentsSessionHopper`), change the C# code, run the tests, push.
- A fix that starts on Windows: push it, bring it here, then set `twin-seen` here to that Windows commit. Every change here gets a line in the Windows
repo's `MAC-CHANGES.md` (`to do`, `done` or `not for Windows`): the maintainer decides, so ask. A Windows change this app does not need:
move `twin-seen` and say why in the commit. The `Twin` workflow lists the Windows commits nobody has looked at in its run summary, and opens one issue labelled `twin` when one has waited for a day.
- Never test against real Claude profiles. Every real `claude` a test starts has `DISABLE_UPDATES=1` and a config folder of its own.
