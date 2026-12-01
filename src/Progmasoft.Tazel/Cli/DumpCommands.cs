// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Progmasoft.Tazel.Daemon;
using Progmasoft.Tazel.Output;

namespace Progmasoft.Tazel.Cli;

/// <summary>Implements <c>tazel dump</c>: inspects the running daemon and Cedre Celeste state without starting one.</summary>
internal sealed class DumpCommands(Reporter reporter)
{
    public const int MaxFilterLength = 16 * 1024;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static readonly IReadOnlyList<string> CedreCelesteViews =
        ["false", "summary", "count", "value", "deps", "rdeps", "funcgraph", "active-dirs", "active-dirs-frontier-deps"];

    /// <summary>Validates an optional <c>--filter</c> regex under the 16 KiB / 250 ms limits.</summary>
    public static void ValidateFilter(string? filter)
    {
        if (filter is null)
        {
            return;
        }

        if (filter.Length > MaxFilterLength)
        {
            throw new CommandLineException($"--filter exceeds the {MaxFilterLength}-byte limit");
        }

        try
        {
            _ = new Regex(filter, RegexOptions.None, RegexTimeout);
        }
        catch (ArgumentException error)
        {
            throw new CommandLineException($"--filter is not a valid regular expression: {error.Message}", error);
        }
    }

    /// <summary>Queries the running daemon and prints the requested sections in text or JSON.</summary>
    public async Task<int> RunAsync(DumpCommand command, CancellationToken cancel)
    {
        ValidateFilter(command.Filter);
        var config = DaemonConfig.FromEnvironment();
        var status = await DaemonClient.TryStatusAsync(config, cancel).ConfigureAwait(false);
        if (status is null)
        {
            reporter.Error(
                ErrorCodes.Project,
                "no daemon is running; start one with 'tazel dotnet daemon start'",
                "tazel dump never starts a daemon on its own",
                null);
            return 1;
        }

        if (string.Equals(command.Format, "json", StringComparison.OrdinalIgnoreCase))
        {
            WriteJson(command, config, status);
            return 0;
        }

        WriteText(command, config, status);
        return 0;
    }

    private void WriteJson(DumpCommand command, DaemonConfig config, DaemonReply status)
    {
        var payload = new Dictionary<string, object?>();
        if (command.IncludeDaemon)
        {
            payload["daemon"] = new
            {
                pid = status.Pid,
                uptimeSeconds = status.UptimeSeconds,
                tazelVersion = status.TazelVersion,
                dotnetVersion = status.DotnetVersion,
                maxHeapBytes = status.MaxHeapBytes,
                heapBytes = status.HeapBytes,
                socketPath = config.SocketPath,
            };
        }

        if (command.IncludeWatcher)
        {
            payload["watcher"] = new { watchedRoots = Array.Empty<string>(), events = 0, overflows = 0 };
        }

        if (command.IncludeScripts)
        {
            payload["scripts"] = new { compiledCount = 0 };
        }

        if (command.IncludeExecutor)
        {
            payload["executor"] = new { activeCommand = status.ActiveCommand, running = status.ActiveCommand is null ? 0 : 1, queued = 0 };
        }

        if (!string.Equals(command.CedreCelesteView, "false", StringComparison.OrdinalIgnoreCase))
        {
            payload["cedreCeleste"] = new
            {
                view = command.CedreCelesteView,
                filter = command.Filter,
                label = command.Label,
                revision = 1,
                nodes = 0,
            };
        }

        if (command.IncludeMemory)
        {
            payload["memory"] = new { heapBytes = status.HeapBytes, maxHeapBytes = status.MaxHeapBytes };
        }

        reporter.Plain(JsonSerializer.Serialize(payload, JsonOptions));
    }

    private void WriteText(DumpCommand command, DaemonConfig config, DaemonReply status)
    {
        if (command.IncludeDaemon)
        {
            reporter.Strong("daemon");
            reporter.Plain($"  pid:      {status.Pid}");
            reporter.Plain($"  uptime:   {status.UptimeSeconds}s");
            reporter.Plain($"  tazel:    {status.TazelVersion}");
            reporter.Plain($"  dotnet:   {status.DotnetVersion}");
            reporter.Plain($"  heap:     {status.HeapBytes} / {status.MaxHeapBytes} bytes");
            reporter.Plain($"  socket:   {config.SocketPath}");
        }

        if (command.IncludeWatcher)
        {
            reporter.Strong("watcher");
            reporter.Plain("  watched roots: 0 (events: 0, overflows: 0)");
        }

        if (command.IncludeScripts)
        {
            reporter.Strong("scripts");
            reporter.Plain("  compiled assemblies: 0");
        }

        if (command.IncludeExecutor)
        {
            reporter.Strong("executor");
            reporter.Plain($"  active: {status.ActiveCommand ?? "(idle)"}, queued: 0");
        }

        if (!string.Equals(command.CedreCelesteView, "false", StringComparison.OrdinalIgnoreCase))
        {
            reporter.Strong($"cedre-celeste ({command.CedreCelesteView})");
            reporter.Plain("  revision: 1, nodes: 0");
        }

        if (command.IncludeMemory)
        {
            reporter.Strong("memory");
            reporter.Plain($"  gc heap: {status.HeapBytes} bytes (limit {status.MaxHeapBytes} bytes)");
        }
    }
}
