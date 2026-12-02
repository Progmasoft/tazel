// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Z3;
using NuGet.Versioning;

namespace Progmasoft.Tazel.Lock;

/// <summary>One candidate version of a module available to the Z3 dependency resolver.</summary>
/// <param name="Group">The module group.</param>
/// <param name="Module">The module name.</param>
/// <param name="Version">The parsed SemVer version.</param>
/// <param name="Yanked">Whether this version has been yanked in its registry.</param>
/// <param name="Dependencies">Direct dependencies required when this version is chosen.</param>
/// <param name="SourceKind">One of <c>registry</c>, <c>local</c>, or <c>directory</c>.</param>
/// <param name="Registry">The registry name when <paramref name="SourceKind"/> is <c>registry</c>.</param>
/// <param name="ArchiveSha256">SHA-256 hex digest of the archive.</param>
/// <param name="ManifestSha256">SHA-256 hex digest of the manifest.</param>
/// <param name="LocalPath">Relative path for local/directory modules.</param>
public sealed record CandidateModuleVersion(
    string Group,
    string Module,
    NuGetVersion Version,
    bool Yanked,
    IReadOnlyList<LockEdge> Dependencies,
    string SourceKind,
    string? Registry,
    string ArchiveSha256,
    string ManifestSha256,
    string? LocalPath)
{
    /// <summary>Canonical <c>group:module</c> key.</summary>
    public string Key => $"{Group}:{Module}";
}

/// <summary>Exception thrown when Z3 module resolution fails (unsatisfiable, cycle, or resource limit).</summary>
public sealed class ResolutionException : Exception
{
    /// <summary>Subset-minimal conflicting request descriptions when the problem is unsatisfiable.</summary>
    public IReadOnlyList<string> Conflicts { get; }

    /// <summary>Creates a resolution failure without a conflict core.</summary>
    /// <param name="message">The diagnostic message.</param>
    public ResolutionException(string message) : base(message) => Conflicts = [];

    /// <summary>Creates a resolution failure carrying a subset-minimal conflict core.</summary>
    /// <param name="message">The diagnostic message.</param>
    /// <param name="conflicts">The minimal conflicting requests.</param>
    public ResolutionException(string message, IReadOnlyList<string> conflicts) : base(message) =>
        Conflicts = conflicts ?? [];
}

/// <summary>
/// Order-independent Z3 dependency resolver: minimizes the number of selected modules (eliminating unreachable modules)
/// and then lexicographically maximizes versions in canonical <c>group:module</c> order.
/// </summary>
public static class Z3ModuleResolver
{
    /// <summary>Default deterministic Z3 resource limit.</summary>
    public static uint DefaultResourceLimit { get; } = 2_000_000;

    /// <summary>Default wall-clock backstop timeout in milliseconds (60 seconds).</summary>
    public static uint DefaultTimeoutMilliseconds { get; } = 60_000;

    /// <summary>Resolves root requests against <paramref name="catalog"/> using default Z3 limits.</summary>
    /// <param name="tazelVersion">Tazel version recorded in the resulting lockfile.</param>
    /// <param name="rootGroup">Root module group.</param>
    /// <param name="rootModule">Root module name.</param>
    /// <param name="rootVersion">Root module version.</param>
    /// <param name="requests">Root dependency requests.</param>
    /// <param name="catalog">Available module versions keyed by <c>group:module</c>.</param>
    public static LockDocument Resolve(
        string tazelVersion,
        string rootGroup,
        string rootModule,
        string rootVersion,
        IReadOnlyList<LockRequest> requests,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateModuleVersion>> catalog) =>
        Resolve(tazelVersion, rootGroup, rootModule, rootVersion, requests, catalog,
            new HashSet<string>(StringComparer.Ordinal), DefaultResourceLimit, DefaultTimeoutMilliseconds);

