// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;

namespace Progmasoft.Tazel.Project;

/// <summary>
/// Copies a file by cloning it where the file system can (a reflink: the copy shares the original's blocks until one
/// of them is written), and by an ordinary copy everywhere else. A clone is safe for build outputs: writing to the copy
/// never changes the original, which is why hard links are never used instead.
/// </summary>
/// <remarks>
/// Linux uses <c>ioctl(FICLONE)</c> (Btrfs, XFS with reflink, bcachefs) and macOS <c>clonefile</c> (APFS). Windows
/// block cloning (ReFS, Dev Drive) is not wired yet, so Windows copies. A file system that refused a clone once is not
/// asked again during this process.
/// </remarks>
public static partial class FileClone
{
    /// <summary>Files smaller than this are copied: for them a copy costs less than the clone attempt.</summary>
    public static long Threshold { get; } = 64 * 1024;

    private const uint FiClone = 0x40049409;
    private const int OCreat = 0x40;
    private const int OWronly = 0x01;
    private const int OExcl = 0x80;
    private const int ORdonly = 0x00;

    private static readonly ConcurrentDictionary<string, bool> Refused = new(StringComparer.Ordinal);

    /// <summary>How a file was copied.</summary>
    public enum Result
    {
        /// <summary>Cloned: the copy shares the original's blocks.</summary>
        Cloned,

        /// <summary>Copied byte by byte.</summary>
        Copied,
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="destination"/>, which must not exist; clones it when it is
    /// at least <see cref="Threshold"/> bytes and the file system allows.
    /// </summary>
    public static Result Copy(string source, string destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        var length = new FileInfo(source).Length;
        if (length >= Threshold && TryClone(source, destination))
        {
            return Result.Cloned;
        }

        File.Copy(source, destination);
        return Result.Copied;
    }

    private static bool TryClone(string source, string destination)
    {
        var volume = Path.GetPathRoot(Path.GetFullPath(destination)) ?? "";
        var key = $"{volume}|{Path.GetDirectoryName(Path.GetFullPath(destination))}";
        if (Refused.ContainsKey(key))
        {
            return false;
        }

        bool cloned;
        try
        {
            cloned = OperatingSystem.IsLinux() ? CloneLinux(source, destination)
                : OperatingSystem.IsMacOS() && CloneMacOS(source, destination);
        }
        catch (DllNotFoundException)
        {
            cloned = false;
        }
        catch (EntryPointNotFoundException)
        {
            cloned = false;
        }

        if (!cloned)
        {
            Refused[key] = true;
            if (File.Exists(destination) && new FileInfo(destination).Length == 0)
            {
                // A failed FICLONE leaves the empty file it opened; the ordinary copy needs the path free.
                File.Delete(destination);
            }
        }

        return cloned;
    }

    private static bool CloneLinux(string source, string destination)
    {
        var from = Open(source, ORdonly, 0);
        if (from < 0)
        {
            return false;
        }

        try
        {
            var to = Open(destination, OWronly | OCreat | OExcl, Convert.ToInt32("644", 8));
            if (to < 0)
            {
                return false;
            }

            try
            {
                return Ioctl(to, FiClone, from) == 0;
            }
            finally
            {
                _ = Close(to);
            }
        }
        finally
        {
            _ = Close(from);
        }
    }

    private static bool CloneMacOS(string source, string destination) => CloneFile(source, destination, 0) == 0;

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags, int mode);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(int fd, uint request, int argument);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);

    [LibraryImport("libc", EntryPoint = "clonefile", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int CloneFile(string source, string destination, uint flags);
}
