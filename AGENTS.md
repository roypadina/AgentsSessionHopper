# Two engines, one behaviour

The Mac and Linux engine is Swift (`Sources/SessionHopperCore`, `Sources/sessionhopper`). Windows has its own in C# (`windows/`), because
ending and resuming Claude Code in a terminal, links, rights and secrets all work differently there.

- **A change to one engine is done when the other has it**, and all of these pass:
  1. `swift test` (this includes `VectorTests`, which fails when `vectors/*.json` no longer match the Swift code;
     `ASH_WRITE_VECTORS=1 swift test --filter VectorTests` writes them again);
  2. the C# tests, which read the same vectors: `cd windows && dotnet build && tests/Core/bin/Debug/net10.0/SessionHopper.Core.Tests`;
  3. `windows/Scripts/parity.sh`: the Swift integration tests, driving the C# program on a Mac.
- Rules for the C# side: `windows/PORTING.md`. Files that several processes share: `windows/FILES.md`.
- Never test against real Claude profiles. Every real `claude` a test starts has `DISABLE_UPDATES=1` and a config folder of its own.
