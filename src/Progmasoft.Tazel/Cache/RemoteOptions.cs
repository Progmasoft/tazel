// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Progmasoft.Tazel.Dsl.Module.Prelude;

namespace Progmasoft.Tazel.Cache;

/// <summary>
/// The <c>--remote-*</c> options of one command, over what MODULE.csx sets for its remote cache and its executor
/// (CLI.md): the instance name, extra headers, the time limit of a call, and whether results are read and written.
/// </summary>
internal sealed record RemoteOptions
{
    /// <summary>No option given.</summary>
    public static RemoteOptions None { get; } = new();

    /// <summary><c>--remote-instance-name</c>: the REAPI instance name in place of MODULE.csx's <c>Instance</c>.</summary>
    public string? Instance { get; init; }

    /// <summary><c>--remote-header</c> and <c>--remote-cache-header</c>: sent to the remote cache.</summary>
    public IReadOnlyList<(string Name, string Value)> CacheHeaders { get; init; } = [];

    /// <summary><c>--remote-header</c> and <c>--remote-exec-header</c>: sent to the executor.</summary>
    public IReadOnlyList<(string Name, string Value)> ExecHeaders { get; init; } = [];

    /// <summary><c>--remote-timeout</c>: the time limit of one call; null for Tazel's own.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary><c>--noremote-accept-cached</c>: false when results are not read, whatever MODULE.csx says.</summary>
    public bool AcceptCached { get; init; } = true;

    /// <summary><c>--noremote-upload-local-results</c>: false when results are not written, whatever MODULE.csx says.</summary>
    public bool UploadLocalResults { get; init; } = true;

    /// <summary>Headers Tazel sets itself, which an option may not change.</summary>
    private static readonly string[] Reserved = ["authorization", "content-type", "te", "user-agent", "grpc-timeout", "host"];

    /// <summary>
    /// <paramref name="remote"/> with these options: the instance name in place of its own, and reading and writing only
    /// where both it and the options allow them. The options never turn on what MODULE.csx leaves off.
    /// </summary>
    public Remote Apply(Remote remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (Instance is null && AcceptCached && UploadLocalResults)
        {
            return remote;
        }

        var settings = remote.Settings;
        return Remote.From(remote.Url.OriginalString, new RemoteSettings
        {
            Read = settings.Read && AcceptCached,
            Write = settings.Write && UploadLocalResults,
            Token = settings.Token,
            PublicKey = settings.PublicKey,
            SigningKey = settings.SigningKey,
            EncryptionKey = settings.EncryptionKey,
            DecryptionKey = settings.DecryptionKey,
            Instance = Instance ?? settings.Instance,
            ClientCertificate = settings.ClientCertificate,
            ClientKey = settings.ClientKey,
            Region = settings.Region,
            Endpoint = settings.Endpoint,
            TimeToLive = settings.TimeToLive,
            MaxBlobSize = settings.MaxBlobSize,
        });
    }

    /// <summary>Reads one header option, <c>Name=Value</c>; <see cref="FormatException"/> when it is not one Tazel sends.</summary>
    public static (string Name, string Value) ParseHeader(string text, string option)
    {
        ArgumentNullException.ThrowIfNull(text);
        var equals = text.IndexOf('=', StringComparison.Ordinal);
        var name = equals < 0 ? text : text[..equals];
        if (equals <= 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || !char.IsAsciiLetterOrDigit(name[0]))
        {
            throw new FormatException($"{option} takes Name=Value, with a name of letters, digits, '-', '_' and '.', not '{text}'");
        }

        var value = text[(equals + 1)..];
        var lower = name.ToLowerInvariant();
        if (Reserved.Contains(lower, StringComparer.Ordinal) || lower.StartsWith("grpc-", StringComparison.Ordinal) ||
            lower.EndsWith("-bin", StringComparison.Ordinal))
        {
            throw new FormatException($"{option} cannot set {name}, which Tazel sets itself or which is not text; a token goes in Token of MODULE.csx");
        }

        return value.All(c => c is >= ' ' and <= '~')
            ? (lower, value)
            : throw new FormatException($"{option}: the value of {name} is printable ASCII only");
    }

    /// <summary>Reads <c>--remote-timeout</c>: whole seconds from 1 to 86400, with <c>s</c> after them if you like.</summary>
    public static TimeSpan ParseTimeout(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var digits = text.EndsWith('s') ? text[..^1] : text;
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 86400
            ? TimeSpan.FromSeconds(seconds)
            : throw new FormatException($"--remote-timeout takes whole seconds from 1 to 86400, not '{text}'");
    }
}
