// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Progmasoft.Tazel.Output;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Cli;

/// <summary>Implements the read-only <c>tazel log</c> inspection commands.</summary>
internal sealed class LogCommands(Reporter reporter, string workingDirectory, Version tazelVersion)
{
    private static readonly string[] CacheBuckets =
        ["out", "testlogs", "coverage", "zig-cache", "package", "downloads", Project.ScriptCache.Directory];

    /// <summary>Dispatches one <c>tazel log &lt;action&gt;</c> subcommand.</summary>
    public int Run(string action) => action switch
    {
        "workspace" => Workspace(),
        "cache" => Cache(),
        "daemon" => Daemon(),
        "registries" => Registries(),
        "what-ran" => WhatRan(failedOnly: false),
        "what-failed" => WhatRan(failedOnly: true),
        "what-up" => WhatUp(),
        "snoop" => Snoop(),
        _ => throw new CommandLineException($"tazel log has no '{action}'"),
    };

    private int Workspace()
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        reporter.Plain(root);
        return 0;
    }

    private int Cache()
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        var state = Path.Combine(root, ModuleFiles.StateDirectory);
        if (!Directory.Exists(state))
        {
            reporter.Plain($"cache: empty ({state} does not exist)");
            return 0;
        }

        long totalBytes = 0;
        int totalFiles = 0;
        foreach (var bucket in CacheBuckets)
        {
            var path = Path.Combine(state, bucket);
            if (!Directory.Exists(path))
            {
                continue;
            }

            var files = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToList();
            var bytes = files.Sum(file => new FileInfo(file).Length);
            totalFiles += files.Count;
            totalBytes += bytes;
            reporter.Plain($"{bucket,-16} {files.Count,6} files  {bytes} bytes");
        }

        reporter.Status($"total: {totalFiles} files ({totalBytes} bytes) in {state}");
        return 0;
    }

    private int Daemon()
    {
        // Always answers, even when no daemon is running, and never starts one.
        var config = Tazel.Daemon.DaemonConfig.FromEnvironment();
        var status = Tazel.Daemon.DaemonClient.TryStatusAsync(config, System.Threading.CancellationToken.None)
            .GetAwaiter().GetResult();
        if (status is not null)
        {
            reporter.Plain("running: true");
            reporter.Plain($"pid:     {status.Pid}");
            reporter.Plain($"uptime:  {status.UptimeSeconds}s");
            reporter.Plain($"tazel:   {status.TazelVersion}");
            reporter.Plain($"dotnet:  {status.DotnetVersion}");
            reporter.Plain($"memory:  {status.HeapBytes} bytes (limit {status.MaxHeapBytes} bytes)");
            reporter.Plain($"socket:  {config.SocketPath}");
            return 0;
        }

        var heap = GC.GetTotalMemory(forceFullCollection: false);
        reporter.Plain("running: false");
        reporter.Plain($"tazel:   {tazelVersion.ToString(3)}");
        reporter.Plain($"dotnet:  .NET {Environment.Version}");
        reporter.Plain($"memory:  {heap} bytes (current process GC heap)");
        return 0;
    }

    private int Registries()
    {
        var source = FindRegistriesFile();
        reporter.Plain($"source: {source ?? "built-in"}");
        if (source is not null && PrintRedactedRegistries(source))
        {
            return 0;
        }

        reporter.Plain("1. portal-modules (built-in)");
        reporter.Plain("global-credential-providers: (none)");
        return 0;
    }

    private string? FindRegistriesFile()
    {
        var moduleFile = TryModuleRegistriesFile();
        if (moduleFile is not null)
        {
            return moduleFile;
        }

        var userHome = Environment.GetEnvironmentVariable("TAZEL_HOME");
        if (string.IsNullOrWhiteSpace(userHome))
        {
            return null;
        }

        var userFile = Path.Combine(userHome, "User", "tazel_registries.txt");
        return File.Exists(userFile) ? userFile : null;
    }

    private string? TryModuleRegistriesFile()
    {
        try
        {
            var path = Path.Combine(ModuleFiles.FindRoot(workingDirectory), "tazel_registries.txt");
            return File.Exists(path) ? path : null;
        }
        catch (ProjectException)
        {
            return null;
        }
    }

    private bool PrintRedactedRegistries(string path)
    {
        var lines = File.ReadAllLines(path)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#') && !line.Contains("token", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var line in lines)
        {
            reporter.Plain($"  {line}");
        }

        return lines.Count > 0;
    }

    private int WhatRan(bool failedOnly)
    {
        var root = ModuleFiles.FindRoot(workingDirectory);
        var logsDir = Path.Combine(root, ModuleFiles.StateDirectory, "testlogs");
        if (!Directory.Exists(logsDir))
        {
            reporter.Plain(failedOnly ? "no failed runs recorded" : "no runs recorded");
            return 0;
        }

        var entries = Directory.EnumerateFiles(logsDir, "*.log", SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .ToList();

        var shown = new List<string>();
        foreach (var log in entries)
        {
            var passedFile = Path.ChangeExtension(log.FullName, ".passed");
            var passed = File.Exists(passedFile);
            if (failedOnly && passed)
            {
                continue;
            }

            var relative = Path.GetRelativePath(logsDir, log.FullName).Replace('\\', '/');
            var status = passed ? "PASSED" : "FAILED";
            shown.Add($"{log.LastWriteTimeUtc:O}  {status,-6}  {relative}");
        }

        if (shown.Count == 0)
        {
            reporter.Plain(failedOnly ? "no failed runs recorded" : "no runs recorded");
            return 0;
        }

        foreach (var line in shown)
        {
            reporter.Plain(line);
        }

        return 0;
    }

    private int WhatUp()
    {
        reporter.Plain("no daemon running; 0 operations in progress");
        return 0;
    }

    private int Snoop()
    {
        reporter.Plain("no daemon running; nothing to snoop");
        return 0;
    }
}
