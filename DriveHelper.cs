using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BTSSimpleBackup;

/// <param name="NetworkPath">The \\server\share path behind a mapped network drive. Empty for USB and other local drives.</param>
internal sealed record DriveEntry(string Root, string Label, uint Serial, long TotalBytes, long FreeBytes, DriveType Type, string NetworkPath = "")
{
    public bool IsNetwork => !string.IsNullOrEmpty(NetworkPath);

    /// <summary>True when the path is on this backup drive (also recognises the \\server\share form of a mapped drive).</summary>
    public bool Contains(string path)
    {
        if (path.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) return true;
        if (!IsNetwork) return false;
        var unc = NetworkPath.TrimEnd('\\');
        return path.Equals(unc, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(unc + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString()
    {
        var space = TotalBytes > 0 ? $"  -  {FileSize.Bytes(FreeBytes)} free of {FileSize.Bytes(TotalBytes)}" : "";
        if (IsNetwork)
            return $"Network drive {Root.TrimEnd('\\')}  ({NetworkPath}){space}";

        var name = string.IsNullOrWhiteSpace(Label) ? "Removable drive" : Label;
        return $"{name} ({Root.TrimEnd('\\')}){space}";
    }
}

internal static class DriveHelper
{
    /// <summary>
    /// How long to wait for a network drive to answer. A switched-off NAS can make Windows wait half a minute,
    /// and the window must never freeze that long.
    /// </summary>
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(5);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string root, StringBuilder? volName, int volNameSize,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder? fsName, int fsNameSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeToCaller, out ulong total, out ulong totalFree);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnectionW(string localName, StringBuilder remoteName, ref int length);

    public static uint GetSerial(string root)
    {
        return GetVolumeInformationW(root, null, 0, out var serial, out _, out _, null, 0) ? serial : 0;
    }

    /// <summary>Free space for a drive letter or a \\server\share path (works for both, unlike DriveInfo). Null if unknown.</summary>
    public static long? TryGetFreeBytes(string root)
    {
        return TryGetSpace(root, out _, out var free) ? free : null;
    }

    private static bool TryGetSpace(string root, out long total, out long free)
    {
        total = 0; free = 0;
        try
        {
            var dir = root.EndsWith('\\') ? root : root + "\\";
            if (!GetDiskFreeSpaceExW(dir, out var freeToCaller, out var totalBytes, out _)) return false;
            // "free to caller" respects any space limit (quota) the NAS has set for this user.
            free = (long)Math.Min(freeToCaller, (ulong)long.MaxValue);
            total = (long)Math.Min(totalBytes, (ulong)long.MaxValue);
            return true;
        }
        catch { return false; }
    }

    /// <summary>USB sticks and external drives. The drive Windows is installed on is never offered, so nobody "backs up" onto the same disk.</summary>
    public static List<DriveEntry> GetLocalDrives()
    {
        var result = new List<DriveEntry>();
        var systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";

        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                if (d.DriveType is not (DriveType.Removable or DriveType.Fixed)) continue;
                if (string.Equals(d.Name, systemRoot, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(new DriveEntry(d.Name, d.VolumeLabel, GetSerial(d.Name), d.TotalSize, d.AvailableFreeSpace, d.DriveType));
            }
            catch { /* drive vanished while we looked */ }
        }
        return result;
    }

    /// <summary>True if Windows has any mapped network drive letters at all (a quick check that never touches the network).</summary>
    public static bool HasNetworkDrives()
    {
        try { return DriveInfo.GetDrives().Any(d => d.DriveType == DriveType.Network); }
        catch { return false; }
    }

    /// <summary>
    /// Mapped network drives (for example a NAS mapped as Z:) that answer right now.
    /// All drives are checked at the same time, with an overall time limit, because an unreachable one can be very slow.
    /// </summary>
    public static List<DriveEntry> GetNetworkDrives()
    {
        var roots = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
                if (d.DriveType == DriveType.Network) roots.Add(d.Name);
        }
        catch { }

        var tasks = roots.Select(r => Task.Run(() => ProbeNetworkDrive(r))).ToList();
        var result = new List<DriveEntry>();
        var watch = Stopwatch.StartNew();
        foreach (var t in tasks)
        {
            var left = NetworkTimeout - watch.Elapsed;
            try
            {
                bool done = t.IsCompleted || (left > TimeSpan.Zero && t.Wait(left));
                if (done && t.IsCompletedSuccessfully && t.Result != null) result.Add(t.Result);
            }
            catch { }
        }
        return result;
    }

    private static DriveEntry? ProbeNetworkDrive(string root)
    {
        try
        {
            var unc = GetUncPath(root);
            if (string.IsNullOrEmpty(unc)) return null;
            if (!Directory.Exists(root)) return null;   // disconnected, switched off or needs a sign-in
            TryGetSpace(root, out var total, out var free);
            var share = Path.GetFileName(unc);
            return new DriveEntry(root, string.IsNullOrEmpty(share) ? unc : share, 0, total, free, DriveType.Network, unc);
        }
        catch { return null; }
    }

    /// <summary>The \\server\share behind a mapped drive letter such as "Z:\", or null.</summary>
    private static string? GetUncPath(string root)
    {
        var letter = root.TrimEnd('\\');
        var sb = new StringBuilder(1024);
        int len = sb.Capacity;
        return WNetGetConnectionW(letter, sb, ref len) == 0 ? sb.ToString().TrimEnd('\\') : null;
    }

    /// <summary>
    /// Opens the share directly by its \\server\share name. Used when the drive letter isn't connected yet
    /// (right after signing in to Windows) or has been given a different letter.
    /// </summary>
    private static DriveEntry? ProbeUnc(string unc)
    {
        try
        {
            var root = unc + "\\";
            if (!Directory.Exists(root)) return null;
            TryGetSpace(root, out var total, out var free);
            var share = Path.GetFileName(unc);
            return new DriveEntry(root, string.IsNullOrEmpty(share) ? unc : share, 0, total, free, DriveType.Network, unc);
        }
        catch { return null; }
    }

    private static T? RunWithTimeout<T>(Func<T?> work, TimeSpan timeout) where T : class
    {
        var task = Task.Run(work);
        try { return task.Wait(timeout) ? task.Result : null; }
        catch { return null; }
    }

    /// <summary>
    /// Finds the saved backup drive.
    /// A USB drive is found by its volume serial number; the label is used only when no serial number could be read,
    /// so a different stick that happens to be called "BACKUP" is never picked by mistake.
    /// A network drive is found by its \\server\share path, because the drive letter can change and a NAS has no useful serial number.
    /// USB users never wait on the network, and network users never wait on USB.
    /// </summary>
    public static DriveEntry? FindSavedDrive(Settings s)
    {
        if (s.IsNetworkTarget)
        {
            var wanted = s.NetworkPath.TrimEnd('\\');
            var mapped = GetNetworkDrives().FirstOrDefault(d => string.Equals(d.NetworkPath, wanted, StringComparison.OrdinalIgnoreCase));
            return mapped ?? RunWithTimeout(() => ProbeUnc(wanted), NetworkTimeout);
        }

        var drives = GetLocalDrives();
        if (s.DriveSerial != 0)
            return drives.FirstOrDefault(d => d.Serial == s.DriveSerial);
        if (!string.IsNullOrWhiteSpace(s.DriveLabel))
            return drives.FirstOrDefault(d => string.Equals(d.Label, s.DriveLabel, StringComparison.OrdinalIgnoreCase));
        return null;
    }
}

internal static class FileSize
{
    public static string Bytes(long b)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} {units[i]}" : $"{v:0.#} {units[i]}";
    }
}
