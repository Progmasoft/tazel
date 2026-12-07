// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.PluginHost;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary>
/// Implements <c>tazel plugins trust</c>, <c>untrust</c> and <c>trusted</c>: the user's trust policy, which a plugin
/// must be in, by the SHA-256 of its exact archive, before tazel-plugin-host loads it. Nothing here runs a plugin.
/// </summary>
internal sealed class PluginsCommands(Reporter reporter, string workingDirectory)
{
    /// <summary>Runs <paramref name="command"/>; the result is the exit status of tazel.</summary>
    public int Run(PluginsCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            return command.Action switch
            {
                "trust" => Trust(command.Argument!, command.AllowPrograms),
                "untrust" => Untrust(command.Argument!),
                _ => Trusted(),
            };
        }
        catch (PluginTrustException error)
        {
            reporter.Error(ErrorCodes.Project, error.Message);
            return 1;
        }
        catch (ProjectException error)
        {
            reporter.Error(ErrorCodes.Project, error.Message);
            return 1;
        }
    }

    private int Trust(string path, bool allowPrograms)
    {
        var archive = Path.GetFullPath(Path.Combine(workingDirectory, path));
        if (!File.Exists(archive))
        {
            reporter.Error(ErrorCodes.Project, $"{path} is not a file");
            return 1;
        }

        var (manifest, sha256) = PluginPackages.Inspect(archive, path);
        var capabilities = allowPrograms ? PluginCapabilities.RunPrograms : PluginCapabilities.None;
        var id = $"{manifest.Group}.{manifest.Name}";
        PluginTrust.Trust(new TrustedPlugin(sha256, id, manifest.Version, capabilities));
        reporter.Success($"trusted {id} {manifest.Version} ({sha256[..16]}), which may {(allowPrograms
            ? "run programs through Tazel"
            : "declare steps and write their files, and run no programs")}; without the MicroVM a plugin is not isolated " +
            "and runs with your permissions");
        return 0;
    }

    private int Untrust(string idOrSha256)
    {
        var removed = PluginTrust.Untrust(idOrSha256);
        if (removed.Count == 0)
        {
            reporter.Error(ErrorCodes.Project, $"no trusted plugin is {idOrSha256}");
            return 1;
        }

        foreach (var entry in removed)
        {
            reporter.Success($"stopped trusting {entry.Id} {entry.Version} ({entry.Sha256[..16]})");
        }

        return 0;
    }

    private int Trusted()
    {
        var entries = PluginTrust.List();
        if (entries.Count == 0)
        {
            reporter.Status("no plugin is trusted; tazel plugins trust <archive> trusts one");
            return 0;
        }

        foreach (var entry in entries.OrderBy(entry => entry.Id, StringComparer.Ordinal))
        {
            reporter.Plain($"{entry.Id} {entry.Version} {entry.Sha256} {PluginTrust.Describe(entry.Capabilities)}");
        }

        return 0;
    }
}
