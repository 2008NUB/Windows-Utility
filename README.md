# Cloud File Refresher (for Forma / Desktop Connector)

A small Windows app that fixes Revit files that won't open because the local copy synced by
**Autodesk Desktop Connector (Forma)** is bad. For every matching file in a folder tree it:

1. chooses **Free up space**, which removes the local copy,
2. waits until the file is **online-only** (cloud icon),
3. chooses **Always keep on this device**, which downloads a fresh copy, and waits for that download to finish.

Several files are processed at the same time. Each file shows its own status and progress in the list.

## Get it

* **Download:** open the latest successful run under **Actions → Build** in this repository and download the
  `CloudFileRefresher-win-x64` artifact. It contains a single `CloudFileRefresher.exe`: no install and no .NET needed.
* **Or build it yourself:** double-click `build.cmd` in the repository folder (needs the .NET 10 SDK). It puts the
  release `CloudFileRefresher.exe` right next to it. Run it again after each `git pull` to update the exe.

Run it as yourself, **not** "as administrator". Your cloud files belong to your own Windows session.

### Sharing it with a team from a server

Copy `CloudFileRefresher.exe` to a shared folder, for example `\\server\Tools\CloudFileRefresher\`. Everyone can
run it from there or copy it to their own PC.

* Each person's settings and logs are kept in their own profile, so people don't overwrite each other's settings.
* It always works on the files of the person running it: their own Desktop Connector folder on their own PC.
  Run it on each person's PC, not on the server.
* Windows may warn the first time it's run from the network because the exe isn't signed. Choose **Run anyway**, or
  ask IT to allow it.

## Using it

1. **Folder to search:** pick your Desktop Connector folder or a single project inside it, for example
   `C:\Users\you\DC\ACCDocs\Company\Project`. All subfolders are searched. The line under the box shows which sync
   app manages the folder.
2. **Search:** file types (default `.rvt; .rfa`, i.e. Revit projects and families) and, optionally, part of the file name.
3. **Exclusions:** Revit backups (`Model.0001.rvt`) are skipped by default. You can also skip folders (default
   `*_backup; Revit_temp`) and file names.
4. Click **Scan** to list the files. Untick any you want to leave alone.
5. Click **Start**. (Start on an empty list scans first.)

When a run finishes, **Tick problems** ticks only the files that failed, were skipped or were canceled. Click
**Start** again to retry them. Double-click a row to open the file's folder. **Open log** shows the log of the
last run.

Your settings are saved per Windows user in `%APPDATA%\CloudFileRefresher\settings.json`. Logs are kept for
30 days in `%LOCALAPPDATA%\CloudFileRefresher\Logs`.

### Options

| Option | What it does |
| --- | --- |
| Refresh / Free up space only / Always keep on this device only | Refresh does both steps (the fix). The other two do one step. |
| Only files that are… | Cloud states to list and process: On this device, Always on this device, Partly on this device, Online-only. By default only files with a local copy are listed; tick Online-only to include files that are already cloud-only. Scan again after changing these. |
| At a time – free up | How many files free up space at once (1–16, default 8). Freeing up space moves no data, so this can be higher. |
| At a time – download | How many files download at once (1–16, default 4). Each is a full copy of the file: lower it on a slow connection, or if files often need to be forced through or time out. A freed-up file waits, online-only, for a download slot. |
| Time limit per step | Give up on a file if freeing up space or downloading takes longer than this (default 30 min). |
| Wait for each fresh download to finish | Untick to set "Always keep on this device" and move on. Desktop Connector then downloads in the background. |
| If no response within N s, do it directly | Desktop Connector normally does the work, just as when you use Explorer's right-click menu. If a download makes no progress for N seconds (default 30), the app asks Windows to download it directly, up to 3 times. While other files are still downloading, a file is given 4 times as long, because it may just be queued in Desktop Connector. Freeing up space is forced after at most 5 seconds, since it moves no data. |

### Safety

* Nothing is deleted from the cloud. Freeing up space only removes the local copy.
* Files with **local changes that haven't uploaded yet** are skipped, so no work is lost. Windows refuses to free
  up space for such files anyway.
* Files that are **open in another program** (for example Revit) are skipped. Close them and retry.
* If a refresh is canceled or fails half-way, the file is set back to *Always keep on this device*.
* Before freeing up space **by force**, the file is checked again. If it was opened or changed in the meantime, or
  its upload can't be confirmed, it is skipped.
* **If Desktop Connector stops working**, no new files are started after 3 failed in a row. They show "Not started";
  check Desktop Connector, then use *Tick problems* and Start. Before a run, the app also warns if Desktop Connector
  reports that it lost its connection or stopped.
* Brief errors while checking a file (for example while Desktop Connector restarts) are ignored for 10 seconds.
* The PC is kept awake during a run. Time spent asleep anyway doesn't count towards the time limits.
* Files outside a cloud-synced folder are skipped ("Not a cloud file").
* A file named like `Name.2024.rvt` matches Revit's backup pattern. Untick *Skip Revit backups* if you need such files.

## How it works

The app uses the Windows **Cloud Files API** (`cldapi.dll`). Desktop Connector uses the same API, and so do
OneDrive and other "Files On-Demand" apps.

* **Free up space** and **Always keep on this device** set the file's pin state (`CfSetPinState`). This is exactly
  what Explorer's context-menu commands do. The sync app then does the work.
* Progress is read with `CfGetPlaceholderInfo` (bytes on disk) and the file's attributes, which say whether the
  data is local. Reading this never downloads anything.
* Fallback if the sync app stalls: `CfDehydratePlaceholder` or `CfHydratePlaceholder`.

Code layout:

| Path | Contents |
| --- | --- |
| `src/CloudFileRefresher.Core` | Scanning and filters, settings, the Cloud Files calls, and the per-file workflow (`CloudFileProcessor`). |
| `src/CloudFileRefresher` | The WPF window. |
| `tests/CloudFileRefresher.Tests` | Unit tests. The workflow is tested against a simulated sync app, so the tests also run on Linux and macOS. |

## Building

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

Double-click **`build.cmd`** in the repository folder. It runs the tests, builds the self-contained release exe and
copies it to `CloudFileRefresher.exe` in the repository folder, replacing the previous one. Close the app first, or
the old exe can't be replaced. The exe is not committed to git (`.gitignore` excludes it). From a script, use
`build.cmd --skip-tests --no-pause`.

Or run the steps yourself:

```bash
dotnet test tests/CloudFileRefresher.Tests
```

```bash
dotnet publish src/CloudFileRefresher/CloudFileRefresher.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

The second command produces `publish/CloudFileRefresher.exe`. CI builds with `build.cmd`, then starts the
real app on Windows with `--smoke-test` and keeps a screenshot as a build artifact.
