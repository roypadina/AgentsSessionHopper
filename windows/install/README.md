# AgentsSessionHopper for Windows

1. Extract all files from `AgentsSessionHopper-win-x64.zip`.
2. Open Windows PowerShell in the extracted `AgentsSessionHopper` folder and
   run `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1`.
   The policy override applies to that PowerShell process.
3. Open AgentsSessionHopper from the Start menu. **Setup** adds your profiles
   and can make `claude` in new terminals use it, with one button on and one
   off. **Settings > General** has *Open at sign-in*. Until you use them,
   nothing in your terminals or in Claude Code changes.

The scripts and app are unsigned, so Windows may show a security warning.
Run them only if you trust the package you downloaded. Installation is for
your Windows account and requires no administrator rights. To update, unpack
the new ZIP and run its installer. Sessions already running can finish with
the version they started with.

To uninstall, open **Settings > Apps > Installed apps**, find
**AgentsSessionHopper**, and choose **Uninstall**. You can also run this from
PowerShell using the extracted package:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\uninstall.ps1
```

If you gave VS Code (Claude Process Wrapper), JetBrains or another tool the
path of this program, take it out there too. Uninstalling also leaves what
belongs to Claude Code: the folders of profiles you added (`.claude-<name>`),
a history you shared between profiles with its backups, and the plugin.

Add `-RemoveData` to that command to also delete the app's settings and
history in `%LOCALAPPDATA%\AgentsSessionHopper`. If sessions still hold old
program files open, close those sessions and run the uninstaller once more.