    /// <summary>Resolves root requests against <paramref name="catalog"/> with locked-yanked allowlist and Z3 limits.</summary>
    /// <param name="tazelVersion">Tazel version recorded in the resulting lockfile.</param>
    /// <param name="rootGroup">Root module group.</param>
    /// <param name="rootModule">Root module name.</param>
    /// <param name="rootVersion">Root module version.</param>
    /// <param name="requests">Root dependency requests.</param>
    /// <param name="catalog">Available module versions keyed by <c>group:module</c>.</param>
    /// <param name="alreadyLockedKeys">Set of <c>group:module@version</c> strings already locked (keeps yanked versions eligible).</param>
    /// <param name="rlimit">Deterministic Z3 resource limit.</param>
    /// <param name="timeoutMs">Wall-clock backstop timeout in milliseconds.</param>
    public static LockDocument Resolve(
        string tazelVersion,
        string rootGroup,
        string rootModule,
        string rootVersion,
        IReadOnlyList<LockRequest> requests,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateModuleVersion>> catalog,
        IReadOnlySet<string> alreadyLockedKeys,
        uint rlimit,
        uint timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(alreadyLockedKeys);

        Z3NativeLibrary.EnsureInitialized();

        var orderedKeys = CollectCanonicalKeys(requests, catalog);
        var eligible = FilterAndSortCandidates(orderedKeys, catalog, alreadyLockedKeys);

        using var ctx = new Context(new Dictionary<string, string>
        {
            ["rlimit"] = rlimit.ToString(CultureInfo.InvariantCulture),
            ["timeout"] = timeoutMs.ToString(CultureInfo.InvariantCulture),
        });

        var (model, vars) = SolveOptimal(ctx, orderedKeys, eligible, requests, rootGroup, rootModule);
        var (modules, edges) = ExtractSelection(model, vars, orderedKeys, eligible, requests, rootGroup, rootModule);
        CheckForCycles(rootGroup, rootModule, edges);

        return new LockDocument(tazelVersion, rootGroup, rootModule, rootVersion, requests, modules, edges);
    }

    private static List<string> CollectCanonicalKeys(
        IReadOnlyList<LockRequest> requests,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateModuleVersion>> catalog)
    {
        var keys = new HashSet<string>(catalog.Keys, StringComparer.Ordinal);
        foreach (var req in requests)
        {
            keys.Add(req.Key);
        }

        foreach (var list in catalog.Values)
        {
            foreach (var cand in list)
            {
                foreach (var edge in cand.Dependencies)
                {
                    keys.Add($"{edge.ToGroup}:{edge.ToModule}");
                }
            }
        }

        return [.. keys.OrderBy(k => k, StringComparer.Ordinal)];
    }

    private static Dictionary<string, List<CandidateModuleVersion>> FilterAndSortCandidates(
        List<string> orderedKeys,
        IReadOnlyDictionary<string, IReadOnlyList<CandidateModuleVersion>> catalog,
        IReadOnlySet<string> alreadyLockedKeys)
    {
        var result = new Dictionary<string, List<CandidateModuleVersion>>(StringComparer.Ordinal);
        foreach (var key in orderedKeys)
        {
            if (!catalog.TryGetValue(key, out var raw))
            {
                result[key] = [];
                continue;
            }

            var usable = raw
                .Where(c => !c.Yanked || alreadyLockedKeys.Contains($"{c.Key}@{c.Version.ToNormalizedString()}"))
                .OrderBy(c => c.Version)
                .ToList();
            result[key] = usable;
        }

        return result;
    }

    private static (Model Model, Dictionary<string, IntExpr> Vars) SolveOptimal(
        Context ctx,
        List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible,
        IReadOnlyList<LockRequest> requests,
        string rootGroup,
        string rootModule)
    {
        var vars = CreateVariables(ctx, orderedKeys);
        using var opt = ctx.MkOptimize();
        var constraints = BuildConstraints(ctx, orderedKeys, eligible, vars, requests, rootGroup, rootModule);

        AddDomainBounds(ctx, opt, orderedKeys, eligible, vars);
        foreach (var c in constraints)
        {
            opt.Assert(c.Formula);
        }

        AddObjectives(ctx, opt, orderedKeys, vars);
        var status = opt.Check();
        if (status == Status.SATISFIABLE)
        {
            return (opt.Model, vars);
        }

        if (status == Status.UNKNOWN)
        {
            throw new ResolutionException(
                "Z3 dependency resolution reached its resource or time limit; try narrowing dependency version ranges.");
        }

        var conflicts = ComputeMinimalConflictCore(ctx, orderedKeys, eligible, vars, constraints);
        var detail = string.Join("; ", conflicts);
        throw new ResolutionException($"dependency resolution failed (a minimal set of conflicting requests): {detail}", conflicts);
    }

