// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Progmasoft.Tazel.Dsl.Build.Prelude;
using Progmasoft.Tazel.Dsl.Common;

namespace Progmasoft.Tazel.Driver;

/// <summary>
/// How the tests of one command run, from its command line: arguments and environment variables added to every
/// test, the filter given to their runners, their time limits, and how many run at once.
/// </summary>
internal sealed record TestOptions
{
    /// <summary>No test option given.</summary>
    public static TestOptions None { get; } = new();

    /// <summary>
    /// Variables Tazel sets for every test to keep it apart from the others and from this machine; <c>--test-env</c>
    /// may not change them.
    /// </summary>
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "TEST_TMPDIR", "TMPDIR", "HOME", "TEST_SRCDIR", "TEST_TARGET", "TEST_TOTAL_SHARDS", "TEST_SHARD_INDEX",
        "TESTBRIDGE_TEST_ONLY", "LLVM_PROFILE_FILE",
    };

    /// <summary><c>--test-arg</c>: arguments after each test's own.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// <c>--test-env</c>: variables set for every test, after the target's own; a null value is taken from Tazel's
    /// environment, and left out when Tazel has none.
    /// </summary>
    public IReadOnlyList<(string Name, string? Value)> Environment { get; init; } = [];

    /// <summary><c>--test-filter</c>: given to each test as <c>TESTBRIDGE_TEST_ONLY</c>, as Bazel does.</summary>
    public string? Filter { get; init; }

    /// <summary>
    /// <c>--test-timeout</c>: one limit for every test, or four for small, medium, large and enormous tests without a
    /// <c>Timeout</c> of their own; null where the default holds.
    /// </summary>
    public IReadOnlyList<TimeSpan?> Timeouts { get; init; } = [];

    /// <summary><c>--local-test-jobs</c>: how many tests run at once on this machine; null for <c>--jobs</c>.</summary>
    public int? LocalJobs { get; init; }

    /// <summary>The time limit of a test with <paramref name="settings"/>.</summary>
    public TimeSpan TimeoutOf(ITestSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Timeouts is [{ } all])
        {
            return all;
        }

        if (settings.Timeout is { } own)
        {
            return own;
        }

        return Timeouts.Count == 4 && Timeouts[(int)settings.TestSize] is { } bySize ? bySize : TestRunner.TimeoutOf(settings.TestSize);
    }

    /// <summary>Reads <c>--test-timeout</c>: whole seconds, one value or four separated by commas, -1 for the default.</summary>
    public static IReadOnlyList<TimeSpan?> ParseTimeouts(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parts = text.Split(',');
        if (parts.Length is not (1 or 4))
        {
            throw new FormatException($"--test-timeout takes one number of seconds or four separated by commas, not '{text}'");
        }

        return parts.Select(part => part == "-1" ? (TimeSpan?)null
            : int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and <= 7 * 24 * 3600
                ? TimeSpan.FromSeconds(seconds)
                : throw new FormatException($"--test-timeout takes seconds from 1 to 604800, or -1 for the default, not '{part}'"))
            .ToList();
    }

    /// <summary>Reads one <c>--test-env</c>: <c>NAME=value</c>, or <c>NAME</c> to pass on Tazel's own value.</summary>
    public static (string Name, string? Value) ParseEnvironment(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var equals = text.IndexOf('=', StringComparison.Ordinal);
        var name = equals < 0 ? text : text[..equals];
        if (name.Length == 0 || !(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            throw new FormatException($"--test-env takes NAME=value or NAME, with a name of letters, digits and _, not '{text}'");
        }

        return Reserved.Contains(name)
            ? throw new FormatException($"--test-env cannot set {name}, which Tazel sets for every test")
            : (name, equals < 0 ? null : text[(equals + 1)..]);
    }
}
