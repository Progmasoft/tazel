// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

#:property TargetFramework=net10.0
#:property Nullable=enable
#:property ImplicitUsings=disable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

var conditionPattern = new Regex(@"\((\d+)/(\d+)\)", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: check-coverage.cs <directory> --min-line <pct> --min-branch <pct> [--require-line-gte-branch]");
    return 2;
}

var directory = args[0];
double? minLine = null;
double? minBranch = null;
var requireLineGteBranch = false;

for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--min-line" when i + 1 < args.Length:
            minLine = double.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--min-branch" when i + 1 < args.Length:
            minBranch = double.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--require-line-gte-branch":
            requireLineGteBranch = true;
            break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
    }
}

if (minLine is null || minBranch is null)
{
    Console.Error.WriteLine("ERROR: Both --min-line and --min-branch are required.");
    return 2;
}

if (!Directory.Exists(directory))
{
    Console.Error.WriteLine($"ERROR: Coverage directory '{directory}' does not exist.");
    return 1;
}

var xmlFiles = Directory.EnumerateFiles(directory, "*.cobertura.xml", SearchOption.AllDirectories)
    .OrderBy(static p => p, StringComparer.Ordinal)
    .ToList();
if (xmlFiles.Count == 0)
{
    xmlFiles = Directory.EnumerateFiles(directory, "*.xml", SearchOption.AllDirectories)
        .OrderBy(static p => p, StringComparer.Ordinal)
        .ToList();
}

if (xmlFiles.Count == 0)
{
    Console.Error.WriteLine($"ERROR: No Cobertura XML files found under '{directory}'.");
    return 1;
}

var linesByPkg = new Dictionary<string, Dictionary<(string File, string Line), int>>(StringComparer.Ordinal);
var branchesByPkg = new Dictionary<string, Dictionary<(string File, string Line), (int Covered, int Total)>>(StringComparer.Ordinal);
var xmlSettings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

foreach (var xmlFile in xmlFiles)
{
    using var reader = XmlReader.Create(xmlFile, xmlSettings);
    var doc = XDocument.Load(reader);
    var packages = doc.Root?.Element("packages")?.Elements("package") ?? [];
    foreach (var package in packages)
    {
        var pkgName = (string?)package.Attribute("name") ?? "unknown";
        if (!linesByPkg.TryGetValue(pkgName, out var pkgLines))
        {
            pkgLines = [];
            linesByPkg[pkgName] = pkgLines;
        }

        if (!branchesByPkg.TryGetValue(pkgName, out var pkgBranches))
        {
            pkgBranches = [];
            branchesByPkg[pkgName] = pkgBranches;
        }

        var classes = package.Element("classes")?.Elements("class") ?? [];
        foreach (var cls in classes)
        {
            var filename = (string?)cls.Attribute("filename") ?? string.Empty;
            var lines = cls.Element("lines")?.Elements("line") ?? [];
            foreach (var line in lines)
            {
                var number = (string?)line.Attribute("number") ?? string.Empty;
                var key = (filename, number);
                var hits = int.Parse((string?)line.Attribute("hits") ?? "0", CultureInfo.InvariantCulture);
                if (!pkgLines.TryGetValue(key, out var prevHits) || hits > prevHits)
                {
                    pkgLines[key] = hits;
                }

                if (string.Equals((string?)line.Attribute("branch"), "True", StringComparison.OrdinalIgnoreCase))
                {
                    var cond = (string?)line.Attribute("condition-coverage") ?? string.Empty;
                    var match = conditionPattern.Match(cond);
                    if (match.Success)
                    {
                        var covered = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                        var total = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                        if (pkgBranches.TryGetValue(key, out var prev))
                        {
                            pkgBranches[key] = (Math.Max(prev.Covered, covered), Math.Max(prev.Total, total));
                        }
                        else
                        {
                            pkgBranches[key] = (covered, total);
                        }
                    }
                }
            }
        }
    }
}

var totalLines = 0;
var coveredLines = 0;
var totalBranches = 0;
var coveredBranches = 0;

foreach (var pkg in linesByPkg.Keys.OrderBy(static k => k, StringComparer.Ordinal))
{
    var pkgLines = linesByPkg[pkg];
    var pkgBranches = branchesByPkg[pkg];
    var plTot = pkgLines.Count;
    var plCov = pkgLines.Values.Count(static h => h > 0);
    var pbTot = pkgBranches.Values.Sum(static b => b.Total);
    var pbCov = pkgBranches.Values.Sum(static b => b.Covered);
    totalLines += plTot;
    coveredLines += plCov;
    totalBranches += pbTot;
    coveredBranches += pbCov;
    var lPct = plTot > 0 ? 100.0 * plCov / plTot : 100.0;
    var bPct = pbTot > 0 ? 100.0 * pbCov / pbTot : 100.0;
    Console.WriteLine(FormattableString.Invariant(
        $"  {pkg}: line {lPct:F2}% ({plCov}/{plTot}), branch {bPct:F2}% ({pbCov}/{pbTot})"));
}

if (totalLines == 0 || totalBranches == 0)
{
    Console.Error.WriteLine("ERROR: Coverage files contained zero measurable lines or branches.");
    return 1;
}

var linePct = 100.0 * coveredLines / totalLines;
var branchPct = 100.0 * coveredBranches / totalBranches;
Console.WriteLine(FormattableString.Invariant(
    $"OVERALL LINE:   {linePct:F2}% ({coveredLines}/{totalLines}) [min {minLine.Value:F2}%]"));
Console.WriteLine(FormattableString.Invariant(
    $"OVERALL BRANCH: {branchPct:F2}% ({coveredBranches}/{totalBranches}) [min {minBranch.Value:F2}%]"));

var failed = false;
if (linePct < minLine.Value)
{
    Console.Error.WriteLine(FormattableString.Invariant(
        $"ERROR: Overall line coverage {linePct:F2}% is below minimum {minLine.Value:F2}%."));
    failed = true;
}

if (branchPct < minBranch.Value)
{
    Console.Error.WriteLine(FormattableString.Invariant(
        $"ERROR: Overall branch coverage {branchPct:F2}% is below minimum {minBranch.Value:F2}%."));
    failed = true;
}

if (requireLineGteBranch && linePct < branchPct)
{
    Console.Error.WriteLine(FormattableString.Invariant(
        $"ERROR: Overall line coverage {linePct:F2}% is below overall branch coverage {branchPct:F2}%."));
    failed = true;
}

return failed ? 1 : 0;
