# EXE Workbench V2

In File Explorer, double-click **Open EXE Workbench.cmd** in the project folder to launch the published app (on a fresh clone or ZIP download, it automatically builds `artifacts\ExeWorkbench-v2.8-win-x64\ExeWorkbench.exe` using the .NET 10 SDK).

> **Note for GitHub downloads:** `final-round-desktop-3.0.8-setup.exe` is stored in Git LFS. GitHub's **Download ZIP** includes a 134-byte LFS pointer file instead of the 167 MB installer (which Windows cannot run). Use `git clone` + `git lfs pull`, or download the raw binary directly from GitHub.

Open an EXE, DLL, MSI, ZIP, CAB, 7Z, or ASAR by browsing, dropping it onto the window, or copying it in Explorer and selecting **Paste file**. Analysis runs locally and reads the file as data.

1. Use **Files** to browse recovered source and extracted installer files. Select a file to preview it.
2. For a .NET DLL or launcher inside an installer, select it and choose **Recover C#**. For a .NET EXE or DLL opened directly, the app does this automatically.
3. Open **Licenses** and choose **Custom code** for the app’s own license evidence and recovered details such as its author, version, homepage, and entry points. **Open main page** opens the packaged page file when identified. **Third-party & other** shows bundled runtimes, dependencies, and installer notices. Select an evidence row for its saved path and excerpt. **Open license** opens that file at the finding. **Scan with ScanCode** runs in the background while you browse files.
4. Turn on **Autosave** to save edited copies after a short pause in typing. With it off, **Save copy** appears when the current file has unsaved edits. Reopening the same unchanged input from the same path restores its saved workspace. **Undo** and **Redo** work in the open editor after a save. **Export files** applies your saved copies to a new folder, and **Workspace** opens the local folder where those copies are kept.
5. Use **App code** to open the packaged Electron entry point. Select a native EXE, DLL, or Windows `.node` add-on and use **Native code** for up to 300 Ghidra pseudocode functions (plus a searchable `functions.json` index), or **Show hex** to inspect its bytes. Select **Format code** for supported JavaScript, TypeScript, JSON, HTML, or CSS.
6. Press **Ctrl+F** to search across recovered text, **binary ASCII/UTF-16LE strings** (EXE, DLL, NODE, and the source installer), **NSIS installer script headers**, and **filenames**. Results show counts broken down by text, binary, installer script, and filenames. **Ignore spaces & symbols** matches spacing and `-` / `_` / `.` variants (e.g., `Final Round`, `FinalRound`, and `final-round`). Click any binary hit to view its offset and decoded context. Large-file matches open as read-only excerpts. Workbench counts all matches and displays the first 2,000. **Ctrl+Shift+F** searches the current file.
7. Enter the new text in **Replace with** and click **Replace all**. Workbench writes edited copies for editable text files (skipping binaries and read-only installer script snapshots so executables are never corrupted). If the open file changed, Workbench reloads it and keeps your editor position. App details refresh when the saved manifest changes.
8. For compiled binaries, use **Show strings**, **Metadata** (built-in PE `RT_VERSION`, Authenticode certificate text, CodeView PDB paths, imports, and sections), and **Show hex** in the editor toolbar.
9. Open the **Engines** tab to click **Install** (or **Install missing**) to download decompilers/analyzers directly from their official GitHub/npm sources with SHA-256 verification (**Ghidra** up to 300 functions + `functions.json` index, **Rizin**, **Decompyle++ / `pycdc`**, **GoReSym**, **`jadx`**, **REA**, **`webcrack`**, **Detect It Easy**). Click **Source** to inspect the original repository, **Run on file** to execute an installed engine, or import a custom GitHub repo manifest (`exeworkbench-engine.json`). ASAR archives also unpack automatically with a built-in pure-C# fallback if Node.js is absent.

## Supported inputs

| Input | Result |
| --- | --- |
| Managed .NET EXE or DLL | Decompiled C# project, with resources supported by ILSpy |
| .NET app launcher | Decompiled companion DLL when a matching DLL and runtime configuration or dependency file are present |
| .NET single-file bundle | Bundled files and decompiled entry assembly when it can be identified |
| MSI with embedded cabinet | Installer streams, embedded cabinet files, and available license dialog text. File table names are used when available. |
| NSIS and self-extracting archives | Files and nested 7Z, ZIP, MSI, CAB, or ASAR payloads where supported |
| PE with embedded installers | Recognized archives in Windows RCDATA resources, including VirtualBox MSI and CAB payloads |
| Inno Setup | Supported versions from innoextract and Inno Unpacker, including the tested 6.4 format |
| Electron | Packaged JavaScript and resources from unpacked folders or ASAR files |
| Native EXE or DLL | Available PE metadata and on-demand Ghidra pseudocode |
| PyInstaller | Top-level package members, marshaled application bytecode, and the original PYZ archive |

Generated C# and C-like pseudocode can differ from the original source. The workspace lives under `%LOCALAPPDATA%\ExeWorkbench\Workspaces`. Standard archives have limits of 15,000 entries, 512 MiB per member and 1 GiB of extracted files. Inno Unpacker supports up to 50,000 entries and 2 GiB. Recursive extraction is bounded by depth, workspace size, and package count. The REA certificate reader accepts inputs up to 512 MiB. The editor supports editing files up to 4 MiB and shows a read-only prefix for larger text files.

## Build locally

The published x64 EXE runs with the .NET 10 Desktop Runtime. The SDK is required to build.

```powershell
dotnet publish ./src/ExeWorkbench/ExeWorkbench.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=embedded -o ./artifacts/ExeWorkbench-v2.8-win-x64
```

Install [7-Zip](https://www.7-zip.org/) for archive and MSI extraction. The other tools can be installed per user. ScanCode needs Python, and the setup places a compatible Node.js build alongside REA. Basic .NET decompilation, available installer extraction, and notice discovery also work with the optional report engines absent.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ./tools/Install-Engines.ps1
```

The integrations use [ILSpy](https://github.com/icsharpcode/ILSpy), [AvalonEdit](https://github.com/icsharpcode/AvalonEdit), [REA](https://github.com/morluto/rea), [Detect It Easy](https://github.com/horsicq/Detect-It-Easy), [7-Zip](https://github.com/ip7z/7zip), [innoextract](https://github.com/dscharrer/innoextract), and [ScanCode Toolkit](https://github.com/aboutcode-org/scancode-toolkit). The setup script downloads dependencies. Opening and scanning a file does not upload it.

V2 adds [Inno Unpacker](https://github.com/jrathlev/InnoUnpacker-Windows-GUI), [Electron ASAR](https://github.com/electron/asar), [Prettier](https://github.com/prettier/prettier), [pefile](https://github.com/erocarrera/pefile), [Ghidra](https://github.com/NationalSecurityAgency/ghidra), and [PyInstaller Extractor](https://github.com/extremecoders-re/pyinstxtractor). The setup process installs a local JDK for Ghidra.

## Verify

Run `./tests/Smoke/Test-Workspace.ps1` with the local engines installed. It builds the sample .NET app and an MSI fixture, then checks EXE and DLL recovery, bundle extraction, MSI file naming, license evidence, archive path containment, and saving and exporting edits.
