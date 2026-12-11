// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Progmasoft.Tazel.Dsl.Module.Prelude;
using Progmasoft.Tazel.Reapi;

namespace Progmasoft.Tazel.Cache;

/// <summary>Opens the remote cache and the remote executor a <see cref="Remote"/> of MODULE.csx names.</summary>
internal static class RemoteServices
{
    /// <summary>
    /// The cache at <paramref name="remote"/>: Bazel's HTTP cache for <c>https://</c> and <c>http://</c>, a REAPI cache for
    /// <c>grpcs://</c>, <c>grpc://</c> and <c>grpc+unix://</c>.
    /// </summary>
    public static IRemoteStore OpenStore(Remote remote, RemoteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(remote);
        options ??= RemoteOptions.None;
        if (GrpcChannel.IsGrpc(remote.Url))
        {
            return new ReapiStore(OpenReapi(remote, options.CacheHeaders, options.Timeout));
        }

        var certificate = ClientCertificateOf(remote.Settings);
        return new RemoteCache(remote.Url, remote.Settings.Token, certificate is null
            ? null
            : new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true,
                SslOptions = { ClientCertificates = [certificate] },
            }, options.CacheHeaders, options.Timeout);
    }

    /// <summary>The REAPI client of <paramref name="remote"/>, which must be a gRPC address.</summary>
    public static ReapiClient OpenReapi(Remote remote) => OpenReapi(remote, [], null);

    /// <summary>The REAPI client of <paramref name="remote"/>, with extra headers and a time limit for each call.</summary>
    public static ReapiClient OpenReapi(Remote remote, IReadOnlyList<(string Name, string Value)> headers, TimeSpan? timeout)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (!GrpcChannel.IsGrpc(remote.Url))
        {
            throw new Project.ProjectException(
                $"remote execution speaks the Remote Execution API, at a grpcs://, grpc:// or grpc+unix:// address, not {remote.Url}");
        }

        return new ReapiClient(GrpcChannel.For(remote.Url, remote.Settings.Token, ClientCertificateOf(remote.Settings),
            extraHeaders: headers, callTimeout: timeout), remote.Settings.Instance);
    }

    /// <summary>
    /// The settings of a remote given on the command line in place of <paramref name="module"/>'s: its keys and its
    /// choice to read and write stay, and its credentials stay only for the same scheme, host and port, so a token is
    /// never sent to a server it was not meant for.
    /// </summary>
    public static RemoteSettings Retarget(Uri address, Remote? module)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (module is null)
        {
            return new RemoteSettings();
        }

        var settings = module.Settings;
        var same = Uri.Compare(address, module.Url, UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.Unescaped,
            StringComparison.OrdinalIgnoreCase) == 0;
        return new RemoteSettings
        {
            Read = settings.Read,
            Write = settings.Write,
            Token = same ? settings.Token : null,
            PublicKey = settings.PublicKey,
            SigningKey = settings.SigningKey,
            EncryptionKey = settings.EncryptionKey,
            DecryptionKey = settings.DecryptionKey,
            Instance = settings.Instance,
            ClientCertificate = same ? settings.ClientCertificate : null,
            ClientKey = same ? settings.ClientKey : null,
        };
    }

    /// <summary>The client certificate of <paramref name="settings"/> with its key, from their PEM files; null for none.</summary>
    private static X509Certificate2? ClientCertificateOf(RemoteSettings settings)
    {
        if (settings.ClientCertificate is not { } certificateFile || settings.ClientKey is not { } keyFile)
        {
            return null;
        }

        try
        {
            using var loaded = X509Certificate2.CreateFromPemFile(certificateFile, keyFile);
            // SChannel on Windows presents only a key it can find again, so the pair goes through PKCS#12 on every host.
            return X509CertificateLoader.LoadPkcs12(loaded.Export(X509ContentType.Pkcs12), null);
        }
        catch (Exception error) when (error is CryptographicException or System.IO.IOException or UnauthorizedAccessException)
        {
            throw new CacheKeyException($"the client certificate {certificateFile} with the key {keyFile} cannot be read: {error.Message}");
        }
    }
}
