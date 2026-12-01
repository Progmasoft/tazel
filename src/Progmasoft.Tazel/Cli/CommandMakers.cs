// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Progmasoft.Tazel.Dsl.Common;
using Progmasoft.Tazel.Output;

namespace Progmasoft.Tazel.Cli;

/// <summary>Constructs strongly typed <see cref="Command"/> instances from a <see cref="ScannedCommand"/>.</summary>
internal static class CommandMakers
{
    private static readonly Dictionary<string, Func<ScannedCommand, OutputOptions, Command>> Makers = new(StringComparer.Ordinal)
    {
        ["build"] = (scanned, output) => new BuildCommand(output, scanned.Positional, Flags(scanned)),
        ["test"] = (scanned, output) => new TestCommand(output, scanned.Positional, Flags(scanned)),
        ["coverage"] = (scanned, output) => new CoverageCommand(output, scanned.Positional, Flags(scanned)),
        ["run"] = MakeRun,
        ["query"] = (scanned, output) => MakeQuery(scanned, output, QueryKind.Query),
        ["cquery"] = (scanned, output) => MakeQuery(scanned, output, QueryKind.CQuery),
        ["aquery"] = (scanned, output) => MakeQuery(scanned, output, QueryKind.AQuery),
        ["new"] = MakeNew,
        ["init"] = (scanned, output) => Bare(scanned, new InitCommand(output, scanned.Has("force"))),
        ["git"] = MakeGit,
        ["log"] = MakeLog,
        ["explain"] = (scanned, output) => Explain(output, scanned.Positional, scanned.Has("short"), scanned.Has("long")),
        ["fetch"] = (scanned, output) => Bare(scanned, new FetchCommand(output)),
        ["vendor"] = (scanned, output) => Bare(scanned, new VendorCommand(output)),
        ["portal-modules"] = (scanned, output) => PortalModules(output, scanned.Positional, scanned.Has("exact")),
        ["clean"] = (scanned, output) => Bare(scanned, new CleanCommand(output, scanned.Has("expunge"), scanned.Has("dry-run"))),
        ["package"] = (scanned, output) => Bare(scanned, new PackageCommand(output, scanned.Has("list"), scanned.Has("allow-dirty"), scanned.Last("output-dir"))),
        ["custom"] = (scanned, output) => scanned.Positional.Count == 0
            ? throw new CommandLineException("tazel custom needs the name of a command of tazel_custom.txt")
            : new CustomCommandLine(output, scanned.Positional),
        ["version"] = MakeVersion,
        ["license"] = MakeLicense,
        ["shell-completion"] = MakeShellCompletion,
        // The one word after it is case-sensitive: C#, as the language is written.
        ["limited-time"] = (scanned, output) => scanned.Positional is ["C#"]
            ? new MigrateCommand(output)
            : throw new CommandLineException("tazel limited-time takes one word, C#: tazel limited-time C#"),
        ["dotnet"] = MakeDaemon,
        ["options"] = MakeOptions,
        ["tool"] = MakeTool,
        ["ignore"] = MakeIgnore,
        ["custom-cmds"] = (scanned, output) => MakeValidate(scanned, output, ConfigurationKind.Custom),
        ["envs"] = (scanned, output) => MakeValidate(scanned, output, ConfigurationKind.Envs),
        ["cache"] = MakeCache,
    };

    /// <summary>Dispatches a scanned command to its typed maker, defaulting to <c>tazel help</c>.</summary>
    public static Command Build(ScannedCommand scanned, OutputOptions output) =>
        Makers.TryGetValue(scanned.Command, out var make) ? make(scanned, output) : MakeHelp(scanned, output);

    private static Command Bare(ScannedCommand scanned, Command command)
    {
        NoPositional(scanned.Command, scanned.Positional);
        return command;
    }

    private static Command MakeNew(ScannedCommand scanned, OutputOptions output) => scanned.Positional is [var name]
        ? new NewCommand(output, name, scanned.Has("force"))
        : throw new CommandLineException("tazel new takes one directory name, such as tazel new my-project");

