// Single-instance lock (review #2 B28): two concurrent uploader runs can
// both read Pending and both publish (the ExistingId check cannot help —
// neither has saved an id yet). A FileStream opened with FileShare.None is
// held for the whole run; a second process gets an IOException and exits
// without touching anything. The lock is kernel-held (flock on Unix), so a
// killed run releases it automatically; the lock file itself is left
// behind and re-used by the next run.
//
// L1 (failure-logging plan): the holder writes its pid + start time into a
// sidecar file (<lock>.holder) on acquire, so a bounced run can name the
// holder (pid + age) instead of logging a bare "another run is active".
// The info lives in a sidecar, not in the lock file itself: on this
// runtime .NET enforces FileShare on EVERY open mode, so the lock file is
// unreadable while held (verified 2026-11-26: a FileShare.ReadWrite open
// throws IOException while the holder holds FileShare.None). The sidecar
// is a plain file, so ReadHolder can read it while the lock is held. A
// stale sidecar (holder killed) is only ever read after a failed acquire
// — i.e. while the lock IS held — and the current holder overwrites it on
// acquire; ReadHolder additionally checks the pid is still alive, so a
// stale record degrades to "holder info unavailable" instead of naming a
// dead pid.
namespace GiggleGarden.Uploader;

/// <summary>Who holds the uploader lock, and since when.</summary>
public sealed record LockHolderInfo(int Pid, DateTimeOffset StartedUtc);

sealed class SingleInstanceLock : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _holderPath;

    private SingleInstanceLock(FileStream stream, string holderPath)
    {
        _stream = stream;
        _holderPath = holderPath;
    }

    private static string HolderPath(string lockPath) => lockPath + ".holder";

    // Returns null when another process already holds the lock.
    public static SingleInstanceLock? TryAcquire(string lockPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(lockPath));
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            // Best-effort holder info: if this write fails, the lock itself
            // is still held and the run proceeds — the pid/age line is
            // diagnostic, not load-bearing, so it must never lose the lock.
            try
            {
                File.WriteAllText(HolderPath(lockPath),
                    $"pid={Environment.ProcessId}\nstarted={DateTimeOffset.UtcNow:O}\n");
            }
            catch (Exception)
            {
                // Holder info unwritable (disk full, read-only dir): the
                // lock is still valid; ReadHolder falls back to null and
                // the bounce log says "holder info unavailable".
            }
            return new SingleInstanceLock(stream, HolderPath(lockPath));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Reads the holder info written by TryAcquire. Returns null when the
    // file is missing, unreadable, holds no parseable holder line, or the
    // recorded pid is no longer alive (stale record from a killed holder).
    public static LockHolderInfo? ReadHolder(string lockPath)
    {
        try
        {
            int? pid = null;
            DateTimeOffset? started = null;
            foreach (var line in File.ReadAllLines(HolderPath(lockPath)))
            {
                if (line.StartsWith("pid=", StringComparison.Ordinal) && int.TryParse(line[4..], out var p))
                    pid = p;
                if (line.StartsWith("started=", StringComparison.Ordinal) && DateTimeOffset.TryParse(line[8..], out var s))
                    started = s;
            }
            if (pid is null || started is null)
                return null;
            // A pid recorded by a holder that has since died (killed run)
            // must not be reported as the current holder.
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pid.Value);
                _ = proc.Id;
            }
            catch (ArgumentException)
            {
                return null;
            }
            return new LockHolderInfo(pid.Value, started.Value);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
        try { File.Delete(_holderPath); } catch (Exception) { /* best-effort cleanup */ }
    }
}
