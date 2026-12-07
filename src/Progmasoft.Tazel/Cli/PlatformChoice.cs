// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Progmasoft.Tazel.Driver;
using Progmasoft.Tazel.Dsl.Common;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary>The platform a command builds for.</summary>
internal static class PlatformChoice
{
    /// <summary>
    /// The platform of a command: what <c>--platform</c> names (a built-in platform, or one the module declares, which
    /// is loaded from its BUILD.csx), else <c>platform:</c> of tazel_options.txt, else this machine's.
    /// </summary>
    public static async Task<Platform> ResolveAsync(
        BuildFlags flags, Platform? fromOptions, string workingDirectory, BuildMode mode, Version tazelVersion)
    {
        ArgumentNullException.ThrowIfNull(flags);
        if (flags.Platform is { } builtIn)
        {
            return builtIn;
        }

        return flags.PlatformName is { } name
            ? await Workspace.LoadPlatformAsync(workingDirectory, name, mode, tazelVersion).ConfigureAwait(false)
            : fromOptions ?? Host.Platform;
    }
}
