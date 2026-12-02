// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Z3;

namespace Progmasoft.Tazel.Lock;

/// <summary>
/// Registers a <see cref="NativeLibrary"/> fallback resolver for <c>Microsoft.Z3</c> so Tazel can load the system
/// <c>libz3</c> shared library on platforms where the official NuGet package does not bundle a native binary
/// (Linux, macOS arm64, FreeBSD/OpenBSD/NetBSD).
/// </summary>
internal static class Z3NativeLibrary
{
    private static int _initialized;

    private static readonly string[] LinuxAndBsdCandidates =
    [
        "libz3.so.4",
        "libz3.so",
        "/usr/lib/x86_64-linux-gnu/libz3.so.4",
        "/usr/lib/aarch64-linux-gnu/libz3.so.4",
        "/usr/lib/libz3.so.4",
        "/usr/lib/libz3.so",
        "/usr/local/lib/libz3.so",
    ];

    private static readonly string[] MacOsCandidates =
    [
        "/opt/homebrew/lib/libz3.dylib",
        "/usr/local/lib/libz3.dylib",
        "libz3.dylib",
    ];

    internal static void EnsureInitialized()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(Context).Assembly, Resolve);
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!libraryName.Contains("z3", StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var handle))
        {
            return handle;
        }

        var candidates = OperatingSystem.IsMacOS()
            ? MacOsCandidates
            : OperatingSystem.IsWindows()
                ? Array.Empty<string>()
                : LinuxAndBsdCandidates;

        foreach (var candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, out handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero;
    }
}