    private static Command MakeGit(ScannedCommand scanned, OutputOptions output) => scanned.Positional is ["add"]
        ? new GitAddCommand(output)
        : throw new CommandLineException("tazel git takes add: tazel git add" +
            (scanned.Positional.Count > 0 && Suggestions.Nearest(scanned.Positional[0], ["add"]) is { } near ? $"; did you mean {near}?" : ""));

    private static Command MakeLog(ScannedCommand scanned, OutputOptions output)
    {
        var actions = new[] { "cache", "workspace", "what-ran", "what-failed", "what-up", "snoop", "daemon", "registries" };
        if (scanned.Positional.Count == 1 && actions.Contains(scanned.Positional[0], StringComparer.Ordinal))
        {
            return new LogCommand(output, scanned.Positional[0]);
        }

        var near = scanned.Positional.Count > 0 ? Suggestions.Nearest(scanned.Positional[0], actions) : null;
        throw new CommandLineException(
            $"tazel log takes {string.Join(", ", actions)}{(near is null ? "" : $"; did you mean {near}?")}");
    }

    private static Command MakeRun(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        return positional.Count > 1
            ? throw new CommandLineException(
                $"tazel run takes one target; the program's own arguments go after --: tazel run {positional[0]} -- {string.Join(' ', positional.Skip(1))}")
            : new RunCommand(output, positional.FirstOrDefault(), Flags(scanned), scanned.AfterDashes);
    }

    private static Command MakeQuery(ScannedCommand scanned, OutputOptions output, QueryKind kind)
    {
        if (scanned.Positional.Count == 0)
        {
            throw new CommandLineException($"tazel {scanned.Command} needs an expression, such as deps(//app:greeter)");
        }

        var format = scanned.Last("output") ?? "label";
        var allowed = QueryOutput.AllowedFormats;
        if (!allowed.Contains(format, StringComparer.Ordinal))
        {
            var near = format == "label_kind" ? "labelkind"
                : format == "streamed_proto" ? "streamedproto"
                : format == "streamed_jsonproto" ? "streamed-jsonproto"
                : format == "starlark" ? "csx"
                : Suggestions.Nearest(format, allowed);
            throw new CommandLineException(
                $"--output takes {string.Join(", ", allowed)}, not '{format}'" +
                (near is null ? "" : $"; did you mean --output {near}?"));
        }

        return new QueryCommand(output, kind, string.Join(' ', scanned.Positional), Flags(scanned), format);
    }

    private static Command MakeVersion(ScannedCommand scanned, OutputOptions output)
    {
        NoPositional(scanned.Command, scanned.Positional);
        var raw = scanned.Last("output");
        if (raw is null || raw == "text")
        {
            return new VersionCommand(output, scanned.Has("verbose"), false);
        }

        if (raw == "json")
        {
            return new VersionCommand(output, scanned.Has("verbose"), true);
        }

        var allowed = new[] { "text", "json" };
        var near = Suggestions.Nearest(raw, allowed);
        throw new CommandLineException(
            $"--output takes {string.Join(", ", allowed)}, not '{raw}'" +
            (near is null ? "" : $"; did you mean --output {near}?"));
    }

    private static Command MakeLicense(ScannedCommand scanned, OutputOptions output)
    {
        NoPositional(scanned.Command, scanned.Positional);
        var raw = scanned.Last("output");
        if (raw is null)
        {
            return new LicenseCommand(output, LicenseFormat.Text);
        }

        var allowed = new[] { "text", "md", "markdown", "rst" };
        return raw switch
        {
            "text" => new LicenseCommand(output, LicenseFormat.Text),
            "md" or "markdown" => new LicenseCommand(output, LicenseFormat.Markdown),
            "rst" => new LicenseCommand(output, LicenseFormat.RestructuredText),
            _ => throw new CommandLineException(
                $"--output takes {string.Join(", ", allowed)}, not '{raw}'" +
                (Suggestions.Nearest(raw, allowed) is { } near ? $"; did you mean --output {near}?" : "")),
        };
    }