    private static Dictionary<string, IntExpr> CreateVariables(Context ctx, List<string> orderedKeys)
    {
        var vars = new Dictionary<string, IntExpr>(StringComparer.Ordinal);
        for (var i = 0; i < orderedKeys.Count; i++)
        {
            vars[orderedKeys[i]] = ctx.MkIntConst($"m_{i}");
        }

        return vars;
    }

    private static void AddDomainBounds(
        Context ctx, Optimize opt, List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible, Dictionary<string, IntExpr> vars)
    {
        var zero = ctx.MkInt(0);
        foreach (var key in orderedKeys)
        {
            var max = ctx.MkInt(eligible[key].Count);
            opt.Assert(ctx.MkGe(vars[key], zero));
            opt.Assert(ctx.MkLe(vars[key], max));
        }
    }

    private static void AddObjectives(Context ctx, Optimize opt, List<string> orderedKeys, Dictionary<string, IntExpr> vars)
    {
        if (orderedKeys.Count == 0)
        {
            return;
        }

        var zero = ctx.MkInt(0);
        var one = ctx.MkInt(1);
        var indicators = orderedKeys
            .Select(k => (ArithExpr)ctx.MkITE(ctx.MkGt(vars[k], zero), one, zero))
            .ToArray();
        opt.MkMinimize(indicators.Length == 1 ? indicators[0] : ctx.MkAdd(indicators));

        foreach (var key in orderedKeys)
        {
            opt.MkMaximize(vars[key]);
        }
    }

    private sealed record TrackedConstraint(string Label, BoolExpr Formula);

    private static List<TrackedConstraint> BuildConstraints(
        Context ctx,
        List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible,
        Dictionary<string, IntExpr> vars,
        IReadOnlyList<LockRequest> requests,
        string rootGroup,
        string rootModule)
    {
        var list = new List<TrackedConstraint>();
        var rootLabel = $"{rootGroup}:{rootModule}";

        foreach (var req in requests.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var match = BuildRangeMatch(ctx, vars[req.Key], eligible[req.Key], req.VersionRange);
            list.Add(new TrackedConstraint($"{rootLabel} -> {req.Key} {req.VersionRange}", match));
        }

        foreach (var key in orderedKeys)
        {
            var candidates = eligible[key];
            for (var idx = 0; idx < candidates.Count; idx++)
            {
                var cand = candidates[idx];
                var isSelected = ctx.MkEq(vars[key], ctx.MkInt(idx + 1));
                foreach (var edge in cand.Dependencies.OrderBy(e => $"{e.ToGroup}:{e.ToModule}", StringComparer.Ordinal))
                {
                    var targetKey = $"{edge.ToGroup}:{edge.ToModule}";
                    var match = BuildRangeMatch(ctx, vars[targetKey], eligible[targetKey], edge.VersionRange);
                    var label = $"{key}@{cand.Version.ToNormalizedString()} -> {targetKey} {edge.VersionRange}";
                    list.Add(new TrackedConstraint(label, ctx.MkImplies(isSelected, match)));
                }
            }
        }

        return list;
    }

    private static BoolExpr BuildRangeMatch(
        Context ctx, IntExpr targetVar, List<CandidateModuleVersion> candidates, string rangeText)
    {
        var range = ParseRange(rangeText);
        var options = new List<BoolExpr>();
        for (var idx = 0; idx < candidates.Count; idx++)
        {
            if (range.Satisfies(candidates[idx].Version))
            {
                options.Add(ctx.MkEq(targetVar, ctx.MkInt(idx + 1)));
            }
        }

        return options.Count switch
        {
            0 => ctx.MkFalse(),
            1 => options[0],
            _ => ctx.MkOr([.. options]),
        };
    }

    private static VersionRange ParseRange(string rangeText)
    {
        if (NuGetVersion.TryParseStrict(rangeText, out var exact))
        {
            return new VersionRange(exact, includeMinVersion: true, exact, includeMaxVersion: true);
        }

        if (VersionRange.TryParse(rangeText, out var parsed))
        {
            return parsed;
        }

        throw new ResolutionException($"invalid SemVer version or range '{rangeText}'");
    }

