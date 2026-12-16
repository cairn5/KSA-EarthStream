# Shared helpers for the EarthStream test-profile scripts (new-test-profile.ps1, deploy-test.ps1,
# run-windowed.ps1, selftest.ps1). Dot-source it; it defines functions only and changes nothing on
# disk when loaded. Written for Windows PowerShell 5.1 as well as PowerShell 7.
#
# How KSA picks its profile folder (verified against the decompiled 2026.12.7.6067 build and
# StarMap 0.5.4): KSA itself always uses Documents\My Games\Kitten Space Agency
# (KSA.Constants.DocumentsFolderPath). StarMap.Core's DocumentsPathOverride prefixes that getter and
# returns the value after a '-InstancePath' command-line argument, else the STARMAP_INSTANCE_PATH
# environment variable. Everything profile-relative follows it: settings.toml, manifest.toml, mods\,
# logs\, saves\, exports\screenshots\, PipelineCache.bin.

Set-StrictMode -Version 2.0

$script:EsDefaultInstance = Join-Path $env:USERPROFILE 'KSA-TexProfile'
$script:EsDefaultGameDir = 'C:\Program Files\Ahwoo\Games\Kitten Space Agency'
$script:EsMarkerName = '.earthstream-test-profile'
$script:EsUtf8NoBom = New-Object System.Text.UTF8Encoding($false)

# Extra folders to treat like Documents. Only selftest.ps1 sets this, to exercise the guard on
# junctions it builds in a scratch folder without going anywhere near the real Documents.
$script:EsExtraProtectedRoots = @()

# ---------------------------------------------------------------------------------------------
# Native helpers (compiled on first use; C# 5 so Windows PowerShell 5.1's compiler accepts it)
# ---------------------------------------------------------------------------------------------