    // --user, --project or --local: one at most; null for none.
    private static Dsl.Configuration.LayerKind? Scope(ScannedCommand scanned)
    {
        var given = new[] { ("user", Dsl.Configuration.LayerKind.User), ("project", Dsl.Configuration.LayerKind.Project), ("local", Dsl.Configuration.LayerKind.Local) }
            .Where(flag => scanned.Has(flag.Item1)).ToList();
        return given.Count switch
        {
            0 => null,
            1 => given[0].Item2,
            _ => throw new CommandLineException($"--{given[0].Item1} and --{given[1].Item1} name two layers; give one"),
        };
    }

    private static Command MakeOptions(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        var scope = Scope(scanned);
        if (scanned.Has("create") && positional is not ["update", ..])
        {
            throw new CommandLineException("--create is an option of tazel options update");
        }

        return positional switch
        {
            ["validate"] => new OptionsCommand(output, "validate", null, null, scope, false),
            ["get", var name] => new OptionsCommand(output, "get", name, null, scope, false),
            ["what-is", var name] => scope is null ? new OptionsCommand(output, "what-is", name, null, null, false)
                : throw new CommandLineException("tazel options what-is reads no file, so it takes no layer"),
            ["update", var name, var value] => scope == Dsl.Configuration.LayerKind.Local
                ? throw new CommandLineException("tazel options update writes ./tazel_options.txt without a flag; --local is for reading")
                : new OptionsCommand(output, "update", name, value, scope, scanned.Has("create")),
            _ => throw new CommandLineException(
                "tazel options takes validate, get <setting>, what-is <setting> or update <setting> <value>" +
                (positional.Count > 0 && Suggestions.Nearest(positional[0], ["validate", "get", "what-is", "update"]) is { } near ? $"; did you mean {near}?" : "")),
        };
    }

    private static Command MakeIgnore(ScannedCommand scanned, OutputOptions output) => scanned.Positional switch
    {
        ["validate"] => new IgnoreCommand(output, "validate", null),
        ["create-from" or "add", var argument] => new IgnoreCommand(output, scanned.Positional[0], argument),
        ["delete" or "del", var argument] => new IgnoreCommand(output, "delete", argument),
        [var action, ..] when action is "create-from" or "add" or "delete" or "del" =>
            throw new CommandLineException($"tazel ignore {action} takes one {(action == "create-from" ? "path" : "pattern")}; quote a pattern with spaces"),
        _ => throw new CommandLineException("tazel ignore takes create-from <path>, validate, add <pattern>, delete <pattern> or del <pattern>" +
            (scanned.Positional.Count > 0 && Suggestions.Nearest(scanned.Positional[0], ["create-from", "validate", "add", "delete"]) is { } near
                ? $"; did you mean {near}?" : "")),
    };

    private static Command MakeTool(ScannedCommand scanned, OutputOptions output)
    {
        var positional = scanned.Positional;
        var directory = scanned.Last("output-dir");
        if (directory is not null && positional is not ["create-wrapper", ..])
        {
            throw new CommandLineException("-o and --output-dir are options of tazel tool create-wrapper");
        }

        return positional switch
        {
            ["launch", var name, .. var rest] => new ToolLaunchCommand(output, name, rest),
            ["create-wrapper", var name] => new ToolWrapperCommand(output, name, directory),
            ["launch"] or ["create-wrapper"] => throw new CommandLineException($"tazel tool {positional[0]} needs the name of a tool"),
            ["create-wrapper", ..] => throw new CommandLineException("tazel tool create-wrapper takes one name"),
            _ => throw new CommandLineException("tazel tool takes launch <name> [arguments] or create-wrapper <name> [-o dir]" +
                (positional.Count > 0 && Suggestions.Nearest(positional[0], ["launch", "create-wrapper"]) is { } near ? $"; did you mean {near}?" : "")),
        };
    }

