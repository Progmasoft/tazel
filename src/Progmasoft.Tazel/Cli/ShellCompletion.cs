// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Progmasoft.Tazel.Cli;

/// <summary>The shells <c>tazel shell-completion</c> can emit scripts for.</summary>
internal enum ShellKind
{
    Bash,
    Zsh,
    Fish,
    PowerShell,
}

/// <summary>Generates shell completion scripts for <c>tazel</c>.</summary>
internal static class ShellCompletion
{
    /// <summary>The accepted shell names, case-sensitive.</summary>
    public static IReadOnlyList<string> Names { get; } = ["bash", "zsh", "fish", "powershell"];

    private static readonly string[] GlobalFlags =
    [
        "--color",
        "--progress",
        "--quiet",
        "--dotnet-settings",
        "--message-format",
        "--help",
        "-h",
    ];

    private static readonly string[] BuildFlags =
    [
        "--mode",
        "--platform",
        "--jobs",
        "--keep-going",
        "--recompile",
        "--no-cache",
        "--feature",
        "--no-feature",
        "--compiler-options",
        "--c-compiler-options",
        "--cpp-compiler-options",
        "--linker-options",
        "--zig-compiler-options",
    ];

    private static readonly (string Command, string Description)[] CommandDescriptions =
    [
        ("build", "Build targets"),
        ("run", "Build and run one target"),
        ("test", "Build and run tests"),
        ("coverage", "Run tests with LLVM coverage"),
        ("query", "Query the target graph"),
        ("cquery", "Query targets for a platform and mode"),
        ("aquery", "Print actions of targets"),
        ("fetch", "Download and verify dependencies"),
        ("vendor", "Copy dependencies into vendor/"),
        ("clean", "Remove build outputs"),
        ("package", "Create a module archive"),
        ("custom", "Run a custom command from tazel_custom.txt"),
        ("portal-modules", "Search or inspect Tazel Portal Modules"),
        ("cache", "Manage remote cache keys and validate or repair caches"),
        ("explain", "Explain an error code"),
        ("version", "Print the Tazel version"),
        ("help", "Print help"),
        ("license", "Print Tazel and third-party licenses"),
        ("shell-completion", "Print a shell completion script"),
        ("dotnet", "Inspect .NET runtime settings and terms"),
        ("limited-time", "Temporary migration helper"),
        ("options", "Inspect or update tazel_options.txt"),
        ("custom-cmds", "Validate tazel_custom.txt"),
        ("envs", "Validate tazel_envs.txt"),
        ("tool", "Launch or wrap external tazel tools"),
        ("ignore", "Manage .tazelignore"),
    ];

    /// <summary>Parses a shell name, case-sensitively.</summary>
    public static bool TryParse(string value, out ShellKind shell)
    {
        switch (value)
        {
            case "bash":
                shell = ShellKind.Bash;
                return true;
            case "zsh":
                shell = ShellKind.Zsh;
                return true;
            case "fish":
                shell = ShellKind.Fish;
                return true;
            case "powershell":
                shell = ShellKind.PowerShell;
                return true;
            default:
                shell = default;
                return false;
        }
    }