$script:EsNativeSource = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace EarthStreamTest
{
    public sealed class WindowInfo
    {
        public long Handle;
        public int ProcessId;
        public string Title;
        public string ClassName;
        public bool Visible;
        public int Left;
        public int Top;
        public int Width;
        public int Height;
    }

    public static class Native
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder path, uint size, uint flags);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>Top-level windows owned by any of the given processes.</summary>
        public static WindowInfo[] WindowsOf(int[] processIds)
        {
            HashSet<int> wanted = new HashSet<int>(processIds);
            List<WindowInfo> found = new List<WindowInfo>();
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                if (!wanted.Contains((int)pid))
                    return true;
                StringBuilder title = new StringBuilder(512);
                GetWindowTextW(hWnd, title, title.Capacity);
                StringBuilder cls = new StringBuilder(256);
                GetClassNameW(hWnd, cls, cls.Capacity);
                Rect r;
                GetWindowRect(hWnd, out r);
                WindowInfo w = new WindowInfo();
                w.Handle = hWnd.ToInt64();
                w.ProcessId = (int)pid;
                w.Title = title.ToString();
                w.ClassName = cls.ToString();
                w.Visible = IsWindowVisible(hWnd);
                w.Left = r.Left;
                w.Top = r.Top;
                w.Width = r.Right - r.Left;
                w.Height = r.Bottom - r.Top;
                found.Add(w);
                return true;
            }, IntPtr.Zero);
            return found.ToArray();
        }

        /// <summary>
        /// The path the file system really uses for an existing file or folder: junctions and
        /// symbolic links followed, 8.3 short names expanded. Null when it cannot be opened.
        /// </summary>
        public static string FinalPath(string path)
        {
            const uint FileReadAttributes = 0x80;
            const uint ShareAll = 7;
            const uint OpenExisting = 3;
            const uint BackupSemantics = 0x02000000; // needed to open a directory
            IntPtr handle = CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle == new IntPtr(-1))
                return null;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                uint n = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                if (n >= sb.Capacity)
                {
                    sb = new StringBuilder((int)n + 1);
                    n = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                }
                if (n == 0 || n >= sb.Capacity)
                    return null;
                string result = sb.ToString();
                if (result.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    return @"\\" + result.Substring(8);
                if (result.StartsWith(@"\\?\", StringComparison.Ordinal))
                    return result.Substring(4);
                return result;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    /// <summary>
    /// Streams a child's stdout and stderr to a file as the lines arrive (so a killed run still has its
    /// console log), keeps the last lines in memory, remembers the last line carrying a marker (the
    /// driver's prefix) and collects lines that contain any of the watch fragments.
    /// Events arrive on thread-pool threads, which is why this is C# and not a PowerShell handler.
    /// </summary>
    public sealed class LineSink : IDisposable
    {
        private const int TailSize = 200;
        private const int MaxFlagged = 100;

        private readonly object _gate = new object();
        private readonly StreamWriter _writer;
        private readonly Queue<string> _tail = new Queue<string>();
        private readonly List<string> _flagged = new List<string>();
        private readonly string[] _watch;
        private readonly string _marker;
        private string _lastMarked;
        private long _lines;
        private DateTime _lastLineUtc = DateTime.UtcNow;
        private bool _closed;

        public LineSink(string path, string marker, string[] watchFragments)
        {
            FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _writer = new StreamWriter(stream, new UTF8Encoding(false));
            _writer.AutoFlush = true;
            _marker = marker ?? "";
            _watch = watchFragments ?? new string[0];
        }

        public void Attach(Process process)
        {
            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e) { Add(e.Data, ""); };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e) { Add(e.Data, "[stderr] "); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        public void Add(string line, string prefix)
        {
            if (line == null)
                return;
            string text = prefix + line;
            lock (_gate)
            {
                if (_closed)
                    return;
                _lines++;
                _lastLineUtc = DateTime.UtcNow;
                try
                {
                    _writer.WriteLine(text);
                }
                catch (IOException)
                {
                }
                _tail.Enqueue(text);
                while (_tail.Count > TailSize)
                    _tail.Dequeue();
                if (_marker.Length > 0 && text.IndexOf(_marker, StringComparison.Ordinal) >= 0)
                    _lastMarked = text;
                if (_flagged.Count < MaxFlagged)
                {
                    foreach (string w in _watch)
                    {
                        if (w.Length > 0 && text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _flagged.Add(text);
                            break;
                        }
                    }
                }
            }
        }

        public long LineCount { get { lock (_gate) { return _lines; } } }

        public double SecondsSinceLastLine { get { lock (_gate) { return (DateTime.UtcNow - _lastLineUtc).TotalSeconds; } } }

        public string LastMarkedLine { get { lock (_gate) { return _lastMarked; } } }

        public string[] Tail(int count)
        {
            lock (_gate)
            {
                string[] all = _tail.ToArray();
                int skip = Math.Max(0, all.Length - count);
                string[] result = new string[all.Length - skip];
                Array.Copy(all, skip, result, 0, result.Length);
                return result;
            }
        }

        public string[] Flagged() { lock (_gate) { return _flagged.ToArray(); } }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_closed)
                    return;
                _closed = true;
                _writer.Dispose();
            }
        }
    }
}
'@

function Initialize-EsNative {
    if (-not ('EarthStreamTest.Native' -as [type])) {
        Add-Type -TypeDefinition $script:EsNativeSource -Language CSharp
    }
}

# ---------------------------------------------------------------------------------------------
# Paths and the profile guard
# ---------------------------------------------------------------------------------------------

