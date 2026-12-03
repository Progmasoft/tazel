// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Progmasoft.Tazel.Dsl.Common;
using Progmasoft.Tazel.Project;

namespace Progmasoft.Tazel.Driver;

/// <summary>How a command builds, from its command line and the module.</summary>
internal sealed record BuildOptions
{
    public BuildMode Mode { get; init; } = BuildMode.Debug;

    public Platform Platform { get; init; } = Host.Platform;

    public int Jobs { get; init; } = Environment.ProcessorCount;

    public bool KeepGoing { get; init; }

    public IReadOnlyList<string> FeaturesOn { get; init; } = [];

    public IReadOnlyList<string> FeaturesOff { get; init; } = [];

    public IReadOnlyList<string> CompilerOptions { get; init; } = [];

    public IReadOnlyList<string> CCompilerOptions { get; init; } = [];

    public IReadOnlyList<string> CppCompilerOptions { get; init; } = [];

    public IReadOnlyList<string> LinkerOptions { get; init; } = [];

    public IReadOnlyList<string> ZigCompilerOptions { get; init; } = [];

    /// <summary>Whether C-family code is built with LLVM source-based coverage, for <c>tazel coverage</c>.</summary>
    public bool Coverage { get; init; }

    /// <summary>What the build may take from its caches: <c>--recompile</c> and <c>--no-cache</c>.</summary>
    public CachePolicy CachePolicy { get; init; } = CachePolicy.Normal;
}

/// <summary>Where a build writes, below the state directory of the main module.</summary>
internal sealed class OutputLayout(string mainRoot, BuildOptions options)
{
    /// <summary>The root of the main module, where every action runs.</summary>
    public string MainRoot { get; } = mainRoot;

    /// <summary>
    /// The directory of this platform and mode, <c>.tazel/out/&lt;platform&gt;-&lt;mode&gt;[-coverage]</c>, relative to
    /// <see cref="MainRoot"/>: one directory per configuration fingerprint, and the <see cref="Alias"/>.
    /// </summary>
    public string ConfigurationsRoot { get; } =
        $"{ModuleFiles.StateDirectory}/out/{options.Platform.Name()}-{options.Mode.ToString().ToLowerInvariant()}" +
        (options.Coverage ? "-coverage" : "");

    /// <summary>The configuration fingerprint of the build (Next.md §14.1.1).</summary>
    public string Fingerprint { get; } = ConfigurationFingerprint(options);

    /// <summary>The outputs of this configuration, relative to <see cref="MainRoot"/>.</summary>
    public string OutRoot => $"{ConfigurationsRoot}/{Fingerprint}";

    /// <summary>
    /// The link to the configuration directory of the last successful build of this platform and mode, relative to
    /// <see cref="MainRoot"/>. For people and scripts only: no action may read or write through it.
    /// </summary>
    public string Alias => $"{ConfigurationsRoot}/{AliasName}";

    /// <summary>The name of <see cref="Alias"/>.</summary>
    public const string AliasName = "current";

    /// <summary>Where <c>tazel coverage</c> writes its report, relative to <see cref="MainRoot"/>.</summary>
    public string CoverageRoot { get; } = $"{ModuleFiles.StateDirectory}/coverage";

    /// <summary>Where the tests write their logs, relative to <see cref="MainRoot"/>.</summary>
    public string TestLogs { get; } = $"{ModuleFiles.StateDirectory}/testlogs";

    /// <summary>zig's own cache, relative to <see cref="MainRoot"/>.</summary>
    public string ZigCache { get; } = $"{ModuleFiles.StateDirectory}/zig-cache";

    /// <summary>The output directory of the package of <paramref name="target"/>, relative to <see cref="MainRoot"/>.</summary>
    public string PackageOut(ProjectTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var package = target.Label.Package;
        var prefix = package.Repository is null ? OutRoot : $"{OutRoot}/external/{package.Repository}";
        return package.Path.Length == 0 ? prefix : $"{prefix}/{package.Path}";
    }

    /// <summary>The full path of <paramref name="relative"/>.</summary>
    public string Full(string relative) => Path.GetFullPath(Path.Combine(MainRoot, relative));

    /// <summary>
    /// The first 16 hexadecimal digits of the SHA-256 of what in <paramref name="options"/> changes outputs: platform,
    /// mode, coverage, the features turned on and off (as sets) and the option lists (in order). Jobs, keep-going and
    /// the cache policy do not change outputs, so they are left out. Fields are length-prefixed, so no two different
    /// configurations serialize alike. What MODULE.csx and BUILD.csx set is not in it: the action keys cover that.
    /// </summary>
    public static string ConfigurationFingerprint(BuildOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var text = new StringBuilder();
        void Field(string value) => text.Append(Encoding.UTF8.GetByteCount(value)).Append(':').Append(value);
        void List(IEnumerable<string> values)
        {
            var all = values.ToList();
            text.Append('[').Append(all.Count).Append(']');
            all.ForEach(Field);
        }

        Field("1");
        Field(options.Platform.Name());
        Field(options.Mode.ToString());
        Field(options.Coverage ? "coverage" : "");
        List(options.FeaturesOn.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        List(options.FeaturesOff.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        List(options.CompilerOptions);
        List(options.CCompilerOptions);
        List(options.CppCompilerOptions);
        List(options.LinkerOptions);
        List(options.ZigCompilerOptions);
        return Digests.Sha256(Encoding.UTF8.GetBytes(text.ToString()))[..16];
    }
}