    private static List<string> ComputeMinimalConflictCore(
        Context ctx,
        List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible,
        Dictionary<string, IntExpr> vars,
        List<TrackedConstraint> constraints)
    {
        using var solver = ctx.MkSolver();
        var p = ctx.MkParams();
        p.Add("core.minimize", true);
        solver.Parameters = p;

        var zero = ctx.MkInt(0);
        foreach (var key in orderedKeys)
        {
            solver.Assert(ctx.MkGe(vars[key], zero));
            solver.Assert(ctx.MkLe(vars[key], ctx.MkInt(eligible[key].Count)));
        }

        var assumptions = new List<(BoolExpr Guard, TrackedConstraint Constraint)>(constraints.Count);
        for (var i = 0; i < constraints.Count; i++)
        {
            var guard = ctx.MkBoolConst($"req_{i}");
            solver.Assert(ctx.MkImplies(guard, constraints[i].Formula));
            assumptions.Add((guard, constraints[i]));
        }

        var check = solver.Check((IEnumerable<BoolExpr>)assumptions.Select(a => a.Guard).ToList());
        if (check != Status.UNSATISFIABLE)
        {
            return constraints.Select(c => c.Label).ToList();
        }

        var coreSet = solver.UnsatCore.Select(e => e.ToString()).ToHashSet(StringComparer.Ordinal);
        var active = assumptions.Where(a => coreSet.Contains(a.Guard.ToString())).ToList();

        // Deletion-based subset minimization.
        for (var i = active.Count - 1; i >= 0; i--)
        {
            IEnumerable<BoolExpr> trial = active.Where((_, idx) => idx != i).Select(a => a.Guard).ToList();
            if (solver.Check(trial) == Status.UNSATISFIABLE)
            {
                active.RemoveAt(i);
            }
        }

        return active.Select(a => a.Constraint.Label).ToList();
    }

    private static (List<LockModule> Modules, List<LockEdge> Edges) ExtractSelection(
        Model model,
        Dictionary<string, IntExpr> vars,
        List<string> orderedKeys,
        Dictionary<string, List<CandidateModuleVersion>> eligible,
        IReadOnlyList<LockRequest> requests,
        string rootGroup,
        string rootModule)
    {
        var aliasByKey = requests.ToDictionary(r => r.Key, r => r.Alias, StringComparer.Ordinal);
        var modules = new List<LockModule>();
        var edges = new List<LockEdge>();

        foreach (var req in requests)
        {
            edges.Add(new LockEdge(rootGroup, rootModule, req.Group, req.Module, req.VersionRange));
        }

        foreach (var key in orderedKeys)
        {
            var val = ((IntNum)model.Evaluate(vars[key], completion: true)).Int;
            if (val <= 0)
            {
                continue;
            }

            var chosen = eligible[key][val - 1];
            aliasByKey.TryGetValue(key, out var alias);
            modules.Add(new LockModule(
                chosen.Group, chosen.Module, chosen.Version.ToNormalizedString(), alias,
                chosen.SourceKind, chosen.Registry, chosen.ArchiveSha256, chosen.ManifestSha256, chosen.LocalPath));
            edges.AddRange(chosen.Dependencies);
        }

        return (modules, edges);
    }

    private static void CheckForCycles(string rootGroup, string rootModule, List<LockEdge> edges)
    {
        var adj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var e in edges)
        {
            var from = $"{e.FromGroup}:{e.FromModule}";
            var to = $"{e.ToGroup}:{e.ToModule}";
            if (!adj.TryGetValue(from, out var list))
            {
                list = [];
                adj[from] = list;
            }

            list.Add(to);
        }

        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new List<string>();
        var root = $"{rootGroup}:{rootModule}";
        DfsCycle(root, adj, state, stack);
    }

    private static void DfsCycle(
        string node, Dictionary<string, List<string>> adj, Dictionary<string, int> state, List<string> stack)
    {
        state[node] = 1;
        stack.Add(node);
        if (adj.TryGetValue(node, out var neighbors))
        {
            foreach (var next in neighbors)
            {
                var nextState = state.GetValueOrDefault(next, 0);
                if (nextState == 1)
                {
                    var startIdx = stack.IndexOf(next);
                    var chain = string.Join(" -> ", stack.Skip(startIdx).Append(next));
                    throw new ResolutionException($"module dependency cycle detected: {chain}");
                }

                if (nextState == 0)
                {
                    DfsCycle(next, adj, state, stack);
                }
            }
        }

        stack.RemoveAt(stack.Count - 1);
        state[node] = 2;
    }
}