function Get-EsFullPath([string]$Path) {
    return [IO.Path]::GetFullPath($Path).TrimEnd('\', '/')
}

# The path as the file system resolves it: the longest existing prefix goes through
# GetFinalPathNameByHandle (junctions, symlinks and 8.3 names resolved), and the part that does not
# exist yet is appended unchanged. A path whose existing part cannot be opened stays as GetFullPath
# gives it.
function Resolve-EsRealPath([string]$Path) {
    Initialize-EsNative
    $full = Get-EsFullPath $Path
    $existing = $full
    $rest = New-Object System.Collections.Generic.List[string]
    while ($existing -and -not (Test-Path -LiteralPath $existing)) {
        $leaf = Split-Path -Leaf $existing
        $parent = Split-Path -Parent $existing
        if (-not $parent -or $parent -eq $existing) { $existing = ''; break }
        $rest.Insert(0, $leaf)
        $existing = $parent
    }
    if (-not $existing) { return $full }
    $real = [EarthStreamTest.Native]::FinalPath($existing)
    if (-not $real) { $real = $existing }
    foreach ($part in $rest) { $real = Join-Path $real $part }
    return $real.TrimEnd('\', '/')
}

# True when $Path is $Root or inside it, compared as whole path segments (so C:\Users\me\Docs2 is
# not "under" C:\Users\me\Docs). Both sides are compared as given; resolve them first.
function Test-EsSameOrUnder([string]$Path, [string]$Root) {
    if ([string]::IsNullOrWhiteSpace($Path) -or [string]::IsNullOrWhiteSpace($Root)) { return $false }
    $p = $Path.TrimEnd('\', '/')
    $r = $Root.TrimEnd('\', '/')
    if ($p.Equals($r, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    return $p.StartsWith($r + '\', [StringComparison]::OrdinalIgnoreCase)
}

# Like Test-EsSameOrUnder, but on full paths with links resolved on both sides as well as without,
# so neither a junction, an 8.3 name nor '..' can hide where a path really is.
function Test-EsPathUnder([string]$Path, [string]$Root) {
    if ([string]::IsNullOrWhiteSpace($Path) -or [string]::IsNullOrWhiteSpace($Root)) { return $false }
    $paths = @((Get-EsFullPath $Path), (Resolve-EsRealPath $Path))
    $roots = @((Get-EsFullPath $Root), (Resolve-EsRealPath $Root))
    foreach ($p in $paths) {
        foreach ($r in $roots) {
            if (Test-EsSameOrUnder $p $r) { return $true }
        }
    }
    return $false
}

# Folders a test profile (and anything deployed into it) must never be in, each with a reason.
# Documents is taken from every place it can come from (the known folder, which OneDrive may have
# redirected, the plain %USERPROFILE%\Documents and the OneDrive copies), because KSA's real profile
# lives under whichever of them the shell reports.
function Get-EsProtectedRoots {
    $roots = New-Object System.Collections.Generic.List[object]
    $docs = @([Environment]::GetFolderPath('MyDocuments'))
    if ($env:USERPROFILE) { $docs += (Join-Path $env:USERPROFILE 'Documents') }
    foreach ($var in @('OneDrive', 'OneDriveConsumer', 'OneDriveCommercial')) {
        $value = [Environment]::GetEnvironmentVariable($var)
        if ($value) { $docs += (Join-Path $value 'Documents') }
    }
    $pairs = @()
    foreach ($d in $docs) { $pairs += ,@($d, 'it is under Documents, where the real KSA profile lives') }
    foreach ($extra in @($script:EsExtraProtectedRoots)) { $pairs += ,@($extra, 'it is a protected folder') }
    $pairs += ,@($script:EsDefaultGameDir, 'it is inside the game install')
    $pairs += ,@(${env:ProgramFiles}, 'it is under Program Files')
    $pairs += ,@(${env:ProgramFiles(x86)}, 'it is under Program Files (x86)')
    foreach ($pair in $pairs) {
        if (-not [string]::IsNullOrWhiteSpace($pair[0])) {
            $roots.Add([pscustomobject]@{ Path = $pair[0]; Why = $pair[1] })
        }
    }
    return ,$roots
}

# Refuses any instance path that could be Oliver's real profile or the game install. The path and
# every protected root are compared by full path, with links resolved, never by substring.
function Assert-EsSafeInstancePath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'No instance path given.' }
    $full = Get-EsFullPath $Path
    $real = Resolve-EsRealPath $Path
    foreach ($candidate in @($full, $real)) {
        if ($candidate.Length -le 3 -or $candidate -match '^\\\\[^\\]+\\[^\\]+$') {
            throw "Refusing a drive or share root as a game profile: $candidate"
        }
    }
    foreach ($root in (Get-EsProtectedRoots)) {
        if (Test-EsPathUnder $full $root.Path) {
            $shown = if ($real -ine $full) { "$full (really $real)" } else { $full }
            throw "Refusing $shown : $($root.Why) ($($root.Path))."
        }
    }
    return $full
}

# The marker file proves a folder was made by new-test-profile.ps1, so deploy/run never write into an
# arbitrary folder someone mistyped.
function Assert-EsTestProfile([string]$InstancePath) {
    $full = Assert-EsSafeInstancePath $InstancePath
    if (-not (Test-Path -LiteralPath (Join-Path $full $script:EsMarkerName))) {
        throw "$full is not an EarthStream test profile (no $script:EsMarkerName). Create it with scripts\new-test-profile.ps1 first."
    }
    return $full
}

function Test-EsReparsePoint([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    $item = Get-Item -LiteralPath $Path -Force
    return [bool]($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
}

# ---------------------------------------------------------------------------------------------
# Processes and windows
# ---------------------------------------------------------------------------------------------

# Game processes that could hold the profile or the deployed DLLs. StarMap hosts KSA in-process, so
# a modded run shows up as StarMap; a plain launch as KSA.
function Get-EsGameProcesses {
    return @(Get-Process -Name 'StarMap', 'KSA' -ErrorAction SilentlyContinue)
}

function Assert-EsGameNotRunning([string]$Action) {
    $running = @(Get-EsGameProcesses)
    if ($running.Count -gt 0) {
        $list = ($running | ForEach-Object { "$($_.ProcessName).exe pid $($_.Id)" }) -join ', '
        throw "The game is running ($list). Close it before you $Action."
    }
}

# The process and everything it started, deepest first. A child must have been created after its
# parent: Windows reuses process ids, and an older process whose parent id merely matches is not ours.
function Get-EsProcessTree([int]$RootId) {
    $all = @(Get-CimInstance -ClassName Win32_Process -Property ProcessId, ParentProcessId, CreationDate, Name -ErrorAction Stop)
    $root = $all | Where-Object { $_.ProcessId -eq $RootId } | Select-Object -First 1
    if (-not $root) { return @() }
    $tree = New-Object System.Collections.Generic.List[object]
    $ids = @{}
    $first = [pscustomobject]@{ Id = [int]$root.ProcessId; ParentId = [int]$root.ParentProcessId; Name = $root.Name; Depth = 0; Created = $root.CreationDate }
    $tree.Add($first)
    $ids[$first.Id] = $true
    $queue = New-Object System.Collections.Generic.Queue[object]
    $queue.Enqueue($first)
    while ($queue.Count -gt 0) {
        $parent = $queue.Dequeue()
        foreach ($p in $all) {
            if ($p.ParentProcessId -ne $parent.Id -or $ids.ContainsKey([int]$p.ProcessId)) { continue }
            if ($null -ne $p.CreationDate -and $null -ne $parent.Created -and $p.CreationDate -lt $parent.Created) { continue }
            $node = [pscustomobject]@{ Id = [int]$p.ProcessId; ParentId = [int]$p.ParentProcessId; Name = $p.Name; Depth = $parent.Depth + 1; Created = $p.CreationDate }
            $tree.Add($node)
            $ids[$node.Id] = $true
            $queue.Enqueue($node)
        }
    }
    return @($tree | Sort-Object -Property Depth -Descending)
}

# Kills the tree rooted at $RootId and nothing else: descendants first, the root last. Returns what
# it killed ("name pid N").
function Stop-EsProcessTree([int]$RootId) {
    $killed = @()
    $tree = @()
    try { $tree = @(Get-EsProcessTree $RootId) } catch { Write-Host "Could not list the process tree of pid ${RootId}: $($_.Exception.Message)" }
    if ($tree.Count -eq 0) { $tree = @([pscustomobject]@{ Id = $RootId; Name = '?'; Depth = 0 }) }
    foreach ($node in $tree) {
        try {
            $p = Get-Process -Id $node.Id -ErrorAction Stop
            $p.Kill()
            $killed += "$($node.Name) pid $($node.Id)"
        } catch {
            # Already gone: nothing to do.
        }
    }
    return $killed
}

# Top-level windows of a set of processes (title, class, visibility, size).
function Get-EsWindows([int[]]$ProcessIds) {
    Initialize-EsNative
    if (-not $ProcessIds -or $ProcessIds.Count -eq 0) { return @() }
    return @([EarthStreamTest.Native]::WindowsOf($ProcessIds))
}

# Saves one window's own pixels (PrintWindow with PW_RENDERFULLCONTENT), never the screen around it.
function Save-EsWindowImage($Window, [string]$Path) {
    Initialize-EsNative
    Add-Type -AssemblyName System.Drawing
    if ($Window.Width -le 0 -or $Window.Height -le 0) { return $false }
    $bmp = New-Object System.Drawing.Bitmap($Window.Width, $Window.Height)
    try {
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        try { $ok = [EarthStreamTest.Native]::PrintWindow([IntPtr]$Window.Handle, $hdc, 2) }
        finally { $g.ReleaseHdc($hdc); $g.Dispose() }
        if ($ok) { $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png) }
        return [bool]$ok
    } finally {
        $bmp.Dispose()
    }
}

# ---------------------------------------------------------------------------------------------
# Files
# ---------------------------------------------------------------------------------------------

# Property of a ConvertFrom-Json object, or $null when absent (strict mode throws on a missing one,
# and the driver omits null fields).
function Get-EsProp($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $prop = $Object.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $null }
    return $prop.Value
}

function Write-EsTextFile([string]$Path, [string]$Text) {
    # UTF-8 without BOM, like the game's own writers (Set-Content -Encoding utf8 adds a BOM in 5.1).
    [IO.File]::WriteAllText($Path, $Text, $script:EsUtf8NoBom)
}

# Reads a file another process may be writing (or renaming over), without blocking that process:
# the share mode allows its writes and its delete/rename.
function Read-EsSharedText([string]$Path) {
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $fs = New-Object IO.FileStream($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try {
        $reader = New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)
        return $reader.ReadToEnd()
    } finally {
        $fs.Dispose()
    }
}

# driver-result.json as an object, or $null when it is missing or unreadable at this instant.
function Read-EsDriverResult([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    try { return (Read-EsSharedText $Path | ConvertFrom-Json) } catch { return $null }
}

# Copies a file the game still has open for writing (Copy-Item refuses those).
function Copy-EsSharedFile([string]$Source, [string]$Destination) {
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $in = New-Object IO.FileStream($Source, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
    try {
        $out = New-Object IO.FileStream($Destination, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::Read)
        try { $in.CopyTo($out) } finally { $out.Dispose() }
    } finally {
        $in.Dispose()
    }
}

# ---------------------------------------------------------------------------------------------
# Mods and the manifest
# ---------------------------------------------------------------------------------------------

# The mod id is the folder name under mods\. Prefer the 'name' in mod.toml (our mods keep the two
# equal), fall back to the source folder's own name.
function Get-EsModId([string]$ModDir) {
    $toml = Join-Path $ModDir 'mod.toml'
    if (-not (Test-Path -LiteralPath $toml)) { throw "$ModDir has no mod.toml, so it is not a KSA mod folder." }
    foreach ($line in [IO.File]::ReadAllLines($toml)) {
        $t = $line.Trim()
        if ($t.StartsWith('[')) { break }  # only top-level keys
        if ($t -match '^name\s*=\s*"([^"]+)"') { return $Matches[1] }
    }
    return Split-Path -Leaf (Get-EsFullPath $ModDir)
}

function Assert-EsModId([string]$Id) {
    if ([string]::IsNullOrWhiteSpace($Id) -or $Id -in @('.', '..') -or $Id -match '[\\/]' -or
        $Id.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
        throw "'$Id' is not usable as a mod folder name."
    }
}

# manifest.toml as the game writes it (ModManifest.Save): repeated [[mods]] tables with id and enabled.
function Read-EsManifest([string]$Path) {
    $entries = New-Object System.Collections.Generic.List[object]
    if (-not (Test-Path -LiteralPath $Path)) { return ,$entries }
    $current = $null
    foreach ($line in [IO.File]::ReadAllLines($Path)) {
        $t = $line.Trim()
        if ($t -eq '' -or $t.StartsWith('#')) { continue }
        if ($t -eq '[[mods]]') {
            $current = [pscustomobject]@{ Id = ''; Enabled = $true }
            $entries.Add($current)
            continue
        }
        if ($null -eq $current) { continue }
        if ($t -match '^id\s*=\s*"([^"]*)"') { $current.Id = $Matches[1] }
        elseif ($t -match '^enabled\s*=\s*(true|false)') { $current.Enabled = ($Matches[1] -eq 'true') }
    }
    $clean = New-Object System.Collections.Generic.List[object]
    foreach ($e in $entries) { if ($e.Id) { $clean.Add($e) } }
    return ,$clean
}

function Write-EsManifest([string]$Path, $Entries) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($e in $Entries) {
        [void]$sb.Append("[[mods]]`n")
        [void]$sb.Append("id = `"$($e.Id)`"`n")
        [void]$sb.Append("enabled = $(([string]$e.Enabled).ToLowerInvariant())`n`n")
    }
    Write-EsTextFile $Path $sb.ToString()
}

# Folder names under $Dir that hold a mod.toml: exactly what the game's ModLibrary.AddMods counts.
function Get-EsModFolders([string]$Dir) {
    if (-not $Dir -or -not (Test-Path -LiteralPath $Dir)) { return @() }
    return @(Get-ChildItem -LiteralPath $Dir -Directory -Force |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'mod.toml') } |
        ForEach-Object { $_.Name })
}

# Brings manifest.toml in line with the mod folders the game will find, so it never flags one as new.
# The game (ModLibrary.PrepareManifest/AddMods) scans <game>\Content and <profile>\mods for folders
# with a mod.toml; any folder whose name (case-sensitive) is not in the local manifest gets a "new"
# entry, and each new entry opens a blocking "MOD FOUND" popup (ConfirmMods) before the game loads,
# which would stall a scripted run. So:
# - Core first and enabled;
# - every mod folder listed; unlisted ones are added disabled, under the folder's exact name;
# - the ids in -Enable switched on, those in -Disable off, other entries keep their state;
# - entries whose folder is gone from both places are dropped (the game would drop them anyway).
# -ContentDir is the game's Content folder; folders named in its own manifest.toml are added by the
# game itself without a prompt, so only the others are listed here.
function Sync-EsManifest([string]$InstancePath, [string[]]$Enable = @(), [string[]]$Disable = @(), [string]$ContentDir = '') {
    $manifestPath = Join-Path $InstancePath 'manifest.toml'
    $old = Read-EsManifest $manifestPath

    $local = @(Get-EsModFolders (Join-Path $InstancePath 'mods'))
    $content = @(Get-EsModFolders $ContentDir)
    $sourceIds = @()
    if ($ContentDir -and (Test-Path -LiteralPath (Join-Path $ContentDir 'manifest.toml'))) {
        $sourceIds = @(Read-EsManifest (Join-Path $ContentDir 'manifest.toml') | ForEach-Object { $_.Id })
    }
    $folders = @($local) + @($content | Where-Object { $sourceIds -notcontains $_ })
    $known = @($local) + @($content)

    $result = New-Object System.Collections.Generic.List[object]
    $result.Add([pscustomobject]@{ Id = 'Core'; Enabled = $true })
    $seen = @{ 'core' = $true }

    foreach ($e in $old) {
        $key = $e.Id.ToLowerInvariant()
        if ($seen.ContainsKey($key)) { continue }
        $folder = $known | Where-Object { $_ -ieq $e.Id } | Select-Object -First 1
        if (-not $folder) { continue }
        $seen[$key] = $true
        $result.Add([pscustomobject]@{ Id = $folder; Enabled = $e.Enabled })
    }
    foreach ($f in $folders) {
        $key = $f.ToLowerInvariant()
        if ($seen.ContainsKey($key)) { continue }
        $seen[$key] = $true
        $result.Add([pscustomobject]@{ Id = $f; Enabled = $false })
    }

    foreach ($id in $Enable) {
        $hit = $result | Where-Object { $_.Id -ieq $id } | Select-Object -First 1
        if (-not $hit) { throw "Cannot enable '$id': there is no mods\$id folder with a mod.toml in $InstancePath." }
        $hit.Enabled = $true
    }
    foreach ($id in $Disable) {
        if ($id -ieq 'Core') { throw 'Core cannot be disabled.' }
        $hit = $result | Where-Object { $_.Id -ieq $id } | Select-Object -First 1
        if ($hit) { $hit.Enabled = $false }
    }

    Write-EsManifest $manifestPath $result
    return ,$result
}

# What changed between two manifest entry lists, as readable items ("+X (off)", "-Y", "X on->off").
function Compare-EsManifest($Before, $After) {
    $changes = @()
    foreach ($a in $After) {
        $b = $Before | Where-Object { $_.Id -ceq $a.Id } | Select-Object -First 1
        $state = if ($a.Enabled) { 'on' } else { 'off' }
        if (-not $b) { $changes += "+$($a.Id) ($state)"; continue }
        if ($b.Enabled -ne $a.Enabled) { $changes += "$($a.Id) $(if ($b.Enabled) { 'on' } else { 'off' })->$state" }
    }
    foreach ($b in $Before) {
        if (-not ($After | Where-Object { $_.Id -ceq $b.Id })) { $changes += "-$($b.Id)" }
    }
    return $changes
}

# Copies a built mod folder to <instance>\mods\<id>, replacing an older copy completely so no stale
# DLL survives. Returns the id. The target is checked with links resolved: a mods\ or mods\<id> that
# is a junction (say, into the real profile) is refused, never followed or emptied.
function Install-EsTestMod([string]$InstancePath, [string]$ModDir, [string]$ModId = '') {
    if (-not (Test-Path -LiteralPath $ModDir -PathType Container)) { throw "Mod folder not found: $ModDir" }
    $source = Get-EsFullPath $ModDir
    if (-not $ModId) { $ModId = Get-EsModId $source }
    Assert-EsModId $ModId
    if ($ModId -ieq 'Core') { throw "Refusing to install a mod named Core." }
    if (@(Get-ChildItem -LiteralPath $source -Filter '*.dll' -File).Count -eq 0) {
        Write-Host "Note: $source has no DLL (content-only mod?)."
    }

    $profileReal = Resolve-EsRealPath $InstancePath
    $modsDir = Join-Path $InstancePath 'mods'
    $target = Join-Path $modsDir $ModId
    foreach ($p in @($modsDir, $target)) {
        if (Test-EsReparsePoint $p) { throw "Refusing $p : it is a junction or link. Remove the link by hand if it is yours." }
    }
    $targetReal = Resolve-EsRealPath $target
    if (-not (Test-EsSameOrUnder $targetReal $profileReal)) { throw "Refusing $target : it resolves to $targetReal, outside the profile $profileReal." }
    [void](Assert-EsSafeInstancePath $target)
    if ((Test-EsPathUnder $target $source) -or (Test-EsPathUnder $source $target)) {
        throw "Source $source and target $target overlap."
    }
    New-Item -ItemType Directory -Force -Path $modsDir | Out-Null
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    Copy-Item -Path (Join-Path $source '*') -Destination $target -Recurse -Force

    $stamp = @(
        $source,
        "deployed = $((Get-Date).ToUniversalTime().ToString('u'))",
        '# Written by EarthStream deploy-test.ps1. The first line is the folder this copy came from.'
    ) -join "`n"
    Write-EsTextFile (Join-Path $target '.deployed-from') ($stamp + "`n")
    return $ModId
}

# The game install StarMap launches: GameLocation in StarMapConfig.json next to StarMap.exe, else
# the default install folder.
function Get-EsGameDir([string]$StarMapExe) {
    try {
        $config = Join-Path (Split-Path -Parent $StarMapExe) 'StarMapConfig.json'
        if (Test-Path -LiteralPath $config) {
            $location = Get-EsProp (Get-Content -LiteralPath $config -Raw | ConvertFrom-Json) 'GameLocation'
            if ($location -and (Test-Path -LiteralPath $location)) { return (Get-EsFullPath $location) }
        }
    } catch { }
    return $script:EsDefaultGameDir
}

# Sets keys of one TOML table in a deployed mod.toml (only the copy in the test profile, never the
# worktree's). $Pairs: ordered key -> already-formatted TOML value text. A key that is present in the
# table is rewritten in place (its trailing comment dropped); a missing one is added right after the
# table header. Returns the list of "key = value" lines applied.
function Set-EsModTomlKeys([string]$TomlPath, [string]$Table, $Pairs) {
    if (-not (Test-Path -LiteralPath $TomlPath -PathType Leaf)) { throw "mod.toml not found: $TomlPath" }
    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($l in [System.IO.File]::ReadAllLines($TomlPath)) { $lines.Add($l) }
    $header = -1; $end = $lines.Count
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $t = $lines[$i].Trim()
        if ($t -match '^\[\s*([^\]]+?)\s*\]$') {
            if ($header -ge 0) { $end = $i; break }
            if ($Matches[1] -eq $Table) { $header = $i }
        }
    }
    if ($header -lt 0) { throw "[$Table] not found in $TomlPath" }
    $applied = @()
    foreach ($key in $Pairs.Keys) {
        if ($key -notmatch '^[A-Za-z][A-Za-z0-9_]*$') { throw "Bad key '$key'." }
        $text = "$key = $($Pairs[$key])"
        $found = $false
        for ($i = $header + 1; $i -lt $end; $i++) {
            if ($lines[$i] -match "^\s*$([regex]::Escape($key))\s*=") { $lines[$i] = $text; $found = $true; break }
        }
        if (-not $found) { $lines.Insert($header + 1, $text); $end++ }
        $applied += $text
    }
    [System.IO.File]::WriteAllText($TomlPath, (($lines -join "`n") + "`n"), [System.Text.UTF8Encoding]::new($false))
    return $applied
}

# "key=value" from the command line -> TOML value text: true/false and numbers stay bare, inline
# tables and arrays ({...} / [...]) are passed through as written, anything else becomes a literal
# (single-quoted) string, so Windows paths keep their backslashes.
function ConvertTo-EsTomlValue([string]$Value) {
    $v = $Value.Trim()
    if ($v -match '^(true|false)$') { return $v.ToLowerInvariant() }
    if ($v -match '^-?\d+(\.\d+)?$') { return $v }
    if ($v -match '^\{.*\}$' -or $v -match '^\[.*\]$') { return $v }
    if ($v.Contains("'")) { throw "Value $v contains a single quote; not supported." }
    return "'$v'"
}