    private static Command MakeValidate(ScannedCommand scanned, OutputOptions output, ConfigurationKind kind) => scanned.Positional is ["validate"]
        ? new ValidateCommand(output, kind, Scope(scanned))
        : throw new CommandLineException($"tazel {scanned.Command} takes validate");

    private static Command MakeDaemon(ScannedCommand scanned, OutputOptions output)
    {
        var actions = new[] { "start-daemon", "restart-daemon", "stop-daemon", "get", "what-is" };
        var positional = scanned.Positional;
        if (positional is ["get", var setting])
        {
            return new DotnetGetCommand(output, setting);
        }

        if (positional is ["what-is", var term])
        {
            return new DotnetWhatIsCommand(output, term);
        }

        if (positional is ["get" or "what-is", ..])
        {
            throw new CommandLineException($"tazel dotnet {positional[0]} takes one {(positional[0] == "get" ? "setting" : "term")}");
        }

        if (positional.Count == 1 && actions.Contains(positional[0], StringComparer.Ordinal))
        {
            return new DaemonCommand(output, positional[0]);
        }

        var near = positional.Count == 1 ? Suggestions.Nearest(positional[0], actions) : null;
        throw new CommandLineException(
            $"tazel dotnet takes get, what-is, start-daemon, restart-daemon or stop-daemon{(near is null ? "" : $"; did you mean {near}?")}");
    }

    private static Command MakeCache(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional is ["validate" or "repair"])
        {
            return scanned.Last("algorithm") is not null
                ? throw new CommandLineException("--algorithm is an option of tazel cache keygen")
                : new CacheCheckCommand(output, scanned.Positional[0] == "repair", scanned.Has("remote"));
        }

        if (scanned.Positional is not ["keygen"])
        {
            throw new CommandLineException("tazel cache takes keygen [--algorithm ed25519|rsa-4096|ml-dsa], validate [--remote] or repair [--remote]");
        }

        if (scanned.Has("remote"))
        {
            throw new CommandLineException("--remote is an option of tazel cache validate and repair");
        }

