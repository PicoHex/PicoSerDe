using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace PicoSerDe.Integration.Tests;

/// <summary>
/// A <b>cross-process</b> mutex around a nested <c>dotnet build</c>, so that two processes cannot compile
/// into the same <c>obj/</c> directory at the same time.
/// <para>
/// <b>The failure it removes.</b> <see cref="GeneratedBaselineRegenerationGateTests"/> rebuilds
/// <c>tests/FormatCapabilities.Probe</c> and <see cref="ApiSurfaceDiffCriterionTests"/> builds
/// <c>scripts/api-surface</c>. The nested build writes into the <i>built project's</i>
/// <c>obj/</c> and <c>bin/</c> — directories that carry no identity of the process that started it, because
/// every caller spells the same command line. Two such builds overlapping therefore compile into one
/// <c>*.dll</c>, and MSBuild reports <c>CS2012: Cannot open '…/obj/Debug/net11.0/…dll' for writing — The
/// process cannot access the file … because it is being used by another process</c>. Measured here (two
/// full-solution runs): six <see cref="ApiSurfaceDiffCriterionTests"/> failures, and the baseline gate dying
/// with CS2012 on <c>FormatCapabilities.Probe.dll</c>.
/// </para>
/// <para>
/// <b>Who the two processes were, and who they are now.</b> The collision was first found while this
/// solution multi-targeted <c>net10.0;net11.0</c>: <c>dotnet test PicoSerDe.slnx</c> ran every test assembly
/// once per TFM, as two processes, each running the same nested build — while <c>-f net10.0</c> and
/// <c>-f net11.0</c> on their own were each green. The repository is single-targeted now (net11.0), so that
/// particular pair cannot happen again; the exclusion stays because the <c>obj/</c> it guards is still shared
/// with every process outside this suite (a <c>dotnet build</c> in another shell, the release script, a
/// second copy of the suite, another worktree) and the cost of holding it is one uncontended file open per
/// nested build.
/// </para>
/// <para>
/// <b>Why a wait, and not "each caller builds into its own directory".</b> Redirecting the intermediate
/// output (<c>-p:BaseIntermediateOutputPath=…</c>) is the obvious other answer and it does not work here: the
/// restore's <c>project.assets.json</c> lives in <c>obj/</c>, so a relocated <c>obj/</c> needs a restore of
/// its own (the gate deliberately runs <c>--no-restore</c>, one and a half seconds on every run), and MSBuild
/// wants those properties fixed before the NuGet targets are imported — so every caller would pay a second
/// restore of the most expensive thing in the suite to avoid a wait that costs one build (measured 4–18 s for
/// the probe) and changes nothing about what either caller compares. (While the solution was multi-targeted
/// there was a second, independent reason: a per-TFM directory still meant one build per TFM.)
/// </para>
/// <para>
/// <b>Why a lock file and not a named <see cref="Mutex"/>.</b> A <see cref="Mutex"/> has thread affinity:
/// <c>WaitOne</c> and <c>ReleaseMutex</c> must run on the same thread, and a <c>Mutex</c> acquired around an
/// <c>await</c> is released on a different thread-pool thread — <c>ApplicationException: Object
/// synchronization method was called from an unsynchronized block of code</c>. A <see cref="FileStream"/>
/// opened with <see cref="FileShare.None"/> holds the same cross-process exclusion with no owner thread: it is
/// taken when the stream is opened and released when the stream is disposed, and the operating system releases
/// it if the holding process dies (so a crashed run cannot leave the suite wedged). On Windows the share mode
/// is enforced by the file system; on Unix .NET emulates <see cref="FileShare.None"/> with <c>flock</c>.
/// </para>
/// <para>
/// <b>The lock file is never deleted</b>, and that is deliberate: a waiter may already have opened the file, and
/// deleting it underneath would let a third process create a fresh file and take a "free" lock while the waiter
/// takes the old one — two holders. The file is empty apart from the holder's pid, it lives under the temp path
/// (never in the repository, so <c>git status --porcelain</c> is untouched), and it is keyed by checkout
/// <b>and</b> project (<see cref="LockPath"/>) so worktrees and unrelated projects never queue behind each
/// other.
/// </para>
/// </summary>
internal static class NestedBuildLock
{
    /// <summary>
    /// How often a waiting caller retries. Small enough that the handoff is invisible next to a build that
    /// takes seconds, large enough that a ten-minute wait costs 6000 syscalls rather than a busy loop.
    /// </summary>
    static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Where every lock file lives: one directory under the temp path, named for a reader to find.</summary>
    static readonly string LockDirectory = Path.Combine(
        Path.GetTempPath(),
        "picoserde-nested-build"
    );

    /// <summary>
    /// The lock file for "the nested build of <paramref name="projectRelativePath"/> in this checkout".
    /// <para>
    /// The identity is the checkout's full path plus the project path, case-folded and with the separator
    /// spelling normalised: Windows paths are case-insensitive, and the repository spells project paths with
    /// <c>/</c> while <see cref="Path.Combine"/> would hand back <c>\</c> — two spellings of one file must not
    /// become two locks, or the lock is decorative. It is hashed because the temp path plus a repository path
    /// is longer than a file name may be.
    /// </para>
    /// </summary>
    public static string LockPath(string root, string projectRelativePath)
    {
        var identity =
            Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + "|"
            + projectRelativePath.Replace('\\', '/');

        var digest = Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToUpperInvariant()))
        );

        return Path.Combine(LockDirectory, digest[..16] + ".lock");
    }

    /// <summary>
    /// Takes the lock, waiting up to <paramref name="timeout"/> for whoever holds it; dispose the result to
    /// release it. <paramref name="waitingFor"/> is spelled into the timeout message ("the probe rebuild the
    /// baseline gate needs"), because the reader of a stuck suite needs to know which test was in front.
    /// </summary>
    public static async Task<IDisposable> AcquireAsync(
        string root,
        string projectRelativePath,
        TimeSpan timeout,
        string waitingFor
    )
    {
        var path = LockPath(root, projectRelativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            try
            {
                return Hold(path);
            }
            catch (IOException failure)
            {
                // A share violation is the expected answer while another process builds: it means the lock is
                // working. Anything else that arrives as IOException (a full disk, a read-only temp) arrives
                // here too and is reported by the same message, with the timeout as the only unwind — which
                // is why the message carries the underlying failure.
                if (stopwatch.Elapsed >= timeout)
                {
                    throw new InvalidOperationException(
                        $"{waitingFor} waited {timeout.TotalSeconds:F0} s for {path} and never got it, so no "
                            + "nested build ran. Another test process is still holding it (its pid is in the "
                            + "file) — if nothing else is running, delete that file and run again",
                        failure
                    );
                }
            }

            await Task.Delay(PollInterval);
        }
    }

    /// <summary>
    /// Opens the lock file exclusively and stamps it with this process's id, returning the stream that
    /// <b>is</b> the lock: dispose it to release.
    /// </summary>
    static FileStream Hold(string path)
    {
        var stream = new FileStream(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 1,
            FileOptions.WriteThrough
        );

        try
        {
            var stamp = Encoding.UTF8.GetBytes($"{Environment.ProcessId}{Environment.NewLine}");

            stream.SetLength(0);
            stream.Write(stamp, 0, stamp.Length);
            stream.Flush();
        }
        catch (IOException)
        {
            // The lock is what matters, the pid is a courtesy for the next reader; a temp directory that
            // refuses a one-line write must not turn into a failed build.
        }

        return stream;
    }
}
