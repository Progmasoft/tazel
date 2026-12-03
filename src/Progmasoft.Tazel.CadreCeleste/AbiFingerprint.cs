// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Progmasoft.Tazel.CadreCeleste;

/// <summary>
/// Conservative C/C++/Objective-C ABI-aware fingerprinting helpers for early cutoff:
/// strips comments and insignificant whitespace from headers while preserving string/char literals,
/// preprocessor directives, macros, <c>inline</c>/<c>constexpr</c>/<c>template</c> definitions, and type layouts.
/// </summary>
public static class AbiFingerprint
{
    /// <summary>
    /// Computes a deterministic 128-bit <see cref="ContentHash"/> over the comment- and whitespace-normalized token
    /// stream of a C/C++/Objective-C header. Any non-comment, non-whitespace token change produces a different hash.
    /// </summary>
    public static ContentHash HashHeaderTokens(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return ContentHash.FromString(NormalizeHeaderTokens(source));
    }

    /// <summary>
    /// Computes an order-independent 128-bit <see cref="ContentHash"/> over exported ABI symbol signatures.
    /// </summary>
    public static ContentHash HashExportedSymbols(IEnumerable<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        var sb = new StringBuilder();
        foreach (var sym in symbols.OrderBy(s => s, StringComparer.Ordinal))
        {
            sb.Append(sym);
            sb.Append('\n');
        }

        return ContentHash.FromString(sb.ToString());
    }

    /// <summary>Normalizes a C/C++ header by removing comments and collapsing insignificant whitespace.</summary>
    public static string NormalizeHeaderTokens(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var sb = new StringBuilder(source.Length);
        var i = 0;
        var pendingSpace = false;

        while (i < source.Length)
        {
            i = StepNormalize(source, i, sb, ref pendingSpace);
        }

        return sb.ToString().TrimEnd('\n', ' ');
    }

    private static int StepNormalize(string source, int i, StringBuilder sb, ref bool pendingSpace)
    {
        var ch = source[i];
        if (TrySkipComment(source, ref i))
        {
            pendingSpace = NeedsSpaceSeparator(sb);
            return i;
        }

        if (ch is '\r' or '\n')
        {
            AppendNewlineIfNeeded(sb);
            pendingSpace = false;
            return i + 1;
        }

        if (char.IsWhiteSpace(ch))
        {
            pendingSpace = NeedsSpaceSeparator(sb);
            return i + 1;
        }

        if (pendingSpace)
        {
            sb.Append(' ');
            pendingSpace = false;
        }

        if (ch is '"' or '\'')
        {
            CopyQuotedLiteral(source, ref i, ch, sb);
            return i;
        }

        sb.Append(ch);
        return i + 1;
    }

    private static bool NeedsSpaceSeparator(StringBuilder sb) => sb.Length > 0 && sb[^1] != '\n';

    private static void AppendNewlineIfNeeded(StringBuilder sb)
    {
        if (NeedsSpaceSeparator(sb))
        {
            sb.Append('\n');
        }
    }

    private static bool TrySkipComment(string source, ref int i)
    {
        if (source[i] != '/' || i + 1 >= source.Length)
        {
            return false;
        }

        if (source[i + 1] == '/')
        {
            i = SkipLineComment(source, i + 2);
            return true;
        }

        if (source[i + 1] == '*')
        {
            i = SkipBlockComment(source, i + 2);
            return true;
        }

        return false;
    }

    private static int SkipLineComment(string source, int i)
    {
        while (i < source.Length && source[i] != '\n')
        {
            i++;
        }

        return i;
    }

    private static int SkipBlockComment(string source, int i)
    {
        while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
        {
            i++;
        }

        return i + 1 < source.Length ? i + 2 : source.Length;
    }

    private static void CopyQuotedLiteral(string source, ref int i, char quote, StringBuilder sb)
    {
        sb.Append(source[i++]);
        while (i < source.Length)
        {
            var c = source[i++];
            sb.Append(c);
            if (c == '\\' && i < source.Length)
            {
                sb.Append(source[i++]);
            }
            else if (c == quote)
            {
                break;
            }
        }
    }
}