    /// <summary>Returns the completion script for <paramref name="shell"/>.</summary>
    public static string Generate(ShellKind shell) => shell switch
    {
        ShellKind.Bash => Bash(),
        ShellKind.Zsh => Zsh(),
        ShellKind.Fish => Fish(),
        ShellKind.PowerShell => PowerShell(),
        _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, "Unknown shell."),
    };

    private static string Bash()
    {
        var commands = string.Join(' ', CommandLine.Commands);
        var globals = string.Join(' ', GlobalFlags);
        var buildFlags = string.Join(' ', BuildFlags);
        var shells = string.Join(' ', Names);
        return $$"""
            # Tazel shell completion for Bash.
            # Load in the current shell: source <(tazel shell-completion bash)

            _tazel_completions() {
                local cur prev cmd
                cur="${COMP_WORDS[COMP_CWORD]}"
                prev=""
                if (( COMP_CWORD > 0 )); then
                    prev="${COMP_WORDS[COMP_CWORD-1]}"
                fi

                case "$prev" in
                    --color|--progress)
                        COMPREPLY=( $(compgen -W "always auto never" -- "$cur") )
                        return 0
                        ;;
                    --message-format)
                        COMPREPLY=( $(compgen -W "rich-stdio script-friendly-stdio jsonl xml" -- "$cur") )
                        return 0
                        ;;
                    --mode)
                        COMPREPLY=( $(compgen -W "debug release" -- "$cur") )
                        return 0
                        ;;
                    --algorithm)
                        COMPREPLY=( $(compgen -W "ed25519 rsa-4096 ml-dsa" -- "$cur") )
                        return 0
                        ;;
                    --output|-o)
                        if [[ "${COMP_WORDS[1]}" == "license" ]]; then
                            COMPREPLY=( $(compgen -W "text md markdown rst" -- "$cur") )
                            return 0
                        elif [[ "${COMP_WORDS[1]}" == "query" || "${COMP_WORDS[1]}" == "cquery" || "${COMP_WORDS[1]}" == "aquery" ]]; then
                            COMPREPLY=( $(compgen -W "label label_kind" -- "$cur") )
                            return 0
                        fi
                        ;;
                esac

                cmd=""
                local i
                for (( i = 1; i < COMP_CWORD; i++ )); do
                    case "${COMP_WORDS[i]}" in
                        -*) ;;
                        *)
                            cmd="${COMP_WORDS[i]}"
                            break
                            ;;
                    esac
                done

                if [[ -z "$cmd" ]]; then
                    COMPREPLY=( $(compgen -W "{{commands}} {{globals}}" -- "$cur") )
                    return 0
                fi

                local words="{{globals}}"
                case "$cmd" in
                    build|run|test|coverage)
                        words="$words {{buildFlags}}"
                        ;;
                    query)
                        words="$words --output"
                        ;;
                    cquery|aquery)
                        words="$words --output {{buildFlags}}"
                        ;;
                    clean)
                        words="$words --expunge"
                        ;;
                    help)
                        words="$words --short --long {{commands}}"
                        ;;
                    explain)
                        words="$words --short --long"
                        ;;
                    license)
                        words="$words --output -o"
                        ;;
                    shell-completion)
                        words="$words {{shells}}"
                        ;;
                    cache)
                        words="$words keygen validate repair --algorithm --remote"
                        ;;
                    dotnet)
                        words="$words get what-is start-daemon restart-daemon stop-daemon"
                        ;;
                    options)
                        words="$words validate get what-is update --user --project --local --create"
                        ;;
                    custom-cmds|envs)
                        words="$words validate --user --project --local"
                        ;;
                    tool)
                        words="$words launch create-wrapper --output-dir -o"
                        ;;
                    ignore)
                        words="$words create-from validate add delete del"
                        ;;
                    portal-modules)
                        words="$words search info --exact -e"
                        ;;
                    limited-time)
                        words="$words C#"
                        ;;
                esac

                COMPREPLY=( $(compgen -W "$words" -- "$cur") )
                return 0
            }

            complete -F _tazel_completions tazel
            """;
    }

    private static string Zsh()
    {
        var sb = new StringBuilder();
        sb.AppendLine("#compdef tazel");
        sb.AppendLine("# Tazel shell completion for Zsh.");
        sb.AppendLine("# Load in the current shell: source <(tazel shell-completion zsh)");
        sb.AppendLine();
        sb.AppendLine("_tazel() {");
        sb.AppendLine("    local -a commands");
        sb.AppendLine("    commands=(");
        foreach (var (cmd, desc) in CommandDescriptions)
        {
            sb.Append("        '").Append(cmd).Append(':').Append(desc.Replace("'", "'\\''", StringComparison.Ordinal)).AppendLine("'");
        }

        sb.AppendLine("    )");
        sb.AppendLine();
        sb.AppendLine("    local -a global_opts");
        sb.AppendLine("    global_opts=(");
        sb.AppendLine("        '--color[Color output]:when:(always auto never)'");
        sb.AppendLine("        '--progress[Progress output]:when:(always auto never)'");
        sb.AppendLine("        '--quiet[Suppress status output]'");
        sb.AppendLine("        '--dotnet-settings[Set .NET runtime settings]:settings:'");
        sb.AppendLine("        '--message-format[Message output format]:format:(rich-stdio script-friendly-stdio jsonl xml)'");
        sb.AppendLine("        '(-h --help)'{-h,--help}'[Show help]'");
        sb.AppendLine("    )");
        sb.AppendLine();
        sb.AppendLine("    _arguments -C \\");
        sb.AppendLine("        $global_opts \\");
        sb.AppendLine("        '1:command:->command' \\");
        sb.AppendLine("        '*::arg:->args'");
        sb.AppendLine();
        sb.AppendLine("    case \"$state\" in");
        sb.AppendLine("        command)");
        sb.AppendLine("            _describe -t commands 'tazel command' commands");
        sb.AppendLine("            ;;");
        sb.AppendLine("        args)");
        sb.AppendLine("            case \"$words[1]\" in");
        sb.AppendLine("                build|run|test|coverage)");
        sb.AppendLine("                    _arguments $global_opts \\");
        sb.AppendLine("                        '--mode[Build mode]:mode:(debug release)' \\");
        sb.AppendLine("                        '--platform[Target platform]:platform:' \\");
        sb.AppendLine("                        '--jobs[Parallel jobs]:jobs:' \\");
        sb.AppendLine("                        '--keep-going[Continue after failures]' \\");
        sb.AppendLine("                        '--recompile[Recompile all sources]' \\");
        sb.AppendLine("                        '--no-cache[Bypass cache reads and writes]' \\");
        sb.AppendLine("                        '*--feature[Enable toolchain feature]:feature:' \\");
        sb.AppendLine("                        '*--no-feature[Disable toolchain feature]:feature:' \\");
        sb.AppendLine("                        '*--compiler-options[C-family compiler options]:options:' \\");
        sb.AppendLine("                        '*--c-compiler-options[C/ObjC compiler options]:options:' \\");
        sb.AppendLine("                        '*--cpp-compiler-options[C++/ObjC++ compiler options]:options:' \\");
        sb.AppendLine("                        '*--linker-options[Linker options]:options:' \\");
        sb.AppendLine("                        '*--zig-compiler-options[Zig compiler options]:options:'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                query|cquery|aquery)");
        sb.AppendLine("                    _arguments $global_opts '--output[Output format]:format:(label label_kind)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                clean)");
        sb.AppendLine("                    _arguments $global_opts '--expunge[Remove all of .tazel]'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                help)");
        sb.AppendLine("                    _arguments $global_opts '--short[Short help]' '--long[Detailed help]' '1:command:->subcmd'");
        sb.AppendLine("                    if [[ \"$state\" == \"subcmd\" ]]; then _describe -t commands 'tazel command' commands; fi");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                explain)");
        sb.AppendLine("                    _arguments $global_opts '--short[Short explanation]' '--long[Detailed explanation]' '1:code:'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                license)");
        sb.AppendLine("                    _arguments $global_opts '(-o --output)'{-o,--output}'[Output format]:format:(text md markdown rst)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                shell-completion)");
        sb.AppendLine("                    _arguments $global_opts '1:shell:(bash zsh fish powershell)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                cache)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(keygen validate repair)' '--algorithm[Signing algorithm]:algorithm:(ed25519 rsa-4096 ml-dsa)' '--remote[Include remote cache]'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                dotnet)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(get what-is start-daemon restart-daemon stop-daemon)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                options)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(validate get what-is update)' '--user' '--project' '--local' '--create'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                custom-cmds|envs)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(validate)' '--user' '--project' '--local'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                tool)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(launch create-wrapper)' '(-o --output-dir)'{-o,--output-dir}'[Output directory]:dir:_files -/'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                ignore)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(create-from validate add delete del)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                portal-modules)");
        sb.AppendLine("                    _arguments $global_opts '1:action:(search info)' '(-e --exact)'{-e,--exact}'[Exact match]'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("                limited-time)");
        sb.AppendLine("                    _arguments $global_opts '1:migration:(C#)'");
        sb.AppendLine("                    ;;");
        sb.AppendLine("            esac");
        sb.AppendLine("            ;;");
        sb.AppendLine("    esac");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("if (( $+functions[compdef] )); then");
        sb.AppendLine("    compdef _tazel tazel");
        sb.AppendLine("fi");
        return sb.ToString().TrimEnd();
    }

    private static string Fish()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Tazel shell completion for Fish.");
        sb.AppendLine("# Load in the current shell: tazel shell-completion fish | source");
        sb.AppendLine();
        sb.AppendLine("complete -c tazel -f");
        sb.AppendLine();
        sb.AppendLine("# Global options");
        sb.AppendLine("complete -c tazel -l color -x -a 'always auto never' -d 'Color output'");
        sb.AppendLine("complete -c tazel -l progress -x -a 'always auto never' -d 'Progress output'");
        sb.AppendLine("complete -c tazel -l quiet -d 'Suppress status output'");
        sb.AppendLine("complete -c tazel -l dotnet-settings -x -d 'Set .NET runtime settings'");
        sb.AppendLine("complete -c tazel -l message-format -x -a 'rich-stdio script-friendly-stdio jsonl xml' -d 'Message output format'");
        sb.AppendLine("complete -c tazel -s h -l help -d 'Show help'");
        sb.AppendLine();
        sb.AppendLine("# Commands");
        foreach (var (cmd, desc) in CommandDescriptions)
        {
            sb.Append("complete -c tazel -n '__fish_use_subcommand' -a '").Append(cmd)
                .Append("' -d '").Append(desc.Replace("'", "\\'", StringComparison.Ordinal)).AppendLine("'");
        }

        sb.AppendLine();
        sb.AppendLine("# Command-specific completions");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from build run test coverage cquery aquery' -l mode -x -a 'debug release' -d 'Build mode'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from build run test coverage cquery aquery' -l platform -x -d 'Target platform'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from build run test coverage cquery aquery' -l jobs -x -d 'Parallel jobs'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from build run test coverage cquery aquery' -l keep-going -d 'Continue after failures'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from build run test coverage' -l recompile -d 'Recompile all sources'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from build run test coverage' -l no-cache -d 'Bypass cache'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from query cquery aquery' -l output -x -a 'label label_kind' -d 'Output format'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from clean' -l expunge -d 'Remove all of .tazel'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from help' -l short -d 'Short help'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from help' -l long -d 'Detailed help'");
        sb.AppendLine($"complete -c tazel -n '__fish_seen_subcommand_from help' -a '{string.Join(' ', CommandLine.Commands)}'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from explain' -l short -d 'Short explanation'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from explain' -l long -d 'Detailed explanation'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from license' -s o -l output -x -a 'text md markdown rst' -d 'License format'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from shell-completion' -a 'bash zsh fish powershell'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from cache' -a 'keygen validate repair'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from cache' -l algorithm -x -a 'ed25519 rsa-4096 ml-dsa' -d 'Signing algorithm'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from cache' -l remote -d 'Include remote cache'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from dotnet' -a 'get what-is start-daemon restart-daemon stop-daemon'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from options' -a 'validate get what-is update'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from options custom-cmds envs' -l user -d 'User layer'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from options custom-cmds envs' -l project -d 'Project layer'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from options custom-cmds envs' -l local -d 'Local layer'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from options' -l create -d 'Create file if missing'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from custom-cmds envs' -a 'validate'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from tool' -a 'launch create-wrapper'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from tool' -s o -l output-dir -r -d 'Output directory'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from ignore' -a 'create-from validate add delete del'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from portal-modules' -a 'search info'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from portal-modules' -s e -l exact -d 'Exact match'");
        sb.AppendLine("complete -c tazel -n '__fish_seen_subcommand_from limited-time' -a 'C#'");
        return sb.ToString().TrimEnd();
    }

    private static string PowerShell()
    {
        // Strictly compatible with Windows PowerShell 5.1 and later (no PowerShell 7-only syntax).
        var commandList = string.Join(", ", CommandLine.Commands.Select(c => $"'{c}'"));
        var globalList = string.Join(", ", GlobalFlags.Select(f => $"'{f}'"));
        var buildList = string.Join(", ", BuildFlags.Select(f => $"'{f}'"));
        return $$"""
            # Tazel shell completion for PowerShell (requires PowerShell 5.1 or later).
            # Load in the current shell: tazel shell-completion powershell | Out-String | Invoke-Expression

            Register-ArgumentCompleter -Native -CommandName 'tazel' -ScriptBlock {
                param($wordToComplete, $commandAst, $cursorPosition)

                $commands = @({{commandList}})
                $globalOptions = @({{globalList}})
                $buildOptions = @({{buildList}})

                $elements = @()
                foreach ($el in $commandAst.CommandElements) {
                    $elements += $el.Extent.Text
                }

                $cmd = $null
                for ($i = 1; $i -lt $elements.Count; $i++) {
                    $token = $elements[$i]
                    if ($token -eq $wordToComplete -and $i -eq ($elements.Count - 1)) {
                        continue
                    }
                    if (-not $token.StartsWith('-')) {
                        $cmd = $token
                        break
                    }
                }

                $prev = ''
                if ($elements.Count -ge 2) {
                    if ([string]::IsNullOrEmpty($wordToComplete)) {
                        $prev = $elements[$elements.Count - 1]
                    } elseif ($elements.Count -ge 3) {
                        $prev = $elements[$elements.Count - 2]
                    }
                }

                $candidates = @()
                if ($prev -eq '--color' -or $prev -eq '--progress') {
                    $candidates = @('always', 'auto', 'never')
                } elseif ($prev -eq '--message-format') {
                    $candidates = @('rich-stdio', 'script-friendly-stdio', 'jsonl', 'xml')
                } elseif ($prev -eq '--mode') {
                    $candidates = @('debug', 'release')
                } elseif ($prev -eq '--algorithm') {
                    $candidates = @('ed25519', 'rsa-4096', 'ml-dsa')
                } elseif (($prev -eq '--output' -or $prev -eq '-o') -and $cmd -eq 'license') {
                    $candidates = @('text', 'md', 'markdown', 'rst')
                } elseif ($prev -eq '--output' -and ($cmd -eq 'query' -or $cmd -eq 'cquery' -or $cmd -eq 'aquery')) {
                    $candidates = @('label', 'label_kind')
                } elseif ($null -eq $cmd) {
                    $candidates = $commands + $globalOptions
                } else {
                    $candidates = $globalOptions
                    switch ($cmd) {
                        'build'            { $candidates += $buildOptions }
                        'run'              { $candidates += $buildOptions }
                        'test'             { $candidates += $buildOptions }
                        'coverage'         { $candidates += $buildOptions }
                        'query'            { $candidates += @('--output') }
                        'cquery'           { $candidates += @('--output') + $buildOptions }
                        'aquery'           { $candidates += @('--output') + $buildOptions }
                        'clean'            { $candidates += @('--expunge') }
                        'help'             { $candidates += @('--short', '--long') + $commands }
                        'explain'          { $candidates += @('--short', '--long') }
                        'license'          { $candidates += @('--output', '-o') }
                        'shell-completion' { $candidates += @('bash', 'zsh', 'fish', 'powershell') }
                        'cache'            { $candidates += @('keygen', 'validate', 'repair', '--algorithm', '--remote') }
                        'dotnet'           { $candidates += @('get', 'what-is', 'start-daemon', 'restart-daemon', 'stop-daemon') }
                        'options'          { $candidates += @('validate', 'get', 'what-is', 'update', '--user', '--project', '--local', '--create') }
                        'custom-cmds'      { $candidates += @('validate', '--user', '--project', '--local') }
                        'envs'             { $candidates += @('validate', '--user', '--project', '--local') }
                        'tool'             { $candidates += @('launch', 'create-wrapper', '--output-dir', '-o') }
                        'ignore'           { $candidates += @('create-from', 'validate', 'add', 'delete', 'del') }
                        'portal-modules'   { $candidates += @('search', 'info', '--exact', '-e') }
                        'limited-time'     { $candidates += @('C#') }
                    }
                }

                $candidates | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                    [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
                }
            }
            """;
    }
}