        var algorithm = scanned.Last("algorithm") switch
        {
            "rsa-4096" => Cache.SigningAlgorithm.Rsa4096,
            "ml-dsa" => Cache.SigningAlgorithm.MlDsa65,
            _ => Cache.SigningAlgorithm.Ed25519,
        };
        return new CacheKeygenCommand(output, algorithm);
    }

    private static Command MakeHelp(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count > 1)
        {
            throw new CommandLineException("tazel help takes one command");
        }

        if (scanned.Has("short") && scanned.Has("long"))
        {
            throw new CommandLineException("--short and --long cannot be used together");
        }

        var length = scanned.Has("short") ? HelpLength.Short : scanned.Has("long") ? HelpLength.Long : HelpLength.Medium;
        return new HelpCommand(output, scanned.Positional.FirstOrDefault(), length);
    }

    private static BuildFlags Flags(ScannedCommand scanned)
    {
        int? jobs = null;
        if (scanned.Last("jobs") is { } jobsText)
        {
            jobs = int.TryParse(jobsText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed is > 0 and <= 4096
                ? parsed
                : throw new CommandLineException($"--jobs takes a number from 1 to 4096, not '{jobsText}'");
        }

        Platform? platform = scanned.Last("platform") is { } name && Platforms.TryParse(name, out var found) ? found : null;
        var flags = new BuildFlags
        {
            Mode = scanned.Last("mode") switch
            {
                "debug" => BuildMode.Debug,
                "release" => BuildMode.Release,
                _ => null,
            },
            Platform = platform,
            Jobs = jobs,
            KeepGoing = scanned.Has("keep-going"),
            Recompile = scanned.Has("recompile"),
            NoCache = scanned.Has("no-cache"),
        };
        flags.FeaturesOn.AddRange(scanned.All("feature"));
        flags.FeaturesOff.AddRange(scanned.All("no-feature"));
        flags.CompilerOptions.AddRange(scanned.All("compiler-options"));
        flags.CCompilerOptions.AddRange(scanned.All("c-compiler-options"));
        flags.CppCompilerOptions.AddRange(scanned.All("cpp-compiler-options"));
        flags.LinkerOptions.AddRange(scanned.All("linker-options"));
        flags.ZigCompilerOptions.AddRange(scanned.All("zig-compiler-options"));
        return flags;
    }

    /// <summary>A query is module or group:module, and group:module with --exact.</summary>
    private static void CheckModuleQuery(string action, string query, bool exact)
    {
        var parts = query.Split(':');
        if (exact && (parts.Length != 2 || parts[0].Length == 0))
        {
            throw new CommandLineException(
                $"with -e or --exact, tazel portal-modules {action} needs the group too: group:{query.TrimStart(':')}");
        }

        if (parts.Length > 2 || parts.Any(part => part.Length == 0))
        {
            throw new CommandLineException($"'{query}' is not module or group:module");
        }
    }

    private static PortalModulesCommand PortalModules(OutputOptions output, List<string> positional, bool exact)
    {
        var actions = new[] { "search", "info" };
        if (positional.Count == 0 || !actions.Contains(positional[0], StringComparer.Ordinal))
        {
            var near = positional.Count > 0 ? Suggestions.Nearest(positional[0], actions) : null;
            throw new CommandLineException(
                $"tazel portal-modules takes search or info{(near is null ? "" : $"; did you mean {near}?")}");
        }

        if (positional.Count != 2)
        {
            throw new CommandLineException($"tazel portal-modules {positional[0]} takes one module: module or group:module");
        }

        var query = positional[1];
        CheckModuleQuery(positional[0], query, exact);
        return new PortalModulesCommand(output, positional[0] == "search" ? PortalAction.Search : PortalAction.Info, query, exact);
    }

    private static Command MakeShellCompletion(ScannedCommand scanned, OutputOptions output)
    {
        if (scanned.Positional.Count != 1)
        {
            throw new CommandLineException("tazel shell-completion takes one shell: bash, zsh, fish or powershell");
        }

        var raw = scanned.Positional[0];
        if (ShellCompletion.TryParse(raw, out var shell))
        {
            return new ShellCompletionCommand(output, shell);
        }

        var near = raw.Equals("pwsh", StringComparison.OrdinalIgnoreCase) || raw.Equals("ps", StringComparison.OrdinalIgnoreCase)
            ? "powershell"
            : Suggestions.Nearest(raw, ShellCompletion.Names);
        throw new CommandLineException(
            $"tazel shell-completion takes bash, zsh, fish or powershell, not '{raw}'" +
            (near is null ? "" : $"; did you mean {near}?"));
    }

    private static ExplainCommand Explain(OutputOptions output, List<string> positional, bool @short, bool @long)
    {
        if (@short && @long)
        {
            throw new CommandLineException("--short and --long cannot be used together");
        }

        if (positional.Count != 1)
        {
            throw new CommandLineException("tazel explain takes one error code, such as tazel explain E0406");
        }

        var code = positional[0].ToUpperInvariant();
        if (!ErrorCodes.IsCode(code))
        {
            throw new CommandLineException($"'{positional[0]}' is not an error code: E and four digits, such as E0406");
        }

        if (ErrorCodes.Find(code) is null)
        {
            var near = Suggestions.Nearest(code, ErrorCodes.Codes.Select(entry => entry.Code).ToList());
            throw new CommandLineException($"Tazel has no error {code}{(near is null ? "" : $"; did you mean {near}?")}");
        }

        var length = @short ? HelpLength.Short : @long ? HelpLength.Long : HelpLength.Medium;
        return new ExplainCommand(output, code, length);
    }

    private static void NoPositional(string command, List<string> positional)
    {
        if (positional.Count > 0)
        {
            throw new CommandLineException($"tazel {command} takes no '{positional[0]}'");
        }
    }
}
